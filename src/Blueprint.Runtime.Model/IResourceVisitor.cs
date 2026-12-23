namespace Blueprint.Model;

/// <summary>
/// Does something with each resource a <see cref="ResourceWalker"/> reaches: the root, the items of a collection, and
/// every resource held in a property at any depth.
/// </summary>
/// <remarks>
/// The visitor is the action and the walker is the traversal. The walker owns going down through properties and
/// collections, remembers what it has reached so each resource is visited once and a cycle ends, and fails on what it
/// cannot walk safely (a deferred sequence held in a property). A visitor only receives resources, so it needs no
/// knowledge of how they are held. The host's link step is one visitor; it collects what it is handed and links it once the
/// walk is complete.
/// </remarks>
public interface IResourceVisitor
{
    /// <summary>
    /// Visits a resource the walk has reached, which it hands over once however many times it is reached.
    /// </summary>
    /// <param name="resource">The resource reached.</param>
    void Visit(ILinkableResource resource);
}
