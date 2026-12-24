"""Compare warm process latency and stdout using two local releases and shared inputs."""
import argparse
from pathlib import Path
from statistics import median
import subprocess
from time import perf_counter_ns


def compare(before, after, name, *args):
    paths = [before / name, after / name]
    samples = [[], []]
    expected = subprocess.check_output([paths[0], *args])
    # Warm both executables. Alternate the order to limit drift.
    for i in [1, 0] + [0, 1, 1, 0] * 15:
        start = perf_counter_ns()
        output = subprocess.check_output([paths[i], *args])
        elapsed = perf_counter_ns() - start
        if output != expected:
            raise ValueError(f"{name} {args} produced different stdout")
        samples[i].append(elapsed)
    print(name, *args)
    for path, values in zip(paths, samples):
        print(f"  {path}  {path.stat().st_size:,} bytes  {median(values[1:]) / 1e6:.3f} ms")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("before", type=Path, help="baseline directory with both release binaries")
    parser.add_argument("after", type=Path, help="candidate directory with both release binaries")
    parser.add_argument("artifacts", type=Path, help="output directory from rust/package.sh")
    options = parser.parse_args()
    compare(options.before, options.after, "cohesive", "inspect", options.artifacts / "fleet.cohesive")
    compare(options.before, options.after, "cohesive-runtime", "computation",
            options.artifacts / "demandclassifier.cohesive", "explain")
