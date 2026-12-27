using System.Globalization;
using System.Text.Json;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Improvement;
using Casazen.Core.Agents.Models;
using Casazen.Core.Demo;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.GuestPortal.Contracts;
using Casazen.Core.GuestPortal.Events;
using Casazen.Core.Models;
using Casazen.Core.Multitenancy;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Agents;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Infrastructure.Agents.Services.Builder;
using Casazen.Infrastructure.Agents.Services.Improvement;
using Casazen.Infrastructure.Agents.Services.Steps;
using Casazen.Infrastructure.Agents.Tools;
using Casazen.Infrastructure.Bookings.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.GuestPortal;
using Casazen.Infrastructure.GuestPortal.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Services;

public partial class DemoEnvironmentService
{
    private static readonly string[] AgentMarkers =
    [
        TestDataEntities.AgentFlow, TestDataEntities.AgentWebhookTarget, TestDataEntities.AgentMemory, TestDataEntities.AutomationSuggestion, TestDataEntities.PortalConnection,
        TestDataEntities.GuestStayOffer, TestDataEntities.AgentBuilderSignal,
    ];

    /// <summary>
    /// The flows pass through the service the hosts use, so what the demo shows is also what the rules accept. Each piece has its own scope: one that cannot be made is
    /// skipped and told in the log, and the reset goes on.
    /// </summary>
    internal async Task SeedAgentsAsync(Guid orgId, string ownerId, CancellationToken ct)
    {
        if (!featureFlags.IsOn(FeatureFlags.AgentEngine))
            return;

        await SeedAgentPieceAsync(orgId, DemoShowcaseCatalog.AgentRoutineFlow.Scenario, services => CreateRoutineFlowsAsync(services, orgId, ct), ct);
        await SeedAgentPieceAsync(orgId, DemoShowcaseCatalog.AgentFlowTodo.Scenario, services => CreateFlowTodoAsync(services, orgId, ownerId, ct), ct);
        await SeedAgentPieceAsync(orgId, DemoShowcaseCatalog.AgentCleaningFlow.Scenario, services => CreateReadyFlowAsync(services, orgId, ownerId, DemoShowcaseCatalog.AgentCleaningFlow, ct), ct);
        await SeedAgentPieceAsync(orgId, DemoShowcaseCatalog.AgentPayFlow.Scenario, services => CreateReadyFlowAsync(services, orgId, ownerId, DemoShowcaseCatalog.AgentPayFlow, ct), ct);
        if (featureFlags.IsOn(FeatureFlags.AgentScripts) && featureFlags.IsOn(FeatureFlags.AgentWebhooks))
        {
            await SeedAgentPieceAsync(orgId, DemoShowcaseCatalog.AgentArrivalsFlow.Scenario, services => CreateArrivalsFlowAsync(services, orgId, ownerId, ct), ct);
            await SeedAgentPieceAsync(orgId, DemoShowcaseCatalog.AgentWaitingRun.Scenario, services => CreateWaitingRunAsync(services, orgId, ct), ct);
            await SeedAgentPieceAsync(orgId, DemoShowcaseCatalog.Scenario.AgentUpdateNotice, services => CreateUpdateNoticesAsync(services, orgId, ownerId, ct), ct);
        }

        if (featureFlags.IsOn(FeatureFlags.AgentMemory))
        {
            foreach (var template in DemoShowcaseCatalog.AgentMemories)
                await SeedAgentPieceAsync(orgId, template.Key, services => CreateAgentMemoryAsync(services, orgId, ownerId, template, ct), ct);
        }

        if (featureFlags.IsOn(FeatureFlags.AgentBuilderSkill))
            await SeedAgentPieceAsync(orgId, DemoShowcaseCatalog.AgentBuilderAnswer.Scenario, services => CreateBuilderAnswerAsync(services, orgId, ownerId, ct), ct);
        if (featureFlags.IsOn(FeatureFlags.AutomationSuggestions))
            await SeedAgentPieceAsync(orgId, DemoShowcaseCatalog.AgentSuggestion.Scenario, services => CreateSuggestionAsync(services, orgId, ownerId, ct), ct);
        if (featureFlags.IsOn(FeatureFlags.AgentBrowser))
            await SeedAgentPieceAsync(orgId, DemoShowcaseCatalog.AgentConnectedSite.Scenario, services => CreateConnectedSiteAsync(services, orgId, ownerId, ct), ct);
        if (featureFlags.IsOn(FeatureFlags.AgentImprovement))
        {
            await SeedAgentPieceAsync(orgId, DemoShowcaseCatalog.AgentImprovement.Scenario, services => CreateImprovementAsync(services, orgId, ownerId, ct), ct);
            await SeedAgentPieceAsync(orgId, DemoShowcaseCatalog.AgentSolvedError.Scenario, services => CreateSolvedErrorAsync(services, orgId, ct), ct);
            if (featureFlags.IsOn(FeatureFlags.AgentDistillation))
                await SeedAgentPieceAsync(orgId, DemoShowcaseCatalog.AgentLighterWork.Scenario, services => CreateLighterWorkAsync(services, orgId, ownerId, ct), ct);
        }

        if (featureFlags.IsEnabled(FeatureFlags.GuestPortal))
        {
            await SeedAgentPieceAsync(orgId, DemoShowcaseCatalog.AgentStayOffer.Scenario, services => CreateStayOfferAsync(services, orgId, ownerId, ct), ct);
            await SeedAgentPieceAsync(orgId, DemoShowcaseCatalog.AgentAnsweredGuest.Scenario, services => CreateAnsweredGuestAsync(services, orgId, ownerId, ct), ct);
        }
    }

