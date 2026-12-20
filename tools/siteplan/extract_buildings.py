"""Vaziyet planındaki bina sınırlarını simülasyonun kampüs bina CSV biçimine çevirir.

Kullanım:  python tools/siteplan/extract_buildings.py scenes/siteplan/cu_vaziyet_plani_2011-02-23.dxf
                  scenes/siteplan/transform.json scenes/cankaya_kampus_binalar.csv
                  scenes/cankaya_kampus_binalar_dwg.csv  [--layer z_YAPILASMA] [--plan-only]
Gerekenler: pip install ezdxf

Adımlar:
  1. Bina katmanındaki kapalı polyline'lar okunur; 20 m²'den küçükler (kulübe, sembol) atlanır, aynı
     yere iki kez çizilmiş sınırlardan büyüğü tutulur.
  2. Köşeler transform.json ile simülasyon ENU çerçevesine taşınır.
  3. Simülasyonda binalar döndürülmüş kutudur; her sınır en küçük alanlı dikdörtgenine çevrilir
     (merkez, uzun kenar, kısa kenar, uzun eksenin kuzeyden saat yönünde açısı).
  4. Her sınır, merkezi 15 m içinde olan en yakın OSM binasıyla eşleştirilir; adı, İngilizce adı,
     türü ve kat sayısı oradan alınır. Eşleşmeyenler, 40 m içindeki plan yazısının adını
     (YAZI-notlar / YAZI katmanları, ör. "Lojmanlar") ya da yoksa "Bina <n>" adını alır.
  5. Çıktı, cankaya_kampus_binalar.csv ile aynı sütunlara sahiptir. Varsayılan olarak planda
     karşılığı olmayan OSM binaları da olduğu gibi eklenir, böylece kampüs eksiksiz kalır
     (--plan-only verilirse yalnızca plan binaları yazılır).

merkez_x_m / merkez_y_m, OSM CSV'sindeki gibi ENU + (650, 430) m'dir (sahne JSON'undaki not).
"""
import argparse
import csv
import json
import math
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from geodesy import GEOREF_RADIUS, SCENE_ORIGIN, apply_similarity, wgs84_to_scene_enu  # noqa: E402

CSV_ORIGIN_OFFSET = (650.0, 430.0)   # merkez_x_m = east + 650, merkez_y_m = north + 430
# plan labels that describe walls, levels, roads or limits rather than a building
NOT_A_NAME = ("giriş", "duvar", "sınır", "sinir", "tzk", "tk =", "yol", "otopark", "kot", "vaziyet", "kampüs")
COLUMNS = ["osm_id", "ad", "ad_en", "osm_building", "uzunluk_m", "genislik_m", "yon_derece",
           "taban_alani_m2", "cevre_m", "kose_sayisi", "merkez_lat", "merkez_lon",
           "merkez_x_m", "merkez_y_m", "kat_sayisi", "yukseklik_m"]


# ---------- geometry ----------

def polygon_area(points):
    return abs(sum(points[i - 1][0] * points[i][1] - points[i][0] * points[i - 1][1]
                   for i in range(len(points)))) / 2.0


def polygon_perimeter(points):
    return sum(math.dist(points[i - 1], points[i]) for i in range(len(points)))


def convex_hull(points):
    pts = sorted(set(points))
    if len(pts) < 3:
        return pts

    def cross(o, a, b):
        return (a[0] - o[0]) * (b[1] - o[1]) - (a[1] - o[1]) * (b[0] - o[0])

    lower, upper = [], []
    for p in pts:
        while len(lower) >= 2 and cross(lower[-2], lower[-1], p) <= 0:
            lower.pop()
        lower.append(p)
    for p in reversed(pts):
        while len(upper) >= 2 and cross(upper[-2], upper[-1], p) <= 0:
            upper.pop()
        upper.append(p)
    return lower[:-1] + upper[:-1]


