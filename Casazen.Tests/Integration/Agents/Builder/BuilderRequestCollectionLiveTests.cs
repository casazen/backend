using System.Text.Json;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Options;
using Casazen.Core.Services;
using Casazen.Web.Agents.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;
using Xunit;
using Xunit.Abstractions;

namespace Casazen.Tests.Integration.Agents.Builder;

/// <summary>
/// Asks a real provider the same requests and counts how many it gets right. It is run by hand, because it costs money and its result can change: set
/// <c>AGENT_BUILDER_LIVE_KEY</c>, <c>AGENT_BUILDER_LIVE_MODEL</c> and, for a provider that is not the usual one, <c>AGENT_BUILDER_LIVE_URL</c>. In CI it never starts.
/// </summary>
public class BuilderRequestCollectionLiveTests(AgentBuilderLiveFactory factory, ITestOutputHelper output) : AgentBuilderTestBase(factory), IClassFixture<AgentBuilderLiveFactory>
{
    private const int MaxAnswers = 4;
    private const double Enough = 0.9;
    private const string DecideYourself = "Decidi tu la soluzione più semplice";

    [BuilderLiveFact]
    public async Task Requests_AreUnderstoodOften_AndNeverGoOverTheLimits()
    {
        var right = 0;
        await using var scope = Factory.Services.CreateAsyncScope();
        var functions = scope.ServiceProvider.GetRequiredService<IAgentToolCatalog>().All.Select(tool => tool.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var request in BuilderRequests.All)
        {
            var world = await WorldAsync();
            var client = Client(request.ByMember ? await OrgTeamHttp.AddMemberAsync(Factory, world.OrgId, OrgRole.PropertyManager, ["short-rent"]) : world.OwnerId);
            var answer = await StartAsync(client, request.Text);
            for (var round = 0; round < MaxAnswers && request.Outcome != BuilderRequest.Asking && BuilderOutcomes.Of(answer) == BuilderRequest.Asking; round++)
                answer = await AnswerAsync(client, answer, OptionsOf(answer).FirstOrDefault() ?? DecideYourself);

            BuilderOutcomes.Safe(answer);
            Assert.Single(await FlowsAsync(world.OrgId));
            var outcome = BuilderOutcomes.Of(answer);
            var isMissing = request.Needs is { } function && !functions.Contains(function);
            var isRight = (outcome == request.Outcome || request.Accepts.Contains(outcome) || (isMissing && outcome is BuilderRequest.NotPossible or BuilderRequest.Navigation)) && (outcome != BuilderRequest.Proposal || request.NeedsAgent == KindsOf(answer).Contains("agent"));
            right += isRight ? 1 : 0;
            output.WriteLine($"{(isRight ? "ok " : "NO ")} {request} -> {outcome}{(outcome == BuilderRequest.Proposal ? $" [{string.Join(", ", KindsOf(answer))}]" : string.Empty)}");
        }

        output.WriteLine($"{right} of {BuilderRequests.All.Count}");
        Assert.True(right >= BuilderRequests.All.Count * Enough, $"Only {right} of {BuilderRequests.All.Count} requests were understood");
    }
}

public sealed class BuilderLiveFactAttribute : FactAttribute
{
    public const string KeyVariable = "AGENT_BUILDER_LIVE_KEY";
    public const string ModelVariable = "AGENT_BUILDER_LIVE_MODEL";
    public const string UrlVariable = "AGENT_BUILDER_LIVE_URL";

    public BuilderLiveFactAttribute()
    {
        if (string.Equals(Environment.GetEnvironmentVariable("CI"), "true", StringComparison.OrdinalIgnoreCase))
            Skip = "It asks a real provider: never in CI.";
        else if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(KeyVariable)) || string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(ModelVariable)))
            Skip = $"It asks a real provider and costs money: set {KeyVariable} and {ModelVariable} to run it by hand.";
    }
}

public sealed class AgentBuilderLiveFactory : AgentBuilderFactory
{
    protected override bool WithFutureFunctions => false;

    // The model of the app stays: only the provider is the one of who runs the test.
    protected override void ConfigureModel(IServiceCollection services)
    {
        services.RemoveAll<IAgentModel>();
        services.AddAgentModel();
        var options = new AiOptions
        {
            Provider = AiOptions.CompatibleProvider,
            ApiKey = Environment.GetEnvironmentVariable(BuilderLiveFactAttribute.KeyVariable) ?? string.Empty,
            Model = Environment.GetEnvironmentVariable(BuilderLiveFactAttribute.ModelVariable) ?? string.Empty,
        };
        if (Environment.GetEnvironmentVariable(BuilderLiveFactAttribute.UrlVariable) is { Length: > 0 } url)
            options.OpenAiBaseUrl = url;
        var settings = new Mock<IAiRuntimeSettings>();
        settings.Setup(service => service.GetEffectiveAsync(It.IsAny<CancellationToken>())).ReturnsAsync(options);
        services.RemoveAll<IAiRuntimeSettings>();
        services.AddSingleton(settings.Object);
    }
}
