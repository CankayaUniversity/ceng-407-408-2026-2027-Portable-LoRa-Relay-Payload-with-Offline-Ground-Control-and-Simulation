# Campus site plan: what is inside the DWG

Source: `scenes/siteplan/cu_vaziyet_plani_2011-02-23.dwg` (Çankaya University site plan, 23 Feb 2011, AutoCAD 2007 / AC1021).
Converted with LibreDWG 0.15 `dwg2dxf` to `scenes/siteplan/cu_vaziyet_plani_2011-02-23.dxf`. ezdxf reads it in recover mode with 36 automatic fixes and no errors.

Reproduce the listing with:

```
pip install ezdxf
python tools/siteplan/inspect_dxf.py scenes/siteplan/cu_vaziyet_plani_2011-02-23.dxf --texts 2
```

## Summary

| Item | Value |
|---|---|
| Drawing | Landscape project (layouts "A0-500 peyzaj projesi 1/2") |
| Units | Unitless in the header; the coordinate grid shows the drawing is in **metres** |
| Extents | x −221 … 1184, y 48 … 1815 (local drawing coordinates) |
| Size | 215 layers, 188 blocks; 8,691 LINE, 4,694 INSERT, 3,607 LWPOLYLINE, 1,218 MTEXT, 622 HATCH |
| Orientation | Drawing axes are rotated about 18–19° from grid north (survey blocks are inserted at 341°) |

## Useful layers

| Purpose | Layer(s) | Content | Use in the simulation |
|---|---|---|---|
| Spot heights | `kotarazi` | 2,050 block references; the attribute holds the elevation, e.g. `+999.05` (m above sea level) | Terrain model, much denser than SRTM (30 m) |
| Contour lines | `zzz_egriyeni` (lines), `Egri-kot` (labels 1030, 1031 …) | 164 LWPOLYLINE + 29 POLYLINE, 1 m interval near the north entrance | Terrain model |
| Corner / platform heights | `KOSE KOT`, `YAZI` (`+1003.85`, `T. Z. O = ±0` …) | Height labels of building entrances and platforms | Building base heights |
| Control points | `koordinat_3.asama arsa siniri` | 34 parcel corner points: CIRCLE + MTEXT `N: 4 409 426.36 / W: 462 512.09` | Stage 2 transform. `W:` is the easting (Turkish convention Y = east). Values match a TM zone with central meridian 33° (ITRF96 or ED50, to be confirmed) |
| Coordinate grid | `GRID` (lines), `GRIDKOOR` (labels `4 409 400`, `461 900` …) | 100 m grid with labels | Stage 2 transform, second check |
| Building names | `YAZI-notlar`, `YAZI` | "Rektörlük A Blok", "Mühendislik Fakültesi", "Hukuk Fakültesi", "Kütüphane ve Bilgi Merkezi", "Isı Merkezi", "Kongre Merkezi" … | Matching to OSM buildings |
| Roads | `PL-DISYOL`, `z-IC-YOL`, `yol`, `d-yol yap` | Outer road, inner roads, paths | Optional (vehicle routes) |
| Survey drawings | blocks `n242` (layer `plankote 2011 01 17_surucu`, 24,576 entities), `A$C73F60F64` (`plankote 14.09.2010`, 16,451), `333k` (`plankote 10.10.2009 SURUCU cizgi`, 9,647), `arazi egim son` (5,156) | Topographic surveys; slopes, retaining walls and existing building edges, all on one layer per block | Terrain and building edges (needs manual selection) |

## Buildings: no single building layer

The plan is a landscape project, so the buildings are mostly left blank. Their outlines are spread over several places:

| Source | What it has |
|---|---|
| `z_YAPILASMA` | 17 closed polylines (10 larger than 200 m²): new buildings such as the dormitories, the heat centre and the treatment plant; not the academic core |
| Blocks `mühfak2` (layer `d-bina`), `iç mimarlık mimari` (`d-mimari`), `ortak yapi`, `muh toprak hiza blogu`, `kutup toprak hizasi` | Architectural ground-floor plans of a few buildings (Engineering, Interior Architecture, shared block); walls, stairs, doors |
| Survey blocks (`plankote …`) | Existing building edges as loose lines, mixed with slope symbols on the same layer |
| `d-yap` | 94 closed polylines, median area 6 m²: retaining walls, steps and small structures, **not** buildings |

