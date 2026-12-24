"""Check direct pins, transitive changes, exact diagnostics and codec parity."""
from hashlib import sha256
import json
from pathlib import Path
import subprocess
from tempfile import TemporaryDirectory

from Frame import check, encode, inspect, reissue
from Runtime import CLI, run


def key(ref):
    return ref["kind"], ref["target"]["id"]


def catalog(pins):
    entries = {key(pin["reference"]): pin for pin in pins}
    assert list(entries) == sorted(entries) and len(entries) == len(pins)
    for pin in pins:
        deps = pin["dependencies"]
        assert [key(d) for d in deps] == sorted({key(d) for d in deps})
        for dep in deps:
            assert entries[key(dep)]["reference"] == dep
    return entries


def test(directory):
    source, artifact = directory / "Service.lean", directory / "service.cohesive"
    # The temporary source lives outside the Examples library. Build the
    # shared imports explicitly so this suite can also run on its own.
    run("lake", "build", "Examples.Shared.Order", "Examples.Shared.InventoryItem",
        "Examples.Proofs.Cancellation")
    shared = Path("Examples/Shared/Store.lean").read_text()
    store = Path("Examples/Store.lean").read_text().replace("import Examples.Shared.Store", shared)

    def build(text):
        source.write_text(text)
        run(CLI, "build", "--framed", source, artifact)
        report, _ = check(artifact)
        return report["manifest"]

    original = build(store)
    baseline = catalog(original["definitions"])
    assert {key(d) for d in baseline["workflow", "store/fulfill"]["dependencies"]} == {
        ("transition", "orders/submit"), ("transition", "inventory/reserve"),
        ("transition", "inventory/release"), ("read", "orders/summary"),
        ("refinement", "store/units"), ("enumeration", "store/fulfillment-result"),
    }
    assert {key(d) for d in baseline["workflow", "store/ready"]["dependencies"]} == {
        ("read", "orders/summary"), ("read", "inventory/summary"), ("enumeration", "store/check-result"),
    }
    prefix, header, raw = artifact.read_bytes().split(b"\n", 2)
    payload = json.loads(raw)
    # Independent preimage for an actual linked workflow, including sorted dependencies.
    pin = baseline["workflow", "store/fulfill"]
    ref = pin["reference"]
    body = next(b for t, b in payload["model"]["workflows"] if t == ref["target"])
    del body["source"]
    preimage = {"kind": ref["kind"], "target": ref["target"], "body": body, "dependencies": pin["dependencies"]}
    assert sha256(b"cohesive/definition/1/c14n/1\0" + encode(preimage, sort=True)).hexdigest() == ref["fingerprint"]

    for field, value, message in [
        ("id", "missing", "identity"),
        ("revision", 999, "unsupported revision"),
        ("fingerprint", "0" * 64, "fingerprint mismatch"),
    ]:
        manifest = json.loads(header)
        dep = catalog(manifest["definitions"])["workflow", "store/fulfill"]["dependencies"][0]
        (dep if field == "fingerprint" else dep["target"])[field] = value
        artifact.write_bytes(b"\n".join([prefix, encode(manifest), raw]))
        assert "store/fulfill" in run(CLI, "inspect", artifact, error=message).stderr
    manifest = json.loads(header)
    del manifest["definitions"]
    artifact.write_bytes(b"\n".join([prefix, encode(manifest), raw]))
    run(CLI, "inspect", artifact, error="invalid definition index")
    # An original frame is still usable and retains the original semantic identity.
    reissue(artifact, original, json.loads(raw))
    legacy = inspect(artifact)["manifest"]
    assert "definitions" not in legacy and legacy["semanticSha256"] == original["semanticSha256"]

    route = build(store.replace('"/fulfill"', '"/dispatch"'))
    assert route["semanticSha256"] != original["semanticSha256"]
    assert route["definitions"] == original["definitions"]
    changed = catalog(build(store.replace("order.status == .draft", "order.status == .cancelling"))["definitions"])
    assert {k for k in baseline if baseline[k] != changed[k]} == {
        ("transition", "orders/submit"), ("workflow", "store/fulfill"),
    }
    token = catalog(build(store.replace('insufficient => "Insufficient"', 'insufficient => "Unavailable"'))["definitions"])
    assert {k for k in baseline if baseline[k] != token[k]} == {
        ("enumeration", "inventory/reservation"), ("transition", "inventory/reserve"), ("workflow", "store/fulfill"),
    }

    all_pins = list(original["definitions"])
    for example in ["Events", "OrderQueries", "DurablePacking", "CancellablePacking"]:
        run(CLI, "build", "--framed", f"Examples/{example}.lean", artifact)
        report, _ = check(artifact)
        pins = report["manifest"]["definitions"]
        entries = catalog(pins)
        all_pins.extend(pins)
        if example == "Events":
            assert "named-events" in report["manifest"]["requires"]
            reserve = entries["transition", "fulfillment/reserve"]
            assert {key(d) for d in reserve["dependencies"] if d["kind"] == "event"} == {
                ("event", "fulfillment/stock-reserved"), ("event", "fulfillment/stock-depleted"),
            }
        elif example == "OrderQueries":
            assert ("enumeration", "fulfillment/review") in entries
            assert ("workflow", "fulfillment/review") in entries
            picking = entries["workflow", "fulfillment/plan-picks"]
            assert {key(d) for d in picking["dependencies"]} >= {
                ("query", "fulfillment/active-demand"), ("transition", "fulfillment/assign"),
            }
        else:
            parent = entries["workflow", "fulfillment/confirm-packing"]
            child = entries["workflow", "fulfillment/confirm-reservation"]
            assert child["reference"] in parent["dependencies"]
            if example == "CancellablePacking":
                undo = entries["workflow", "fulfillment/release-reservation"]
                assert undo["reference"] in parent["dependencies"]
                assert entries["transition", "fulfillment/unpack"]["reference"] in undo["dependencies"]
            assert entries["transition", "fulfillment/pack-line"]["reference"] in child["dependencies"]
            assert entries["transition", "fulfillment/pack-line"]["reference"] not in parent["dependencies"]

    result = subprocess.run(["lake", "env", "lean", "--run", "Tests/DefinitionPins.lean"],
                            input=encode(all_pins) + b"\n", capture_output=True, timeout=60)
    assert result.returncode == 0, (result.stdout, result.stderr)
    assert json.loads(result.stdout) == all_pins


if __name__ == "__main__":
    with TemporaryDirectory() as tmp:
        test(Path(tmp))
    print("Definition fingerprints, exact edges, change isolation and Lean codec round-trip passed")
