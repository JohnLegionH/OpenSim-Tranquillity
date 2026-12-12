#!/usr/bin/env python3
# Copyright (c) 2026 Legion Builds
#
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

"""
Draws the two precipitation sheets of the weather presets and writes them as JPEG 2000 code streams (.j2c), the
form of the default library's textures:

    WeatherRainSheet.j2c   many thin streaks on a transparent ground
    WeatherSnowSheet.j2c   many soft flakes on a transparent ground

Each is a 1024 x 1024 RGBA picture. Every streak and flake is drawn with its coordinates taken modulo the picture size,
so the picture tiles and the density is the same right up to its edges (no thin border). A viewer shows a particle as
one square, not tiled, so the picture is then faded to nothing over the outer tenth on every side: a streak is never
cut off by the square's edge and no pane edge shows. The picture is the same every run (fixed seeds), so the files in
the repository can be checked against this script.

A viewer draws a falling particle that has the follow-velocity flag as a square whose "up" edge points along the
particle's velocity on screen (LLVOPartGroup::getGeometry in the viewer's llvopartgroup.cpp). The top of the picture is
therefore the front of the fall (the lower end of a streak), and the picture is drawn with a streak's bright head at the
top and its tail fading downwards.

Usage: python make-weather-textures.py <output folder> [--check]
  --check  also reads the files back and prints seam, coverage and size figures
Needs Pillow (with JPEG 2000 support) and numpy.
"""

import math
import os
import sys

import numpy as np
from PIL import Image

SIZE = 1024
RAIN_COLOUR = (236, 241, 248)  # light grey-white, not pure white: it is lit by the sky like anything else
SNOW_COLOUR = (252, 253, 255)


def wrapped_axes(x0, y0, half_w, half_h):
    """Index arrays of a box centred on (x0, y0), wrapped round the picture, and the offsets from the centre."""
    xs = np.arange(int(math.floor(x0 - half_w)), int(math.ceil(x0 + half_w)) + 1)
    ys = np.arange(int(math.floor(y0 - half_h)), int(math.ceil(y0 + half_h)) + 1)
    return xs, ys


def add(canvas, xs, ys, patch):
    """Add a patch with wrap-round, keeping the alpha at most 1 (a streak over a streak stays one picture)."""
    ix = np.mod(xs, SIZE)
    iy = np.mod(ys, SIZE)
    region = canvas[np.ix_(iy, ix)]
    canvas[np.ix_(iy, ix)] = 1.0 - (1.0 - region) * (1.0 - patch)


def streak(canvas, x, y_top, length, width, peak):
    """A streak: soft across, bright at the head (top), fading to nothing at the tail, hard to see at its very tip."""
    sigma = width / 2.0
    xs, ys = wrapped_axes(x, y_top + length / 2.0, sigma * 3.0, length / 2.0 + 2)
    dx = (xs - x)[None, :]
    t = ((ys - y_top) / length)[:, None]  # 0 at the head, 1 at the tail
    across = np.exp(-0.5 * (dx / sigma) ** 2)
    # a short rise at the head, then a long fade: a falling drop's blur is brightest where it is now
    along = np.clip(t / 0.06, 0, 1) * np.clip(1 - t, 0, 1) ** 1.6
    along = np.where((t < 0) | (t > 1), 0.0, along)
    add(canvas, xs, ys, peak * across * along)


def rain_sheet():
    rng = np.random.default_rng(20261212)
    canvas = np.zeros((SIZE, SIZE), dtype=np.float64)
    # Three kinds, so a sheet is not one stamp repeated: a few long bright streaks, more middling ones, and many
    # short faint ones that read as drops further away. Positions are jittered cells, which keeps them apart and
    # even, without an empty band.
    kinds = [  # (cells across, cells down, length range, width range, peak range)
        (6, 5, (230, 330), (7, 11), (0.80, 1.00)),
        (8, 7, (140, 230), (6, 10), (0.55, 0.80)),
        (9, 8, (80, 150), (5, 8), (0.30, 0.55)),
    ]
    for across, down, lengths, widths, peaks in kinds:
        for i in range(across):
            for j in range(down):
                x = (i + rng.uniform(0.1, 0.9)) * SIZE / across
                y = (j + rng.uniform(0.0, 1.0)) * SIZE / down
                streak(canvas, x, y, rng.uniform(*lengths), rng.uniform(*widths), rng.uniform(*peaks))
    return canvas


