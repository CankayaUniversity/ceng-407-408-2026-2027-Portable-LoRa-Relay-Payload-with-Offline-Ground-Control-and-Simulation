# Simülasyon Platformu Mimarisi

```
                       ┌──────────────────────── RelaySim.App (WPF) ────────────────────────┐
                       │  SceneRenderer (Helix Toolkit)   LiveCharts (OxyPlot)   Kontroller │
                       │            ▲ Snapshot okuma (UI thread, CompositionTarget)         │
                       └────────────┼───────────────────────────────────────────────────────┘
                                    │
 ┌──────────────────────────── RelaySim.Core ─────────────────────────────────────────────┐
 │ SimulationEngine (arka plan thread, 500 Hz, 1× duvar saatine kilitli)                  │
 │   ├─ WindModel → FlightController (çift PID) → QuadrotorDynamics + Rk4Integrator       │
 │   ├─ ArrivalMonitor (varış, hover, hedefe varış süresi)                                │
 │   ├─ ChannelTableGenerator → PropagationModel (Slab Method, path loss, anten) ~5 Hz    │
 │   └─ CsvLogger (flight.csv, channel.csv, events.csv; UTF-8)                            │
 │ SimUdpBridge ── RelaySim.Protocol.UdpLink ── UDP 47001/47002 ──► GCS / GcsStub         │
 │ RelayPlanner (FR4 referans uygulaması), RfCalibration (fit + doğrulama)                │
 │ CampusScene + SceneLoader (JSON sahne, OSM GeoJSON içe aktarma, arazi ızgarası)        │
 └────────────────────────────────────────────────────────────────────────────────────────┘
```

## Thread modeli
- **Fizik thread'i:** `SimulationEngine.RealTimeLoop` duvar saatine bakar ve simülasyon zamanını yakalayana kadar sabit `dt` adımları atar. Hiçbir zaman 1×'ten hızlı koşmaz. 0.25 s'den fazla geride kalırsa yetişmeye çalışmak yerine yeniden senkronize olur ve bir `overrun` olayı yazar.
- **Komut kuyruğu:** UI ve UDP'den gelen komutlar (`SetTarget`, `Reset`, `SetWind`, ...) `ConcurrentQueue` üzerinden fizik thread'ine aktarılır. Simülasyon durumunu yalnızca fizik thread'i değiştirir.
- **UI:** Her karede değişmez (immutable) `SimSnapshot` nesnesini okur ve çizer. Grafikler ve durum paneli 4 Hz'de güncellenir. Böylece görselleştirme ≥ 30 FPS hedefini fizikten bağımsız olarak korur.
- **UDP:** `UdpLink` asenkron bir alım döngüsü kullanır. `SimState` 20 Hz'de, `ChannelTable` 5 Hz'de fizik thread'inden gönderilir.

## Senaryolar
| Senaryo | Başlangıç | Ölçülen |
|---|---|---|
| `FullFlight` | Node A/B araçtır ve hedeflerine sürülebilir (A* ile binaların etrafından). Drone Node A aracının çatısında. Doğrudan A↔B linkinin `marginAverageS` (5 s) ortalamalı marjı `launchMarginDb` (10 dB) ve üstündeyken kalkmaz (`standby`); ortalama `launchDelayS` boyunca bunun altında kalırsa, link kopmadan kalkar (`launch_pending` → `airborne`). Ortalama `returnDelayS` (20 s) boyunca `returnMarginDb` (15 dB) ve üstünde kalırsa A aracına döner ve iner (`returning` → `standby`) | Hedefe varış süresi, link-restore süresi (kopuştan P_AR·P_RB ≥ 0.9 anına), uçuş boyunca linkler |
| `StartAtTarget` | Drone hedefte, motorlar hover hızında | Tahmini röle PDR'ı (ortalama P_AR·P_RB) |

Gerçek uçtan uca PDR ve link-restore süresi HIL masa modunda firmware ile ölçülür. Simülasyon bu ölçüm için kanal tablosunu üretir.

## HIL döngüsündeki yeri
1. Simülasyon üç linki hesaplar ve `channel_table` mesajını UDP ile GCS'e gönderir.
2. GCS tabloyu UART ile Node A ve röleye, Ethernet test hattıyla Laptop B'ye iletir (bu adım GCS ve firmware ekibinindir).
3. Kopma algılanınca GCS, FR4 ile hedefi hesaplayıp `target_waypoint` mesajını gönderir.
4. Sanal drone hedefe uçar; simüle linkler düzeldikçe gerçek röle paket taşımaya başlar.

1. ve 3. adımları `src/Gcs.App` yapar ([gcs.md](gcs.md#simülasyon-bağlantısı-fr8)). Kısa denemeler için `tools/GcsStub` de kullanılabilir.

## Genişletme noktaları
- **Gerçek kampüs:** Sahne JSON'una `osmGeoJson` eklenir; arazi için `terrain.gridCsv` verilir (SRTM'den türetilmiş metre ızgarası; Çankaya için `scenes/cankaya_dem.csv`, üretim betiği `tools/dem/crop_srtm.py`).
- **Kalibrasyon:** Fit edilen katsayılar `config/sim-params.json → rf` altına yazılır; saha eğrisi için `packetSuccessCurveCsv` verilir.
- **Başka drone:** `quadrotor` ve `controller` bölümleri değiştirilir.
