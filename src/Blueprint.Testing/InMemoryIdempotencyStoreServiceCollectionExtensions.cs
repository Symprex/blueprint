using Blueprint.Idempotency;
using Blueprint.Persistence;
using Blueprint.Tenancy;

namespace Blueprint.Testing;

/// <summary>
/// Registers <see cref="InMemoryIdempotencyStore"/>.
/// </summary>
public static class InMemoryIdempotencyStoreServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="InMemoryIdempotencyStore"/> as the <see cref="IIdempotencyStore"/>, its records in an
    /// <see cref="InMemoryIdempotencyRecords"/> a test can read, and wraps the <see cref="IUnitOfWork"/> registered so far so
    /// that its save commits the records added in its scope, as the Marten store's are inserted into the session the
    /// operation saves.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Call it once the app's own <see cref="IUnitOfWork"/> is registered: a unit of work registered after it is resolved in
    /// place of the wrapped one, whose save alone writes the records, and adding a record then throws rather than leave it
    /// unwritten. With none registered it registers one that saves nothing but the records. A second call does nothing.
    /// </para>
    /// <para>
    /// Expiry is judged by the <see cref="TimeProvider"/> registered, or the system clock.
    /// </para>
    /// </remarks>
    /// <param name="services">The collection to register the store in.</param>
    /// <returns><paramref name="services"/>, for chaining.</returns>
    public static IServiceCollection AddInMemoryIdempotencyStore(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        // A second wrapper would save through the first, which waits for the commit the second is holding.
        if (services.Any(static descriptor => descriptor.ServiceType == typeof(InMemoryIdempotencyRecords)))
        {
            return services;
        }

        services.AddSingleton(static sp => new InMemoryIdempotencyRecords(sp.GetService<TimeProvider>() ?? TimeProvider.System));
        services.AddScoped(static sp => new InMemoryIdempotencyStore(sp.GetRequiredService<InMemoryIdempotencyRecords>(), sp.GetService<ITenantAccessor>(), sp));
        services.AddScoped<IIdempotencyStore>(static sp => sp.GetRequiredService<InMemoryIdempotencyStore>());

        var index = FindLastUnitOfWork(services);

        if (index < 0)
        {
            services.AddScoped<IUnitOfWork>(static sp => new InMemoryIdempotencyUnitOfWork(
                SavesNothing.Instance,
                sp.GetRequiredService<InMemoryIdempotencyStore>()));

            return services;
        }

        // The app's own stays registered under a key only the wrapper knows, so the container still creates it with its own
        // lifetime and disposes of it with its scope, as it would have.
        var key = new object();
        services[index] = WithKey(services[index], key);
        services.AddScoped<IUnitOfWork>(sp => new InMemoryIdempotencyUnitOfWork(
            sp.GetRequiredKeyedService<IUnitOfWork>(key),
            sp.GetRequiredService<InMemoryIdempotencyStore>()));

        return services;
    }

    /// <summary>
    /// Finds the last unkeyed <see cref="IUnitOfWork"/> registration, the one a scope resolves.
    /// </summary>
    /// <param name="services">The collection to search.</param>
    /// <returns>Its index, or -1 when there is none.</returns>
    internal static int FindLastUnitOfWork(IServiceCollection services)
    {
        for (var i = services.Count - 1; i >= 0; i--)
        {
            if (services[i].ServiceType == typeof(IUnitOfWork) && !services[i].IsKeyedService)
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>
    /// Makes a copy of an <see cref="IUnitOfWork"/> registration keyed by <paramref name="key"/>, for a wrapper to resolve.
    /// </summary>
    /// <param name="descriptor">The registration to copy.</param>
    /// <param name="key">The key only the wrapper knows.</param>
    /// <returns>The keyed registration.</returns>
    internal static ServiceDescriptor WithKey(ServiceDescriptor descriptor, object key)
    {
        if (descriptor.ImplementationInstance is { } instance)
        {
            return new ServiceDescriptor(typeof(IUnitOfWork), key, instance);
        }

        if (descriptor.ImplementationFactory is { } factory)
        {
            return new ServiceDescriptor(typeof(IUnitOfWork), key, (sp, _) => factory(sp), descriptor.Lifetime);
        }

        return new ServiceDescriptor(typeof(IUnitOfWork), key, descriptor.ImplementationType!, descriptor.Lifetime);
    }

    /// <summary>
    /// The unit of work of an app that registered none: its save writes nothing but the store's records, or the inbox's entries.
    /// </summary>
    internal sealed class SavesNothing : IUnitOfWork
    {
        /// <summary>
        /// The one instance.
        /// </summary>
        public static readonly SavesNothing Instance = new();

        /// <inheritdoc />
        public Task SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }
    }
}
