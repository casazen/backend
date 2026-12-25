using System.Text.Json;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.ServiceRequests;
using Casazen.Core.Services;
using Casazen.Core.SupplierPayments;
using Casazen.Core.Suppliers;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Infrastructure.Agents.Services.Observability;
using Casazen.Infrastructure.Agents.Tools;
using Casazen.Infrastructure.Data;
using Casazen.Tests.Integration.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration.Agents;

/// <summary>«Pronto da pagare»: the agent looks at the finished work and leaves the payment to the person. No money moves here.</summary>
public sealed class SupplierPaymentPreparePostgresTests(AgentEngineFactory factory) : AgentEngineTestBase(factory)
{
    private const string Supplier = "Marco (TEST)";

    private const string InOrder = "3 foto su 3, lista completa, finita in orario";

    private static readonly DateTime Start = new(2026, 12, 24, 9, 0, 0, DateTimeKind.Utc);

    public static TheoryData<string, AgentStepOutcome, string> NothingToPrepare() => new()
    {
        { "held", AgentStepOutcome.Ok, SupplierPaymentCodes.StartsByItself },
        { "held, one photo missing", AgentStepOutcome.Ok, SupplierPaymentCodes.StartsByItselfToLook },
        { "processing", AgentStepOutcome.Ok, SupplierPaymentCodes.UnderWay },
        { "paid online", AgentStepOutcome.Ok, SupplierPaymentCodes.Paid },
        { "paid by hand", AgentStepOutcome.Ok, SupplierPaymentCodes.Paid },
        { "given back", AgentStepOutcome.Ok, SupplierPaymentCodes.GivenBack },
        { "disputed", AgentStepOutcome.Rejected, SupplierPaymentCodes.Disputed },
        { "amount to confirm", AgentStepOutcome.Rejected, SupplierPaymentCodes.AmountToConfirm },
        { "no amount", AgentStepOutcome.Rejected, SupplierPaymentCodes.NoAmount },
        { "not finished", AgentStepOutcome.Rejected, SupplierPaymentCodes.NotFinished },
    };

    [PostgresFact]
    public async Task Prepare_WorkInOrder_LeavesTheAmountAndTheOutcome()
    {
        var workspace = await SeedAsync();
        var job = await JobAsync(workspace);

        var result = await PrepareAsync(workspace, job);

        Assert.Equal((AgentStepOutcome.Ok, SupplierPaymentCodes.Ready), (result.Outcome, result.ReasonCode));
        var todo = Assert.Single(await TodosAsync(workspace));
        Assert.Equal(("SupplierPaymentReady", (ActivityAction?)ActivityAction.PaySupplier, "ServiceRequest", job, workspace.Property.Id), (todo.ActivityType, todo.Action, todo.EntityType, todo.EntityId!.Value, todo.PropertyId!.Value));
        Assert.Equal($"70,00 € a {Supplier} per la pulizia del 24 dicembre. Controllo superato: {InOrder}.", todo.Reason);
        Assert.Equal(todo.Id, result.Output!.Value.GetProperty("activityId").GetGuid());
        Assert.Equal([new AgentEvidence("payment", $"/app/short-rent/interventions/{job}")], result.Evidence!);
        Assert.Equal(("70,00 €", Supplier, InOrder), (result.Confirmation!.Facts["amount"], result.Confirmation.Facts["who"], result.Confirmation.Facts["proof"]));
        Assert.DoesNotContain("Marco", result.Output.Value.GetRawText(), StringComparison.Ordinal);
    }

    [PostgresFact]
    public async Task Prepare_MovesNoMoney()
    {
        var workspace = await SeedAsync();
        var job = await JobAsync(workspace);

        await PrepareAsync(workspace, job);

        await Factory.WithDbAsync(async db =>
        {
            var request = await db.ServiceRequests.IgnoreQueryFilters().AsNoTracking().SingleAsync(r => r.Id == job);
            Assert.Equal((ServiceRequestStatus.Completato, null, null), (request.Status, request.PaidAt, request.PaidBy));
            Assert.False(await db.ServiceRequestPayments.IgnoreQueryFilters().AnyAsync(p => p.ServiceRequestId == job));
        });
    }

