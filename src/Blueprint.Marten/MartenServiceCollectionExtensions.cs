using Blueprint.Idempotency;
using Blueprint.Messaging;
using Blueprint.Tenancy;
using JetBrains.Annotations;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Blueprint.Marten;

/// <summary>
/// Extension methods for configuring Blueprint's Marten integration in the DI container.
/// </summary>
[PublicAPI]
public static class MartenServiceCollectionExtensions
{
    /// <summary>
    /// Registers Blueprint's Marten integration, including the <see cref="MartenUnitOfWork"/>
    /// implementation of <see cref="Persistence.IUnitOfWork"/> and the
    /// <see cref="DomainEventDispatchingSessionListener"/> for in-process domain event handling.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This method assumes Marten itself has already been registered via
    /// <c>services.AddMarten()</c>. It registers the Blueprint-specific wrappers
    /// that bridge Marten sessions into the generated pipeline's persistence and
    /// domain event stages.
    /// </para>
    /// <para>
    /// The <see cref="DomainEventDispatchingSessionListener"/> is added as a
    /// Marten session listener that dispatches and publishes <see cref="IDomainEvent"/> instances
    /// from entities implementing <see cref="IHaveDomainEvents"/> before
    /// <c>SaveChangesAsync</c>.
    /// </para>
    /// <para>
    /// The listener is added through <c>ConfigureMarten</c>, which only a store configured by <c>AddMarten()</c>
    /// applies. A consumer that builds <see cref="StoreOptions"/> itself must call
    /// <see cref="AddBlueprintSessionListeners"/> on them as well.
    /// </para>
    /// <para>
    /// It also registers the <see cref="MartenRetryPolicies.TransientDb"/> retry policy, once however often it is called.
    /// </para>
    /// </remarks>
    /// <param name="services">The service collection to configure.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddBlueprintMarten(this IServiceCollection services)
    {
        services.AddScoped<Persistence.IUnitOfWork, MartenUnitOfWork>();

        services.ConfigureMarten(static options => options.AddBlueprintSessionListeners());
        MartenRetryPolicies.AddTransientDb(services);

        return services;
    }

    /// <summary>
    /// Registers Blueprint's Marten integration, as <see cref="AddBlueprintMarten(IServiceCollection)"/> does, and configures
    /// it with <paramref name="configure"/>: for example, which unique violations of SQL the save runs are concurrency
    /// conflicts (<see cref="BlueprintMartenOptions.TreatUniqueViolationAsConcurrencyConflict(string)"/>).
    /// </summary>
    /// <param name="services">The service collection to configure.</param>
    /// <param name="configure">Configures the integration's options.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddBlueprintMarten(this IServiceCollection services, Action<BlueprintMartenOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);

        services.Configure(configure);

