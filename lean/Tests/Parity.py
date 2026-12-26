"""Check the parity index against source. Optionally run its PostgreSQL workflow evidence."""
import argparse
from pathlib import Path
import re
import sys

ROOT = Path(__file__).resolve().parents[2]
LEAN = ROOT / "lean"
RECOVERY = ROOT / "rust/src/host/postgres/recovery_tests.rs"


def require(ok, reason):
    if not ok:
        raise ValueError(reason)


def same(label, catalog, documented):
    missing = set(catalog) - set(documented)
    extra = set(documented) - set(catalog)
    require(catalog and not (missing or extra),
            f"{label} mismatch. Missing {sorted(missing)}, unexpected {sorted(extra)}")


def rows(document, header, width):
    """One contiguous Markdown table, with distinct keys and explicit cells."""
    lines = document.read_text().splitlines()
    start = lines.index(header)
    divider = [cell.strip() for cell in lines[start + 1].strip("|").split("|")]
    require(len(divider) == width and all(re.fullmatch("-{3,}", c) for c in divider),
            f"Malformed table divider in {document.name}")
    records = {}
    for line in lines[start + 2:]:
        if not line.startswith("|"):
            break
        cells = [c.strip() for c in line.removeprefix("|").removesuffix("|").split("|")]
        require(len(cells) == width and all(cells), f"Malformed row in {document.name} {line}")
        key = cells[0]
        require(key not in records, f"Duplicate {key} in {document.name}")
        records[key] = cells[1:]
    require(records, f"No entries in {document.name}")
    return records


def project_family(name):
    # Compare blocks such as Cohesive.Simulation, not each CLI or subproject.
    return ".".join(name.split(".")[:2])


def check_qualifications(document):
    """Check record shape and revision links without contacting GitHub or inferring results."""
    records = rows(document, "| Scope | SDK | Evals base | Provider and profile | Independent observation and limit |", 5)
    for scope, (sdk, evals, profile, result) in records.items():
        for repo, pin in (("cohesive", sdk), ("cohesive-evals", evals)):
            match = re.fullmatch(
                rf"\[`([0-9a-f]{{7,40}})`\]\(https://github\.com/cohesivesystems/{repo}/commit/([0-9a-f]{{40}})\)", pin)
            require(match and match[2].startswith(match[1]), f"Invalid {repo} revision for {scope}")
        require(profile != "—", f"Missing provider and profile for {scope}")
        require(re.search(r"\[[^]]+\]\(https://[^ )]+\)", result), f"Missing evidence link for {scope}")
    print(f"Checked {len(records)} qualification records.")


def check_matrix(document=LEAN / "PARITY.md"):
    """Check declared layers, local evidence paths and coverage of C# project families."""
    table = rows(document, "| Capability | Status | Profile | C# reference | Lean | Rust | Evidence | Boundary or next check |", 8)
    # Status describes implementation reach. A passing run belongs to a separate,
    # revision-specific record and cannot be inferred from the existence of files.
    layers = {
        "Implemented": (True, True),
        "Partial": (True, True),
        "Reference": (True, False),
        "Study": (True, False),
        "Proposed": (False, False),
        "Unsupported": (False, False),
    }
    same("Parity statuses", layers, rows(document, "| Status | Meaning |", 2))
    check_qualifications(document)
    projects = {project_family(path.stem) for path in (ROOT / "src").glob("Cohesive*/*.csproj")
                if not path.stem.endswith((".Tests", ".TestFixtures", ".Benchmarks"))}
    references = set()
    for key, (status, profile, source, lean, rust, evidence, _) in table.items():
        require(status in layers, f"Unknown status for {key}: {status}")
        require(profile != "—", f"Missing execution profile for {key}")
        require((lean != "—", rust != "—") == layers[status],
                f"{key}: {status} does not match the linked Lean and Rust implementations")
        require(source != "—", f"Missing C# comparison for {key}")
        require(lean == "—" or evidence != "—", f"Missing evidence for {key}")
        for cell, base in zip((source, lean, rust, evidence), (ROOT / "src", LEAN, ROOT / "rust", ROOT)):
            if cell == "—":
                continue
            for item in cell.split(", "):
                link = re.fullmatch(r"\[[^]]+\]\(([^)]+)\)", item)
                require(link, f"Expected a source link for {key}, got {item}")
                name, fragment, anchor = link[1].partition("#")
                path = (document.parent / name).resolve()
                require(path.is_relative_to(base) and path.is_file(), f"Invalid link for {key}: {path}")
                if fragment:
                    # Limit section links to plain headings with unambiguous slugs.
                    headings = re.findall(r"^#{1,6} ([A-Za-z0-9 -]+)$", path.read_text(), re.M)
                    require(path.suffix == ".md" and anchor in {h.lower().replace(" ", "-") for h in headings},
                            f"Invalid heading for {key}: {link[1]}")
                if base == ROOT / "src":
                    project = path.relative_to(base).parts[0]
                    if project.startswith("Cohesive"):
                        references.add(project_family(project))
    same("C# project families", projects, references)
    print(f"Checked {len(table)} capabilities across {len(projects)} C# project families.")


def check_processes():
    # Match the closed node family, including lifecycle metadata. A new node
    # needs a row even if there is no portable interpretation yet.
    directory = ROOT / "src/Cohesive.Processes/IR"
    nodes = [name for path in directory.glob("*.cs")
             for name in re.findall(r"\brecord\s+(\w+)ProcessNode\b\s*:\s*ProcessNode\b",
                                    path.read_text())]
    doc = LEAN / "design/ProcessParity.md"
    table = rows(doc, "| C# node | Lean authoring and IR | Lean reference | Rust execution | Recovery and evidence |", 5)
    same("C# process nodes", nodes, table)

    # A dedicated deployment is named in each test's ignore annotation.
    # Fulfillment's original admission test runs in its own public crash suite.
    source = RECOVERY.read_text()
    cases = re.findall(r'#\[ignore = "requires (?:the )?(Durable\w+) [^"]+"\]\s*async fn (live_\w+)\(', source)
    tests = re.findall(r"async fn (live_\w+)\(", source)
    same("PostgreSQL fixture mappings", tests, ["live_durable_admission", *(test for _, test in cases)])
    same("PostgreSQL evidence", tests, re.findall(r"\blive_\w+\b", doc.read_text()))
    for model, test in cases:
        require((LEAN / f"Examples/{model}.lean").is_file(), f"Missing {model} for {test}")
    print(f"Checked {len(table)} C# node families and {len(tests)} PostgreSQL recovery tests.")
    return cases


def run_postgres(cases):
    sys.path.insert(0, str(ROOT / "rust/examples/fulfillment"))
    from check import qualify, temporary_postgres

    for model, test in cases:
        artifact = ROOT / f"rust/target/{model.lower()}.cohesive"
        require(artifact.is_file(), f"Package {model} with bash rust/package.sh first")
        print(f"{test} using {model}", flush=True)
        with temporary_postgres("postgres:17-alpine") as (url, _):
            qualify("host::postgres::recovery_tests::" + test, url, artifact)
    print(f"Passed {len(cases)} isolated workflow recovery tests.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--postgres", action="store_true", help="Run the packaged durable workflow cases")
    args = parser.parse_args()
    check_matrix()
    cases = check_processes()
    if args.postgres:
        run_postgres(cases)