    [PostgresFact]
    public async Task Prepare_SomethingMissing_StillLeavesTheChoiceToThePerson()
    {
        var workspace = await SeedAsync();
        var job = await JobAsync(workspace, request => request.WorkPhotosJson = Photos(before: 1, after: 1));

        var result = await PrepareAsync(workspace, job);

        Assert.Equal((AgentStepOutcome.Ok, SupplierPaymentCodes.ReadyToLook), (result.Outcome, result.ReasonCode));
        Assert.Equal($"70,00 € a {Supplier} per la pulizia del 24 dicembre. Da guardare: manca una foto. Decidi tu se pagare.", Assert.Single(await TodosAsync(workspace)).Reason);
    }

    [PostgresFact]
    public async Task Prepare_InEnglish_WritesInTheLanguageOfTheWorkspace()
    {
        var workspace = await SeedAsync();
        await Factory.WithDbAsync(async db =>
        {
            (await db.Orgs.IgnoreQueryFilters().SingleAsync(o => o.Id == workspace.OrgId)).DefaultLanguage = "en";
            await db.SaveChangesAsync();
        });

        await PrepareAsync(workspace, await JobAsync(workspace));

        var reason = Assert.Single(await TodosAsync(workspace)).Reason;
        Assert.StartsWith($"70.00 € to {Supplier} for the cleaning of 24 December.", reason, StringComparison.Ordinal);
        Assert.Contains("3 photos out of 3", reason, StringComparison.Ordinal);
    }

    [PostgresFact]
    public async Task Prepare_Again_IsTheSameThingToDoWithTheAmountOfToday()
    {
        var workspace = await SeedAsync();
        var job = await JobAsync(workspace);
        await PrepareAsync(workspace, job);
        var first = Assert.Single(await TodosAsync(workspace));

        await ChangeAsync(job, request => request.FinalAmountCents = 8250);
        await PrepareAsync(workspace, job);

        var second = Assert.Single(await TodosAsync(workspace));
        Assert.Equal(first.Id, second.Id);
        Assert.StartsWith($"82,50 € a {Supplier}", second.Reason, StringComparison.Ordinal);
    }

    [PostgresTheory]
    [MemberData(nameof(NothingToPrepare))]
    public async Task Prepare_WhenThereIsNothingToPayNow_SaysWhyAndLeavesNothing(string state, AgentStepOutcome outcome, string code)
    {
        var workspace = await SeedAsync();
        var job = await JobInAsync(workspace, state);

        var result = await PrepareAsync(workspace, job);

        Assert.Equal((outcome, code), (result.Outcome, result.ReasonCode));
        Assert.Empty(await TodosAsync(workspace));
    }

    // A card not charged yet waits for the person as cash does: the page of the job has «Paga» with the card.
    [PostgresTheory]
    [InlineData(ServicePaymentStatus.Requested)]
    [InlineData(ServicePaymentStatus.Failed)]
    public async Task Prepare_CardNotChargedYet_IsToPay(ServicePaymentStatus status)
    {
        var workspace = await SeedAsync();
        var job = await JobAsync(workspace);
        await PaymentAsync(workspace, job, status, 7350);

        Assert.Equal(SupplierPaymentCodes.Ready, (await PrepareAsync(workspace, job)).ReasonCode);

        Assert.StartsWith("73,50 €", Assert.Single(await TodosAsync(workspace)).Reason, StringComparison.Ordinal);
    }

    [PostgresFact]
    public async Task Prepare_OutOfReach_IsRefused()
    {
        var workspace = await SeedAsync();
        var stranger = await SeedAsync();
        var job = await JobAsync(workspace);
        var second = await Factory.SeedPropertyAsync(workspace.OwnerId);
        var helper = await OrgTeamHttp.AddMemberAsync(Factory, workspace.OrgId, OrgRole.Collaborator, ["short-rent"]);
        var accountant = await OrgTeamHttp.AddMemberAsync(Factory, workspace.OrgId, OrgRole.Accountant, ["short-rent"]);
        await Factory.WithDbAsync(async db =>
        {
            (await db.OrgMembers.IgnoreQueryFilters().SingleAsync(m => m.UserId == helper)).PropertyScope = PropertyScope.Selected;
            db.PropertyMemberAccesses.Add(new PropertyMemberAccess { OrgId = workspace.OrgId, UserId = helper, PropertyId = second.Id });
            await db.SaveChangesAsync();
        });

        var ofAnotherOrganization = await PrepareAsync(stranger, job);
        var ofAnotherHouse = await PrepareAsync(workspace, job, userId: helper);
        var outOfTheFlow = await PrepareAsync(workspace, job, houses: [second.Id]);
        var withoutPermission = await PrepareAsync(workspace, job, userId: accountant);

        Assert.All([ofAnotherOrganization, outOfTheFlow], result => Assert.Equal((AgentStepOutcome.Rejected, AgentReasons.ToolOutOfScope), (result.Outcome, result.ReasonCode)));
        Assert.All([ofAnotherHouse, withoutPermission], result => Assert.Equal((AgentStepOutcome.Rejected, AgentReasons.ToolForbidden), (result.Outcome, result.ReasonCode)));
        Assert.Empty(await TodosAsync(workspace));
        Assert.Empty(await TodosAsync(stranger));
    }

