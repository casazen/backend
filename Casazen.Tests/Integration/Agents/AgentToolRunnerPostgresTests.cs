using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Entities.Enums;
using Casazen.Tests.Integration.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration.Agents;

public class AgentToolRunnerPostgresTests(AgentEngineFactory factory) : AgentEngineTestBase(factory)
{
    private static readonly string[] AllTools = ["test.look", "test.order", "test.flaky"];

    private static AgentExecutionLimits Limits(
        IReadOnlyList<Guid>? properties = null, IReadOnlyList<string>? tools = null, AgentAutonomy autonomy = AgentAutonomy.WithinLimits) => new(12, 60_000, 60, "EUR", autonomy, tools ?? AllTools, properties);

    private Task<AgentToolResult> RunAsync(Workspace workspace, string tool, object input, AgentExecutionLimits limits, string? key = null, bool dryRun = false, string? userId = null) =>
        InOrgAsync(workspace.OrgId, services => services.GetRequiredService<IAgentToolRunner>().RunAsync(
            tool, new AgentToolCall(workspace.OrgId, userId ?? workspace.OwnerId, null, key ?? Guid.NewGuid().ToString("N"), AgentJson.ToElement(input), dryRun), limits, CancellationToken.None));

    [PostgresFact]
    public async Task Refuses_WhatTheStepMayNotDo()
    {
        var workspace = await SeedAsync();
        var other = await SeedAsync();
        var second = await Factory.SeedPropertyAsync(workspace.OwnerId);
        var order = new { who = "Rossi", amount = 10 };

        Assert.Equal(AgentReasons.ToolNotAllowed, (await RunAsync(workspace, "test.order", order, Limits(tools: ["test.look"]))).ReasonCode);
        Assert.Equal(AgentReasons.ToolUnknown, (await RunAsync(workspace, "test.none", order, Limits(tools: ["test.none"]))).ReasonCode);
        Assert.Equal(AgentReasons.ToolInputInvalid, (await RunAsync(workspace, "test.order", new { who = "Rossi" }, Limits())).ReasonCode);
        Assert.Equal(AgentReasons.ToolInputInvalid, (await RunAsync(workspace, "test.order", new { who = "Rossi", amount = 10, extra = true }, Limits())).ReasonCode);
        Assert.Equal(AgentReasons.ToolOutOfScope, (await RunAsync(workspace, "test.order", new { who = "Rossi", amount = 10, propertyId = other.Property.Id }, Limits())).ReasonCode);
        Assert.Equal(AgentReasons.ToolOutOfScope, (await RunAsync(workspace, "test.order", new { who = "Rossi", amount = 10, propertyId = second.Id }, Limits([workspace.Property.Id]))).ReasonCode);
        Assert.Equal(AgentReasons.ToolForbidden, (await RunAsync(workspace, "test.order", order, Limits(), userId: other.OwnerId)).ReasonCode);
        Assert.Equal(0, Factory.Probe.OrdersOf(workspace.OrgId));
    }

    [PostgresFact]
    public async Task Refuses_ThePersonWithoutThePermissionOfTheTool()
    {
        var workspace = await SeedAsync();
        var accountant = await OrgTeamHttp.AddMemberAsync(Factory, workspace.OrgId, OrgRole.Accountant, ["short-rent"]);

        var result = await RunAsync(workspace, "test.order", new { who = "Rossi", amount = 10 }, Limits(), userId: accountant);

        Assert.Equal((AgentStepOutcome.Rejected, AgentReasons.ToolForbidden), (result.Outcome, result.ReasonCode));
    }

    [PostgresFact]
    public async Task Refuses_WithoutTheAiModule()
    {
        var workspace = await SeedAsync();
        await Factory.WithDbAsync(async db =>
        {
            var org = await db.Orgs.IgnoreQueryFilters().SingleAsync(o => o.Id == workspace.OrgId);
            org.PlanTier = PlanTier.Starter;
            org.CommercialPaidAddonsJson = "[]";
            await db.SaveChangesAsync();
        });

        Assert.Equal(AgentReasons.ToolModuleMissing, (await RunAsync(workspace, "test.look", new { }, Limits())).ReasonCode);
    }

    [PostgresFact]
    public async Task SameKey_DoesItOnceAndGivesTheSameAnswer()
    {
        var workspace = await SeedAsync();
        var order = new { who = "Rossi", amount = 10 };

        var first = await RunAsync(workspace, "test.order", order, Limits(), "chiave");
        var again = await RunAsync(workspace, "test.order", order, Limits(), "chiave");
        var changed = await RunAsync(workspace, "test.order", new { who = "Bianchi", amount = 10 }, Limits(), "chiave");

        Assert.Equal(AgentStepOutcome.Ok, first.Outcome);
        Assert.Equal((first.Outcome, first.ReasonCode, first.Output!.Value.GetRawText()), (again.Outcome, again.ReasonCode, again.Output!.Value.GetRawText()));
        Assert.Equal(AgentReasons.ToolKeyReused, changed.ReasonCode);
        Assert.Equal(1, Factory.Probe.OrdersOf(workspace.OrgId));
    }

    [PostgresFact]
    public async Task SameKey_FromTwoPlacesAtOnce_DoesItOnce()
    {
        var workspace = await SeedAsync();

        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => RunAsync(workspace, "test.order", new { who = "Rossi", amount = 10 }, Limits(), "insieme")));

        Assert.Equal(1, Factory.Probe.OrdersOf(workspace.OrgId));
        Assert.All(results, result => Assert.True(result.Outcome == AgentStepOutcome.Ok || result.ReasonCode == AgentReasons.ToolBusy, result.ReasonCode));
    }

    [PostgresFact]
    public async Task OutsideARun_NobodyCanSayItWasApproved()
    {
        var workspace = await SeedAsync();

        var result = await RunAsync(workspace, "test.order", new { who = "Rossi", amount = 90 }, Limits());

        Assert.Equal((AgentStepOutcome.NeedsConfirmation, AgentReasons.ToolAmountOverLimit), (result.Outcome, result.ReasonCode));
        Assert.Equal(["90 €", "60 €"], new[] { "amount", "limit" }.Select(fact => result.Confirmation!.Facts[fact].Replace('\u00a0', ' ')));
        Assert.Equal(0, Factory.Probe.OrdersOf(workspace.OrgId));
    }

    [PostgresFact]
    public async Task DryRun_SaysWhatItWouldDo()
    {
        var workspace = await SeedAsync();

        Assert.Equal(AgentStepOutcome.Ok, (await RunAsync(workspace, "test.order", new { who = "Rossi", amount = 10 }, Limits(), dryRun: true)).Outcome);
        Assert.Equal(AgentStepOutcome.NeedsConfirmation, (await RunAsync(workspace, "test.order", new { who = "Rossi", amount = 90 }, Limits(), dryRun: true)).Outcome);
        Assert.Equal(AgentStepOutcome.Ok, (await RunAsync(workspace, "test.order", new { who = "Rossi", amount = 10 }, Limits(autonomy: AgentAutonomy.TestOnly))).Outcome);
        Assert.Equal(0, Factory.Probe.OrdersOf(workspace.OrgId));
        await Factory.WithDbAsync(async db => Assert.False(await db.AgentToolExecutions.IgnoreQueryFilters().AnyAsync(e => e.OrgId == workspace.OrgId)));
    }
}
