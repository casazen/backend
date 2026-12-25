using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Models;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Agents.Services.Steps;
using Casazen.Infrastructure.Cleaning.Services;
using Casazen.Tests.Integration.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration.Agents;

public class AgentBuiltinsPostgresTests(AgentRoutineFactory factory) : AgentRoutineTestBase(factory)
{
    [PostgresFact]
    public async Task HostAutomation_SwitchedAmongTheFlows_IsTheSwitchOfItsOwnPage()
    {
        var workspace = await SeedAsync();
        using var host = Factory.CreateAuthenticatedClient(workspace.OwnerId);
        await BodyAsync(await host.PutAsJsonAsync("/api/host-automations/Balances", Settings(enabled: true, mode: "Prepare", days: 7)));

        var flow = await FlowAsync(host, AgentBuiltinKeys.Balances);
        Assert.Equal(("active", "ask", "Saldo delle prenotazioni", false), (Text(flow, "status"), Text(flow, "autonomy"), Text(flow, "name"), flow.GetProperty("usesAi").GetBoolean()));
        Assert.Equal("CasaZen", flow.GetProperty("createdBy").GetProperty("name").GetString());

        var paused = await BodyAsync(await host.PostAsync($"/api/agents/flows/{Text(flow, "id")}/pause", null));
        Assert.Equal("paused", Text(paused, "status"));
        var saved = await AutomationAsync(host, "Balances");
        Assert.Equal((false, "Prepare", 7), (saved.GetProperty("enabled").GetBoolean(), Text(saved, "mode"), saved.GetProperty("daysBefore").GetInt32()));

        await BodyAsync(await host.PutAsJsonAsync("/api/host-automations/Balances", Settings(enabled: true, mode: "Trial", days: 7)));
        Assert.Equal("testing", Text(await FlowAsync(host, AgentBuiltinKeys.Balances), "status"));
        Assert.False(await ReadAsync(workspace, db => db.AgentFlows.AnyAsync(row => row.BuiltinKey != null)));
    }

