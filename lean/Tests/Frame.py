"""Cross-check the framed application contract independently of the Rust encoder."""
from copy import deepcopy
from hashlib import sha256
import json
from pathlib import Path
from tempfile import TemporaryDirectory

from Runtime import CLI, FLEET, GUARD, RUNTIME, SOURCE, post, run, serve


def encode(value, *, sort=False):
    return json.dumps(value, ensure_ascii=False, sort_keys=sort, separators=(",", ":")).encode()


def semantic(payload):
    value = deepcopy(payload)
    model = value["model"]
    for group in model["entities"]:
        for op in group["transitions"]:
            del op["verification"], op["source"]
    for query in model["queries"]:
        del query["source"]
    for _, workflow in model["workflows"]:
        del workflow["source"]
    return sha256(b"cohesive/application/1/c14n/1\0" + encode(value, sort=True)).hexdigest()


def inspect(path):
    return json.loads(run(CLI, "inspect", path).stdout)


def check(path):
    frame = path.read_bytes()
    prefix, header, raw = frame.split(b"\n", 2)
    assert prefix == f"COHESIVE/1 json {len(raw)} definitions/1".encode()
    payload = json.loads(raw)
    manifest = json.loads(header)
    assert manifest["definitions"]
    assert manifest == {
        "definitions": manifest["definitions"],
        "language": "application/1",
        "root": payload["model"]["application"],
        "requires": payload["requires"],
        "semanticSha256": semantic(payload),
        "payloadSha256": sha256(raw).hexdigest(),
    }
    report = inspect(path)
    assert report["manifest"] == manifest
    assert report["revision"] == sha256(frame).hexdigest()
    return report, payload


def reissue(path, manifest, payload):
    # Original frame 1 without an index. Recompute both hashes so the forged input
    # reaches the verifier and linker rather than failing the integrity check.
    raw = encode(payload)
    # The wire header has a fixed field order. Inspection output is a JSON map.
    header = {"language": manifest["language"], "root": manifest["root"], "requires": manifest["requires"],
              "semanticSha256": semantic(payload), "payloadSha256": sha256(raw).hexdigest()}
    path.write_bytes(f"COHESIVE/1 json {len(raw)}\n".encode() + encode(header) + b"\n" + raw)


