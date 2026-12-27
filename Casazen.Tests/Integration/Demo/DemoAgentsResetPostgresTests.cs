using System.Globalization;
using System.Text.Json;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Demo;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.GuestPortal.Contracts;
using Casazen.Core.Services;
using Casazen.Infrastructure.Agents;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Email;
using Casazen.Infrastructure.Email.Templates;
using Casazen.Infrastructure.GuestPortal;
using Casazen.Tests.Integration.Agents;
using Casazen.Tests.Integration.Agents.Automation;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;
using Xunit;

namespace Casazen.Tests.Integration.Demo;

/// <summary>The app with every piece of the engine the demo shows.</summary>
public sealed class DemoAgentsFactory : AgentEngineFactory
{
    public WebhookReceiver Receiver { get; } = new();

    public Mock<IEmailQueue> Emails { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
            new[]
                {
                    FeatureFlags.AgentScripts, FeatureFlags.AgentWebhooks, FeatureFlags.AgentMemory, FeatureFlags.AutomationSuggestions, FeatureFlags.AgentBrowser,
                    FeatureFlags.AgentImprovement, FeatureFlags.AgentDistillation, FeatureFlags.AgentMcp, FeatureFlags.AgentBuilderSkill, FeatureFlags.GuestPortal, FeatureFlags.Routines,
                }
                .Select(flag => new KeyValuePair<string, string?>($"Features:{flag}", "true"))));
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IAgentWebhookSender>();
            services.AddSingleton<IAgentWebhookSender>(Receiver);
            Emails.Setup(queue => queue.Enqueue(It.IsAny<string?>(), It.IsAny<EmailContent>(), It.IsAny<string>())).Returns(true);
            services.RemoveAll<IEmailQueue>();
            services.AddSingleton(Emails.Object);
        });
    }
}