    /// <summary>
    /// Deletes the flows, the addresses, the memories, the suggestion, the site and the offer to a guest the showcase made, found by their markers, with the questions their runs left in the
    /// approval queue and in the To do. Runs before the showcase routines and houses go: that removal drops every showcase marker of the org.
    /// </summary>
    internal async Task RemoveShowcaseAgentsAsync(Guid orgId, CancellationToken ct)
    {
        var markers = await Markers().AsNoTracking()
            .Where(m => m.OrgId == orgId && m.Origin == TestDataOrigins.Showcase && AgentMarkers.Contains(m.EntityType))
            .Select(m => new { m.EntityType, m.EntityId })
            .ToListAsync(ct);
        if (markers.Count == 0)
            return;

        var marked = markers.ToLookup(m => m.EntityType, m => m.EntityId);
        var flows = marked[TestDataEntities.AgentFlow].ToList();
        var targets = marked[TestDataEntities.AgentWebhookTarget].ToList();
        var memories = marked[TestDataEntities.AgentMemory].ToList();
        var answers = marked[TestDataEntities.AgentBuilderSignal].ToList();
        var suggestions = marked[TestDataEntities.AutomationSuggestion].ToList();
        var sites = marked[TestDataEntities.PortalConnection].ToList();
        var offers = marked[TestDataEntities.GuestStayOffer].ToList();

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var runs = db.AgentRuns.IgnoreQueryFilters([Tenant]).Where(r => r.OrgId == orgId && flows.Contains(r.FlowId));
        var waits = db.AgentWaits.IgnoreQueryFilters([Tenant]).Where(w => runs.Any(r => r.Id == w.RunId));
        var questions = await db.ApprovalQueueItems.IgnoreQueryFilters([Tenant])
            .Where(i => i.OrgId == orgId && i.ItemType == ApprovalItemTypes.AgentAction && waits.Any(w => w.Id == i.ItemId))
            .Select(i => i.Id)
            .ToListAsync(ct);
        await db.InternalActivities.IgnoreQueryFilters([Tenant])
            .Where(a => a.OrgId == orgId && a.EntityType == ApprovalAlertDelivery.TodoEntityType && a.EntityId != null && questions.Contains(a.EntityId.Value))
            .ExecuteDeleteAsync(ct);
        await db.ApprovalQueueItems.IgnoreQueryFilters([Tenant]).Where(i => i.OrgId == orgId && questions.Contains(i.Id)).ExecuteDeleteAsync(ct);
        // What a run of these flows raised would otherwise name a flow that is gone.
        await db.InternalActivities.IgnoreQueryFilters([Tenant]).Where(a => a.OrgId == orgId && a.AgentRunId != null && runs.Any(r => r.Id == a.AgentRunId)).ExecuteDeleteAsync(ct);
        await db.AgentFlows.IgnoreQueryFilters([Tenant]).Where(f => f.OrgId == orgId && flows.Contains(f.Id)).ExecuteDeleteAsync(ct);
        await db.AgentWebhookTargets.IgnoreQueryFilters([Tenant]).Where(t => t.OrgId == orgId && targets.Contains(t.Id)).ExecuteDeleteAsync(ct);
        await db.AgentMemories.IgnoreQueryFilters([Tenant]).Where(m => m.OrgId == orgId && memories.Contains(m.Id)).ExecuteDeleteAsync(ct);
        await db.AgentBuilderSignals.IgnoreQueryFilters([Tenant]).Where(s => s.OrgId == orgId && answers.Contains(s.Id)).ExecuteDeleteAsync(ct);
        await db.AutomationSuggestions.IgnoreQueryFilters([Tenant]).Where(s => s.OrgId == orgId && suggestions.Contains(s.Id)).ExecuteDeleteAsync(ct);
        await db.PortalConnections.IgnoreQueryFilters([Tenant]).Where(c => c.OrgId == orgId && sites.Contains(c.Id)).ExecuteDeleteAsync(ct);
        // With the offer goes the answer it had meanwhile: the stay it speaks of is made again.
        var offered = await db.OutboxEvents.IgnoreQueryFilters([Tenant]).Where(e => e.OrgId == orgId && offers.Contains(e.Id)).Select(e => e.EntityId).ToListAsync(ct);
        await db.OutboxEvents.IgnoreQueryFilters([Tenant])
            .Where(e => e.OrgId == orgId && offered.Contains(e.EntityId) && (e.EventType == DomainEventType.GuestStayOfferMade || e.EventType == DomainEventType.GuestStayOfferClosed))
            .ExecuteDeleteAsync(ct);
        await Markers().Where(m => m.OrgId == orgId && m.Origin == TestDataOrigins.Showcase && AgentMarkers.Contains(m.EntityType)).ExecuteDeleteAsync(ct);
        await transaction.CommitAsync(ct);
    }

    private async Task SeedAgentPieceAsync(Guid orgId, string piece, Func<IServiceProvider, Task> create, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IBackgroundTenantScope>().EnterOrg(orgId);
        try
        {
            await create(scope.ServiceProvider);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Demo agents of org {OrgId}: {Piece} was skipped", orgId, piece);
        }
    }

    // Every routine of the workspace has its flow, those of the host too: only the ones of the showcase are marked, and go at the next reset.
    private async Task CreateRoutineFlowsAsync(IServiceProvider services, Guid orgId, CancellationToken ct)
    {
        await services.GetRequiredService<IAgentRoutineFlows>().EnsureAsync(orgId, ct);

        var context = services.GetRequiredService<AppDbContext>();
        foreach (var key in DemoShowcaseCatalog.Routines.Select(routine => routine.Key))
        {
            var routineId = await ShowcaseIdAsync(orgId, TestDataEntities.Routine, key, ct);
            var flowId = await context.AgentFlows.AsNoTracking()
                .Where(flow => flow.OrgId == orgId && flow.RoutineId != null && flow.RoutineId == routineId && flow.DeletedAt == null)
                .Select(flow => (Guid?)flow.Id)
                .FirstOrDefaultAsync(ct);
            if (flowId is { } id)
                await MarkAsync(orgId, TestDataEntities.AgentFlow, id, TestDataOrigins.Showcase, key, ct);
        }
    }

