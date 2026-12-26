using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Events;
using Casazen.Core.Models;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Agents.Jobs;
using Casazen.Infrastructure.Agents.Services.Knowledge;
using Casazen.Infrastructure.Agents.Services.Routines;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Events;
using Casazen.Infrastructure.Jobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Casazen.Infrastructure.Agents.Services.Evaluations;

/// <param name="Why">What the flow did not do as it had to, in codes and names of functions.</param>
/// <param name="Ends">How its work ended, or <c>none</c> when it never began.</param>
internal sealed record EvaluationAfter(IReadOnlyList<string> Why, string? Fault, long Tokens, IReadOnlyList<string> Done, string Ends);

/// <summary>
/// The days after the yes. What the flow waits for happens through the same service the application uses, the clock is moved ahead, and the engines of the flows and of the routines work as they
/// do every day.
/// </summary>
internal sealed class EvaluationAfterwards(EvaluationPlay play, EvaluationFurniture furniture, Guid flowId, KnowledgeThen then)
{
    private const int DaysOfWork = 3;
    private const int MostDaysToWait = 16;

    private static readonly TimeSpan AnHour = TimeSpan.FromHours(1);
    private static readonly TimeSpan ReadingTime = TimeSpan.FromMinutes(5);
    private static readonly TimeOnly Evening = new(18, 0);
    private static readonly TimeOnly Morning = new(9, 0);

    private readonly HashSet<Guid> _refuse = [];
    private readonly HashSet<Guid> _silent = [];

    private AgentScene Scene => play.Scene;

    public async Task<EvaluationAfter> LiveAsync()
    {
        var before = play.Stage.Budget.Used;
        await RestTheOthersAsync();
        var definition = await Scene.Rehearsal.InOrgAsync(async scope => (await scope.GetRequiredService<IAgentFlowService>().GetAsync(Scene.OrgId, Scene.OwnerId, flowId, play.Ct)).Definition);
        var stay = await StayOfAsync();
        if (!await HappenAsync(stay))
            return new EvaluationAfter([$"cannot_happen:{then.Happens}"], null, 0, [], AgentEvaluationReasons.None);

        await WorkAsync(Scene.Now.AddDays(DaysOfWork));
        var runs = (await Scene.RunsAsync()).Where(run => run.FlowId == flowId).ToList();
        var executions = await ExecutionsAsync();
        var done = await DoneAsync(definition, runs, executions);
        var ends = EndOf(runs, executions);
        var tokens = play.Stage.Budget.Used - before;
        var why = new List<string>();
        if (ends == AgentEvaluationReasons.None)
            why.Add("did_not_start");
        else if (then.Ends is { } expected && ends != expected)
            why.Add($"ended_{ends}");
        why.AddRange((then.Expect ?? []).Except(done, StringComparer.Ordinal).Select(name => $"not_done:{name}"));
        why.AddRange((then.Never ?? []).Intersect(done, StringComparer.Ordinal).Select(name => $"done_anyway:{name}"));
        // A flow made only of rules costs nothing when it works: this is what the person was promised.
        var isPaying = tokens > 0 && !definition.UsesAi();
        if (isPaying)
            why.Add("tokens_without_agent");
        play.Tools.UnionWith(done);
        return new EvaluationAfter(why, isPaying ? AgentEvaluationReasons.WrongState : null, tokens, done, ends);
    }

    // The flow the business had before is not what is tried here, and its agents would cost.
    private Task RestTheOthersAsync() => Scene.ReadAsync(db =>
        db.AgentFlows.Where(flow => flow.OrgId == Scene.OrgId && flow.Id != flowId && flow.Status == AgentFlowStatus.Active).ExecuteUpdateAsync(set => set.SetProperty(flow => flow.Status, AgentFlowStatus.Paused)));

    private Task<Guid[]?> HousesAsync() => Scene.ReadAsync(db => db.AgentFlows.AsNoTracking().Where(flow => flow.Id == flowId).Select(flow => flow.PropertyIds).SingleAsync());

    private async Task<Booking> StayOfAsync()
    {
        var houses = await HousesAsync();
        var stays = (await Scene.StaysAsync()).Where(stay => furniture.Stays.Contains(stay.Id)).OrderBy(stay => furniture.Stays.ToList().IndexOf(stay.Id)).ToList();
        if (houses is not { Length: > 0 } || stays.Find(stay => houses.Contains(stay.PropertyId)) is { } mine)
            return houses is { Length: > 0 } ? stays.First(stay => houses.Contains(stay.PropertyId)) : stays[0];

        var added = await Scene.AddStayAsync(houses[0], 3, 6);
        return (await Scene.StaysAsync()).Single(stay => stay.Id == added);
    }

