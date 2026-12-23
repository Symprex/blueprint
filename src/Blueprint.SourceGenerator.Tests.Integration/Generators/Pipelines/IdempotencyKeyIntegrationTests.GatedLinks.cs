using System.Text.Json;
using AwesomeAssertions;
using Blueprint.Authorization;
using Blueprint.Idempotency;
using Blueprint.Model;
using Blueprint.Model.Attributes;
using Blueprint.Runtime.Exec;
using Blueprint.SourceGenerator.Sample.Contract.Api;
using Blueprint.SourceGenerator.Tests.Integration.Generators.OperationDescriptors;
using Microsoft.Extensions.DependencyInjection;

namespace Blueprint.SourceGenerator.Tests.Integration.Generators.Pipelines;

/// <summary>
/// A replay shows the gated links the first answer showed: a record keeps what each resource was read with, which the gate
/// judges it on, and not the links of the answer itself.
/// </summary>
public partial class IdempotencyKeyIntegrationTests
{
    [Theory]
    [InlineData(null, true)]
    [InlineData("{}", true)]
    [InlineData("""{"$links":{}}""", false)]
    [InlineData("""{"$links":{"self":{"href":"http://upstream.internal/t-1"}}}""", false)]
    [InlineData("""{"$links":{"archive":{"href":"http://upstream.internal/t-1/archive"}}}""", true)]
    public async Task A_replay_shows_a_gated_link_where_the_first_answer_did(string? upstreamJson, bool shown)
    {
        // A record used to hold the empty $links of a resource not yet linked, which on replay read as an upstream service
        // that had hidden every one.
        await using var provider = BuildProvider(static services => services.AddSingleton<ILinkVisibilityAuthoriser, UpstreamLinkVisibilityAuthoriser>());
        var app = new IntegrationTestBlueprintApp();

        var first = await SendAsync(provider, app, Command(), baseUri: "https://first.example.test/");
        var replay = await SendAsync(provider, app, Command(), baseUri: "https://second.example.test/");

        replay.Context.HttpContext!.Response.Headers["Idempotent-Replayed"].ToString().Should().Be("true");
        AssertLinks(first.Result.Unwrap<IdempotentGatedApiResource>(), "https://first.example.test/");
        AssertLinks(replay.Result.Unwrap<IdempotentGatedApiResource>(), "https://second.example.test/");

        CreateIdempotentGatedCommand Command()
        {
            return new CreateIdempotentGatedCommand { IdempotencyKey = Blueprint.Idempotency.IdempotencyKey.Parse("key-1"), UpstreamJson = upstreamJson };
        }

        void AssertLinks(IdempotentGatedApiResource holder, string baseUri)
        {
            JsonSerializer.Serialize(holder).Should().NotContain("upstream.internal");

            foreach (var resource in new[] { holder, holder.Child! })
            {
                resource.SerializedLinks.ContainsKey("archive").Should().Be(shown, "for {0} at {1}", resource.Id, baseUri);

                if (shown)
                {
                    resource.SerializedLinks["archive"].Href.Should().StartWith(baseUri);
                }
            }
        }
    }
}

/// <summary>A resource holding another, each with a link gated on an upstream service's.</summary>
public partial class IdempotentGatedApiResource : ApiResource
{
    /// <summary>Gets or sets the resource's id.</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>Gets or sets the resource it holds.</summary>
    public IdempotentGatedApiResource? Child { get; set; }
}

/// <summary>Makes a holder and the resource it holds, read from the JSON an upstream answered with, or built here.</summary>
[RootLink("/idempotency/gated")]
[HttpPost]
public partial class CreateIdempotentGatedCommand : ICommand<CreatedResult<IdempotentGatedApiResource>>
{
    /// <summary>Gets or sets the client's idempotency key.</summary>
    [IdempotencyKey]
    public IdempotencyKey? IdempotencyKey { get; set; }

    /// <summary>Gets or sets what the upstream answered, or null to build the resources here.</summary>
    public string? UpstreamJson { get; set; }

    /// <summary>Handles the command.</summary>
    /// <param name="command">The command.</param>
    /// <returns>The holder.</returns>
    public static CreatedResult<IdempotentGatedApiResource> Handle(CreateIdempotentGatedCommand command)
    {
        var holder = Read(command.UpstreamJson);
        holder.Id = "holder";
        holder.Child = Read(command.UpstreamJson);
        holder.Child.Id = "child";

        return new CreatedResult<IdempotentGatedApiResource>(holder);
    }

    private static IdempotentGatedApiResource Read(string? json)
    {
        return json is null ? new IdempotentGatedApiResource() : JsonSerializer.Deserialize<IdempotentGatedApiResource>(json, JsonSerializerOptions.Web)!;
    }
}

/// <summary>Archives a resource: its link is gated on the archive link an upstream service writes.</summary>
[AllowAnonymous]
[UpstreamLinks<ArchiveTemplateCommand>(Rel = "archive")]
[Link(typeof(IdempotentGatedApiResource), "/idempotency/gated/{Id}/archive", Rel = "archive")]
[HttpPost]
public partial class ArchiveIdempotentGatedCommand : ICommand
{
    /// <summary>Gets or sets the resource to archive.</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>Handles the command.</summary>
    /// <param name="command">The command.</param>
    public static void Handle(ArchiveIdempotentGatedCommand command)
    {
    }
}
