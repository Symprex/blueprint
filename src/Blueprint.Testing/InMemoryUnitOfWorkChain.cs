using Blueprint.Persistence;

namespace Blueprint.Testing;

/// <summary>
/// A unit of work an in-memory store registers around the one registered before it, so that its save writes the store's
/// pending items with that save.
/// </summary>
internal interface IInMemoryUnitOfWorkWrapper
{
    /// <summary>
    /// Gets the unit of work this one wraps.
    /// </summary>
    IUnitOfWork Inner { get; }
}

/// <summary>
/// Finds an in-memory store's wrapper in the chain of wrappers a scope's <see cref="IUnitOfWork"/> saves through. Both
/// in-memory stores can be registered, in either order, and each wraps the other's, so each looks through the chain rather
/// than at the outermost unit of work only.
/// </summary>
internal static class InMemoryUnitOfWorkChain
{
    /// <summary>
    /// Whether a <typeparamref name="TWrapper"/> is in the chain <paramref name="resolved"/> saves through.
    /// </summary>
    /// <typeparam name="TWrapper">The store's wrapper type.</typeparam>
    /// <param name="resolved">The unit of work the scope resolves, or <see langword="null"/> when none is registered.</param>
    /// <returns><see langword="true"/> when the save writes the store's pending items.</returns>
    public static bool Contains<TWrapper>(IUnitOfWork? resolved)
        where TWrapper : IUnitOfWork
    {
        for (var current = resolved; current is not null; current = (current as IInMemoryUnitOfWorkWrapper)?.Inner)
        {
            if (current is TWrapper)
            {
                return true;
            }
        }

        return false;
    }
}