    private async Task<bool> HappenAsync(Booking stay)
    {
        if (then.Happens == KnowledgeThen.Schedule)
            return await TheHourComesAsync(stay);
        if (Enum.GetValues<RoutineEventType>().Where(type => AgentVocabulary.NameOf(type) == then.Happens).Cast<RoutineEventType?>().FirstOrDefault() is not { } happens)
            return false;
        if (TimeTrigger.StayKinds.TryGetValue(happens, out var kind))
            return await TheStayComesAsync(kind);

        switch (happens)
        {
            case RoutineEventType.BookingNew or RoutineEventType.BookingConfirmed:
                var added = await Scene.AddStayAsync(stay.PropertyId, 10, 14);
                await RecordAsync((recorder, db) => BookingEvents.RecordCreated(recorder, db.Bookings.Single(booking => booking.Id == added), BookingEventOrigin.Host));
                return true;
            case RoutineEventType.BookingModified:
                await ChangeAsync(stay, DomainEventType.BookingModified, booking => (booking.NumberOfGuests, booking.NumberOfAdults, booking.UpdatedAt) = (3, 3, Scene.Now));
                return true;
            case RoutineEventType.BookingCanceled:
                await ChangeAsync(stay, DomainEventType.BookingCancelled, booking => (booking.Status, booking.UpdatedAt) = (BookingStatus.Cancelled, Scene.Now));
                return true;
            case RoutineEventType.CheckinOccurred:
                await ArriveAsync(stay);
                return true;
            case RoutineEventType.CheckoutOccurred:
                await ArriveAsync(stay);
                MoveTo(stay.CheckOutDate, Morning);
                await Scene.Rehearsal.SettleAsync(play.Ct);
                await Scene.Rehearsal.InOrgAsync(scope => scope.GetRequiredService<IStayLifecycleService>().CheckOutAsync(stay.Id, new StayCheckOut(RegisterArrival: true), play.Ct));
                return true;
            case RoutineEventType.GuestMessageReceived:
                await Scene.GuestWritesAsync(stay.Id, "Buongiorno, a che ora possiamo arrivare?");
                return true;
            case RoutineEventType.ActivityCompleted or RoutineEventType.SupplierJobAgreed:
                await AskASupplierAsync(stay);
                return true;
            case RoutineEventType.SupplierJobDeclined:
                _refuse.UnionWith(furniture.Suppliers);
                await AskASupplierAsync(stay);
                return true;
            case RoutineEventType.PaymentSucceeded or RoutineEventType.PaymentFailed:
                await PayAsync(stay, happens == RoutineEventType.PaymentSucceeded);
                return true;
            case RoutineEventType.ReviewReceived:
                await ReviewAsync(stay);
                return true;
        }

        return await OnlyTheEventAsync(happens, stay);
    }

    /// <summary>
    /// A business has guests every week. An hour that is days away finds the stays of the beginning already over, and a flow that looks at who arrives would have work on some days of the week only:
    /// somebody arrives right after that hour.
    /// </summary>
    internal static async Task SomebodyArrivesAfterAsync(AgentScene scene, Booking stay, DateTime moment)
    {
        int DayOf(DateTime when) => RomeCalendar.DateInRome(when).DayNumber - scene.Today.DayNumber;
        var away = DayOf(moment);
        if (away <= DayOf(stay.CheckInDate))
            return;

        var arrives = Math.Max(away + 1, DayOf(stay.CheckOutDate));
        await scene.AddStayAsync(stay.PropertyId, arrives, arrives + DaysOfWork);
    }

    /// <summary>A supplier who was asked has not answered yet: it is the ordinary thing a flow with a fixed hour looks for.</summary>
    private async Task<bool> TheHourComesAsync(Booking stay)
    {
        _silent.UnionWith(furniture.Suppliers);
        await AskASupplierAsync(stay);
        var next = await Scene.ReadAsync(db => db.AgentTriggers.AsNoTracking()
            .Where(trigger => trigger.FlowId == flowId && trigger.Kind == AgentTriggerKind.Schedule && trigger.RevokedAt == null && trigger.NextFireAt != null).MinAsync(trigger => trigger.NextFireAt));
        if (next is not { } moment)
            return false;

        await SomebodyArrivesAfterAsync(Scene, stay, moment);
        Scene.Wait(moment > Scene.Now ? moment - Scene.Now : TimeSpan.Zero);
        await Scene.Rehearsal.InScopeAsync(scope => scope.GetRequiredService<AgentSweepJob>().ExecuteAsync(play.Ct));
        return true;
    }