public sealed class DemoAgentsResetPostgresTests(DemoAgentsFactory factory) : AgentEngineTestBase(factory), IClassFixture<DemoAgentsFactory>
{
    [Fact]
    public async Task Reset_WithTheEngineOn_ShowsEveryScenarioOfTheAgents()
    {
        var workspace = await SeedAsync();
        await ResetAsync(workspace);

        var flows = await InOrgAsync(workspace.OrgId, services => services.GetRequiredService<IAgentFlowService>().ListAsync(workspace.OrgId, workspace.OwnerId, new AgentFlowFilter(), default));

        var routine = Assert.Single(flows, view => view.Definition.IsOnlyRoutine() && view.Flow.Name == RoutineName);
        Assert.Equal(AgentFlowStatus.Active, routine.Flow.Status);
        Assert.Equal(DemoShowcaseCatalog.Routines.Count, flows.Count(view => view.Flow.RoutineId is not null));

        var cleaning = Assert.Single(flows, view => view.Flow.Name == DemoShowcaseCatalog.AgentCleaningFlow.Name);
        Assert.Equal(AgentFlowStatus.Paused, cleaning.Flow.Status);
        Assert.Equal(AgentAutonomy.Ask, cleaning.Flow.Autonomy);
        Assert.Contains(cleaning.Definition.Steps, step => step.Kind == AgentStepKind.Agent);
        Assert.Contains(cleaning.Definition.Steps, step => step.Kind == AgentStepKind.Check);

        var payment = Assert.Single(flows, view => view.Flow.Name == DemoShowcaseCatalog.AgentPayFlow.Name);
        Assert.Equal(AgentFlowStatus.Paused, payment.Flow.Status);
        Assert.False(payment.Definition.UsesAi());

        var arrivals = Assert.Single(flows, view => view.Flow.Name == DemoShowcaseCatalog.AgentArrivalsFlow.Name);
        Assert.Equal(AgentFlowStatus.Active, arrivals.Flow.Status);
        Assert.Equal((DemoShowcaseCatalog.AgentArrivalsFlow.ActiveVersion, DemoShowcaseCatalog.AgentArrivalsFlow.Versions.Count), (arrivals.Flow.ActiveVersion, arrivals.Flow.LastVersion));
        Assert.Contains(arrivals.Definition.Steps, step => step.Kind == AgentStepKind.Script);
        Assert.Contains(arrivals.Definition.Steps, step => step.Kind == AgentStepKind.Webhook);

        var target = Assert.Single(await InOrgAsync(workspace.OrgId, services => services.GetRequiredService<IAgentWebhookTargets>().ListAsync(workspace.OrgId, default)));
        Assert.Equal(AgentWebhookTargetStatus.Confirmed, target.Status);
        Assert.False(target.IncludesGuests);

        var notices = await InOrgAsync(workspace.OrgId, services => services.GetRequiredService<IAgentNotices>().ListAsync(workspace.OrgId, workspace.OwnerId, default));
        Assert.Equal([AgentFlowNoticeStatus.Available, AgentFlowNoticeStatus.Applied], notices.Select(notice => notice.Notice.Status));
        Assert.All(notices, notice => Assert.Equal(arrivals.Flow.Id, notice.Flow.Id));

        var memories = await InOrgAsync(workspace.OrgId, services => services.GetRequiredService<IAgentMemory>().ListAsync(workspace.OrgId, workspace.OwnerId, new AgentMemoryFilter(), default));
        Assert.Equal([AgentMemoryStatus.Proposed, AgentMemoryStatus.Active, AgentMemoryStatus.Active], memories.Select(memory => memory.Status).Order());
        var solved = Assert.Single(memories, memory => memory.Scope == AgentMemoryScope.Solutions);
        var told = AgentLearningTexts.Memory(solved.Value, solved.Subject?.Label, CultureInfo.GetCultureInfo("it"));
        Assert.Contains(DemoShowcaseCatalog.AgentImprovedFlow.Name, told, StringComparison.Ordinal);
        Assert.Contains(DemoShowcaseCatalog.AgentSolvedError.What.It, told, StringComparison.Ordinal);

        var learned = Assert.Single(await InOrgAsync(workspace.OrgId, services => services.GetRequiredService<IAgentBuilderMemory>().ListAsync(workspace.OrgId, workspace.OwnerId, new AgentMemoryFilter(), default)));
        Assert.Contains(DemoShowcaseCatalog.AgentBuilderAnswer.Answer, AgentLearningTexts.Memory(learned.Value, null, CultureInfo.GetCultureInfo("it")), StringComparison.Ordinal);

        var suggestion = Assert.Single(await InOrgAsync(workspace.OrgId, services => services.GetRequiredService<IAutomationSuggestions>().ListAsync(workspace.OrgId, workspace.OwnerId, default)));
        Assert.Equal(DemoShowcaseCatalog.AgentSuggestion.Pattern.ActionCode, suggestion.Pattern.ActionCode);

        await Factory.WithDbAsync(async db =>
        {
            var site = await db.PortalConnections.IgnoreQueryFilters().SingleAsync(connection => connection.OrgId == workspace.OrgId);
            Assert.Null(site.SecretCipher);
            Assert.Null(site.SessionCipher);
            Assert.Contains("TEST", site.Label, StringComparison.Ordinal);
        });

        var outside = await InOrgAsync(workspace.OrgId, services => services.GetRequiredService<IAgentOutsideAccess>().GetAsync(workspace.OrgId, workspace.OwnerId, default));
        Assert.Equal((DemoShowcaseCatalog.AgentOutsideAccess.Allowed, true), (outside.Allowed, outside.CanManage));
    }

    [Fact]
    public async Task StayOffer_CanBeAcceptedAtItsPriceAndWasNotSentToAnyone()
    {
        var workspace = await SeedAsync();
        await ResetAsync(workspace);
        var stay = await StayOfTheOfferAsync(workspace.OrgId);

        var offer = await LatestOfferAsync(workspace.OrgId, stay.Id);

        Assert.NotNull(offer);
        Assert.Equal(GuestStayOfferState.Open, offer.State);
        Assert.Equal(DateOnly.FromDateTime(stay.CheckOutDate).AddDays(DemoShowcaseCatalog.AgentStayOffer.DepartureDays), offer.Terms.Departure);
        Assert.True(offer.Terms.NewTotal > offer.Terms.PreviousTotal);
        Assert.Equal(stay.TotalPrice, offer.Terms.PreviousTotal);
        await Factory.WithDbAsync(async db => Assert.False(await db.OutboxEvents.IgnoreQueryFilters().AnyAsync(
            row => row.OrgId == workspace.OrgId && row.EventType == DomainEventType.GuestStayOfferMade && row.DispatchedAt == null)));
        ((DemoAgentsFactory)Factory).Emails.Verify(queue => queue.Enqueue(It.IsAny<string?>(), It.IsAny<EmailContent>(), EmailTemplates.Names.GuestStayOffer), Times.Never);

        var answer = await InOrgAsync(workspace.OrgId, async services =>
        {
            var booking = await services.GetRequiredService<AppDbContext>().Bookings.SingleAsync(row => row.Id == stay.Id);
            return await services.GetRequiredService<IGuestStayOffers>().AcceptAsync(booking, offer.Id, default);
        });

        Assert.Contains(answer.State, new[] { GuestStayOfferState.Accepted, GuestStayOfferState.WaitsForHost });
    }

