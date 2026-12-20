"""Kampüs vaziyet planının (DXF) katmanlarını listeler.

Kullanım:  python tools/siteplan/inspect_dxf.py scenes/siteplan/cu_vaziyet_plani_2011-02-23.dxf
           [--texts N]       her katmandan en çok N örnek yazı göster (varsayılan 0)
           [--plot out.png --layers "a,b,c"]   seçilen katmanları PNG olarak çiz (matplotlib)
Gerekenler: pip install ezdxf   (çizim için ayrıca matplotlib)

DWG → DXF: DWG sıkıştırılmış bir biçimdir ve doğrudan okunamaz. Dönüştürme bir kez yapılır:
           LibreDWG 0.15 (https://github.com/LibreDWG/libredwg/releases, win64 zip)
           dwg2dxf -y -o cu_vaziyet_plani_2011-02-23.dxf cu_vaziyet_plani_2011-02-23.dwg

Çıktı: çizim birimi ve sınırları, sonra her katman için varlık sayısı (türlere göre), kapalı
polyline sayısı ve kapalı polyline alanlarının en küçük / ortanca / en büyük değeri. Blok
referanslarının (INSERT) içindeki çizgiler de "blok içi" sütununda sayılır, çünkü bu planda
bazı binalar ayrı bloklar olarak yerleştirilmiştir. En sonda büyük bloklar listelenir.
"""
import argparse
import collections
import statistics
import sys

try:
    from ezdxf import recover
except ImportError:
    sys.exit("ezdxf is required: pip install ezdxf")

UNITS = {0: "unitless", 1: "inch", 2: "foot", 4: "mm", 5: "cm", 6: "m"}


def polygon_area(points):
    """Shoelace area of a closed 2D polygon, m² when the drawing is in metres."""
    n = len(points)
    return abs(sum(points[i][0] * points[i - 1][1] - points[i - 1][0] * points[i][1]
                   for i in range(n))) / 2.0


def text_of(e):
    if e.dxftype() == "MTEXT":
        return e.plain_text().replace("\n", " ").strip()
    if e.dxftype() == "TEXT":
        return e.dxf.text.strip()
    return None


def inspect(path, n_texts):
    doc, auditor = recover.readfile(path)
    msp = doc.modelspace()
    h = doc.header
    print(f"file      : {path}")
    print(f"version   : {doc.dxfversion}   recover fixes: {len(auditor.fixes)}, errors: {len(auditor.errors)}")
    print(f"units     : {UNITS.get(h.get('$INSUNITS', 0), h.get('$INSUNITS'))} ($INSUNITS)")
    print(f"extents   : {tuple(round(v, 1) for v in h.get('$EXTMIN', (0, 0, 0))[:2])} .. "
          f"{tuple(round(v, 1) for v in h.get('$EXTMAX', (0, 0, 0))[:2])}")
    print(f"layers    : {len(doc.layers)}   blocks: {len(doc.blocks)}   layouts: {', '.join(doc.layouts.names())}")
    print()

    types = collections.defaultdict(collections.Counter)   # layer -> entity type -> count
    closed_areas = collections.defaultdict(list)            # layer -> areas of closed polylines
    in_blocks = collections.Counter()                       # layer -> entities inside block refs
    texts = collections.defaultdict(list)
    big_blocks = collections.Counter()

    for e in msp:
        layer = e.dxf.layer
        types[layer][e.dxftype()] += 1
        if e.dxftype() == "LWPOLYLINE" and e.closed:
            closed_areas[layer].append(polygon_area([(x, y) for x, y, *_ in e.get_points()]))
        t = text_of(e)
        if t and len(texts[layer]) < n_texts:
            texts[layer].append(t)
        if e.dxftype() == "INSERT":
            block = doc.blocks.get(e.dxf.name)
            if block is None:
                continue
            for v in block:
                in_blocks[v.dxf.layer] += 1
            if len(block) > 100:
                big_blocks[(e.dxf.name, layer, len(block))] += 1

    layers = sorted(set(types) | set(in_blocks),
                    key=lambda name: -(sum(types[name].values()) + in_blocks[name]))
    print(f"{'layer':34} {'total':>6} {'in blk':>6} {'closed':>6}  {'area min/med/max m2':>22}  types")
    for name in layers:
        total = sum(types[name].values())
        areas = closed_areas[name]
        area_txt = (f"{min(areas):.0f}/{statistics.median(areas):.0f}/{max(areas):.0f}" if areas else "")
        top = ", ".join(f"{t} {n}" for t, n in types[name].most_common(4))
        print(f"{name[:34]:34} {total:6} {in_blocks[name]:6} {len(areas):6}  {area_txt:>22}  {top}")
        for t in texts[name]:
            print(f"{'':36}\"{t[:70]}\"")

    if big_blocks:
        print("\nlarge block references (more than 100 entities):")
        for (name, layer, size), n in big_blocks.most_common():
            print(f"  {name[:30]:30} on {layer[:30]:30} {size:6} entities  x{n}")
    return doc


def plot(doc, layers, out):
    import matplotlib
    matplotlib.use("Agg")
    import matplotlib.pyplot as plt
    msp = doc.modelspace()
    colours = plt.rcParams["axes.prop_cycle"].by_key()["color"]
    fig, ax = plt.subplots(figsize=(12, 12))
    for i, layer in enumerate(layers):
        label = layer
        for e in msp.query(f'LINE LWPOLYLINE[layer=="{layer}"]'):
            if e.dxftype() == "LINE":
                xs, ys = [e.dxf.start.x, e.dxf.end.x], [e.dxf.start.y, e.dxf.end.y]
            else:
                p = [(x, y) for x, y, *_ in e.get_points()]
                if e.closed:
                    p.append(p[0])
                xs, ys = zip(*p)
            ax.plot(xs, ys, color=colours[i % len(colours)], lw=0.8, label=label)
            label = None
    ax.set_aspect("equal")
    ax.legend(loc="upper left")
    fig.savefig(out, dpi=110, bbox_inches="tight")
    print(f"\nplot written to {out}")


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("dxf")
    ap.add_argument("--texts", type=int, default=0, help="sample texts to show per layer")
    ap.add_argument("--plot", help="write a PNG of the layers given with --layers")
    ap.add_argument("--layers", default="", help="comma-separated layer names for --plot")
    args = ap.parse_args()
    doc = inspect(args.dxf, args.texts)
    if args.plot:
        plot(doc, [s for s in args.layers.split(",") if s], args.plot)


if __name__ == "__main__":
    main()
