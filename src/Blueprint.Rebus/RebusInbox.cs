using Blueprint.Idempotency;
using Blueprint.Persistence;
using Blueprint.Runtime.Exec;
using JetBrains.Annotations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Rebus.Messages;

namespace Blueprint.Rebus;

/// <summary>
/// The Rebus inbox: drops a redelivered message rather than handle it again, by recording each handled message's id in the
/// app's <see cref="IIdempotencyStore"/> with the handler's own save (ADR 0004).
/// </summary>
/// <remarks>
/// <para>
/// On for every message of an app that registers an <see cref="IIdempotencyStore"/> and an <see cref="IUnitOfWork"/>,
/// except one marked <see cref="NoRebusInboxAttribute"/>. Before the handler runs, the id is looked up: a live record means
/// the message was handled and committed before, and the delivery is acknowledged without running the handler. Otherwise a
/// record is added to the store, which writes it with the handler's save, in the same transaction as the handler's change.
/// So a delivery whose handler or save fails records nothing, and its retry runs again.
/// </para>
/// <para>
/// A record is scoped <c>rebus-inbox</c>, which no operation type's full name can be, so a message id never clashes with an
/// idempotency key. Its caller is the receiving queue's address, so one id delivered to several queues, as a published
/// event is, is handled once by each. Its key is the <c>rbs2-msg-id</c> header, which Rebus keeps when a message is
/// redelivered, deferred or forwarded, and which an outbox keeps when it sends; a deferred copy's key adds its
/// <c>rbs2-defer-count</c>, as a deferral is the handler asking to be run again.
/// </para>
/// <para>
/// Two deliveries of one message at once both find no record and both run, and the second's save clashes with the first's
/// record: a <see cref="ConcurrencyConflictException"/>, which <c>[RetryOn(RetryOnAttribute.DbConcurrencyConflict)]</c>
/// reruns, or which fails the delivery for Rebus to retry. Either way the rerun finds the first's record and is dropped.
/// </para>
/// </remarks>
[PublicAPI]
public static class RebusInbox
{
    /// <summary>
    /// The scope of every inbox record. A C# type name has no hyphen, so no operation type's full name, the scope of an
    /// idempotency key, can be this: a message id never clashes with a key.
    /// </summary>
    public const string Scope = "rebus-inbox";

    private static readonly Action<ILogger, string, string, Exception?> _logDropped =
        LoggerMessage.Define<string, string>(
            LogLevel.Information,
            new EventId(39, "RebusInboxDropped"),
            "Message {MessageId} was dropped: it was already handled by queue {InputQueue}");

    /// <summary>
    /// Gets the result a generated pipeline returns for a dropped delivery: none, as a message's result goes nowhere.
    /// </summary>
    public static OperationResult Dropped => NoResultOperationResult.Instance;

    /// <summary>
    /// For a generated pipeline: whether the operation is the message being handled and that message was handled before, in
    /// which case the pipeline returns <see cref="Dropped"/> without running the handler; otherwise records it, for the
    /// pipeline's save to write.
    /// </summary>
    /// <remarks>
    /// Does nothing for a nested context, whose root owns the save, nor for an operation that is not itself the message
    /// being handled, such as one a handler executes. Called once the tenant is resolved and the operation authorised and
    /// validated, after the unit of work has begun, so the record is the tenant's and the attempt's.
    /// </remarks>
    /// <param name="context">The operation's context.</param>
    /// <returns><see langword="true"/> when the delivery is to be dropped.</returns>
    /// <exception cref="InvalidOperationException"><see cref="RebusInboxOptions.Retention"/> is not positive.</exception>
    public static ValueTask<bool> IsHandledAsync(ApiOperationContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (context.IsNested
            || IncomingMessageContext.Current is not { } message
            || !ReferenceEquals(message.Message?.Body, context.Operation))
        {
            return ValueTask.FromResult(false);
        }

        return IsHandledAsync(context.ServiceProvider, message.Headers, IncomingMessageContext.CurrentInputQueueAddress, context.OperationCancelled);
    }

    /// <summary>
    /// Whether the message with <paramref name="headers"/> was handled before by <paramref name="inputQueueAddress"/>;
    /// otherwise adds its record to <paramref name="services"/>' store, for the unit of work's save to write.
    /// </summary>
    /// <param name="services">The scope the message is handled in.</param>
    /// <param name="headers">The message's headers.</param>
    /// <param name="inputQueueAddress">The receiving queue's address, or <see langword="null"/> when it is not known.</param>
    /// <param name="cancellationToken">The delivery's cancellation token.</param>
    /// <returns><see langword="true"/> when the delivery is to be dropped.</returns>
    /// <exception cref="InvalidOperationException"><see cref="RebusInboxOptions.Retention"/> is not positive.</exception>
    internal static async ValueTask<bool> IsHandledAsync(
        IServiceProvider services,
        IReadOnlyDictionary<string, string> headers,
        string? inputQueueAddress,
        CancellationToken cancellationToken)
    {
        // The inbox is on only where both a store and the save that writes its records are registered.
        if (services.GetService<IIdempotencyStore>() is not { } store || services.GetService<IUnitOfWork>() is null)
        {
            return false;
        }

        // Rebus refuses a received message without one, so this is only a message handled some other way.
        if (!headers.TryGetValue(Headers.MessageId, out var messageId) || string.IsNullOrEmpty(messageId))
        {
            return false;
        }

        var retention = services.GetService<IOptions<RebusInboxOptions>>()?.Value.Retention ?? new RebusInboxOptions().Retention;

        if (retention <= TimeSpan.Zero)
        {
            throw new InvalidOperationException($"RebusInboxOptions.Retention is {retention}, and must be positive.");
        }

        var caller = string.IsNullOrEmpty(inputQueueAddress) ? "unknown" : inputQueueAddress;
        var key = headers.TryGetValue(Headers.DeferCount, out var deferCount) && !string.IsNullOrEmpty(deferCount)
            ? messageId + "#defer-" + deferCount
            : messageId;
        var now = (services.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();

        if (await store.FindAsync(Scope, caller, key, cancellationToken).ConfigureAwait(false) is { } record && record.ExpiresAt > now)
        {
            if (services.GetService<ILoggerFactory>() is { } loggerFactory)
            {
                _logDropped(loggerFactory.CreateLogger(typeof(RebusInbox)), key, caller, null);
            }

            return true;
        }

        store.Add(new IdempotencyRecord
        {
            Id = IdempotencyRecord.CreateId(Scope, caller, key),
            CreatedAt = now,
            ExpiresAt = now + retention,
        });

        return false;
    }
}
