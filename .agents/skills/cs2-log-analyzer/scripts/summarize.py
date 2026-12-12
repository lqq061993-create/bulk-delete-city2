"""Group log markers locally. Never emit source lines, paths or arbitrary messages."""
import argparse
import collections
import json
import re

RULES = [
    ("exception", r"\b\w*exception\b|异常"),
    ("error", r"\b(?:error|fatal|critical)\b|错误|致命"),
    ("warning", r"\b(?:warn|warning)\b|警告"),
    ("preview_wait", r"waiting for preview|等待预览|其他工具"),
    ("abort", r"\b(?:abort|aborted|cancelled)\b|中断|取消"),
    ("compatibility", r"\bmvid\b|incompatible|不兼容"),
]


def summarize(source):
    rules = [(name, re.compile(pattern, re.I)) for name, pattern in RULES]
    groups = collections.defaultdict(list)
    count = damaged = 0
    for count, line in enumerate(source, 1):
        damaged += int("\ufffd" in line)
        for name, pattern in rules:
            if pattern.search(line):
                row = groups[name]
                if not row:
                    row.extend([0, count, count])
                row[0] += 1
                row[2] = count
    return {"lines": count, "replacement_lines": damaged,
            "markers": {k: dict(count=v[0], first=v[1], last=v[2])
                        for k, v in groups.items()}}


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("log")
    parser.add_argument("--encoding", default="utf-8-sig")
    args = parser.parse_args()
    with open(args.log, encoding=args.encoding, errors="replace") as stream:
        print(json.dumps(summarize(stream), indent=2))
