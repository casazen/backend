using System.Text.Json;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Cleaning;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.ServiceRequests;
using Casazen.Core.SupplierPayments;
using Casazen.Core.Suppliers;
using Casazen.Infrastructure.Agents.Services.Checks;
using Casazen.Infrastructure.Agents.Tools;
using Casazen.Tests.Integration.Postgres;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration.Agents;

public sealed class CleaningTrialFactory : AgentEngineFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"Features:{FeatureFlags.Routines}"] = "true",
            [$"Features:{FeatureFlags.RoutineCases}"] = "true",
            [$"Features:{FeatureFlags.AgentScripts}"] = "true",
        }));
    }
}

/// <summary>The try of a flow that did not ask for the cleaning itself shows the requests as they were at the moment the flow would have met them.</summary>
public sealed class CleaningTrialPostgresTests(CleaningTrialFactory factory) : AgentEngineTestBase(factory), IClassFixture<CleaningTrialFactory>
{
    private const string Overdue = "cleaningOverdue";
    private const string Departed = "checkoutOccurred";

    private static readonly AgentFlowStep Look = new() { Key = "guarda", Kind = AgentStepKind.Check, Input = [CleaningCompletedCheck.Name] };

    [PostgresTheory]
    [InlineData(ServiceRequestStatus.PresoInCarico, "accepted")]
    [InlineData(ServiceRequestStatus.Completato, "completed")]
    [InlineData(ServiceRequestStatus.Pagato, "paid")]
    [InlineData(ServiceRequestStatus.Annullato, null)]
    public async Task Overdue_WhateverHappenedSince_IsSeenAcceptedAndNotFinished(ServiceRequestStatus since, string? today)
    {
        var workspace = await SeedAsync();
        var stay = await StayAsync(workspace.Property);
        var job = await JobAsync(stay, request => GoesOn(request, since));
        var lateAt = await LateAsync(job);

        var tried = Assert.Single(await TryAsync(workspace, Flow(Overdue, Look)));

        Assert.Equal((AgentSubjectTypes.Booking, stay.Id, (Guid?)job.Id, (DateTime?)lateAt), (tried.Subject.Type, tried.Subject.Id, tried.Subject.Job(), tried.Subject.LateAt));
        Assert.Equal((AgentTrialOutcome.Ask, CleaningCaseCodes.Late), (tried.Outcome, tried.ReasonCode));

        var then = await CallAsync(workspace, tried.Subject, "cleaning.status", new { bookingId = stay.Id });
        Assert.Equal("accepted", StateOf(then));
        Assert.StartsWith(HouseTime.Of(lateAt, "Europe/Rome")!, then.Output!.Value.GetProperty("window").GetProperty("now").GetString(), StringComparison.Ordinal);
        var listed = Assert.Single((await CallAsync(workspace, tried.Subject, "supplier.requests", new { bookingId = stay.Id, state = "accepted" })).Output!.Value.GetProperty("requests").EnumerateArray());
        Assert.Equal((job.Id, "accepted"), (listed.GetProperty("serviceRequestId").GetGuid(), listed.GetProperty("state").GetString()));
        Assert.Equal(SupplierPaymentCodes.NotFinished, (await CallAsync(workspace, tried.Subject, SupplierPaymentPrepareTool.Name, new { serviceRequestId = job.Id })).ReasonCode);

        // Outside a trial the same case is as it is.
        Assert.Equal(today, StateOf(await CallAsync(workspace, tried.Subject, "cleaning.status", new { bookingId = stay.Id }, dryRun: false)));
        Assert.Equal(today, StateOf(await CallAsync(workspace, tried.Subject, "cleaning.status", new { bookingId = stay.Id }, askedNow: true)));
        Assert.Equal(CleaningCaseRules.IsDone(since) ? true : null, await CompletedAsync(workspace, tried.Subject, isTrial: false));
        Assert.Equal(false, await CompletedAsync(workspace, tried.Subject, isTrial: true));
    }

