# GCS ↔ Simülasyon UDP Protokolü (v1)

Bu belge FR8'deki yerel UDP arayüzünü tanımlar. Her datagram tek bir UTF-8 JSON nesnesidir. Alan adları `snake_case` yazılır ve hangi mesaj olduğu `type` alanından anlaşılır. `type` alanının nesnenin başında olması gerekmez. C# tarafındaki sözleşme `src/RelaySim.Protocol` içindedir; GCS projesi bu kütüphaneye doğrudan referans verebilir (`Messages.cs`, `MessageCodec.cs`, `UdpLink.cs`).

| Yön | Port (varsayılan) |
|---|---|
| GCS → Simülasyon | Simülasyon `47001`'i dinler |
| Simülasyon → GCS | Simülasyon `gcsHost:47002`'ye gönderir |

Portlar ve adres `config/sim-params.json → udp` altında ayarlanır. Hedef adres `127.0.0.1` ise soket yalnızca loopback'e bağlanır; HIL masa modunda Laptop A'da durum budur.

## Ortak alanlar

| Alan | Tip | Açıklama |
|---|---|---|
| `type` | string | Mesaj türü (aşağıdaki tablolar) |
| `version` | int | Protokol sürümü, şu an `1` |
| `seq` | int | Gönderen tarafın kendi sıra numarası |
| `t_sent` | number | Gönderenin saati, Unix epoch ms (UTC) |

## Konum (`position`)

İki biçimde verilebilir:

```json
{ "frame": "enu", "e": 20.0, "n": 120.0, "u": 20.0 }
{ "frame": "geo", "lat": 39.81708, "lon": 32.72323, "alt": 20.0 }
```

ENU, sahne orijinine göre metre cinsindendir (e = doğu, n = kuzey, u = yukarı). `alt` ve `u`, sahne orijin irtifasına göre yüksekliktir; MSL değildir. Simülasyonun gönderdiği konumlarda iki biçim birden doldurulur.

## GCS → Simülasyon

### `target_waypoint` (FR4 sonucu)
```json
{"type":"target_waypoint","version":1,"seq":3,"t_sent":1765540000123,
 "position":{"frame":"enu","e":20,"n":120,"u":20},
 "degraded":false,"predicted_margin_a_db":49.0,"predicted_margin_b_db":51.7}
```
Drone bu hedefe uçar. Yol bina engeli içeriyorsa önce transit irtifasına tırmanır (en yüksek çatı + 12 m), sonra hedefin üstüne gider ve oradan alçalır. Hedefe varış süresi bu mesajın alındığı andan itibaren sayılır.

### `scenario_command`
```json
{"type":"scenario_command","action":"reset","scenario":"full_flight","target":{"frame":"enu","e":20,"n":120,"u":20}}
{"type":"scenario_command","action":"start"}
{"type":"scenario_command","action":"pause"}
```
`scenario` değeri `full_flight` (kalkış noktasından uçuş) ya da `start_at_target` (drone hedefte asılı başlar) olabilir.

### `node_positions`
Düğümlerin son geçerli GPS konumlarıdır. Gönderildiğinde kanal tablosu bu konumlarla hesaplanır.
```json
{"type":"node_positions","a":{"frame":"geo","lat":39.8157,"lon":32.7203,"alt":1.5},"b":{"frame":"enu","e":240,"n":50,"u":1.5}}
```

