"""Use local fixtures only. No game files, installation, uploads or switches of real profiles."""
import importlib.util
import json
import subprocess as sp
import sys
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[1]


def script(name, filename):
    folder = ROOT / name
    if not folder.exists():
        folder = next(f.parent for f in ROOT.glob("skill-*/SKILL.md")
                      if f"name: {name}\n" in f.read_text(encoding="utf-8"))
    return folder / "scripts" / filename


def helper():
    spec = importlib.util.spec_from_file_location("local_test", script("cs2-local-test-assistant", "local_test.py"))
    mod = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(mod)
    return mod


class Workflows(unittest.TestCase):
    def setUp(self):
        t = tempfile.TemporaryDirectory()
        self.addCleanup(t.cleanup)
        self.dir = Path(t.name)
        self.m = helper()

    def prepare(self):
        m = self.m
        root = self.dir / "source"
        ui = root / "dist/_ui_stage/Mods" / m.NAME
        ui.mkdir(parents=True)
        (root / "dist/MarqueeDelete.dll").write_bytes(b"new dll")
        for ext in (".mjs", ".css"):
            (ui / (m.NAME+ext)).write_bytes(b"ui")
        home = self.dir / "profile"
        target = home / m.MOD
        target.mkdir(parents=True)
        old = target / "MarqueeDelete.dll"
        old.write_bytes(b"old dll")
        (target / m.MARKER).write_text(m.digest(old))

        def fake(cmd, env=None):
            if cmd == m.STOPPED:
                return
            self.assertEqual(cmd[-1], "install.ps1")
            stage = Path(env["USERPROFILE"]) / m.MOD
            self.assertNotEqual(stage, target)
            stage.mkdir(parents=True)
            dll = stage / "MarqueeDelete.dll"
            dll.write_bytes(b"new dll")
            (stage / m.MARKER).write_text(m.digest(dll))
            (stage / "verification.json").write_text(json.dumps(dict(ModHash=m.digest(dll))))
            for ext in (".mjs", ".css", ".pdb"):
                (stage / (m.NAME+ext)).write_bytes(b"ui")
        return root, home, fake

    def test_backup(self):
        root, home, fake = self.prepare()
        self.m.deploy(root, home, fake)
        self.assertEqual((home/self.m.MOD/"MarqueeDelete.dll").read_bytes(), b"new dll")
        self.assertEqual(next(home.glob("*/previous/MarqueeDelete.dll")).read_bytes(), b"old dll")

    def test_failure_restores(self):
        m = self.m
        root, home, fake = self.prepare()
        with patch.object(m, "verify", side_effect=[None, ValueError("injected")]):
            with self.assertRaisesRegex(ValueError, "injected"):
                m.deploy(root, home, fake)
        self.assertEqual((home/m.MOD/"MarqueeDelete.dll").read_bytes(), b"old dll")

    def test_reject_unknown_install(self):
        root, home, fake = self.prepare()
        (home/self.m.MOD/self.m.MARKER).unlink()
        with self.assertRaises(ValueError):
            self.m.deploy(root, home, fake)
        self.assertEqual((home/self.m.MOD/"MarqueeDelete.dll").read_bytes(), b"old dll")

    def test_bad_ui_or_open_game(self):
        root, home, fake = self.prepare()
        with self.assertRaises(sp.CalledProcessError):
            self.m.deploy(root, home, unittest.mock.Mock(side_effect=sp.CalledProcessError(1, "game")))
        (root/"dist/_ui_stage/Mods/MarqueeDelete/MarqueeDelete.css").write_bytes(b"different")
        with self.assertRaisesRegex(ValueError, "UI artifact"):
            self.m.deploy(root, home, fake)
        self.assertEqual((home/self.m.MOD/"MarqueeDelete.dll").read_bytes(), b"old dll")

    def test_commands_and_logs(self):
        self.assertEqual(self.m.commands("offline", None)[0][-1], "-Offline")
        self.assertEqual(self.m.commands("build", "game")[-1][-3], "tests/run_tests.ps1")
        log = self.dir/"sample.log"
        log.write_text("Exception private-value\n[warning] 中断\n", encoding="utf-8")
        info = self.m.summary(log)
        self.assertEqual(info["matching_lines"]["interrupted"], 1)
        self.assertNotIn("private-value", str(info))

    def test_orm(self):
        from PIL import Image
        paths = []
        for i in (9, 117, 203):
            paths.append(self.dir / (str(i)+".png"))
            Image.new("L", (3, 4), i).save(paths[-1])
        out = self.dir/"material.png"
        cmd = [sys.executable, script("pbr-material-artist", "pack_orm.py"), *paths, out]
        sp.run(cmd, check=True)
        with Image.open(out) as img:
            self.assertEqual(img.getpixel((0, 0)), (9, 117, 203))
        self.assertEqual(sp.run(cmd, capture_output=True).returncode, 2)
        Image.new("L", (4, 4)).save(paths[0])
        cmd[-1] = self.dir/"bad.png"
        self.assertEqual(sp.run(cmd, capture_output=True).returncode, 2)

    def test_repo(self):
        def git(*args):
            sp.run(["git", "-C", self.dir, *args], check=True)
        git("init", "-q")
        git("-c", "user.name=Sample", "-c", "user.email=sample@example.org",
            "-c", "commit.gpgsign=false", "commit", "-qm", "fixture", "--allow-empty")
        cmd = [sys.executable, script("github-project-manager", "repo_status.py"), self.dir]
        self.assertFalse(json.loads(sp.check_output(cmd))[0]["dirty"])
        (self.dir/"private.txt").write_text("data")
        output = sp.check_output(cmd)
        self.assertTrue(json.loads(output)[0]["dirty"])
        self.assertNotIn(b"private.txt", output)


    def test_trailer(self):
        video = self.dir / "clip.mp4"
        music = self.dir / "tone.wav"
        sp.run(["ffmpeg", "-v", "error", "-f", "lavfi", "-i",
                "testsrc2=size=128x96:rate=30:duration=1", str(video)], check=True)
        sp.run(["ffmpeg", "-v", "error", "-f", "lavfi", "-i",
                "sine=frequency=440:duration=0.3", str(music)], check=True)
        plan = self.dir / "shots.json"
        plan.write_text(json.dumps([dict(file=video.name, start=.1, seconds=.5),
                                    dict(file=video.name, start=.6, seconds=.3)]))
        cmd = [sys.executable, script("game-trailer-maker", "cut.py"), plan]
        for name, size, opts in [("wide.mp4", "320x180", ["--music", music]),
                                 ("vertical.mp4", "180x320", [])]:
            output = self.dir / name
            info = json.loads(sp.check_output(cmd+[output, "--size", size, *opts]))
            self.assertEqual(info["frames"], 24)
            self.assertEqual(info["music"], bool(opts))
            self.assertEqual(sp.run(cmd+[output], capture_output=True).returncode, 2)
        plan.write_text(json.dumps([dict(file=video.name, seconds=20)]))
        self.assertEqual(sp.run(cmd+[self.dir/"bad.mp4"], capture_output=True).returncode, 2)

    def test_blender(self):
        from PIL import Image
        cmd = ["blender", "-b", "--factory-startup", "--disable-autoexec"]
        opts = ["--python-exit-code", "1"]
        model = self.dir / "model"
        views = self.dir / "views"
        def run(args):
            proc = sp.run(cmd+args, stdout=sp.PIPE, stderr=sp.STDOUT, timeout=120)
            self.assertEqual(proc.returncode, 0, proc.stdout[-2000:])
        run(opts+["-P", script("cs2-asset-creator", "shelter.py"), "--", model, "--width", "4"])
        for ext in ("glb", "fbx"):
            source = model / ("shelter."+ext)
            operator = "gltf" if ext == "glb" else "fbx"
            code = ("import bpy; from mathutils import Vector; "
                    "bpy.ops.wm.read_factory_settings(use_empty=True); "
                    f"bpy.ops.import_scene.{operator}(filepath={str(source)!r}); "
                    "meshes=[o for o in bpy.context.scene.objects if o.type=='MESH']; "
                    "xs=[(o.matrix_world@Vector(v)).x for o in meshes for v in o.bound_box]; "
                    "assert len(meshes)>40 and abs(max(xs)-min(xs)-4)<0.005")
            run(opts+["--python-expr", code])
        blend = model / "shelter.blend"
        original = blend.read_bytes()
        run([blend, *opts, "-P", script("blender-3d-artist", "studio.py"), "--",
             views, "--size", "192", "--views", "4", "--samples", "2"])
        self.assertEqual(blend.read_bytes(), original)
        self.assertEqual(len(list(views.glob("*.png"))), 4)
        for image in views.glob("*.png"):
            with Image.open(image) as im:
                self.assertEqual(im.size, (192, 192))
                self.assertEqual(im.getchannel("A").getextrema(), (0, 255))
                left, top, right, bottom = im.getbbox()
                self.assertGreater(min(left, top, 192-right, 192-bottom), 0)


if __name__ == "__main__":
    unittest.main(verbosity=2)