    private async Task<AgentFlowView> CreateReadyFlowAsync(IServiceProvider services, Guid orgId, string ownerId, DemoAgentReadyFlowTemplate template, CancellationToken ct)
    {
        var templates = services.GetRequiredService<IAgentFlowTemplates>();
        var definition = templates.DefinitionOf(template.TemplateKey, "it", template.MaxAmount) ?? throw new InvalidOperationException($"The ready flow {template.TemplateKey} is missing.");
        var flows = services.GetRequiredService<IAgentFlowService>();
        var flow = await flows.CreateAsync(
            orgId, ownerId, new AgentFlowDraft(template.Name, definition, AgentAutonomy.Ask, Scripts: templates.ScriptsOf(template.TemplateKey, "it")), ct);
        await MarkAsync(orgId, TestDataEntities.AgentFlow, flow.Flow.Id, TestDataOrigins.Showcase, template.Key, ct);
        return await flows.PauseAsync(orgId, ownerId, flow.Flow.Id, ct);
    }

    // The flow as it is after a person added a question to a routine, let it work once and paused it. A flow that is only its routine has no runs: the question makes it one.
    private async Task CreateFlowTodoAsync(IServiceProvider services, Guid orgId, string ownerId, CancellationToken ct)
    {
        var template = DemoShowcaseCatalog.AgentFlowTodo;
        var context = services.GetRequiredService<AppDbContext>();
        var action = DemoShowcaseCatalog.Routines.Single(routine => routine.Key == template.RoutineKey).Actions.Single();
        if (await ShowcaseIdAsync(orgId, TestDataEntities.AgentFlow, template.RoutineKey, ct) is not { } flowId
            || await ShowcaseIdAsync(orgId, TestDataEntities.Booking, template.BookingKey, ct) is not { } bookingId
            || await context.Bookings.AsNoTracking().FirstOrDefaultAsync(booking => booking.OrgId == orgId && booking.Id == bookingId, ct) is not { } stay
            || !RoutineAction.TryParseList($$"""[{"type":"{{action.Type}}","config":{{action.ConfigJson}}}]""", out var actions)
            || !RoutineActionRules.TryReadActivity(actions[0], out var text, out var dueInDays))
        {
            return;
        }

        var flows = services.GetRequiredService<IAgentFlowService>();
        var flow = await flows.GetAsync(orgId, ownerId, flowId, ct);
        var routine = flow.Definition.Steps[0];
        var confirm = new AgentFlowStep { Key = template.ConfirmStep, Kind = AgentStepKind.Confirm, After = [routine.Key], Message = template.Question };
        flow = await flows.AddVersionAsync(orgId, ownerId, flowId, new AgentVersionDraft(flow.Definition with { Steps = [routine, confirm] }, template.Reason, flow.Version.Number), ct);

        var now = UtcNow();
        var began = now.AddMinutes(-template.MinutesAgo);
        var run = new AgentRun
        {
            OrgId = orgId,
            FlowId = flow.Flow.Id,
            FlowVersionId = flow.Version.Id,
            FlowVersionNumber = flow.Version.Number,
            SubjectType = AgentSubjectTypes.Booking,
            SubjectId = stay.Id,
            PropertyId = stay.PropertyId,
            BookingId = stay.Id,
            Status = AgentRunStatus.Done,
            StatusCode = AgentReasons.StepsDone,
            TriggerKind = AgentTriggerKind.Event,
            TriggerKey = $"demo:{flow.Flow.Id:N}",
            OwnerUserId = flow.Flow.OwnerUserId,
            StartedAt = began,
            EndedAt = now,
            Deadline = now.AddDays(1),
            StepsUsed = 2,
        };
        var state = new AgentRunState { NextNumber = 3 };
        state.Steps[routine.Key] = new AgentStepProgressState { State = AgentStepState.Done, Outcome = AgentStepOutcome.Ok, Action = 1 };
        state.Steps[confirm.Key] = new AgentStepProgressState { State = AgentStepState.Done, Outcome = AgentStepOutcome.Ok, Action = 1 };
        run.StateJson = AgentJson.Serialize(state);
        context.AgentRuns.Add(run);
        context.AgentSteps.AddRange(
            StepOf(run, 1, routine, AgentStepOutcome.Ok, AgentRoutineReasons.Done, began, null),
            StepOf(run, 2, confirm, AgentStepOutcome.Ok, AgentReasons.ConfirmApproved, now, null));
        await context.SaveChangesAsync(ct);

        // Raised by the service of the «To do» inside the run, as the routine of the flow does: the same row, with the run that made it.
        Guid todo;
        using (AgentRunScope.Enter(run.Id))
        {
            todo = await services.GetRequiredService<IInternalActivityService>().CreateAsync(
                new CreateTodoRequest
                {
                    Type = ActivityType.RoutineTask,
                    Action = ActivityAction.ReviewBooking,
                    EntityType = InternalActivity.BookingEntityType,
                    EntityId = stay.Id,
                    Urgency = ActivityUrgency.Medium,
                    PropertyId = stay.PropertyId,
                    OrgId = orgId,
                    Deadline = dueInDays is { } days ? now.AddDays(days) : null,
                    Reason = text,
                },
                ct);
        }

        await MarkAsync(orgId, TestDataEntities.Todo, todo, TestDataOrigins.Showcase, template.Key, ct);
    }

