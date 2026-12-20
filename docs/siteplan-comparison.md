# Site plan buildings vs OpenStreetMap buildings

Two scenes with the same terrain, nodes and settings; only the building file differs:

| Scene | Building file | Buildings |
|---|---|---|
| `scenes/cankaya-campus.json` | `cankaya_kampus_binalar.csv` (OpenStreetMap) | 31 |
| `scenes/cankaya-campus-siteplan.json` | `cankaya_kampus_binalar_dwg.csv` (site plan + OSM, made by `tools/siteplan/extract_buildings.py`) | 33 |

The site plan scene takes 9 buildings from the 2011 site plan: 7 replace their OSM counterpart (both dormitories, K Block, Rectorate, Student Affairs, gatehouse, one unnamed building), 2 are new (Lojmanlar, wastewater treatment plant). The other 24 buildings, including the whole academic core, are the same OSM buildings in both scenes. The plan buildings lie 10–14 m from their OSM position (see `docs/siteplan-layers.md`).

Open the site plan scene with:

```
dotnet run --project src/RelaySim.App -- --scene scenes/cankaya-campus-siteplan.json
```

## Scenario 1: default full flight

Node A (−310, 10) m, Node B (250, 25) m, "Tam görev", 70 s of simulated time, wind 3 m/s from 270°.

| | OSM scene | Site plan scene |
|---|---|---|
| Direct A–B (FR4 at launch) | margin −14.4 dB, blocked by 4 buildings, diffraction 55.8 dB | margin −14.4 dB, blocked by 4 buildings, diffraction 55.8 dB |
| A–B averaged margin | −13.9 dB | −13.9 dB |
| Launch time | 2.2 s | 2.2 s |
| Relay position (E, N, U) | (−40, −70, 71) m | (−40, −70, 71) m |
| Relay margins A / B | 48.2 / 47.2 dB | 48.2 / 47.2 dB |
| Time to target | 53.3 s | 53.3 s |
| Ground-reachable point | Library roof, margin A 9.0 / B 31.4 dB (degraded) | Library roof, margin A 16.2 / B 31.4 dB (degraded) |

The direct link crosses the academic core, which the site plan does not draw, so the launch decision and the relay position are the same. The only change is the library roof: its margin to Node A rises from 9.0 to 16.2 dB, most likely because K Block, which lies 13 m away from its OSM position in the site plan, no longer stands as deep in the path from Node A to the roof. The B side stays at 31.4 dB, and the point is still marked as degraded.

OSM scene:

![OSM scene](img/siteplan-compare-osm.png)

Site plan scene:

![Site plan scene](img/siteplan-compare-siteplan.png)

## Scenario 2: link across the Lojmanlar building

Node A (−588, 330) m, Node B (−588, 480) m, 150 m apart. The line passes through the Lojmanlar building, which exists only in the site plan.

| | OSM scene | Site plan scene |
|---|---|---|
| Direct A–B | line of sight, 88 % of the first Fresnel zone clear, margin 56.8 dB | blocked by 1 building, diffraction 21.5 dB, applied obstacle loss 14.0 dB, margin 42.8 dB |
| A–B averaged margin | 58.9 dB | 45.0 dB |
| Launch | no launch, link sufficient | no launch, link sufficient |

The site plan adds a building that OSM does not have, and the model sees it: the link loses 14 dB. The link is short, so it is still far above the 10 dB launch threshold.

## Conclusion

- The site plan scene loads without changes to the loader, and all buildings stand on the terrain (`tests/RelaySim.Core.Tests/SitePlanSceneTests.cs`).
- For the default scenario the result is unchanged, because the academic core is still OSM. The site plan matters where it adds or moves buildings: the library roof margin (+7.2 dB) and links near the staff housing (−14 dB).
- The plan positions differ from OSM by about 11 m. Which one is closer to reality can only be decided with a GPS measurement on site; the campus RF measurements planned for CENG 408 can record a few building corners for this.
