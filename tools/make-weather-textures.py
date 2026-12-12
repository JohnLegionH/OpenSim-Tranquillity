#!/usr/bin/env python3
# Copyright (c) 2026 Legion Builds
#
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

"""
Draws the two precipitation pictures of the weather presets and writes them as JPEG 2000 code streams (.j2c), the
form of the default library's textures:

    WeatherRainSheet.j2c   one soft round clump of thin streaks on a transparent ground
    WeatherSnowSheet.j2c   one soft round clump of a few flakes on a transparent ground

Each is a 1024 x 1024 RGBA picture. A viewer draws a particle as one square, so a picture that fills the square shows
as a box. These do not: the content is placed at random inside a disc, dense in the middle, and the alpha is multiplied
by a smooth round fall-off that reaches exactly zero at 0.42 of the picture's width from the middle, well inside the
edge. Nothing is cut by a straight line and nothing repeats. The picture is the same every run (fixed seeds), so the
files in the repository can be checked against this script.

A viewer draws a falling particle that has the follow-velocity flag as a square whose "up" edge points along the
particle's velocity on screen (LLVOPartGroup::getGeometry in the viewer's llvopartgroup.cpp). The top of the picture is
therefore the front of the fall (the lower end of a streak), and a streak is drawn with its bright head at the top and
its tail fading downwards.

Usage: python make-weather-textures.py <output folder> [--check]
  --check  also reads the files back and prints coverage and size figures
Needs Pillow (with JPEG 2000 support) and numpy.
"""

import math
import os
import sys

import numpy as np
from PIL import Image

SIZE = 1024
CENTRE = (SIZE - 1) / 2.0
REACH = 0.42 * SIZE  # the alpha is exactly zero from this far from the middle (0.84 of the way to the edge)
RAIN_COLOUR = (236, 241, 248)  # light grey-white, not pure white: it is lit by the sky like anything else
SNOW_COLOUR = (252, 253, 255)


def envelope():
    """1 in the middle, falling smoothly (zero slope at both ends) to exactly 0 at REACH, and 0 beyond."""
    y, x = np.mgrid[0:SIZE, 0:SIZE]
    t = np.clip(np.hypot(x - CENTRE, y - CENTRE) / REACH, 0.0, 1.0)
    return (1.0 - t * t) ** 2.5


def over(canvas, ys, xs, patch):
    """Lay a patch over the canvas; alpha adds like layers of paint and never passes 1."""
    region = canvas[ys[0]:ys[-1] + 1, xs[0]:xs[-1] + 1]
    canvas[ys[0]:ys[-1] + 1, xs[0]:xs[-1] + 1] = 1.0 - (1.0 - region) * (1.0 - patch)


def box(x, y, half_w, half_h):
    xs = np.arange(max(0, int(math.floor(x - half_w))), min(SIZE, int(math.ceil(x + half_w)) + 1))
    ys = np.arange(max(0, int(math.floor(y - half_h))), min(SIZE, int(math.ceil(y + half_h)) + 1))
    return xs, ys


def streak(canvas, x, y_top, length, width, peak, tilt):
    """A streak: soft across, bright at the head (top), a short rise and a long fade to the tail; tilt in radians."""
    sigma = width / 2.0
    reach = length / 2.0 + sigma * 3.0 + 2
    cx, cy = x + math.sin(tilt) * length / 2.0, y_top + math.cos(tilt) * length / 2.0
    xs, ys = box(cx, cy, reach, reach)
    if len(xs) == 0 or len(ys) == 0:
        return
    dx = (xs - x)[None, :]
    dy = (ys - y_top)[:, None]
    along = dx * math.sin(tilt) + dy * math.cos(tilt)   # distance down the streak from its head
    across = dx * math.cos(tilt) - dy * math.sin(tilt)
    t = along / length                                    # 0 at the head, 1 at the tail
    profile = np.clip(t / 0.06, 0, 1) * np.clip(1 - t, 0, 1) ** 1.6
    profile = np.where((t < 0) | (t > 1), 0.0, profile)
    over(canvas, ys, xs, peak * np.exp(-0.5 * (across / sigma) ** 2) * profile)


def flake(canvas, x, y, radius, peak):
    """A soft round flake: a bright core with a feathered edge."""
    xs, ys = box(x, y, radius * 1.2, radius * 1.2)
    if len(xs) == 0 or len(ys) == 0:
        return
    d = np.hypot((xs - x)[None, :], (ys - y)[:, None]) / radius
    patch = peak * np.clip(1.0 - np.clip(d - 0.4, 0, None) / 0.6, 0, 1) ** 1.5
    over(canvas, ys, xs, np.where(d <= 1.0, patch, 0.0))


