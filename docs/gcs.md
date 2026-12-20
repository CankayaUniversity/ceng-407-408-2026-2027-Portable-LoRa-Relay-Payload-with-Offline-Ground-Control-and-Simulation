# Yer Kontrol İstasyonu (GCS)

GCS, operatörün düğümleri izlediği ve mesaj gönderdiği masaüstü uygulamasıdır (SRS FR5). İnternet olmadan çalışır. Node A'ya USB/UART ile bağlanır. Kartlar hazır olana kadar `tools/NodeEmulator`'a TCP ile bağlanır. Çerçeve biçimi [serial-protocol.md](serial-protocol.md)'dedir.

| Aşama | Issue | İçerik |
|---|---|---|
| 1 | #6 | Seri çerçeve protokolü (`src/Gcs.Core/Serial`) |
| 2 | #7 | Seri/TCP bağlantısı ve Node A emülatörü (`src/Gcs.Core/Link`, `tools/NodeEmulator`) |
| 3 | #8 | Uygulama penceresi: mesajlaşma, sağlık paneli, uyarılar, kayıtlar (`src/Gcs.App`, `src/Gcs.Core/Session`) |
| 4 | #9 | Çevrimdışı harita, röle konum hesabı (FR4), simülasyon bağlantısı |

## Çalıştırma

Emülatörle denemek için iki ayrı terminal açın.

1. Emülatörü başlatın:
   ```
   dotnet run --project tools/NodeEmulator
   ```
2. GCS'i başlatın:
   ```
   dotnet run --project src/Gcs.App
   ```
3. GCS'te **Bağlantı** listesinden `tcp://127.0.0.1:47100` seçin ve **Bağlan**'a basın.
4. Emülatör penceresine `drop` yazın: A–B linki kopar. `drain relay` yazın: röle pili biter. Uyarılar GCS'te görünür.

Kartla çalışırken listeden COM portunu seçin. Port listede yoksa ⟳ ile yenileyin.

Komut satırı seçenekleri (deneme ve belge görüntüleri için):

| Seçenek | Anlamı |
|---|---|
| `--role command\|field` | Başlangıç rolü |
| `--connect <adres>` | Açılınca bağlan (`COM5`, `COM5:115200`, `tcp://host:port`) |
| `--send "metin"` | Bağlandıktan 1.5 s sonra karşı düğüme bir mesaj gönder |
| `--log-dir <klasör>` | Kayıt klasörü (varsayılan `logs/gcs/<tarih-saat>`) |
| `--screenshot dosya.png --after <s>` | Bu kadar saniye sonra pencerenin görüntüsünü kaydet ve kapan |

## Pencere

![Komuta rolü, A–B linki kopmuş ve röle pili düşük](img/gcs-command-alerts.png)

- **Üst çubuk:** rol seçimi, bağlantı adresi, Bağlan / Bağlantıyı kes.
- **Uyarı şeridi:** sürmekte olan durumlar. Kırmızı olanlar kritiktir: seri bağlantı koptu, düşük pil, link koptu. Sarılar uyarıdır: 15 s'dir veri yok, GPS yok, tampon dolu. Durum bitince şerit kendiliğinden temizlenir. Her olay sağ alttaki **olay günlüğüne** de yazılır.
- **Düğüm sağlığı** (A, B, röle):
  - Pil gerilimi ve doluluk yüzdesi.
  - Store-and-forward tamponu.
  - Son 1 saatteki yayın süresi (%1 sınırına göre).
  - Son paketin RSSI/SNR değeri, çalışma süresi, GPS, hata sayaçları.
  - Son görülme: 15 s'den eskiyse nokta kırmızıya döner.
  - Düşük pil eşiği varsayılan olarak 6.40 V'tur. Uyarı 6.50 V'a çıkınca kalkar; bu 100 mV aralık, eşikte gidip gelen gerilimin uyarıyı açıp kapatmasını önler.
- **Linkler:** bağlı düğümün son link tablosu (RSSI, SNR, PDR, durum). 4. aşamada bu panel haritanın üstüne taşınacak.
- **RSSI ve PDR grafikleri:** son 5 dakika, üç link.
- **Radyo ayarları:** SF, gönderim gücü ve düşük pil eşiği Node A'ya gönderilir. Node A uyguladığı değerleri geri gönderir. GCS bağlanınca geçerli ayarları ister.
- **Mesajlaşma:**
  - Hedef seçilir, metin en fazla 200 bayt olabilir (UTF-8), Enter gönderir.
  - Giden mesajda durum adım adım görünür: gönderiliyor → gönderildi (doğrudan / röle üzerinden) → ✓ ACK alındı ya da ✗ gönderilemedi.
  - Gelen mesajda RSSI/SNR ve röle üzerinden gelip gelmediği görünür.
- **Seri bağlantı sayaçları:** alınan/gönderilen çerçeve, CRC hatası, atlanan bayt, son çerçevenin yaşı.

## Roller

Aynı uygulama iki operatör laptopunda da çalışır.

| | Komuta (Laptop A, Node A) | Saha operatörü (Laptop B, Node B) |
|---|---|---|
| Harita ve linkler | ✓ | ✓ |
| Mesajlaşma | ✓ (varsayılan hedef Node B) | ✓ (varsayılan hedef Node A) |
| Sağlık paneli ve uyarılar | ✓ | ✓ |
| RSSI/PDR grafikleri | ✓ | — |
| Radyo ayarları | ✓ | — |
| Röle hesabı ve simülasyon (4. aşama) | ✓ | — |

![Saha operatörü rolü](img/gcs-field.png)

## Kayıtlar

Her oturum `logs/gcs/<tarih-saat>/` altına üç CSV yazar. Dosyalar UTF-8'dir; Excel Türkçe karakterleri doğru gösterir. Ondalık ayırıcı noktadır.

| Dosya | Satır |
|---|---|
| `messages.csv` | Her gönderim, her durum değişikliği ve her gelen mesaj |
| `telemetry.csv` | Her TELEMETRY çerçevesi (A, B, röle) |
| `alerts.csv` | Her uyarının başladığı an ve bilgi olayları |

`logs/` klasörü git'e eklenmez.
