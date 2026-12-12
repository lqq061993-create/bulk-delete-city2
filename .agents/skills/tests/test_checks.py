"""Offline tests with synthetic fixtures. No network or game installation needed."""
import json
import subprocess as sp
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


class Checks(unittest.TestCase):
    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.tmp = Path(folder.name)

    def write(self, path, text):
        dest = self.tmp / path
        dest.parent.mkdir(parents=True, exist_ok=True)
        dest.write_text(text, encoding="utf-8")
        return dest

    def run_check(self, skill, script, code, *args):
        tool = ROOT / skill / "scripts" / script
        result = sp.run([sys.executable, "-X", "utf8", str(tool), *args],
                        capture_output=True, encoding="utf-8", timeout=30)
        self.assertEqual(result.returncode, code, result.stderr or result.stdout)
        if code != 2:
            return json.loads(result.stdout)
        self.assertIn("error:", result.stderr)

    def test_version_lines(self):
        self.write("Mod.cs", 'public const string ModVersion = "3.0.0";')
        self.write("mod.json", '{"version":"3.0.0"}')
        self.write("ui/mod.json", '{"version":"3.0.0"}')
        self.write("Properties/PublishConfiguration.xml", '<Publish><ModVersion Value="3.0.0"/></Publish>')
        self.write("release_publish.ps1", "[string]$PublishVersion = '2.1.0',")
        self.write("VERSIONING.md", "当前开发分支为 **2.9.0**")
        def run(code):
            return self.run_check("mod-release-manager", "check_versions.py", code, str(self.tmp))
        self.assertEqual(len(run(0)["notes"]), 2)
        self.write("ui/mod.json", '{"version":"2.0.0"}')
        self.assertFalse(run(1)["consistent"])
        self.write("mod.json", "{")
        run(2)

    def test_frames(self):
        base = self.write("a.csv", "\ufeffframe_ms\n10\n20\n20\n15\n")
        new = self.write("b.csv", "frame_ms\n10\n12\n14\n15\n")
        args = ("cs2-performance-audit", "frame_stats.py")
        report = self.run_check(*args, 0, base, new)
        self.assertEqual(report["baseline"]["longest_run"], 2)
        self.assertEqual(report["baseline"]["run_start"], 1)
        self.assertEqual(report["delta"]["p95_ms"], -5)
        self.assertEqual(report["delta"]["over_percentage_points"], -50)
        for bad in ("", "nan", "-1", "inf", "bad"):
            self.run_check(*args, 2, base, self.write("bad.csv", "frame_ms\n"+bad))

    def test_translation(self):
        args = ("game-localization", "check_locale.py")
        source = self.write("en.json", '{"name":"{0} <b>{1}</b>","count":"%d %s"}')
        good = self.write("zh.json", '{"name":"{1} <b>{0}</b>","count":"%d %s"}')
        self.assertEqual(self.run_check(*args, 0, source, good)["issues"], [])
        bad = self.write("bad.json", '{"name":"x","name":"{0}","extra":""}')
        problems = self.run_check(*args, 1, source, bad)["issues"]
        self.assertEqual({r[1] for r in problems},
                         {"empty_or_damaged", "duplicate", "placeholders", "markup", "missing", "extra"})
        swapped = self.write("swap.json", '{"name":"{0} <b>{1}</b>","count":"%s %d"}')
        self.assertIn(["target", "placeholders", "count"], self.run_check(*args, 1, source, swapped)["issues"])
        self.run_check(*args, 2, source, self.write("nested.json", '{"a":{"b":"x"}}'))

    def test_csharp(self):
        args = ("game-localization", "check_locale.py")
        data = "".join("public sealed class Locale"+lang+"\n{\nreturn new Dictionary<string, string>\n"
                       '{\n{ m_Settings.Key(), "X" },\n{ "a", "Y {0}" },\n};\n}\n'
                       for lang in ("EN", "ZH"))
        result = self.run_check(*args, 0, self.write("loc.cs", data))
        self.assertEqual(result["target_keys"], 2)
        self.run_check(*args, 2, self.write("loc.cs", data.replace('"X"', 'dynamicText')))

    def test_video(self):
        args = ("visual-regression-test", "compare_video.py")
        def clip(name, missing=(), rate=30):
            frames = [bytes(96*64) if n in missing else
                      bytes(96*24)+(bytes(8)+bytes([255])*80+bytes(8))*16+bytes(96*24)
                      for n in range(12)]
            path = self.tmp / name
            sp.run(["ffmpeg", "-v", "error", "-f", "rawvideo", "-pix_fmt", "gray",
                    "-s", "96x64", "-r", str(rate), "-i", "pipe:0", "-c:v", "ffv1", str(path)],
                   input=b"".join(frames), check=True, timeout=30)
            return path
        base, new = clip("base.mkv"), clip("new.mkv", (4, 5, 9))
        result = self.run_check(*args, 1, base, new, "--roi", "8", "24", "80", "16")
        self.assertEqual([(i["candidate_start"], i["candidate_end"]) for i in result["intervals"]],
                         [(4, 5), (9, 9)])
        self.run_check(*args, 0, base, new, "--roi", "0", "0", "80", "16")
        self.run_check(*args, 0, base, new, "--start", "1", "6", "--count", "3")
        self.run_check(*args, 2, base, new, "--start", "0", "1")
        self.run_check(*args, 2, base, new, "--roi", "0", "0", "999", "999")
        self.run_check(*args, 2, base, clip("slow.mkv", rate=24))


if __name__ == "__main__":
    unittest.main(verbosity=2)