    [PostgresFact]
    public async Task Overdue_WithNoCleaningFoundLate_HasNoCases()
    {
        var workspace = await SeedAsync();
        var job = await JobAsync(await StayAsync(workspace.Property), request => GoesOn(request, ServiceRequestStatus.Pagato));
        await EventAsync(job, DomainEventType.CleaningCompletionReminder, job.ScheduledEndUtc!.Value.AddMinutes(5));

        Assert.Empty(await TryAsync(workspace, Flow(Overdue, Look)));
    }

    // It can no longer be told at what hour the job was late.
    [PostgresFact]
    public async Task Overdue_AJobMovedAfterwards_IsNotACase()
    {
        var workspace = await SeedAsync();
        var job = await JobAsync(await StayAsync(workspace.Property));
        await EventAsync(job, DomainEventType.CleaningCompletionEscalation, job.ScheduledEndUtc!.Value.AddMinutes(-1));

        Assert.Empty(await TryAsync(workspace, Flow(Overdue, Look)));
    }

    [PostgresFact]
    public async Task Overdue_OfAnotherOrganizationOrOutOfReach_IsNeverACase()
    {
        var workspace = await SeedAsync();
        var stranger = await SeedAsync();
        var second = await Factory.SeedPropertyAsync(workspace.OwnerId);
        var mine = await JobAsync(await StayAsync(workspace.Property));
        var elsewhere = await JobAsync(await StayAsync(second));
        foreach (var job in new[] { mine, elsewhere, await JobAsync(await StayAsync(stranger.Property)) })
            await LateAsync(job);
        var helper = await OrgTeamHttp.AddMemberAsync(Factory, workspace.OrgId, OrgRole.Collaborator, ["short-rent"]);
        await Factory.WithDbAsync(async db =>
        {
            (await db.OrgMembers.IgnoreQueryFilters().SingleAsync(m => m.UserId == helper)).PropertyScope = PropertyScope.Selected;
            db.PropertyMemberAccesses.Add(new PropertyMemberAccess { OrgId = workspace.OrgId, UserId = helper, PropertyId = second.Id });
            await db.SaveChangesAsync();
        });
        var flow = Flow(Overdue, Look);

        Assert.Equal(new[] { mine.Id, elsewhere.Id }.Order(), JobsOf(await TryAsync(workspace, flow)).Order());
        Assert.Equal([mine.Id], JobsOf(await TryAsync(workspace, flow, houses: [workspace.Property.Id])));
        Assert.Equal([elsewhere.Id], JobsOf(await TryAsync(workspace, flow, userId: helper)));
    }

    [PostgresFact]
    public async Task Overdue_IsOneCaseForEachStay_TheLastLateJobAndTheNewestFirst()
    {
        var workspace = await SeedAsync();
        var (older, newer) = (await StayAsync(workspace.Property, daysAgo: 20), await StayAsync(workspace.Property, daysAgo: 10));
        await LateAsync(await JobAsync(older, request => GoesOn(request, ServiceRequestStatus.Annullato)));
        var second = await JobAsync(older, request => (request.ScheduledStartUtc, request.ScheduledEndUtc) = (request.ScheduledStartUtc!.Value.AddHours(2), request.ScheduledEndUtc!.Value.AddHours(2)));
        await LateAsync(second);
        var last = await JobAsync(newer);
        await LateAsync(last);

        var cases = await TryAsync(workspace, Flow(Overdue, Look));

        Assert.Equal([(newer.Id, last.Id), (older.Id, second.Id)], cases.Select(tried => (tried.Subject.Id, tried.Subject.Job()!.Value)));
    }

    [PostgresFact]
    public async Task Overdue_OnAStaySomebodyChose_IsSeenLateToo()
    {
        var workspace = await SeedAsync();
        var stay = await StayAsync(workspace.Property);
        var lateAt = await LateAsync(await JobAsync(stay, request => GoesOn(request, ServiceRequestStatus.Pagato)));
        var flowId = await InOrgAsync(workspace.OrgId, async services =>
            (await services.GetRequiredService<IAgentFlowService>().CreateAsync(workspace.OrgId, workspace.OwnerId, new AgentFlowDraft("In ritardo (TEST)", Flow(Overdue, Look), AgentAutonomy.WithinLimits), CancellationToken.None)).Flow.Id);

        var trial = await InOrgAsync(workspace.OrgId, services => services.GetRequiredService<IAgentTrialService>().TryAsync(workspace.OrgId, workspace.OwnerId, flowId, stay.Id, CancellationToken.None));

        var tried = Assert.Single(trial.Cases);
        Assert.Equal((lateAt, CleaningCaseCodes.Late), (tried.Subject.LateAt, tried.ReasonCode));
    }

