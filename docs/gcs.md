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
| `--sim` | Açılınca simülasyon bağlantısını aç (yalnız komuta rolü) |
| `--plan` | Açılınca FR4 röle konumunu hesapla |
| `--mission` | Açılınca FR4'ü çalıştır, sonra simülasyonu `reset(full_flight, hedef)` + `start` ile başlat |
| `--scene <dosya.json>` | Harita sahnesi (varsayılan `scenes/cankaya-campus.json`) |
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
- **Harita** (ortada): ayrıntı için [Harita](#harita) bölümüne bakın.
- **Linkler** (haritanın sol üstü): bağlı düğümün son link tablosu (RSSI, SNR, PDR, durum). Komuta rolünde altında simülasyonun kanal tablosu da görünür (marj, LOS, kesişen bina sayısı).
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
| Röle hesabı (FR4) ve simülasyon bağlantısı | ✓ | — |

![Saha operatörü rolü](img/gcs-field.png)

## Harita

![Çevrimdışı harita: düğümler GPS telemetrisinden, linkler Node A'nın tablosundan](img/gcs-map.png)

Harita internet ve karo kullanmaz. Her şey sahne dosyasından (`scenes/cankaya-campus.json`) çizilir:

- **Arazi:** SRTM yükseklik ızgarasından gölgelendirme (ışık kuzeybatıdan).
- **Binalar:** sahne dosyasındaki bina tabanları (OSM ve vaziyet planı). Yakınlaşınca bina adları görünür.
- **Ölçek çubuğu** sol altta, **kuzey oku** sağ üstte. Fare haritanın üstündeyken sağ altta imlecin ENU koordinatı, enlem/boylamı ve zemin yüksekliği yazar.
- **Fare:** tekerlek yakınlaştırır, sol tuşla sürükleme kaydırır, çift tık iki düğümü ve aradaki kampüsü yeniden sığdırır.

Haritadaki işaretler:

| İşaret | Anlamı |
|---|---|
| Mavi **A**, turuncu **B** | Düğümler. Konum sırası: simülasyon → GPS telemetrisi (son 2 dk) → sahne varsayılanı. Sahne varsayılanı soluk çizilir. Etikette kaynak yazar. |
| Beyaz üçgen | Röle/İHA. Simülasyon açıksa simülasyondaki İHA (burnu uçuş yönünde), değilse rölenin GPS konumu (yerden yüksekliğiyle). Arkasındaki ince iz son 45 s'lik uçuş yoludur. |

Saha rolü simülasyona bağlanmaz. A ve B konumunu GPS telemetrisinden alır. Masa başı denemede bu GPS'i emülatör gönderir. Emülatör de konumları simülasyondan alır ([serial-protocol.md](serial-protocol.md#kartlar-olmadan-deneme-nodeemulator)). Bu yüzden simülasyonda araç sürülünce saha rolünde de A ve B haritada yer değiştirir; telemetri aralığı kadar gecikmeyle (varsayılan 5 s).
| Mor elmas | FR4'ün bulduğu hava rölesi noktası. ✓ simülasyona gönderildiğini gösterir. |
| Sarı kare | FR4'ün bulduğu en iyi yerden erişilebilir nokta (çatı, pencere, direk). |
| Kalın çizgi | Link. Simülasyon açıksa marja göre renklidir (simülasyonla aynı eşikler): ≥ 10 dB yeşil, 0–10 dB sarı, < 0 dB kırmızı; ortasında marj yazar. Simülasyon yoksa Node A'nın link tablosundaki duruma göre renklidir (iyi / zayıf / kopuk). |
| Mor kesikli çizgi | Planlanan röle yolu: A → FR4 noktası → B. |

## Röle konumu (FR4)

Sol paneldeki **Röle konumu (FR4)** grubu yalnız komuta rolünde görünür.

- **Hesapla:** düğümlerin bilinen son konumu için röle aramasını çalıştırır. Arama, simülasyonun kullandığı ve test edilmiş `RelayPlanner`'dır (`src/RelaySim.Core/Rf`). Aynı yayılım modeli, aynı kurallar:
  - İki linkte de Fresnel bölgesinin en az %60'ı açık ve marj en az 10 dB olmalı.
  - Bu koşulu sağlayan en alçak nokta seçilir.
  - Hiçbiri sağlamıyorsa en iyi nokta seçilir ve **KISMİ** diye işaretlenir.
  - Ayrıca sahnedeki yerden erişilebilir noktalar (çatı, pencere, direk) arasından en iyisi verilir.
- Sonuç panelde yazar: doğrudan A–B marjı, hava rölesi noktası (ENU, yerden yükseklik, enlem/boylam), iki linkin tahmini marjı, yerden erişilebilir nokta, denenen aday sayısı ve süre. Kampüs sahnesinde arama yaklaşık 2 s sürer. Arayüz bu sırada donmaz.
- **Link kopunca hesapla ve gönder** (varsayılan açık): doğrudan link kopunca FR4 kendiliğinden çalışır. Kopma iki yoldan anlaşılır:
  - Node A'nın `LINK_LOST` uyarısı (A–B linki için).
  - Simülasyonun kanal tablosunda A–B marjının 5 s ortalamasının 10 dB'in altına inmesi.
  - Link, ortalama 15 dB'e çıkınca geri gelmiş sayılır. Bu eşikler simülasyonun kalkış ve dönüş eşikleriyle aynıdır (`config/sim-params.json → mission`).
  - Her kopuşta FR4 bir kez çalışır. Simülasyon bağlıysa sonuç oraya da gönderilir.
- FR4 iki durumda daha kendiliğinden çalışır (simülasyon bağlıyken):
  - Simülasyonda link zayıf ama hedef yoksa: simülasyon kalkış için hedef bekliyordur. En sık 10 s'de bir denenir.
  - Röle gerekirken araçlar hesaptan bu yana 10 m'den fazla ilerlediyse: yeni hedef gönderilir, drone onu izler. En sık 3 s'de bir. Simülasyonun kendi yeniden planlama kuralıyla aynıdır (`replanMoveM`, `replanIntervalS`).

## Simülasyon bağlantısı (FR8)

Sol paneldeki **Simülasyon (UDP)** grubu yalnız komuta rolünde görünür. Mesajlar [udp-protocol.md](udp-protocol.md)'dedir. GCS 47002'yi dinler ve simülasyonun 47001 portuna yazar (`config/sim-params.json → udp`).

| Düğme | Gönderilen |
|---|---|
| Bağlan | Bağlantıyı açar. Saniyede bir `ping` gönderir; simülasyon duraklatılmışken de `pong` ile yanıt verir. Saha rolüne geçince bağlantı kapanır, komuta rolüne dönünce kendiliğinden yeniden açılır. |
| Simülasyona gönder | FR4 hava rölesi noktası `target_waypoint` olarak, tahmini marjlarla birlikte. |
| Görevi başlat | `scenario_command reset` (`full_flight`, hedef = FR4 noktası), ardından `start`. Drone A aracının üstünden kalkar. |
| Duraklat | `pause` (simülasyon duraklatılmışsa `start`). |
| GPS konumlarını gönder | Telemetrideki GPS konumları `node_positions` olarak (simülasyondaki araçların başlangıç konumu). |

Simülasyondan gelenler:

- `sim_state` (20 Hz): İHA'nın konumu ve izi, görev aşaması, hedefe uzaklık, linkin geri gelme süresi.
- `channel_table` (5 Hz): haritadaki renkli linkler ve kanal tablosu.
- `event`: kalkış, hedefe varış, linkin geri gelmesi. Olay günlüğüne ve `alerts.csv`'ye yazılır.

Kopuş anında simülasyon çalışmıyorsa (duraklatılmış ya da yeni açılmış) GCS, FR4 sonucuyla **Görevi başlat**'ı kendisi yapar. Çalışıyorsa yalnız `target_waypoint` gönderir; simülasyon kendi kalkış kuralına göre kalkar.

## Uçtan uca deneme

Kartlar olmadan bütün zincir üç pencereyle denenir: emülatör (Node A), GCS ve simülasyon.

1. Simülasyonu başlatın. `--no-auto-plan`, simülasyonun kendi FR4'ünü kapatır; hedef GCS'ten gelir:
   ```
   dotnet run --project src/RelaySim.App -- --no-auto-plan --view top
   ```
   Uygulama içinde de **FR4 röle noktasını otomatik hesapla** kutusunun işareti kaldırılabilir.
2. İkinci terminalde emülatörü başlatın:
   ```
   dotnet run --project tools/NodeEmulator
   ```
3. Üçüncü terminalde GCS'i başlatın, emülatöre ve simülasyona bağlanın:
   ```
   dotnet run --project src/Gcs.App -- --connect tcp://127.0.0.1:47100 --sim
   ```
   Harita açılır; A ve B GPS telemetrisinden yerini alır. Simülasyon grubunda "bağlı · simülasyon duraklatılmış" yazar.
4. Emülatöre `drop` yazın. Sonra şunlar olur:
   1. GCS'te kırmızı "A–B linki koptu" uyarısı çıkar.
   2. FR4 çalışır. Hedef haritada mor elmas olarak görünür. Kampüs sahnesinde hedef (−40, −70) m, 70 m yükseklik; tahmini marj A 48 dB, B 47 dB.
   3. GCS simülasyonu bu hedefle başlatır.
   4. Simülasyonda A–B marjı −17 dB olduğu için drone 2 s sonra A aracından kalkar.
   5. Yaklaşık 10 s sonra röle yolu kullanılabilir olur. Haritada A–Röle ve Röle–B linkleri yeşile döner.
   6. Drone yaklaşık 53 s'de hedefe varır.

![GCS: link koptu, FR4 hedefi gönderildi, drone hedefte, röle linkleri yeşil](img/gcs-relay-flow.png)

Aynı anda simülasyonda:

![Simülasyon: drone FR4 hedefinde, A–Röle ve Röle–B linkleri yeşil](img/gcs-sim-relay.png)

Bu denemede `alerts.csv` sırasıyla şunları kaydetti:

| Zaman (s) | Olay |
|---|---|
| 0.0 | `drop`: A–B linki koptu |
| 1.8 | FR4 hedefi (−40, −70), 70 m, marj A 48.2 / B 47.2 dB |
| 2.0 | Görev başlatıldı: reset + start |
| 4.2 | Simülasyon: drone A aracından kalktı |
| 11.6 | Simülasyon: röle yolu kullanılabilir (P_AR·P_RB = 0.92) |
| 57.5 | Simülasyon: hedefe varıldı (53.3 s) |

## Mimari belgesinden farklar

- **Harita:** mimari belgesinin 5.2 bölümünde GCS haritası için "GMap.NET, önbelleğe alınmış karolar" yazıyor. Onun yerine kendi vektör haritamızı kullandık (`src/Gcs.App/CampusMap.cs`). Nedenleri:
  - Karo indirmek ve önbelleklemek gerekmez; sahada internet yoktur.
  - Simülasyonla aynı sahne dosyasını kullanır: binalar ve arazi iki tarafta da aynıdır.
  - FR4'ün kullandığı bina modeli haritada görünen modelle aynıdır.
  - Mimari belgesinde güncellenmesi gereken satır budur.

## Kayıtlar

Her oturum `logs/gcs/<tarih-saat>/` altına üç CSV yazar. Dosyalar UTF-8'dir; Excel Türkçe karakterleri doğru gösterir. Ondalık ayırıcı noktadır.

| Dosya | Satır |
|---|---|
| `messages.csv` | Her gönderim, her durum değişikliği ve her gelen mesaj |
| `telemetry.csv` | Her TELEMETRY çerçevesi (A, B, röle) |
| `alerts.csv` | Her uyarının başladığı an ve bilgi olayları (FR4 sonuçları, simülasyon olayları dahil) |

`logs/` klasörü git'e eklenmez.