    [PostgresFact]
    public async Task Prepare_InATrial_WritesNothing_AndLooksAtThePastJobAsItWas()
    {
        var workspace = await SeedAsync();
        var job = await JobInAsync(workspace, "paid by hand");

        var result = await PrepareAsync(workspace, job, dryRun: true);

        Assert.Equal((AgentStepOutcome.Ok, SupplierPaymentCodes.Ready), (result.Outcome, result.ReasonCode));
        Assert.Empty(await TodosAsync(workspace));
    }

    [PostgresFact]
    public async Task ThingToDo_OnceThePersonHasPaid_GoesAway()
    {
        var workspace = await SeedAsync();
        var (paid, open) = (await JobAsync(workspace), await JobAsync(workspace));
        await PrepareAsync(workspace, paid);
        await PrepareAsync(workspace, open);
        using var client = Factory.CreateAuthenticatedClient(workspace.OwnerId, "PropertyOwner");
        Assert.Equal(2, await ReadyInTheListAsync(client));

        await ChangeAsync(paid, request => request.Status = ServiceRequestStatus.Pagato);

        Assert.Equal(1, await ReadyInTheListAsync(client));
        Assert.Equal(open, Assert.Single(await TodosAsync(workspace)).EntityId);
    }

    [PostgresFact]
    public async Task Flow_WhenAStayIsCleaned_LeavesThePaymentReadyWithoutTheAi()
    {
        var workspace = await SeedAsync();
        await PayAfterCheckAsync(workspace);
        var job = await JobAsync(workspace);

        var run = await FinishAsync(workspace, job, workspace.Booking.Id);

        Assert.Equal((AgentRunStatus.Done, 0), (run.Status, run.TokensUsed));
        var steps = await StepsAsync(run.Id);
        Assert.Equal([(PaySupplierAfterCheckFlow.CheckStep, SupplierPaymentCodes.WorkInOrder), (PaySupplierAfterCheckFlow.PrepareStep, SupplierPaymentCodes.Ready)], Acted(steps));
        Assert.Equal(SupplierPaymentPrepareTool.Name, steps.Single(step => step.StepKey == PaySupplierAfterCheckFlow.PrepareStep && step.Outcome == AgentStepOutcome.Ok).Tool);
        Assert.Equal(job, Assert.Single(await TodosAsync(workspace)).EntityId);
        Assert.DoesNotContain(Factory.Model.Requests, request => request.OrgId == workspace.OrgId);
    }

    [PostgresFact]
    public async Task Flow_ThatPreparesAPayment_IsNoActionOutsideTheFlow()
    {
        var workspace = await SeedAsync();
        await PayAfterCheckAsync(workspace);
        await FinishAsync(workspace, await JobAsync(workspace), workspace.Booking.Id);

        await InOrgAsync(workspace.OrgId, services => services.GetRequiredService<AgentWriteAudit>().RunAsync(CancellationToken.None));

        await Factory.WithDbAsync(async db =>
        {
            var row = Assert.Single(await db.AgentToolExecutions.IgnoreQueryFilters().AsNoTracking().Where(done => done.OrgId == workspace.OrgId).ToListAsync());
            Assert.Equal((SupplierPaymentPrepareTool.Name, (string?)null, true), (row.Tool, row.Violation, row.AuditedAt is not null));
        });
    }