    [Fact]
    public async Task AnsweredGuest_ShowsWhichAgentWroteAndItsRunWaitsForTheGuest()
    {
        var workspace = await SeedAsync();
        await ResetAsync(workspace);
        var stay = await StayOfTheOfferAsync(workspace.OrgId);
        var offer = await LatestOfferAsync(workspace.OrgId, stay.Id);

        var thread = await GetAsync(workspace, $"/api/messages/threads/direct:{stay.Id}");

        var messages = thread.GetProperty("messages").EnumerateArray().ToList();
        Assert.Equal(2, messages.Count);
        Assert.Equal(DemoShowcaseCatalog.AgentAnsweredGuest.Asked, messages[0].GetProperty("text").GetString());
        Assert.Equal(JsonValueKind.Null, messages[0].GetProperty("agent").ValueKind);
        var agent = messages[1].GetProperty("agent");
        var run = await FindRunAsync(agent.GetProperty("runId").GetGuid());
        var flow = Assert.Single(
            await InOrgAsync(workspace.OrgId, services => services.GetRequiredService<IAgentFlowService>().ListAsync(workspace.OrgId, workspace.OwnerId, new AgentFlowFilter(), default)),
            view => view.Flow.Id == run.FlowId);
        Assert.Equal(flow.Definition.Find(OneMoreNight.OfferStep)!.AgentName, agent.GetProperty("name").GetString());
        Assert.Equal((DemoShowcaseCatalog.AgentAnsweredGuest.Flow.Name, AgentFlowStatus.Paused), (flow.Flow.Name, flow.Flow.Status));
        Assert.Equal((AgentRunStatus.Waiting, stay.Id, offer!.Terms.ExpiresAt), (run.Status, run.BookingId!.Value, run.Deadline));
        Assert.Equal(messages[1].GetProperty("text").GetString(), GuestStayTexts.Offer(offer, "Europe/Rome", CultureInfo.GetCultureInfo("it-IT")));
        Assert.Equal(
            [OneMoreNight.ReadStep, OneMoreNight.OfferStep, OneMoreNight.ToldStep, OneMoreNight.AnswerStep],
            (await StepsAsync(run.Id)).OrderBy(step => step.Number).Select(step => step.StepKey));
    }

    [Fact]
    public async Task FlowTodo_SaysTheNameOfItsFlow_WhichRestsWithItsRoutine()
    {
        var workspace = await SeedAsync();
        await ResetAsync(workspace);
        var template = DemoShowcaseCatalog.AgentFlowTodo;
        var name = DemoShowcaseCatalog.Routines.Single(routine => routine.Key == template.RoutineKey).Name;

        var todos = (await GetAsync(workspace, "/api/me/activities")).EnumerateArray().ToList();

        var todo = Assert.Single(todos, item => item.GetProperty("flowName").ValueKind == JsonValueKind.String);
        Assert.Equal(name, todo.GetProperty("flowName").GetString());
        Assert.Equal(nameof(ActivityType.RoutineTask), todo.GetProperty("activityType").GetString());
        var flow = Assert.Single(
            await InOrgAsync(workspace.OrgId, services => services.GetRequiredService<IAgentFlowService>().ListAsync(workspace.OrgId, workspace.OwnerId, new AgentFlowFilter(), default)),
            view => view.Flow.Name == name);
        Assert.Equal(AgentFlowStatus.Paused, flow.Flow.Status);
        Assert.Equal([AgentStepKind.Routine, AgentStepKind.Confirm], flow.Definition.Steps.Select(step => step.Kind));
        var run = Assert.Single(await RunsOfAsync(workspace.OrgId), run => run.FlowId == flow.Flow.Id);
        Assert.Equal(AgentRunStatus.Done, run.Status);
        await Factory.WithDbAsync(async db =>
        {
            var routine = await db.Routines.IgnoreQueryFilters().SingleAsync(row => row.OrgId == workspace.OrgId && row.Name == name);
            Assert.Equal((false, (Guid?)flow.Flow.Id), (routine.Active, routine.AgentFlowId));
        });
    }

