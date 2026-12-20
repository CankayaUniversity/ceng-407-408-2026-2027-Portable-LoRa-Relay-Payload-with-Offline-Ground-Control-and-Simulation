# GCS ↔ Node A Seri Protokolü (v0)

GCS, Node A'ya USB/UART üzerinden bağlanır (SRS FR5). Bu belge iki taraf arasındaki çerçeve biçimini tanımlar. C# tarafı `src/Gcs.Core/Serial` içindedir; firmware aynı tabloyu kullanır.

v0 taslaktır. Firmware yazılırken alan eklenirse sürüm artırılır ve bu belge güncellenir.

## Port ayarları

115200 baud, 8 veri biti, parite yok, 1 stop biti (8N1), akış denetimi yok.

## Çerçeve

| Bayt | Alan | Açıklama |
|---|---|---|
| 0 | `0xAA` | Başlangıç baytı |
| 1 | tip | Aşağıdaki tablo |
| 2–3 | uzunluk | Yük uzunluğu, uint16 little-endian, en fazla 512 |
| 4 … 4+n−1 | yük | Tipe göre alanlar |
| son 2 | CRC | CRC-16/CCITT-FALSE, uint16 little-endian |

- CRC; tip, uzunluk ve yük baytlarını kapsar, başlangıç baytını kapsamaz.
- CRC parametreleri: polinom `0x1021`, başlangıç `0xFFFF`, yansıtma yok, son XOR yok. `"123456789"` için sonuç `0x29B1` olmalıdır.
- Tüm tam sayılar little-endian'dır.
- RSSI, SNR ve irtifa onda bir birimle int16 olarak gönderilir: `−1234` = −123.4 dBm.
- Enlem ve boylam int32 olarak, derece × 10⁷ biçiminde gönderilir.

### Alıcı tarafı

- Okunan baytlar 4096 baytlık bir ring buffer'a yazılır.
- Ayrıştırıcı `0xAA` arar, uzunluğu okur ve çerçeve tamamlanınca CRC'yi denetler.
- Uzunluk 512'den büyükse ya da CRC tutmazsa yalnızca bu `0xAA` atlanır ve arama bir sonraki `0xAA`'dan sürer. Böylece bozuk bir çerçevenin içinde başlayan gerçek çerçeve kaybolmaz.
- Atlanan baytlar, CRC hataları ve taşan baytlar sayılır; GCS bunları bağlantı panelinde gösterir.

## Düğüm kimlikleri

| ID | Düğüm |
|---|---|
| 1 | Node A |
| 2 | Node B |
| 3 | Röle |
| 255 | Hepsi (yayın) |

## Mesaj tipleri

| Tip | Ad | Yön |
|---|---|---|
| `0x01` | TX_REQUEST | GCS → Node A |
| `0x02` | TX_STATUS | Node A → GCS |
| `0x03` | RX_INDICATION | Node A → GCS |
| `0x04` | TELEMETRY | Node A → GCS |
| `0x05` | ALERT | Node A → GCS |
| `0x06` | LINK_TABLE | Node A → GCS |
| `0x07` | CONFIG | iki yönde |

### `0x01` TX_REQUEST — metin mesajı gönder

| Ofset | Tip | Alan |
|---|---|---|
| 0 | u8 | hedef düğüm |
| 1 | u16 | mesaj ID (GCS verir) |
| 3 | u8 | bayraklar: bit0 = ACK istenir |
| 4 | UTF-8 | metin, yükün geri kalanı, en fazla 200 bayt |

### `0x02` TX_STATUS — gönderimin durumu

| Ofset | Tip | Alan |
|---|---|---|
| 0 | u16 | mesaj ID |
| 2 | u8 | durum: 0 kuyrukta, 1 doğrudan gönderildi, 2 röle üzerinden gönderildi, 3 ACK alındı, 4 başarısız |
| 3 | u8 | yeniden deneme sayısı |

Yük 4 bayttır. Bir mesaj için birden çok TX_STATUS gelebilir (önce 1 ya da 2, sonra 3 ya da 4).

### `0x03` RX_INDICATION — LoRa'dan gelen metin

| Ofset | Tip | Alan |
|---|---|---|
| 0 | u8 | kaynak düğüm |
| 1 | u8 | hedef düğüm |
| 2 | u16 | mesaj ID (gönderenin) |
| 4 | i16 | RSSI × 10, dBm |
| 6 | i16 | SNR × 10, dB |
| 8 | u8 | bayraklar: bit0 = röle üzerinden geldi |
| 9 | UTF-8 | metin, en fazla 200 bayt |

### `0x04` TELEMETRY — düğüm durumu

Node A kendi telemetrisini ve LoRa'dan aldığı Node B ile röle telemetrisini bu çerçeveyle iletir. Yük 33 bayttır.

| Ofset | Tip | Alan |
|---|---|---|
| 0 | u8 | düğüm |
| 1 | u16 | telemetri sıra numarası |
| 3 | u32 | çalışma süresi, s |
| 7 | u16 | pil gerilimi, mV |
| 9 | u8 | tahmini doluluk, % |
| 10 | u8 | store-and-forward tamponunda bekleyen paket |
| 11 | u8 | tampon kapasitesi, paket |
| 12 | u16 | son 1 saatteki yayın süresi, ‰ (%1 sınırı = 10) |
| 14 | i16 | son paketin RSSI × 10, dBm |
| 16 | i16 | son paketin SNR × 10, dB |
| 18 | i32 | enlem × 10⁷ |
| 22 | i32 | boylam × 10⁷ |
| 26 | i16 | irtifa × 10, m (MSL) |
| 28 | u8 | GPS: bit0 = konum geçerli |
| 29 | u16 | CRC hatalı LoRa paketi sayısı |
| 31 | u16 | başarısız gönderim sayısı |

