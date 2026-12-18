using JetBrains.Annotations;

namespace Blueprint.Tasks;

/// <summary>
/// An <see cref="IBackgroundTaskScheduler"/> that holds the tasks enqueued in its scope until
/// <see cref="IBackgroundTaskScheduler.RunNowAsync"/> dispatches them, and can say whether it holds any.
/// </summary>
/// <remarks>
/// The Rebus inbox asks before it records a delivery (docs/adr/2026-12-02-an-inbox-drops-a-redelivered-rebus-message.md): tasks are dispatched after the save that would commit the
/// record, so a dispatch that then failed would leave the retry dropped and the tasks never sent. A delivery whose scope holds
/// tasks is not recorded. A scheduler that does not implement this is taken to hold some.
/// </remarks>
[PublicAPI]
public interface IBackgroundTaskBuffer
{
    /// <summary>
    /// Gets a value indicating whether tasks have been enqueued or scheduled that have not yet been dispatched.
    /// </summary>
    bool HasPendingTasks { get; }
}
