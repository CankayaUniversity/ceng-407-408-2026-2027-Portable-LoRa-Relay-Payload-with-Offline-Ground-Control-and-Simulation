"""Vaziyet planındaki 34 arsa köşesini (kontrol noktası) okur ve CSV'ye yazar.

Kullanım:  python tools/siteplan/control_points.py scenes/siteplan/cu_vaziyet_plani_2011-02-23.dxf
                  scenes/siteplan/control_points.csv [--plot kontrol.png]
Gerekenler: pip install ezdxf   (çizim için ayrıca matplotlib)

Katman "koordinat_3.asama arsa siniri": her köşe bir CIRCLE, yanında "N: 4 409 426.36 / W: 462 512.09"
yazan bir MTEXT. W aslında sağa değerdir (doğu). Yazıların çoğu çembere göre aynı ötelemede durur, ama
bazıları kaydırılmış; en yakın çembere bağlamak yanlış eşleşme verir. Bu yüzden önce aynı ötelemedeki
güvenilir çiftlerle plan ↔ grid dönüşümü kestirilir, sonra her yazının koordinatı plana izdüşürülüp
en yakın çembere bağlanır. Çıktıda her noktanın ED50/TM33 grid koordinatı ve simülasyon ENU konumu yer alır.
"""
import argparse
import csv
import math
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from geodesy import (apply_similarity, ed50_tm33_to_wgs84, fit_similarity,  # noqa: E402
                     wgs84_to_scene_enu)

try:
    from ezdxf import recover
except ImportError:
    sys.exit("ezdxf is required: pip install ezdxf")

LAYER = "koordinat_3.asama arsa siniri"
MATCH_TOLERANCE_M = 1.0


def parse_label(text):
    """'N: 4 409 426.36\\nW: 462 512.09' → (easting, northing)."""
    values = {}
    for line in text.replace(" ", "").splitlines():
        if ":" in line:
            key, val = line.split(":", 1)
            values[key.upper()] = float(val)
    return values["W"], values["N"]


def read_points(dxf_path):
    doc, _ = recover.readfile(dxf_path)
    msp = doc.modelspace()
    circles = [(c.dxf.center.x, c.dxf.center.y) for c in msp.query(f'CIRCLE[layer=="{LAYER}"]')]
    labels = []
    for t in msp.query(f'MTEXT[layer=="{LAYER}"]'):
        e, n = parse_label(t.plain_text())
        labels.append((t.dxf.insert.x, t.dxf.insert.y, e, n))
    return circles, labels


def pair_labels(circles, labels):
    """Pair every label with its circle; returns [(dxf_x, dxf_y, grid_e, grid_n, residual_m)]."""
    # 1) The most common label → circle offset identifies the labels that were not moved.
    #    Every label votes for its offset to every circle; the true offset collects the most votes.
    votes = {}
    for x, y, _, _ in labels:
        for cx, cy in circles:
            key = (round(cx - x), round(cy - y))
            votes[key] = votes.get(key, 0) + 1
    ox, oy = max(votes, key=votes.get)
    seed = []
    for x, y, e, n in labels:
        cx, cy = min(circles, key=lambda c: (c[0] - x - ox) ** 2 + (c[1] - y - oy) ** 2)
        if math.hypot(cx - x - ox, cy - y - oy) < 1.5:
            seed.append(((e, n), (cx, cy)))
    if len(seed) < 3:
        raise RuntimeError("could not find enough reliable label/circle pairs")
    # 2) grid → plan transform from the reliable pairs, then pair every label by prediction.
    params = fit_similarity([s[0] for s in seed], [s[1] for s in seed])
    for _ in range(3):
        pairs = []
        for _, _, e, n in labels:
            px, py = apply_similarity(params, e, n)
            cx, cy = min(circles, key=lambda c: (c[0] - px) ** 2 + (c[1] - py) ** 2)
            pairs.append((cx, cy, e, n, math.hypot(cx - px, cy - py)))
        good = [p for p in pairs if p[4] < MATCH_TOLERANCE_M]
        params = fit_similarity([(p[2], p[3]) for p in good], [(p[0], p[1]) for p in good])
    return pairs


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("dxf")
    ap.add_argument("out_csv")
    ap.add_argument("--plot", help="write a PNG showing every label linked to its circle")
    args = ap.parse_args()

    circles, labels = read_points(args.dxf)
    pairs = pair_labels(circles, labels)
    bad = [p for p in pairs if p[4] >= MATCH_TOLERANCE_M]
    print(f"{len(labels)} labels, {len(circles)} circles, {len(pairs) - len(bad)} paired within {MATCH_TOLERANCE_M} m")
    if bad:
        print(f"WARNING: {len(bad)} labels have no circle within {MATCH_TOLERANCE_M} m; they are left out")

    rows = []
    for i, (x, y, e, n, res) in enumerate(sorted(p for p in pairs if p[4] < MATCH_TOLERANCE_M), start=1):
        lat, lon = ed50_tm33_to_wgs84(e, n)
        east, north = wgs84_to_scene_enu(lat, lon)
        rows.append({"name": f"P{i:02d}", "dxf_x": f"{x:.3f}", "dxf_y": f"{y:.3f}",
                     "grid_e": f"{e:.2f}", "grid_n": f"{n:.2f}",
                     "lat": f"{lat:.8f}", "lon": f"{lon:.8f}",
                     "east_m": f"{east:.3f}", "north_m": f"{north:.3f}"})
    with open(args.out_csv, "w", newline="", encoding="utf-8") as f:
        w = csv.DictWriter(f, fieldnames=list(rows[0]))
        w.writeheader()
        w.writerows(rows)
    print(f"wrote {len(rows)} control points to {args.out_csv}")

    if args.plot:
        import matplotlib
        matplotlib.use("Agg")
        import matplotlib.pyplot as plt
        fig, ax = plt.subplots(figsize=(10, 10))
        ax.plot([c[0] for c in circles], [c[1] for c in circles], "o", color="tab:red", ms=4, label="circle")
        for lx, ly, e, n in labels:
            cx, cy = next((p[0], p[1]) for p in pairs if (p[2], p[3]) == (e, n))
            ax.plot([lx, cx], [ly, cy], "-", color="tab:blue", lw=0.7)
            ax.plot(lx, ly, "+", color="tab:blue", ms=5)
        ax.set_aspect("equal")
        ax.legend()
        ax.set_title("Parcel corner labels (+) linked to their circles (o)")
        fig.savefig(args.plot, dpi=110, bbox_inches="tight")
        print(f"plot written to {args.plot}")


if __name__ == "__main__":
    main()
