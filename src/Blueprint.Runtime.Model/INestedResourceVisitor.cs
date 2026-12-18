namespace Blueprint.Model;

/// <summary>
/// Receives the values a resource holds in its properties that may be, or hold, other resources, so that the host's link
/// step can link a nested resource as it links the response content.
/// </summary>
/// <remarks>
/// <see cref="ApiResource.VisitNestedResources"/> hands each such value to <see cref="Visit"/>; the source generator writes
/// that override for every <c>partial</c> resource that has such a property, so a consumer implements neither by hand. The
/// visitor decides what a value is: a resource, a collection of them, or neither, which it ignores. It remembers what it has
/// seen, so a value handed to it twice, or a cycle of resources, is visited once.
/// </remarks>
public interface INestedResourceVisitor
{
    /// <summary>
    /// Visits a value held in one of a resource's properties.
    /// </summary>
    /// <param name="value">The property's value, which may be <see langword="null"/>.</param>
    /// <param name="property">The property's path from the resource, its names joined with dots (<c>Address.Resident</c>),
    /// which the visitor names when it cannot link the value, such as a deferred sequence held through <see cref="object"/>.</param>
    void Visit(object? value, string property);
}
