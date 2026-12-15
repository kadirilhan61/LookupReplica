namespace LookupReplica;

/// <summary>Options that control how lookup tables are replicated and served.</summary>
public sealed class LookupReplicaOptions
{
    /// <summary>Where lookup tables are stored. Defaults to <see cref="LookupCacheMode.InMemory"/>.</summary>
    public LookupCacheMode Mode { get; set; } = LookupCacheMode.InMemory;

    /// <summary>
    /// Prefix of every cache key. Use a different prefix per application when several
    /// applications share one distributed cache. Defaults to <c>lookupreplica</c>.
    /// </summary>
    public string KeyPrefix { get; set; } = "lookupreplica";

    /// <summary>
    /// A marked table with more rows than this is not cached and its queries go to the database.
    /// Protects against marking a large table by mistake. Defaults to 10 000.
    /// </summary>
    public int MaxRowCount { get; set; } = 10_000;

    /// <summary>Load every lookup table while the host starts. Defaults to <see langword="true"/>.</summary>
    public bool LoadOnStartup { get; set; } = true;

    /// <summary>
    /// Throw when a table cannot be loaded at startup or by an explicit reload, instead of logging
    /// the error. Defaults to <see langword="false"/>: a table that fails to load is not cached, so
    /// its queries go to the database. Reloads that follow <c>SaveChanges</c> never throw.
    /// </summary>
    public bool ThrowOnLoadFailure { get; set; }

    /// <summary>
    /// How often to reload every lookup table in the background so that changes made outside EF Core
    /// are picked up. <see langword="null"/> (the default) disables periodic refresh. When several
    /// instances share a distributed cache, the load lock lets one instance refresh each table while
    /// the others reuse its snapshot.
    /// </summary>
    public TimeSpan? RefreshInterval { get; set; }

    /// <summary>
    /// Return a copy of each cached entity instead of the cached instance itself. Use this when
    /// callers may change the entities they read without saving them; changes to a copy never reach
    /// the cache or other queries. Defaults to <see langword="false"/>.
    /// </summary>
    public bool CloneReturnedEntities { get; set; }
}
