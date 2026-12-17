using Blueprint.Idempotency;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Blueprint.Marten.Idempotency;

/// <summary>
/// A hosted service that deletes the <see cref="IdempotencyRecord"/>s that have expired, in every tenant, once when the
/// host starts and then every <see cref="ExpiredIdempotencyRecordCleanupOptions.Interval"/>. Registered by
/// <see cref="MartenServiceCollectionExtensions.AddMartenIdempotencyStore"/> (docs/adr/2026-12-01-replaying-a-repeated-request-from-an-idempotency-store.md).
/// </summary>
/// <remarks>
/// <para>
/// An expired record is never replayed, so deleting it only reclaims space. The pass deletes with SQL against the indexed
/// <c>expires_at</c> column rather than through a session, because the document is conjoined and a session's delete reaches
/// only its own tenant's rows. "Now" is the app's <see cref="TimeProvider"/>, as the store and the pipeline judge expiry by.
/// </para>
/// <para>
/// A pass that fails is logged and tried again at the next interval: it never stops the host. The host does refuse to
/// start when the records are not conjoined, which is a configuration error rather than a failed pass.
/// <see cref="CleanUpAsync"/> is one pass, for a caller or test that does not want to wait on the timer.
/// </para>
/// <para>
/// The <see cref="IDocumentStore"/> is resolved in a scope of its own for the start check and for each pass, never held,
/// so the service works whether the app registers the store as a singleton or as a scoped decorator
/// over it (Symprex/blueprint#219).
/// </para>
/// </remarks>
public sealed partial class ExpiredIdempotencyRecordCleanupService : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ExpiredIdempotencyRecordCleanupOptions _options;
    private readonly ILogger<ExpiredIdempotencyRecordCleanupService> _logger;
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Initialises a new instance of the <see cref="ExpiredIdempotencyRecordCleanupService"/> class.
    /// </summary>
    /// <param name="scopeFactory">Makes the scope the document store the records are in is resolved from.</param>
    /// <param name="options">The cleanup options.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="timeProvider">The clock expiry is judged by, or <see langword="null"/> for the system clock.</param>
    public ExpiredIdempotencyRecordCleanupService(
        IServiceScopeFactory scopeFactory,
        IOptions<ExpiredIdempotencyRecordCleanupOptions> options,
        ILogger<ExpiredIdempotencyRecordCleanupService> logger,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(scopeFactory);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);

        this._scopeFactory = scopeFactory;
        this._options = options.Value;
        this._logger = logger;
        this._timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">
    /// The store's <see cref="IdempotencyRecord"/> document is not conjoined or has no <c>expires_at</c> column, or the
    /// options' <see cref="ExpiredIdempotencyRecordCleanupOptions.Interval"/> or
    /// <see cref="ExpiredIdempotencyRecordCleanupOptions.BatchSize"/> is not positive.
    /// </exception>
    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        await using (var scope = this._scopeFactory.CreateAsyncScope())
        {
            MartenIdempotencyStore.ThrowIfNotConjoined(scope.ServiceProvider.GetRequiredService<IDocumentStore>().Options);
        }

        if (this._options.Interval <= TimeSpan.Zero)
        {
            throw new InvalidOperationException($"ExpiredIdempotencyRecordCleanupOptions.Interval is {this._options.Interval}, and must be positive.");
        }

        this.ThrowIfBatchSizeNotPositive();

        await base.StartAsync(cancellationToken);
    }

    /// <summary>
    /// Deletes every record whose <see cref="IdempotencyRecord.ExpiresAt"/> has passed, in every tenant, one
    /// <see cref="ExpiredIdempotencyRecordCleanupOptions.BatchSize"/> at a time.
    /// </summary>
    /// <remarks>
    /// The table is created first if Marten has not yet, so a pass before any record was saved deletes nothing rather than
    /// failing.
    /// </remarks>
    /// <param name="cancellationToken">Cancellation token for the pass.</param>
    /// <returns>The number of records deleted.</returns>
    /// <exception cref="InvalidOperationException">
    /// The options' <see cref="ExpiredIdempotencyRecordCleanupOptions.BatchSize"/> is not positive: a batch of none would
    /// delete nothing, and the pass would ask again forever.
    /// </exception>
    public async Task<int> CleanUpAsync(CancellationToken cancellationToken = default)
    {
        // Checked here as well as at start, as a pass can be called without starting the service.
        this.ThrowIfBatchSizeNotPositive();

        await using var scope = this._scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IDocumentStore>();
        var database = store.Storage.Database;

        await database.EnsureStorageExistsAsync(typeof(IdempotencyRecord), cancellationToken);

        var table = store.Options.FindOrResolveDocumentType(typeof(IdempotencyRecord)).TableName.QualifiedName;
        var now = this._timeProvider.GetUtcNow();
        var batchSize = this._options.BatchSize;

        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);

        var total = 0;
        int deleted;

        do
        {
            // By the conjoined key, which is unique across the whole table; a ctid is unique only within one partition.
            await using var command = new NpgsqlCommand(
                $"delete from {table} where (tenant_id, id) in (select tenant_id, id from {table} where expires_at <= @now limit @batch)",
                connection);
            command.Parameters.AddWithValue("now", now);
            command.Parameters.AddWithValue("batch", batchSize);

            deleted = await command.ExecuteNonQueryAsync(cancellationToken);
            total += deleted;
        }
        while (deleted >= batchSize);

        return total;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!this._options.Enabled)
        {
            return;
        }

        using var timer = new PeriodicTimer(this._options.Interval, this._timeProvider);

        do
        {
            try
            {
                var deleted = await this.CleanUpAsync(stoppingToken);

                LogCleanedUp(this._logger, deleted);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                LogCleanUpFailed(this._logger, exception);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    [LoggerMessage(EventId = 37, Level = LogLevel.Debug, Message = "Deleted {Deleted} expired idempotency record(s)")]
    private static partial void LogCleanedUp(ILogger logger, int deleted);

    [LoggerMessage(EventId = 38, Level = LogLevel.Error, Message = "Deleting expired idempotency records failed; it is tried again at the next interval")]
    private static partial void LogCleanUpFailed(ILogger logger, Exception exception);

    private void ThrowIfBatchSizeNotPositive()
    {
        if (this._options.BatchSize <= 0)
        {
            throw new InvalidOperationException($"ExpiredIdempotencyRecordCleanupOptions.BatchSize is {this._options.BatchSize}, and must be positive.");
        }
    }
}
