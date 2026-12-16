# LookupReplica web demosu: manuel test planı

Bu plan **InMemory** cache modunu test eder. Veritabanı olarak EF Core InMemory provider kullanılır,
dolayısıyla kurulum gerekmez. Distributed/Hybrid (Redis) modları `LookupReplica.StackExchangeRedis`
paketiyle kullanılabilir; bu web örneği InMemory modunda çalışır, Redis adımları README ve otomatik
testlerde yer alır.

## Ekranı tanıyın

| Bölüm | Ne gösterir |
|---|---|
| **Is the cache in sync with the database?** | Her lookup tablosu için bir kart: veritabanındaki ve cache'teki satır sayısı, son yükleme saati ve tablonun senkron olup olmadığı. Sağdaki **Reload cache from database** butonu tüm tabloları yeniden yükler. |
| **Countries** | Her ülke için **Name in database** ve **Name in cache** yan yana, ayrıca bir **Sync** etiketi. Satır içinde Rename, Rename outside EF ve Delete butonları var. Dar ekranda Region ve Currency sütunları gizlenir. |
| **What just happened** | Son işlemin adım adım açıklaması: veritabanına ne gitti, cache ne yaptı. Geniş ekranda sağ sütundadır ve sayfa kaydırılınca da görünür kalır. |
| **Run a query** | Her buton uygulamada bir EF Core sorgusu çalıştırır. Yanındaki kesik çizgili **expect: …** etiketi sorgunun nereden yanıtlanması *gerektiğini* söyler; gerçekte ne olduğu "What just happened" kartında görünür. |
| **Other lookup tables** | Region, Currency ve Status tabloları, satır bazında senkron durumuyla. Status'ün query filter'ı vardır; sorgusu yalnızca `Active` satırını döndürür ama cache tüm tabloyu tutar. |
| **Activity** | Yaptığınız işlemler, en yenisi üstte, her birinde LookupReplica'nın yaptıkları. "What just happened" kartının altındadır. |
| **LookupReplica log since start** | Açılır bölüm: uygulama başladığından beri yazılan LookupReplica satırları, en yenisi üstte. Sayfanın her işlemden sonra yaptığı senkron kontrolü loga yazılmaz. |

"What just happened" kartı o an ekranda değilse (dar ekran ya da sayfa aşağı kaydırılmışsa) sağ altta
kısa bir bildirim çıkar: işlemin adı ve etiketleri. **Show details** kartın kendisine götürür. Bir istek
sürerken butonlar soluklaşır ve tıklamayı almaz; aynı işlem iki kez çalışmaz. Uygulamaya
ulaşılamazsa sayfanın üstünde kırmızı bir uyarı ve **Try again** butonu çıkar.

Etiketler:

| Etiket | Anlamı |
|---|---|
| 🟩 **In sync** | Veritabanı ve cache aynı değeri tutuyor |
| 🟨 **Cache is stale** | Satır ikisinde de var ama değerler farklı: cache eski |
| 🟥 **Not in cache** / **Deleted in DB, still in cache** | Satır yalnızca bir tarafta var |
| 🟩 **Cache** | Sorgu cache'ten yanıtlandı, veritabanına gidilmedi |
| 🟨 **Database** | Sorgu veritabanına gitti; yanında nedeni yazar |
| 🟪 **Cache reload** | Tablo veritabanından yeniden okunup cache'e yazıldı |

Bu sayfada tarayıcının açılır pencereleri (onay, metin girişi) kullanılmaz. Silme ve isim değiştirme
satırın içinde yapılır.

## Hazırlık

**H-1.** Repo kökünde uygulamayı başlatın:

```bash
dotnet run --project samples/LookupReplica.WebSample
```

Terminalde `Now listening on: http://localhost:5080` satırını görmelisiniz. Port doluysa:

```bash
dotnet run --project samples/LookupReplica.WebSample -- --urls http://localhost:5081
```

**H-2.** Tarayıcıda http://localhost:5080 adresini açın.