        return services.AddBlueprintMarten();
    }

    /// <summary>
    /// Adds the session listener that dispatches and publishes the domain events of entities implementing
    /// <see cref="IHaveDomainEvents"/> to <paramref name="options"/>, unless it is already there.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is how a consumer that builds its own <see cref="StoreOptions"/> — registering them as a singleton, or
    /// subclassing them, rather than configuring the store through <c>AddMarten()</c> — gets the listener that
    /// <see cref="AddBlueprintMarten(IServiceCollection)"/> and <see cref="AddBlueprintMartenWithTenancy(IServiceCollection)"/> would otherwise attach, since the
    /// <c>ConfigureMarten</c> callback those register is never applied to options Marten did not build.
    /// </para>
    /// <para>
    /// It is idempotent, so a consumer may call it and also go through <c>AddMarten()</c> with
    /// <see cref="AddBlueprintMarten(IServiceCollection)"/> without an event being dispatched or published twice.
    /// </para>
    /// </remarks>
    /// <param name="options">The store options to add the listener to.</param>
    /// <returns>The same <paramref name="options"/>, for chaining.</returns>
    public static StoreOptions AddBlueprintSessionListeners(this StoreOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (!options.Listeners.Any(static listener => listener is DomainEventDispatchingSessionListener))
        {
            options.Listeners.Add(new DomainEventDispatchingSessionListener());
        }

        return options;
    }

    /// <summary>
    /// Adds a consumer's outbox listener to <paramref name="options"/> after the session listener that dispatches and
    /// publishes domain events, adding that one first if it is not there yet.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is the extension point for the listener that, during <c>SaveChangesAsync</c>, writes the messages sent so far in
    /// the current Rebus transaction into the session being saved, so that they commit with the data: the Marten half of
    /// the outbox whose Rebus half is an <c>IRebusTransactionEnlistment</c>. A message sent after the save — by a generated
    /// pipeline's message outbox commit, resource-event audit or background-task flush, or by a received message's later commit
    /// callback — is not written, and the <c>IRebusTransactionEnlistment</c> documentation says what the outbox must do
    /// with one. Marten runs listeners in
    /// <see cref="StoreOptions.Listeners"/> order, and <see cref="DomainEventDispatchingSessionListener"/> publishes the
    /// domain events during its own <c>BeforeSaveChangesAsync</c>, so an outbox listener must run after it: one that ran
    /// first would write none of them.
    /// </para>
    /// <para>
    /// Adding the listener to <see cref="StoreOptions.Listeners"/> directly gets that order wrong wherever the options
    /// are configured before the <c>ConfigureMarten</c> callback of <see cref="AddBlueprintMarten(IServiceCollection)"/> runs — in the
    /// <c>AddMarten(options =&gt; ...)</c> callback, for one — because that callback appends the dispatching listener
    /// after it. This method adds the dispatching listener first, which that callback then leaves alone, and moves a
    /// listener that is already in the list to after it.
    /// </para>
    /// <para>
    /// It is idempotent: each listener ends up in the list once.
    /// </para>
    /// <para>
    /// Marten 6 runs no listener for a session with nothing to save, so on its own a drain would never write the messages
    /// of an operation that sent but wrote nothing. <see cref="MartenUnitOfWork"/> closes that gap for a listener added
    /// here: when it saves a session with nothing to save and one of the session's listeners was added here, it queues a
    /// statement that does nothing, so that Marten runs the listeners and saves what the drain writes. That costs one
    /// round trip for such a save, and needs the database even when nothing was sent. A drain that is also an
    /// <see cref="IOutboxDrainListener"/> avoids both: it is run that way only when it says it has messages to write, so a
    /// save that has nothing to write, and sends nothing, touches no database, as legacy's did. A drain that was never passed to this method — one added only to a session's own
    /// listeners, as legacy's per-session outbox listener was, or only to <see cref="StoreOptions.Listeners"/> — gets no
    /// such guarantee, and must make sure the session has something to save itself.
    /// </para>
    /// </remarks>
    /// <param name="options">The store options to add the listener to.</param>
    /// <param name="listener">The consumer's outbox listener.</param>
    /// <returns>The same <paramref name="options"/>, for chaining.</returns>
    public static StoreOptions AddBlueprintOutboxListener(this StoreOptions options, IDocumentSessionListener listener)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(listener);

        OutboxListenerRegistry.Register(listener);

        options.AddBlueprintSessionListeners();

        // Appended, so after the dispatching listener wherever that is; removed first, so it is there once, and so one
        // added before the dispatching listener moves after it.
        while (options.Listeners.Remove(listener))
        {
        }

        options.Listeners.Add(listener);

        return options;
    }

    /// <summary>
    /// Registers Blueprint's Marten integration with tenant-aware document sessions.
    /// When an <see cref="ITenantAccessor"/> is available and has a current tenant,
    /// sessions are opened with that tenant ID for Marten's conjoined multi-tenancy
    /// (<c>TenancyStyle.Conjoined</c>). When no tenant is active, a default session is opened.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This overload replaces the default <c>IDocumentSession</c> registration with a
    /// tenant-scoped factory that reads the current tenant from <see cref="ITenantAccessor.Current"/>.
    /// Callers should ensure <see cref="ITenantAccessor"/> is registered (the generated pipeline's
    /// <c>TenantModule</c> sets <see cref="ITenantAccessor.Current"/> from JWT claims before
    /// the handler executes).
    /// </para>
    /// <para>
    /// For Marten multi-tenancy to work, configure document types with
    /// <c>TenancyStyle.Conjoined</c> in the <c>AddMarten()</c> call.
    /// </para>
    /// </remarks>
    /// <param name="services">The service collection to configure.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddBlueprintMartenWithTenancy(this IServiceCollection services)
    {
        // Register the tenant-aware session factory.
        services.AddScoped<IDocumentSession>(sp =>
        {
            var store = sp.GetRequiredService<IDocumentStore>();
            var tenantAccessor = sp.GetService<ITenantAccessor>();
            var tenantId = tenantAccessor?.Current;

            return !string.IsNullOrEmpty(tenantId)
                ? store.IdentitySession(tenantId)
                : store.IdentitySession();
        });

        services.AddScoped<Persistence.IUnitOfWork, MartenUnitOfWork>();

        services.ConfigureMarten(static options => options.AddBlueprintSessionListeners());
        MartenRetryPolicies.AddTransientDb(services);

        return services;
    }

    /// <summary>
    /// Registers Blueprint's Marten integration with per-tenant sessions, as
    /// <see cref="AddBlueprintMartenWithTenancy(IServiceCollection)"/> does, and configures it with
    /// <paramref name="configure"/>, as <see cref="AddBlueprintMarten(IServiceCollection, Action{BlueprintMartenOptions})"/>
    /// does.
    /// </summary>
    /// <param name="services">The service collection to configure.</param>
    /// <param name="configure">Configures the integration's options.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddBlueprintMartenWithTenancy(this IServiceCollection services, Action<BlueprintMartenOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);

        services.Configure(configure);

        return services.AddBlueprintMartenWithTenancy();
    }

    /// <summary>
    /// Registers <see cref="Idempotency.MartenIdempotencyStore"/> as the <see cref="IIdempotencyStore"/> that
    /// answers a repeat of a request to an operation with an <see cref="IdempotencyKeyAttribute"/> property
    /// from its record (docs/adr/2026-12-01-replaying-a-repeated-request-from-an-idempotency-store.md), and configures the <see cref="IdempotencyRecord"/> document with
    /// <see cref="AddBlueprintIdempotencyRecords"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The records are inserted into the scope's <see cref="IDocumentSession"/>, so they live in the app's own database and
    /// are committed by the unit of work save that commits the operation's change: register the
    /// <see cref="Persistence.IUnitOfWork"/> that saves that session too, with <see cref="AddBlueprintMarten(IServiceCollection)"/> or
    /// <see cref="AddBlueprintMartenWithTenancy(IServiceCollection)"/>. Each record belongs to the session's tenant.
    /// </para>
    /// <para>
    /// The document is configured through <c>ConfigureMarten</c>, which only a store configured by <c>AddMarten()</c>
    /// applies. A consumer that builds <see cref="StoreOptions"/> itself must call <see cref="AddBlueprintIdempotencyRecords"/>
    /// on them as well; until it does, the store refuses to find or add a record.
    /// </para>
    /// <para>
    /// Expiry is judged by the <see cref="TimeProvider"/> registered, or the system clock, as the pipeline judges it.
    /// </para>
    /// <para>
    /// It also registers <see cref="Idempotency.ExpiredIdempotencyRecordCleanupService"/>, which deletes the records that have
    /// expired, in every tenant, hourly. Configure it, or turn it off, with
    /// <see cref="Idempotency.ExpiredIdempotencyRecordCleanupOptions"/>; how long a record lasts is
    /// <see cref="IdempotencyOptions.Retention"/>, or an operation's <c>RetainForHours</c>.
    /// </para>
    /// </remarks>
    /// <param name="services">The service collection to configure.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddMartenIdempotencyStore(this IServiceCollection services)
    {
        services.AddScoped<IIdempotencyStore>(static sp => new Idempotency.MartenIdempotencyStore(
            sp.GetRequiredService<IDocumentSession>(),
            sp.GetService<TimeProvider>() ?? TimeProvider.System));

        services.ConfigureMarten(static options => options.AddBlueprintIdempotencyRecords());

        services.AddOptions<IdempotencyOptions>();
        services.AddOptions<Idempotency.ExpiredIdempotencyRecordCleanupOptions>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, Idempotency.ExpiredIdempotencyRecordCleanupService>());

        return services;
    }

    /// <summary>
    /// Configures the <see cref="IdempotencyRecord"/> document in <paramref name="options"/>: conjoined, so each
    /// tenant's records are its own, with its <see cref="IdempotencyRecord.ExpiresAt"/> duplicated into an
    /// indexed <c>expires_at</c> column, which expired records are found by.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is how a consumer that builds its own <see cref="StoreOptions"/> gets the document <see cref="AddMartenIdempotencyStore"/>
    /// would otherwise configure, since the <c>ConfigureMarten</c> callback that registers is never applied to options
    /// Marten did not build. Registering the document here is also what puts its table in the schema Marten creates or
    /// migrates.
    /// </para>
    /// <para>
    /// Conjoined whatever the options' document policies say: Marten configures a document this way after running them,
    /// whichever was added first, so a policy that makes every document single-tenanted does not make these records shared
    /// between tenants. An app with no tenants keeps its records in Marten's default tenant. It is idempotent.
    /// </para>
    /// </remarks>
    /// <param name="options">The store options to configure the document in.</param>
    /// <returns>The same <paramref name="options"/>, for chaining.</returns>
    public static StoreOptions AddBlueprintIdempotencyRecords(this StoreOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        options.Schema.For<IdempotencyRecord>()
            .MultiTenanted()
            .Duplicate(static record => record.ExpiresAt);

        return options;
    }

    /// <summary>
    /// Registers <see cref="MessageInbox.MartenMessageInbox"/> as the app's <see cref="IMessageInbox"/>, which turns the Rebus
    /// inbox on: a redelivered message is dropped rather than handled again (docs/adr/2026-12-02-an-inbox-drops-a-redelivered-rebus-message.md).
    /// </summary>
    /// <remarks>
    /// <para>
    /// The entries are inserted into the scope's <see cref="IDocumentSession"/>, so they live in the app's own database and
    /// are committed by the unit of work save that commits the handler's change: register the
    /// <see cref="Persistence.IUnitOfWork"/> that saves that session too, with <see cref="AddBlueprintMarten(IServiceCollection)"/> or
    /// <see cref="AddBlueprintMartenWithTenancy(IServiceCollection)"/>. Each entry belongs to the session's tenant. The inbox is independent of
    /// <see cref="AddMartenIdempotencyStore"/>: an app may register either, both or neither.
    /// </para>
    /// <para>
    /// The document is configured through <c>ConfigureMarten</c>, which only a store configured by <c>AddMarten()</c>
    /// applies. A consumer that builds <see cref="StoreOptions"/> itself must call <see cref="AddBlueprintMessageInboxEntries"/>
    /// on them as well; until it does, the inbox refuses to look up or mark an entry.
    /// </para>
    /// <para>
    /// It also registers <see cref="MessageInbox.ExpiredMessageInboxEntryCleanupService"/>, which deletes the entries that have
    /// expired, in every tenant, hourly. Configure it, or turn it off, with
    /// <see cref="MessageInbox.ExpiredMessageInboxEntryCleanupOptions"/>; how long an entry lasts is the Rebus inbox's
    /// <c>RebusInboxOptions.Retention</c>.
    /// </para>
    /// </remarks>
    /// <param name="services">The service collection to configure.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddMartenMessageInbox(this IServiceCollection services)
    {
        services.TryAddScoped<IMessageInbox>(static sp => new MessageInbox.MartenMessageInbox(
            sp.GetRequiredService<IDocumentSession>(),
            sp.GetService<TimeProvider>() ?? TimeProvider.System));

        services.ConfigureMarten(static options => options.AddBlueprintMessageInboxEntries());

        services.AddOptions<MessageInbox.ExpiredMessageInboxEntryCleanupOptions>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, MessageInbox.ExpiredMessageInboxEntryCleanupService>());

        return services;
    }

    /// <summary>
    /// Configures the <see cref="MessageInboxEntry"/> document in <paramref name="options"/>: conjoined, so each tenant's
    /// entries are its own, with its <see cref="MessageInboxEntry.ExpiresAt"/> duplicated into an indexed <c>expires_at</c>
    /// column, which expired entries are found by.
    /// </summary>
    /// <remarks>
    /// This is how a consumer that builds its own <see cref="StoreOptions"/> gets the document <see cref="AddMartenMessageInbox"/>
    /// would otherwise configure. Conjoined whatever the options' document policies say, as
    /// <see cref="AddBlueprintIdempotencyRecords"/> is. It is idempotent.
    /// </remarks>
    /// <param name="options">The store options to configure the document in.</param>
    /// <returns>The same <paramref name="options"/>, for chaining.</returns>
    public static StoreOptions AddBlueprintMessageInboxEntries(this StoreOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        options.Schema.For<MessageInboxEntry>()
            .MultiTenanted()
            .Duplicate(static entry => entry.ExpiresAt);

        return options;
    }
}
