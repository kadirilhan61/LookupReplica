using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace LookupReplica;

/// <summary>Marks entity types as lookup tables in the EF Core model and reads that marking back.</summary>
public static class LookupReplicaModelExtensions
{
    /// <summary>The model annotation that stores the lookup marking.</summary>
    public const string IsLookupTableAnnotation = "LookupReplica:IsLookupTable";

    /// <summary>
    /// Marks the entity as a lookup table, or explicitly unmarks it (overriding <see cref="LookupTableAttribute"/>).
    /// Call it on the root type of an inheritance hierarchy.
    /// </summary>
    /// <typeparam name="TEntity">The entity type.</typeparam>
    /// <param name="builder">The entity type builder.</param>
    /// <param name="isLookupTable"><see langword="false"/> to unmark an entity that carries the attribute.</param>
    /// <returns>The same builder, for chaining.</returns>
    public static EntityTypeBuilder<TEntity> IsLookupTable<TEntity>(this EntityTypeBuilder<TEntity> builder, bool isLookupTable = true)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.HasAnnotation(IsLookupTableAnnotation, isLookupTable);
        return builder;
    }

    /// <summary>
    /// Marks the entity as a lookup table, or explicitly unmarks it (overriding <see cref="LookupTableAttribute"/>).
    /// Call it on the root type of an inheritance hierarchy.
    /// </summary>
    /// <param name="builder">The entity type builder.</param>
    /// <param name="isLookupTable"><see langword="false"/> to unmark an entity that carries the attribute.</param>
    /// <returns>The same builder, for chaining.</returns>
    public static EntityTypeBuilder IsLookupTable(this EntityTypeBuilder builder, bool isLookupTable = true)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.HasAnnotation(IsLookupTableAnnotation, isLookupTable);
        return builder;
    }

    /// <summary>
    /// Whether the entity type is marked as a lookup table, by <c>IsLookupTable()</c> or by
    /// <see cref="LookupTableAttribute"/>. The fluent marking wins when both are present.
    /// </summary>
    /// <param name="entityType">The entity type.</param>
    /// <returns><see langword="true"/> when the entity type is a lookup table.</returns>
    public static bool IsLookupTable(this IReadOnlyEntityType entityType)
    {
        ArgumentNullException.ThrowIfNull(entityType);

        if (entityType.FindAnnotation(IsLookupTableAnnotation)?.Value is bool marked)
        {
            return marked;
        }

        return !entityType.HasSharedClrType
            && entityType.ClrType.IsDefined(typeof(LookupTableAttribute), inherit: false);
    }
}
