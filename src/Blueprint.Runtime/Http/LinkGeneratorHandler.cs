using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Blueprint.Model;
using Blueprint.Runtime.Exec;

namespace Blueprint.Http;

/// <summary>
/// Static handler that orchestrates link population on operation results. Resolves
/// <see cref="IResourceLinkGenerator"/> instances from DI and invokes them on the
/// operation result, handling both single resources and collections.
/// The result's content is what is linked: a bare resource or collection, which the pipeline returns in an
/// <see cref="OkResult"/>, the content of an <see cref="OkResult"/>, <see cref="CreatedResult"/> or
/// <see cref="AcceptedResult"/> (a union's member included), or a resource event's data.
/// Every resource reached from the content is linked once: the content, the items of a collection, and each resource held
/// in a property at any depth (see <see cref="ResourceWalker"/>), so a nested resource's link checks run as a top-level
/// resource's do.
/// </summary>
public static class LinkGeneratorHandler
{
    /// <summary>
    /// Adds links to the result of an operation by invoking all registered
    /// <see cref="IResourceLinkGenerator"/> instances.
    /// </summary>
    /// <param name="apiLinkGenerator">The link generator for URL construction.</param>
    /// <param name="registeredGenerators">All registered resource link generators.</param>
    /// <param name="context">The current operation context.</param>
    /// <param name="result">The operation result to enrich with links.</param>
    /// <returns>A <see cref="ValueTask"/> representing the asynchronous link population.</returns>
    public static ValueTask AddLinksAsync(
        IApiLinkGenerator apiLinkGenerator,
        IEnumerable<IResourceLinkGenerator> registeredGenerators,
        ApiOperationContext context,
        OperationResult result)
    {
        var content = result switch
        {
            OkResult okResult => okResult.Content,
            CreatedResult createdResult => createdResult.Content,
            AcceptedResult acceptedResult => acceptedResult.Content,
            ResourceEventResult resourceEventResult => resourceEventResult.Content,
            ResourceEvent resourceEvent => resourceEvent.Data,
            _ => null,
        };

        return content is not null
            ? AddLinksAsyncCore(apiLinkGenerator, registeredGenerators, context, result, content)
            : default;
    }

    private static async ValueTask AddLinksAsyncCore(
        IApiLinkGenerator apiLinkGenerator,
        IEnumerable<IResourceLinkGenerator> registeredGenerators,
        ApiOperationContext context,
        OperationResult result,
        object content)
    {
        var original = content;
        var materialised = false;

        if (result is CreatedResult or AcceptedResult && content is IQueryable query)
        {
            // Materialised as a list of the query's element type, so the content is still what the typed wrapper declares
            // (a list of object is no IEnumerable<T>) and is written element by element as the query was: a T[] would not
            // be, as System.Text.Json writes a byte[] as a Base64 string.
            content = MaterialiseQuery(query);
            materialised = true;
        }

        var enriched = await AddResourceLinksAsync(apiLinkGenerator, registeredGenerators, context, content).ConfigureAwait(false);

        if (materialised && enriched is IEnumerable linked && !DeclaredContentAccepts(result, linked))
        {
            // The wrapper declares a query (CreatedResult<IQueryable<T>>, say), which no list is: it is given a query over
            // the linked items, which enumerates them, not the source, again.
            enriched = AsQueryable(linked);
        }

        // A materialised IQueryable replaces the query, so the host writes the linked items rather than enumerating it again.
        if (ReferenceEquals(original, enriched))
        {
            return;
        }

        switch (result)
        {
            case OkResult ok:
                ok.Content = enriched;
                break;
            case CreatedResult created:
                created.Content = enriched;
                break;
            case AcceptedResult accepted:
                accepted.Content = enriched;
                break;
        }
    }

    /// <summary>
    /// Enumerates <paramref name="query"/> once into a list of its element type. Where code cannot be generated at run time
    /// the list is of <see cref="object"/>, as an <see cref="OkResult"/>'s materialised query is.
    /// </summary>
    private static object MaterialiseQuery(IQueryable query)
    {
        // Enumerated as it is, not through Queryable.Cast, which would add an operator a provider may not translate.
        var items = new List<object>();

        foreach (var item in query)
        {
            items.Add(item);
        }

        if (!RuntimeFeature.IsDynamicCodeSupported)
        {
            return items;
        }

        var list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(query.ElementType), items.Count)!;

        foreach (var item in items)
        {
            list.Add(item);
        }

        return list;
    }

    /// <summary>
    /// Whether the content type a typed <see cref="CreatedResult{T}"/> or <see cref="AcceptedResult{T}"/> declares can hold
    /// <paramref name="content"/>; an untyped result declares none, so it can.
    /// </summary>
    private static bool DeclaredContentAccepts(OperationResult result, object content)
    {
        var resultType = result.GetType();

        return !resultType.IsGenericType || resultType.GetGenericArguments()[0].IsInstanceOfType(content);
    }

    [UnconditionalSuppressMessage(
        "Trimming",
        "IL2026",
        Justification = "An in-memory query over a list the link step has just made, of an element type the operation's own result names.")]
    [UnconditionalSuppressMessage(
        "AOT",
        "IL3050",
        Justification = "Called only for a list of the query's element type, which is made only where dynamic code is supported.")]
    private static IQueryable AsQueryable(IEnumerable linked)
    {
        return Queryable.AsQueryable(linked);
    }

    private static async ValueTask<object> AddResourceLinksAsync(
        IApiLinkGenerator apiLinkGenerator,
        IEnumerable<IResourceLinkGenerator> generators,
        ApiOperationContext context,
        object resource)
    {
        var enumerable = resource is IApiResourceCollection collection
            ? collection.GetEnumerable()
            : resource as IEnumerable<object>;

        if (enumerable is IQueryable<object>)
        {
            // Materialise deferred queries so link mutations are preserved on the actual return
            resource = enumerable.ToList();
        }

        var toLink = new ResourcesToLink();
        ResourceWalker.Walk(resource, toLink);

        // Linked one at a time, in the order the walk reached them: content first, then what it holds. The walk is
        // complete before the first link is added, so a link generator never sees a graph that is still being walked.
        foreach (var linkableResource in toLink.Resources)
        {
            await AddLinksAsync(apiLinkGenerator, generators, context, linkableResource).ConfigureAwait(false);
        }

        return resource;
    }

    private static async ValueTask AddLinksAsync(
        IApiLinkGenerator apiLinkGenerator,
        IEnumerable<IResourceLinkGenerator> generators,
        ApiOperationContext context,
        ILinkableResource result)
    {
        // Individual IResourceLinkGenerator implementations (e.g. EntityOperationResourceLinkGenerator)
        // carry their own ILogger for per-link trace diagnostics, so no logger resolution needed here.
        foreach (var resourceLinkGenerator in generators)
        {
            await resourceLinkGenerator.AddLinksAsync(apiLinkGenerator, context, result).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The link step's visitor: collects every resource the walk reaches, so they are linked once the walk is complete.
    /// Linking is asynchronous, which a visit is not.
    /// </summary>
    private sealed class ResourcesToLink : IResourceVisitor
    {
        public List<ILinkableResource> Resources { get; } = [];

        public void Visit(ILinkableResource resource)
        {
            this.Resources.Add(resource);
        }
    }
}
