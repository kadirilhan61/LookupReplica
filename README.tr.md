<div align="center">

# LookupReplica

**EF Core lookup tabloları için ücretsiz ve açık kaynak cache.**<br>
Ülkeler, para birimleri, durumlar gibi referans verilerini belleğe veya Redis'e kopyalar ve
mevcut LINQ sorgularınızı veritabanına gitmeden yanıtlar.

[![CI](https://github.com/kadirilhan61/LookupReplica/actions/workflows/ci.yml/badge.svg)](https://github.com/kadirilhan61/LookupReplica/actions/workflows/ci.yml)
[![NuGet](https://img.shields.io/nuget/vpre/LookupReplica.EntityFrameworkCore.svg?label=nuget)](https://www.nuget.org/packages/LookupReplica.EntityFrameworkCore)
[![NuGet indirme](https://img.shields.io/nuget/dt/LookupReplica.EntityFrameworkCore.svg?label=indirme)](https://www.nuget.org/packages/LookupReplica.EntityFrameworkCore)
[![Lisans: MIT](https://img.shields.io/badge/lisans-MIT-blue.svg)](LICENSE)
![.NET](https://img.shields.io/badge/.NET-8%20%7C%209%20%7C%2010-512BD4)
![EF Core](https://img.shields.io/badge/EF%20Core-8%20%7C%209%20%7C%2010-512BD4)
[![PR'lara açık](https://img.shields.io/badge/PR-a%C3%A7%C4%B1k-brightgreen.svg)](CONTRIBUTING.md)
[![GitHub stars](https://img.shields.io/github/stars/kadirilhan61/LookupReplica?style=social)](https://github.com/kadirilhan61/LookupReplica/stargazers)

[English](README.md) · **Türkçe**

</div>

---

Her uygulamada vardır: ülkeler, para birimleri, durumlar, kategoriler, birimler. Neredeyse her
istekte okunan ama yılda birkaç kez değişen küçük tablolar. LookupReplica bu tabloların bir
kopyasını uygulamanızın yanında tutar ve mevcut EF Core sorgularınızı bu kopyadan yanıtlar.

```csharp
// Mevcut EF Core sorgunuz. LookupReplica ile bellekte çalışır: SQL yok, veritabanına gidiş yok.
var turkiye = await db.Countries.FirstOrDefaultAsync(c => c.Code == "TR");
```

> [!TIP]
> **LookupReplica MIT lisanslı, açık kaynak ve ticari kullanım dahil her kullanım için ücretsizdir.**
> Veritabanınızın yükünü azaltıyorsa lütfen **[⭐ repoya yıldız verin](https://github.com/kadirilhan61/LookupReplica/stargazers)**.
> Yıldızlar, projeyi diğer .NET geliştiricilerinin bulmasını ve projenin yaşamasını sağlar.

> **Durum: erken önizleme.** InMemory, Distributed ve Hybrid (Redis) modları tamamlandı ve EF Core
> 8, 9 ve 10 üzerinde test edildi. Sıradaki adımlar için [yol haritasına](#yol-haritası) bakın.
> Geri bildirim ve katkılarınızı bekliyoruz.

## Neden LookupReplica?

- **Kodunuz aynı kalır.** Repository sarmalayıcıları ya da her sorgunun etrafında `GetOrCreate`
  çağrıları yok: tabloyu işaretleyin ve LINQ yazmaya devam edin.
- **Önce doğruluk, sonra hız.** Bir sorgu yalnızca cache veritabanıyla birebir aynı cevabı
  verebiliyorsa cache'ten yanıtlanır. Diğer her şey, LookupReplica hiç yokmuş gibi veritabanına gider.
- **Kendi yazdığınız değişikliklerden sonra asla eski veri yok.** `SaveChanges`, `ExecuteUpdate` ve
  `ExecuteDelete` tabloyu, transaction commit edildikten sonra yeniden yükler.
- **Ne yaptığını görebilirsiniz.** Her sorgu için tek satırlık Debug logu, sorgunun cache'ten mi
  yanıtlandığını yoksa neden veritabanına gittiğini söyler.

## Özellikler

- **Tabloyu işaretleyin, bitti.** Entity'ye `[LookupTable]` ekleyin ya da `OnModelCreating` içinde `.IsLookupTable()` çağırın.
- **Sorgu değişikliği yok.** `Where`, `FirstOrDefault`, `ToList`, `Count`, `Any`, `Select`, `OrderBy`,
  lookup tabloları arasındaki join'ler ve bunların async karşılıkları cache'ten yanıtlanır.
- **Güvenli geri dönüş.** Cache'in doğru yanıtlayamayacağı her şey her zamanki gibi veritabanına gider:
  navigation property'ler, `Include`, takip edilen (tracked) entity'ler, `EF.Functions`, raw SQL, diğer tablolarla join'ler.
- **EF Core ile senkron kalır.** Bir lookup tablosuna yapılan `SaveChanges`, `ExecuteUpdate` ve
  `ExecuteDelete` o tabloyu yeniden yükler. Transaction içindeyse yükleme commit'i bekler, rollback cache'e hiç ulaşmaz.
- **Yük altında güvenli.** Eşzamanlı yeniden yüklemelerde eski okuma yeniyi ezemez. Commit'ten sonra
  iptal edilen bir istek de cache'i yine yeniden yükler.
- **Her veritabanı için ayrı cache.** Her veritabanının (örneğin her tenant'ın) kendi cache
  kopyası vardır. Bir değişiklik, kaydedildiği veritabanını yeniler; başka bir tenant'ın cache'ine
  dokunmaz.
- **Global query filter'lar.** Filter'lı lookup tabloları tüm satırlarıyla cache'lenir; EF Core'un
  query filter'ı cache'teki satırlara güncel context'in değerleriyle uygulanır.
- **İsteğe bağlı kopyalama.** `CloneReturnedEntities` ayarını açarak dönen entity'lerin kopyasını
  alın; böylece bir sorgu sonucunu değiştirmek cache'i ya da başka sorguların sonucunu etkilemez.
- **İzlenebilir.** Cache yanıtları, veritabanına dönüşler ve tablo yüklemeleri için OpenTelemetry'ye
  hazır metrikler ve activity'ler.
- **Startup'ta yüklenir.** Tablolar uygulama ayağa kalkarken bir kez okunur.
- **Güvenlik önlemleri.** `MaxRowCount`'tan fazla satırı olan tablo cache'lenmez. Yüklenemeyen
  tablonun sorguları veritabanına gider.
- **Cache modları.** Process içinde `InMemory`, ya da `LookupReplica.StackExchangeRedis` ile
  Redis üzerinde `Distributed` ve `Hybrid`.

## Kurulum

```bash
dotnet add package LookupReplica.EntityFrameworkCore --prerelease
```

`[LookupTable]` attribute'u bağımlılığı olmayan `LookupReplica.Core` paketindedir. Böylece domain
projeniz EF Core'a referans vermeden bu attribute'u kullanabilir.

Redis modları için StackExchange.Redis provider'ını da kurun:

```bash
dotnet add package LookupReplica.StackExchangeRedis --prerelease
```

## Hızlı başlangıç

**1. Lookup tablolarınızı işaretleyin**

```csharp
[LookupTable]
public class Country
{
    public int Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
}

// ya da OnModelCreating içinde:
modelBuilder.Entity<Currency>().IsLookupTable();
```

**2. LookupReplica'yı kaydedin**

```csharp
builder.Services.AddDbContext<AppDbContext>(options => options
    .UseSqlServer(connectionString)
    .UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking) // önerilir, aşağıya bakın
    .UseLookupReplica());

builder.Services.AddLookupReplica<AppDbContext>(options =>
{
    options.Mode = LookupCacheMode.InMemory;
    options.MaxRowCount = 10_000;
});
```

Cache'ten gelen entity'leri EF Core takip edemez. Bu yüzden entity döndüren **tracking** sorgular
veritabanına gider. `Count` ya da `Select(c => c.Name)` gibi sayı veya projeksiyon döndüren sorgular
yine cache'ten yanıtlanır. Yukarıdaki gibi varsayılanı no-tracking yapın ya da lookup sorgularına
`AsNoTracking()` ekleyin. Güncelleyeceğiniz satırı `AsTracking()` ile okuyun.

**3. Her zamanki gibi sorgulayın**

```csharp
var european = await db.Countries.Where(c => c.RegionId == 1).ToListAsync(); // cache
var count    = await db.Countries.CountAsync();                               // cache
var orders   = await db.Orders.Where(o => o.CountryId == 1).ToListAsync();   // veritabanı

var row = await db.Countries.AsTracking().SingleAsync(c => c.Code == "TR");   // veritabanı, takip edilir
row.Name = "Türkiye";
await db.SaveChangesAsync();                                                  // Country yeniden yüklenir
```

## Örnekleri deneyin

**Web demosu.** Her satır için veritabanındaki değeri, cache'teki değeri ve ikisinin uyuşup
uyuşmadığını gösteren bir sayfa. Ülke ekleyin, adını değiştirin, silin, birini LookupReplica'nın
haberi olmadan değiştirin ve her işlemin adım adım açıklamasını görün.

```bash
dotnet run --project samples/LookupReplica.WebSample
```

Ardından http://localhost:5080 adresini açın. Adım adım test senaryoları
[samples/LookupReplica.WebSample/TEST-PLAN.tr.md](samples/LookupReplica.WebSample/TEST-PLAN.tr.md) dosyasında.

**Konsol örneği.** Aynı akış bir script olarak: startup yüklemesi, cache'ten yanıtlanan sorgular,
veritabanına giden sorgular ve nedenleri, `SaveChanges` sonrası yeniden yükleme.

```bash
dotnet run --project samples/LookupReplica.Sample
```

```
▶ 2. ToListAsync on a lookup table
    ↳ Answered from cache: Country
▶ 7. Navigation property (not loaded in the cache)
    ↳ Sent to database: navigation Country.Region is not loaded in the cache
▶ 8. Insert with SaveChanges: the table is reloaded
    ↳ Loaded 5 rows of lookup table Country.
```

İki örnek de EF Core InMemory provider kullanır, veritabanı kurmanız gerekmez.

## Sorgunun nereden yanıtlandığını görmek

`LookupReplica` kategorisi için Debug loglarını açın. Lookup tablosundaki her sorgu tek satır log
yazar: `Answered from cache: Country` veya `Sent to database: <neden>`.

```json
{ "Logging": { "LogLevel": { "LookupReplica": "Debug" } } }
```

## Metrikler ve OpenTelemetry

LookupReplica, metriklerini `LookupReplica` meter'ına ve trace'lerini `LookupReplica` activity
source'una, standart .NET `System.Diagnostics.Metrics` ve `ActivitySource` API'leriyle yazar.
OpenTelemetry ile toplayın:

```csharp
builder.Services.AddOpenTelemetry()
    .WithMetrics(metrics => metrics.AddMeter(LookupReplicaDiagnostics.MeterName))
    .WithTracing(tracing => tracing.AddSource(LookupReplicaDiagnostics.ActivitySourceName));
```

| Metrik | Tür | Etiketler | Açıklama |
|---|---|---|---|
| `lookupreplica.queries` | Counter | `lookupreplica.outcome` (`cache`/`database`), `lookupreplica.tables` | Lookup tablolarındaki sorgular |
| `lookupreplica.query.fallbacks` | Counter | `lookupreplica.reason` | Veritabanına gönderilen sorgular ve nedeni |
| `lookupreplica.cache.query.duration` | Histogram (sn) | `lookupreplica.outcome`, `lookupreplica.tables` | Cache'teki satırlardan yanıtlama süresi |
| `lookupreplica.table.loads` | Counter | `lookupreplica.table`, `lookupreplica.outcome` | Tablo yüklemeleri (`loaded`, `too_large`, `skipped`, `failed`, `canceled`, `loaded_by_other`, `missing_after_load`) |
| `lookupreplica.table.load.duration` | Histogram (sn) | `lookupreplica.table`, `lookupreplica.outcome` | Tablo yükleme süresi |
| `lookupreplica.table.rows` | Histogram | `lookupreplica.table` | Tablo yüklenirken okunan satır sayısı |

Activity'ler: `lookupreplica.query` (`lookupreplica.outcome`, `lookupreplica.tables` ve veritabanına
düşünce `lookupreplica.reason` etiketleri) ve `lookupreplica.load` (`lookupreplica.table`,
`lookupreplica.outcome` ve yüklendiğinde `lookupreplica.rows` etiketleri).

## Nasıl çalışır

```
db.Countries.Where(c => c.Code == "TR").FirstOrDefault()
        │
        ▼
LookupQueryCompiler  (EF Core'un IQueryCompiler'ını sarar)
   ├─ Sorgudaki her tablo cache'lenmiş bir lookup tablosu mu?
   ├─ Sadece bellekte de aynı sonucu veren operatörler mi kullanılıyor?
   │
   ├─ evet  → tablo cache'teki satırlarla değiştirilir, sorguyu derlenmiş bir LINQ-to-Objects delegate'i çalıştırır
   └─ hayır → EF Core'un kendi derleyicisi sorguyu SQL'e çevirir, LookupReplica hiç yokmuş gibi
```

LookupReplica, EF Core'un query compiler'ını decorator pattern ile sarar. Böylece senkron ya da
asenkron her LINQ sorgusunu EF Core çevirmeden önce görür. `Where` ve `ToList` extension metotlardır
ve override edilemez; her sorgunun geçtiği tek nokta query compiler'dır.

Bellekte bir sorgu çalıştırmanın en yavaş kısmı expression tree'yi derlemektir. Bu yüzden LookupReplica
her sorgu *şeklini* bir kez derler. Sabitler ve yakalanan değişkenler parametreye dönüşür: `c.Code == code`
ilk çalıştığında derlenir ve diğer her `code` için yeniden kullanılır. Bu şekilde derlenemeyen sorgular da
yine bellekte, LINQ to Objects'in kendi query provider'ıyla çalışır.

250 satırlık bir tabloda (Apple M serisi, .NET 10, karşılaştırma için veritabanı olarak bellek içi SQLite):

| Sorgu | Cache'ten | Veritabanından |
|---|---|---|
| `FirstOrDefault(c => c.Code == code)` | ~11–30 µs | ~80 µs |
| `Where(...).ToList()` | ~27 µs | |
| `Count()` | ~14 µs | |
| İki lookup tablosunun join'i | ~54 µs | |

Gerçek bir veritabanında ağ gidiş-dönüşü de eklendiği için fark daha büyüktür.

## Cache'ten ne yanıtlanır

| Sorgu | Yanıtlayan |
|---|---|
| `Where`, `Select`, `OrderBy`, `First(OrDefault)`, `Single(OrDefault)`, `Any`, `All`, `Count`, `Sum`, `Min`, `Max`, `Skip`, `Take`, `Distinct`, `GroupBy`... | cache |
| Async karşılıkları (`ToListAsync`, `FirstOrDefaultAsync`, `CountAsync`, `AsAsyncEnumerable`...) | cache |
| Lookup tabloları arasındaki join'ler ve alt sorgular | cache |
| `AsNoTracking`, `TagWith` | cache (sonucu değiştirmezler) |
| Global query filter'lar | cache (cache'teki satırlara güncel context'in değerleriyle uygulanır) |
| `IgnoreQueryFilters` | cache (filter'ın gizleyeceği satırları döndürür) |
| Entity içermeyen sayı veya projeksiyon döndüren tracking sorgu | cache |
| Entity döndüren tracking sorgu, `AsTracking()` | veritabanı |
| Navigation property'ler (`c.Region.Name`), `Include` | veritabanı |
| Lookup olmayan bir tabloyu da okuyan her sorgu | veritabanı |
| `EF.Functions`, `EF.Property`, `FromSql`, kullanıcı tanımlı DB fonksiyonları | veritabanı |
| `.BypassLookupCache()` | veritabanı |
| Henüz yüklenmemiş, `MaxRowCount`'u aşan ya da yüklenemeyen tablo | veritabanı |
| Lookup tabloları henüz yüklenmemiş bir veritabanına bağlı context | veritabanı |

## Cache'in senkron kalması

| Değişiklik | Ne olur |
|---|---|
| Lookup tablosuna dokunan `SaveChanges(Async)` | Tablo, kayıttan hemen sonra yeniden yüklenir |
| Aynısı, `BeginTransaction` içinde | `Commit`'ten sonra yüklenir; `Rollback`'te atılır |
| Aynısı, `TransactionScope` içinde | Scope commit edildiğinde yüklenir |
| `ExecuteUpdate(Async)` / `ExecuteDelete(Async)` | Tablo yeniden yüklenir |
| EF Core dışından yapılan değişiklik (SQL script, başka servis, `Database.ExecuteSql`) | `LookupTableLoader.ReloadAsync(...)` çağırın ya da periyodik yenileme için `RefreshInterval` ayarlayın |
| `UseTransaction`'a verdiğiniz ve kendiniz commit ettiğiniz `DbTransaction` | EF Core bu commit'i görmez: ardından `ReloadAsync(...)` çağırın |

```csharp
// Bu uygulamanın dışından yapılan bir değişiklikten sonra:
await loader.ReloadAsync(typeof(AppDbContext), new[] { typeof(Country) });

// Bir tenant'ın veritabanını yükleme veya yeniden yükleme:
await loader.LoadAllAsync(tenantDb);
await loader.ReloadAsync(tenantDb, new[] { typeof(Country) });
```

## Seçenekler

| Seçenek | Varsayılan | Açıklama |
|---|---|---|
| `Mode` | `InMemory` | `InMemory`, `Distributed` veya `Hybrid` |
| `KeyPrefix` | `lookupreplica` | Tüm cache key'lerinin ön eki |
| `MaxRowCount` | `10000` | Daha fazla satırı olan tablolar cache'lenmez |
| `LoadOnStartup` | `true` | Uygulama ayağa kalkarken tüm lookup tablolarını yükle |
| `ThrowOnLoadFailure` | `false` | Yüklenemeyen tabloda loglamak yerine hata fırlat |
| `RefreshInterval` | `null` | EF Core dışı değişiklikler için tüm lookup tablolarını arka planda ne sıklıkla yeniden yükleyeceği; `null` kapatır |
| `CloneReturnedEntities` | `false` | Cache'ten dönen entity'lerin kopyasını döndür; böylece çağıranlar cache'i değiştirmeden entity'leri değiştirebilir |

## Cache modları

| Mod | Satırlar nerede | Durum |
|---|---|---|
| `InMemory` | Her uygulama örneğinin kendi belleğinde | ✅ hazır |
| `Distributed` | Tek ortak kopya Redis'te; her sorgu sürümünü kontrol eder | ✅ hazır |
| `Hybrid` | Ortak kopya Redis'te, her örnekte ayrıca bellek kopyası; Redis pub/sub ile yenilenir | ✅ hazır |

Redis LINQ çalıştıramaz, bu yüzden sorgular her zaman bellekte çalışır. `Distributed` modda her sorgu
tablonun snapshot sürümünü Redis'ten okur (birkaç bayt). Snapshot'ın tamamını ise yalnızca sürüm,
instance'ın son okuduğu kopyadan farklıysa indirir; böylece her sorgu Redis'teki en güncel snapshot'ı
görür. `Hybrid` modda sorgular Redis'e sormadan yerel kopyayı kullanır, Redis pub/sub örnekleri senkron
tutar. İki modda da her tablonun bir kopyası her instance'ın belleğinde durur.

## Redis (Distributed ve Hybrid)

Redis provider'ını `AddLookupReplica`'nın döndürdüğü builder'a kaydedin:

```csharp
builder.Services.AddLookupReplica<AppDbContext>(options =>
{
    options.Mode = LookupCacheMode.Hybrid; // ya da LookupCacheMode.Distributed
}).UseStackExchangeRedis("localhost:6379");
```

`UseStackExchangeRedis` bir bağlantı dizesi, `ConfigurationOptions` ya da sizin yönettiğiniz mevcut
bir `IConnectionMultiplexer` kabul eder. Bağlantıyı LookupReplica oluşturursa onu kendisi de dispose eder.

LookupReplica'nın oluşturduğu bağlantı `AbortOnConnectFail = false` ile ve siz başka bir backlog
politikası ayarlamadıysanız `BacklogPolicy.FailFast` ile açılır. Redis kapalıyken de uygulama açılır;
sorgular Redis'i beklemeden hemen veritabanına gider. Kendi verdiğiniz bağlantı için de aynı ayarları
kullanın.

- Snapshot'lar Redis'te bellekteki cache ile aynı anahtarlarda saklanır
  (`{KeyPrefix}:{context}:{entity}`) ve private alanlar dahil alan alan JSON olarak serileştirilir.
  Private setter'ı olan, parametresiz constructor'ı olmayan ya da türetilmiş tipteki entity'ler
  yüklendikleri gibi geri gelir. LookupReplica'nın eski bir sürümünün yazdığı snapshot yok sayılır;
  tablo yeniden yüklenene kadar sorguları veritabanına gider.
- Bir snapshot yalnızca lookup tablolarının kendi entity tiplerinden ve onların türevlerinden nesne
  oluşturabilir. Payload'daki tip adları uygulamanın EF Core modellerindeki lookup tablolarıyla
  eşleştirilir, hiçbir zaman adından yüklenmez; böylece Redis'e yazabilen biri uygulamaya başka bir tip
  oluşturtamaz. Yine de Redis'i uygulamanıza özel tutun, çünkü içeriği sorgulara cevap olarak döner.
- Redis'e yazma başarısız olursa instance o tabloyu veritabanından yanıtlar ve anahtarı ilk fırsatta
  Redis'ten siler; böylece hiçbir instance eski snapshot'ı okumaya devam etmez.
- `Hybrid` modunda her instance yerel bir kopya tutar; başka bir instance tabloyu kaydettiğinde ya
  da kaldırdığında bu kopya `{KeyPrefix}:invalidation` pub/sub kanalıyla geçersiz kılınır. Bir
  sonraki sorgu snapshot'ı Redis'ten yeniden okur. Kanala abone olunana kadar, örneğin startup'ta
  Redis kapalıysa, instance `Distributed` modundaki gibi her sorguda Redis'ten okur.
- Farklı bir `KeyPrefix` hem anahtarları hem pub/sub kanalını izole eder; böylece birden fazla
  uygulama aynı Redis sunucusunu paylaşabilir.
- Birden fazla instance aynı tabloyu startup'ta yüklerken Redis kilidi (`{key}:load-lock`) yalnızca bir
  instance'ın satırları veritabanından okumasına izin verir; diğerleri snapshot'ı bekler. Kilidi tutan
  instance yükleme sürdükçe kilidi yeniler, böylece yavaş bir yükleme kilidi kaybetmez; o instance
  durursa kilit 30 saniye sonra düşer.

## Bilinmesi gerekenler

- **Takip edilen entity'ler veritabanından gelir.** [Hızlı başlangıç](#hızlı-başlangıç) bölümüne bakın:
  varsayılanı no-tracking yapın ya da lookup sorgularında `AsNoTracking()` kullanın.
- **Cache'ten gelen entity'lere varsayılan olarak salt okunur davranın.** No-tracking sorgular
  cache'teki aynı nesneleri döndürür; birini kaydetmeden değiştirmek, diğer sorguların gördüğünü de
  değiştirir. Çağıranların dönen entity'leri değiştirmesi gerekiyorsa `CloneReturnedEntities = true`
  ayarlayın; her sorgu sahip olunan nesne ve koleksiyonlar, complex type değerleri, diziler ve primitive
  koleksiyonlarla birlikte kendi kopyalarını alır.
- **Null değerler veritabanına göre davranır.** SQL bir null'ı ifade boyunca taşır, LINQ to Objects ise
  hata fırlatır: null bir string'in metodunu çağırmak, null bir nullable'ın `.Value`'sunu okumak ya da
  left join'de eşleşmeyen satırı okumak gibi. Bellekte böyle bir değerle karşılaşan sorguyu veritabanı
  yanıtlar, yani sonuç veritabanınınkiyle aynıdır. Sorgunun cache'te kalması için önce null kontrolü
  yapın (`c.Note != null && c.Note.Contains("x")`).
- **String karşılaştırma ve sıralama veritabanına değil .NET'e göre yapılır.** `c.Code == "tr"` bellekte
  büyük/küçük harfe duyarlıdır, SQL Server collation'ı ise duyarsız olabilir. `OrderBy(c => c.Name)`
  kolonun collation'ına göre değil, uygulamanın culture ayarına göre sıralar. Sunucunun culture ayarı
  diğer sonuçları değiştirmez: `ToUpper()` ve `ToLower()`, `ToUpperInvariant()` ve `ToLowerInvariant()`
  olarak çalışır; `StartsWith`, `EndsWith`, `IndexOf`, `CompareTo` ve `string.Compare` ordinal
  karşılaştırır. Böylece tr-TR ile çalışan bir uygulama "i" harfini "İ" yapmaz.
- **Tenant başına ayrı veritabanı.** Her veritabanının kendi cache kayıtları vardır; anahtarlar
  bağlantı dizesinin parola içermeyen hash'i ile ayrılır. Bir tenant'ı `LoadAllAsync(tenantDb)` ile
  yükleyin; `SaveChanges` kaydedilen tenant'ı yeniler. Tabloları henüz yüklenmemiş tenant'ın sorguları
  veritabanına gider ve periyodik yenileme context'in varsayılan veritabanını yeniler.
- **Global query filter'lar bellekte güncel context'in değerleriyle değerlendirilir.** Veritabanına
  ihtiyaç duyan bir filter (navigation property'ler, `EF.Functions`, alt sorgular) sorguyu
  veritabanına gönderir. `IgnoreQueryFilters()` ve EF Core 10'da adlandırılmış filter'ları anahtarla
  atlama desteklenir.
- **Kalıtım hiyerarşisinde kök tipi işaretleyin.** Türetilmiş tiplerin sorguları kökün satırlarından yanıtlanır.

## Uyumluluk

| | Desteklenen |
|---|---|
| .NET | 8, 9, 10 |
| EF Core | 8, 9, 10 |
| Provider'lar | SQL Server, PostgreSQL, MySQL, SQLite, Oracle ve diğer relational provider'lar, ayrıca EF Core InMemory provider |

## Yol haritası

- [x] Attribute veya fluent API ile lookup işaretleme
- [x] Startup yüklemesi, `MaxRowCount`, yükleme hatasında veritabanına dönüş
- [x] EF Core query compiler üzerinden sorgu yakalama, senkron ve asenkron
- [x] `SaveChanges`, transaction, `ExecuteUpdate` ve `ExecuteDelete` ile senkronizasyon
- [x] `LookupReplica.StackExchangeRedis`: `Distributed` ve `Hybrid` modlar, pub/sub ile geçersiz kılma
- [x] Bir tabloyu veritabanından yalnızca bir örneğin yüklemesi için distributed lock
- [x] EF Core dışı değişiklikler için periyodik yenileme
- [x] Tenant veritabanı başına cache
- [x] Global query filter desteği
- [x] Dönen entity'leri isteğe bağlı kopyalama
- [x] Metrikler ve OpenTelemetry
- [x] Daha hızlı bellek içi sorgular için derlenmiş expression cache'i

Bunlardan birini daha erken mi istiyorsunuz? Bir issue açın ya da mevcut olana 👍 ile oy verin.

## Açık kaynak ve topluluk

LookupReplica açık olarak geliştirilir ve her boyutta katkıya açıktır: bir hata bildirimi, bir
dokümantasyon düzeltmesi, bir test ya da yol haritasından koca bir özellik.

- 🐛 **Hata buldunuz ya da fikriniz mi var?** [Issue açın](https://github.com/kadirilhan61/LookupReplica/issues/new/choose).
- 💬 **Sorular ve fikirler:** [GitHub Discussions](https://github.com/kadirilhan61/LookupReplica/discussions).
- 🛠️ **Katkı vermek mi istiyorsunuz?** [CONTRIBUTING.md](CONTRIBUTING.md) ve
  [`good first issue`](https://github.com/kadirilhan61/LookupReplica/issues?q=is%3Aissue+is%3Aopen+label%3A%22good+first+issue%22)
  etiketli issue'larla başlayın.
- 🔒 **Güvenlik açığı mı?** Lütfen [SECURITY.md](SECURITY.md) dosyasında anlatıldığı gibi gizli olarak bildirin.
- 🤝 Katılan herkes [Davranış Kuralları](CODE_OF_CONDUCT.md)'na uyar.

```bash
git clone https://github.com/kadirilhan61/LookupReplica.git
cd LookupReplica
dotnet test   # testleri .NET 8, 9 ve 10 üzerinde çalıştırır
```

### Projeye destek olun

- ⭐ **Repoya yıldız verin**: LookupReplica'nın başkaları tarafından bulunmasının en kolay yolu.
- 📣 **Paylaşın**: ekibinize anlatın ya da nasıl kullandığınızı yazın.
- 🧪 **Önizlemeyi deneyin** ve eksik olanı bize söyleyin.

### Katkıda bulunanlar

<a href="https://github.com/kadirilhan61/LookupReplica/graphs/contributors">
  <img src="https://contrib.rocks/image?repo=kadirilhan61/LookupReplica" alt="Katkıda bulunanlar">
</a>

### Yıldız geçmişi

<a href="https://star-history.com/#kadirilhan61/LookupReplica&Date">
  <img src="https://api.star-history.com/svg?repos=kadirilhan61/LookupReplica&type=Date" alt="Yıldız geçmişi grafiği" width="600">
</a>

## Lisans

LookupReplica, [MIT Lisansı](LICENSE) ile lisanslanmış açık kaynak bir yazılımdır.
© Kadir İlhan ve katkıda bulunanlar.