    [PostgresFact]
    public async Task Flow_WhenSomethingIsMissing_TellsThePerson()
    {
        var workspace = await SeedAsync();
        await PayAfterCheckAsync(workspace);
        var job = await JobAsync(workspace, request => request.WorkPhotosJson = Photos(before: 1, after: 1));

        var run = await FinishAsync(workspace, job, workspace.Booking.Id);

        Assert.Equal(AgentRunStatus.Done, run.Status);
        Assert.Equal([(PaySupplierAfterCheckFlow.CheckStep, SupplierPaymentCodes.WorkToLook), (PaySupplierAfterCheckFlow.TellStep, SupplierPaymentCodes.ReadyToLook)], Acted(await StepsAsync(run.Id)));
        Assert.Contains("Da guardare: manca una foto.", Assert.Single(await TodosAsync(workspace)).Reason, StringComparison.Ordinal);
    }

    // The money leaves after an hour: who reads it the day after could no longer complain.
    [PostgresFact]
    public async Task Flow_WhenTheMoneyLeavesByItselfAndSomethingIsMissing_GoesToThePerson()
    {
        var workspace = await SeedAsync();
        await PayAfterCheckAsync(workspace);
        var job = await JobInAsync(workspace, "held, one photo missing");

        var run = await FinishAsync(workspace, job, workspace.Booking.Id);

        Assert.Equal((AgentRunStatus.HandedOver, SupplierPaymentCodes.StartsByItselfToLook), (run.Status, (await StepsAsync(run.Id))[^1].ReasonCode));
        Assert.Empty(await TodosAsync(workspace));
    }

    [PostgresFact]
    public async Task Flow_WhenTheMoneyLeavesByItself_HasNothingToDo()
    {
        var workspace = await SeedAsync();
        await PayAfterCheckAsync(workspace);
        var job = await JobInAsync(workspace, "held");

        var run = await FinishAsync(workspace, job, workspace.Booking.Id);

        Assert.Equal(AgentRunStatus.Done, run.Status);
        Assert.Equal([(PaySupplierAfterCheckFlow.CheckStep, SupplierPaymentCodes.WorkInOrder), (PaySupplierAfterCheckFlow.PrepareStep, SupplierPaymentCodes.StartsByItself)], Acted(await StepsAsync(run.Id)));
        Assert.Empty(await TodosAsync(workspace));
    }

    [PostgresFact]
    public async Task Flow_WhenTwoSuppliersWorkedForTheStay_PreparesBoth()
    {
        var workspace = await SeedAsync();
        await PayAfterCheckAsync(workspace);
        var first = await JobAsync(workspace);
        var second = await JobAsync(workspace);

        var run = await FinishAsync(workspace, second, workspace.Booking.Id);

        Assert.Equal(AgentRunStatus.Done, run.Status);
        Assert.Equal(new[] { first, second }.Order(), (await TodosAsync(workspace)).Select(todo => todo.EntityId!.Value).Order());
    }

    [PostgresFact]
    public async Task Flow_ForAJobOutsideOfAStay_IsAboutThatJob()
    {
        var workspace = await SeedAsync();
        await PayAfterCheckAsync(workspace);
        var job = await JobAsync(workspace, request => (request.BookingId, request.Category, request.ChecklistJson) = (null, ServiceCategories.Maintenance, "[]"));

        var run = await FinishAsync(workspace, job, bookingId: null);

        Assert.Equal((AgentRunStatus.Done, AgentSubjectTypes.ServiceRequest, job), (run.Status, run.SubjectType, run.SubjectId));
        Assert.Contains("per la manutenzione del 24 dicembre", Assert.Single(await TodosAsync(workspace)).Reason, StringComparison.Ordinal);
    }

    [PostgresFact]
    public async Task Flow_Tried_SaysWhatItWouldDoAndLeavesNothing()
    {
        var workspace = await SeedAsync();
        var flowId = await PayAfterCheckAsync(workspace);
        var ended = Now.AddDays(-1);
        await JobInAsync(workspace, "paid by hand", request => (request.CreatedAt, request.ScheduledStartUtc, request.ScheduledEndUtc, request.CompletedAt) = (ended.AddDays(-1), ended.AddHours(-2), ended, ended));

        var trial = await InOrgAsync(workspace.OrgId, services => services.GetRequiredService<IAgentTrialService>().TryAsync(workspace.OrgId, workspace.OwnerId, flowId, null, CancellationToken.None));

        Assert.Equal(AgentTrialOutcome.Ok, Assert.Single(trial.Cases).Outcome);
        Assert.Empty(await TodosAsync(workspace));
        Assert.DoesNotContain(Factory.Model.Requests, request => request.OrgId == workspace.OrgId);
    }

