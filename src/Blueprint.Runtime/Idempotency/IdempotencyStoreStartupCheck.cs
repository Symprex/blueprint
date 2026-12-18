using Blueprint.Idempotency;
using Blueprint.Model;
using Microsoft.Extensions.Options;

namespace Blueprint.Runtime.Idempotency;

/// <summary>
/// A hosted service that stops the host starting when an operation has opted in to idempotency with an
/// <c>[IdempotencyKey]</c> property and no <see cref="IIdempotencyStore"/> is registered, so the mistake surfaces when the
/// host starts rather than as a failure of the first request (docs/adr/2026-12-01-replaying-a-repeated-request-from-an-idempotency-store.md).
/// </summary>
/// <remarks>
/// <para>
/// It reads <see cref="ApiOperationDescriptor.IdempotencyStoreRequired"/>, which the generator sets on the opted-in
/// operations, and inspects the registrations with <see cref="IServiceProviderIsService"/> rather than resolving the
/// store, which is scoped. An app with no opted-in operation does nothing here beyond that scan.
/// </para>
/// <para>
/// A host that starts no hosted services, such as a bare service provider, can call <see cref="Verify"/> itself.
/// </para>
/// </remarks>
public sealed class IdempotencyStoreStartupCheck(IServiceProvider services) : IHostedService
{
    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        Verify(services);

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }

    /// <summary>
    /// Throws when an operation of the registered app has opted in to idempotency and no <see cref="IIdempotencyStore"/> is
    /// registered.
    /// </summary>
    /// <param name="services">The service provider the app is registered in.</param>
    /// <exception cref="InvalidOperationException">
    /// No <see cref="IIdempotencyStore"/> is registered, and the message lists every operation that needs one.
    /// </exception>
    public static void Verify(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);

        // Every app, one per AddBlueprintApi call: GetService would return only the last registered.
        var operations = services.GetServices<BlueprintApp>()
            .SelectMany(static app => app.Operations)
            .Where(static operation => operation.IdempotencyStoreRequired)
            .Select(static operation => operation.Name)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();

        if (operations.Count == 0)
        {
            return;
        }

        var isService = services.GetRequiredService<IServiceProviderIsService>();

        if (isService.IsService(typeof(IIdempotencyStore)))
        {
            var retention = services.GetService<IOptions<IdempotencyOptions>>()?.Value.Retention ?? new IdempotencyOptions().Retention;

            if (retention <= TimeSpan.Zero)
            {
                throw new InvalidOperationException(
                    $"IdempotencyOptions.Retention is {retention}, so an idempotency record would expire as soon as it is made. "
                    + "Set it to a positive time.");
            }

            return;
        }

        throw new InvalidOperationException(
            $"{operations.Count} operation(s) have an [IdempotencyKey] and need an IIdempotencyStore to answer a repeated request, "
            + $"but none is registered: {string.Join(", ", operations)}. Register one with AddMartenIdempotencyStore() or, in "
            + "tests, AddInMemoryIdempotencyStore(), or remove [IdempotencyKey] from the operations.");
    }
}
