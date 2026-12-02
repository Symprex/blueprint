using System.Net;
using System.Text.Json;
using Blueprint.EndToEnd.Tests.SampleSystem;
using Blueprint.Http;
using Blueprint.HttpClient;
using Blueprint.Runtime.Exec;
using Blueprint.SourceGenerator.Sample.Contract.Api;
using Blueprint.Validation;

namespace Blueprint.EndToEnd.Tests;

/// <summary>
/// A 422 that is a problem of its own, not a validation failure, across the real gateway-to-inner hop (Symprex/blueprint#235):
/// the inner service refuses to discard a published template with <c>DiscardTemplateCommand.Published</c>, a 422
/// <c>template_published</c>. The client used to read every 422 as a validation failure, so the problem's type and title
/// were dropped and the gateway answered with an empty validation problem. A real validation failure is still one.
/// </summary>
[Collection(SampleSystemCollection.Name)]
public sealed class GatewayUnprocessableProblemTests(SampleSystemFixture system)
{
    [Fact]
    public async Task An_inner_422_problem_reaches_the_gateways_client_with_its_type_and_title()
    {
        var id = await this.SeedPublishedTemplateAsync("Published Gateway Template");
        using var caller = system.Gateway.CreateClient(system.CreateCallerToken());

        var response = await caller.DeleteAsync($"gateway/templates/{id}/discard");

        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity, text);
        using var problem = JsonDocument.Parse(text);
        problem.RootElement.GetProperty("type").GetString().Should().Be("template_published");
        problem.RootElement.GetProperty("title").GetString().Should().Be("Template is published");
        problem.RootElement.GetProperty("detail").GetString().Should().Be($"Template '{id}' is published and cannot be discarded.");
        problem.RootElement.TryGetProperty("errors", out _).Should().BeFalse(text);
    }

    [Fact]
    public async Task A_direct_client_call_receives_the_422_problem_with_its_type()
    {
        var id = await this.SeedPublishedTemplateAsync("Published Direct Template");
        using var httpClient = system.Inner.CreateClient(system.CreateCallerToken());
        httpClient.BaseAddress = new Uri(system.Inner.BaseAddress, "api/");

        var act = () => new BlueprintHttpClient(httpClient)
            .ForwardAsync<DiscardTemplateCommand, ResourceEvent<TemplateApiResource>>(new DiscardTemplateCommand { Id = id });

        var thrown = (await act.Should().ThrowAsync<BlueprintApiException>()).Which;
        thrown.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        thrown.HttpStatus.Should().Be(422);
        thrown.Type.Should().Be("template_published");
        thrown.Title.Should().Be("Template is published");
    }

    [Fact]
    public async Task An_inner_validation_failure_is_still_a_validation_failure_through_the_gateway()
    {
        // The gateway's rename declares no length limit on HtmlSource; the inner UpdateTemplateCommand's [MaxLength(50000)]
        // refuses it after the hop, so the 422 is the inner service's validation problem, passed back with its errors.
        var id = await system.SeedTemplateAsync("Over-long Rename Template");
        using var caller = system.NativeGateway.CreateClient(system.CreateCallerToken());

        var response = await caller.PutAsJsonAsync(
            $"gateway/templates/{id}",
            new { name = "Renamed", htmlSource = new string('h', 50001) });

        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity, text);
        using var problem = JsonDocument.Parse(text);
        problem.RootElement.GetProperty("errors").EnumerateObject()
            .Select(static error => error.Name)
            .Should().ContainSingle(static name => name.Equals("htmlSource", StringComparison.OrdinalIgnoreCase), text);
    }

    [Fact]
    public async Task A_direct_client_call_receives_an_inner_validation_failure_as_a_validation_exception()
    {
        var id = await system.SeedTemplateAsync("Over-long Direct Template");
        using var httpClient = system.Inner.CreateClient(system.CreateCallerToken());
        httpClient.BaseAddress = new Uri(system.Inner.BaseAddress, "api/");

        var act = () => new BlueprintHttpClient(httpClient)
            .ForwardAsync<UpdateTemplateCommand, ResourceEventResult<TemplateApiResource>>(
                new UpdateTemplateCommand { Id = id, Name = "Renamed", HtmlSource = new string('h', 50001) });

        (await act.Should().ThrowAsync<ValidationException>()).Which.Errors.Keys
            .Should().ContainSingle(static key => key.Equals("htmlSource", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Creates a template in the inner app and publishes it there, returning its id.
    /// </summary>
    private async Task<string> SeedPublishedTemplateAsync(string name)
    {
        var id = await system.SeedTemplateAsync(name);
        using var inner = system.Inner.CreateClient(system.CreateCallerToken());

        var response = await inner.PostAsync($"api/templates/{id}/publish", content: null);

        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());

        return id;
    }
}