    // The run as the engine leaves it once the offer is made: it waits for the guest. Its flow is paused, so nothing looks again until a person switches it on.
    private async Task CreateAnsweredGuestAsync(IServiceProvider services, Guid orgId, string ownerId, CancellationToken ct)
    {
        var template = DemoShowcaseCatalog.AgentAnsweredGuest;
        var context = services.GetRequiredService<AppDbContext>();
        var bookingId = await ShowcaseIdAsync(orgId, TestDataEntities.Booking, DemoShowcaseCatalog.AgentStayOffer.BookingKey, ct);
        if (await context.Bookings.AsNoTracking().Include(booking => booking.Property).FirstOrDefaultAsync(booking => booking.OrgId == orgId && booking.Id == bookingId, ct) is not { } stay
            || await services.GetRequiredService<IGuestStayOffers>().LatestAsync(orgId, stay.Id, ct) is not { State: GuestStayOfferState.Open } offer
            || await context.GuestThreads.AnyAsync(thread => thread.OrgId == orgId && thread.BookingId == stay.Id, ct))
        {
            return;
        }

        var flow = await CreateReadyFlowAsync(services, orgId, ownerId, template.Flow, ct);
        AgentFlowStep StepNamed(string key) => flow.Definition.Find(key) ?? throw new InvalidOperationException($"The ready flow {template.Flow.TemplateKey} has no step {key}.");
        var (read, offered, told, answer) = (StepNamed(OneMoreNight.ReadStep), StepNamed(OneMoreNight.OfferStep), StepNamed(OneMoreNight.ToldStep), StepNamed(OneMoreNight.AnswerStep));
        var (answered, asked) = (offer.MadeAt, offer.MadeAt.AddMinutes(-template.AskedMinutesBefore));
        var (began, reading, checkedAt) = (asked.AddSeconds(5), asked.AddSeconds(40), answered.AddSeconds(5));
        var run = new AgentRun
        {
            OrgId = orgId,
            FlowId = flow.Flow.Id,
            FlowVersionId = flow.Version.Id,
            FlowVersionNumber = flow.Version.Number,
            SubjectType = AgentSubjectTypes.Booking,
            SubjectId = stay.Id,
            PropertyId = stay.PropertyId,
            BookingId = stay.Id,
            Status = AgentRunStatus.Waiting,
            StatusCode = StayToolCodes.WaitingForGuest,
            TriggerKind = AgentTriggerKind.Event,
            TriggerKey = $"demo:{flow.Flow.Id:N}",
            OwnerUserId = flow.Flow.OwnerUserId,
            StartedAt = began,
            Deadline = offer.Terms.ExpiresAt,
            StepsUsed = 4,
        };
        var state = new AgentRunState { NextNumber = 5 };
        foreach (var step in new[] { read, offered, told })
            state.Steps[step.Key] = new AgentStepProgressState { State = AgentStepState.Done, Outcome = AgentStepOutcome.Ok, Action = 1 };
        state.Steps[answer.Key] = new AgentStepProgressState { State = AgentStepState.Active };
        run.StateJson = AgentJson.Serialize(state);

        // The line of an agent starts before what it writes and ends after it: the reply falls inside the one that made the offer.
        var lines = new[]
        {
            StepOf(run, 1, read, AgentStepOutcome.Ok, AgentReasons.Done, began, null),
            StepOf(run, 2, offered, AgentStepOutcome.Ok, StayToolCodes.Offered, reading, null),
            StepOf(run, 3, told, AgentStepOutcome.Ok, GuestToolCodes.Answered, checkedAt, null),
            StepOf(run, 4, answer, AgentStepOutcome.Ok, StayToolCodes.WaitingForGuest, checkedAt, null),
        };
        lines[0].CompletedAt = reading;
        lines[1].CompletedAt = checkedAt;
        foreach (var line in lines)
            line.AgentName = StepNamed(line.StepKey).AgentName;

        var thread = new GuestThread
        {
            OrgId = orgId,
            PropertyId = stay.PropertyId,
            BookingId = stay.Id,
            CreatedAt = asked,
            LastMessageAt = answered,
            LastGuestMessageAt = asked,
            LastHostMessageAt = answered,
            HostReadAt = asked,
        };
        context.AgentRuns.Add(run);
        context.AgentSteps.AddRange(lines);
        context.AgentWaits.Add(new AgentWait
        {
            OrgId = orgId,
            RunId = run.Id,
            StepKey = answer.Key,
            Kind = AgentWaitKind.Event,
            Code = StayToolCodes.WaitingForGuest,
            Deadline = offer.Terms.ExpiresAt,
            CreatedAt = checkedAt,
        });
        context.GuestThreads.Add(thread);
        context.GuestMessages.AddRange(
            new GuestMessage { OrgId = orgId, ThreadId = thread.Id, Sender = GuestMessageSender.Guest, Origin = MessageOrigin.Guest, Text = template.Asked, CreatedAt = asked },
            new GuestMessage
            {
                OrgId = orgId,
                ThreadId = thread.Id,
                Sender = GuestMessageSender.Host,
                Origin = MessageOrigin.Assistant,
                Text = GuestStayTexts.Offer(offer, stay.Property.Timezone, CultureInfo.GetCultureInfo("it-IT")),
                CreatedAt = answered,
                AgentRunId = run.Id,
            });
        await context.SaveChangesAsync(ct);
        await MarkAsync(orgId, TestDataEntities.GuestThread, thread.Id, TestDataOrigins.Showcase, template.Key, ct);
    }

