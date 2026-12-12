"""Compare frame time CSVs. Standard library only. Indices are zero-based data rows."""
import argparse
import csv
import json
import math
import statistics
from pathlib import Path


def stats(path, column, budget):
    frames = []
    with path.open(encoding="utf-8-sig", newline="") as f:
        rows = csv.DictReader(f)
        if (rows.fieldnames or []).count(column) != 1:
            raise ValueError(f"expected one {column} column")
        for row in rows:
            try:
                ms = float(row[column])
                if not math.isfinite(ms) or ms <= 0 or None in row:
                    raise ValueError
            except (ValueError, TypeError):
                raise ValueError(f"invalid sample at line {rows.line_num}") from None
            frames.append(ms)
    if not frames:
        raise ValueError("no samples")
    n = len(frames)
    ordered = sorted(frames)
    over = run = longest = 0
    start = None
    for i, ms in enumerate(frames):
        run = run + 1 if ms > budget else 0
        over += int(ms > budget)
        if run > longest:
            longest, start = run, i - run + 1
    return dict(samples=n, mean_fps=1000/statistics.mean(frames),
                median_ms=statistics.median(frames), p95_ms=ordered[math.ceil(.95*n)-1],
                p99_ms=ordered[math.ceil(.99*n)-1], max_ms=ordered[-1],
                worst_index=frames.index(ordered[-1]), over_pct=100*over/n,
                longest_run=longest, run_start=start)


if __name__ == "__main__":
    p = argparse.ArgumentParser()
    p.add_argument("baseline", type=Path)
    p.add_argument("candidate", type=Path)
    p.add_argument("--column", default="frame_ms")
    p.add_argument("--budget", type=float, default=1000/60)
    a = p.parse_args()
    if not math.isfinite(a.budget) or a.budget <= 0:
        p.error("budget must be positive and finite")
    try:
        base, new = [stats(path, a.column, a.budget) for path in (a.baseline, a.candidate)]
    except (OSError, ValueError, csv.Error) as exc:
        p.error(str(exc))
    delta = {k: round(new[k]-base[k], 5) for k in ("mean_fps", "median_ms", "p95_ms", "p99_ms", "max_ms")}
    delta["over_percentage_points"] = round(new["over_pct"]-base["over_pct"], 5)
    print(json.dumps(dict(budget_ms=a.budget, baseline=base, candidate=new, delta=delta), indent=2))
