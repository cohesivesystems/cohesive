"""Compare the local SQL renderer to a trusted Git revision with the same Rust toolchain."""
import argparse
from pathlib import Path
from statistics import median
import subprocess
import tempfile

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[1]


def build(directory, revision=None):
    """Compile just the SQL module, once for timing and once for allocation counts."""
    (directory / "sql").mkdir(parents=True)
    (directory / "main.rs").write_bytes((HERE / "sql.rs").read_bytes())
    if revision is None:
        paths = [Path("rust/src/sql.rs"), *(p.relative_to(ROOT) for p in (ROOT / "rust/src/sql").rglob("*.rs"))]
    else:
        paths = map(Path, subprocess.check_output(
            ["git", "ls-tree", "-r", "--name-only", revision, "--", "rust/src/sql.rs", "rust/src/sql"],
            cwd=ROOT, text=True).splitlines())
    for path in paths:
        target = directory / path.relative_to("rust/src")
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes((ROOT / path).read_bytes() if revision is None else subprocess.check_output(
            ["git", "show", f"{revision}:{path}"], cwd=ROOT))
    for binary, flags in (("time", []), ("count", ["--cfg", "count"])):
        subprocess.run(["rustc", "-O", "--edition=2024", "-A", "dead_code", "-A", "unused_imports",
                        *flags, "main.rs", "-o", binary], cwd=directory, check=True)


def rows(binary):
    return dict(line.split("\t", 1) for line in subprocess.check_output([binary], text=True).splitlines())


def compare(before, after):
    counts = [rows(d / "count") for d in (before, after)]
    if counts[0].keys() != counts[1].keys():
        raise ValueError("Benchmark cases differ")
    allocations = {}
    for case in counts[0]:
        old, new = (report[case].split("\t", 2) for report in counts)
        if old[2] != new[2]:
            raise ValueError(f"{case} changed SQL or parameter order")
        allocations[case] = f"{old[0]}+{old[1]} -> {new[0]}+{new[1]}"
    samples = {d: [] for d in (before, after)}
    for _ in range(3):
        for d in (before, after, after, before):
            samples[d].append(rows(d / "time"))
    print("case                    before us    after us     gain    allocations + reallocations")
    for case, changes in allocations.items():
        old, new = (median(float(run[case]) for run in runs) for runs in samples.values())
        print(f"{case:22} {old:10.3f}  {new:10.3f}  {old/new:6.2f}x    {changes}")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("baseline", help="Trusted commit containing the SQL DSL")
    args = parser.parse_args()
    subprocess.run(["rustc", "--version"], check=True)
    with tempfile.TemporaryDirectory() as work:
        base, current = Path(work) / "base", Path(work) / "current"
        build(base, args.baseline)
        build(current)
        compare(base, current)