Veritabanı process içinde yaşar: uygulamayı yeniden başlatınca her şey başlangıç verisine döner.
Testleri sırayla yapın; her adım bir öncekinin bıraktığı durumdan devam eder.

Başlangıç verisi:

| Tablo | Satırlar | Durum |
|---|---|---|
| Country | TR Türkiye, FR France, JP Japan, DE Germany | lookup |
| Region | Europe, Asia, Americas | lookup |
| Currency | TRY, EUR, JPY | lookup (fluent API ile işaretli) |
| Status | Active, Archived | lookup; global query filter'ı var, cache'te tüm satırlar tutulur |
| Order | 2 sipariş | normal tablo |

---

## TC-01: Startup'ta tablolar yüklenir ve senkron başlar

Sayfayı açın ve üstteki kartlara bakın.

Beklenen:

- Country, Region, Currency ve Status kartlarında 🟩 **In sync** etiketi. Veritabanı ve cache'teki satır sayıları aynı (4/4, 3/3, 3/3, 2/2).
- **LookupReplica log since start** bölümü açıldığında Country, Currency, Region ve Status için 🟪 **Cache reload** satırları görünür.

## TC-02: Liste ve arama sorguları cache'ten yanıtlanır

1. **List countries**'e basın.
2. Kutuya `TR` yazıp **Find by code**'a basın.
3. **Countries with their currency (join)**'e basın.

Beklenen: üç sorguda da "What just happened" kartında 🟩 **Cache** etiketi ve "no database call" yazısı. Sonuç JSON olarak kartın altında görünür.

## TC-03: Bulunamayan kayıt da cache'ten yanıtlanır

Kutuya `XX` yazıp **Find by code**'a basın.

Beklenen: kırmızı kutuda "No country with code XX" (HTTP 404) yazar. Altında 🟩 **Cache** etiketi görünür: "bulunamadı" cevabı da veritabanına gitmeden verildi.

## TC-04: Cache'in yanıtlayamadığı sorgular veritabanına gider

1. Bölge olarak `Europe`'u seçip **Countries in a region (navigation)**'a basın.
2. **Orders (not a lookup table)**'a basın.

Beklenen, her ikisinde de 🟨 **Database** etiketi ve yanında nedeni:

| Sorgu | Neden |
|---|---|
| Countries in a region | `navigation Country.Region is not loaded in the cache` |
| Orders | `Order is not a lookup table` |

3. **Statuses (query filter)**'a basın.

Beklenen: yalnızca `Active` satırı gelir ve 🟩 **Cache** etiketi görünür; query filter cache'teki satırlara context değerleriyle uygulanır.

## TC-05: Ekleme, cache'i hemen günceller

**Add a country** formuna `IT`, `Italy`, `Europe`, `EUR` girip **Add**'e basın.

Beklenen:

- Countries tablosuna IT satırı eklenir: iki isim sütununda da `Italy`, etiket 🟩 **In sync**.
- Country kartında 5/5 satır ve 🟩 **In sync**.
- "What just happened" kartında:
  - 🟩 **Cache** iki kez: kodun var olup olmadığı ve yeni Id cache'ten hesaplandı.
  - 🟪 **Cache reload**: "Country reloaded from the database: 5 rows".

## TC-06: Silip aynı kaydı tekrar ekleme

1. IT satırında **Delete**'e basın. Satırda kırmızı **Delete IT** ve **Keep** butonları belirir.
2. **Delete IT**'ye basın.
3. Formdan aynı değerlerle (`IT`, `Italy`) tekrar **Add**'e basın.

Beklenen:

- Silme sonrası satır kaybolur ve kart 🟨 **Database** ("AsTracking needs the database") ile 🟪 **Cache reload** (4 rows) gösterir.
- Tekrar ekleme başarılı olur, satır 🟩 **In sync** olarak geri gelir. "already exists" uyarısı çıkmaz.

## TC-07: Aynı kodla iki kez ekleme reddedilir