Bu mesaj araçların **başlangıç konumunu** belirler (Sıfırla'da araçlar buraya döner). Hedefi olan araç rotasını yeni konumdan yeniden planlar.

### `node_destination`
Node A ya da B aracını bir hedefe gönderir. Simülasyon çalışırken araç sabit hızla, binaların etrafından dolaşarak gider; kanal tablosu her an aracın o anki konumuyla hesaplanır. `destination: null` aracı durdurur ve hedefini siler. `speed_mps` verilmezse aracın hızı değişmez (varsayılan `mission.vehicleSpeedMps`). Hedef bina içindeyse ya da ulaşılamıyorsa `node_route_failed` olayı döner.
```json
{"type":"node_destination","node":"B","destination":{"frame":"enu","e":275,"n":20},"speed_mps":8}
```

### `ping`
```json
{"type":"ping","id":7,"t_sent":1765540000123.4}
```
`pong` ping'i atan adrese döner. Ping, GCS'in adresinden (`gcsHost:gcsPort`) değil de başka bir adresten geldiyse, o adres **izleyici** olur:
- Simülasyon son ping'den sonraki 5 s boyunca GCS'e gönderdiği her şeyi (`sim_state`, `channel_table`, `event`) ona da gönderir.
- Node A emülatörü konumları bu yolla alır: UDP 47003'ten saniyede bir ping atar.
- İzleyici yalnız dinler. Göndereceği komutlar da GCS'inkiler gibi işlenir, ama emülatör komut göndermez.

## Simülasyon → GCS

### `pong`
`t_ping`, ping'in `t_sent` değerinin aynısıdır. Gecikme şöyle hesaplanır: RTT = şimdi − `t_ping`, tek yön ≈ RTT/2. KPI tek yönde < 50 ms'dir.
```json
{"type":"pong","id":7,"t_ping":1765540000123.4}
```

### `channel_table` (~5 Hz)
GCS bu tabloyu UART üzerinden Node A ve röleye, Ethernet test hattı üzerinden Laptop B'ye iletir. Firmware'deki kanal emülasyon katmanı her paketi `p_success` olasılığıyla kabul eder ve RSSI/SNR değerlerini buradaki değerlerle değiştirir.
```json
{"type":"channel_table","sim_time":42.2,"table_seq":211,"links":[
  {"link":"AB","rssi_dbm":-138.4,"snr_db":-21.3,"p_success":0.0,"margin_db":-8.8,"los":false,"buildings":4,"distance_m":560.3,"fresnel":"blocked","fresnel_clearance_pct":-444.9,"diffraction_loss_db":55.8,"obstacle_loss_db":55.8},
  {"link":"AR","rssi_dbm":-81.9,"snr_db":35.1,"p_success":1.0,"margin_db":47.6,"los":true,"buildings":0,"distance_m":290.6,"fresnel":"clear","fresnel_clearance_pct":68.0,"diffraction_loss_db":0.0,"obstacle_loss_db":0.0},
  {"link":"RB","rssi_dbm":-75.6,"snr_db":41.4,"p_success":1.0,"margin_db":53.9,"los":true,"buildings":0,"distance_m":231.0,"fresnel":"clear","fresnel_clearance_pct":76.0,"diffraction_loss_db":0.0,"obstacle_loss_db":0.0}]}
```
Linkler simetriktir; aynı değer iki yön için de geçerlidir. `margin_db` = SNR − SNR_limit(SF). Fresnel alanları (bkz. `docs/rf-model.md`):

| Alan | Anlamı |
|---|---|
| `fresnel` | `"clear"` = birinci Fresnel bölgesinin en az %60'ı açık; `"partial"` = hat açık ama bölge kısmen engelli; `"blocked"` = hat bir bina ya da tepe tarafından kesiliyor |
| `fresnel_clearance_pct` | En kritik noktadaki açıklık, r₁'in yüzdesi. Negatifse engel çizginin üstündedir; 999 = yakında engel yok |
| `diffraction_loss_db` | Çatı ve arazi üzerinden kırınım kaybı |
| `obstacle_loss_db` | Linke uygulanan engel kaybı: kırınım kaybı ya da hat binadan geçiyorsa bina kaybıyla küçük olanı |

### `sim_state` (~20 Hz)
```json
{"type":"sim_state","sim_time":52.1,"scenario":"full_flight","running":true,
 "position":{"frame":"enu","e":19.9,"n":120.0,"u":20.1,"lat":39.81708,"lon":32.72323,"alt":20.1},
 "ve":0.01,"vn":0.0,"vu":-0.05,"roll_deg":-0.8,"pitch_deg":-2.2,"yaw_deg":0.0,
 "wind_e":3.1,"wind_n":-0.4,"wind_u":0.1,"target":{"frame":"enu","e":20,"n":120,"u":20},
 "distance_to_target_m":0.1,"arrived":true,"hover_stable":false,
 "time_to_target_s":50.31,"link_restore_time_s":9.2,"predicted_relay_pdr":1.0,
 "mission_phase":"airborne","link_lost_at_s":0.2,"launch_time_s":2.2,
 "node_a":{"position":{"frame":"enu","e":-330,"n":-60,"u":2.6,"lat":39.81883,"lon":32.55948,"alt":2.6},"heading_deg":110.4,"moving":false,"speed_mps":8},
 "node_b":{"position":{"frame":"enu","e":12.3,"n":-35.1,"u":2.6,"lat":39.81906,"lon":32.56349,"alt":2.6},"heading_deg":71.9,"moving":true,"speed_mps":8,
           "destination":{"frame":"enu","e":275,"n":20,"u":2.6,"lat":39.81955,"lon":32.56657,"alt":2.6},"remaining_m":271.4}}
```
`node_a` / `node_b`: araçların anlık konumu, yönü (kuzeyden saat yönünde derece), hareket durumu, hızı, hedefi ve hedefe kalan rota uzunluğu.
Değeri olmayan alanlar mesaja yazılmaz. `mission_phase`: `standby` (drone A aracında, doğrudan A↔B linki yeterli), `launch_pending` (ortalama marj kalkış eşiğinin altında, kalkış onay süresi işliyor), `airborne` (uçuşta), `returning` (doğrudan link röle olmadan yeniden çalışıyor; drone A aracına dönüyor ya da iniyor). `link_restore_time_s`, `link_lost_at_s` anından itibaren ölçülür.

### `event`
Olay türleri: `start`, `pause`, `reset`, `target`, `standby`, `link_lost`, `relay_plan`, `launch`, `retarget`, `relay_plan_failed`, `no_target`, `arrived`, `hover`, `link_restored`, `return`, `return_aborted`, `landed`, `nodes`, `node_route`, `node_route_failed`, `node_arrived`, `overrun`.

- `relay_plan`: kopuşta araçların o anki konumu için FR4 noktası hesaplandı.
- `retarget`: drone havadayken araçlar ilerledi ve mevcut nokta FR4'ü artık sağlamıyor; yeni noktaya gidiliyor.
```json
{"type":"event","sim_time":50.3,"kind":"arrived","text":"Arrived at target, time to target 50.3 s"}
```

## Hata durumları
- Bozuk JSON ya da bilinmeyen `type` içeren datagramlar atılır ve sayılır (`UdpLink.Malformed`).
- Konumu eksik, sonsuz değer içeren ya da enlem/boylam aralığı dışında kalan `target_waypoint` mesajları uygulanmaz.
- UDP bağlantısızdır; karşı taraf çalışmıyorsa gönderim sessizce düşer ve iki uygulama birbirinden bağımsız başlatılabilir.