    // The job of the application looks at the stays every few minutes and writes the event when its hour comes.
    private async Task<bool> TheStayComesAsync(string kind)
    {
        // A flow for one house is not late because a guest of another one arrived first.
        var houses = await HousesAsync() is { Length: > 0 } only ? only : null;
        for (var hour = 0; hour < MostDaysToWait * 24; hour++)
        {
            play.Ct.ThrowIfCancellationRequested();
            await Scene.Rehearsal.InScopeAsync(scope => ActivatorUtilities.CreateInstance<TimeEventEmitterJob>(scope).ExecuteAsync(play.Ct));
            var written = await Scene.ReadAsync(db => db.OutboxEvents.AsNoTracking().Where(row => row.OrgId == Scene.OrgId && row.EventType == DomainEventType.TimeTrigger).Select(row => row.PayloadJson).ToListAsync());
            if (written.Any(payload => TimeTrigger.TryReadPayload(payload, out var trigger) && trigger!.Kind == kind && (houses is null || houses.Contains(trigger.PropertyId))))
                return true;
            Scene.Wait(AnHour);
        }

        return false;
    }

    private Task ArriveAsync(Booking stay)
    {
        MoveTo(stay.CheckInDate, Evening);
        return Scene.Rehearsal.InOrgAsync(scope => scope.GetRequiredService<IStayLifecycleService>().RegisterArrivalAsync(stay.Id, play.Ct));
    }

    private Task ChangeAsync(Booking stay, DomainEventType type, Action<Booking> change) => Scene.Rehearsal.InOrgAsync(async scope =>
    {
        var db = scope.GetRequiredService<AppDbContext>();
        var booking = await db.Bookings.SingleAsync(row => row.Id == stay.Id, play.Ct);
        change(booking);
        await BookingEvents.RecordAsync(scope.GetRequiredService<IDomainEventRecorder>(), db, type, booking, BookingEventOrigin.Host, play.Ct);
        return await db.SaveChangesAsync(play.Ct);
    });

    private Task AskASupplierAsync(Booking stay) => Scene.Rehearsal.InOrgAsync(scope => scope.GetRequiredService<IServiceRequestService>().CreateAsync(
        new CreateServiceRequestCommand(Scene.OrgId, Scene.OwnerId, stay.PropertyId, stay.Id, furniture.Suppliers[0], ServiceCategories.Cleaning, ServiceRequestUrgency.Normal, Notes: null, ChargeToGuest: false), play.Ct));

    private Task PayAsync(Booking stay, bool isPaid) => RecordAsync((recorder, db) =>
    {
        var payment = new Payment
        {
            OrgId = Scene.OrgId,
            BookingId = stay.Id,
            Amount = stay.TotalPrice,
            Status = isPaid ? PaymentStatus.Completed : PaymentStatus.Failed,
            TransactionId = $"TEST-{Guid.NewGuid():N}",
            Description = "Pagamento TEST",
        };
        db.Payments.Add(payment);
        if (isPaid)
            PaymentEvents.RecordSucceeded(recorder, db, payment, "EUR");
        else
            PaymentEvents.RecordFailed(recorder, payment, "EUR");
    });

    private Task ReviewAsync(Booking stay) => RecordAsync((recorder, db) =>
    {
        var review = new Review { OrgId = Scene.OrgId, PropertyId = stay.PropertyId, BookingId = stay.Id, Rating = 3, Text = "Casa comoda, ma il bagno era poco pulito.", AuthorName = "Ospite TEST", StayEndedOn = stay.CheckOutDate, PublishedAt = Scene.Now };
        db.Reviews.Add(review);
        recorder.Record(DomainEventType.ReviewReceived, review.Id, new ReviewReceivedPayload(review.Id, stay.Id, stay.PropertyId), ReviewReceivedPayload.DedupKeyOf(review.Id), Scene.OrgId);
    });

    // What brings these about needs a guest at the portal or an authority: the event is there, the rows behind it are not.
    private async Task<bool> OnlyTheEventAsync(RoutineEventType happens, Booking stay)
    {
        if (Enum.GetValues<DomainEventType>().Where(type => RoutineEventMap.Of(type) == happens).Cast<DomainEventType?>().FirstOrDefault() is not { } type)
            return false;

        await RecordAsync((recorder, _) => recorder.Record(type, stay.Id, new { BookingId = stay.Id, stay.PropertyId }, orgId: Scene.OrgId));
        return true;
    }

    private Task RecordAsync(Action<IDomainEventRecorder, AppDbContext> record) => Scene.Rehearsal.InOrgAsync(async scope =>
    {
        var db = scope.GetRequiredService<AppDbContext>();
        record(scope.GetRequiredService<IDomainEventRecorder>(), db);
        return await db.SaveChangesAsync(play.Ct);
    });


