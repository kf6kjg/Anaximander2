"""CIEDE2000 and Lab conversion checks. Run: python3 -m unittest discover -s eng/fidelity -p 'test_*.py'"""
import unittest

import numpy as np

from fidcolour import ciede2000, lab_to_srgb, srgb_to_lab

# Sharma, Wu and Dalal (2005), supplementary test data for CIEDE2000: (Lab1, Lab2, published dE00).
SHARMA = [
    ((50, 2.6772, -79.7751), (50, 0, -82.7485), 2.0425), ((50, 3.1571, -77.2803), (50, 0, -82.7485), 2.8615),
    ((50, 2.8361, -74.0200), (50, 0, -82.7485), 3.4412), ((50, -1.3802, -84.2814), (50, 0, -82.7485), 1.0000),
    ((50, -1.1848, -84.8006), (50, 0, -82.7485), 1.0000), ((50, -0.9009, -85.5211), (50, 0, -82.7485), 1.0000),
    ((50, 0, 0), (50, -1, 2), 2.3669), ((50, -1, 2), (50, 0, 0), 2.3669),
    ((50, 2.49, -0.001), (50, -2.49, 0.0009), 7.1792), ((50, 2.49, -0.001), (50, -2.49, 0.0010), 7.1792),
    ((50, 2.49, -0.001), (50, -2.49, 0.0011), 7.2195), ((50, 2.49, -0.001), (50, -2.49, 0.0012), 7.2195),
    ((50, -0.001, 2.49), (50, 0.0009, -2.49), 4.8045), ((50, -0.001, 2.49), (50, 0.0010, -2.49), 4.8045),
    ((50, -0.001, 2.49), (50, 0.0011, -2.49), 4.7461), ((50, 2.5, 0), (50, 0, -2.5), 4.3065),
    ((50, 2.5, 0), (73, 25, -18), 27.1492), ((50, 2.5, 0), (61, -5, 29), 22.8977),
    ((50, 2.5, 0), (56, -27, -3), 31.9030), ((50, 2.5, 0), (58, 24, 15), 19.4535),
    ((50, 2.5, 0), (50, 3.1736, 0.5854), 1.0000), ((50, 2.5, 0), (50, 3.2972, 0), 1.0000),
    ((50, 2.5, 0), (50, 1.8634, 0.5757), 1.0000), ((50, 2.5, 0), (50, 3.2592, 0.3350), 1.0000),
    ((60.2574, -34.0099, 36.2677), (60.4626, -34.1751, 39.4387), 1.2644),
    ((63.0109, -31.0961, -5.8663), (62.8187, -29.7946, -4.0864), 1.2630),
    ((61.2901, 3.7196, -5.3901), (61.4292, 2.2480, -4.9620), 1.8731),
    ((35.0831, -44.1164, 3.7933), (35.0232, -40.0716, 1.5901), 1.8645),
    ((22.7233, 20.0904, -46.6940), (23.0331, 14.9730, -42.5619), 2.0373),
    ((36.4612, 47.8580, 18.3852), (36.2715, 50.5065, 21.2231), 1.4146),
    ((90.8027, -2.0831, 1.4410), (91.1528, -1.6435, 0.0447), 1.4441),
    ((90.9257, -0.5406, -0.9208), (88.6381, -0.8985, -0.7239), 1.5381),
    ((6.7747, -0.2908, -2.4247), (5.8714, -0.0985, -2.2286), 0.6377),
    ((2.0776, 0.0795, -1.1350), (0.9033, -0.0636, -0.5514), 0.9082),
]


class Ciede2000Tests(unittest.TestCase):
    def test_all_34_published_pairs_to_four_decimals(self):
        self.assertEqual(len(SHARMA), 34)
        for first, second, published in SHARMA:
            self.assertAlmostEqual(float(ciede2000(np.array(first), np.array(second))), published, places=4, msg=str((first, second)))

    def test_vectorised_matches_scalar_and_is_symmetric(self):
        first = np.array([pair[0] for pair in SHARMA], dtype=float)
        second = np.array([pair[1] for pair in SHARMA], dtype=float)
        batch = ciede2000(first, second)
        np.testing.assert_allclose(batch, [pair[2] for pair in SHARMA], atol=5e-5)
        np.testing.assert_allclose(batch, ciede2000(second, first), atol=1e-9)

    def test_identical_colours_are_zero(self):
        self.assertEqual(float(ciede2000(np.array([40.0, 10, -20]), np.array([40.0, 10, -20]))), 0.0)


class LabTests(unittest.TestCase):
    def test_known_srgb_values(self):
        lab = srgb_to_lab(np.array([[255, 255, 255], [0, 0, 0], [255, 0, 0], [128, 128, 128]]))
        np.testing.assert_allclose(lab[0], [100, 0, 0], atol=0.01)
        np.testing.assert_allclose(lab[1], [0, 0, 0], atol=1e-6)
        np.testing.assert_allclose(lab[2], [53.2408, 80.0925, 67.2032], atol=0.02)  # sRGB red under D65
        np.testing.assert_allclose(lab[3], [53.585, 0, 0], atol=0.02)

    def test_round_trip(self):
        rgb = np.random.default_rng(1).integers(0, 256, size=(500, 3))
        np.testing.assert_allclose(lab_to_srgb(srgb_to_lab(rgb)), rgb, atol=1e-6)


if __name__ == "__main__":
    unittest.main()
