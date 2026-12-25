"""Crash the real fulfillment host at observed database boundaries, without runtime fault hooks."""
from concurrent.futures import ThreadPoolExecutor
import time


def until(read, timeout=15):
    """Await a receipt, failure marker or public result with a bounded deadline."""
    end = time.monotonic() + timeout
    while time.monotonic() < end:
        value = read()
        if value:
            return value
        time.sleep(0.03)
    raise AssertionError("missing recovery evidence")


def interrupt(sql, condition):
    """Abort publication after the named commit. The sequence marker survives rollback."""
    sql(f"""
        CREATE SEQUENCE interrupted;
        CREATE FUNCTION interrupt() RETURNS trigger LANGUAGE plpgsql AS $$
        BEGIN
            IF {condition} THEN
                PERFORM nextval('public.interrupted');
                RAISE EXCEPTION 'simulated journal interruption';
            END IF;
            RETURN NEW;
        END $$;
        CREATE TRIGGER interrupt BEFORE UPDATE ON cohesive.invocations
            FOR EACH ROW EXECUTE FUNCTION interrupt();
    """)


def exercise(args, tmp, artifact, serve, send, postgres):
    """Verify recovery, replay, compensation and concurrent admission on isolated databases."""
    for boundary in ("admitted", "fulfillment/reserve", "orders/submit",
                     "fulfillment/record", "fulfillment/release", "completion"):
        compensate = boundary == "fulfillment/release"
        missing = boundary == "completion"
        order = dict(id="A", status="Submitted" if compensate else "Draft")
        seed = dict(orders=[] if missing else [order],
                    inventory=[dict(sku="X", available=2)], reservations=[])
        body = dict(requestId="same", orderId="A", sku="X", quantity=2)
        expected = dict(status="Submitted", outcome="ReservedAndSubmitted")
        if compensate or missing:
            expected = dict(status="Rejected", outcome="OrderRejected" if compensate else "OrderMissing")
        with postgres("postgres:17-alpine") as (url, sql):
            with serve(args, tmp, url, seed, artifact, crash=True) as base:
                if boundary == "admitted":
                    condition = "true"
                elif missing:
                    condition = "NEW.outcome IS NOT NULL"
                else:
                    condition = ("EXISTS (SELECT FROM cohesive.receipts "
                                 f"WHERE instance=OLD.instance AND operation='{boundary}')")
                interrupt(sql, condition)
                admission = send(base, "POST", "/fulfillment", 202, body)
                until(lambda: sql("SELECT is_called FROM interrupted") == "t")
                assert send(base, "GET", admission["resultUrl"], 202) is None
            sql("DROP TRIGGER interrupt ON cohesive.invocations;")
            if missing:
                # Re-reading the first task after restart would now incorrectly reserve stock.
                sql("""INSERT INTO cohesive.entities(root,key,route,body) VALUES
                    ('example/order','A',ARRAY['local'],'{"id":"A","partition":"local","status":"Draft"}')""")
            for _ in range(2):
                with serve(args, tmp, url, None, artifact, crash=True) as base:
                    # Recovery must not depend on a duplicate submission.
                    result = until(lambda: send(base, "GET", admission["resultUrl"], (200, 202)))
                    assert result == expected, (boundary, result)
                    assert send(base, "POST", "/fulfillment", 202, body) == admission
                    send(base, "POST", "/fulfillment", 409, dict(body, quantity=1))
                    stock = send(base, "GET", "/inventory/X", 200)
                    assert stock["available"] == (2 if missing or compensate else 0)
                    details = send(base, "GET", "/orders/A/details", 200)
                    assert len(details["reservations"]) == (0 if missing or compensate else 1)
                    assert details["status"] == ("Draft" if missing else "Submitted")
                    assert sql("SELECT count(*) FROM cohesive.receipts") == ("0" if missing else "3")
            print("Recovered", boundary)

    with postgres("postgres:17-alpine") as (url, sql):
        seed = dict(orders=[dict(id=str(i), status="Draft") for i in range(6)],
                    inventory=[dict(sku="X", available=6)], reservations=[])
        requests = [dict(requestId=str(i), orderId=str(i), sku="X", quantity=2) for i in range(6)]
        with serve(args, tmp, url, seed, artifact, crash=True) as base:
            interrupt(sql, "true")
            with ThreadPoolExecutor(max_workers=12) as pool:
                accepted = list(pool.map(lambda body: send(base, "POST", "/fulfillment", 202, body),
                                         requests * 2))
            assert accepted[:6] == accepted[6:] and len({a["operationId"] for a in accepted}) == 6
        sql("DROP TRIGGER interrupt ON cohesive.invocations;")
        with serve(args, tmp, url, None, artifact) as base:
            results = [until(lambda: send(base, "GET", a["resultUrl"], (200, 202))) for a in accepted[:6]]
            assert [r["outcome"] for r in results].count("ReservedAndSubmitted") == 3
            assert [r["outcome"] for r in results].count("InsufficientStock") == 3
            for req, result in zip(requests, results):
                details = send(base, "GET", "/orders/" + req["orderId"] + "/details", 200)
                won = result["outcome"] == "ReservedAndSubmitted"
                assert len(details["reservations"]) == int(won)
                assert details["status"] == ("Submitted" if won else "Draft")
            assert send(base, "GET", "/inventory/X", 200)["available"] == 0
        # Fill retained terminal slots outside the timed restart path.
        sql("""INSERT INTO cohesive.invocations(instance,workflow,input,request_id,outcome)
               SELECT 'fixture-'||i,'fulfill','{}','fixture-'||i,'OrderMissing'
               FROM generate_series(1,994) i""")
        with serve(args, tmp, url, None, artifact) as base:
            send(base, "POST", "/fulfillment", 503, dict(requests[0], requestId="overflow"))
            for req, original, result in zip(requests, accepted, results):
                assert send(base, "POST", "/fulfillment", 202, req) == original
                assert send(base, "GET", original["resultUrl"], 200) == result
                send(base, "POST", "/fulfillment", 409, dict(req, quantity=1))
        print("Concurrent admission, retained capacity and shared stock recovery passed")