    // The supplier was asked for its photos after the job was late: at that moment it was not answering anybody yet.
    [PostgresFact]
    public async Task Overdue_WhatTheAutomationsDidAfterwards_IsNotThereYet()
    {
        var workspace = await SeedAsync();
        var stay = await StayAsync(workspace.Property);
        var job = await JobAsync(stay);
        var lateAt = await LateAsync(job);
        var runId = await StartAsync(workspace, await ActiveFlowAsync(workspace, OneConfirm));
        await Factory.WithDbAsync(async db =>
        {
            await db.AgentRuns.IgnoreQueryFilters().Where(run => run.Id == runId).ExecuteUpdateAsync(set => set.SetProperty(run => run.BookingId, stay.Id));
            db.AgentToolExecutions.Add(new AgentToolExecution
            {
                OrgId = workspace.OrgId,
                RunId = runId,
                Key = $"test:{Guid.NewGuid():N}",
                UserId = workspace.OwnerId,
                Tool = CleaningAskProofTool.Name,
                ToolVersion = 1,
                Outcome = AgentStepOutcome.Ok,
                ResultJson = AgentJson.Serialize(new { output = new { serviceRequestId = job.Id } }),
                StartedAt = lateAt.AddMinutes(10),
                CompletedAt = lateAt.AddMinutes(10),
            });
            await db.SaveChangesAsync();
        });

        Assert.Equal(CleaningCaseCodes.Late, Assert.Single(await TryAsync(workspace, Flow(Overdue, Look))).ReasonCode);
    }

    // Nothing is sent in a try: that the job is still late after the flow wrote to the supplier says nothing against the flow.
    [PostgresTheory]
    [InlineData(CleaningAskProofTool.Name, AgentTrialOutcome.Ok)]
    [InlineData("cleaning.status", AgentTrialOutcome.Ask)]
    public async Task Overdue_ACheckAfterTheFlowWroteToTheSupplier_IsNotHeldAgainstIt(string function, AgentTrialOutcome expected)
    {
        var workspace = await SeedAsync();
        await LateAsync(await JobAsync(await StayAsync(workspace.Property)));
        Factory.Model.WillFinish(workspace.OrgId);
        var acts = new AgentFlowStep { Key = "agisce", Kind = AgentStepKind.Agent, AgentName = "Pulizie", Tools = [function] };

        var tried = Assert.Single(await TryAsync(workspace, Flow(Overdue, acts, Look with { After = [acts.Key] })));

        Assert.Equal(expected, tried.Outcome);
        Assert.Equal(expected == AgentTrialOutcome.Ask ? CleaningCaseCodes.Late : AgentReasons.StepsDone, tried.ReasonCode);
    }

    [PostgresFact]
    public async Task Observing_ADepartedStay_SeesWhoHadAcceptedTheDayBefore()
    {
        var workspace = await SeedAsync();
        var stay = await StayAsync(workspace.Property);
        var job = await JobAsync(stay, request => GoesOn(request, ServiceRequestStatus.Pagato));
        var accepted = Look with { Input = [CleaningAcceptedCheck.Name] };

        var tried = Assert.Single(await TryAsync(workspace, Flow(Departed, accepted)));

        Assert.Equal((true, null, null), (tried.Subject.OnlyObserved, tried.Subject.Job(), tried.Subject.LateAt));
        Assert.Equal((AgentTrialOutcome.Ok, stay.Id), (tried.Outcome, tried.Subject.Id));
        var seen = await CallAsync(workspace, tried.Subject, "cleaning.status", new { bookingId = stay.Id });
        Assert.Equal(("accepted", job.Id), (StateOf(seen), seen.Output!.Value.GetProperty("request").GetProperty("serviceRequestId").GetGuid()));
        Assert.Equal(["accepted"], await ListedAsync(workspace, tried.Subject, stay, dryRun: true));
        Assert.Equal(["paid"], await ListedAsync(workspace, tried.Subject, stay, dryRun: false));
    }

