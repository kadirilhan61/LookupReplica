namespace LookupReplica;

/// <summary>Selects where replicated lookup tables are stored.</summary>
public enum LookupCacheMode
{
    /// <summary>
    /// Every application instance keeps its own copy in process memory. Fastest, but instances
    /// only see changes made through themselves.
    /// </summary>
    InMemory = 0,

    /// <summary>
    /// A distributed cache such as Redis holds the only shared copy, and every query checks it: the Redis
    /// provider reads the stored snapshot's version and downloads the snapshot only when it changed.
    /// Requires a distributed <see cref="ILookupCacheProvider"/>.
    /// </summary>
    Distributed = 1,

    /// <summary>
    /// The distributed cache holds the shared copy and every instance also keeps an in-memory copy
    /// that is refreshed when the shared copy changes. Requires a distributed <see cref="ILookupCacheProvider"/>.
    /// </summary>
    Hybrid = 2,
}