def min_area_rectangle(points):
    """Minimum-area enclosing rectangle (rotating calipers over the hull edges).

    Returns (centre_e, centre_n, length, width, bearing_deg): length ≥ width, bearing of the long
    axis clockwise from North in [0, 180), the convention of yon_derece in the campus CSV.
    """
    hull = convex_hull(points)
    best = None
    for i in range(len(hull)):
        (x0, y0), (x1, y1) = hull[i - 1], hull[i]
        theta = math.atan2(y1 - y0, x1 - x0)
        c, s = math.cos(theta), math.sin(theta)
        us = [c * x + s * y for x, y in hull]       # along the edge
        vs = [-s * x + c * y for x, y in hull]      # across the edge
        area = (max(us) - min(us)) * (max(vs) - min(vs))
        if best is None or area < best[0]:
            best = (area, theta, min(us), max(us), min(vs), max(vs))
    _, theta, u0, u1, v0, v1 = best
    c, s = math.cos(theta), math.sin(theta)
    uc, vc = (u0 + u1) / 2, (v0 + v1) / 2
    ce, cn = c * uc - s * vc, s * uc + c * vc
    du, dv = u1 - u0, v1 - v0
    axis = theta if du >= dv else theta + math.pi / 2   # direction of the long side, from East CCW
    bearing = (90.0 - math.degrees(axis)) % 180.0
    return ce, cn, max(du, dv), min(du, dv), bearing


def enu_to_wgs84(east, north, origin=SCENE_ORIGIN):
    """Inverse of GeoReference.ToEnu."""
    lat0, lon0 = origin
    lat = lat0 + math.degrees(north / GEOREF_RADIUS)
    lon = lon0 + math.degrees(east / (GEOREF_RADIUS * math.cos(math.radians(lat0))))
    return lat, lon


# ---------- site plan ----------

def load_transform(path):
    with open(path, encoding="utf-8") as f:
        t = json.load(f)
    return t["scale"], math.radians(t["rotation_deg"]), t["tx_m"], t["ty_m"]


def read_labels(doc, params, layers=("YAZI-notlar", "YAZI")):
    """Name labels of the plan (not height labels such as '+1003.85'), moved to ENU."""
    labels = []
    for ent in doc.modelspace().query("TEXT MTEXT"):
        if ent.dxf.layer not in layers:
            continue
        text = (ent.plain_text() if ent.dxftype() == "MTEXT" else ent.dxf.text)
        text = " ".join(text.split())
        if len(text) < 3 or text[0] in "+-±%" or text[0].isdigit():
            continue
        if any(word in text.lower() for word in NOT_A_NAME):
            continue
        labels.append((text, apply_similarity(params, ent.dxf.insert.x, ent.dxf.insert.y)))
    return labels


def read_outlines(dxf_path, layer, params, min_area):
    from ezdxf import recover
    doc, _ = recover.readfile(dxf_path)
    outlines, small = [], 0
    for ent in doc.modelspace().query(f'LWPOLYLINE[layer=="{layer}"]'):
        if not ent.closed:
            continue
        pts = [apply_similarity(params, x, y) for x, y, *_ in ent.get_points()]
        area = polygon_area(pts)
        if area < min_area:
            small += 1
            continue
        outlines.append(pts)
    # the same building is sometimes drawn twice (outer and inner line): keep the larger one
    outlines.sort(key=polygon_area, reverse=True)
    kept, duplicates = [], 0
    for pts in outlines:
        ce, cn = sum(p[0] for p in pts) / len(pts), sum(p[1] for p in pts) / len(pts)
        if any(math.dist((ce, cn), k[1]) < 5.0 for k in kept):
            duplicates += 1
            continue
        kept.append((pts, (ce, cn)))
    return [k[0] for k in kept], small, duplicates, read_labels(doc, params)


def load_osm(path):
    with open(path, encoding="utf-8-sig") as f:
        rows = list(csv.DictReader(f))
    for r in rows:
        r["_enu"] = wgs84_to_scene_enu(float(r["merkez_lat"]), float(r["merkez_lon"]))
    return rows


