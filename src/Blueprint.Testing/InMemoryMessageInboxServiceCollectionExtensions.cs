using Blueprint.Messaging;
using Blueprint.Persistence;
using Blueprint.Tenancy;

namespace Blueprint.Testing;

/// <summary>
/// Registers <see cref="InMemoryMessageInbox"/>.
/// </summary>
public static class InMemoryMessageInboxServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="InMemoryMessageInbox"/> as the <see cref="IMessageInbox"/>, which turns the Rebus inbox on, its
    /// entries in an <see cref="InMemoryMessageInboxEntries"/> a test can read, and wraps the <see cref="IUnitOfWork"/>
    /// registered so far so that its save commits the entries marked in its scope, as the Marten inbox's are inserted into
    /// the session the handler saves.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Call it once the app's own <see cref="IUnitOfWork"/> is registered: a unit of work registered after it is resolved in
    /// place of the wrapped one, whose save alone writes the entries, and marking a message handled then throws rather than
    /// leave its entry unwritten. With none registered it registers one that saves nothing but the entries. A second call
    /// does nothing.
    /// </para>
    /// <para>
    /// Expiry is judged by the <see cref="TimeProvider"/> registered, or the system clock.
    /// </para>
    /// </remarks>
    /// <param name="services">The collection to register the inbox in.</param>
    /// <returns><paramref name="services"/>, for chaining.</returns>
    public static IServiceCollection AddInMemoryMessageInbox(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        // A second wrapper would save through the first, which waits for the commit the second is holding.
        if (services.Any(static descriptor => descriptor.ServiceType == typeof(InMemoryMessageInboxEntries)))
        {
            return services;
        }

        services.AddSingleton(static sp => new InMemoryMessageInboxEntries(sp.GetService<TimeProvider>() ?? TimeProvider.System));
        services.AddScoped(static sp => new InMemoryMessageInbox(sp.GetRequiredService<InMemoryMessageInboxEntries>(), sp.GetService<ITenantAccessor>(), sp));
        services.AddScoped<IMessageInbox>(static sp => sp.GetRequiredService<InMemoryMessageInbox>());

        var index = InMemoryIdempotencyStoreServiceCollectionExtensions.FindLastUnitOfWork(services);

        if (index < 0)
        {
            services.AddScoped<IUnitOfWork>(static sp => new InMemoryMessageInboxUnitOfWork(
                InMemoryIdempotencyStoreServiceCollectionExtensions.SavesNothing.Instance,
                sp.GetRequiredService<InMemoryMessageInbox>()));

            return services;
        }

        // The app's own stays registered under a key only the wrapper knows, so the container still creates it with its own
        // lifetime and disposes of it with its scope, as it would have.
        var key = new object();
        services[index] = InMemoryIdempotencyStoreServiceCollectionExtensions.WithKey(services[index], key);
        services.AddScoped<IUnitOfWork>(sp => new InMemoryMessageInboxUnitOfWork(
            sp.GetRequiredKeyedService<IUnitOfWork>(key),
            sp.GetRequiredService<InMemoryMessageInbox>()));

        return services;
    }
}
