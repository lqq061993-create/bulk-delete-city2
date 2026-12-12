"""Compare aligned local clips by luminance. Needs FFmpeg, ffprobe and numpy."""
import argparse
import json
import subprocess as sp
from contextlib import contextmanager
from pathlib import Path

import numpy as np


def probe(path):
    if not path.is_file():
        raise ValueError("expected local clip")
    cmd = ["ffprobe", "-v", "error", "-select_streams", "v:0", "-show_entries",
           "stream=width,height:frame=best_effort_timestamp_time", "-of", "json", str(path.resolve())]
    info = json.loads(sp.check_output(cmd))
    vid = info["streams"][0]
    times = np.array([float(f["best_effort_timestamp_time"]) for f in info["frames"]])
    if not len(times) or not np.isfinite(times).all() or np.any(np.diff(times) <= 0):
        raise ValueError("missing or non-monotone timestamps")
    return (vid["width"], vid["height"]), times


@contextmanager
def decode(path, start, count, roi):
    x, y, w, h = roi
    filters = f"trim=start_frame={start}:end_frame={start+count},format=gray,crop={w}:{h}:{x}:{y}"
    cmd = ["ffmpeg", "-nostdin", "-v", "error", "-xerror", "-noautorotate",
           "-i", str(path.resolve()), "-map", "0:v:0", "-vf", filters,
           "-fps_mode", "passthrough", "-f", "rawvideo", "-pix_fmt", "gray", "pipe:1"]
    proc = sp.Popen(cmd, stdout=sp.PIPE)
    try:
        yield proc.stdout
        if proc.stdout.read(1) or proc.wait():
            raise ValueError("unexpected frame count or decoding failure")
    finally:
        proc.stdout.close()
        if proc.poll() is None:
            proc.kill()
        proc.wait()


def compare(a):
    (width, height), t1 = probe(a.baseline)
    size, t2 = probe(a.candidate)
    if (width, height) != size:
        raise ValueError("frame dimensions differ")
    roi = a.roi or (0, 0, width, height)
    x, y, w, h = roi
    if min(x, y) < 0 or min(w, h) < 1 or x+w > width or y+h > height:
        raise ValueError("invalid ROI")
    i, j = a.start
    n1, n2 = len(t1)-i, len(t2)-j
    if a.count is None and n1 != n2:
        raise ValueError("unequal lengths: specify --count for an explicit common interval")
    n = n1 if a.count is None else a.count
    if min(i, j) < 0 or not 0 < n <= min(n1, n2):
        raise ValueError("invalid start or count")
    drift = abs((t1[i:i+n]-t1[i])-(t2[j:j+n]-t2[j]))
    if drift.max() > 0.002001:
        raise ValueError("timestamp drift exceeds 2 ms; align clips first")
    ranges = []
    peak = 0.0
    with decode(a.baseline, i, n, roi) as left, decode(a.candidate, j, n, roi) as right:
        for k in range(n):
            frames = [np.frombuffer(f.read(w*h), dtype=np.uint8) for f in (left, right)]
            if any(f.size != w*h for f in frames):
                raise ValueError("truncated frame")
            diff = np.abs(frames[0].astype(np.int16)-frames[1])
            ratio = np.count_nonzero(diff >= a.pixel) / (w*h)
            peak = max(peak, ratio)
            if ratio < a.ratio:
                continue
            if not ranges or ranges[-1]["candidate_end"] != j+k-1:
                ranges.append(dict(baseline_start=i+k, candidate_start=j+k,
                                   start_pts_s=float(t2[j+k]), peak_ratio=0))
            row = ranges[-1]
            row.update(candidate_end=j+k, baseline_end=i+k, end_pts_s=float(t2[j+k]))
            if ratio > row["peak_ratio"]:
                row.update(peak_ratio=ratio, candidate_peak=j+k)
    return dict(frames=n, start=a.start, roi=roi, pixel=a.pixel, ratio=a.ratio,
                max_changed_fraction=peak, intervals=ranges)


if __name__ == "__main__":
    p = argparse.ArgumentParser()
    p.add_argument("baseline", type=Path)
    p.add_argument("candidate", type=Path)
    p.add_argument("--start", type=int, nargs=2, default=[0, 0], metavar=("BASE", "NEW"))
    p.add_argument("--count", type=int)
    p.add_argument("--roi", type=int, nargs=4, metavar=("X", "Y", "W", "H"))
    p.add_argument("--pixel", type=int, default=24)
    p.add_argument("--ratio", type=float, default=.03)
    args = p.parse_args()
    if not 1 <= args.pixel <= 255 or not 0 < args.ratio <= 1:
        p.error("invalid thresholds")
    try:
        report = compare(args)
    except (OSError, ValueError, KeyError, IndexError, sp.CalledProcessError) as exc:
        p.error(str(exc))
    print(json.dumps(report, indent=2))
    raise SystemExit(int(bool(report["intervals"])))
