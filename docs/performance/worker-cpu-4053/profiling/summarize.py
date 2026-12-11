"""Write compact per-launch and per-partition CSVs from instrumented process logs."""

import argparse
import csv
import json
from pathlib import Path
from statistics import mean, median


def write_csv(path, rows):
    with path.open("w", newline="", encoding="utf8") as stream:
        writer = csv.DictWriter(stream, fieldnames=rows[0], lineterminator="\n")
        writer.writeheader()
        for row in rows:
            writer.writerow({key: f"{value:.4f}" if isinstance(value, float) else value
                             for key, value in row.items()})


parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("output", type=Path)
parser.add_argument("suites", type=Path, nargs="+")
args = parser.parse_args()
launches, partitions = [], []
for suite in args.suites:
    for path in sorted(suite.glob("*-*-*-*.json")):
        run = json.loads(path.read_text())
        base = {"suite": suite.name}
        for key in ("group", "mask", "workers", "engine", "round", "warm", "trials"):
            base[key] = run[key]
        measured = [row for row in run["rows"] if row["trial"] >= 0]
        if len(measured) != run["trials"]:
            raise ValueError(f"Missing measured jobs in {path}")
        elapsed = [row["end"] - row["begin"] for row in measured]
        durations = [[end - start for start, end in zip(row["starts"], row["ends"], strict=True)]
                     for row in measured]
        if any(len(row) != run["workers"] for row in durations):
            raise ValueError(f"Missing worker interval in {path}")
        longest = [max(row) for row in durations]
        outside = [total - long for total, long in zip(elapsed, longest)]
        cold = run["rows"][0]
        launches.append({**base, "parent_ms": median(elapsed), "longest_ms": median(longest),
                         "partition_ms": median(map(median, durations)), "outside_ms": median(outside),
                         "parent_mean_ms": mean(elapsed), "longest_mean_ms": mean(longest),
                         "outside_mean_ms": mean(outside), "cpu_ms_per_job": run["process_cpu_ms_per_job"],
                         "first_job_ms": cold["end"] - cold["begin"]})
        for worker, values in enumerate(zip(*durations)):
            partitions.append({**base, "partition": worker, "mean_ms": mean(values),
                               "median_ms": median(values),
                               "slowest_jobs": sum(row.index(max(row)) == worker for row in durations)})

if not launches:
    raise SystemExit("No process logs found in the supplied suite directories")
args.output.mkdir(exist_ok=True, parents=True)
write_csv(args.output / "kernel-profile.csv", launches)
write_csv(args.output / "partition-profile.csv", partitions)
