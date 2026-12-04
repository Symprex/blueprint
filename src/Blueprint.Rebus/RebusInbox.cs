using Blueprint.Idempotency;
using Blueprint.Messaging;
using Blueprint.Persistence;
using Blueprint.Runtime.Exec;
using Blueprint.Tasks;
using JetBrains.Annotations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Rebus.Messages;
using Rebus.Transport;

namespace Blueprint.Rebus;

/// <summary>
/// The Rebus inbox: drops a redelivered message rather than handle it again, by recording each handled message's id in the
/// app's <see cref="IIdempotencyStore"/> with the handler's own save (ADR 0004).
/// </summary>
/// <remarks>
/// <para>
/// On for every message of an app that registers an <see cref="IIdempotencyStore"/>, an <see cref="IUnitOfWork"/> and an outbox,
/// except one marked <see cref="NoRebusInboxAttribute"/>. Before the handler runs, the id is looked up: a live record means
/// the message was handled and committed before, and the delivery is acknowledged without running the handler, saving
/// nothing. Otherwise, once the handler has succeeded and straight before the save that commits its change, a record is
/// added to the store, which writes it in that save's transaction. Not before the handler: a save the handler or a nested
/// command makes on its own would commit it then, and a failure after that would leave the retry dropped, its work unfinished.
/// So a delivery whose handler or save fails records nothing, and its retry runs again.
/// </para>
/// <para>
/// Only in a transaction an outbox is enlisted in (an <see cref="IRebusTransactionEnlistment"/>, which
/// <see cref="RebusTransactionEnlistment.EnlistAsync"/> ran): there what the handler sends, and what is published during the
/// save, is written with the save. With none, sends go to the transport after the save has committed the record, and a send
/// that then failed would leave the retry dropped and the message lost. So without an outbox the inbox is off, and a
/// redelivery runs the handler again, as before.
/// </para>
/// <para>
/// Nor is a delivery recorded whose scope holds background tasks not yet dispatched, which are dispatched after the save
/// (<see cref="IBackgroundTaskBuffer"/>), nor one whose <see cref="IMessageOutbox"/>, which the pipeline commits after the
/// save, may hold messages (<see cref="IMessageOutboxBuffer"/>), for the same reason as a send with no outbox.
/// </para>
/// <para>
/// Nor is a delivery recorded whose handler defers or forwards the message it is handling, through the <c>IBus</c> that
/// <c>AddBlueprintRebus</c> registers. That copy is sent after the save, outside any outbox, so a record committed with the
/// save could outlive a copy that was never sent, and the redelivery would be dropped with nothing left to do the work.
/// Unrecorded, a redelivery runs the handler again, as it would with no inbox. The deferred copy is a delivery of its own.
/// </para>
/// <para>
/// A record is scoped <c>rebus-inbox</c>, which no operation type's full name can be, so a message id never clashes with an
/// idempotency key. Its caller is the receiving queue's address, so one id delivered to several queues, as a published
/// event is, is handled once by each. Its key is the <c>rbs2-msg-id</c> header, which Rebus keeps when a message is
/// redelivered, deferred or forwarded, and which an outbox keeps when it sends, with its <c>%</c> and <c>#</c> escaped; a
/// deferred copy's key adds <c>#defer-</c> and its <c>rbs2-defer-count</c>, as a deferral is the handler asking to be run
/// again. The escaping keeps a message whose own id ends in <c>#defer-1</c> from sharing a key with another's deferred copy.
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

    // Where a generated pipeline keeps the record it found none for, from the lookup until the handler has succeeded.
    private const string PendingKey = "Blueprint.Rebus.RebusInbox.Pending";

    // Marks a received message's transaction once its handler has deferred or forwarded that message.
    private const string CopiedKey = "blueprint-rebus-inbox-copied";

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
    /// which case the pipeline returns <see cref="Dropped"/> without running the handler. Otherwise the record to add is kept
    /// on the context, for <see cref="Record"/> to add once the handler has succeeded.
    /// </summary>
    /// <remarks>
    /// Does nothing for a nested context, whose root owns the save, nor for an operation that is not itself the message
    /// being handled, such as one a handler executes. Called once the tenant is resolved and the operation authorised and
    /// validated, after the unit of work has begun, so the lookup and the record are the tenant's and the attempt's.
    /// </remarks>
    /// <param name="context">The operation's context.</param>
    /// <returns><see langword="true"/> when the delivery is to be dropped.</returns>
    /// <exception cref="InvalidOperationException"><see cref="RebusInboxOptions.Retention"/> is not positive.</exception>
    public static async ValueTask<bool> IsHandledAsync(ApiOperationContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        // The pipeline's own Rebus transaction is ambient here, its outbox enlisted straight before.
        if (context.IsNested
            || IncomingMessageContext.Current is not { } message
            || !ReferenceEquals(message.Message?.Body, context.Operation)
            || !RebusTransactionEnlistment.IsEnlisted(AmbientTransactionContext.Current))
        {
            return false;
        }

        var lookup = await LookUpAsync(context.ServiceProvider, message.Headers, IncomingMessageContext.CurrentInputQueueAddress, context.OperationCancelled)
            .ConfigureAwait(false);

        if (lookup.Pending is { } pending)
        {
            context.Data[PendingKey] = pending;
        }

        return lookup.IsDuplicate;
    }

    /// <summary>
    /// For a generated pipeline, once the handler has succeeded and before any save of the change: adds the record
    /// <see cref="IsHandledAsync(ApiOperationContext)"/> kept, so the save writes it with the change. Does nothing when it kept
    /// none, for a nested context, and when the handler deferred or forwarded the message it is handling.
    /// </summary>
    /// <param name="context">The operation's context.</param>
    public static void Record(ApiOperationContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (context.IsNested || !context.HasData || !context.Data.Remove(PendingKey, out var pending))
        {
            return;
        }

        if (!IsCopied(IncomingMessageContext.Current?.TransactionContext)
            && !HoldsUndispatchedTasks(context.ServiceProvider)
            && !MayHoldOutboxMessages(context.ServiceProvider))
        {
            ((PendingRecord)pending).Add();
        }
    }

    /// <summary>
    /// Marks <paramref name="received"/>, the transaction of the message being handled, as one whose handler has deferred or
    /// forwarded that message, so the delivery is not recorded.
    /// </summary>
    /// <param name="received">The received message's transaction, or <see langword="null"/> when none is known.</param>
    internal static void MarkCopied(ITransactionContext? received)
    {
        received?.Items?.TryAdd(CopiedKey, true);
    }

    /// <summary>
    /// Whether <paramref name="received"/>'s handler deferred or forwarded the message it is handling.
    /// </summary>
    /// <param name="received">The received message's transaction.</param>
    /// <returns><see langword="true"/> when it did.</returns>
    internal static bool IsCopied(ITransactionContext? received)
    {
        return received?.Items?.ContainsKey(CopiedKey) == true;
    }

    /// <summary>
    /// Whether the scope's <see cref="IMessageOutbox"/> may hold messages: the generated pipeline commits it after the save
    /// that would commit the record, so a commit that then failed would leave the retry dropped and the messages never sent, and
    /// the delivery is not recorded. An outbox that cannot say (<see cref="IMessageOutboxBuffer"/>) is taken to hold some.
    /// </summary>
    /// <param name="services">The scope the message is handled in.</param>
    /// <returns><see langword="true"/> when it holds some, or may.</returns>
    internal static bool MayHoldOutboxMessages(IServiceProvider services)
    {
        return services.GetService<IMessageOutbox>() switch
        {
            null => false,
            IMessageOutboxBuffer buffer => buffer.HasPendingMessages,
            _ => true,
        };
    }

    /// <summary>
    /// Whether the scope's <see cref="IBackgroundTaskScheduler"/> holds tasks it has not dispatched: they are dispatched after
    /// the save that would commit the record, so a dispatch that then failed would leave the retry dropped and the tasks lost,
    /// and the delivery is not recorded. A scheduler that cannot say (<see cref="IBackgroundTaskBuffer"/>) is taken to hold some.
    /// </summary>
    /// <param name="services">The scope the message is handled in.</param>
    /// <returns><see langword="true"/> when it holds some, or may.</returns>
    internal static bool HoldsUndispatchedTasks(IServiceProvider services)
    {
        return services.GetService<IBackgroundTaskScheduler>() switch
        {
            null => false,
            IBackgroundTaskBuffer buffer => buffer.HasPendingTasks,
            _ => true,
        };
    }

    /// <summary>
    /// Looks the message with <paramref name="headers"/> up for <paramref name="inputQueueAddress"/>: a duplicate when a live
    /// record says it was handled, or the record to add once it has been.
    /// </summary>
    /// <param name="services">The scope the message is handled in.</param>
    /// <param name="headers">The message's headers.</param>
    /// <param name="inputQueueAddress">The receiving queue's address, or <see langword="null"/> when it is not known.</param>
    /// <param name="cancellationToken">The delivery's cancellation token.</param>
    /// <returns>The lookup's outcome; neither a duplicate nor a record to add when the inbox is off.</returns>
    /// <exception cref="InvalidOperationException"><see cref="RebusInboxOptions.Retention"/> is not positive.</exception>
    internal static async ValueTask<Lookup> LookUpAsync(
        IServiceProvider services,
        IReadOnlyDictionary<string, string> headers,
        string? inputQueueAddress,
        CancellationToken cancellationToken)
    {
        // The inbox is on only where both a store and the save that writes its records are registered.
        if (services.GetService<IIdempotencyStore>() is not { } store || services.GetService<IUnitOfWork>() is null)
        {
            return default;
        }

        // Rebus refuses a received message without one, so this is only a message handled some other way.
        if (!headers.TryGetValue(Headers.MessageId, out var messageId) || string.IsNullOrEmpty(messageId))
        {
            return default;
        }

        var retention = services.GetService<IOptions<RebusInboxOptions>>()?.Value.Retention ?? new RebusInboxOptions().Retention;

        if (retention <= TimeSpan.Zero)
        {
            throw new InvalidOperationException($"RebusInboxOptions.Retention is {retention}, and must be positive.");
        }

        var caller = string.IsNullOrEmpty(inputQueueAddress) ? "unknown" : inputQueueAddress;
        var key = CreateKey(messageId, headers.TryGetValue(Headers.DeferCount, out var deferCount) ? deferCount : null);
        var clock = services.GetService<TimeProvider>() ?? TimeProvider.System;

        if (await store.FindAsync(Scope, caller, key, cancellationToken).ConfigureAwait(false) is { } record && record.ExpiresAt > clock.GetUtcNow())
        {
            if (services.GetService<ILoggerFactory>() is { } loggerFactory)
            {
                _logDropped(loggerFactory.CreateLogger(typeof(RebusInbox)), key, caller, null);
            }

            return new Lookup(IsDuplicate: true, Pending: null);
        }

        return new Lookup(IsDuplicate: false, Pending: new PendingRecord(store, IdempotencyRecord.CreateId(Scope, caller, key), retention, clock));
    }

    /// <summary>
    /// Makes a record's key: the message id with its <c>%</c> and <c>#</c> escaped, then, for a deferred copy,
    /// <c>#defer-</c> and its defer count. Escaped, no message id can end in what a deferred copy's key adds.
    /// </summary>
    /// <param name="messageId">The <c>rbs2-msg-id</c> header.</param>
    /// <param name="deferCount">The <c>rbs2-defer-count</c> header, or <see langword="null"/> when it is not set.</param>
    /// <returns>The key.</returns>
    internal static string CreateKey(string messageId, string? deferCount)
    {
        var escaped = messageId.Replace("%", "%25", StringComparison.Ordinal).Replace("#", "%23", StringComparison.Ordinal);

        return string.IsNullOrEmpty(deferCount) ? escaped : escaped + "#defer-" + deferCount;
    }

    /// <summary>
    /// The outcome of a lookup: a duplicate, or the record to add once the handler has succeeded, or neither when the inbox
    /// is off for the message.
    /// </summary>
    /// <param name="IsDuplicate">Whether the message was handled before and the delivery is to be dropped.</param>
    /// <param name="Pending">The record to add once the handler has succeeded.</param>
    internal readonly record struct Lookup(bool IsDuplicate, PendingRecord? Pending);

    /// <summary>
    /// A record found absent, to add to the store of the scope it was looked up in once the handler has succeeded.
    /// </summary>
    /// <param name="store">The scope's store.</param>
    /// <param name="id">The record's id.</param>
    /// <param name="retention">How long the record is kept.</param>
    /// <param name="clock">The clock its expiry is judged by.</param>
    internal sealed class PendingRecord(IIdempotencyStore store, string id, TimeSpan retention, TimeProvider clock)
    {
        /// <summary>
        /// Adds the record to the store, for the scope's next save to write. Its retention counts from now, when the handler
        /// has succeeded, not from the lookup before it: a handler slower than the retention would otherwise write a record
        /// that had already expired.
        /// </summary>
        public void Add()
        {
            var now = clock.GetUtcNow();

            store.Add(new IdempotencyRecord
            {
                Id = id,
                CreatedAt = now,
                ExpiresAt = now + retention,
            });
        }
    }
}