def test(directory):
    path = directory / "sample.cohesive"
    legacy = directory / "legacy.cohesive"
    run(CLI, "build", FLEET, legacy)
    assert inspect(legacy)["manifest"] is None
    run(CLI, "build", "--browser", "--framed", FLEET, path)
    first, payload = check(path)
    assert payload["model"] == json.loads(legacy.read_bytes())["model"]
    assert payload["requires"] == ["atomic-entity", "decision", "http", "refinements", "transitions"]
    assert first["revision"] in run(CLI, "types", path).stdout
    original = directory / "original.cohesive"
    unindexed = deepcopy(payload)
    # Exercise UTF-8 byte count and a valid frame without a definition index.
    unindexed["model"]["entities"][0]["transitions"][0]["source"] = "λ.lean:1"
    reissue(original, first["manifest"], unindexed)
    assert inspect(original)["manifest"]["semanticSha256"] == first["manifest"]["semanticSha256"]
    run("lake", "env", "lean", "--run", "Tests/FrameCodecs.lean", legacy, original, path)
    with serve(directory, RUNTIME, "run", path) as (_, _, port):
        status, body, pin = post(port, "ready", {"ExpectedBlockers": 0})
        assert status == 200 and body["emissions"] == ["pending", "activated"]
        assert pin == first["revision"]

    source = directory / "Moved.lean"
    source.write_text("-- λ\n" + SOURCE)
    run(CLI, "build", "--framed", source, path)
    moved, _ = check(path)
    assert moved["revision"] != first["revision"]
    assert moved["manifest"]["definitions"] == first["manifest"]["definitions"]
    assert moved["manifest"]["semanticSha256"] == first["manifest"]["semanticSha256"]
    source.write_text(SOURCE.replace("action := transition {",
        'action := transition {\n    require cmd.ExpectedBlockers <= 0 else "stale";'))
    run(CLI, "build", "--framed", source, path)
    changed, _ = check(path)
    assert changed["manifest"]["semanticSha256"] != first["manifest"]["semanticSha256"]
    source.write_text(SOURCE.replace(GUARD, "").replace('("blocked", 422), ', ''))
    run(CLI, "build", "--framed", source, path, error="invariant counterexample")
    assert inspect(path) == changed

    payload["model"]["entities"][0]["transitions"][0]["verification"] = "pending"
    reissue(path, first["manifest"], payload)
    run(CLI, "inspect", path, error="unsupported verification")
    # Change only the workflow lifetime. Keep the same target revision here to
    # prove that the requirement itself affects its semantic fingerprint.
    run("lake", "build", "Examples.Benchmark", "Examples.Shared.DurablePacking")
    def fulfillment(demand):
        source.write_text("import Examples.Benchmark\nopen Benchmark\n"
                          f"def main : IO Unit := (serviceFor 3 {{ fulfill with durability := .{demand} }}).exportVerified\n")
        run(CLI, "build", "--framed", source, path)
        report, payload = check(path)
        pins = report["manifest"]["definitions"]
        return payload, next(p["reference"] for p in pins if p["reference"]["kind"] == "workflow")

    local, before = fulfillment("optional")
    assert {"http-view", "http-admission", "navigation"} <= set(local["requires"])
    details, availability = [e["view"] for e in local["model"]["endpoints"] if "view" in e]
    assert details[2] == availability[2] == {"id": "fulfillment/details", "revision": 1}
    assert details[3]["parent"] == ["reservations", [
        ["id", {"steps": [], "leaf": ["id"]}], ["status", {"steps": [], "leaf": ["status"]}]]]
    assert availability[3]["parent"] is None
    assert availability[3]["columns"][-1] == [
        "availableStock", {"steps": [["require", ["stock"]]], "leaf": ["available"]}]
    durable, after = fulfillment("required")
    assert before["target"] == after["target"] and before["fingerprint"] != after["fingerprint"]
    assert set(durable["requires"]) - set(local["requires"]) == {"durable-workflows"}
    body = durable["model"]["workflows"][0][1]
    assert body["durability"] == "required" and body["recovery"] == "continueAttempt"
    assert "durability" not in local["model"]["workflows"][0][1]
    run(RUNTIME, "stdio", path, error="requires a durable workflow deployment")

    # Change one cardinality exit without changing the selected outcome.
    # Its rollback behavior must be visible even outside the HTTP host.
    review = Path("Examples/OrderQueries.lean").read_text()
    run(CLI, "build", "--framed", "Examples/OrderQueries.lean", path)
    original, plain = check(path)
    source.write_text(review.replace("| .many => return .multiple", "| .many => abort .multiple"))
    run(CLI, "build", "--framed", source, path)
    changed, handled = check(path)
    assert set(handled["requires"]) - set(plain["requires"]) == {"cardinality-handlers"}
    assert original["manifest"]["semanticSha256"] != changed["manifest"]["semanticSha256"]

    for example in ["Store", "BenchmarkApplication", "DurablePacking"]:
        run(CLI, "build", "--framed", f"Examples/{example}.lean", path)
        report, payload = check(path)
        assert "workflows" in payload["requires"] and payload["results"]
        run("lake", "env", "lean", "--run", "Tests/FrameCodecs.lean", path)
        if example == "Store":
            target, result = payload["results"][0]
            assert target["id"] == "store/check"
            assert result["cases"][0] == ["present", "Present"]
            result["revision"] += 1
            reissue(path, report["manifest"], payload)
            run(CLI, "inspect", path, error="duplicate enum")
            for _, other in payload["results"][1:]:
                if other["id"] == result["id"]:
                    other["revision"] = result["revision"]
            reissue(path, report["manifest"], payload)
            assert inspect(path)["manifest"]["semanticSha256"] != report["manifest"]["semanticSha256"]
            result["cases"][0][1] = "wrong"
            reissue(path, report["manifest"], payload)
            run(CLI, "inspect", path, error="workflow result mismatch")
        else:
            assert {"catalog-query", "ordered-bags", "checked-i64"} <= set(payload["requires"])


if __name__ == "__main__":
    with TemporaryDirectory() as tmp:
        test(Path(tmp))
    print("Application frames passed semantic, byte pin, verification, workflow and native HTTP checks")