def flake(canvas, x, y, radius, peak):
    """A soft round flake: a bright core with a feathered edge."""
    xs, ys = wrapped_axes(x, y, radius * 1.6, radius * 1.6)
    d = np.hypot((xs - x)[None, :], (ys - y)[:, None]) / radius
    patch = peak * np.clip(1.0 - np.clip(d - 0.45, 0, None) / 0.55, 0, 1) ** 1.5
    patch = np.where(d <= 1.0, patch, 0.0)
    add(canvas, xs, ys, patch)


def snow_sheet():
    rng = np.random.default_rng(20261213)
    canvas = np.zeros((SIZE, SIZE), dtype=np.float64)
    kinds = [  # (cells across, cells down, radius range, peak range)
        (6, 6, (16, 26), (0.85, 1.00)),
        (9, 9, (9, 15), (0.70, 0.95)),
        (13, 13, (4, 8), (0.50, 0.80)),
    ]
    for across, down, radii, peaks in kinds:
        for i in range(across):
            for j in range(down):
                x = (i + rng.uniform(0.1, 0.9)) * SIZE / across
                y = (j + rng.uniform(0.1, 0.9)) * SIZE / down
                flake(canvas, x, y, rng.uniform(*radii), rng.uniform(*peaks))
    return canvas


EDGE = SIZE // 10


def edge_window():
    """1 inside, falling smoothly to 0 at each edge over the outer tenth."""
    ramp = np.ones(SIZE)
    t = np.linspace(0.0, 1.0, EDGE, endpoint=False)
    rise = 0.5 - 0.5 * np.cos(np.pi * t)
    ramp[:EDGE] = rise
    ramp[-EDGE:] = rise[::-1]
    ramp[0] = 0.0
    ramp[-1] = 0.0
    return ramp[:, None] * ramp[None, :]


def to_image(alpha, colour):
    alpha = alpha * edge_window()
    rgba = np.zeros((SIZE, SIZE, 4), dtype=np.uint8)
    rgba[..., 0], rgba[..., 1], rgba[..., 2] = colour
    rgba[..., 3] = np.clip(np.rint(alpha * 255), 0, 255).astype(np.uint8)
    return Image.fromarray(rgba, "RGBA")


def write(image, path):
    # A raw code stream (no JP2 box), reversible, six resolution levels so a viewer can show it at any discard level.
    image.save(path, "JPEG2000", no_jp2=True, irreversible=False, num_resolutions=6, progression="RPCL")


def seam_figure(alpha):
    """Mean absolute alpha step across the wrap-round seam, against the mean step inside, before the edge fade."""
    seam = np.abs(alpha[:, 0] - alpha[:, -1]).mean() + np.abs(alpha[0, :] - alpha[-1, :]).mean()
    inside = np.abs(np.diff(alpha, axis=1)).mean() + np.abs(np.diff(alpha, axis=0)).mean()
    return seam, inside


def main(argv):
    if len(argv) < 2:
        print(__doc__)
        return 2
    out = argv[1]
    os.makedirs(out, exist_ok=True)
    for name, alpha, colour in (("WeatherRainSheet", rain_sheet(), RAIN_COLOUR), ("WeatherSnowSheet", snow_sheet(), SNOW_COLOUR)):
        path = os.path.join(out, name + ".j2c")
        seam, inside = seam_figure(alpha)
        write(to_image(alpha, colour), path)
        print(f"{path}: {os.path.getsize(path)} bytes")
        if "--check" in argv:
            back = np.asarray(Image.open(path).convert("RGBA"))
            a = back[..., 3] / 255.0
            edge = max(a[0].max(), a[-1].max(), a[:, 0].max(), a[:, -1].max())
            print(f"  read back {back.shape[1]}x{back.shape[0]}, coverage {float((a > 0.05).mean()):.3f}, "
                  f"mean alpha {float(a.mean()):.3f}, highest alpha on the outer pixels {edge:.3f}; before the fade the "
                  f"wrap-round step was {seam:.5f} against {inside:.5f} inside")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
