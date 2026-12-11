using System.Collections.Concurrent;
using Blueprint.Messaging;
using Blueprint.Persistence;

namespace Blueprint.Testing;

/// <summary>
/// The entries every <see cref="InMemoryMessageInbox"/> of a container has committed: a singleton, registered by
/// <see cref="InMemoryMessageInboxServiceCollectionExtensions.AddInMemoryMessageInbox"/>, that a test reads to see what was
/// written. One save that carries entries commits at a time, so of two that mark one message handled only the first does.
/// </summary>
public sealed class InMemoryMessageInboxEntries
{
    private readonly ConcurrentDictionary<(string Tenant, string Id), MessageInboxEntry> _committed = new();
    private readonly SemaphoreSlim _commit = new(1, 1);
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Initialises a new instance of the <see cref="InMemoryMessageInboxEntries"/> class.
    /// </summary>
    /// <param name="timeProvider">The clock an entry's expiry is judged by.</param>
    public InMemoryMessageInboxEntries(TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);

        this._timeProvider = timeProvider;
    }

    /// <summary>
    /// Gets the committed entries, live or expired, of every tenant.
    /// </summary>
    public IReadOnlyList<MessageInboxEntry> Committed => this._committed.Values.ToList();

    /// <summary>
    /// Whether <paramref name="tenant"/> has committed a live entry with <paramref name="id"/>.
    /// </summary>
    /// <param name="tenant">The tenant, or <see langword="null"/> for none.</param>
    /// <param name="id">The entry's id.</param>
    /// <returns><see langword="true"/> when it has and the entry has not expired.</returns>
    public bool IsLive(string? tenant, string id)
    {
        return this._committed.TryGetValue((tenant ?? string.Empty, id), out var entry) && entry.ExpiresAt > this._timeProvider.GetUtcNow();
    }

    /// <summary>
    /// Runs <paramref name="save"/> and, if it succeeds, commits <paramref name="pending"/>, replacing expired entries.
    /// </summary>
    /// <param name="pending">The entries to commit, each with its tenant.</param>
    /// <param name="save">The wrapped unit of work's save.</param>
    /// <param name="cancellationToken">A token to cancel the save.</param>
    /// <returns>A task that completes once the save has.</returns>
    /// <exception cref="ConcurrencyConflictException">An entry clashes with a live committed one, or with another pending.</exception>
    internal async Task SaveAsync(
        IReadOnlyList<(string Tenant, MessageInboxEntry Entry)> pending,
        Func<CancellationToken, Task> save,
        CancellationToken cancellationToken)
    {
        await this._commit.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            var adding = new HashSet<(string, string)>();

            foreach (var (tenant, entry) in pending)
            {
                if (this.IsLive(tenant, entry.Id) || !adding.Add((tenant, entry.Id)))
                {
                    throw new ConcurrencyConflictException(
                        "Another delivery of the same message was saved first. Retry the delivery to have it dropped.",
                        new InvalidOperationException($"A message inbox entry with the id '{entry.Id}' has already been inserted."));
                }
            }

            await save(cancellationToken).ConfigureAwait(false);

            foreach (var (tenant, entry) in pending)
            {
                this._committed[(tenant, entry.Id)] = entry;
            }
        }
        finally
        {
            this._commit.Release();
        }
    }
}
