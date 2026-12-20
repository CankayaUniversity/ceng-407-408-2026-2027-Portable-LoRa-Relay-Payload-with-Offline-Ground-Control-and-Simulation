"""Jeodezi yardımcılarının testleri.

Çalıştırma:  python -m unittest discover -s tools/siteplan -p "test_*.py"
"""
import math
import os
import sys
import unittest

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from geodesy import (INTERNATIONAL_1924, WGS84, apply_similarity, ecef_to_geodetic,  # noqa: E402
                     fit_similarity, geodetic_to_ecef, tm_inverse, wgs84_to_scene_enu)


class FitSimilarityTests(unittest.TestCase):
    def test_recovers_known_transform(self):
        truth = (1.0004, math.radians(19.0), -812.5, 431.25)
        src = [(0, 0), (500, 30), (120, 900), (-300, 400), (750, 610)]
        dst = [apply_similarity(truth, x, y) for x, y in src]
        s, r, tx, ty = fit_similarity(src, dst)
        self.assertAlmostEqual(s, truth[0], places=9)
        self.assertAlmostEqual(r, truth[1], places=9)
        self.assertAlmostEqual(tx, truth[2], places=6)
        self.assertAlmostEqual(ty, truth[3], places=6)

    def test_needs_two_points(self):
        with self.assertRaises(ValueError):
            fit_similarity([(0, 0)], [(1, 1)])


class GeodesyTests(unittest.TestCase):
    def test_central_meridian_maps_to_lon0(self):
        _, lon = tm_inverse(500000.0, 4409000.0, INTERNATIONAL_1924, 33.0)
        self.assertAlmostEqual(lon, 33.0, places=9)

    def test_equator_maps_to_zero_latitude(self):
        lat, _ = tm_inverse(500000.0, 0.0, INTERNATIONAL_1924, 33.0)
        self.assertAlmostEqual(lat, 0.0, places=9)

    def test_one_km_east_is_about_one_km(self):
        lat0, lon0 = tm_inverse(500000.0, 4409000.0, WGS84, 33.0)
        lat1, lon1 = tm_inverse(501000.0, 4409000.0, WGS84, 33.0)
        east = math.radians(lon1 - lon0) * 6378137.0 * math.cos(math.radians(lat0))
        self.assertAlmostEqual(east, 1000.0, delta=5.0)
        self.assertAlmostEqual(lat1, lat0, delta=1e-4)

    def test_ecef_round_trip(self):
        x, y, z = geodetic_to_ecef(39.82, 32.56, 1000.0, WGS84)
        lat, lon = ecef_to_geodetic(x, y, z, WGS84)
        self.assertAlmostEqual(lat, 39.82, places=9)
        self.assertAlmostEqual(lon, 32.56, places=9)

    def test_scene_origin_is_zero(self):
        e, n = wgs84_to_scene_enu(39.8193731, 32.5633509)
        self.assertAlmostEqual(e, 0.0, places=9)
        self.assertAlmostEqual(n, 0.0, places=9)


if __name__ == "__main__":
    unittest.main()