    [Fact]
    public async Task StayOffer_AfterANo_IsNewAtTheNextReset()
    {
        var workspace = await SeedAsync();
        await ResetAsync(workspace);
        var stay = await StayOfTheOfferAsync(workspace.OrgId);
        var offer = await LatestOfferAsync(workspace.OrgId, stay.Id);
        await InOrgAsync(workspace.OrgId, async services =>
        {
            await services.GetRequiredService<IGuestStayOffers>().DeclineAsync(workspace.OrgId, stay.Id, offer!.Id, default);
            return true;
        });

        await ResetAsync(workspace);

        await Factory.WithDbAsync(async db => Assert.Equal(1, await db.OutboxEvents.IgnoreQueryFilters().CountAsync(
            row => row.OrgId == workspace.OrgId && (row.EventType == DomainEventType.GuestStayOfferMade || row.EventType == DomainEventType.GuestStayOfferClosed))));
        var again = await LatestOfferAsync(workspace.OrgId, (await StayOfTheOfferAsync(workspace.OrgId)).Id);
        Assert.Equal(GuestStayOfferState.Open, again!.State);
    }

    [Fact]
    public async Task Improvement_IsShownWithItsNumbersAndTheYesMakesANewVersion()
    {
        var workspace = await SeedAsync();
        await ResetAsync(workspace);
        var template = DemoShowcaseCatalog.AgentImprovement;

        var shown = Assert.Single(await InOrgAsync(workspace.OrgId, services => services.GetRequiredService<IAgentImprovements>().ListAsync(workspace.OrgId, workspace.OwnerId, default)), one => one.Results.Saving is null);

        Assert.Equal(DemoShowcaseCatalog.AgentImprovedFlow.Name, shown.FlowName);
        Assert.True(shown.CanDecide);
        Assert.Equal((template.Hits, template.Total, template.Code), (shown.Results.Hits, shown.Results.Total, shown.Results.Code));
        Assert.Equal(template.Cases.Count, shown.Cases.Count);
        Assert.All(shown.Cases, row => Assert.False(string.IsNullOrWhiteSpace(row.Label?.Name)));
        Assert.Equal(template.Task, shown.After.Find(template.StepKey)!.Message);

        var version = await InOrgAsync(workspace.OrgId, services => services.GetRequiredService<IAgentImprovements>().AcceptAsync(workspace.OrgId, workspace.OwnerId, shown.Candidate.Id, default));

        var flow = (await InOrgAsync(workspace.OrgId, services => services.GetRequiredService<IAgentFlowService>().ListAsync(workspace.OrgId, workspace.OwnerId, new AgentFlowFilter(), default)))
            .Single(view => view.Flow.Name == DemoShowcaseCatalog.AgentImprovedFlow.Name);
        Assert.Equal((version, AgentFlowStatus.Active), (flow.Flow.ActiveVersion, flow.Flow.Status));
        Assert.Equal(template.Task, flow.Definition.Find(template.StepKey)!.Message);
    }

    [Fact]
    public async Task LighterWork_IsShownWithItsTokensAndTheYesKeepsTheTask()
    {
        var workspace = await SeedAsync();
        await ResetAsync(workspace);
        var template = DemoShowcaseCatalog.AgentLighterWork;

        var shown = Assert.Single(
            await InOrgAsync(workspace.OrgId, services => services.GetRequiredService<IAgentImprovements>().ListAsync(workspace.OrgId, workspace.OwnerId, default)), one => one.Results.Saving is not null);
        Assert.Equal((template.Flow.Name, template.TokensBefore, template.TokensAfter), (shown.FlowName, shown.Results.Saving!.Before, shown.Results.Saving.After));

        await InOrgAsync(workspace.OrgId, services => services.GetRequiredService<IAgentImprovements>().AcceptAsync(workspace.OrgId, workspace.OwnerId, shown.Candidate.Id, default));

        var flow = (await InOrgAsync(workspace.OrgId, services => services.GetRequiredService<IAgentFlowService>().ListAsync(workspace.OrgId, workspace.OwnerId, new AgentFlowFilter(), default)))
            .Single(view => view.Flow.Name == template.Flow.Name);
        var step = flow.Definition.Find(template.StepKey)!;
        Assert.Equal((template.Flow.Definition.Find(template.StepKey)!.Message, template.Readings.Count), (step.Message, step.Way!.Moves.Count));
    }

