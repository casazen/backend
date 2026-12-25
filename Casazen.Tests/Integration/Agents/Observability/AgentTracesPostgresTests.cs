using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Core.Agents.Enums;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Infrastructure.Agents.Services.Observability;
using Casazen.Tests.Integration.Agents.Stays;
using Casazen.Tests.Integration.Platform.Telemetry;
using Casazen.Tests.Integration.Postgres;
using Casazen.Web.Platform.Telemetry;
using Xunit;

namespace Casazen.Tests.Integration.Agents.Observability;

/// <summary>A whole case with the real client of the AI and an address in the place of its provider: what is told of it is read from the wire.</summary>
public sealed class AgentTracesPostgresTests(TracedStayFactory factory) : IClassFixture<TracedStayFactory>
{
    private const string Message = "Buongiorno, possiamo restare una notte in più? Mio figlio si chiama Ermenegildo.";

    [PostgresFact]
    public async Task Case_FromTheGuestToTheEnd_IsTracedWithoutAWordOfIt()
    {
        var world = await PlayAsync(ProviderFault.None);
        var run = Assert.Single(await world.RunsAsync());
        var steps = await world.StepsAsync();
        Assert.Equal(AgentRunStatus.Done, run.Status);

        var all = factory.Collector.Spans;
        var mine = all.Where(span => span[AgentTelemetryNames.Run] == run.Id.ToString()).ToList();
        var stretches = mine.Where(span => span.Name == AgentTelemetry.Run).ToList();

        // The guest took two hours to answer: what came after is another trace that knows the one before.
        Assert.True(stretches.Count > 1, $"{stretches.Count} stretches");
        Assert.Equal(stretches.Count, stretches.Select(span => span.TraceId).Distinct().Count());
        Assert.Empty(Assert.Single(stretches, span => span.Links.Count == 0).ParentId);
        Assert.All(stretches.Where(span => span.Links.Count > 0), span => Assert.Contains(stretches, before => before.TraceId == span.Links[0].TraceId && before.SpanId == span.Links[0].SpanId));

        // From a step of the history to its trace, and back.
        Assert.All(steps, step => Assert.Contains(stretches, span => span.TraceId == step.TraceId));
        Assert.All(steps, step => Assert.Contains(mine, span => span.Name == AgentTelemetry.Step && span.TraceId == step.TraceId && span[AgentTelemetryNames.StepNumber] == step.Number.ToString()));

        var tree = all.Where(span => stretches.Any(stretch => stretch.TraceId == span.TraceId)).ToList();
        var byId = tree.ToDictionary(span => span.SpanId);
        bool IsInside(OtlpSpan span, string name) => byId.TryGetValue(span.ParentId, out var parent) && (parent.Name == name || IsInside(parent, name));
        Assert.Contains(tree, span => span["gen_ai.operation.name"] is not null && IsInside(span, AgentTelemetry.Step));
        Assert.Contains(tree, span => span.Name == AgentTelemetry.Tool && span[AgentTelemetryNames.Tool] is not null && IsInside(span, AgentTelemetry.Step));
        Assert.All(tree.Where(span => span.Name == AgentTelemetry.Step), span => Assert.True(IsInside(span, AgentTelemetry.Run)));

        Assert.All(tree, span => Assert.Empty(span.Attributes.Keys.Except(TelemetryAttributes.OfSpans)));
        Assert.All(tree, span => Assert.Equal((0, string.Empty), (span.Events, span.StatusMessage)));
        NothingPersonalLeft(world);
    }

    [PostgresFact]
    public async Task StaffPage_ShowsTheTraceOfARun()
    {
        var world = await PlayAsync(ProviderFault.NeverAnswers);
        var run = Assert.Single(await world.RunsAsync());
        using var staff = factory.CreateAuthenticatedClient("auth0|platform-admin", "Admin");

        var page = await staff.GetFromJsonAsync<JsonElement>("/api/admin/agents/runs?period=month&pageSize=100");

        var shown = page.GetProperty("items").EnumerateArray().Single(item => item.GetProperty("id").GetGuid() == run.Id);
        var traceId = AgentTelemetry.TraceIdOf(run.TraceParent);
        Assert.NotNull(traceId);
        Assert.Equal((traceId, $"https://grafana.example/trace/{traceId}"), (shown.GetProperty("traceId").GetString(), shown.GetProperty("traceUrl").GetString()));
        Assert.Contains(factory.Collector.Spans, span => span.TraceId == traceId && span[AgentTelemetryNames.Run] == run.Id.ToString());
        NothingPersonalLeft(world);
    }

    [PostgresFact]
    public async Task Measures_OfACase_SayNothingOfWhoseItIs()
    {
        var world = await PlayAsync(ProviderFault.None);

        var points = factory.Collector.Points;
        foreach (var metric in new[] { AgentMetrics.Runs, AgentMetrics.Steps, AgentMetrics.StepDuration, AgentMetrics.ToolCalls, AgentMetrics.ModelCalls, AgentMetrics.ModelDuration, AgentMetrics.Tokens })
            Assert.Contains(points, point => point.Metric == metric && point.Value > 0);
        Assert.Contains(points, point => point.Metric == "gen_ai.client.token.usage");
        Assert.All(points, point => Assert.Empty(point.Attributes.Keys.Except(TelemetryMetricViews.Labels).Except(["otel.metric.overflow"])));
        var ids = new[] { world.OrgId, world.HouseId, world.StayId, world.FlowId }.Select(id => id.ToString()).Append(world.OwnerId).ToList();
        Assert.All(points, point => Assert.Empty(point.Attributes.Values.Intersect(ids)));
    }

    private async Task<StaySimulation> PlayAsync(ProviderFault fault)
    {
        var world = new StaySimulation(factory);
        await world.BeginAsync(fault);
        await world.AddGuestStayAsync();
        await world.PublishTemplateAsync(OneMoreNight.Key);
        await world.GuestWritesAsync(Message);
        await world.LiveAsync();
        await world.EndAsync();
        factory.Flush();
        return world;
    }

    private void NothingPersonalLeft(StaySimulation world)
    {
        string[] never =
        [
            StaySimulation.GuestFirstName, StaySimulation.GuestLastName, world.GuestEmail, "0001122", "Casa Limone", "Via di Prova", "Ermenegildo", "notte in più", world.OwnerId, "sk-test", "ai.example",
        ];
        var sent = factory.Collector.Everything;
        Assert.NotEmpty(sent);
        Assert.All(never, secret => Assert.DoesNotContain(secret, sent, StringComparison.OrdinalIgnoreCase));
        Assert.All(factory.Collector.Spans, span => Assert.Empty(span.Attributes.Keys.Except(TelemetryAttributes.OfSpans)));
    }
}