    private static (string, string)[] Acted(IEnumerable<AgentStep> steps) => [.. steps.Where(step => step.Outcome != AgentStepOutcome.Skipped || step.ReasonCode!.StartsWith("supplier.", StringComparison.Ordinal)).Select(step => (step.StepKey, step.ReasonCode!))];

    private static string Photos(int before, int after) => ServiceRequestJson.Serialize(
        Enumerable.Repeat(WorkPhotoPhase.Before, before).Concat(Enumerable.Repeat(WorkPhotoPhase.After, after)).Select((phase, i) => new ServiceRequestPhoto(Guid.NewGuid(), $"foto/{i}.jpg", Start.AddMinutes(i), phase)));

    private static string CheckedList() => ServiceRequestJson.Serialize(ServiceRequestJson.ReadChecklist(WorkChecklist.FixedFor(ServiceCategories.Cleaning)).Select(entry => entry with { DoneAt = Start }));

    private Task<Guid> PayAfterCheckAsync(Workspace workspace) => InOrgAsync(workspace.OrgId, async services =>
    {
        var flows = services.GetRequiredService<IAgentFlowService>();
        var definition = services.GetRequiredService<IAgentFlowTemplates>().DefinitionOf(PaySupplierAfterCheckFlow.Key, "it", null)!;
        var flow = await flows.CreateAsync(workspace.OrgId, workspace.OwnerId, new AgentFlowDraft("Paga il fornitore dopo il controllo", definition, AgentAutonomy.WithinLimits), CancellationToken.None);
        await flows.ActivateAsync(workspace.OrgId, workspace.OwnerId, flow.Flow.Id, CancellationToken.None);
        return flow.Flow.Id;
    });

    private async Task<AgentRun> FinishAsync(Workspace workspace, Guid job, Guid? bookingId)
    {
        await InOrgAsync(workspace.OrgId, async services =>
        {
            services.GetRequiredService<IDomainEventRecorder>().Record(
                DomainEventType.ServiceRequestCompleted, job, new { serviceRequestId = job, bookingId, propertyId = workspace.Property.Id }, orgId: workspace.OrgId);
            return await services.GetRequiredService<AppDbContext>().SaveChangesAsync();
        });
        await DispatchAsync();
        return await RunAsync(workspace, Assert.Single(await RunsOfAsync(workspace.OrgId)).Id);
    }

    private Task<AgentToolResult> PrepareAsync(Workspace workspace, Guid job, string? userId = null, IReadOnlyList<Guid>? houses = null, bool dryRun = false) =>
        InOrgAsync(workspace.OrgId, services => services.GetRequiredService<IAgentToolRunner>().RunAsync(
            SupplierPaymentPrepareTool.Name,
            new AgentToolCall(workspace.OrgId, userId ?? workspace.OwnerId, null, Guid.NewGuid().ToString("N"), AgentJson.ToElement(new { serviceRequestId = job }), dryRun),
            new AgentExecutionLimits(12, 60_000, null, "EUR", AgentAutonomy.WithinLimits, [SupplierPaymentPrepareTool.Name], houses),
            CancellationToken.None));

    private async Task<Guid> JobInAsync(Workspace workspace, string state, Action<ServiceRequest>? change = null)
    {
        var job = await JobAsync(workspace, request =>
        {
            change?.Invoke(request);
            switch (state)
            {
                case "held, one photo missing":
                    request.WorkPhotosJson = Photos(before: 1, after: 1);
                    break;
                case "paid by hand":
                    request.Status = ServiceRequestStatus.Pagato;
                    break;
                case "amount to confirm":
                    (request.FinalAmountCents, request.FinalAmountNeedsConfirmation) = (9000, true);
                    break;
                case "no amount":
                    request.QuotedAmountCents = null;
                    break;
                case "not finished":
                    (request.Status, request.CompletedAt) = (ServiceRequestStatus.InCorso, null);
                    break;
            }

            if (state.StartsWith("held", StringComparison.Ordinal))
                request.HostSurchargePercent = 5;
        });

        ServicePaymentStatus? payment = state switch
        {
            "held" or "held, one photo missing" or "disputed" => ServicePaymentStatus.Held,
            "processing" => ServicePaymentStatus.Processing,
            "paid online" => ServicePaymentStatus.Paid,
            "given back" => ServicePaymentStatus.Refunded,
            _ => null,
        };
        if (payment is { } status)
            await PaymentAsync(workspace, job, status, 7350, disputed: state == "disputed");
        return job;
    }

