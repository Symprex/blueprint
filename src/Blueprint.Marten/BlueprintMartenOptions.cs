using JetBrains.Annotations;

namespace Blueprint.Marten;

/// <summary>
/// Configures Blueprint's Marten integration, through the <c>configure</c> callback of
/// <see cref="MartenServiceCollectionExtensions.AddBlueprintMarten(Microsoft.Extensions.DependencyInjection.IServiceCollection, Action{BlueprintMartenOptions})"/>
/// or <see cref="MartenServiceCollectionExtensions.AddBlueprintMartenWithTenancy(Microsoft.Extensions.DependencyInjection.IServiceCollection, Action{BlueprintMartenOptions})"/>.
/// </summary>
[PublicAPI]
public sealed class BlueprintMartenOptions
{
    /// <summary>
    /// Gets the unique and primary-key constraints whose violation (PostgreSQL <c>23505</c>) by SQL the save runs is a
    /// concurrency conflict.
    /// </summary>
    internal ISet<UniqueConstraint> ConcurrencyConflictConstraints { get; } = new HashSet<UniqueConstraint>();

    /// <summary>
    /// Makes a violation of the unique or primary-key constraint <paramref name="constraintName"/>, in any schema
    /// (PostgreSQL <c>23505</c>), by SQL the save runs, such as SQL queued with
    /// <see cref="global::Marten.IDocumentOperations.QueueSqlCommand"/>, a concurrency conflict:
    /// <see cref="MartenUnitOfWork"/> raises it as a <see cref="Persistence.ConcurrencyConflictException"/>, so
    /// <c>[RetryOn("db-concurrency-conflict")]</c> reruns the operation and, without it, the answer is a 409.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Name a constraint whose violation means another request wrote first, so that a rerun gets past it: a table whose key
    /// is an expected-version check, such as <c>(stream_id, version)</c>, whose losing writer is refused on that key. Do not
    /// name one a rerun meets again, such as a key the request itself supplies twice. A unique violation of any constraint
    /// not named escapes the save unchanged, as a 500. A document write's unique violation is a conflict whatever its index,
    /// with no name needed (docs/adr/2026-11-27-rerunning-an-operation-after-a-refused-save.md, <i>Unique-index violations</i>).
    /// </para>
    /// <para>
    /// The name is compared whole and exactly, as PostgreSQL reports it: a dot in it is part of the name, never a schema.
    /// To match the constraint in one schema only, use <see cref="TreatUniqueViolationAsConcurrencyConflict(string, string)"/>.
    /// </para>
    /// </remarks>
    /// <param name="constraintName">The constraint's name.</param>
    /// <returns>These options, for chaining.</returns>
    public BlueprintMartenOptions TreatUniqueViolationAsConcurrencyConflict(string constraintName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(constraintName);

        this.ConcurrencyConflictConstraints.Add(new UniqueConstraint(null, constraintName));

        return this;
    }

    /// <summary>
    /// Makes a violation of the unique or primary-key constraint <paramref name="constraintName"/> on a table in the schema
    /// <paramref name="schemaName"/> a concurrency conflict, as
    /// <see cref="TreatUniqueViolationAsConcurrencyConflict(string)"/> does for the constraint in any schema.
    /// </summary>
    /// <remarks>
    /// The schema and the constraint are compared each on its own, exactly, as PostgreSQL reports them, never joined, so a
    /// dot in either is part of that name.
    /// </remarks>
    /// <param name="schemaName">The schema of the constraint's table.</param>
    /// <param name="constraintName">The constraint's name.</param>
    /// <returns>These options, for chaining.</returns>
    public BlueprintMartenOptions TreatUniqueViolationAsConcurrencyConflict(string schemaName, string constraintName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(schemaName);
        ArgumentException.ThrowIfNullOrWhiteSpace(constraintName);

        this.ConcurrencyConflictConstraints.Add(new UniqueConstraint(schemaName, constraintName));

        return this;
    }
}
