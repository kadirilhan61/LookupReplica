using LookupReplica.Internal;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query.Internal;

namespace LookupReplica;

/// <summary>Turns LookupReplica on for a <see cref="DbContext"/>.</summary>
public static class LookupReplicaDbContextOptionsBuilderExtensions
{
    /// <summary>
    /// Answers supported queries on lookup tables from the cache and keeps the cache in sync with
    /// <c>SaveChanges</c>, <c>ExecuteUpdate</c> and <c>ExecuteDelete</c>. Also call
    /// <see cref="LookupReplicaServiceCollectionExtensions.AddLookupReplica{TContext}"/>; without it
    /// every query goes to the database as usual.
    /// </summary>
    /// <param name="optionsBuilder">The options builder of the context.</param>
    /// <returns>The same builder, for chaining.</returns>
    public static DbContextOptionsBuilder UseLookupReplica(this DbContextOptionsBuilder optionsBuilder)
    {
        ArgumentNullException.ThrowIfNull(optionsBuilder);

        optionsBuilder.ReplaceService<IQueryCompiler, LookupQueryCompiler>();
        optionsBuilder.AddInterceptors(LookupSaveChangesInterceptor.Instance, LookupTransactionInterceptor.Instance);
        return optionsBuilder;
    }

    /// <inheritdoc cref="UseLookupReplica(DbContextOptionsBuilder)" />
    /// <typeparam name="TContext">The context type.</typeparam>
    public static DbContextOptionsBuilder<TContext> UseLookupReplica<TContext>(this DbContextOptionsBuilder<TContext> optionsBuilder)
        where TContext : DbContext
        => (DbContextOptionsBuilder<TContext>)UseLookupReplica((DbContextOptionsBuilder)optionsBuilder);
}