def scatter(rng, count, spread, gap):
    """Random places inside the disc: more of them near the middle (a normal fall-off of width `spread`), none closer
    than `gap` to another, so the picture is irregular and not clumped into blots. Returns a list of (x, y)."""
    points = []
    tries = 0
    while len(points) < count and tries < count * 400:
        tries += 1
        x, y = rng.normal(CENTRE, spread * REACH, 2)
        if math.hypot(x - CENTRE, y - CENTRE) > 0.92 * REACH:
            continue
        if all(math.hypot(x - px, y - py) >= gap for px, py in points):
            points.append((x, y))
    return points


def rain_sheet():
    rng = np.random.default_rng(20261214)
    canvas = np.zeros((SIZE, SIZE), dtype=np.float64)
    # Three kinds, so a clump is not one stamp repeated: a few long bright streaks, more middling ones, and many short
    # faint ones that read as drops further off. All fall along the picture's vertical, give or take a few degrees.
    kinds = [  # (count, length range, width range, peak range)
        (44, (200, 330), (6, 10), (0.80, 1.00)),
        (85, (110, 210), (5, 9), (0.55, 0.80)),
        (120, (60, 130), (4, 7), (0.30, 0.55)),
    ]
    for count, lengths, widths, peaks in kinds:
        for x, y in scatter(rng, count, 0.50, 20):
            streak(canvas, x, y - rng.uniform(0.0, 0.5) * 100, rng.uniform(*lengths), rng.uniform(*widths),
                   rng.uniform(*peaks), math.radians(rng.uniform(-3.0, 3.0)))
    return canvas * envelope()


def snow_sheet():
    rng = np.random.default_rng(20261215)
    canvas = np.zeros((SIZE, SIZE), dtype=np.float64)
    # A few flakes of mixed sizes: the picture is small on screen (about a metre), so each flake is big in it.
    kinds = [  # (count, radius range, peak range)
        (3, (46, 62), (0.85, 1.00)),
        (5, (30, 44), (0.75, 0.95)),
        (6, (16, 28), (0.60, 0.85)),
    ]
    for count, radii, peaks in kinds:
        for x, y in scatter(rng, count, 0.40, 110):
            flake(canvas, x, y, rng.uniform(*radii), rng.uniform(*peaks))
    return canvas * envelope()


def to_image(alpha, colour):
    rgba = np.zeros((SIZE, SIZE, 4), dtype=np.uint8)
    rgba[..., 0], rgba[..., 1], rgba[..., 2] = colour
    rgba[..., 3] = np.clip(np.rint(alpha * 255), 0, 255).astype(np.uint8)
    return Image.fromarray(rgba, "RGBA")


def write(image, path):
    # A raw code stream (no JP2 box), reversible, six resolution levels so a viewer can show it at any discard level.
    image.save(path, "JPEG2000", no_jp2=True, irreversible=False, num_resolutions=6, progression="RPCL")


def main(argv):
    if len(argv) < 2:
        print(__doc__)
        return 2
    out = argv[1]
    os.makedirs(out, exist_ok=True)
    for name, alpha, colour in (("WeatherRainSheet", rain_sheet(), RAIN_COLOUR), ("WeatherSnowSheet", snow_sheet(), SNOW_COLOUR)):
        path = os.path.join(out, name + ".j2c")
        write(to_image(alpha, colour), path)
        print(f"{path}: {os.path.getsize(path)} bytes")
        if "--check" in argv:
            back = np.asarray(Image.open(path).convert("RGBA"))
            a = back[..., 3] / 255.0
            y, x = np.mgrid[0:SIZE, 0:SIZE]
            r = np.hypot(x - CENTRE, y - CENTRE) / (SIZE / 2.0)
            print(f"  read back {back.shape[1]}x{back.shape[0]}, coverage {float((a > 0.05).mean()):.3f}, "
                  f"mean alpha {float(a.mean()):.3f}, highest alpha beyond 0.85 of the radius {float(a[r > 0.85].max()):.3f}, "
                  f"mean alpha in the middle third {float(a[r < 0.33].mean()):.3f}, in the outer third {float(a[(r > 0.5) & (r < 0.85)].mean()):.3f}")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