def building_row(pts, number, match, label=None):
    ce, cn, length, width, bearing = min_area_rectangle(pts)
    lat, lon = enu_to_wgs84(ce, cn)
    row = {
        "osm_id": f"siteplan/{number}",
        "ad": match["ad"] if match else (label or f"Bina {number}"),
        "ad_en": match["ad_en"] if match else f"Building {number}",
        "osm_building": match["osm_building"] if match else "yes",
        "uzunluk_m": f"{length:.1f}", "genislik_m": f"{width:.1f}", "yon_derece": f"{bearing:.1f}",
        "taban_alani_m2": f"{polygon_area(pts):.1f}", "cevre_m": f"{polygon_perimeter(pts):.1f}",
        "kose_sayisi": str(len(pts)),
        "merkez_lat": f"{lat:.7f}", "merkez_lon": f"{lon:.7f}",
        "merkez_x_m": f"{ce + CSV_ORIGIN_OFFSET[0]:.2f}", "merkez_y_m": f"{cn + CSV_ORIGIN_OFFSET[1]:.2f}",
        "kat_sayisi": match["kat_sayisi"] if match else "",
        "yukseklik_m": match["yukseklik_m"] if match else "",
    }
    return row, (ce, cn)


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("dxf")
    ap.add_argument("transform_json")
    ap.add_argument("osm_csv")
    ap.add_argument("out_csv")
    ap.add_argument("--layer", default="z_YAPILASMA", help="layer with closed building outlines")
    ap.add_argument("--min-area", type=float, default=20.0, help="skip outlines smaller than this, m2")
    ap.add_argument("--match-m", type=float, default=15.0, help="max centre distance to an OSM building, m")
    ap.add_argument("--plan-only", action="store_true", help="do not add OSM buildings missing from the plan")
    args = ap.parse_args()

    params = load_transform(args.transform_json)
    outlines, small, duplicates, labels = read_outlines(args.dxf, args.layer, params, args.min_area)
    osm = load_osm(args.osm_csv)

    rows, used, offsets = [], set(), []
    print(f"layer '{args.layer}': {len(outlines)} building outlines "
          f"({small} smaller than {args.min_area:.0f} m2 skipped, {duplicates} duplicates dropped)")
    print(f"  {'#':>2} {'name':42} {'plan m2':>8} {'OSM m2':>8} {'L x W m':>11} {'brg':>5} {'dE':>6} {'dN':>6}")
    for i, pts in enumerate(outlines, start=1):
        ce, cn, *_ = min_area_rectangle(pts)
        cands = [r for r in osm if r["osm_id"] not in used]
        match = min(cands, key=lambda r: math.dist(r["_enu"], (ce, cn)), default=None)
        if match is not None and math.dist(match["_enu"], (ce, cn)) > args.match_m:
            match = None
        label = None
        if match is None and labels:
            text, pos = min(labels, key=lambda lb: math.dist(lb[1], (ce, cn)))
            label = text if math.dist(pos, (ce, cn)) <= 40.0 else None
        row, _ = building_row(pts, i, match, label)
        rows.append(row)
        de = dn = float("nan")
        if match:
            used.add(match["osm_id"])
            de, dn = match["_enu"][0] - ce, match["_enu"][1] - cn
            offsets.append((de, dn))
        print(f"  {i:2} {row['ad'][:42]:42} {float(row['taban_alani_m2']):8.0f} "
              f"{(match['taban_alani_m2'] if match else '-'):>8} "
              f"{float(row['uzunluk_m']):5.1f}x{float(row['genislik_m']):<5.1f} {float(row['yon_derece']):5.0f} "
              f"{de:6.1f} {dn:6.1f}")

    matched = len(offsets)
    print(f"matched {matched}, unmatched {len(outlines) - matched}")
    if offsets:
        me = sum(o[0] for o in offsets) / matched
        mn = sum(o[1] for o in offsets) / matched
        md = sum(math.hypot(*o) for o in offsets) / matched
        print(f"mean centre offset OSM − plan: dE {me:.1f} m, dN {mn:.1f} m, distance {md:.1f} m")

    if not args.plan_only:
        kept = [r for r in osm if r["osm_id"] not in used]
        for r in kept:
            rows.append({c: r.get(c, "") for c in COLUMNS})
        print(f"added {len(kept)} OSM buildings that the site plan does not draw")

    with open(args.out_csv, "w", newline="", encoding="utf-8-sig") as f:
        w = csv.DictWriter(f, fieldnames=COLUMNS)
        w.writeheader()
        w.writerows(rows)
    print(f"wrote {len(rows)} buildings to {args.out_csv}")


if __name__ == "__main__":
    main()
