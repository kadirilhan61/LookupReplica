namespace LookupReplica;

/// <summary>
/// Marks an entity as a lookup (reference data) table. LookupReplica loads every row of a marked
/// table into the configured cache and answers supported LINQ queries on it from the cache
/// instead of the database.
/// </summary>
/// <remarks>
/// Put the attribute on the root type of an inheritance hierarchy. A fluent
/// <c>IsLookupTable()</c> call in <c>OnModelCreating</c> takes precedence over this attribute.
/// The attribute lives in this dependency-free package so that domain projects can use it
/// without referencing Entity Framework Core.
/// </remarks>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = false)]
public sealed class LookupTableAttribute : Attribute
{
}