**Consequence for stage 3:** footprints of all campus buildings cannot be read from one layer. Stage 3 should take the closed outlines from `z_YAPILASMA` and the outer walls of the architectural blocks, and keep the OSM footprint for buildings that the site plan does not draw. The spot heights and contours are the most complete data in this file; a terrain model from them would be a good follow-up issue.

## Notes for stage 2

- A first similarity fit of the 34 parcel corners (each label paired with its nearest circle) gives scale 1.004 and rotation 18.4°, but an RMS of 17 m. Some labels are therefore paired with the wrong circle; check the pairs by hand before fitting.
- The grid labels on `GRIDKOOR` (northing `4 409 400` … and easting `461 900` …) give a second, independent set of control points.

## Stage 2 result: site plan → simulation ENU

```
python tools/siteplan/control_points.py scenes/siteplan/cu_vaziyet_plani_2011-02-23.dxf scenes/siteplan/control_points.csv
python tools/siteplan/fit_transform.py scenes/siteplan/control_points.csv scenes/siteplan/transform.json --dxf scenes/siteplan/cu_vaziyet_plani_2011-02-23.dxf --osm scenes/cankaya_kampus_binalar.csv
python -m unittest discover -s tools/siteplan -p "test_*.py"
```

- **Datum:** the grid coordinates are **ED50 / TM33** (3-degree TM, central meridian 33° E, scale 1). Read as ITRF96, every named building lands about 180 m south of its OpenStreetMap position; read as ED50 with the EPSG:1133 shift (−87, −98, −121 m), the offset drops to about 10 m.
- **Pairing:** all 34 labels are paired with their circles. Most labels sit at the same offset from their circle; that offset seeds a grid → plan fit, and every label is then paired by its predicted position (largest miss 0.1 m).
- **Transform** (`scenes/siteplan/transform.json`): scale 1.00082, rotation 19.29°, translation (−432.7, −777.7) m, control-point RMS 0.70 m (largest 1.16 m). The RMS is not zero because the simulation's flat-earth ENU (`GeoReference`) stretches north and east slightly differently; 0.7 m is well inside the size of a building.
- **Check against OSM:** six buildings drawn as closed outlines on `z_YAPILASMA` (Rectorate, Student Affairs, K Block, both dormitories, one unnamed building) match OSM buildings of similar area. Their centres differ from OSM by 10–14 m, on average 4.5 m east and 9.9 m north. This is about the accuracy of OSM footprints traced from aerial images, but part of it may also come from the datum shift parameters; without a GPS check on site it is not known which source is closer to the truth. The site plan is a survey, so stage 3 uses it where it has a building.

## Stage 3 result: building footprints

```
python tools/siteplan/extract_buildings.py scenes/siteplan/cu_vaziyet_plani_2011-02-23.dxf scenes/siteplan/transform.json scenes/cankaya_kampus_binalar.csv scenes/cankaya_kampus_binalar_dwg.csv
```

- **Source:** closed outlines on `z_YAPILASMA`: 17 polylines, 3 smaller than 20 m² skipped, 5 drawn twice (outer and inner line, the larger one kept), so **9 buildings**.
- **Box:** each outline becomes its minimum-area rectangle, since the simulation stores buildings as rotated boxes. Sizes and orientations agree with OSM, e.g. Rectorate 38.1 × 15.7 m at 70.7° (OSM 37.2 × 16.3 m at 71.3°), Male dormitory 73.6 × 16.6 m at 164.2° (OSM 73.5 × 19.7 m at 164.8°).
- **Matching:** 7 outlines match an OSM building within 15 m and take its name and floor count; the mean centre offset OSM − plan is 5.0 m east, −10.1 m north (11.5 m), the same offset as in stage 2. Two outlines have no OSM counterpart and are named from the nearest plan label: **Lojmanlar** (the twin of OSM "İsimsiz yapı 1") and **Atıksu Arıtma Tesisi**.
- **Floor counts:** the plan has no floor labels ("KAT"), so `kat_sayisi` comes only from OSM.
- **Output:** `scenes/cankaya_kampus_binalar_dwg.csv`, same header as `cankaya_kampus_binalar.csv`: the 9 plan buildings (`osm_id` = `siteplan/<n>`) plus the 24 OSM buildings that the plan does not draw (academic core, library, sports centre …), 33 buildings in total. `--plan-only` writes only the 9 plan buildings.
- **Limitation:** the academic core (H, L, M, N, P, R blocks, library) is not drawn as outlines in the plan, so those buildings still come from OSM.
