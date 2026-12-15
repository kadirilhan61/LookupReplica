# LookupReplica web örneği: manuel test planı

Bu plan **InMemory** cache modunu test eder. Veritabanı olarak EF Core InMemory provider kullanılır,
dolayısıyla kurulum gerekmez. Distributed/Hybrid (Redis) modları `LookupReplica.StackExchangeRedis`
paketiyle kullanılabilir; bu web örneği InMemory modunda çalışır, Redis adımları README ve otomatik
testlerde yer alır.

## Ekranı tanıyın

| Panel | Ne gösterir |
|---|---|
| **Countries** | `GET /api/countries`: uygulamanın gördüğü ülkeler (cache'ten) |
| **Queries** | Her buton bir endpoint çağırır. Sonuç JSON olarak "Result" altında görünür |
| **Cache content** | `GET /api/cache`: LookupReplica'nın bellekte tuttuğu tablolar, satır sayısı, yüklenme saati, cache key'i ve satırların kendisi |
| **Database content** | `GET /api/database/countries`: `BypassLookupCache()` ile okunan gerçek veritabanı satırları |
| **Requests** | Sayfanın attığı her istek ve o istek sırasında LookupReplica'nın yazdığı satırlar, en yenisi üstte |
| **Log** | Uygulama başladığından beri yazılan tüm LookupReplica satırları, startup yüklemesi dahil |

Renkler:

- 🟢 **Answered from cache**: sorgu veritabanına gitmedi.
- 🟠 **Sent to database: neden**: EF Core sorguyu normal şekilde veritabanında çalıştırdı.
- 🟣 **Loaded N rows…**: tablo cache'e yüklendi veya yeniden yüklendi.

> Bir işlemden sonra sayfa kendini yeniler, yani Countries, Cache ve Database panellerini tekrar
> çağırır. Bu yüzden Requests panelinde işlemin kendi isteğinin üstünde birkaç `GET` daha görürsünüz.
> Beklenen satırlara işlemin kendi isteğinde bakın (`POST`, `PUT`, `DELETE`…).

## Hazırlık

**H-1.** Repo kökünde uygulamayı başlatın:

```bash
dotnet run --project samples/LookupReplica.WebSample
```

Terminalde beklenenler:

- `Now listening on: http://localhost:5080`
- Status tablosu için bir `warn` satırı: query filter'lı tablo cache'lenmez. Bu beklenen bir durum.

**H-2.** Tarayıcıda http://localhost:5080 adresini açın.

Veritabanı process içinde yaşar. Uygulamayı yeniden başlatınca her şey başlangıç verisine döner.
Testleri sırayla yapın, çünkü sonraki adımlar öncekilerin bıraktığı duruma göre yazıldı.

Başlangıç verisi:

| Tablo | Satırlar | Durum |
|---|---|---|
| Country | TR Türkiye, FR France, JP Japan, DE Germany | lookup |
| Region | Europe, Asia, Americas | lookup |
| Currency | TRY, EUR, JPY | lookup (fluent API ile işaretli) |
| Status | Active, Archived | lookup olarak işaretli ama query filter'ı var, bu yüzden cache'lenmez |
| Order | 2 sipariş | normal tablo |

---

## TC-01: Startup'ta lookup tabloları cache'e yüklenir

1. **Log** panelinde **Refresh log**'a basın.

Beklenen:

- 🟣 `Loaded 4 rows of lookup table Country.`
- 🟣 `Loaded 3 rows of lookup table Currency.`
- 🟣 `Loaded 3 rows of lookup table Region.`
- 🟣 `Lookup table Status is not cached: entity types with a global query filter are not supported yet.`

## TC-02: InMemory cache'in içeriğini kontrol etme

1. **Cache content** panelinde **Refresh cache view**'a basın.

Beklenen:

| Tablo | Durum | Cache key |
|---|---|---|
| Country | 4 rows | `lookupreplica:LookupReplica.WebSample.ShopDbContext:LookupReplica.WebSample.Country` |
| Currency | 3 rows | `…:LookupReplica.WebSample.Currency` |
| Region | 3 rows | `…:LookupReplica.WebSample.Region` |
| Status | **not cached** | |

Her tablonun altında cache'teki satırlar JSON olarak görünür.

Aynı bilgiye terminalden de bakabilirsiniz:

```bash
curl -s http://localhost:5080/api/cache
```

## TC-03: Liste sorgusu cache'ten yanıtlanır

1. **Countries** panelinde **Refresh countries**'e basın.

Beklenen:

- Tabloda France, Germany, Japan ve Türkiye var.
- Requests panelinde `GET /api/countries 200` ve 🟢 `Answered from cache: Country`.

## TC-04: Koda göre arama (Where + FirstOrDefault)

1. Queries panelinde kod kutusuna `TR` yazıp **Find by code**'a basın.
   - Result: `"name": "Türkiye"`
   - Requests: 🟢 `Answered from cache: Country`
2. Kod kutusuna `XX` yazıp **Find by code**'a basın.
   - "No country with code XX" uyarısı çıkar, istek `404` döner.
   - Requests'te yine 🟢 `Answered from cache: Country` görünür: "bulunamadı" cevabı da veritabanına gitmeden verildi.

## TC-05: İki lookup tablosu arasında join

1. **Countries with currency (join)**'e basın.

Beklenen:

- Result: France → EUR, Germany → EUR, Japan → JPY, Türkiye → TRY.
- Requests: 🟢 `Answered from cache: Country, Currency`

## TC-06: Navigation property veritabanına gider

1. Bölge olarak `Europe`'u seçip **Countries in region (navigation)**'a basın.

Beklenen:

- Result: France, Germany, Türkiye.
- Requests: 🟠 `Sent to database: navigation Country.Region is not loaded in the cache`

Neden: cache satırları ilişkili tabloları içermez. Sonuç yine doğru gelir, sadece veritabanından.

## TC-07: Normal tablo veritabanına gider

1. **Orders (regular table)**'a basın.

Beklenen:

- Result: 2 sipariş.
- Requests: 🟠 `Sent to database: Order is not a lookup table`

## TC-08: Query filter'lı tablo veritabanına gider

1. **Statuses (query filter)**'a basın.

Beklenen:

- Result: yalnızca `Active`. Filtre uygulandı, `Archived` gelmedi.
- Requests: 🟠 `Sent to database: Status is not cached: entity types with a global query filter are not supported yet`

## TC-09: Ekleme → SaveChanges tabloyu yeniden yükler

1. **Add a country** formunda şu değerleri girip **Add**'e basın:
   - Kod: `IT`
   - Ad: `Italy`
   - Bölge: `Europe` (varsayılan `Americas`, değiştirin)
   - Para birimi: `EUR`

Beklenen, `POST /api/countries 200` isteğinde:

- 🟢 `Answered from cache: Country` iki kez: "var mı?" kontrolü ve yeni Id hesabı.
- 🟣 `Loaded 5 rows of lookup table Country.`

Ekranda:

- Countries tablosunda Italy görünür.
- Cache content panelinde Country **5 rows** olur ve yüklenme saati güncellenir.
- Database content panelinde de Italy vardır.

## TC-10: Aynı kodla tekrar ekleme reddedilir

1. TC-09'daki değerlerle tekrar **Add**'e basın.

Beklenen:

- "Country IT already exists" uyarısı çıkar, istek `409` döner.
- Requests: 🟢 `Answered from cache: Country`

## TC-11: Güncelleme → cache yeni değeri gösterir

1. Türkiye satırında **Rename**'e basın.
2. `Türkiye Cumhuriyeti` yazıp onaylayın.

Beklenen, `PUT /api/countries/TR 200` isteğinde:

- 🟠 `Sent to database: AsTracking needs the database`. Güncellenecek kayıt takip edilen (tracked) bir entity olmalı, bu yüzden okuma veritabanından yapılır.
- 🟣 `Loaded 5 rows of lookup table Country.`

Ekranda Countries tablosu ve Cache content yeni adı gösterir.

## TC-12: EF Core dışından yapılan değişiklik cache'i eskitir

Bu adım bilinçli olarak bir sınırı gösteriyor: başka bir servis ya da SQL script veriyi
değiştirirse LookupReplica'nın bundan haberi olmaz.

1. Japan satırında **Rename outside EF**'e basın.
2. `Nippon` yazıp onaylayın.

Beklenen:

- `POST /api/outside/countries/JP/rename 200`. LookupReplica satırı **yoktur**.
- **Countries** tablosu ve **Cache content** hâlâ `Japan` gösterir.
- **Database content** `Nippon` gösterir.
- Find by code `JP` → `"name": "Japan"`, 🟢 cache'ten.

## TC-13: Elle yeniden yükleme cache'i günceller

1. **Cache content** panelinde **Reload all tables**'a basın.

Beklenen, `POST /api/cache/reload 200` isteğinde:

- 🟣 Country 5, Currency 3, Region 3 satır yüklendi.
- Status için "not cached" satırı.

Ekranda Countries ve Cache content artık `Nippon` gösterir, Country'nin yüklenme saati değişir.

Kodda karşılığı: `LookupTableLoader.ReloadAsync(...)` veya `LoadAllAsync<TContext>()`.

## TC-14: Silme → cache'ten de düşer

1. Italy satırında **Delete**'e basıp onaylayın.

Beklenen, `DELETE /api/countries/IT 200` isteğinde:

- 🟠 `Sent to database: AsTracking needs the database`
- 🟣 `Loaded 4 rows of lookup table Country.`

Ekranda Cache content ve Database content'in ikisi de 4 satır gösterir.

## TC-15: Yeniden başlatma

1. Terminalde `Ctrl+C` ile uygulamayı durdurun.
2. H-1'deki komutla tekrar başlatın.
3. Sayfayı yenileyin.

Beklenen:

- Veri başlangıç haline döner: Japan ve Türkiye geri gelir. InMemory veritabanı process ile birlikte silinir.
- Log panelinde TC-01'deki yükleme satırları tekrar görünür.

---

## Tarayıcı yerine curl ile

```bash
curl -s http://localhost:5080/api/countries
```

```bash
curl -s http://localhost:5080/api/countries/TR
```

```bash
curl -s -X POST http://localhost:5080/api/countries -H 'Content-Type: application/json' -d '{"code":"IT","name":"Italy","regionId":1,"currencyId":2}'
```

```bash
curl -s -X PUT http://localhost:5080/api/countries/TR -H 'Content-Type: application/json' -d '{"name":"Türkiye Cumhuriyeti"}'
```

```bash
curl -s -X POST http://localhost:5080/api/outside/countries/JP/rename -H 'Content-Type: application/json' -d '{"name":"Nippon"}'
```

```bash
curl -s -X POST http://localhost:5080/api/cache/reload
```

```bash
curl -s http://localhost:5080/api/cache
```

Her yanıt `{ "data": ..., "queries": [...] }` biçimindedir. `queries`, o istek sırasında yazılan
LookupReplica satırlarıdır.

## Redis (Distributed / Hybrid): bu web örneğinde yok

Bu modlar `LookupReplica.StackExchangeRedis` paketiyle kullanılabilir. Bu web örneği Redis'e referans
vermediği için yalnızca InMemory modunda çalışır ve Redis adımları bu planda yer almaz. Kurulum ve
kullanım için README'deki "Redis (Distributed and Hybrid)" bölümüne bakın.