    [PostgresFact]
    public async Task Builtin_IsReadAndSwitchedButNeverChanged()
    {
        var workspace = await SeedAsync();
        using var host = Factory.CreateAuthenticatedClient(workspace.OwnerId);
        var id = Text(await FlowAsync(host, AgentBuiltinKeys.GuestDocuments), "id");

        await RefusedAsync(await host.PatchAsJsonAsync($"/api/agents/flows/{id}", new { name = "Mio" }), "agent_builtin_read_only");
        await RefusedAsync(await host.DeleteAsync($"/api/agents/flows/{id}"), "agent_builtin_read_only");
        await RefusedAsync(await host.PostAsync($"/api/agents/flows/{id}/duplicate", null), "agent_builtin_read_only");
        await RefusedAsync(await host.PostAsync($"/api/agents/flows/{id}/test", null), "agent_builtin_no_trial");
        await RefusedAsync(await host.PostAsJsonAsync("/api/agents/requests", new { text = "Fallo anche per le case nuove", flowId = id }), "agent_builtin_read_only");
        var detail = await BodyAsync(await host.GetAsync($"/api/agents/flows/{id}"));
        Assert.Equal("builtin", Text(Assert.Single(detail.GetProperty("steps").EnumerateArray()), "kind"));

        using var stranger = Factory.CreateAuthenticatedClient((await SeedAsync()).OwnerId);
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.GetAsync($"/api/agents/flows/{id}")).StatusCode);
    }

    [PostgresFact]
    public async Task Builtin_ForWhoCannotWrite_IsNotTheirs()
    {
        var workspace = await SeedAsync();
        await UsualCleanerAsync(workspace);
        var collaboratorId = await OrgTeamHttp.AddMemberAsync(Factory, workspace.OrgId, OrgRole.Collaborator, ["short-rent"]);
        using var collaborator = Factory.CreateAuthenticatedClient(collaboratorId);

        var flow = await FlowAsync(collaborator, AgentBuiltinKeys.UsualCleaning);
        Assert.False(flow.GetProperty("canEdit").GetBoolean());
        Assert.Equal(HttpStatusCode.Forbidden, (await collaborator.PostAsync($"/api/agents/flows/{Text(flow, "id")}/pause", null)).StatusCode);
        Assert.DoesNotContain(await FlowsAsync(workspace, collaboratorId), view => view.Flow.BuiltinKey == AgentBuiltinKeys.GuestDocuments);
    }

    [PostgresFact]
    public async Task UsualCleaning_TurnedOff_LeavesTheStaysToThePersonUntilItIsBackOn()
    {
        var workspace = await SeedAsync();
        await UsualCleanerAsync(workspace);
        using var host = Factory.CreateAuthenticatedClient(workspace.OwnerId);
        Assert.True(await IsDueAsync(workspace));
        var id = Text(await FlowAsync(host, AgentBuiltinKeys.UsualCleaning), "id");

        Assert.Equal("paused", Text(await BodyAsync(await host.PostAsync($"/api/agents/flows/{id}/pause", null)), "status"));
        Assert.False(await IsDueAsync(workspace));

        // The page that turns it on again is not there with the engine off: the job goes on as it always did.
        Factory.SwitchEngine(on: false);
        try
        {
            Assert.True(await IsDueAsync(workspace));
        }
        finally
        {
            Factory.SwitchEngine(on: true);
        }

        Assert.Equal("active", Text(await BodyAsync(await host.PostAsync($"/api/agents/flows/{id}/activate", null)), "status"));
        Assert.True(await IsDueAsync(workspace));
    }

    [PostgresFact]
    public async Task Step_UsualCleaning_AsksTheServiceThatDoesIt()
    {
        var workspace = await SeedAsync();

        var notConfigured = await StepAsync(workspace, AgentBuiltinKeys.UsualCleaning);
        Assert.Equal((AgentStepOutcome.Failed, "builtin.not_configured"), (notConfigured.Outcome, notConfigured.ReasonCode));
        var ofOwners = await StepAsync(workspace, AgentBuiltinKeys.OwnerDocuments);
        Assert.Equal(AgentReasons.ExecutorMissing, ofOwners.ReasonCode);
    }

    [PostgresFact]
    public async Task Step_OfAnAutomationTurnedOff_GoesToThePersonAndWritesNothing()
    {
        var workspace = await SeedAsync();

        var result = await StepAsync(workspace, AgentBuiltinKeys.GuestDocuments);

        Assert.Equal((AgentStepProgress.HandOver, AgentRoutineReasons.BuiltinOff), (result.Progress, result.ReasonCode));
        Assert.False(await ReadAsync(workspace, db => db.HostAutomationRuns.AnyAsync()));
    }

    [PostgresFact]
    public async Task Flow_WithAJobNobodyKnows_IsRefused()
    {
        var workspace = await SeedAsync();
        using var host = Factory.CreateAuthenticatedClient(workspace.OwnerId);

        var refused = await host.PostAsJsonAsync("/api/agents/flows", new
        {
            name = "Inventato",
            definition = new { schema = 2, goal = new { text = "Prova" }, steps = new[] { new { key = "lavoro", kind = "builtin", target = "nope.nothing" } } },
        });

        Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
        Assert.Contains("step.builtin_unknown", await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    private static object Settings(bool enabled, string mode, int days) =>
        new { enabled, mode, daysBefore = days, condition = "AllChecks", propertyIds = Array.Empty<Guid>(), ownerIds = Array.Empty<Guid>() };

    private static string Text(JsonElement json, string name) => json.GetProperty(name).GetString()!;

    private static async Task RefusedAsync(HttpResponseMessage response, string code) => Assert.Equal(code, Text(await BodyAsync(response, HttpStatusCode.Conflict), "code"));

    private static async Task<JsonElement> FlowAsync(HttpClient client, string key) =>
        (await BodyAsync(await client.GetAsync("/api/agents/flows"))).EnumerateArray().Single(flow => flow.GetProperty("builtin").GetString() == key);

    private static async Task<JsonElement> AutomationAsync(HttpClient client, string kind) =>
        (await BodyAsync(await client.GetAsync("/api/host-automations"))).EnumerateArray().Single(automation => Text(automation, "kind") == kind);

    private Task UsualCleanerAsync(Workspace workspace) => Factory.WithDbAsync(async db =>
    {
        db.PropertyCleaningSetups.Add(new PropertyCleaningSetup
        {
            OrgId = workspace.OrgId,
            PropertyId = workspace.Property.Id,
            CleanerKind = PropertyCleanerKind.Staff,
            StaffUserId = workspace.OwnerId,
            StartTime = new TimeOnly(11, 0),
            DurationMinutes = 90,
        });
        var stay = await db.Bookings.IgnoreQueryFilters().SingleAsync(booking => booking.Id == workspace.Booking.Id);
        (stay.CheckInDate, stay.CheckOutDate, stay.Status) = (TimeProvider.System.TodayInRome().AddDays(-2), TimeProvider.System.TodayInRome().AddDays(3), BookingStatus.Confirmed);
        await db.SaveChangesAsync();
    });

    private Task<bool> IsDueAsync(Workspace workspace) => InOrgAsync(workspace.OrgId, async services =>
        (await services.GetRequiredService<UsualCleaningPlanner>().DueAsync(CancellationToken.None)).Any(stay => stay.BookingId == workspace.Booking.Id));

    private Task<AgentStepResult> StepAsync(Workspace workspace, string key) => InOrgAsync(workspace.OrgId, services =>
    {
        var step = new AgentFlowStep { Key = "lavoro", Kind = AgentStepKind.Builtin, Target = key };
        var executor = services.GetServices<IAgentStepExecutor>().OfType<BuiltinStepExecutor>().Single();
        return executor.ExecuteAsync(
            new AgentStepContext(
                workspace.OrgId, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "Prova", Parse(ThenAsk) with { Steps = [step] }, step,
                new AgentSubject(AgentSubjectTypes.Booking, workspace.Booking.Id, workspace.Property.Id, workspace.Booking.Id), workspace.OwnerId, 1, "key",
                new AgentExecutionLimits(12, 1000, null, "EUR", AgentAutonomy.WithinLimits, [], null), new Dictionary<string, JsonElement>(), new AgentStepMemory(), null,
                DateTime.UtcNow, DateTime.UtcNow.AddHours(1), 1000, 1, DryRun: false),
            CancellationToken.None);
    });
}
