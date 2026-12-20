"""extract_buildings.py geometri fonksiyonlarının testleri.

Çalıştırma:  python -m unittest discover -s tools/siteplan -p "test_*.py"
"""
import math
import os
import sys
import unittest

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from extract_buildings import enu_to_wgs84, min_area_rectangle, polygon_area  # noqa: E402
from geodesy import wgs84_to_scene_enu  # noqa: E402


def rectangle(ce, cn, length, width, bearing_deg):
    """Corners of a rectangle whose long axis points at bearing_deg (clockwise from North)."""
    b = math.radians(bearing_deg)
    ax, ay = math.sin(b), math.cos(b)          # long axis
    px, py = -ay, ax                           # short axis
    hl, hw = length / 2, width / 2
    return [(ce + sx * hl * ax + sy * hw * px, cn + sx * hl * ay + sy * hw * py)
            for sx, sy in ((1, 1), (-1, 1), (-1, -1), (1, -1))]


class MinAreaRectangleTests(unittest.TestCase):
    def check(self, bearing):
        pts = rectangle(120.0, -45.0, 60.0, 20.0, bearing)
        ce, cn, length, width, brg = min_area_rectangle(pts)
        self.assertAlmostEqual(ce, 120.0, places=6)
        self.assertAlmostEqual(cn, -45.0, places=6)
        self.assertAlmostEqual(length, 60.0, places=6)
        self.assertAlmostEqual(width, 20.0, places=6)
        self.assertAlmostEqual(brg, bearing % 180.0, places=6)

    def test_north_south_building(self):
        self.check(0.0)

    def test_east_west_building(self):
        self.check(90.0)

    def test_rotated_building(self):
        self.check(67.0)
        self.check(164.0)

    def test_bearing_is_folded_into_0_180(self):
        pts = rectangle(0.0, 0.0, 40.0, 10.0, 250.0)
        self.assertAlmostEqual(min_area_rectangle(pts)[4], 70.0, places=6)

    def test_l_shape_gets_enclosing_box(self):
        l_shape = [(0, 0), (30, 0), (30, 10), (10, 10), (10, 25), (0, 25)]
        _, _, length, width, _ = min_area_rectangle(l_shape)
        self.assertAlmostEqual(length * width, 30 * 25, places=6)
        self.assertAlmostEqual(polygon_area(l_shape), 30 * 10 + 10 * 15, places=6)


class EnuInverseTests(unittest.TestCase):
    def test_round_trip(self):
        for e, n in ((0.0, 0.0), (163.5, 34.2), (-588.4, 398.9), (450.0, -620.0)):
            lat, lon = enu_to_wgs84(e, n)
            e2, n2 = wgs84_to_scene_enu(lat, lon)
            self.assertAlmostEqual(e2, e, places=6)
            self.assertAlmostEqual(n2, n, places=6)


if __name__ == "__main__":
    unittest.main()