    [PostgresFact]
    public async Task Observing_ARequestSentAfterThatMoment_SeesNone()
    {
        var workspace = await SeedAsync();
        var stay = await StayAsync(workspace.Property);
        await JobAsync(stay, request =>
        {
            GoesOn(request, ServiceRequestStatus.Pagato);
            (request.CreatedAt, request.TakenAt) = (request.ScheduledStartUtc!.Value.AddHours(-3), request.ScheduledStartUtc!.Value.AddHours(-2));
        });

        var tried = Assert.Single(await TryAsync(workspace, Flow(Departed, Look)));

        Assert.Equal((AgentTrialOutcome.Ask, CleaningCaseCodes.NotRequested), (tried.Outcome, tried.ReasonCode));
        Assert.Null(StateOf(await CallAsync(workspace, tried.Subject, "cleaning.status", new { bookingId = stay.Id })));
        Assert.Empty(await ListedAsync(workspace, tried.Subject, stay, dryRun: true));
    }

    [PostgresFact]
    public async Task Observing_BeforeTheBackupTookTheJob_SeesTheSupplierThatWasAsked()
    {
        var workspace = await SeedAsync();
        var stay = await StayAsync(workspace.Property);
        var group = new ServiceRequestGroup { OrgId = workspace.OrgId, Phase = ServiceRequestGroupPhase.Closed, PrimaryDueAt = Now };
        var primary = await JobAsync(stay, request =>
        {
            GoesOn(request, ServiceRequestStatus.Annullato);
            request.TakenAt = null;
            group.ClosedAt = request.CancelledAt = request.ScheduledStartUtc!.Value.AddHours(-1);
            (request.CancelledBy, request.Group, request.GroupRole) = (ServiceRequestActorParty.System, group, ServiceRequestGroupRole.ReplacedPrimary);
        });
        await JobAsync(stay, request => (request.GroupId, request.GroupRole, request.TakenAt) = (group.Id, ServiceRequestGroupRole.PromotedBackup, group.ClosedAt));

        var tried = Assert.Single(await TryAsync(workspace, Flow(Departed, Look)));

        var seen = await CallAsync(workspace, tried.Subject, "cleaning.status", new { bookingId = stay.Id });
        Assert.Equal(("waiting", primary.Id), (StateOf(seen), seen.Output!.Value.GetProperty("request").GetProperty("serviceRequestId").GetGuid()));
        var listed = Assert.Single((await CallAsync(workspace, tried.Subject, "supplier.requests", new { bookingId = stay.Id })).Output!.Value.GetProperty("requests").EnumerateArray());
        Assert.Equal(("waiting", primary.Id), (listed.GetProperty("state").GetString(), listed.GetProperty("serviceRequestId").GetGuid()));
    }