### `0x05` ALERT — operatörün görmesi gereken olay

| Ofset | Tip | Alan |
|---|---|---|
| 0 | u8 | düğüm |
| 1 | u8 | kod: 1 düşük pil, 2 link koptu, 3 link geri geldi, 4 tampon dolu, 5 GPS kayboldu |
| 2 | i16 | değer: düşük pilde mV, link olaylarında karşı düğüm ID, diğerlerinde 0 |

Düşük pil eşiği varsayılan olarak 6.4 V'tur (2S 18650, SRS FR3). Eşik CONFIG ile değiştirilir.

### `0x06` LINK_TABLE — link kalitesi

| Ofset | Tip | Alan |
|---|---|---|
| 0 | u8 | kayıt sayısı n |
| 1 + 8k | u8 | kaynak düğüm |
| 2 + 8k | u8 | hedef düğüm |
| 3 + 8k | i16 | RSSI × 10, dBm |
| 5 + 8k | i16 | SNR × 10, dB |
| 7 + 8k | u8 | PDR, % |
| 8 + 8k | u8 | durum: 0 kopuk, 1 zayıf, 2 iyi |

### `0x07` CONFIG — radyo ayarları

GCS gönderirse Node A ayarları uygular ve uyguladığı değerleri aynı tiple geri gönderir. Yük 11 bayttır.

GCS **boş yüklü** bir CONFIG gönderirse (uzunluk 0) Node A hiçbir şeyi değiştirmez, yalnızca geçerli ayarlarını gönderir. GCS bunu bağlantı açılınca bir kez yapar.

| Ofset | Tip | Alan | Varsayılan |
|---|---|---|---|
| 0 | u32 | frekans, kHz | 868100 |
| 4 | u16 | bant genişliği, kHz | 125 |
| 6 | u8 | spreading factor | 9 |
| 7 | u8 | kodlama oranı paydası (5 = 4/5) | 5 |
| 8 | i8 | gönderim gücü, dBm | 14 |
| 9 | u16 | düşük pil eşiği, mV | 6400 |

## Örnek

Node A'dan Node B'ye ACK istenen "merhaba" mesajı, mesaj ID 7:

```
AA 01 0B 00  02 07 00 01 6D 65 72 68 61 62 61  E7 90
```

- `AA`: başlangıç, `01`: TX_REQUEST, `0B 00`: yük 11 bayt.
- `02`: hedef Node B, `07 00`: mesaj ID 7, `01`: ACK istenir, sonra "merhaba".
- `E7 90`: CRC `0x90E7`, little-endian.

Aynı baytlar `tests/Gcs.Core.Tests/FrameTests.cs` içinde denetlenir.

## Kartlar olmadan deneme: NodeEmulator

`tools/NodeEmulator`, Node A gibi davranır ve aynı çerçeveleri TCP üzerinden gönderir. GCS, seri port yerine `tcp://127.0.0.1:47100` adresine bağlanır.

```
dotnet run --project tools/NodeEmulator -- --port 47100 --interval 5
```

- Her `interval` saniyede A, B ve röle için TELEMETRY ile bir LINK_TABLE gönderir.
- TX_REQUEST'e TX_STATUS ile yanıt verir. ACK istenmişse bir de `Acked` durumu gönderir. Hedef Node B ise 1 s sonra B'den bir RX_INDICATION yanıtı gelir.
- CONFIG'i uygular ve aynen geri gönderir. Boş CONFIG'e geçerli ayarlarla yanıt verir.
- **GPS konumları simülasyondan gelir.** Simülasyon çalışıyorsa TELEMETRY'deki GPS konumları simülasyondaki araçlardır: A için A aracı, B için B aracı, röle için İHA.
  - Emülatör UDP 47003'ten simülasyona saniyede bir `ping` atar. Simülasyon bu yüzden ona da `sim_state` gönderir ([udp-protocol.md](udp-protocol.md#ping)).
  - Enlem ve boylam simülasyonun kendi değerleridir.
  - Simülasyon yoksa ya da duraklatılmışsa konumlar son yerinde kalır. Simülasyon hiç açılmadıysa sabit kampüs konumları kullanılır.
  - Bu sayede saha rolündeki GCS de araçları hareket ederken görür, ama simülasyona bağlanmaz.

| Seçenek | Anlamı |
|---|---|
| `--port <n>` | TCP portu (varsayılan 47100) |
| `--interval <s>` | Telemetri aralığı (varsayılan 5 s) |
| `--sim-port <n>` | Simülasyonu dinlediği UDP portu (varsayılan 47003) |
| `--no-sim` | Simülasyonu izleme; konumlar sabit kalsın |

| Konsol komutu | Ne yapar |
|---|---|
| `drop` | A–B linki kopar: ALERT `link koptu`, B'ye giden mesajlar röle üzerinden gider |
| `restore` | A–B linki geri gelir |
| `drain a\|b\|relay` | Pil eşiğin altına iner: ALERT `düşük pil` |
| `charge a\|b\|relay` | Pil dolar |
| `close` | GCS bağlantısını kapatır (USB kablosu çekilmiş gibi) |
| `status` | Emülatörün durumunu yazar (pil, tampon, konum ve konumun kaynağı) |

C# tarafında bağlantı `Gcs.Core.Link.NodeLink` ile kurulur. Adres `TransportFactory.Create("COM5")` ya da `TransportFactory.Create("tcp://127.0.0.1:47100")` ile verilir. 15 s boyunca çerçeve gelmezse `SilenceChanged(true)` olayı tetiklenir. Bağlantı koparsa `Disconnected` olayı nedeniyle birlikte bir kez tetiklenir.