    private async Task CreateArrivalsFlowAsync(IServiceProvider services, Guid orgId, string ownerId, CancellationToken ct)
    {
        var template = DemoShowcaseCatalog.AgentArrivalsFlow;
        var targets = services.GetRequiredService<IAgentWebhookTargets>();
        var target = await targets.AddAsync(orgId, ownerId, template.WebhookAddress, includesGuests: false, ct);
        // Marked before it is confirmed: there is never a moment in which the flow could really send to it.
        await MarkAsync(orgId, TestDataEntities.AgentWebhookTarget, target.Id, TestDataOrigins.Showcase, template.Key, ct);
        await targets.ConfirmAsync(orgId, ownerId, target.Id, includesGuests: false, ct);

        var flows = services.GetRequiredService<IAgentFlowService>();
        var flow = await flows.CreateAsync(
            orgId, ownerId, new AgentFlowDraft(template.Name, template.Definition, AgentAutonomy.Ask, Author: AgentVersionAuthor.Builder, Scripts: [template.Versions[0]]), ct);
        await MarkAsync(orgId, TestDataEntities.AgentFlow, flow.Flow.Id, TestDataOrigins.Showcase, template.Key, ct);
        for (var version = 1; version < template.Versions.Count; version++)
        {
            var draft = new AgentVersionDraft(template.Definition, AgentFlowUpdateReasons.Version, version, AgentVersionAuthor.Builder, [template.Versions[version]]);
            await flows.AddVersionAsync(orgId, ownerId, flow.Flow.Id, draft, ct);
        }

        await flows.RestoreAsync(orgId, ownerId, flow.Flow.Id, template.ActiveVersion, ct);
        await flows.ActivateAsync(orgId, ownerId, flow.Flow.Id, ct);
    }

    // The run as the engine leaves it when it stops at the question: the yes of the person takes it from here, with the real engine.
    private async Task CreateWaitingRunAsync(IServiceProvider services, Guid orgId, CancellationToken ct)
    {
        var template = DemoShowcaseCatalog.AgentWaitingRun;
        var arrivalsFlow = DemoShowcaseCatalog.AgentArrivalsFlow;
        var context = services.GetRequiredService<AppDbContext>();
        var flowId = await ShowcaseIdAsync(orgId, TestDataEntities.AgentFlow, template.FlowKey, ct);
        if (await context.AgentFlows.AsNoTracking().FirstOrDefaultAsync(f => f.OrgId == orgId && f.Id == flowId, ct) is not { } flow)
            return;

        var version = await context.AgentFlowVersions.AsNoTracking().SingleAsync(v => v.FlowId == flow.Id && v.Number == flow.ActiveVersion, ct);
        var output = await ArrivalsOutputAsync(context, orgId, template.Days, ct);
        var now = UtcNow();
        var asked = now.AddHours(-template.StartedHoursAgo);
        // Longer than the time a real question has: the demo is shown for days after the reset.
        var until = now.AddDays(ApprovalQueueRules.ExpirationDays);
        var confirm = arrivalsFlow.Definition.Find(arrivalsFlow.ConfirmStep)!;
        var question = new AgentQuestion(
            AgentReasons.ConfirmStep,
            new Dictionary<string, string>(StringComparer.Ordinal) { ["flow"] = flow.Name },
            [new AgentQuestionOption(AgentAnswerOptions.Approve, Primary: true), new AgentQuestionOption(AgentAnswerOptions.Reject)])
        {
            Title = confirm.Message,
            Detail = output.GetProperty("summary").GetString() is { Length: > 0 } summary ? summary : null,
        };
        var run = new AgentRun
        {
            OrgId = orgId,
            FlowId = flow.Id,
            FlowVersionId = version.Id,
            FlowVersionNumber = version.Number,
            SubjectType = AgentSubjectTypes.Organization,
            SubjectId = orgId,
            Status = AgentRunStatus.WaitingPerson,
            StatusCode = AgentReasons.ConfirmStep,
            TriggerKind = AgentTriggerKind.Request,
            TriggerKey = $"demo:{flow.Id:N}",
            OwnerUserId = flow.OwnerUserId,
            StartedAt = asked,
            Deadline = until,
            StepsUsed = 2,
        };
        var state = new AgentRunState { NextNumber = 3 };
        state.Steps[arrivalsFlow.ScriptStep] = new AgentStepProgressState { State = AgentStepState.Done, Outcome = AgentStepOutcome.Ok, Action = 1, Output = output };
        state.Steps[confirm.Key] = new AgentStepProgressState { State = AgentStepState.Active };
        run.StateJson = AgentJson.Serialize(state);

        var wait = new AgentWait
        {
            OrgId = orgId,
            RunId = run.Id,
            StepKey = confirm.Key,
            Kind = AgentWaitKind.Confirmation,
            Code = AgentReasons.ConfirmStep,
            QuestionJson = AgentJson.Serialize(question),
            Deadline = until,
            CreatedAt = asked,
        };
        var item = new ApprovalQueueItem
        {
            OrgId = orgId,
            ItemType = ApprovalItemTypes.AgentAction,
            ItemId = wait.Id,
            ContentText = question.Detail is null ? question.Title! : $"{question.Title}\n\n{question.Detail}",
            Status = ApprovalStatus.Pending,
            CreatedAt = asked,
            ExpiresAt = until,
            OriginAction = ApprovalOriginActions.ResumeAgentRun,
            OriginActionStatus = ApprovalOriginActionStatus.Pending,
            SituationCode = wait.Code,
        };
        wait.ApprovalItemId = item.Id;
        context.AgentRuns.Add(run);
        context.AgentSteps.AddRange(
            StepOf(run, 1, arrivalsFlow.Definition.Find(arrivalsFlow.ScriptStep)!, AgentStepOutcome.Ok, AgentScriptReasons.Ok, asked, AgentJson.Serialize(output)),
            StepOf(run, 2, confirm, AgentStepOutcome.NeedsConfirmation, AgentReasons.ConfirmStep, asked, null));
        context.AgentWaits.Add(wait);
        context.ApprovalQueueItems.Add(item);
        await context.SaveChangesAsync(ct);
        await MarkAsync(orgId, TestDataEntities.ApprovalQueueItem, item.Id, TestDataOrigins.Showcase, template.Key, ct);
    }

    private static AgentStep StepOf(AgentRun run, int number, AgentFlowStep step, AgentStepOutcome outcome, string code, DateTime at, string? output) => new()
    {
        OrgId = run.OrgId,
        RunId = run.Id,
        Number = number,
        StepKey = step.Key,
        Kind = step.Kind,
        IdempotencyKey = $"{run.Id:N}:{step.Key}:0.0",
        Outcome = outcome,
        ReasonCode = code,
        OutputJson = output,
        StartedAt = at,
        CompletedAt = at,
    };

