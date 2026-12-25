"""Replay Lean-authored pages and compare every committed prefix with a clean Lean rebuild."""
from copy import deepcopy
import json
from pathlib import Path
import subprocess


def exercise(host, package, search, postgres):
    lean = Path(__file__).resolve().parents[2] / "lean"

    def vectors(*args):
        return subprocess.check_output(
            ["lake", "env", "lean", "-DwarningAsError=true", *args], cwd=lean, timeout=45
        ).splitlines()

    def check(command, fixture, expected_impacts):
        request, *observations = map(json.loads, fixture)
        pages = request["pages"]
        assert len(observations) == len(pages) + 1 == len(expected_impacts) + 1

        def run(changes, error=None):
            value = dict(request, pages=changes)
            result = subprocess.run([*command, "replay"], input=json.dumps(value), capture_output=True,
                                    text=True, timeout=10)
            if error:
                assert result.returncode and error in result.stderr and not result.stdout, result
                return
            assert not result.returncode, result.stderr
            return json.loads(result.stdout)

        positions = {}
        for index, expected in enumerate(observations):
            if index:
                page = pages[index - 1]
                positions[page["changes"][0]["input"]] = page["position"]
            actual = run(pages[:index])
            if isinstance(expected, list):
                keyed = {"load/search": {row["Id"]: row for row in expected}}
            else:
                keyed = {target: {row["id"]: row for row in rows} for target, rows in expected.items()}
            assert actual["extents"] == keyed, (index, actual, keyed)
            assert actual["checkpoints"] == positions
            assert [step["affected"] for step in actual["trace"]] == expected_impacts[:index]
            if index:
                # Ambiguous acknowledgement. The last page must be safe to redeliver.
                assert run(pages[:index] + [pages[index - 1]]) == actual
        run([dict(pages[0], position=2)], "skipped position")
        run([pages[0], dict(pages[0], changes=pages[0]["changes"] * 2)], "conflicting")
        run([dict(pages[0], changes=[])], "empty synchronization page")
        run([dict(pages[0], changes=pages[0]["changes"] + pages[1]["changes"])], "one bounded feed")
        run([dict(pages[0], changes=[{"input": "unknown"}])], "unknown input")
        role = pages[0]["changes"][0]["input"]
        run([dict(pages[0], changes=[{"input": role}])], "expected before or after image")
        # Interleaving another source does not consume this input's retry window.
        assert run(pages[:2] + [pages[0]]) == run(pages[:2])
        return pages, run

    load = vectors("--run", "Tests/Nested.lean", "sync")
    movement, replay = check([host, "mapping-backfill", search], load, [
        {"load/search": roots} for roots in (["A"], ["A", "B"], ["B"], ["B"], ["B"])
    ])

    for image, field in [("before", "loadId"), ("after", "id")]:
        invalid = deepcopy(movement[:2])
        invalid[1]["changes"][0][image][field] = ""
        replay(invalid, f"invalid identity or owner {field}")

    model, *split = vectors("Tests/OrderSync.lean")
    def both(*keys):
        return {name: list(keys) for name in ("sales/orders", "sales/customers")}

    pages, run = check([host, "migration", package(model)], split, [
        both("19"), {"sales/orders": ["17", "18"]}, both("17", "18"), both("19")
    ])
    # A partial rename leaves conflicting customer values. A complete rename
    # succeeds after the failure, under the same prior positions.
    bad = deepcopy(pages)
    bad[2]["changes"].pop()
    run(bad, "conflicting identity")
    bad = deepcopy(pages)
    bad[1]["changes"][0].pop("after")
    run(bad, "unresolved required relationship")
    bad = deepcopy(pages)
    bad[0]["changes"][0]["before"]["customerName"] = "wrong"
    run(bad, "stale before image")
    assert "C" not in run(pages)["extents"]["sales/customers"]
    print("Load Search and OrderSplit synchronization matched every Lean rebuild and retry")

    if postgres:
        import subscriptions
        subscriptions.exercise(host, lean, package, [
            ("Examples/OrderSplit.lean", split, {"migration": json.loads(model)["mappings"]}),
            ("Tests/Nested.lean", load, {"view": json.loads(search.read_bytes())["model"]["mapping"]}),
        ])
