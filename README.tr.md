<div align="center">

# LookupReplica

**EF Core lookup tablolarınızı belleğe veya Redis'e kopyalayın, LINQ sorgularını veritabanına hiç gitmeden yanıtlayın.**

[![CI](https://github.com/kadirilhan61/LookupReplica/actions/workflows/ci.yml/badge.svg)](https://github.com/kadirilhan61/LookupReplica/actions/workflows/ci.yml)
[![NuGet](https://img.shields.io/nuget/vpre/LookupReplica.EntityFrameworkCore.svg?label=nuget)](https://www.nuget.org/packages/LookupReplica.EntityFrameworkCore)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)
![.NET](https://img.shields.io/badge/.NET-8%20%7C%209%20%7C%2010-512BD4)
![EF Core](https://img.shields.io/badge/EF%20Core-8%20%7C%209%20%7C%2010-512BD4)

[English](README.md) · **Türkçe**

</div>

---

Her uygulamada vardır: ülkeler, para birimleri, durumlar, kategoriler, birimler. Neredeyse her
istekte okunan, yılda birkaç kez değişen küçük tablolar. LookupReplica bu tabloların bir kopyasını
uygulamanın yanında tutar ve mevcut EF Core sorgularınızı bu kopyadan yanıtlar.

```csharp
// Uygulama kodu değişmez. LookupReplica ile bu sorgu bellekte çalışır, hiç SQL gönderilmez.
var turkiye = await db.Countries.FirstOrDefaultAsync(c => c.Code == "TR");
```

> **Durum: erken önizleme.** InMemory, Distributed ve Hybrid (Redis) modları tamamlandı ve EF Core
> 8, 9 ve 10 üzerinde test edildi. Sıradaki adımlar için [yol haritasına](#yol-haritası) bakın.
> Geri bildirim ve katkılarınızı bekliyoruz.

## Özellikler

- **Tabloyu işaretleyin, gerisi hazır.** Entity'ye `[LookupTable]` ekleyin ya da `OnModelCreating` içinde `.IsLookupTable()` çağırın.
- **Sorgularınız değişmez.** `Where`, `FirstOrDefault`, `ToList`, `Count`, `Any`, `Select`, `OrderBy`,
  lookup tabloları arasındaki join'ler ve bunların async karşılıkları cache'ten yanıtlanır.
- **Güvenli geri dönüş.** Cache'in doğru yanıtlayamayacağı her sorgu her zamanki gibi veritabanına gider:
  navigation property'ler, `Include`, tracking sorguları, `EF.Functions`, raw SQL, başka tablolarla join'ler.
- **EF Core ile senkron.** Bir lookup tablosundaki `SaveChanges`, `ExecuteUpdate` ve `ExecuteDelete`
  o tabloyu yeniden yükler. Transaction içindeyse yükleme commit'i bekler. Rollback olan veri cache'e girmez.
- **Startup'ta yükleme.** Tablolar host ayağa kalkarken bir kez okunur.
- **Güvenlik sınırları.** `MaxRowCount`'tan fazla satırı olan tablo cache'lenmez. Yüklenemeyen tablo
  veritabanından okunmaya devam eder.
- **Cache modları.** Process içinde `InMemory`, ya da `LookupReplica.StackExchangeRedis` ile
  Redis üzerinde `Distributed` ve `Hybrid`.

## Kurulum

```bash
dotnet add package LookupReplica.EntityFrameworkCore --prerelease
```

`[LookupTable]` attribute'u bağımlılığı olmayan `LookupReplica.Core` paketinde. Böylece domain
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
    .UseLookupReplica());

builder.Services.AddLookupReplica<AppDbContext>(options =>
{
    options.Mode = LookupCacheMode.InMemory;
    options.MaxRowCount = 10_000;
});
```

**3. Her zamanki gibi sorgulayın**

```csharp
var european = await db.Countries.Where(c => c.RegionId == 1).ToListAsync(); // cache
var count    = await db.Countries.CountAsync();                               // cache
var orders   = await db.Orders.Where(o => o.CountryId == 1).ToListAsync();   // veritabanı
```

## Örneği deneyin

EF Core InMemory provider üzerinde çalışan bir konsol uygulaması her adımı gösterir: startup
yüklemesi, cache'ten yanıtlanan sorgular, veritabanına giden sorgular ve nedenleri, `SaveChanges`
sonrası yeniden yükleme.

```bash
dotnet run --project samples/LookupReplica.Sample
```

Tarayıcıdan denemek isterseniz `samples/LookupReplica.WebSample`, http://localhost:5080 adresinde bir
test sayfası açar: cache içeriği, gerçek veritabanı satırları ve her sorgunun nereden yanıtlandığı yan
yana görünür. Adım adım test senaryoları için
[TEST-PLAN.tr.md](samples/LookupReplica.WebSample/TEST-PLAN.tr.md) dosyasına bakın.

```bash
dotnet run --project samples/LookupReplica.WebSample
```

```
▶ 2. ToListAsync on a lookup table
    ↳ Answered from cache: Country
▶ 7. Navigation property (not loaded in the cache)
    ↳ Sent to database: navigation Country.Region is not loaded in the cache
▶ 8. Insert with SaveChanges: the table is reloaded
    ↳ Loaded 5 rows of lookup table Country.
```

## Sorgunun nereden yanıtlandığını görmek

`LookupReplica` kategorisi için Debug loglarını açın. Lookup tablosundaki her sorgu tek satır log
yazar: `Answered from cache: Country` veya `Sent to database: <neden>`.

```json
{ "Logging": { "LogLevel": { "LookupReplica": "Debug" } } }
```

## Nasıl çalışır

```
db.Countries.Where(c => c.Code == "TR").FirstOrDefault()
        │
        ▼
LookupQueryCompiler  (EF Core'un IQueryCompiler servisini sarar)
   ├─ Sorgudaki her tablo cache'lenmiş bir lookup tablosu mu?
   ├─ Sadece bellekte de aynı sonucu veren operatörler mi kullanılıyor?
   │
   ├─ evet → tablo cache'teki satırlarla değiştirilir, sorguyu LINQ-to-Objects çalıştırır
   └─ hayır → sorguyu EF Core'un kendi compiler'ı SQL'e çevirir, LookupReplica hiç yokmuş gibi
```

LookupReplica, EF Core'un query compiler'ını decorator pattern ile sarar. Böylece senkron ya da
async her LINQ sorgusunu EF Core SQL'e çevirmeden önce görür. `Where` ve `ToList` extension
method'dur ve override edilemez. Her sorgunun geçtiği tek nokta query compiler'dır.

## Neler cache'ten yanıtlanır

| Sorgu | Kaynak |
|---|---|
| `Where`, `Select`, `OrderBy`, `First(OrDefault)`, `Single(OrDefault)`, `Any`, `All`, `Count`, `Sum`, `Min`, `Max`, `Skip`, `Take`, `Distinct`, `GroupBy`... | cache |
| Async karşılıkları (`ToListAsync`, `FirstOrDefaultAsync`, `CountAsync`, `AsAsyncEnumerable`...) | cache |
| Lookup tabloları arasındaki join ve alt sorgular | cache |
| `AsNoTracking`, `TagWith`, `IgnoreQueryFilters` | cache (sonucu değiştirmezler) |
| Navigation property'ler (`c.Region.Name`), `Include` | veritabanı |
| `AsTracking()` (entity'yi güncellemeniz gerektiğinde) | veritabanı |
| Lookup olmayan bir tabloyu da okuyan her sorgu | veritabanı |
| `EF.Functions`, `EF.Property`, `FromSql`, kullanıcı tanımlı DB fonksiyonları | veritabanı |
| `.BypassLookupCache()` | veritabanı |
| Henüz yüklenmemiş, `MaxRowCount`'u aşan veya yüklenemeyen tablo | veritabanı |

## Cache'in senkron tutulması

| Değişiklik | Ne olur |
|---|---|
| Lookup tablosuna dokunan `SaveChanges(Async)` | Kayıttan hemen sonra o tablo yeniden yüklenir |
| Aynısı, `BeginTransaction` içinde | `Commit` sonrası yüklenir, `Rollback` olursa atılır |
| Aynısı, `TransactionScope` içinde | Scope commit olduğunda yüklenir |
| `ExecuteUpdate(Async)` / `ExecuteDelete(Async)` | O tablo yeniden yüklenir |
| EF Core dışından yapılan değişiklik (SQL script, başka servis) | `LookupTableLoader.ReloadAsync(...)` çağırın (periyodik yenileme yol haritasında) |

```csharp
// Bu uygulamanın dışında yapılan bir değişiklikten sonra:
await loader.ReloadAsync(typeof(AppDbContext), new[] { typeof(Country) });
```

## Ayarlar

| Ayar | Varsayılan | Açıklama |
|---|---|---|
| `Mode` | `InMemory` | `InMemory`, `Distributed` veya `Hybrid` |
| `KeyPrefix` | `lookupreplica` | Her cache anahtarının ön eki |
| `MaxRowCount` | `10000` | Bundan fazla satırı olan tablo cache'lenmez |
| `LoadOnStartup` | `true` | Host ayağa kalkarken tüm lookup tablolarını yükle |
| `ThrowOnLoadFailure` | `false` | Yüklenemeyen tabloda log yazmak yerine hata fırlat |

## Cache modları

| Mod | Satırlar nerede durur | Durum |
|---|---|---|
| `InMemory` | Her uygulama instance'ının belleğinde | ✅ hazır |
| `Distributed` | Sadece Redis'te, her sorguda okunur | ✅ hazır |
| `Hybrid` | Redis'te ortak kopya, her instance'ta da bellek içi kopya. Kopyalar Redis pub/sub ile güncellenir | ✅ hazır |

Redis LINQ çalıştıramaz, bu yüzden sorgular her zaman bellekte çalışır. `Distributed` modunda
satırlar her sorguda Redis'ten gelir. `Hybrid` modunda yerel kopyadan okunur, Redis de
instance'ları birbiriyle senkron tutar.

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

- Snapshot'lar Redis'te bellekteki cache ile aynı anahtarlarda saklanır
  (`{KeyPrefix}:{context}:{entity}`), JSON olarak serileştirilir.
- `Hybrid` modunda her instance yerel bir kopya tutar; başka bir instance tabloyu kaydettiğinde ya
  da kaldırdığında bu kopya `{KeyPrefix}:invalidation` pub/sub kanalıyla geçersiz kılınır. Bir
  sonraki sorgu snapshot'ı Redis'ten yeniden okur.
- Farklı bir `KeyPrefix` hem anahtarları hem pub/sub kanalını izole eder; böylece birden fazla
  uygulama aynı Redis sunucusunu paylaşabilir.

## Bilinmesi gerekenler

- **Cache'ten dönen entity'ler track edilmez.** Bir lookup satırını güncellemek için onu
  `AsTracking()` ile okuyun, bu sorgu veritabanına gider. Lookup tablosundaki varsayılan (tracking)
  sorgu ise cache'ten, track edilmeden yanıtlanır.
- **Cache'teki entity'lere salt okunur gibi davranın.** Her sorgu aynı cache nesnelerini döndürür.
  Birini kaydetmeden değiştirirseniz diğer sorgular da değişmiş halini görür.
- **String karşılaştırması veritabanına göre değil C#'a göre yapılır.** `c.Code == "tr"` bellekte
  büyük/küçük harfe duyarlıdır. SQL Server collation'ı ise genelde duyarsızdır.
- **Global query filter'ı olan entity'ler henüz cache'lenmiyor.** Bunların sorguları veritabanına gider.
- **Kalıtım hiyerarşisinde kök tipi işaretleyin.** Türetilmiş tiplere yapılan sorgular kök tipin
  satırlarından yanıtlanır.

## Uyumluluk

| | Desteklenen |
|---|---|
| .NET | 8, 9, 10 |
| EF Core | 8, 9, 10 |
| Provider'lar | SQL Server, PostgreSQL, MySQL, SQLite, Oracle ve diğer relational provider'lar, ayrıca EF Core InMemory provider |

## Yol haritası

- [x] Attribute veya fluent API ile lookup işaretleme
- [x] Startup'ta yükleme, `MaxRowCount`, yükleme hatasında veritabanına dönüş
- [x] EF Core query compiler üzerinden sorgu yakalama, senkron ve async
- [x] `SaveChanges`, transaction, `ExecuteUpdate` ve `ExecuteDelete` ile senkronizasyon
- [x] `LookupReplica.StackExchangeRedis`: `Distributed` ve `Hybrid` modları, pub/sub ile invalidation
- [ ] Bir tabloyu veritabanından sadece tek bir instance'ın yüklemesi için distributed lock
- [ ] EF Core dışından yapılan değişiklikler için periyodik yenileme
- [ ] Global query filter desteği
- [ ] Dönen entity'leri isteğe bağlı olarak kopyalama
- [ ] Metrikler ve OpenTelemetry
- [ ] Bellek içi sorgular için derlenmiş expression cache'i

## Katkıda bulunma

Issue ve pull request'lerinizi bekliyoruz. [CONTRIBUTING.md](CONTRIBUTING.md) dosyasına bakın.

```bash
dotnet test   # testleri .NET 8, 9 ve 10 üzerinde çalıştırır
```

LookupReplica işinize yaradıysa GitHub'da verdiğiniz bir ⭐ başkalarının da projeyi bulmasına yardımcı olur.

## Lisans

[MIT](LICENSE) © Kadir İlhan