    [Fact]
    public async Task Reset_WhenTheHostAllowedOutsideAssistants_LeavesTheChoice()
    {
        var workspace = await SeedAsync();
        await InOrgAsync(workspace.OrgId, services => services.GetRequiredService<IAgentOutsideAccess>().SaveAsync(workspace.OrgId, workspace.OwnerId, allowed: true, default));

        await ResetAsync(workspace);

        Assert.True(await InOrgAsync(workspace.OrgId, services => services.GetRequiredService<IAgentOutsideAccess>().IsAllowedAsync(workspace.OrgId, default)));
    }

    [Fact]
    public async Task NewVersion_WhenThePersonTurnsItOn_IsAcceptedAndItsNoticeIsOver()
    {
        var workspace = await SeedAsync();
        await ResetAsync(workspace);
        var offer = DemoShowcaseCatalog.AgentUpdateNotices.Single(notice => notice.Status == AgentFlowNoticeStatus.Available);

        var left = await InOrgAsync(workspace.OrgId, async services =>
        {
            var flows = services.GetRequiredService<IAgentFlowService>();
            var arrivals = (await flows.ListAsync(workspace.OrgId, workspace.OwnerId, new AgentFlowFilter(), default)).Single(view => view.Flow.Name == DemoShowcaseCatalog.AgentArrivalsFlow.Name);
            var restored = await flows.RestoreAsync(workspace.OrgId, workspace.OwnerId, arrivals.Flow.Id, offer.ToVersion, default);
            Assert.Equal((offer.ToVersion, AgentFlowStatus.Active), (restored.Flow.ActiveVersion, restored.Flow.Status));
            return await services.GetRequiredService<IAgentNotices>().ListAsync(workspace.OrgId, workspace.OwnerId, default);
        });

        Assert.Equal(AgentFlowNoticeStatus.Applied, Assert.Single(left).Notice.Status);
    }

    [Fact]
    public async Task WaitingRun_AfterTheYes_EndsAndNothingLeavesCasaZen()
    {
        var workspace = await SeedAsync();
        await ResetAsync(workspace);
        var run = Assert.Single(await RunsOfAsync(workspace.OrgId), run => run.Status == AgentRunStatus.WaitingPerson);
        await Factory.WithDbAsync(async db =>
        {
            var question = await db.ApprovalQueueItems.IgnoreQueryFilters().SingleAsync(item => item.OrgId == workspace.OrgId && item.ItemType == ApprovalItemTypes.AgentAction);
            Assert.Contains("Villa del Lago (demo)", question.ContentText, StringComparison.Ordinal);
        });

        Assert.Equal(AgentAnswerResult.Answered, await AnswerAsync(workspace, run.Id, AgentAnswerOptions.Approve));
        run = await RunAsync(workspace, run.Id);

        Assert.Equal(AgentRunStatus.Done, run.Status);
        Assert.Contains(await StepsAsync(run.Id), step => step is { Kind: AgentStepKind.Webhook, ReasonCode: AgentWebhookReasons.Simulated });
        Assert.Empty(((DemoAgentsFactory)Factory).Receiver.MessagesTo(new Uri(DemoShowcaseCatalog.AgentArrivalsFlow.WebhookAddress).Host));
    }

    [Fact]
    public async Task Reset_Again_ReplacesTheDemoAndKeepsWhatIsOfTheHost()
    {
        var workspace = await SeedAsync();
        var own = await ActiveFlowAsync(workspace, OneConfirm, name: "Il mio flusso");
        var ownRun = await StartAsync(workspace, own);
        await RunAsync(workspace, ownRun);
        await InOrgAsync(workspace.OrgId, services => services.GetRequiredService<IAgentMemory>().RememberAsync(
            workspace.OrgId, workspace.OwnerId, new AgentMemoryDraft(AgentMemoryScope.Organization, null, null, "La biancheria si ritira il lunedì"), default));

        await ResetAsync(workspace);
        var first = await RowsAsync(workspace.OrgId);
        await ResetAsync(workspace);
        var second = await RowsAsync(workspace.OrgId);

        Assert.Equal(first.Count, second.Count);
        Assert.Contains(own, second);
        Assert.Contains(ownRun, second);
        // The flow, the run, the memory and the question of the host: nothing of the first demo is left.
        Assert.Equal(4, first.Intersect(second).Count());
        Assert.Equal(AgentRunStatus.WaitingPerson, (await FindRunAsync(ownRun)).Status);
    }