    // What the script of the flow answers on the stays of the showcase.
    private async Task<JsonElement> ArrivalsOutputAsync(AppDbContext context, Guid orgId, int days, CancellationToken ct)
    {
        var from = clock.TodayInRomeAsDateOnly();
        var to = from.AddDays(days - 1);
        var (first, last) = (from.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc), to.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
        var showcase = Markers().Where(m => m.OrgId == orgId && m.Origin == TestDataOrigins.Showcase && m.EntityType == TestDataEntities.Booking).Select(m => m.EntityId);
        var bookingIds = await showcase.ToListAsync(ct);
        var stays = await context.Bookings.AsNoTracking()
            .Where(b => b.OrgId == orgId && bookingIds.Contains(b.Id) && b.CheckInDate >= first && b.CheckInDate < last && b.NoShowAt == null
                        && (b.Status == BookingStatus.Pending || b.Status == BookingStatus.Confirmed || b.Status == BookingStatus.CheckedIn))
            .OrderBy(b => b.CheckInDate).ThenBy(b => b.Id)
            .Select(b => new { b.CheckInDate, b.NumberOfGuests, b.Property.Name, b.Property.CheckInFrom, b.Property.CheckOutBy })
            .ToListAsync(ct);
        var arrivals = stays.Select(stay => new
        {
            property = stay.Name,
            day = DateOnly.FromDateTime(stay.CheckInDate),
            enterFrom = AgreedStayTimes.Resolve(stay.CheckInFrom, stay.CheckOutBy, []).Arrival.ToString("HH:mm", CultureInfo.InvariantCulture),
            guests = stay.NumberOfGuests,
        }).ToList();
        return AgentJson.ToElement(new
        {
            from,
            to,
            arrivals,
            summary = string.Join('\n', arrivals.Select(row => string.Create(CultureInfo.InvariantCulture, $"{row.property}: {row.day:yyyy-MM-dd} dalle {row.enterFrom}, ospiti {row.guests}"))),
        });
    }

    private async Task CreateUpdateNoticesAsync(IServiceProvider services, Guid orgId, string ownerId, CancellationToken ct)
    {
        var context = services.GetRequiredService<AppDbContext>();
        var now = UtcNow();
        foreach (var template in DemoShowcaseCatalog.AgentUpdateNotices)
        {
            if (await ShowcaseIdAsync(orgId, TestDataEntities.AgentFlow, template.FlowKey, ct) is not { } flowId)
                continue;

            context.AgentFlowNotices.Add(new AgentFlowNotice
            {
                OrgId = orgId,
                FlowId = flowId,
                FromVersion = template.FromVersion,
                ToVersion = template.ToVersion,
                ItemsJson = AgentJson.Serialize(template.Items),
                UserId = ownerId,
                Status = template.Status,
                CreatedAt = now.AddHours(-template.HoursAgo),
            });
        }

        await context.SaveChangesAsync(ct);
    }

    private async Task CreateAgentMemoryAsync(IServiceProvider services, Guid orgId, string ownerId, DemoAgentMemoryTemplate template, CancellationToken ct)
    {
        if (await ShowcaseIdAsync(orgId, TestDataEntities.Property, template.PropertyKey, ct) is not { } propertyId)
            return;

        var memory = services.GetRequiredService<IAgentMemory>();
        var id = template.Text is { } text
            ? (await memory.RememberAsync(orgId, ownerId, new AgentMemoryDraft(AgentMemoryScope.Property, AgentMemorySubjectTypes.Property, propertyId, text), ct)).Id
            : await memory.ProposeAsync(
                orgId,
                new AgentMemoryObservation(
                    AgentMemoryScope.Property,
                    AgentMemorySubjectTypes.Property,
                    propertyId,
                    AgentMemoryKey.Noticed([AgentMemoryVocabulary.CheckOut], template.CheckOutTime!),
                    AgentMemoryValue.Noticed(
                        AgentMemoryCodes.CheckOutTime,
                        new Dictionary<string, string>(StringComparer.Ordinal) { ["time"] = template.CheckOutTime!, ["cases"] = template.Cases.ToString(CultureInfo.InvariantCulture) }),
                    template.Cases),
                ct);
        if (id is { } created)
            await MarkAsync(orgId, TestDataEntities.AgentMemory, created, TestDataOrigins.Showcase, template.Key, ct);
    }

    private async Task CreateBuilderAnswerAsync(IServiceProvider services, Guid orgId, string ownerId, CancellationToken ct)
    {
        var template = DemoShowcaseCatalog.AgentBuilderAnswer;
        var context = services.GetRequiredService<AppDbContext>();
        var answer = new AgentBuilderSignal
        {
            OrgId = orgId,
            Kind = AgentBuilderSignalKind.Answer,
            UserId = ownerId,
            Functions = BuilderExperience.Join(template.Functions),
            Topic = BuilderAnswered.Words,
            Question = template.Question,
            Answer = template.Answer,
            CreatedAt = UtcNow(),
        };
        context.AgentBuilderSignals.Add(answer);
        await context.SaveChangesAsync(ct);
        await MarkAsync(orgId, TestDataEntities.AgentBuilderSignal, answer.Id, TestDataOrigins.Showcase, template.Key, ct);
    }

