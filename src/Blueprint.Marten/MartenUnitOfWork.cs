using Blueprint.Persistence;
using Marten;
using Marten.Exceptions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Blueprint.Marten;

/// <summary>
/// Implements <see cref="Blueprint.Persistence.IUnitOfWork"/> by delegating to a Marten
/// <see cref="IDocumentSession"/>. Register as a scoped service so each operation
/// execution gets the same session instance that was injected into the handler.
/// </summary>
/// <remarks>
/// <para>
/// The generated pipeline calls <c>SaveChangesAsync</c> in the PostExecution stage
/// after successful handler execution. The session is disposed by the DI scope.
/// </para>
/// <para>
/// Constructed with the scope it was resolved from, as the DI container does, it makes that scope
/// <see cref="MartenScopeAccessor.Current"/> for the duration of the save, so the session's
/// <see cref="DomainEventDispatchingSessionListener"/> dispatches wherever the save is made from: a generated pipeline,
/// which also sets it, or the commit of a plain Rebus handler's message, which does not.
/// </para>
/// <para>
/// Marten 6 runs no session listener when a session has nothing to save: its <c>SaveChangesAsync</c> returns before the
/// first <c>BeforeSaveChangesAsync</c>. So when the session has nothing to save but one of its listeners is an outbox drain
/// added with <see cref="MartenServiceCollectionExtensions.AddBlueprintOutboxListener"/>, the save first queues
/// <see cref="DrainTriggerSql"/>, which does nothing, so that the drain runs and what it writes is saved. That is the one
/// case in which this save opens a connection for a session with nothing to save. A drain that is an
/// <see cref="IOutboxDrainListener"/> is run that way only when it says it has messages to write, so a save with nothing
/// to write and nothing sent needs no database, as legacy's did; one that is not is run that way on every such save.
/// </para>
/// <para>
/// It is an <see cref="Persistence.IUnitOfWorkSaveGuard"/>: once it has saved, work queued on the session — documents
/// stored, SQL queued with <see cref="IDocumentOperations.QueueSqlCommand"/>, events appended — would never be written,
/// and <see cref="ThrowIfChangedSinceSave"/> says so. Marten has no hook that sees <c>QueueSqlCommand</c> when it is
/// called, but the operation it queues is in <see cref="IDocumentSession.PendingChanges"/>, which is what is checked.
/// </para>
/// </remarks>
public sealed class MartenUnitOfWork : Persistence.IUnitOfWork, Persistence.IUnitOfWorkSaveGuard
{
    /// <summary>
    /// The statement queued to make Marten run the listeners of a session with nothing else to save: an empty block, so
    /// it returns no result set, as Marten expects of SQL queued with <see cref="IDocumentOperations.QueueSqlCommand"/>. A
    /// statement that returned one would be read as the result of the next operation in the batch.
    /// </summary>
    internal const string DrainTriggerSql = "DO $$BEGIN END$$";

    private static readonly ISet<string> NoConstraints = new HashSet<string>(StringComparer.Ordinal);

    private readonly IDocumentSession _session;
    private readonly IServiceProvider? _services;
    private readonly ISet<string> _conflictConstraints;

    private bool _saved;

    /// <summary>
    /// Initialises the unit of work with the Marten session for the current scope. The save leaves
    /// <see cref="MartenScopeAccessor.Current"/> as it finds it.
    /// </summary>
    /// <param name="session">The scoped Marten document session.</param>
    public MartenUnitOfWork(IDocumentSession session)
    {
        this._session = session;
        this._conflictConstraints = NoConstraints;
    }

    /// <summary>
    /// Initialises the unit of work with the Marten session for the current scope and that scope's service provider,
    /// which the save makes <see cref="MartenScopeAccessor.Current"/> for the session's listeners.
    /// </summary>
    /// <param name="session">The scoped Marten document session.</param>
    /// <param name="services">The service provider of the scope <paramref name="session"/> belongs to.</param>
    public MartenUnitOfWork(IDocumentSession session, IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);