    private async Task<Guid> JobAsync(Workspace workspace, Action<ServiceRequest>? change = null)
    {
        var (_, supplier) = await SupplierCatalogTestData.SeedSupplierAsync(Factory);
        var request = new ServiceRequest
        {
            OrgId = workspace.OrgId,
            BookingId = workspace.Booking.Id,
            PropertyId = workspace.Property.Id,
            SupplierOrgId = supplier,
            Category = ServiceCategories.Cleaning,
            Status = ServiceRequestStatus.Completato,
            QuotedAmountCents = 7000,
            ScheduledStartUtc = Start,
            ScheduledEndUtc = Start.AddHours(2),
            CompletedAt = Start.AddHours(2),
            ChecklistJson = CheckedList(),
            WorkPhotosJson = Photos(before: 1, after: 2),
        };
        change?.Invoke(request);
        await Factory.WithDbAsync(async db =>
        {
            (await db.Orgs.IgnoreQueryFilters().SingleAsync(o => o.Id == supplier)).DisplayName = Supplier;
            db.ServiceRequests.Add(request);
            await db.SaveChangesAsync();
        });
        return request.Id;
    }

    private Task PaymentAsync(Workspace workspace, Guid job, ServicePaymentStatus status, int cents, bool disputed = false) => Factory.WithDbAsync(async db =>
    {
        var supplier = await db.ServiceRequests.IgnoreQueryFilters().Where(r => r.Id == job).Select(r => r.SupplierOrgId).SingleAsync();
        var payment = new ServiceRequestPayment { ServiceRequestId = job, SupplierOrgId = supplier, PayerOrgId = workspace.OrgId, AmountCents = cents, NetCents = cents, Status = status };
        if (status >= ServicePaymentStatus.Authorized)
            payment.FundsModel = ServiceFundsModel.PlatformHeld;
        if (status >= ServicePaymentStatus.Held)
            payment.CapturedAt = Start;
        if (status == ServicePaymentStatus.Released)
            (payment.StripeTransferId, payment.ReleasedAt) = ("tr_test", Start.AddHours(3));
        if (status is ServicePaymentStatus.Paid or ServicePaymentStatus.PartiallyRefunded or ServicePaymentStatus.Refunded)
            (payment.PaidAt, payment.PaidVia) = (Start.AddHours(3), ServicePaymentChannel.Stripe);
        db.ServiceRequestPayments.Add(payment);
        if (disputed)
        {
            db.ServicePaymentDisputes.Add(new ServicePaymentDispute
            {
                ServiceRequestPaymentId = payment.Id,
                ServiceRequestId = job,
                SupplierOrgId = supplier,
                SupplierReplyDueAt = Now.AddDays(1),
            });
        }

        await db.SaveChangesAsync();
    });

    private Task ChangeAsync(Guid job, Action<ServiceRequest> change) => Factory.WithDbAsync(async db =>
    {
        change(await db.ServiceRequests.IgnoreQueryFilters().SingleAsync(r => r.Id == job));
        await db.SaveChangesAsync();
    });

    private async Task<List<InternalActivity>> TodosAsync(Workspace workspace)
    {
        List<InternalActivity> todos = [];
        await Factory.WithDbAsync(async db => todos = await db.InternalActivities.IgnoreQueryFilters().AsNoTracking()
            .Where(a => a.OrgId == workspace.OrgId && a.ActivityType == nameof(ActivityType.SupplierPaymentReady) && a.CompletedAt == null).ToListAsync());
        return todos;
    }

    private static async Task<int> ReadyInTheListAsync(HttpClient client)
    {
        var list = await ReadAsync(await client.GetAsync("/api/me/activities"));
        return list.EnumerateArray().Count(item => item.GetProperty("activityType").GetString() == nameof(ActivityType.SupplierPaymentReady));
    }
}