    [PostgresTheory]
    [InlineData("tool")]
    [InlineData("script")]
    [InlineData("routine")]
    [InlineData("saved script")]
    public async Task Asking_ADepartedStay_StillSeesNobodyAsked(string how)
    {
        var workspace = await SeedAsync();
        var stay = await StayAsync(workspace.Property);
        await JobAsync(stay, request => GoesOn(request, ServiceRequestStatus.Pagato));
        AgentScriptDraft[] scripts = how.EndsWith("script", StringComparison.Ordinal)
            ? [new("chiede", "return { ok: true };", "Chiede la pulizia (TEST).", [SupplierRequestTool.Name])]
            : [];
        var asks = how switch
        {
            "tool" => new AgentFlowStep { Key = "chiede", Kind = AgentStepKind.Agent, AgentName = "Pulizie", Tools = [SupplierRequestTool.Name] },
            "routine" => new AgentFlowStep { Key = "chiede", Kind = AgentStepKind.Routine, Routine = (await RoutineAsync(workspace)).ToString() },
            _ => new AgentFlowStep { Key = "chiede", Kind = AgentStepKind.Script, Script = "chiede" },
        };
        if (how == "tool")
            Factory.Model.WillFinish(workspace.OrgId);
        var flow = Flow(Departed, Look, asks with { After = [Look.Key] });

        AgentTrialCase tried;
        if (how == "saved script")
        {
            tried = await InOrgAsync(workspace.OrgId, async services =>
            {
                var saved = await services.GetRequiredService<IAgentFlowService>().CreateAsync(
                    workspace.OrgId, workspace.OwnerId, new AgentFlowDraft("Chiede (TEST)", flow, AgentAutonomy.WithinLimits, Author: AgentVersionAuthor.Builder, Scripts: scripts), CancellationToken.None);
                return Assert.Single((await services.GetRequiredService<IAgentTrialService>().TryAsync(workspace.OrgId, workspace.OwnerId, saved.Flow.Id, stay.Id, CancellationToken.None)).Cases);
            });
        }
        else
        {
            tried = Assert.Single(await TryAsync(workspace, flow, scripts: scripts));
        }

        Assert.False(tried.Subject.OnlyObserved);
        Assert.NotEqual(CleaningCaseCodes.NotRequested, tried.ReasonCode);
        Assert.Null(StateOf(await CallAsync(workspace, tried.Subject, "cleaning.status", new { bookingId = stay.Id })));
        await Factory.WithDbAsync(async db => Assert.Equal(1, await db.ServiceRequests.IgnoreQueryFilters().CountAsync(request => request.BookingId == stay.Id)));
    }

    private static AgentFlowDefinition Flow(string start, params AgentFlowStep[] steps) => AgentFlowDefinition.Parse(Json("""
        {
          "schema": 2,
          "goal": { "text": "La casa è pulita (TEST)", "checks": ["steps.completed"] },
          "steps": [{ "key": "domanda", "kind": "confirm", "message": "Procedo?" }],
          "loop": { "kind": "delegated", "maxAiDecisions": 4, "maxRevisions": 1, "onTransientError": "retryOnce", "onFailure": "stop" },
          "limits": { "maxSteps": 12, "maxTokens": 60000, "maxAmount": 60, "currency": "EUR" },
          "ask": ["amount.over_limit"]
        }
        """)) with
    { Triggers = [new AgentFlowTrigger { Kind = AgentTriggerKind.Event, Event = start }], Steps = steps };

    private Task<IReadOnlyList<AgentTrialCase>> TryAsync(Workspace workspace, AgentFlowDefinition flow, string? userId = null, IReadOnlyList<Guid>? houses = null, IReadOnlyList<AgentScriptDraft>? scripts = null) =>
        InOrgAsync(workspace.OrgId, async services => (await services.GetRequiredService<IAgentTrialService>().TryDraftAsync(
            workspace.OrgId, userId ?? workspace.OwnerId, new AgentTrialDraft("Prova (TEST)", flow, scripts ?? [], PropertyIds: houses), CancellationToken.None)).Cases);

    private Task<AgentToolResult> CallAsync(Workspace workspace, AgentSubject subject, string tool, object input, bool dryRun = true, bool askedNow = false) =>
        InOrgAsync(workspace.OrgId, services => services.GetRequiredService<IAgentToolCatalog>().Find(tool)!.ExecuteAsync(
            new AgentToolCall(workspace.OrgId, workspace.OwnerId, null, "test:try", AgentJson.ToElement(input), dryRun) { AskedNow = askedNow }.About(subject), CancellationToken.None));

    private async Task<IReadOnlyList<string?>> ListedAsync(Workspace workspace, AgentSubject subject, Booking stay, bool dryRun) =>
    [
        .. (await CallAsync(workspace, subject, "supplier.requests", new { bookingId = stay.Id }, dryRun)).Output!.Value.GetProperty("requests").EnumerateArray()
            .Select(request => request.GetProperty("state").GetString()),
    ];

