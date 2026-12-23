using System.ComponentModel;
using System.Text.Json.Serialization;

namespace Blueprint.Model;

/// <summary>
/// Represents a linkable resource, a resource that can have links attached that direct users
/// of the API to other actions or resources related to this one.
/// </summary>
public interface ILinkableResource
{
    /// <summary>
    /// Gets the links that have currently been defined for this resource.
    /// </summary>
    /// <remarks>
    /// Not what is written to JSON, which is <see cref="SerializedLinks"/>.
    /// </remarks>
    [JsonIgnore]
    IDictionary<string, Link> Links { get; }

    /// <summary>
    /// Gets the links a response carries for this resource, written as <c>$links</c>: every one of <see cref="Links"/>, unless
    /// the resource can hold links it was read with from another service, which it leaves out, as <see cref="ApiResource"/> does.
    /// </summary>
    /// <remarks>
    /// Here, and not on <see cref="ApiResource"/> alone, because a resource held in a property of this type is written by
    /// this interface's members, not its own.
    /// </remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    [JsonPropertyName("$links")]
    IDictionary<string, Link> SerializedLinks => this.Links;

    /// <summary>
    /// Adds a new link with the specific rel (relation) and <see cref="Link"/>
    /// definition, throwing an exception if a link with the specific relation already
    /// exists.
    /// </summary>
    /// <param name="rel">The relation the link has to this resource.</param>
    /// <param name="link">The link to be added.</param>
    void AddLink(string rel, Link link);
}