    private async Task CreateSuggestionAsync(IServiceProvider services, Guid orgId, string ownerId, CancellationToken ct)
    {
        var context = services.GetRequiredService<AppDbContext>();
        var template = DemoShowcaseCatalog.AgentSuggestion;
        var pattern = template.Pattern;
        var signature = pattern.Signature();
        // The host may have the same habit for real: that one stays, and the demo adds nothing.
        if (await context.AutomationSuggestions.AnyAsync(s => s.OrgId == orgId && s.UserId == ownerId && s.Signature == signature, ct))
            return;

        var now = UtcNow();
        var suggestion = new AutomationSuggestion
        {
            OrgId = orgId,
            UserId = ownerId,
            Signature = signature,
            ActionCode = pattern.ActionCode,
            PropertyId = pattern.PropertyId,
            Count = pattern.Count,
            WindowDays = pattern.WindowDays,
            Consistency = pattern.Consistency,
            DetailJson = AutomationSuggestionDetail.Of(pattern).ToJson(),
            CreatedAt = now,
            UpdatedAt = now,
        };
        context.AutomationSuggestions.Add(suggestion);
        await context.SaveChangesAsync(ct);
        await MarkAsync(orgId, TestDataEntities.AutomationSuggestion, suggestion.Id, TestDataOrigins.Showcase, template.Key, ct);
    }

    private async Task CreateConnectedSiteAsync(IServiceProvider services, Guid orgId, string ownerId, CancellationToken ct)
    {
        var template = DemoShowcaseCatalog.AgentConnectedSite;
        if (await ShowcaseIdAsync(orgId, TestDataEntities.Property, template.PropertyKey, ct) is not { } propertyId)
            return;

        var context = services.GetRequiredService<AppDbContext>();
        var now = UtcNow();
        var connection = new PortalConnection
        {
            OrgId = orgId,
            PortalKey = template.PortalKey,
            Label = template.Label,
            PropertyIds = [propertyId],
            AccessKind = PortalAccessKind.Assisted,
            Status = PortalConnectionStatus.Connected,
            HolderUserId = ownerId,
            AllowedOperations = [.. template.Operations],
            LastCheckAt = now,
            CreatedByUserId = ownerId,
            CreatedAt = now,
            UpdatedAt = now,
        };
        context.PortalConnections.Add(connection);
        await context.SaveChangesAsync(ct);
        await MarkAsync(orgId, TestDataEntities.PortalConnection, connection.Id, TestDataOrigins.Showcase, template.Key, ct);
    }

    // As the nightly work leaves it when a better version passed its trials: from here the yes and the no of the person are the real ones.
    private async Task CreateImprovementAsync(IServiceProvider services, Guid orgId, string ownerId, CancellationToken ct)
    {
        var improved = DemoShowcaseCatalog.AgentImprovedFlow;
        var template = DemoShowcaseCatalog.AgentImprovement;
        var context = services.GetRequiredService<AppDbContext>();
        var flows = services.GetRequiredService<IAgentFlowService>();
        var solved = DemoShowcaseCatalog.AgentSolvedError;
        var first = new AgentFlowPatch { Steps = [new AgentStepPatch(solved.StepKey, solved.FirstTask)] }.Apply(improved.Definition)
                    ?? throw new InvalidOperationException($"The correction {solved.Key} changes nothing of its flow.");
        var flow = await flows.CreateAsync(orgId, ownerId, new AgentFlowDraft(improved.Name, first, AgentAutonomy.Ask, Author: AgentVersionAuthor.Builder), ct);
        await MarkAsync(orgId, TestDataEntities.AgentFlow, flow.Flow.Id, TestDataOrigins.Showcase, improved.Key, ct);
        flow = await flows.AddVersionAsync(
            orgId, ownerId, flow.Flow.Id, new AgentVersionDraft(improved.Definition, AgentImprovementReasons.Version, flow.Flow.LastVersion, AgentVersionAuthor.System), ct);
        flow = await flows.ActivateAsync(orgId, ownerId, flow.Flow.Id, ct);

        var next = new AgentFlowPatch { Steps = [new AgentStepPatch(template.StepKey, template.Task)] }.Apply(flow.Definition)
                   ?? throw new InvalidOperationException($"The proposal {template.Key} changes nothing of its flow.");
        var kind = AgentErrorKinds.Of(template.Code) ?? throw new InvalidOperationException($"The code {template.Code} is not a mistake of a flow.");
        List<AgentImprovementCase> cases = [];
        foreach (var example in template.Cases)
        {
            var bookingId = await ShowcaseIdAsync(orgId, TestDataEntities.Booking, example.BookingKey, ct);
            if (await context.Bookings.AsNoTracking().FirstOrDefaultAsync(booking => booking.OrgId == orgId && booking.Id == bookingId, ct) is { } stay)
                cases.Add(new AgentImprovementCase(example.Group, AgentSubjectTypes.Booking, stay.Id, stay.PropertyId, stay.Id, example.Before, example.After, CodeOf(example.Before), CodeOf(example.After)));
        }

        var now = UtcNow();
        context.AgentCandidates.Add(new AgentCandidate
        {
            OrgId = orgId,
            FlowId = flow.Flow.Id,
            BaseVersion = flow.Flow.ActiveVersion,
            Signature = AgentLessonSignature.Of(flow.Flow.Id, kind, null, template.Code),
            DefinitionJson = next.ToJson(),
            Summary = template.What.En,
            ResultsJson = new AgentImprovementResults
            {
                Kind = kind,
                Code = template.Code,
                Hits = template.Hits,
                Total = template.Total,
                What = template.What,
                Verdict = AgentImprovementJudge.Better,
                Cases = cases,
            }.ToJson(),
            Status = AgentCandidateStatus.Proposed,
            CreatedAt = now,
            UpdatedAt = now,
        });
        await context.SaveChangesAsync(ct);

        string CodeOf(bool right) => right ? AgentReasons.StepsDone : template.Code;
    }

