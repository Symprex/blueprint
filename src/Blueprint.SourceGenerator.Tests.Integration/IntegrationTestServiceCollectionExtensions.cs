using Blueprint;
using Blueprint.Persistence;
using Microsoft.Extensions.DependencyInjection.Extensions;

// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Registers the integration app for a host whose test is about something other than idempotency.
/// </summary>
internal static class IntegrationTestServiceCollectionExtensions
{
    /// <summary>
    /// Calls <c>AddBlueprintApi</c> for <see cref="Blueprint.SourceGenerator.Tests.Integration.Generators.OperationDescriptors.IntegrationTestBlueprintApp"/>
    /// and registers an <see cref="IIdempotencyStore"/> that refuses every use, unless one is registered already.
    /// </summary>
    /// <remarks>
    /// The app scans the whole assembly, so it hosts the operations of the idempotency tests, and a host refuses to start
    /// without a store for them. A host that runs none of them registers this one so that it starts; a test of
    /// idempotency registers a real store, or calls <c>AddBlueprintApi</c> itself to prove the refusal. A message the host
    /// receives is in the Rebus inbox of any app with a store, so this one answers the inbox as an empty store that keeps
    /// nothing, and every delivery is handled as it was before the inbox.
    /// </remarks>
    /// <typeparam name="TExec">The generated executor type.</typeparam>
    /// <param name="services">The service collection to register with.</param>
    /// <param name="configure">An optional delegate to configure additional Blueprint services.</param>
    /// <returns>The same service collection for chaining.</returns>
    public static IServiceCollection AddIntegrationTestBlueprintApi<TExec>(
        this IServiceCollection services,
        Action<BlueprintServiceBuilder>? configure = null)
        where TExec : BlueprintAppExecutor
    {
        services.AddBlueprintApi<Blueprint.SourceGenerator.Tests.Integration.Generators.OperationDescriptors.IntegrationTestBlueprintApp, TExec>(configure);
        services.TryAddScoped<IIdempotencyStore, UnusedIdempotencyStore>();

        return services;
    }

    /// <summary>
    /// Registers the integration app with its generated executor, as <see cref="AddIntegrationTestBlueprintApi{TExec}"/> does.
    /// </summary>
    /// <param name="services">The service collection to register with.</param>
    /// <param name="configure">An optional delegate to configure additional Blueprint services.</param>
    /// <returns>The same service collection for chaining.</returns>
    public static IServiceCollection AddIntegrationTestBlueprintApi(
        this IServiceCollection services,
        Action<BlueprintServiceBuilder>? configure = null)
    {
        return services.AddIntegrationTestBlueprintApi<Blueprint.SourceGenerator.Tests.Integration.Generators.OperationDescriptors.IntegrationTestBlueprintAppExecutor>(configure);
    }

    private sealed class UnusedIdempotencyStore : IIdempotencyStore
    {
        public ValueTask<IdempotencyRecord?> FindAsync(string scope, string caller, string key, CancellationToken cancellationToken = default)
        {
            return scope == Blueprint.Rebus.RebusInbox.Scope
                ? ValueTask.FromResult<IdempotencyRecord?>(null)
                : throw new NotSupportedException("This host registers no idempotency store: register one to exercise an operation with an [IdempotencyKey].");
        }

        public void Add(IdempotencyRecord record)
        {
            if (record.Id.StartsWith(Blueprint.Rebus.RebusInbox.Scope + "/", StringComparison.Ordinal))
            {
                return;
            }

            throw new NotSupportedException("This host registers no idempotency store: register one to exercise an operation with an [IdempotencyKey].");
        }
    }
}
