"""Read flat JSON pairs or MarqueeDelete's two literal C# dictionaries."""
import argparse
import json
import re
from collections import Counter
from pathlib import Path

STRING = r'"(?:[^"\\]|\\.)*"'
ENTRY = re.compile(r'\{\s*(' + STRING + r'|m_Settings\.\w+\(.*\))\s*,\s*(' + STRING + r')\s*\},?\s*(?://.*)?')
TOKEN = re.compile(r'\{(?:\w+)(?:,\s*-?\d+)?(?::[^{}]+)?\}|%(?:\d+\$)?[+-]?\d*(?:\.\d+)?[sdfiu]')
TAG = re.compile(r'</?[A-Za-z][\w.-]*(?:[ =][^<>]*)?/?>')


def read_cs(path):
    text = path.read_text(encoding="utf-8-sig")
    classes = re.split(r'(?m)^\s*public sealed class Locale(EN|ZH)\b', text)
    if len(classes) != 5 or set(classes[1::2]) != {"EN", "ZH"}:
        raise ValueError("expected LocaleEN and LocaleZH")
    tables = {}
    for lang, block in zip(classes[1::2], classes[2::2]):
        body = re.search(r'return new Dictionary<string,\s*string>\s*\{(.*?)^\s*\};', block, re.S | re.M)
        if not body:
            raise ValueError(f"unsupported dictionary {lang}")
        rows = []
        for n, line in enumerate(body[1].splitlines(), 1):
            line = line.strip()
            if not line or line.startswith("//"):
                continue
            match = ENTRY.fullmatch(line)
            if not match:
                raise ValueError(f"unsupported {lang} dictionary row {n}")
            k, v = match.groups()
            rows.append((json.loads(k) if k.startswith('"') else k, json.loads(v)))
        tables[lang] = rows
    return tables["EN"], tables["ZH"]


class Pairs(list):
    pass


def read_json(path):
    rows = json.loads(path.read_text(encoding="utf-8-sig"), object_pairs_hook=Pairs)
    if not isinstance(rows, Pairs) or any(not isinstance(v, str) for _, v in rows):
        raise ValueError("expected a flat JSON string dictionary")
    return rows


def signature(text):
    clean = text.replace("{{", "").replace("}}", "").replace("%%", "")
    tokens = TOKEN.findall(clean)
    return (Counter(t for t in tokens if t.startswith("{") or "$" in t),
            [t for t in tokens if t.startswith("%") and "$" not in t])


def check(source, target):
    if not source:
        raise ValueError("empty source dictionary")
    issues = []
    for lang, rows in (("source", source), ("target", target)):
        for key, count in Counter(k for k, _ in rows).items():
            if count > 1:
                issues.append([lang, "duplicate", key])
        for k, value in rows:
            if not value.strip() or "\ufffd" in value:
                issues.append([lang, "empty_or_damaged", k])
    a, b = dict(source), dict(target)
    for key in sorted(a.keys() | b.keys()):
        if key not in a or key not in b:
            issues.append(["target", "missing" if key in a else "extra", key])
            continue
        if signature(a[key]) != signature(b[key]):
            issues.append(["target", "placeholders", key])
        if TAG.findall(a[key]) != TAG.findall(b[key]):
            issues.append(["target", "markup", key])
        if a[key].count("\n") != b[key].count("\n"):
            issues.append(["target", "line_breaks", key])
    return dict(source_keys=len(a), target_keys=len(b), issues=issues)


if __name__ == "__main__":
    p = argparse.ArgumentParser()
    p.add_argument("source", type=Path)
    p.add_argument("target", type=Path, nargs="?")
    args = p.parse_args()
    try:
        pair = (read_json(args.source), read_json(args.target)) if args.target else read_cs(args.source)
        output = check(*pair)
    except (OSError, ValueError) as exc:
        p.error(str(exc))
    print(json.dumps(output, indent=2, ensure_ascii=False))
    raise SystemExit(int(bool(output["issues"])))
