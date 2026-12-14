using JetBrains.Annotations;

namespace Blueprint.Marten;

/// <summary>
/// A unique or primary-key constraint named in <see cref="MartenConcurrencyConflictOptions.UniqueConstraints"/>: its name
/// and, optionally, the schema of its table. Each is compared on its own, exactly, as PostgreSQL reports it, so a dot in
/// either is part of that name.
/// </summary>
/// <param name="Schema">The schema of the constraint's table, or <see langword="null"/> to match the constraint in any schema.</param>
/// <param name="Name">The constraint's name.</param>
[PublicAPI]
public readonly record struct UniqueConstraint(string? Schema, string Name);
