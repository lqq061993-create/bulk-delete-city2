"""Windows helper for the MarqueeDelete repo. Run 'check' before 'build'/'install'."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import subprocess as sp
import tempfile

NAME = "MarqueeDelete"
BASE = Path("AppData/LocalLow/Colossal Order/Cities Skylines II")
MOD = BASE / "Mods" / NAME
MARKER = ".marqueedelete-owned"
PS = ["pwsh", "-NoProfile", "-NonInteractive"]
STOPPED = PS + ["-Command", "if (Get-Process Cities2 -ErrorAction SilentlyContinue) {exit 1}"]


def digest(file):
    return hashlib.sha256(file.read_bytes()).hexdigest()


def verify(folder, expected):
    marker = (folder / MARKER).read_text(encoding="utf-8-sig").strip().lower()
    evidence = json.loads((folder / "verification.json").read_text(encoding="utf-8-sig"))
    if not (digest(folder / (NAME+".dll")) == marker == str(evidence.get("ModHash")).lower() == expected):
        raise ValueError("DLL, ownership marker or verification hash mismatch")
    for suffix in (".mjs", ".css", ".pdb"):
        if not (folder / (NAME+suffix)).stat().st_size:
            raise ValueError("empty artifact: " + suffix)


def plain(path):
    if path.is_symlink() or (path.exists() and getattr(path.lstat(), "st_file_attributes", 0) & 1024):
        raise ValueError("refusing link or reparse point: " + path.name)


def deploy(root, home, run):
    target = home / MOD
    for folder in (home, *reversed(target.relative_to(home).parents)):
        plain(folder if folder == home else home / folder)
    plain(target)
    had_old = target.exists()
    if had_old:
        plain(target / MARKER)
        plain(target / (NAME+".dll"))
        if not (target / MARKER).is_file() or digest(target / (NAME+".dll")) != (
                target / MARKER).read_text(encoding="utf-8-sig").strip().lower():
            raise ValueError("unowned or altered install; inspect it manually")
    expected = digest(root / "dist" / (NAME+".dll"))
    run(STOPPED)
    work = Path(tempfile.mkdtemp(prefix="MarqueeDelete-test-", dir=home))
    stage = work / MOD
    run(PS + ["-File", "install.ps1"], {"USERPROFILE": str(work)})
    verify(stage, expected)
    for ext in (".mjs", ".css"):
        if digest(stage / (NAME+ext)) != digest(root / "dist/_ui_stage/Mods" / NAME / (NAME+ext)):
            raise ValueError("UI artifact mismatch")
    run(STOPPED)
    target.parent.mkdir(parents=True, exist_ok=True)
    old = work / "previous"
    print("Backup / recovery:", work, flush=True)
    if had_old:
        target.rename(old)
    moved = False
    try:
        stage.rename(target)
        moved = True
        verify(target, expected)
    except BaseException:
        if moved:
            target.rename(work / "failed")
        if had_old and not target.exists():
            old.rename(target)
        raise
    print("Installed SHA256:", expected)


def commands(mode, game):
    if mode == "offline":
        return [PS + ["-File", "tests/run_tests.ps1", "-Offline"]]
    return [PS + ["-File", "tests/verify_version_sync.ps1"],
            ["npm.cmd", "--prefix", "ui", "ci"], ["npm.cmd", "--prefix", "ui", "run", "build"],
            *[PS + ["-File", name, "-GameInstallDir", str(game)] for name in
              ("build.ps1", "tests/verify_cecil.ps1", "tests/run_tests.ps1")]]


def summary(path):
    counts = dict(exception=0, error=0, warning=0, interrupted=0)
    patterns = (r"exception\b|异常", r"\b(error|fatal)\b|错误", r"\bwarn(ing)?\b|警告", r"\baborted\b|中断")
    lines = damaged = 0
    with path.open(encoding="utf-8-sig", errors="replace") as f:
        for lines, line in enumerate(f, 1):
            damaged += int("\ufffd" in line)
            for key, regex in zip(counts, patterns):
                counts[key] += bool(re.search(regex, line, re.I))
    return dict(lines=lines, replacement_lines=damaged, matching_lines=counts)


def main(a):
    home = Path(os.environ.get("USERPROFILE", str(Path.home()))).resolve()
    if a.mode == "logs":
        print(json.dumps(summary(a.log or home / BASE / "Player.log"), indent=2))
        return 0
    root = a.project.resolve()
    game = a.game.resolve() if a.game else None
    full = a.mode != "offline"
    required = ["tests/run_tests.ps1", "tests/verify_version_sync.ps1", "Mod.cs"]
    if full:
        required += ["build.ps1", "ui/package.json", "ui/package-lock.json", "tests/verify_cecil.ps1"]
    if a.mode in ("install", "check"):
        required += ["install.ps1"]
    missing = [f for f in required if not (root/f).is_file()]
    missing += [exe for exe in (["pwsh", "dotnet"] + (["node", "npm.cmd"] if full else []))
                if not shutil.which(exe)]
    if os.name != "nt":
        missing.append("Windows")
    if full and not (game and (game/"Cities2_Data/Managed/Game.dll").is_file()):
        missing.append("--game pointing to game root with Cities2_Data/Managed/Game.dll")
    print(json.dumps({"mode": a.mode, "missing": missing}), flush=True)
    if missing or a.mode == "check":
        return 2 if missing else 0

    env = dict(os.environ, CSII_USERDATAPATH=str(root / "dist/_ui_stage"))
    def run(cmd, extra=None):
        print("Running", cmd, flush=True)
        sp.run(cmd, cwd=root, env={**env, **(extra or {})}, check=True)

    for cmd in commands(a.mode, game):
        run(cmd)
    if a.mode == "install":
        deploy(root, home, run)
    return 0


if __name__ == "__main__":
    p = argparse.ArgumentParser()
    p.add_argument("mode", nargs="?", default="check", choices=["check", "offline", "build", "install", "logs"])
    p.add_argument("--project", type=Path, default=Path(NAME))
    p.add_argument("--game", type=Path)
    p.add_argument("--log", type=Path)
    try:
        raise SystemExit(main(p.parse_args()))
    except (ValueError, OSError, sp.CalledProcessError) as exc:
        p.error(str(exc))
