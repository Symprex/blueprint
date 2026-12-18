namespace Blueprint.Rebus;

/// <summary>
/// Takes a message out of the Rebus inbox, so a redelivery of it is handled again rather than dropped (docs/adr/2026-12-02-an-inbox-drops-a-redelivered-rebus-message.md).
/// </summary>
/// <remarks>
/// <para>
/// Put it on an operation delivered as a message, on a plain <c>IHandleMessages&lt;T&gt;</c>, or on the message type. A
/// delivery is left out of the inbox when its message type, or any one of the plain handlers resolved for it, has the
/// attribute: the handlers of one delivery share one transaction, so one record answers for all of them.
/// </para>
/// <para>
/// Only for a handler that is safe, and meant, to run again for the same message, such as one that recomputes state from
/// scratch. Every other handler of an app that registers an <see cref="Messaging.IMessageInbox"/> is in the inbox.
/// </para>
/// </remarks>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class NoRebusInboxAttribute : Attribute;