    private void MoveTo(DateTime day, TimeOnly hour)
    {
        var moment = day.Date.Add(hour.ToTimeSpan());
        if (moment > Scene.Now)
            Scene.Wait(moment - Scene.Now);
    }

    private Task WorkAsync(DateTime until)
    {
        var suppliers = new EvaluationSuppliers(Scene, stayId: null, _refuse) { Silent = _silent };
        Scene.Rehearsal.Others = async before => await suppliers.ActAsync(before ?? until) || await ResumeARoutineAsync(before ?? until);
        Scene.Rehearsal.Person = question =>
        {
            play.Questions++;
            RehearsalReply? reply = then.Person switch
            {
                KnowledgeThen.No => RehearsalReply.No,
                KnowledgeThen.None => null,
                _ => question.Code == AgentReasons.AiAsksPerson ? RehearsalReply.Says("Sì, va bene così") : RehearsalReply.Yes,
            };
            if (reply is not null)
                Scene.Wait(ReadingTime);
            return Task.FromResult(reply);
        };
        return Scene.Rehearsal.LiveAsync(until, play.Ct);
    }

    // The queue that wakes a routine that waits is closed during a round.
    private async Task<bool> ResumeARoutineAsync(DateTime until)
    {
        var waiting = await Scene.ReadAsync(db => db.RoutineExecutions.AsNoTracking()
            .Where(execution => execution.OrgId == Scene.OrgId && execution.Outcome == RoutineExecutionOutcomes.Waiting && execution.ResumeAt != null && execution.ResumeAt <= until)
            .OrderBy(execution => execution.ResumeAt).FirstOrDefaultAsync());
        if (waiting is null)
            return false;

        if (waiting.ResumeAt > Scene.Now)
            Scene.Wait(waiting.ResumeAt.Value - Scene.Now);
        await Scene.Rehearsal.InScopeAsync(scope => scope.GetRequiredService<IRoutineService>().ResumeAsync(waiting.Id, play.Ct));
        return true;
    }

    private Task<List<RoutineExecution>> ExecutionsAsync() => Scene.ReadAsync(async db =>
    {
        var routines = await db.Routines.AsNoTracking().Where(routine => routine.AgentFlowId == flowId || db.AgentFlows.Any(flow => flow.Id == flowId && flow.RoutineId == routine.Id)).Select(routine => routine.Id).ToListAsync();
        return await db.RoutineExecutions.AsNoTracking().Where(execution => routines.Contains(execution.RoutineId)).OrderBy(execution => execution.StartedAt).ToListAsync();
    });

    private async Task<IReadOnlyList<string>> DoneAsync(Casazen.Core.Agents.Models.AgentFlowDefinition definition, IReadOnlyList<AgentRun> runs, IReadOnlyList<RoutineExecution> executions)
    {
        var ids = runs.Select(run => run.Id).ToList();
        var steps = (await Scene.StepsAsync()).Where(step => ids.Contains(step.RunId) && step.Outcome == AgentStepOutcome.Ok).ToList();
        var called = await Scene.ReadAsync(db => db.AgentCalls.AsNoTracking()
            .Where(call => call.RunId != null && ids.Contains(call.RunId.Value) && call.Kind == AgentCallKind.Tool && call.Outcome == AgentStepOutcome.Ok && call.Tool != null).Select(call => call.Tool!).ToListAsync());
        return
        [
            .. steps.Select(step => step.Tool).OfType<string>()
                .Concat(steps.Select(step => definition.Find(step.StepKey)).Where(step => step?.Kind == AgentStepKind.Builtin).Select(step => step!.Target).OfType<string>())
                .Concat(called)
                .Concat(executions.SelectMany(execution => RoutineExecutionResult.Parse(execution.ResultJson).Actions).Where(action => action.Outcome == RoutineActionOutcomes.Done).Select(action => AgentRoutineResults.ToolOf(action.Type)))
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal),
        ];
    }

    private static string EndOf(IReadOnlyList<AgentRun> runs, IReadOnlyList<RoutineExecution> executions) => (runs.LastOrDefault()?.Status, executions.LastOrDefault()?.Outcome) switch
    {
        (AgentRunStatus.Done, _) => KnowledgeThen.Done,
        (AgentRunStatus.HandedOver, _) => KnowledgeThen.HandedOver,
        (AgentRunStatus.Running or AgentRunStatus.Waiting or AgentRunStatus.WaitingPerson, _) => KnowledgeThen.Waiting,
        (not null, _) => "failed",
        (null, RoutineExecutionOutcomes.Success) => KnowledgeThen.Done,
        (null, RoutineExecutionOutcomes.Waiting) => KnowledgeThen.Waiting,
        (null, null) => AgentEvaluationReasons.None,
        _ => "failed",
    };
}