    [Fact]
    public async Task Reset_WithTheEngineOff_AddsNothingOfTheAgentsAndStillCleansUp()
    {
        var workspace = await SeedAsync();
        await ResetAsync(workspace);
        var configuration = Factory.Services.GetRequiredService<IConfiguration>();
        configuration[$"Features:{FeatureFlags.AgentEngine}"] = "false";
        try
        {
            await ResetAsync(workspace);
        }
        finally
        {
            configuration[$"Features:{FeatureFlags.AgentEngine}"] = "true";
        }

        Assert.Empty(await RowsAsync(workspace.OrgId));
        await Factory.WithDbAsync(async db => Assert.False(await db.AgentWebhookTargets.IgnoreQueryFilters().AnyAsync(target => target.OrgId == workspace.OrgId)));
    }

    private async Task<JsonElement> GetAsync(Workspace workspace, string path)
    {
        using var client = Factory.CreateAuthenticatedClient(workspace.OwnerId, "PropertyOwner,PropertyManager");
        return await ReadAsync(await client.GetAsync(path));
    }

    private static string RoutineName => DemoShowcaseCatalog.Routines.Single(routine => routine.Key == DemoShowcaseCatalog.AgentRoutineFlow.RoutineKey).Name;

    private Task<Booking> StayOfTheOfferAsync(Guid orgId) => InOrgAsync(orgId, async services =>
    {
        var db = services.GetRequiredService<AppDbContext>();
        var id = await db.TestDataMarkers.Where(marker => marker.OrgId == orgId && marker.EntityType == TestDataEntities.Booking && marker.TemplateKey == DemoShowcaseCatalog.AgentStayOffer.BookingKey)
            .Select(marker => marker.EntityId).SingleAsync();
        return await db.Bookings.AsNoTracking().SingleAsync(booking => booking.Id == id);
    });

    private Task<GuestStayOffer?> LatestOfferAsync(Guid orgId, Guid bookingId) =>
        InOrgAsync(orgId, services => services.GetRequiredService<IGuestStayOffers>().LatestAsync(orgId, bookingId, default));

    private async Task ResetAsync(Workspace workspace)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        var demo = scope.ServiceProvider.GetRequiredService<IDemoEnvironmentService>();
        await demo.SetEnabledAsync(true, workspace.OwnerId);
        await demo.ResetAsync(workspace.OrgId, DemoShowcaseCatalog.ResetConfirmation, removeUnpublished: false, workspace.OwnerId);
    }

    private async Task<HashSet<Guid>> RowsAsync(Guid orgId)
    {
        var rows = new HashSet<Guid>();
        await Factory.WithDbAsync(async db =>
        {
            rows.UnionWith(await db.AgentFlows.IgnoreQueryFilters().Where(row => row.OrgId == orgId).Select(row => row.Id).ToListAsync());
            rows.UnionWith(await db.AgentRuns.IgnoreQueryFilters().Where(row => row.OrgId == orgId).Select(row => row.Id).ToListAsync());
            rows.UnionWith(await db.AgentMemories.IgnoreQueryFilters().Where(row => row.OrgId == orgId).Select(row => row.Id).ToListAsync());
            rows.UnionWith(await db.AgentBuilderSignals.IgnoreQueryFilters().Where(row => row.OrgId == orgId).Select(row => row.Id).ToListAsync());
            rows.UnionWith(await db.AgentFlowNotices.IgnoreQueryFilters().Where(row => row.OrgId == orgId).Select(row => row.Id).ToListAsync());
            rows.UnionWith(await db.AutomationSuggestions.IgnoreQueryFilters().Where(row => row.OrgId == orgId).Select(row => row.Id).ToListAsync());
            rows.UnionWith(await db.AgentCandidates.IgnoreQueryFilters().Where(row => row.OrgId == orgId).Select(row => row.Id).ToListAsync());
            rows.UnionWith(await db.OutboxEvents.IgnoreQueryFilters().Where(row => row.OrgId == orgId && row.EventType == DomainEventType.GuestStayOfferMade).Select(row => row.Id).ToListAsync());
            rows.UnionWith(await db.PortalConnections.IgnoreQueryFilters().Where(row => row.OrgId == orgId).Select(row => row.Id).ToListAsync());
            rows.UnionWith(await db.ApprovalQueueItems.IgnoreQueryFilters().Where(row => row.OrgId == orgId && row.ItemType == ApprovalItemTypes.AgentAction).Select(row => row.Id).ToListAsync());
        });
        return rows;
    }
}