IT varken formdan yine `IT` ekleyin.

Beklenen: kırmızı kutuda "Country IT already exists" (HTTP 409) yazar.

## TC-08: EF Core ile isim değiştirme

1. TR satırında **Rename**'e basın.
2. Açılan kutuya `Türkiye Cumhuriyeti` yazıp **Save**'e (ya da Enter'a) basın.

Beklenen:

- 🟨 **Database** ("AsTracking needs the database"): güncellenecek kayıt takip edilmesi gerektiği için veritabanından okundu.
- 🟪 **Cache reload**: tablo kayıttan hemen sonra yeniden yüklendi.
- TR satırında iki isim sütunu da `Türkiye Cumhuriyeti`, etiket 🟩 **In sync**.

## TC-09: EF Core dışından değişiklik, cache'i eskitir

Bu adım bilinçli olarak bir sınırı gösterir: başka bir servis ya da SQL script veriyi değiştirirse
LookupReplica'nın bundan haberi olmaz.

1. JP satırında **Rename outside EF**'e basın.
2. `Nippon` yazıp **Save outside EF**'e basın.

Beklenen:

- "What just happened" kartında 🟥 **Cache not told** açıklaması.
- JP satırı sarı vurgulanır: **Name in database** `Nippon`, **Name in cache** `Japan` (turuncu). Etiket 🟨 **Cache is stale**.
- Country kartında 🟨 **1 row out of sync**.
- `JP` ile **Find by code** → `"name": "Japan"`, 🟩 **Cache**: uygulama eski değeri görüyor.

## TC-10: Elle yeniden yükleme, senkronu geri getirir

Üstteki **Reload cache from database** butonuna basın.

Beklenen:

- Country, Currency, Region ve Status için 🟪 **Cache reload** satırları.
- JP satırında iki isim de `Nippon`, etiket 🟩 **In sync**; Country kartı yine 🟩 **In sync**.

Kodda karşılığı: `LookupTableLoader.ReloadAsync(...)` veya `LoadAllAsync<TContext>()`.

## TC-11: Yeniden başlatma

1. Terminalde `Ctrl+C` ile uygulamayı durdurun.
2. H-1'deki komutla tekrar başlatın ve sayfayı yenileyin.

Beklenen: veri başlangıç haline döner (Japan, Türkiye) ve bütün tablolar 🟩 **In sync** başlar.

---

## Tarayıcı yerine curl ile

Her yanıt `{ "data": ..., "queries": [...] }` biçimindedir. `queries`, o istek sırasında yazılan
LookupReplica satırlarıdır.

Bütün tabloların veritabanı/cache karşılaştırması:

```bash
curl -s http://localhost:5080/api/status
```

Ülke ekleme:

```bash
curl -s -X POST http://localhost:5080/api/countries -H 'Content-Type: application/json' -d '{"code":"IT","name":"Italy","regionId":1,"currencyId":2}'
```

EF Core ile isim değiştirme:

```bash
curl -s -X PUT http://localhost:5080/api/countries/TR -H 'Content-Type: application/json' -d '{"name":"Türkiye Cumhuriyeti"}'
```

EF Core dışından isim değiştirme:

```bash
curl -s -X POST http://localhost:5080/api/outside/countries/JP/rename -H 'Content-Type: application/json' -d '{"name":"Nippon"}'
```

Silme:

```bash
curl -s -X DELETE http://localhost:5080/api/countries/IT
```

Cache'i yeniden yükleme:

```bash
curl -s -X POST http://localhost:5080/api/cache/reload
```

## Redis (Distributed / Hybrid): bu web örneğinde yok

Bu modlar `LookupReplica.StackExchangeRedis` paketiyle kullanılabilir. Bu web örneği Redis'e referans
vermediği için yalnızca InMemory modunda çalışır ve Redis adımları bu planda yer almaz. Kurulum ve
kullanım için README'deki "Redis (Distributed and Hybrid)" bölümüne bakın.
