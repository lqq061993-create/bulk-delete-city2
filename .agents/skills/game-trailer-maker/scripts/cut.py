"""Make a silent or music-backed MP4 from a local JSON shot list, without cropping."""
import argparse
import json
import os
import shutil
from pathlib import Path
import subprocess as sp
import tempfile


def probe(path):
    if not path.is_file():
        raise ValueError("missing local media: " + path.name)
    return json.loads(sp.check_output(["ffprobe", "-v", "error", "-show_entries",
        "stream=codec_type,width,height,duration,nb_frames:format=duration", "-of", "json", str(path)]))


def render(a):
    plan = a.shots.resolve()
    out = a.output.absolute()
    if out.exists() or out.suffix.lower() != ".mp4":
        raise ValueError("select a new .mp4")
    shots = json.loads(plan.read_text(encoding="utf-8-sig"))
    if not isinstance(shots, list) or not shots or len(shots) > 40:
        raise ValueError("expected 1 to 40 shots")
    w, h = map(int, a.size.split("x"))
    if any(x % 2 or not 64 <= x <= 4096 for x in (w, h)):
        raise ValueError("expected even dimensions between 64 and 4096")
    fps = a.fps
    cmd = ["ffmpeg", "-v", "error", "-nostdin", "-n", "-xerror"]
    filters, labels, total = [], [], 0
    for i, shot in enumerate(shots):
        src = (plan.parent / shot["file"]).resolve()
        info = probe(src)
        vid = next((s for s in info["streams"] if s["codec_type"] == "video"), None)
        if not vid:
            raise ValueError(f"shot {i+1}: video required")
        limit = float(vid.get("duration", info["format"].get("duration")))
        start, seconds = float(shot.get("start", 0)), float(shot["seconds"])
        if not (0 <= start < limit and 1/fps <= seconds <= limit-start+1e-6):
            raise ValueError(f"shot {i+1}: invalid range")
        count = round(seconds*fps)
        total += count
        cmd += ["-ss", str(start), "-t", str(seconds), "-i", str(src)]
        filters.append(f"[{i}:v:0]setpts=PTS-STARTPTS,scale={w}:{h}:force_original_aspect_ratio=decrease"
                       f":force_divisible_by=2,pad={w}:{h}:(ow-iw)/2:(oh-ih)/2,setsar=1,"
                       f"fps={fps},format=yuv420p,tpad=stop_mode=clone:stop_duration=0.1,"
                       f"trim=end_frame={count},setpts=N/({fps}*TB)[v{i}]")
        labels.append(f"[v{i}]")
    filters.append("".join(labels)+f"concat=n={len(shots)}:v=1:a=0[cut]")
    if a.music:
        music = a.music.resolve()
        if not any(s["codec_type"] == "audio" for s in probe(music)["streams"]):
            raise ValueError("audio stream required")
        cmd += ["-stream_loop", "-1", "-i", str(music)]
    cmd += ["-filter_complex", ";".join(filters), "-map", "[cut]", "-c:v", "libx264",
            "-crf", "18", "-pix_fmt", "yuv420p", "-r", str(fps), "-movflags", "+faststart"]
    if a.music:
        fade = min(.5, total/fps)
        cmd += ["-map", f"{len(shots)}:a:0", "-c:a", "aac", "-af",
                f"afade=t=out:st={total/fps-fade}:d={fade}", "-t", str(total/fps)]
    else:
        cmd.append("-an")
    with tempfile.TemporaryDirectory(dir=out.parent) as temp:
        staged = Path(temp) / "cut.mp4"
        sp.run(cmd+[str(staged)], check=True)
        result = probe(staged)
        video = next(s for s in result["streams"] if s["codec_type"] == "video")
        if (video["width"], video["height"], int(video["nb_frames"])) != (w, h, total):
            raise ValueError("rendered size or frame count mismatch")
        if any(s["codec_type"] == "audio" for s in result["streams"]) != bool(a.music):
            raise ValueError("audio stream mismatch")
        # The temporary file shares the output filesystem. Link without overwriting.
        try:
            os.link(staged, out)
        except FileExistsError:
            raise
        except OSError:
            with staged.open("rb") as src, out.open("xb") as dst:
                shutil.copyfileobj(src, dst)
    print(json.dumps(dict(shots=len(shots), frames=total, duration=total/fps, size=[w, h], music=bool(a.music))))


if __name__ == "__main__":
    p = argparse.ArgumentParser()
    p.add_argument("shots", type=Path)
    p.add_argument("output", type=Path)
    p.add_argument("--size", default="1920x1080")
    p.add_argument("--fps", type=int, choices=(24, 25, 30, 50, 60), default=30)
    p.add_argument("--music", type=Path)
    try:
        render(p.parse_args())
    except (OSError, ValueError, KeyError, TypeError, sp.CalledProcessError) as exc:
        p.error(str(exc))
