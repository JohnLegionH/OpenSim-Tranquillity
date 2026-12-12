#!/usr/bin/env python3
# Copyright (c) 2026 Legion Builds
#
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

"""
Checks the two precipitation pictures that ship in the default texture library: each is one soft round clump, dense in
the middle and fading to nothing well before the edge, with no straight boundary and no pattern that repeats.

Usage: python test-weather-textures.py [folder with WeatherRainSheet.j2c and WeatherSnowSheet.j2c]
The folder defaults to the library's asset folder in this repository. Needs Pillow (with JPEG 2000) and numpy.
"""

import os
import sys
import unittest

import numpy as np
from PIL import Image

HERE = os.path.dirname(os.path.abspath(__file__))
FOLDER = os.path.join(HERE, "..", "Source", "OpenSim.Services.InventoryService", "AppData", "assets", "TexturesAssetSet")


def alpha_of(name):
    image = Image.open(os.path.join(FOLDER, name)).convert("RGBA")
    return np.asarray(image)[..., 3] / 255.0


def radius_grid(size):
    y, x = np.mgrid[0:size, 0:size]
    return np.hypot(x - (size - 1) / 2.0, y - (size - 1) / 2.0) / (size / 2.0)


class SheetShape:
    name = ""

    @classmethod
    def setUpClass(cls):
        cls.alpha = alpha_of(cls.name)
        cls.r = radius_grid(cls.alpha.shape[0])

    def test_is_a_square_picture_with_an_alpha_channel(self):
        self.assertEqual(self.alpha.shape, (1024, 1024))
        self.assertGreater(self.alpha.max(), 0.5)

    def test_nothing_reaches_the_edge_or_the_corners(self):
        # Round clump: the picture is empty beyond 0.85 of the radius to the edge, so no square outline can show.
        self.assertEqual(self.alpha[self.r > 0.85].max(), 0.0)
        for side in (self.alpha[0], self.alpha[-1], self.alpha[:, 0], self.alpha[:, -1]):
            self.assertEqual(side.max(), 0.0)

    def test_the_clump_is_round_not_square(self):
        # A square block would fill its corners as much as its sides at the same distance from the middle. Compare
        # the mass in the quarter-turn directions with that along the diagonals, ring by ring.
        size = self.alpha.shape[0]
        y, x = np.mgrid[0:size, 0:size]
        dx, dy = x - (size - 1) / 2.0, y - (size - 1) / 2.0
        diagonal = np.abs(np.abs(dx) - np.abs(dy)) < 0.15 * np.hypot(dx, dy)
        axis = (np.abs(dx) < 0.15 * np.hypot(dx, dy)) | (np.abs(dy) < 0.15 * np.hypot(dx, dy))
        ring = (self.r > 0.2) & (self.r < 0.7)
        diag_mass = self.alpha[ring & diagonal].sum() / (ring & diagonal).sum()
        axis_mass = self.alpha[ring & axis].sum() / (ring & axis).sum()
        self.assertGreater(diag_mass, 0.0)
        self.assertLess(max(diag_mass, axis_mass) / min(diag_mass, axis_mass), 2.0,
                        f"diagonal {diag_mass:.4f} against axis {axis_mass:.4f}")

    def test_dense_in_the_middle_and_fading_smoothly_outwards(self):
        bands = [self.alpha[(self.r >= lo) & (self.r < lo + 0.15)].mean() for lo in (0.0, 0.15, 0.3, 0.45, 0.6, 0.75)]
        # The middle is a plateau of about the same density (random streaks differ a little band to band); from there
        # on every band is thinner than the one inside it.
        self.assertLess(abs(bands[0] - bands[1]), 0.25 * max(bands[:2]), f"mean alpha by radius band {bands}")
        for inner, outer in zip(bands[1:], bands[2:]):
            self.assertGreater(inner, outer, f"mean alpha by radius band {bands}")
        self.assertGreater(bands[0], 4 * bands[3], f"mean alpha by radius band {bands}")
        self.assertLess(bands[-1], 0.01 * bands[0], f"mean alpha by radius band {bands}")

    def test_no_straight_boundary(self):
        # The outline of everything above a faint alpha must not hold a long straight run along a row or a column.
        mask = self.alpha > 0.02
        for line in list(mask) + list(mask.T):
            run = longest_run(line)
            self.assertLess(run, 0.62 * len(line), "a straight run of picture across the square")
        rows = np.where(mask.any(axis=1))[0]
        cols = np.where(mask.any(axis=0))[0]
        self.assertLess(rows.max() - rows.min(), 0.9 * mask.shape[0])
        self.assertLess(cols.max() - cols.min(), 0.9 * mask.shape[1])

    def test_the_two_halves_are_not_copies(self):
        # No tiling and no mirroring: the left half is not the right half flipped.
        a = self.alpha
        self.assertGreater(np.abs(a[:, :512] - a[:, :511:-1]).mean(), 0.2 * a.mean())


def longest_run(line):
    best = cur = 0
    for v in line:
        cur = cur + 1 if v else 0
        best = max(best, cur)
    return best


class RainSheet(SheetShape, unittest.TestCase):
    name = "WeatherRainSheet.j2c"

    def test_has_many_streaks(self):
        # Streaks are narrow and tall: count the separate columns of picture along the middle row band.
        band = self.alpha[400:624].max(axis=0) > 0.1
        starts = int(((band[1:] == 1) & (band[:-1] == 0)).sum())
        self.assertGreaterEqual(starts, 12)


class SnowSheet(SheetShape, unittest.TestCase):
    name = "WeatherSnowSheet.j2c"

    def test_is_a_few_flakes(self):
        from collections import deque
        mask = self.alpha > 0.15
        seen = np.zeros_like(mask)
        blobs = 0
        for sy, sx in zip(*np.nonzero(mask)):
            if seen[sy, sx]:
                continue
            blobs += 1
            queue = deque([(sy, sx)])
            seen[sy, sx] = True
            while queue:
                y, x = queue.popleft()
                for ny, nx in ((y + 1, x), (y - 1, x), (y, x + 1), (y, x - 1)):
                    if 0 <= ny < mask.shape[0] and 0 <= nx < mask.shape[1] and mask[ny, nx] and not seen[ny, nx]:
                        seen[ny, nx] = True
                        queue.append((ny, nx))
        self.assertTrue(6 <= blobs <= 40, f"{blobs} separate flakes")


if __name__ == "__main__":
    if len(sys.argv) > 1 and os.path.isdir(sys.argv[1]):
        FOLDER = sys.argv.pop(1)
    unittest.main()
