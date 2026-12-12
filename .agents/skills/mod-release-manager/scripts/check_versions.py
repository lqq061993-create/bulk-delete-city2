"""Read MarqueeDelete version sources locally. Exit 0 consistent, 1 conflict, 2 invalid."""
import argparse
import json
import re
from pathlib import Path
import xml.etree.ElementTree as ET


def check(root):
    def read(path):
        return (root / path).read_text(encoding="utf-8-sig")

    def one(pattern, path):
        hits = re.findall(pattern, read(path), re.M)
        if len(hits) != 1:
            raise ValueError(f"{path}: expected one version, found {len(hits)}")
        return hits[0]

    versions = {"Mod.cs": one(r'^\s*(?:(?:public|private|internal|static|const|readonly)\s+)*string\s+ModVersion\s*=\s*"([^"]+)"', "Mod.cs")}
    for path in ("mod.json", "ui/mod.json"):
        versions[path] = json.loads(read(path))["version"]
    xml = "Properties/PublishConfiguration.xml"
    nodes = ET.fromstring(read(xml)).findall("ModVersion")
    if len(nodes) != 1:
        raise ValueError(f"{xml}: expected one ModVersion")
    versions[xml] = nodes[0].attrib["Value"]
    if any(not isinstance(v, str) or not v.strip() for v in versions.values()):
        raise ValueError("invalid version")
    default = one(r"""^\s*\[string\]\s*\$PublishVersion\s*=\s*['"]([^'"]+)['"]""",
                  "release_publish.ps1")
    doc = root / "VERSIONING.md"
    dev = re.search(r"当前开发分支为[^0-9\n]*(\d+(?:\.\d+)+)", read("VERSIONING.md")) if doc.exists() else None
    notes = []
    if default != versions["Mod.cs"]:
        notes.append("发布脚本默认值与源码不同，请核实目标发布线")
    if not dev:
        notes.append("未识别文档中的当前开发版")
    elif dev[1] != versions["Mod.cs"]:
        notes.append("文档开发版与源码不同，请复核")
    return dict(sources=versions, consistent=len(set(versions.values())) == 1,
                publish_default=default, documented_dev=dev[1] if dev else None, notes=notes)


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("root", type=Path)
    try:
        report = check(parser.parse_args().root)
    except (OSError, ValueError, KeyError, TypeError, ET.ParseError) as exc:
        parser.error(str(exc))
    print(json.dumps(report, ensure_ascii=False, indent=2))
    raise SystemExit(0 if report["consistent"] else 1)