        this._session = session;
        this._services = services;
        this._conflictConstraints = services.GetService<IOptions<MartenConcurrencyConflictOptions>>()?.Value.UniqueConstraints ?? NoConstraints;
    }

    /// <inheritdoc />
    public async Task SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        if (this._services is not null)
        {
            // This scope, whatever else is current: the listener resolves the domain event handlers from it, and a handler
            // that writes must write to the session being saved. Set inside this async method, the value does not flow
            // back to the caller.
            MartenScopeAccessor.Current = this._services;
        }

        // Otherwise Marten would return before the drain ran, and an operation that sent but wrote nothing would lose its
        // messages. A drain that says it has none leaves the save with nothing to do, touching no database, as legacy's was.
        if (!HasPendingWork(this._session) && OutboxListenerRegistry.HasDrainToRun(this._session))
        {
            this._session.QueueSqlCommand(DrainTriggerSql);
        }

        try
        {
            await this._session.SaveChangesAsync(cancellationToken);
        }
        catch (Exception e) when (this.IsConcurrencyConflict(e))
        {
            throw new ConcurrencyConflictException(
                "The resource has been modified since it was retrieved. Refresh the resource and retry the operation.",
                e);
        }

        this._saved = true;
    }

    /// <inheritdoc />
    public void ThrowIfChangedSinceSave()
    {
        if (this._saved && HasPendingWork(this._session))
        {
            throw new InvalidOperationException(
                "Work was queued on the Marten session after it was saved, so it will never be written. An outbox that "
                + "queues its rows when the Rebus transaction commits, as legacy's UseMartenSessionAsOutbox did, queues them "
                + "after the save here: write them during the save instead, with a drain listener added through "
                + "AddBlueprintOutboxListener, and refuse or send directly any message sent after it.");
        }
    }

    /// <summary>
    /// Whether <paramref name="exception"/> is Marten reporting a concurrency conflict, because another request wrote first: a
    /// <see cref="ConcurrencyException"/> (a document's or a stream's version moved on since it was read, the latter as
    /// <see cref="EventStreamUnexpectedMaxEventIdException"/>), or a <see cref="DocumentAlreadyExistsException"/> (a
    /// document write refused as a duplicate, on the document's id or on any unique index: Marten 6.4.2 raises every such
    /// <c>23505</c> so). A unique violation of SQL queued with <see cref="IDocumentOperations.QueueSqlCommand"/> is a
    /// <see cref="MartenCommandException"/> around the <see cref="PostgresException"/>, and is one only when its constraint
    /// is one the app named with <see cref="MartenServiceCollectionExtensions.TreatUniqueViolationAsConcurrencyConflict"/>.
    /// Marten raises an <see cref="AggregateException"/> when more than one operation of the batch fails, which is a
    /// concurrency conflict only when every one of them is.
    /// </summary>
    private bool IsConcurrencyConflict(Exception exception)
    {
        return exception switch
        {
            AggregateException { InnerExceptions.Count: > 0 } aggregate => aggregate.InnerExceptions.All(this.IsSingleConflict),
            _ => this.IsSingleConflict(exception),
        };
    }

    private bool IsSingleConflict(Exception exception)
    {
        return exception switch
        {
            ConcurrencyException or DocumentAlreadyExistsException => true,
            MartenCommandException { InnerException: PostgresException postgres } => this.IsNamedUniqueViolation(postgres),
            PostgresException postgres => this.IsNamedUniqueViolation(postgres),
            _ => false,
        };
    }

    /// <summary>
    /// Whether <paramref name="postgres"/> is a unique violation of a constraint the app named, on its own or qualified by
    /// its schema.
    /// </summary>
    private bool IsNamedUniqueViolation(PostgresException postgres)
    {
        if (postgres.SqlState != PostgresErrorCodes.UniqueViolation || postgres.ConstraintName is not { } constraint || this._conflictConstraints.Count == 0)
        {
            return false;
        }

        // A registered name with a dot is qualified by its schema, so a bare constraint name matches only a registration
        // without one: otherwise a quoted constraint whose own name holds a dot would match a qualified registration made
        // for another schema.
        return (!constraint.Contains('.', StringComparison.Ordinal) && this._conflictConstraints.Contains(constraint))
               || (postgres.SchemaName is { } schema && this._conflictConstraints.Contains(schema + "." + constraint));
    }

    /// <summary>
    /// Gets whether <paramref name="session"/> has operations or events queued, which is what makes Marten save it.
    /// </summary>
    private static bool HasPendingWork(IDocumentSession session)
    {
        var pendingChanges = session.PendingChanges;

        return pendingChanges.Operations().Any()
               || pendingChanges.Streams().Any(static stream => stream.Events.Count > 0);
    }
}
