"""Summarize local Git repositories without fetching, exposing paths or listing files."""
import argparse
import json
import subprocess
from pathlib import Path


def inspect(root):
    def git(*args):
        return subprocess.check_output(["git", "--no-optional-locks", "-C", str(root), *args],
                                       stderr=subprocess.PIPE, timeout=30).decode("utf-8", "replace").strip()
    if git("rev-parse", "--show-prefix"):
        raise ValueError("not a worktree root")
    head = git("rev-parse", "--verify", "HEAD")
    branch = git("branch", "--show-current")
    upstream = git("for-each-ref", "--format=%(upstream)", "refs/heads/" + branch) if branch else ""
    data = dict(repo=root.name, branch=branch or "(detached)", sha=head,
                dirty=bool(git("status", "--porcelain", "--untracked-files=normal")),
                upstream=upstream or None, ahead=None, behind=None)
    if upstream:
        try:
            counts = git("rev-list", "--left-right", "--count", "HEAD...@{upstream}")
            data["ahead"], data["behind"] = map(int, counts.split())
        except subprocess.CalledProcessError:
            data["warning"] = "tracking ref unavailable"
    return data


if __name__ == "__main__":
    p = argparse.ArgumentParser()
    p.add_argument("repos", type=Path, nargs="+")
    results = []
    for repo in p.parse_args().repos:
        try:
            results.append(inspect(repo.resolve()))
        except (OSError, ValueError, subprocess.SubprocessError):
            results.append(dict(repo=repo.name, error="cannot read Git worktree with HEAD"))
    print(json.dumps(results, ensure_ascii=False, indent=2))
    raise SystemExit(1 if any("error" in item for item in results) else 0)
