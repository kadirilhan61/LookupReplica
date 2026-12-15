using System.Text.Json;
using System.Text.Json.Serialization;
using LookupReplica;
using Microsoft.EntityFrameworkCore;

namespace LookupReplica.WebSample;

/// <summary>One row, as the database and as the cache have it.</summary>
/// <param name="Id">The primary key.</param>
/// <param name="State">synced, stale (values differ), notInCache (only in the database) or deletedInDatabase (only in the cache).</param>
/// <param name="Database">The row in the database, or null.</param>
/// <param name="Cache">The row in the cache, or null.</param>
public sealed record RowStatus(object Id, string State, JsonElement? Database, JsonElement? Cache);

/// <summary>A table compared between the database and the cache.</summary>
public sealed record TableStatus(
    string Table,
    string CacheKey,
    bool Cached,
    string? NotCachedReason,
    DateTimeOffset? LoadedAt,
    int DatabaseRows,
    int? CacheRows,
    int Differences,
    IReadOnlyList<RowStatus> Rows)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>Reads the table from the database (bypassing the cache) and compares it with the cache.</summary>
    public static async Task<TableStatus> ForAsync<T>(DbSet<T> set, DbContext db, ILookupCacheProvider cache, LookupReplicaOptions options)
        where T : class
    {
        var entityType = db.Model.FindEntityType(typeof(T))!;
        var key = entityType.FindPrimaryKey()!.Properties[0].PropertyInfo!;
        var cacheKey = LookupCacheKeys.For(options.KeyPrefix, db.GetType(), entityType.Name);
        var snapshot = cache.Get(cacheKey);

        var databaseRows = (await set.BypassLookupCache().ToListAsync())
            .ToDictionary(row => key.GetValue(row)!, row => JsonSerializer.SerializeToElement(row, Json));
        var cacheRows = snapshot?.Items.Cast<object>()
            .ToDictionary(row => key.GetValue(row)!, row => JsonSerializer.SerializeToElement(row, Json));

        var rows = databaseRows.Keys
            .Union(cacheRows?.Keys ?? Enumerable.Empty<object>())
            .OrderBy(id => id)
            .Select(id =>
            {
                JsonElement? inDatabase = databaseRows.TryGetValue(id, out var d) ? d : null;
                JsonElement? inCache = cacheRows is not null && cacheRows.TryGetValue(id, out var c) ? c : null;
                var state = (inDatabase, inCache) switch
                {
                    (not null, null) => "notInCache",
                    (null, not null) => "deletedInDatabase",
                    _ when inDatabase!.Value.GetRawText() == inCache!.Value.GetRawText() => "synced",
                    _ => "stale",
                };
                return new RowStatus(id, state, inDatabase, inCache);
            })
            .ToList();

        string? notCachedReason = null;
        if (!entityType.IsLookupTable())
        {
            notCachedReason = "not marked as a lookup table";
        }
        else if (entityType.GetDeclaredQueryFilters().Count > 0)
        {
            notCachedReason = "has a global query filter, which LookupReplica does not cache yet";
        }
        else if (snapshot is null)
        {
            notCachedReason = "not loaded, too large, or failed to load";
        }

        return new TableStatus(
            entityType.ClrType.Name,
            cacheKey,
            snapshot is not null,
            notCachedReason,
            snapshot?.LoadedAt,
            databaseRows.Count,
            snapshot?.Count,
            snapshot is null ? 0 : rows.Count(r => r.State != "synced"),
            rows);
    }
}