    private Task<bool?> CompletedAsync(Workspace workspace, AgentSubject subject, bool isTrial) =>
        InOrgAsync(workspace.OrgId, async services => (await services.GetRequiredService<IAgentGoalCheckCatalog>().Find(CleaningCompletedCheck.Name)!.EvaluateAsync(
            new AgentCheckContext(workspace.OrgId, subject, workspace.OwnerId, Now, Now.AddHours(4), DryRun: true) { IsTrial = isTrial }, CancellationToken.None)).Passed);

    private static string? StateOf(AgentToolResult result) =>
        result.Output!.Value.TryGetProperty("request", out var request) && request.ValueKind == JsonValueKind.Object ? request.GetProperty("state").GetString() : null;

    private static IEnumerable<Guid> JobsOf(IReadOnlyList<AgentTrialCase> cases) => cases.Select(tried => tried.Subject.Job()!.Value);

    private Task<Booking> StayAsync(Property house, int daysAgo = 8) => Factory.SeedBookingAsync(house, Now.Date.AddDays(-daysAgo));

    private async Task<Guid> RoutineAsync(Workspace workspace)
    {
        var routine = new Routine
        {
            OrgId = workspace.OrgId,
            Name = "Chiede la pulizia (TEST)",
            EventType = RoutineEventType.CheckoutOccurred,
            EventConfig = "{}",
            ConditionJson = "{}",
            ActionsJson = """[{"type":"CreateCleaningRequest","config":{}}]""",
            Active = false,
        };
        await Factory.WithDbAsync(async db =>
        {
            db.Routines.Add(routine);
            await db.SaveChangesAsync();
        });
        return routine.Id;
    }

    // Asked three days before the departure and accepted the day after: two days before the departure.
    private async Task<ServiceRequest> JobAsync(Booking stay, Action<ServiceRequest>? change = null)
    {
        var (_, supplier) = await SupplierCatalogTestData.SeedSupplierAsync(Factory);
        var departure = DateTime.SpecifyKind(stay.CheckOutDate.Date, DateTimeKind.Utc).AddHours(11);
        var job = new ServiceRequest
        {
            OrgId = stay.OrgId,
            BookingId = stay.Id,
            PropertyId = stay.PropertyId,
            SupplierOrgId = supplier,
            Category = ServiceCategories.Cleaning,
            Status = ServiceRequestStatus.PresoInCarico,
            CreatedAt = departure.AddDays(-3),
            UpdatedAt = departure.AddDays(-2),
            TakenAt = departure.AddDays(-2),
            QuotedAmountCents = 7000,
            EstimatedAmountCents = 7000,
            ScheduledStartUtc = departure,
            ScheduledEndUtc = departure.AddHours(2),
        };
        change?.Invoke(job);
        await Factory.WithDbAsync(async db =>
        {
            db.ServiceRequests.Add(job);
            await db.SaveChangesAsync();
        });
        return job;
    }

    private static void GoesOn(ServiceRequest job, ServiceRequestStatus status)
    {
        var later = job.ScheduledEndUtc!.Value.AddHours(3);
        (job.Status, job.UpdatedAt) = (status, later.AddDays(1));
        if (status == ServiceRequestStatus.Annullato)
            (job.CancelledAt, job.CancelledBy) = (later, ServiceRequestActorParty.Host);
        if (CleaningCaseRules.IsDone(status))
        {
            job.CompletedAt = later;
            job.WorkPhotosJson = ServiceRequestJson.Serialize([new ServiceRequestPhoto(Guid.NewGuid(), "test/after.jpg", later)]);
        }

        if (status == ServiceRequestStatus.Pagato)
            job.PaidAt = later.AddDays(1);
    }

    private async Task<DateTime> LateAsync(ServiceRequest job)
    {
        var at = job.ScheduledEndUtc!.Value.AddMinutes(65);
        await EventAsync(job, DomainEventType.CleaningCompletionEscalation, at);
        return at;
    }

    private Task EventAsync(ServiceRequest job, DomainEventType type, DateTime at) => Factory.WithDbAsync(async db =>
    {
        db.OutboxEvents.Add(new OutboxEvent { OrgId = job.OrgId, EventType = type, EntityId = job.Id, OccurredAt = at, DispatchedAt = at });
        await db.SaveChangesAsync();
    });
}