    private async Task CreateLighterWorkAsync(IServiceProvider services, Guid orgId, string ownerId, CancellationToken ct)
    {
        var template = DemoShowcaseCatalog.AgentLighterWork;
        var context = services.GetRequiredService<AppDbContext>();
        var flows = services.GetRequiredService<IAgentFlowService>();
        var flow = await flows.CreateAsync(orgId, ownerId, new AgentFlowDraft(template.Flow.Name, template.Flow.Definition, AgentAutonomy.Ask, Author: AgentVersionAuthor.Builder), ct);
        await MarkAsync(orgId, TestDataEntities.AgentFlow, flow.Flow.Id, TestDataOrigins.Showcase, template.Flow.Key, ct);
        flow = await flows.ActivateAsync(orgId, ownerId, flow.Flow.Id, ct);

        var ways = services.GetRequiredService<AgentStepWays>();
        var next = flow.Definition with
        {
            Steps = [.. flow.Definition.Steps.Select(step => step.Key == template.StepKey ? step with { Way = template.WayFor(ways.FitOf(flow.Definition, step)) } : step)],
        };
        List<AgentImprovementCase> cases = [];
        foreach (var key in template.Cases)
        {
            var bookingId = await ShowcaseIdAsync(orgId, TestDataEntities.Booking, key, ct);
            if (await context.Bookings.AsNoTracking().FirstOrDefaultAsync(booking => booking.OrgId == orgId && booking.Id == bookingId, ct) is { } stay)
                cases.Add(new AgentImprovementCase(AgentCaseGroup.Other, AgentSubjectTypes.Booking, stay.Id, stay.PropertyId, stay.Id, true, true, AgentReasons.StepsDone, AgentReasons.StepsDone));
        }

        var now = UtcNow();
        var what = AgentImprovementTexts.Of("AgentLessAiReads", cases.Count, cases.Count);
        context.AgentCandidates.Add(new AgentCandidate
        {
            OrgId = orgId,
            FlowId = flow.Flow.Id,
            BaseVersion = flow.Flow.ActiveVersion,
            Signature = AgentJson.Fingerprint("way", AgentJson.ToElement(new { template.Key, flow.Flow.Id })),
            DefinitionJson = next.ToJson(),
            Summary = what.En,
            ResultsJson = new AgentImprovementResults
            {
                Kind = AgentErrorKind.MissingData,
                Code = AgentImprovementReasons.LessAi,
                Hits = cases.Count,
                Total = cases.Count,
                What = what,
                Verdict = AgentImprovementJudge.Better,
                Cases = cases,
                Saving = new AgentTokenSaving([template.StepKey], false, template.TokensBefore, template.TokensAfter, cases.Count, cases.Count),
            }.ToJson(),
            Status = AgentCandidateStatus.Proposed,
            CreatedAt = now,
            UpdatedAt = now,
        });
        await context.SaveChangesAsync(ct);
    }

    // Only the memory: the improvement of the past is not written, or the real improver would take it for one of the workspace.
    private async Task CreateSolvedErrorAsync(IServiceProvider services, Guid orgId, CancellationToken ct)
    {
        var template = DemoShowcaseCatalog.AgentSolvedError;
        var context = services.GetRequiredService<AppDbContext>();
        var flowId = await ShowcaseIdAsync(orgId, TestDataEntities.AgentFlow, template.FlowKey, ct);
        if (await context.AgentFlows.AsNoTracking().FirstOrDefaultAsync(f => f.OrgId == orgId && f.Id == flowId, ct) is not { } flow)
            return;

        var confirmed = new AgentCandidate
        {
            OrgId = orgId,
            FlowId = flow.Id,
            AppliedVersion = flow.ActiveVersion,
            ResultsJson = new AgentImprovementResults { What = template.What }.ToJson(),
        };
        if (await services.GetRequiredService<AgentSolvedErrors>().AddAsync(confirmed, ct) is not { } memory)
            return;

        await context.SaveChangesAsync(ct);
        await MarkAsync(orgId, TestDataEntities.AgentMemory, memory.Id, TestDataOrigins.Showcase, template.Key, ct);
    }

    // Written without the service that makes the offers, which would send an e-mail to the guest: the price is the one it would have asked for.
    private async Task CreateStayOfferAsync(IServiceProvider services, Guid orgId, string ownerId, CancellationToken ct)
    {
        var template = DemoShowcaseCatalog.AgentStayOffer;
        var context = services.GetRequiredService<AppDbContext>();
        var bookingId = await ShowcaseIdAsync(orgId, TestDataEntities.Booking, template.BookingKey, ct);
        if (await context.Bookings.AsNoTracking().FirstOrDefaultAsync(booking => booking.OrgId == orgId && booking.Id == bookingId, ct) is not { } stay)
            return;

        var (arrival, departure) = (DateOnly.FromDateTime(stay.CheckInDate), DateOnly.FromDateTime(stay.CheckOutDate));
        var wish = new StayWish(arrival.AddDays(template.ArrivalDays), departure.AddDays(template.DepartureDays), stay.NumberOfGuests, []);
        var quote = await services.GetRequiredService<IGuestStayChangeService>().QuoteAsync(stay, wish, ct);
        var now = UtcNow();
        var terms = new GuestStayOfferMadePayload(
            stay.Id, stay.PropertyId, Guid.NewGuid(), arrival, departure, stay.NumberOfGuests, stay.NumberOfChildren,
            wish.Arrival, wish.Departure, wish.Adults, wish.ChildrenAges,
            quote.PreviousTotal, quote.NewTotal, quote.Currency, quote.Action, quote.Amount, now.AddDays(template.OpenDays), ownerId);
        var made = new OutboxEvent
        {
            OrgId = orgId,
            EventType = DomainEventType.GuestStayOfferMade,
            EntityId = stay.Id,
            PayloadJson = JsonSerializer.Serialize(terms),
            DedupKey = GuestStayOffers.Key(stay.Id, terms.OfferId),
            OccurredAt = now,
            // Already dispatched: no flow or site of the host starts on an invented offer.
            DispatchedAt = now,
        };
        context.OutboxEvents.Add(made);
        await context.SaveChangesAsync(ct);
        await MarkAsync(orgId, TestDataEntities.GuestStayOffer, made.Id, TestDataOrigins.Showcase, template.Key, ct);
    }
}
