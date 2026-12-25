using System.Collections.Concurrent;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Features;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Tests.Fixtures;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Casazen.Tests.Unit;

namespace Casazen.Tests.Integration.Agents;

/// <summary>The real pipeline with the engine on, a model that answers what the test wrote, and three tools whose effects are counted.</summary>
public class AgentEngineFactory : CasazenWebApplicationFactory
{
    public FakeTimeProvider Clock { get; } = new(DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds()));

    public FakeAgentModel Model { get; } = new();

    public AgentProbe Probe { get; } = new();

    internal Consumption.AiMeter Meter { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"Features:{FeatureFlags.AgentEngine}"] = "true",
        }));
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(Clock);
            services.RemoveAll<IAgentModel>();
            services.AddSingleton<IAgentModel>(Model);
            services.AddSingleton(Probe);
            services.AddAgentTool<LookTool>();
            services.AddAgentTool<OrderTool>();
            services.AddAgentTool<FlakyTool>();
            services.AddAgentGoalCheck<ReadyCheck>();
        });
        Meter.Place(builder);
    }
}

public sealed class FakeAgentModel : IAgentModel
{
    private readonly ConcurrentDictionary<Guid, ConcurrentQueue<AgentModelReply>> _replies = new();

    public ConcurrentQueue<AgentModelRequest> Requests { get; } = new();

    public void WillCall(Guid orgId, string tool, object input, int tokens = 100) =>
        Add(orgId, new AgentModelReply(AgentModelReplyKind.ToolCall, null, tool, $"call_{Guid.NewGuid():N}", AgentJson.ToElement(input), tokens, 0, true));

    public void WillFinish(Guid orgId, string status = "done", string reason = "", string summary = "Fatto", object? output = null, int tokens = 100) =>
        Add(orgId, new AgentModelReply(AgentModelReplyKind.Structured, null, null, null, AgentJson.ToElement(new { status, reason, summary, output = output ?? new { } }), tokens, 0, true));

    public void WillAnswer(Guid orgId, AgentModelReplyKind kind, string? text = null, bool configured = true) => Add(orgId, new AgentModelReply(kind, text, null, null, null, 0, 0, configured));

    public Task<AgentModelReply> DecideAsync(AgentModelRequest request, CancellationToken ct)
    {
        ScriptedAgentModel.RequireKnownPurpose(request);
        Requests.Enqueue(request);
        return Task.FromResult(
            _replies.TryGetValue(request.OrgId, out var queue) && queue.TryDequeue(out var reply)
                ? reply
                : throw new InvalidOperationException("The test wrote no more answers for the model."));
    }

    private void Add(Guid orgId, AgentModelReply reply) => _replies.GetOrAdd(orgId, _ => new()).Enqueue(reply);
}

public sealed class AgentProbe
{
    public ConcurrentQueue<AgentToolCall> Looks { get; } = new();

    public ConcurrentQueue<AgentToolCall> Orders { get; } = new();

    public ConcurrentQueue<AgentToolCall> FlakyCalls { get; } = new();

    // How many times the flaky service of an organization still fails.
    public ConcurrentDictionary<Guid, int> Failures { get; } = new();

    // The same for the orders: here the code itself breaks, and nobody tries again without a person.
    public ConcurrentDictionary<Guid, int> BrokenOrders { get; } = new();

    public ConcurrentDictionary<Guid, bool?> Ready { get; } = new();

    // What the look of an organization finds, when it is not free.
    public ConcurrentDictionary<Guid, bool> Taken { get; } = new();

    public int OrdersOf(Guid orgId) => Orders.Count(call => call.OrgId == orgId);
}

public sealed class LookTool(AgentProbe probe) : IAgentTool
{
    public AgentToolDescriptor Descriptor { get; } = new(
        "test.look", 1, AgentToolEffect.Read, "property.read", null, """{"type":"object","properties":{"day":{"type":"string"}},"additionalProperties":false}""",
        AgentConfirmation.Never, "Looks at the case.");

    public Task<AgentToolResult> ExecuteAsync(AgentToolCall call, CancellationToken ct)
    {
        probe.Looks.Enqueue(call);
        return Task.FromResult(new AgentToolResult(AgentStepOutcome.Ok, "step.done", AgentJson.ToElement(new { free = !probe.Taken.GetValueOrDefault(call.OrgId) })));
    }
}

public sealed class OrderTool(AgentProbe probe) : IAgentTool
{
    public AgentToolDescriptor Descriptor { get; } = new(
        "test.order", 1, AgentToolEffect.ExternalSend, "property.write", null,
        """{"type":"object","properties":{"who":{"type":"string"},"amount":{"type":"number"},"propertyId":{"type":"string"}},"required":["who","amount"],"additionalProperties":false}""",
        AgentConfirmation.OverLimit, "Orders a job.");

    public Task<AgentToolResult> ExecuteAsync(AgentToolCall call, CancellationToken ct)
    {
        var who = call.Input.GetProperty("who").GetString()!;
        var amount = call.Input.GetProperty("amount").GetDecimal();
        var request = new AgentConfirmationRequest("test.order", amount, "EUR", new Dictionary<string, string> { ["who"] = who }, null);
        if (call.DryRun)
            return Task.FromResult(new AgentToolResult(AgentStepOutcome.Ok, "step.done", null, request));

        if (probe.BrokenOrders.AddOrUpdate(call.OrgId, -1, (_, left) => left - 1) >= 0)
            throw new InvalidOperationException("The order could not be written.");

        probe.Orders.Enqueue(call);
        return Task.FromResult(new AgentToolResult(AgentStepOutcome.Ok, "step.done", AgentJson.ToElement(new { order = "A1" }), request));
    }
}

public sealed class FlakyTool(AgentProbe probe) : IAgentTool
{
    public AgentToolDescriptor Descriptor { get; } = new(
        "test.flaky", 1, AgentToolEffect.ReversibleWrite, "property.write", null, """{"type":"object"}""", AgentConfirmation.Never, "A service that does not always answer.");

    public Task<AgentToolResult> ExecuteAsync(AgentToolCall call, CancellationToken ct)
    {
        if (call.DryRun)
            return Task.FromResult(new AgentToolResult(AgentStepOutcome.Ok, "step.done"));

        probe.FlakyCalls.Enqueue(call);
        if (probe.Failures.AddOrUpdate(call.OrgId, -1, (_, left) => left - 1) >= 0)
            throw new HttpRequestException("The service does not answer.");
        return Task.FromResult(new AgentToolResult(AgentStepOutcome.Ok, "step.done"));
    }
}

public sealed class ReadyCheck(AgentProbe probe) : IAgentGoalCheck
{
    public string Code => "test.ready";

    public Task<AgentCheckResult> EvaluateAsync(AgentCheckContext context, CancellationToken ct) =>
        Task.FromResult(probe.Ready.GetValueOrDefault(context.Subject.Id, null) switch
        {
            true => AgentCheckResult.Yes(),
            false => AgentCheckResult.No(AgentReasons.CheckFailed),
            null => AgentCheckResult.NotYet(AgentReasons.CheckPending),
        });
}
