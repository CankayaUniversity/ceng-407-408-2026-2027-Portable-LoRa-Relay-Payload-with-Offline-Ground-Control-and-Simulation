"""Vaziyet planı koordinatlarını simülasyonun ENU çerçevesine çevirmek için jeodezi yardımcıları.

Plan, ED50 datumunda 3 derecelik Transversal Merkator (TM, dilim orta meridyeni 33°, ölçek 1,
sağa değer 500 000 m) koordinatlarıyla çizilmiş. Zincir:
    TM33 (E, N)  →  ED50 enlem/boylam  →  WGS84 enlem/boylam  →  simülasyon ENU (doğu, kuzey)
Son adım, simülasyondaki GeoReference sınıfıyla (src/RelaySim.Core/Math/GeoReference.cs) aynı
eşitlikleri kullanır; böylece OSM binaları ile plan binaları aynı çerçeveye düşer.
"""
import math

INTERNATIONAL_1924 = (6378388.0, 1 / 297.0)          # ED50 ellipsoid (a, f)
WGS84 = (6378137.0, 1 / 298.257223563)

# ED50 → WGS84 geocentric translation, EPSG:1133 "ED50 to WGS 84 (1)" (European mean), metres.
ED50_TO_WGS84 = (-87.0, -98.0, -121.0)

# Scene ENU origin (scenes/cankaya-campus.json) and the radius used by GeoReference.
SCENE_ORIGIN = (39.8193731, 32.5633509)
GEOREF_RADIUS = 6378137.0


def tm_inverse(easting, northing, ellipsoid, lon0_deg, k0=1.0, false_easting=500000.0):
    """Transverse Mercator grid (E, N) → geodetic (lat, lon) in degrees (Snyder 1987, eq. 8-18…8-25)."""
    a, f = ellipsoid
    e2 = f * (2 - f)
    ep2 = e2 / (1 - e2)
    m = northing / k0
    mu = m / (a * (1 - e2 / 4 - 3 * e2 ** 2 / 64 - 5 * e2 ** 3 / 256))
    e1 = (1 - math.sqrt(1 - e2)) / (1 + math.sqrt(1 - e2))
    phi1 = (mu + (3 * e1 / 2 - 27 * e1 ** 3 / 32) * math.sin(2 * mu)
            + (21 * e1 ** 2 / 16 - 55 * e1 ** 4 / 32) * math.sin(4 * mu)
            + (151 * e1 ** 3 / 96) * math.sin(6 * mu)
            + (1097 * e1 ** 4 / 512) * math.sin(8 * mu))
    c1 = ep2 * math.cos(phi1) ** 2
    t1 = math.tan(phi1) ** 2
    n1 = a / math.sqrt(1 - e2 * math.sin(phi1) ** 2)
    r1 = a * (1 - e2) / (1 - e2 * math.sin(phi1) ** 2) ** 1.5
    d = (easting - false_easting) / (n1 * k0)
    lat = phi1 - (n1 * math.tan(phi1) / r1) * (
        d ** 2 / 2
        - (5 + 3 * t1 + 10 * c1 - 4 * c1 ** 2 - 9 * ep2) * d ** 4 / 24
        + (61 + 90 * t1 + 298 * c1 + 45 * t1 ** 2 - 252 * ep2 - 3 * c1 ** 2) * d ** 6 / 720)
    lon = math.radians(lon0_deg) + (
        d - (1 + 2 * t1 + c1) * d ** 3 / 6
        + (5 - 2 * c1 + 28 * t1 - 3 * c1 ** 2 + 8 * ep2 + 24 * t1 ** 2) * d ** 5 / 120) / math.cos(phi1)
    return math.degrees(lat), math.degrees(lon)


def geodetic_to_ecef(lat_deg, lon_deg, h, ellipsoid):
    a, f = ellipsoid
    e2 = f * (2 - f)
    lat, lon = math.radians(lat_deg), math.radians(lon_deg)
    n = a / math.sqrt(1 - e2 * math.sin(lat) ** 2)
    return ((n + h) * math.cos(lat) * math.cos(lon),
            (n + h) * math.cos(lat) * math.sin(lon),
            (n * (1 - e2) + h) * math.sin(lat))


def ecef_to_geodetic(x, y, z, ellipsoid):
    a, f = ellipsoid
    e2 = f * (2 - f)
    lon = math.atan2(y, x)
    p = math.hypot(x, y)
    lat = math.atan2(z, p * (1 - e2))
    for _ in range(8):
        n = a / math.sqrt(1 - e2 * math.sin(lat) ** 2)
        h = p / math.cos(lat) - n
        lat = math.atan2(z, p * (1 - e2 * n / (n + h)))
    return math.degrees(lat), math.degrees(lon)


def ed50_tm33_to_wgs84(easting, northing, height=1000.0):
    """ED50 / TM33 grid → WGS84 (lat, lon). The height only matters at the millimetre level."""
    lat, lon = tm_inverse(easting, northing, INTERNATIONAL_1924, 33.0)
    x, y, z = geodetic_to_ecef(lat, lon, height, INTERNATIONAL_1924)
    dx, dy, dz = ED50_TO_WGS84
    return ecef_to_geodetic(x + dx, y + dy, z + dz, WGS84)


def wgs84_to_scene_enu(lat, lon, origin=SCENE_ORIGIN):
    """Same equirectangular approximation as GeoReference.ToEnu, metres."""
    lat0, lon0 = origin
    east = math.radians(lon - lon0) * GEOREF_RADIUS * math.cos(math.radians(lat0))
    north = math.radians(lat - lat0) * GEOREF_RADIUS
    return east, north


def fit_similarity(src, dst):
    """Least-squares 2D similarity (scale, rotation, translation) mapping src[i] → dst[i].

    Returns (scale, rotation_rad, tx, ty) for  x' = s·(cos r·x − sin r·y) + tx,
                                               y' = s·(sin r·x + cos r·y) + ty.
    """
    k = len(src)
    if k < 2 or k != len(dst):
        raise ValueError("need at least two point pairs of equal count")
    mu = sum(p[0] for p in src) / k
    mv = sum(p[1] for p in src) / k
    mx = sum(p[0] for p in dst) / k
    my = sum(p[1] for p in dst) / k
    a = b = d = 0.0
    for (u, v), (x, y) in zip(src, dst):
        u -= mu; v -= mv; x -= mx; y -= my
        a += u * x + v * y
        b += u * y - v * x
        d += u * u + v * v
    a /= d
    b /= d
    tx = mx - (a * mu - b * mv)
    ty = my - (b * mu + a * mv)
    return math.hypot(a, b), math.atan2(b, a), tx, ty


def apply_similarity(params, x, y):
    s, r, tx, ty = params
    c, sn = s * math.cos(r), s * math.sin(r)
    return c * x - sn * y + tx, sn * x + c * y + ty
