"""Pack three explicit 8-bit grayscale data maps as RGB, without color transforms."""
import argparse
import json
from pathlib import Path
from PIL import Image, ImageChops


def pack(files, output):
    channels = []
    for source in files:
        with Image.open(source) as im:
            if im.mode != "L" or getattr(im, "n_frames", 1) != 1:
                raise ValueError("expected single-frame 8-bit grayscale (L) input")
            channels.append(im.copy())
    if len({im.size for im in channels}) != 1:
        raise ValueError("map dimensions differ")
    if output.suffix.lower() != ".png":
        raise ValueError("output must be a new .png")
    image = Image.merge("RGB", channels)
    with output.open("xb") as f:
        image.save(f, format="PNG")
    with Image.open(output) as saved:
        if saved.mode != "RGB" or ImageChops.difference(image, saved).getbbox():
            raise ValueError("channel verification failed")
    return dict(size=image.size, ranges=dict(zip(("R_ao", "G_roughness", "B_metallic"),
                                                 image.getextrema())), verified=True)


if __name__ == "__main__":
    p = argparse.ArgumentParser()
    for name in ("ao", "roughness", "metallic", "output"):
        p.add_argument(name, type=Path)
    args = p.parse_args()
    try:
        print(json.dumps(pack([args.ao, args.roughness, args.metallic], args.output)))
    except (OSError, ValueError) as error:
        p.error(str(error))
