using Blueprint.Persistence;
using JetBrains.Annotations;

namespace Blueprint.Retry;

/// <summary>
/// Reruns the operation when the failure its named policy covers happens. The one policy today is
/// <see cref="DbConcurrencyConflict"/>: the unit of work save is refused because another request wrote first
/// (<see cref="ConcurrencyConflictException"/>), so a handler that reads before it writes — a find-or-create — sees what the
/// other request wrote and can answer with it. After the last rerun is refused too, the answer is the operation's
/// <see cref="ConcurrencyConflictErrorAttribute"/> 409.
/// </summary>
/// <remarks>
/// <para>
/// Each attempt runs the whole generated pipeline in a DI scope of its own, and so a fresh unit of work. What a refused
/// attempt left in scoped buffers is thrown away with it: its store writes, its outbox messages (Rebus sends in the
/// pipeline's transaction, an <c>IMessageOutbox</c>), its background tasks. Nothing is audited for it. Only a root
/// execution is rerun; a nested one lets the refusal through to its root. A cancelled operation is not rerun.
/// </para>
/// <para>
/// It is the author's statement that the handler is safe to run again. A handler that calls outside directly (HTTP, a
/// payment provider, email) makes that call again on every rerun, so every such call must carry an idempotency key that
/// is the same on every rerun and send the same request — or, better, be moved into a message sent through the outbox.
/// Writes a handler saved part-way, itself or through a nested command, are committed and stay. See
/// <c>docs/adr/0001-rerunning-an-operation-after-a-refused-save.md</c>.
/// </para>
/// <para>
/// The policy is named by a string so that a registry of named policies can add more later without changing this
/// attribute. Until then the generator accepts only <see cref="DbConcurrencyConflict"/> (BPP008 otherwise). It refuses the
/// attribute on an operation that does not save (<c>[DoNotSaveChanges]</c>, BPP003), on one with
/// <c>[NoRebusTransaction]</c>, whose sends would survive the refusal (BPP004), with <see cref="Times"/> outside 1–5
/// (BPP005), on one with a <c>Stream</c> property (BPP006) and on a background task (BPP007).
/// </para>
/// </remarks>
[PublicAPI]
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = false)]
public sealed class RetryOnAttribute : Attribute
{
    /// <summary>
    /// The policy that reruns an operation whose unit of work save is refused because another request wrote first.
    /// </summary>
    public const string DbConcurrencyConflict = "db-concurrency-conflict";

    /// <summary>
    /// The most reruns an operation may ask for.
    /// </summary>
    public const int MaxTimes = 5;

    /// <summary>
    /// Initialises a new instance of the <see cref="RetryOnAttribute"/> class.
    /// </summary>
    /// <param name="policy">The named policy whose failure reruns the operation: <see cref="DbConcurrencyConflict"/>.</param>
    public RetryOnAttribute(string policy)
    {
        this.Policy = policy;
    }

    /// <summary>
    /// Gets the named policy whose failure reruns the operation.
    /// </summary>
    public string Policy { get; }

    /// <summary>
    /// Gets or sets how many times the operation is rerun, 1 to <see cref="MaxTimes"/>. Defaults to 1.
    /// </summary>
    public int Times { get; set; } = 1;
}
