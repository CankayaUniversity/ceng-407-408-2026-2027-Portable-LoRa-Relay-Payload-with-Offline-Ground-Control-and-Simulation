"""Kontrol noktalarından vaziyet planı → simülasyon ENU dönüşümünü kestirir.

Kullanım:  python tools/siteplan/fit_transform.py scenes/siteplan/control_points.csv
                  scenes/siteplan/transform.json
                  [--dxf scenes/siteplan/cu_vaziyet_plani_2011-02-23.dxf --osm scenes/cankaya_kampus_binalar.csv]

Plan (x, y) → ENU (doğu, kuzey) için en küçük kareler 2B benzerlik dönüşümü (ölçek, dönme, öteleme):
    E = s·(cos r·x − sin r·y) + tx
    N = s·(sin r·x + cos r·y) + ty
Her kontrol noktasının artığı ve RMS yazdırılır. --dxf ve --osm verilirse, planda kapalı çizgiyle
çizilmiş binaların ağırlık merkezleri ENU'ya taşınır ve en yakın OSM binasıyla karşılaştırılır.
"""
import argparse
import csv
import json
import math
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from geodesy import ED50_TO_WGS84, apply_similarity, fit_similarity, wgs84_to_scene_enu  # noqa: E402


def load_points(path):
    with open(path, encoding="utf-8") as f:
        rows = list(csv.DictReader(f))
    src = [(float(r["dxf_x"]), float(r["dxf_y"])) for r in rows]
    dst = [(float(r["east_m"]), float(r["north_m"])) for r in rows]
    return [r["name"] for r in rows], src, dst


def residuals(params, src, dst):
    out = []
    for (x, y), (e, n) in zip(src, dst):
        pe, pn = apply_similarity(params, x, y)
        out.append(math.hypot(pe - e, pn - n))
    return out


def polygon_centroid(points):
    a = cx = cy = 0.0
    for i in range(len(points)):
        x0, y0 = points[i - 1]
        x1, y1 = points[i]
        cr = x0 * y1 - x1 * y0
        a += cr
        cx += (x0 + x1) * cr
        cy += (y0 + y1) * cr
    return cx / (3 * a), cy / (3 * a), abs(a) / 2


def compare_with_osm(params, dxf_path, osm_csv, layer="z_YAPILASMA", max_distance=40.0):
    from ezdxf import recover
    doc, _ = recover.readfile(dxf_path)
    osm = []
    with open(osm_csv, encoding="utf-8-sig") as f:
        for r in csv.DictReader(f):
            e, n = wgs84_to_scene_enu(float(r["merkez_lat"]), float(r["merkez_lon"]))
            osm.append((r["ad"], e, n, float(r["taban_alani_m2"] or 0)))
    seen = set()
    print(f"\nclosed outlines on layer '{layer}' compared with OSM building centres:")
    print(f"  {'OSM building':40} {'plan m2':>8} {'OSM m2':>8} {'dE':>6} {'dN':>6} {'dist':>6}")
    found = []
    for ent in doc.modelspace().query(f'LWPOLYLINE[layer=="{layer}"]'):
        if not ent.closed:
            continue
        cx, cy, area = polygon_centroid([(x, y) for x, y, *_ in ent.get_points()])
        key = (round(cx), round(cy))
        if area < 100 or key in seen:
            continue
        seen.add(key)
        e, n = apply_similarity(params, cx, cy)
        name, oe, on, oarea = min(osm, key=lambda o: (o[1] - e) ** 2 + (o[2] - n) ** 2)
        d = math.hypot(oe - e, on - n)
        if d <= max_distance:
            found.append((oe - e, on - n))
            print(f"  {name[:40]:40} {area:8.0f} {oarea:8.0f} {oe - e:6.1f} {on - n:6.1f} {d:6.1f}")
    if found:
        me = sum(f[0] for f in found) / len(found)
        mn = sum(f[1] for f in found) / len(found)
        print(f"  mean offset OSM − plan: dE {me:.1f} m, dN {mn:.1f} m ({len(found)} buildings)")


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("control_csv")
    ap.add_argument("out_json")
    ap.add_argument("--dxf", help="site plan DXF, for the OSM comparison")
    ap.add_argument("--osm", help="campus building CSV, for the OSM comparison")
    args = ap.parse_args()

    names, src, dst = load_points(args.control_csv)
    params = fit_similarity(src, dst)
    res = residuals(params, src, dst)
    rms = math.sqrt(sum(r * r for r in res) / len(res))
    s, r, tx, ty = params
    print(f"control points : {len(src)}")
    print(f"scale          : {s:.6f}")
    print(f"rotation       : {math.degrees(r):.4f} deg (counter-clockwise, plan → ENU)")
    print(f"translation    : tx {tx:.3f} m, ty {ty:.3f} m")
    print(f"residuals      : RMS {rms:.3f} m, max {max(res):.3f} m ({names[res.index(max(res))]})")

    result = {
        "description": "Site plan DXF (x, y) to scene ENU (east, north): "
                       "E = s*(cos r*x - sin r*y) + tx, N = s*(sin r*x + cos r*y) + ty",
        "scale": round(s, 8),
        "rotation_deg": round(math.degrees(r), 6),
        "tx_m": round(tx, 4),
        "ty_m": round(ty, 4),
        "rms_m": round(rms, 4),
        "control_points": len(src),
        "datum": "ED50 / TM33 (3-degree Transverse Mercator, central meridian 33E, k0 = 1, "
                 "false easting 500000 m)",
        "datum_shift_to_wgs84_m": list(ED50_TO_WGS84),
        "datum_shift_source": "EPSG:1133 ED50 to WGS 84 (1)",
        "scene_origin": "scenes/cankaya-campus.json (lat 39.8193731, lon 32.5633509)",
    }
    with open(args.out_json, "w", encoding="utf-8") as f:
        json.dump(result, f, indent=2)
        f.write("\n")
    print(f"wrote {args.out_json}")

    if args.dxf and args.osm:
        compare_with_osm(params, args.dxf, args.osm)


if __name__ == "__main__":
    main()
