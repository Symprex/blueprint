using Blueprint.Persistence;
using JetBrains.Annotations;

namespace Blueprint.Retry;

/// <summary>
/// Reruns the operation when an attempt fails in a way its named retry policy covers. Blueprint has
/// <see cref="DbConcurrencyConflict"/> built in: the unit of work save is refused because another request wrote first
/// (<see cref="ConcurrencyConflictException"/>), so a handler that reads before it writes — a find-or-create — sees what the
/// other request wrote and can answer with it; after the last rerun is refused too, the answer is the operation's
/// <see cref="ConcurrencyConflictErrorAttribute"/> 409. An application registers its own policies by name with
/// <c>AddRetryPolicy</c>. An operation may carry several, each naming a different policy: a failure goes to the first, in
/// the order the attributes are written, whose policy matches it, and each policy counts its own reruns, so one that is spent
/// lets the failure through rather than hand it to a later one.
/// </summary>
/// <remarks>
/// <para>
/// Each attempt runs the whole generated pipeline in a DI scope of its own, and so a fresh unit of work. What a failed
/// attempt left in scoped buffers is thrown away with it: its store writes, its outbox messages (Rebus sends in the
/// pipeline's transaction, an <c>IMessageOutbox</c>), its background tasks. Nothing is audited for it. Only a root
/// execution is rerun; a nested one lets the failure through to its root. A cancelled operation is not rerun.
/// </para>
/// <para>
/// It is the author's statement that the handler is safe to run again. A handler that calls outside directly (HTTP, a
/// payment provider, email) makes that call again on every rerun, so every such call must carry an idempotency key that
/// is the same on every rerun and send the same request — or, better, be moved into a message sent through the outbox.
/// Writes a handler saved part-way, itself or through a nested command, are committed and stay. See
/// <c>docs/adr/0001-rerunning-an-operation-after-a-refused-save.md</c>.
/// </para>
/// <para>
/// The policy is named by a string, so any name compiles: whether a policy has it is known only to the running
/// application, whose generated pipeline fails as it is made when none does, rather than run the operation without its
/// reruns. The generator refuses a null, empty or whitespace name, and the same name twice on one operation (BPRT006); the attribute on an operation with
/// <c>[NoRebusTransaction]</c>, whose sends would survive a failed attempt (BPRT002); <see cref="Times"/> outside 1–5
/// (BPRT003); the attribute on an operation with a <c>Stream</c> property (BPRT004) and on a background task (BPRT005).
/// <see cref="DbConcurrencyConflict"/> alone needs the pipeline's save, so it is refused on an operation that does not
/// save (<c>[DoNotSaveChanges]</c>, BPRT001).
/// </para>
/// </remarks>
[PublicAPI]
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = true)]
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
    /// <param name="policy">
    /// The named policy whose failure reruns the operation: <see cref="DbConcurrencyConflict"/>, or one the application
    /// registers.
    /// </param>
    public RetryOnAttribute(string policy)
    {
        this.Policy = policy;
    }

    /// <summary>
    /// Gets the named policy whose failure reruns the operation.
    /// </summary>
    public string Policy { get; }

    /// <summary>
    /// Gets or sets how many times the operation is rerun, 1 to <see cref="MaxTimes"/>, whatever its policy says. Left
    /// out, it is 0, and the operation is rerun as many times as its policy says (once, for
    /// <see cref="DbConcurrencyConflict"/>, unless the application configures it otherwise).
    /// </summary>
    public int Times { get; set; }
}
