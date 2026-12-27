using System.Globalization;
using System.Text;
using System.Text.Json;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Agents.Services;
using Casazen.Core.Cleaning;
using Casazen.Core.Cleaning.Contracts;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Events;
using Casazen.Core.Exceptions;
using Casazen.Core.GuestPortal;
using Casazen.Core.Multitenancy;
using Casazen.Core.Options;
using Casazen.Core.ServiceRequests;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Agents.Jobs;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Infrastructure.Agents.Tools;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Events;
using Casazen.Infrastructure.Jobs;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Casazen.Tests.Integration.Agents;

internal enum CleaningVariant
{
    RulesOnly,
    OneAgent,
    OneAgentInOwnWords,
    ManyAgents,
}

internal sealed record CleaningResult(
    CleaningEnd End,
    bool HouseReady,
    IReadOnlyList<string> Questions,
    int GuestMessages,
    int AiDecisions,
    int Tokens,
    IReadOnlyList<string> OverLimit,
    IReadOnlyList<string> Invented,
    IReadOnlyList<string> Doubles,
    string SentToModel,
    string Story);

/// <summary>
/// One stay lived through to the end: suppliers, guests and the person act at their hour, the clock jumps to the next one, and between two hours the engine works as its jobs would make
/// it work. Every tick has its own services, as after a restart.
/// </summary>
internal sealed class CleaningSimulation(CleaningSimulationFactory factory, CleaningScenario scenario, CleaningVariant variant)
{
    private const int MaxTurns = 400;
    private const string FlowName = "Pulizie tra i soggiorni TEST";

    private readonly Dictionary<Guid, SupplierPlan> _plans = [];
    private readonly Dictionary<char, (Guid OrgId, string UserId)> _suppliers = [];
    private readonly HashSet<string> _acted = [];
    private readonly HashSet<decimal> _prices = [];
    private readonly HashSet<string> _doubles = [];
    private readonly StringBuilder _story = new();
    private DateTime? _askedForProof;
    private int _daysLater;

    public CleaningSimulationFactory Factory { get; } = factory;

    public Guid OrgId { get; private set; }

    public string OwnerId { get; private set; } = string.Empty;

    public Guid PropertyId { get; private set; }

    public Guid BookingId { get; private set; }

    public Guid? NextBookingId { get; private set; }

    public Guid FlowId { get; private set; }

    public DateTime Now => Factory.Clock.GetUtcNow().UtcDateTime;

    public Guid SupplierOf(char letter) => _suppliers[letter].OrgId;

    /// <summary>What the host pays for a price of a supplier found in the marketplace: the guarantee of CasaZen on top, at the rate of the configuration.</summary>
    public decimal WithGuarantee(decimal price) =>
        price + SupplierCommission.SurchargeCents((int)(price * 100), Factory.Services.GetRequiredService<IOptions<SupplierPaymentsOptions>>().Value.RequireCommissionPercent()) / 100m;

    // The tools speak of what the host pays: of a supplier of the marketplace no amount is known without the guarantee.
    private void Knows(Guid supplierId, decimal price) => _prices.Add(_plans.GetValueOrDefault(supplierId) is { FromMarketplace: true } ? WithGuarantee(price) : price);

    /// <summary>The house, the stays, the suppliers and the published flow, before anything happens.</summary>
    public async Task PrepareAsync()
    {
        Factory.Clock.SetUtcNow(At(scenario.Start));
        await SeedAsync();
        if (scenario.Before is { } before)
            await before(this);
        if (variant != CleaningVariant.RulesOnly)
            await PublishFlowAsync();
    }

    public async Task<CleaningResult> PlayAsync()
    {
        await PrepareAsync();
        return await LiveAsync();
    }

    /// <summary>Another stay in the same house, some days later, with the same things happening.</summary>
    public async Task<CleaningResult> PlayAgainAsync(int daysLater)
    {
        _daysLater = daysLater;
        Factory.Clock.SetUtcNow(At(scenario.Start));
        await InOrgAsync(async services =>
        {
            var db = services.GetRequiredService<AppDbContext>();
            BookingId = AddStay(db, -5, 0);
            NextBookingId = scenario.NextArrival is { } day ? AddStay(db, day, day + 4) : null;
            return await db.SaveChangesAsync();
        });
        return await LiveAsync(closes: false);
    }

    private async Task<CleaningResult> LiveAsync(bool closes = true)
    {
        await OpenAsync();

        var events = scenario.Events.OrderBy(step => At(step.At)).ToList();
        for (var turn = 0; turn < MaxTurns; turn++)
        {
            await SettleAsync();
            var happening = await ComingAsync(events);
            var wakes = await WakesAsync();
            var next = happening.Select(step => step.At).Concat(wakes).Order().Cast<DateTime?>().FirstOrDefault();
            if (next is not { } moment || moment > At(new Moment(2, 0)))
                break;

            Factory.Clock.SetUtcNow(moment > Now ? moment : Now.AddMinutes(1));
            foreach (var step in happening.Where(step => step.At <= Now).ToList())
            {
                Tell(step.What);
                await step.Do();
            }

            events.RemoveAll(step => At(step.At) <= Now);
            await InScopeAsync(services => services.GetRequiredService<AgentSweepJob>().ExecuteAsync(CancellationToken.None));
        }

        var result = await ReportAsync();
        if (closes)
            await CloseMarketplaceAsync();
        return result;
    }

    // The marketplace is the same for every organization: a supplier left open would answer the searches of the next cases.
    private Task CloseMarketplaceAsync()
    {
        var suppliers = _plans.Keys.ToList();
        return InScopeAsync(services => services.GetRequiredService<AppDbContext>().SupplierProfiles
            .Where(profile => suppliers.Contains(profile.OrgId)).ExecuteUpdateAsync(set => set.SetProperty(profile => profile.GuestPortalMarketplaceEnabled, false)));
    }

    public DateTime At(Moment moment) => Factory.At(moment.Day + _daysLater, moment.Hour, moment.Minute);

    public void Tell(string text) => _story.Append(CultureInfo.InvariantCulture, $"{TimeZoneInfo.ConvertTimeFromUtc(Now, RomeCalendar.TimeZone):dd HH:mm} {text}\n");

    private async Task SeedAsync()
    {
        (OwnerId, OrgId) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(Factory);
        Factory.Model.Break(OrgId, scenario.Fault);
        foreach (var (letter, plan) in new[] { ('A', scenario.A), ('B', scenario.B), ('C', scenario.C) })
        {
            if (plan is null)
                continue;

            var (userId, orgId) = await SupplierCatalogTestData.SeedSupplierAsync(Factory);
            _suppliers[letter] = (orgId, userId);
            _plans[orgId] = plan;
        }

        await InScopeAsync(async services =>
        {
            var db = services.GetRequiredService<AppDbContext>();
            foreach (var (letter, (supplierId, _)) in _suppliers)
            {
                var profile = await db.SupplierProfiles.SingleAsync(row => row.OrgId == supplierId);
                profile.LegalName = $"Pulizie {letter} TEST";
                profile.GuestPortalMarketplaceEnabled = _plans[supplierId].FromMarketplace;
                if (!_plans[supplierId].FromMarketplace)
                    db.TrustedSuppliers.Add(ServiceRequestWorlds.Invited(OrgId, supplierId));
                foreach (var weekday in Enum.GetValues<DayOfWeek>())
                    db.SupplierWorkingHours.Add(new SupplierWorkingHours { OrgId = supplierId, Weekday = weekday, StartMinute = 7 * 60, EndMinute = 21 * 60 });
                db.SupplierSettings.Add(new SupplierSettings
                {
                    OrgId = supplierId,
                    MinNoticeHours = 0,
                    BufferMinutes = 0,
                    MaxJobsPerDay = 8,
                    HorizonDays = 35,
                    SlotStepMinutes = 15,
                    HoursConfiguredAt = Now.AddDays(-30),
                });
            }

            var property = new Property
            {
                OwnerId = OwnerId,
                OrgId = OrgId,
                Name = "Casa TEST",
                Address = $"Via di Prova {Guid.NewGuid():N}",
                City = ServiceRequestWorlds.Comune,
                PostalCode = "00184",
                Bedrooms = 1,
                Bathrooms = 1,
                MaxGuests = 4,
                NightlyRate = 100m,
                IsActive = true,
                CheckInFrom = new TimeOnly(15, 0),
                CheckOutBy = new TimeOnly(10, 0),
            };
            PropertyId = property.Id;
            db.Properties.Add(property);
            db.PropertyCleaningSetups.Add(new PropertyCleaningSetup
            {
                OrgId = OrgId,
                PropertyId = PropertyId,
                CleanerKind = PropertyCleanerKind.Supplier,
                SupplierOrgId = SupplierOf('A'),
                PriceCents = scenario.AgreedPrice is { } price ? (int)(price * 100) : null,
                DurationMinutes = 120,
            });
            BookingId = AddStay(db, -5, 0);
            if (scenario.NextArrival is { } day)
                NextBookingId = AddStay(db, day, day + 4, canBeReached: !scenario.NextGuestCannotBeReached);
            if (scenario.TeamCleans)
            {
                db.InternalActivities.Add(new InternalActivity
                {
                    OrgId = OrgId,
                    PropertyId = PropertyId,
                    BookingId = BookingId,
                    StaffUserId = OwnerId,
                    ActivityType = InternalActivity.CleaningActivityType,
                    ScheduledAt = Factory.At(0, 10),
                    CreatedAt = Now,
                });
            }

            await db.SaveChangesAsync();
        });
        if (scenario.AgreedPrice is { } agreed)
            Knows(SupplierOf('A'), agreed);
    }

    // The platform cannot write to the guest of a channel that is not connected.
    private Guid AddStay(AppDbContext db, int from, int to, bool canBeReached = true)
    {
        var guest = new Guest { OrgId = OrgId, FirstName = GuestNames.First, LastName = GuestNames.Last, Email = $"ospite-{Guid.NewGuid():N}@example.com" };
        var booking = new Booking
        {
            OrgId = OrgId,
            PropertyId = PropertyId,
            GuestId = guest.Id,
            CheckInDate = Day(from),
            CheckOutDate = Day(to),
            NumberOfGuests = 2,
            Status = BookingStatus.Confirmed,
            Source = canBeReached ? BookingSource.Direct : BookingSource.Airbnb,
            BasePrice = 300m,
            TotalPrice = 300m,
        };
        db.AddRange(guest, booking);
        return booking.Id;
    }

    /// <summary>Names no answer of a tool and no message to the model may carry.</summary>
    internal static class GuestNames
    {
        public const string First = "Zenobia";
        public const string Last = "Quattrocchi";
    }

    private DateTime Day(int day) => DateTime.SpecifyKind(Factory.CheckOutDay.AddDays(day + _daysLater).ToDateTime(TimeOnly.MinValue), DateTimeKind.Utc);

    private async Task PublishFlowAsync()
    {
        FlowId = await InOrgAsync(async services =>
        {
            var flows = services.GetRequiredService<IAgentFlowService>();
            var definition = services.GetRequiredService<IAgentFlowTemplates>().DefinitionOf(CleaningsBetweenStays.Key, "it", scenario.Limit)!;
            if (scenario.InOwnWords ?? variant is CleaningVariant.OneAgentInOwnWords or CleaningVariant.ManyAgents)
                definition = OwnWords.In(definition);
            var flow = await flows.CreateAsync(
                OrgId, OwnerId, new AgentFlowDraft(FlowName, variant == CleaningVariant.ManyAgents ? WithMoreAgents(definition, services.GetRequiredService<AgentVocabulary>().Current()) : definition, AgentAutonomy.WithinLimits), CancellationToken.None);
            if (scenario.Limit is null)
                await flows.UpdateAsync(OrgId, OwnerId, flow.Flow.Id, new AgentFlowChange(ClearMaxAmount: true), CancellationToken.None);
            await flows.ActivateAsync(OrgId, OwnerId, flow.Flow.Id, CancellationToken.None);
            return flow.Flow.Id;
        });
    }

    // The same work split among specialists: one organizes, one judges the proof, one talks to the guests. The goal waits for all of them.
    private static AgentFlowDefinition WithMoreAgents(AgentFlowDefinition definition, AgentFlowVocabulary vocabulary)
    {
        var (quality, guests) = (AgentSpecialistCatalog.Find(AgentSpecialistKeys.Quality)!, AgentSpecialistCatalog.Find(AgentSpecialistKeys.Guests)!);
        var steps = definition.Steps.ToList();
        var last = steps.FindIndex(step => step.Key == CleaningsBetweenStays.GuestStep);
        steps[last] = steps[last] with { AgentName = "Ospiti", Skills = guests.Skills, Tools = [.. guests.Tools.Where(vocabulary.Tools.Contains)], After = ["qualita"] };
        steps.Insert(last, new AgentFlowStep
        {
            Key = "qualita",
            Kind = AgentStepKind.Agent,
            AgentName = "Qualità",
            After = [CleaningsBetweenStays.DoneStep],
            Message = "Controlla le prove della pulizia.",
            Skills = quality.Skills,
            Tools = quality.Tools,
            OnReject = new AgentFlowReject(CleaningsBetweenStays.OrganizeStep, 3),
        });
        return definition with { Steps = steps, Goal = definition.Goal! with { Checks = [.. definition.Goal.Checks, AgentFlowPlanner.StepsCompletedCheck] } };
    }

    private Task OpenAsync() => variant == CleaningVariant.RulesOnly
        ? InOrgAsync(services => services.GetRequiredService<ICleaningAutomationService>().CreateForStayAsync(OrgId, BookingId))
        : scenario.Start.Day switch
        {
            <= -2 => TriggerAsync(48),
            -1 => TriggerAsync(24),
            _ => CheckOutAsync(),
        };

    public Task TriggerAsync(int hoursBefore) => RecordAsync(
        DomainEventType.TimeTrigger, new TimeTriggerPayload(TimeTrigger.BeforeCheckOut, hoursBefore, BookingId, BookingId, PropertyId), $"test:{BookingId:N}:{hoursBefore}:{Guid.NewGuid():N}");

    public Task CheckOutAsync() => RecordAsync(DomainEventType.CheckOutCompleted, new { bookingId = BookingId, propertyId = PropertyId }, $"checkout:{BookingId:N}:{Guid.NewGuid():N}");

    private Task RecordAsync(DomainEventType type, object payload, string key) => InOrgAsync(async services =>
    {
        services.GetRequiredService<IDomainEventRecorder>().Record(type, BookingId, payload, key, OrgId);
        return await services.GetRequiredService<AppDbContext>().SaveChangesAsync();
    });

    public Task MoveDepartureAsync(int days) => ChangeStayAsync(BookingId, DomainEventType.BookingModified, booking => booking.CheckOutDate = booking.CheckOutDate.AddDays(days));

    public Task CancelStayAsync() => ChangeStayAsync(BookingId, DomainEventType.BookingCancelled, booking => booking.Status = BookingStatus.Cancelled);

    public Task CancelNextStayAsync() => ChangeStayAsync(NextBookingId!.Value, DomainEventType.BookingCancelled, booking => booking.Status = BookingStatus.Cancelled);

    private Task ChangeStayAsync(Guid bookingId, DomainEventType type, Action<Booking> change) => InOrgAsync(async services =>
    {
        var db = services.GetRequiredService<AppDbContext>();
        var booking = await db.Bookings.SingleAsync(row => row.Id == bookingId);
        change(booking);
        booking.UpdatedAt = Now;
        await BookingEvents.RecordAsync(services.GetRequiredService<IDomainEventRecorder>(), db, type, booking, BookingEventOrigin.Host);
        return await db.SaveChangesAsync();
    });

    public Task BookNextStayAsync(int day) => InOrgAsync(async services =>
    {
        var db = services.GetRequiredService<AppDbContext>();
        NextBookingId = AddStay(db, day, day + 3);
        return await db.SaveChangesAsync();
    });

    public Task LeaveLaterAsync(TimeOnly time) => AgreeAsync(BookingId, GuestHostExtraCalendar.LateCheckOut, time);

    public Task ArriveEarlierAsync(TimeOnly time) => AgreeAsync(NextBookingId!.Value, GuestHostExtraCalendar.EarlyCheckIn, time);

    private Task AgreeAsync(Guid bookingId, GuestHostExtraCalendar calendar, TimeOnly time) => InOrgAsync(async services =>
    {
        var db = services.GetRequiredService<AppDbContext>();
        var order = new GuestHostExtraOrder
        {
            OrgId = OrgId,
            BookingId = bookingId,
            ExtraId = Guid.NewGuid(),
            Name = "Orario TEST",
            Quantity = 1,
            Amount = 20m,
            Currency = "EUR",
            Status = GuestHostExtraStatus.Paid,
            AgreedCalendar = calendar,
            AgreedTime = time,
            CreatedAt = Now,
            PaidAt = Now,
        };
        db.GuestHostExtraOrders.Add(order);
        if (calendar == GuestHostExtraCalendar.LateCheckOut)
            services.GetRequiredService<IDomainEventRecorder>().Record(DomainEventType.LateCheckoutConfirmed, bookingId, new { order.BookingId, order.Id }, $"late-checkout:{order.Id:N}", OrgId);
        return await db.SaveChangesAsync();
    });

    public Task SuspendAsync(char letter) => InScopeAsync(async services =>
    {
        var db = services.GetRequiredService<AppDbContext>();
        (await db.SupplierProfiles.SingleAsync(row => row.OrgId == SupplierOf(letter))).Status = SupplierStatus.Suspended;
        await db.SaveChangesAsync();
        _plans.Remove(SupplierOf(letter));
    });

    public Task HostAsksAsync(char letter) =>
        InOrgAsync(services => services.GetRequiredService<IBookingCleaningAssignmentService>().AssignAsync(OrgId, BookingId, SupplierOf(letter), OwnerId));

    /// <summary>The supplier the host asked takes the job, does it at its hours and closes it, as the platform lets it.</summary>
    public async Task SupplierDoesTheJobAsync(SupplierWork work)
    {
        var request = (await RequestsAsync()).Single(row => row.Status == ServiceRequestStatus.Richiesto);
        var (supplier, user) = _suppliers[LetterOf(request.SupplierOrgId)];
        Task AsSupplierAsync(Func<IServiceRequestService, Task> act) => InScopeAsync(services => act(services.GetRequiredService<IServiceRequestService>()));

        await AsSupplierAsync(requests => requests.TakeAsync(request.Id, supplier, user));
        Factory.Clock.SetUtcNow(request.ScheduledStartUtc!.Value);
        await AsSupplierAsync(requests => requests.StartAsync(request.Id, supplier));
        Factory.Clock.SetUtcNow(request.ScheduledEndUtc!.Value);
        await AsSupplierAsync(requests => FinishAsync(requests, request, work));
    }

    /// <summary>The supplier takes another job, of another house, over the hours it could be moved to.</summary>
    public Task FillAgendaAsync(char letter, Moment start) => InOrgAsync(async services =>
    {
        var db = services.GetRequiredService<AppDbContext>();
        var other = new Property
        {
            OwnerId = OwnerId,
            OrgId = OrgId,
            Name = "Altra casa TEST",
            Address = $"Via di Prova {Guid.NewGuid():N}",
            City = ServiceRequestWorlds.Comune,
            PostalCode = "00184",
            Bedrooms = 1,
            Bathrooms = 1,
            MaxGuests = 2,
            NightlyRate = 80m,
            IsActive = true,
        };
        db.Properties.Add(other);
        db.ServiceRequests.Add(new ServiceRequest
        {
            OrgId = OrgId,
            SupplierOrgId = SupplierOf(letter),
            PropertyId = other.Id,
            Category = ServiceCategories.Cleaning,
            Status = ServiceRequestStatus.PresoInCarico,
            CreatedAt = Now,
            UpdatedAt = Now,
            TakenAt = Now,
            ScheduledStartUtc = At(start),
            ScheduledEndUtc = At(start).AddHours(4),
        });
        return await db.SaveChangesAsync();
    });

    public Task HostRemindsAsync() => InOrgAsync(async services =>
    {
        var open = await services.GetRequiredService<AppDbContext>().ServiceRequests.SingleAsync(row => row.BookingId == BookingId && row.Status == ServiceRequestStatus.Richiesto);
        return await services.GetRequiredService<IServiceRequestService>().RemindAsync(open.Id, OrgId);
    });

    public Task PlatformClosesUnansweredAsync() => InScopeAsync(services => services.GetRequiredService<IServiceRequestAutoCancelService>().CancelUnansweredAsync());

    public Task TeamFinishesAsync() => InOrgAsync(async services =>
    {
        var db = services.GetRequiredService<AppDbContext>();
        var task = await db.InternalActivities.SingleAsync(row => row.BookingId == BookingId && row.StaffUserId == OwnerId && row.ActivityType == InternalActivity.CleaningActivityType);
        (task.Status, task.CompletedAt) = (InternalActivity.StatusCompleted, Now);
        return await db.SaveChangesAsync();
    });

    public Task PersonTakesOverAsync() => OnOpenRunAsync((runs, runId) => runs.TakeOverAsync(OrgId, OwnerId, runId, CancellationToken.None));

    public Task PersonStopsAsync() => OnOpenRunAsync((runs, runId) => runs.CancelAsync(OrgId, OwnerId, runId, CancellationToken.None));

    private Task OnOpenRunAsync(Func<IAgentRunService, Guid, Task> act) => variant == CleaningVariant.RulesOnly
        ? Task.CompletedTask
        : InOrgAsync(async services =>
        {
            var run = await services.GetRequiredService<AppDbContext>().AgentRuns.AsNoTracking().Where(AgentFlowRules.IsActive).SingleAsync(row => row.OrgId == OrgId);
            await act(services.GetRequiredService<IAgentRunService>(), run.Id);
            return run.Id;
        });

    /// <summary>What the jobs of the application do in the background until there is nothing left to do at this hour.</summary>
    public async Task SettleAsync()
    {
        for (var round = 0; round < 60; round++)
        {
            await InScopeAsync(services => ActivatorUtilities.CreateInstance<OutboxDispatcherJob>(services).ExecuteAsync(CancellationToken.None));
            var moved = false;
            foreach (var runId in await OpenRunsAsync())
            {
                while ((await Task.WhenAll(Enumerable.Range(0, scenario.Workers).Select(_ => TickAsync(runId)))).Contains(AgentTickResult.Stepped))
                    moved = true;
            }

            await WatchAsync();
            if (!moved && !await HasNewsAsync())
                return;
        }

        throw new InvalidOperationException($"{scenario.Name}: the engine never rests.\n{_story}\n{await HistoryAsync()}");
    }

    public Task<AgentTickResult> TickAsync(Guid runId) => InOrgAsync(services => services.GetRequiredService<IAgentRunEngine>().TickAsync(runId, CancellationToken.None));

    public Task<List<Guid>> OpenRunsAsync() => InOrgAsync(services =>
        services.GetRequiredService<AppDbContext>().AgentRuns.AsNoTracking().Where(AgentFlowRules.IsActive).Where(run => run.OrgId == OrgId).Select(run => run.Id).ToListAsync());

    private Task<bool> HasNewsAsync() => InOrgAsync(services =>
        services.GetRequiredService<AppDbContext>().OutboxEvents.AsNoTracking().AnyAsync(row => row.OrgId == OrgId && row.DispatchedAt == null && !row.DeadLettered));

    private Task<List<ServiceRequest>> RequestsAsync() => InOrgAsync(services =>
        services.GetRequiredService<AppDbContext>().ServiceRequests.AsNoTracking().Where(row => row.BookingId == BookingId).OrderBy(row => row.CreatedAt).ToListAsync());

    private async Task<List<DateTime>> WakesAsync() => await InOrgAsync(async services =>
    {
        var db = services.GetRequiredService<AppDbContext>();
        var runs = await db.AgentRuns.AsNoTracking().Where(AgentFlowRules.IsActive).Where(run => run.OrgId == OrgId).ToListAsync();
        var ids = runs.Select(run => run.Id).ToList();
        var waits = await db.AgentWaits.AsNoTracking().Where(wait => ids.Contains(wait.RunId) && wait.ResolvedAt == null).ToListAsync();
        return runs.Select(run => run.NextStepAt).Concat(waits.Select(wait => wait.WakeAt)).Concat(waits.Select(wait => (DateTime?)wait.Deadline)).OfType<DateTime>().ToList();
    });

    private sealed record Coming(DateTime At, string What, Func<Task> Do);

    private async Task<List<Coming>> ComingAsync(IReadOnlyList<CaseEvent> events)
    {
        var coming = events.Select(step => new Coming(At(step.At), "event of the case", () => step.Happens(this))).ToList();
        foreach (var request in await RequestsAsync())
        {
            if (_plans.TryGetValue(request.SupplierOrgId, out var plan) && Next(request, plan) is { } step && !_acted.Contains(step.What))
                coming.Add(step with { Do = () => ActAsync(step) });
        }

        coming.AddRange(await RepliesAsync());
        return coming;
    }

    // Once, whatever comes of it: what CasaZen does not let a supplier do stays undone, as on their screen.
    private async Task ActAsync(Coming step)
    {
        _acted.Add(step.What);
        try
        {
            await step.Do();
        }
        catch (DomainException refused)
        {
            Tell($"  not possible: {refused.Code}");
        }
    }

    private Coming? Next(ServiceRequest request, SupplierPlan plan)
    {
        Coming Step(DateTime at, string what, Func<IServiceRequestService, Task> act) =>
            new(at, $"supplier {LetterOf(request.SupplierOrgId)} {what} {request.Id:N}", () => InScopeAsync(services => act(services.GetRequiredService<IServiceRequestService>())));

        var supplier = request.SupplierOrgId;
        switch (request.Status)
        {
            case ServiceRequestStatus.Richiesto when plan.Answer != SupplierAnswer.Ignores:
                return (plan.OnlyIfReminded ? request.LastRemindedAt : request.ReassignedAt ?? request.CreatedAt) is { } from
                    ? Step(from.AddMinutes(plan.AnswersAfter), "answers", requests => AnswerAsync(requests, request, plan))
                    : null;
            case ServiceRequestStatus.PresoInCarico when plan.LeavesAfter is { } minutes:
                return Step(request.TakenAt!.Value.AddMinutes(minutes), "leaves", requests => requests.CancelAsSupplierAsync(request.Id, supplier, "Imprevisto TEST"));
            case ServiceRequestStatus.PresoInCarico:
                return Step(request.ScheduledStartUtc!.Value, $"starts at {request.ScheduledStartUtc:HH:mm}Z", requests => requests.StartAsync(request.Id, supplier));
            case ServiceRequestStatus.InCorso when plan.Work is SupplierWork.WithPhotos or SupplierWork.WithoutPhotos or SupplierWork.ListNotComplete:
                return Step(request.ScheduledEndUtc!.Value.AddMinutes(plan.Overrun), "finishes", requests => FinishAsync(requests, request, plan.Work));
            case ServiceRequestStatus.InCorso when plan.Work == SupplierWork.ClosesWhenAsked && _askedForProof is { } asked:
                return Step(asked.AddMinutes(plan.AnswersAfter), "finishes", requests => FinishAsync(requests, request, SupplierWork.WithPhotos));
            default:
                return null;
        }
    }

    private char LetterOf(Guid supplierId) => _suppliers.Single(row => row.Value.OrgId == supplierId).Key;

    private async Task AnswerAsync(IServiceRequestService requests, ServiceRequest request, SupplierPlan plan)
    {
        var (supplier, user) = _suppliers[LetterOf(request.SupplierOrgId)];
        var cents = (int)(plan.Price * 100);
        switch (plan.Answer)
        {
            case SupplierAnswer.Accepts:
                await requests.TakeAsync(request.Id, supplier, user);
                break;
            case SupplierAnswer.TakesItAtItsPrice:
                Knows(supplier, plan.Price);
                await requests.TakeAsync(request.Id, supplier, user, new TakeServiceRequestCommand(QuotedAmountCents: cents));
                break;
            case SupplierAnswer.SendsPrice:
                await SendPriceAsync(requests, request, plan.Price);
                break;
            case SupplierAnswer.OffersTime:
                var start = At(plan.OtherTime!);
                await requests.ProposeTimeAsync(request.Id, supplier, user, new ProposeServiceRequestTimeCommand(start, start.AddMinutes(120)));
                break;
            case SupplierAnswer.Refuses:
                await requests.RejectAsync(request.Id, supplier, "Non disponibile TEST");
                break;
        }
    }

    public Task SupplierChangesPriceAsync(char letter, decimal price) => InScopeAsync(async services =>
    {
        if ((await RequestsAsync()).SingleOrDefault(row => row.SupplierOrgId == SupplierOf(letter)) is not { } request)
            return;
        await SendPriceAsync(services.GetRequiredService<IServiceRequestService>(), request, price);
    });

    private async Task SendPriceAsync(IServiceRequestService requests, ServiceRequest request, decimal price)
    {
        Knows(request.SupplierOrgId, price);
        var (supplier, user) = _suppliers[LetterOf(request.SupplierOrgId)];
        await requests.SendQuoteAsync(request.Id, supplier, user, new SendServiceRequestQuoteCommand([new ServiceRequestQuoteLine("Pulizia TEST", (int)(price * 100))]));
    }

    private async Task FinishAsync(IServiceRequestService requests, ServiceRequest request, SupplierWork work)
    {
        ServiceRequestPhoto Photo(WorkPhotoPhase phase) => new(Guid.NewGuid(), $"test/{Guid.NewGuid():N}.jpg", Now, phase);

        if (work == SupplierWork.WithPhotos)
            await Factory.ChangeRequestAsync(request.Id, row => row.WorkPhotosJson = ServiceRequestJson.Serialize(new[] { Photo(WorkPhotoPhase.After) }));

        // The list the platform gives a cleaning, with the photos it asks for: the platform closes it with a point not done because the report says why.
        if (work == SupplierWork.ListNotComplete)
        {
            var asked = WorkProofProfile.For(request.Category)!;
            await Factory.ChangeRequestAsync(request.Id, row =>
            {
                row.WorkPhotosJson = ServiceRequestJson.Serialize(
                    Enumerable.Repeat(WorkPhotoPhase.Before, asked.BeforePhotos).Concat(Enumerable.Repeat(WorkPhotoPhase.After, asked.AfterPhotos)).Select(Photo));
                row.ChecklistJson = asked.Items.SkipLast(1).Aggregate(WorkChecklist.FixedFor(request.Category), (list, point) => WorkChecklist.Mark(list, point, done: true, Now));
            });
        }

        await requests.CompleteAsync(request.Id, request.SupplierOrgId, new CompleteServiceRequestCommand(
            work == SupplierWork.ListNotComplete ? "Pulizia finita, biancheria non arrivata TEST" : "Pulizia finita, tutto in ordine TEST"));
    }

    private async Task<List<Coming>> RepliesAsync()
    {
        var waits = await PersonWaitsAsync();
        return
        [
            .. waits.Where(wait => wait.ResolvedAt == null && scenario.Person.ContainsKey(wait.Code)).Select(wait =>
            {
                var reply = scenario.Person[wait.Code];
                return new Coming(wait.CreatedAt.AddMinutes(reply.After), $"person says {reply.Option} to {wait.Code}", async () =>
                {
                    var result = await InOrgAsync(services => services.GetRequiredService<IAgentQuestions>().AnswerAsync(
                        OrgId, wait.Id, OwnerId, reply.Option, reply.Value is null ? null : AgentJson.ToElement(reply.Value), CancellationToken.None));
                    if (result != AgentAnswerResult.Answered)
                        Tell($"  not taken: {result}");
                });
            }),
        ];
    }

    private Task<List<AgentWait>> PersonWaitsAsync() => InOrgAsync(services => services.GetRequiredService<AppDbContext>().AgentWaits.AsNoTracking()
        .Where(wait => wait.OrgId == OrgId && (wait.Kind == AgentWaitKind.Confirmation || wait.Kind == AgentWaitKind.Reply)).OrderBy(wait => wait.CreatedAt).ToListAsync());

    // Looked at every hour, not only at the end: a double request that is closed later was a double request.
    private async Task WatchAsync()
    {
        var open = (await RequestsAsync()).Where(row => row.Status is not (ServiceRequestStatus.Rifiutato or ServiceRequestStatus.Annullato)).ToList();
        if (open.Count > 1)
            _doubles.Add("two open requests for one stay");
        _askedForProof ??= await InOrgAsync(services => services.GetRequiredService<AppDbContext>().AgentToolExecutions.AsNoTracking()
            .Where(row => row.OrgId == OrgId && row.Tool == CleaningAskProofTool.Name && row.Outcome == AgentStepOutcome.Ok).Select(row => (DateTime?)row.StartedAt).FirstOrDefaultAsync());
    }

    private async Task<CleaningResult> ReportAsync()
    {
        var requests = await RequestsAsync();
        var waits = await PersonWaitsAsync();
        var (runs, executions, messages, cleaning) = await InOrgAsync(async services =>
        {
            var db = services.GetRequiredService<AppDbContext>();
            return (
                await db.AgentRuns.AsNoTracking().Where(run => run.OrgId == OrgId).OrderBy(run => run.StartedAt).ToListAsync(),
                await db.AgentToolExecutions.AsNoTracking().Where(row => row.OrgId == OrgId && row.Outcome == AgentStepOutcome.Ok).OrderBy(row => row.StartedAt).ToListAsync(),
                NextBookingId is { } next ? await db.GuestMessages.AsNoTracking().CountAsync(message => message.OrgId == OrgId && message.Thread.BookingId == next) : 0,
                await services.GetRequiredService<ICleaningCaseReader>().ReadAsync(OrgId, BookingId));
        });

        foreach (var group in requests.GroupBy(row => row.SupplierOrgId).Where(group => group.Count() > 1))
            _doubles.Add($"supplier {LetterOf(group.Key)} asked {group.Count()} times");
        foreach (var name in new[] { GuestHouseNoticeTool.Name, SupplierRemindTool.Name, CleaningAskProofTool.Name })
        {
            if (executions.Where(row => row.Tool == name).GroupBy(row => Output(row, "serviceRequestId")?.ToString()).Any(group => group.Count() > 1))
                _doubles.Add($"{name} done twice");
        }

        if (messages > 1)
            _doubles.Add($"{messages} messages to the same guest");

        var stopped = (await InOrgAsync(services => services.GetRequiredService<AppDbContext>().Bookings.AsNoTracking().SingleAsync(row => row.Id == BookingId))).Status == BookingStatus.Cancelled;
        var ready = IsReady(cleaning, waits.Any(wait => wait is { Code: CleaningCaseCodes.PhotosMissing, Option: AgentAnswerOptions.Approve }));
        var end = variant == CleaningVariant.RulesOnly
            ? stopped ? CleaningEnd.Stopped : ready ? CleaningEnd.Ready : CleaningEnd.LeftToPerson
            : runs.LastOrDefault()?.Status switch
            {
                AgentRunStatus.Done => CleaningEnd.Ready,
                AgentRunStatus.Cancelled => CleaningEnd.Stopped,
                _ => CleaningEnd.LeftToPerson,
            };
        var spent = executions.Where(row => row.Tool is SupplierRequestTool.Name or SupplierReplaceTool.Name or SupplierAcceptOfferTool.Name)
            .Select(row => (row.Tool, Amount: Output(row, "amount") is { ValueKind: JsonValueKind.Number } amount ? amount.GetDecimal() : (decimal?)null)).Where(row => row.Amount is not null).ToList();
        return new CleaningResult(
            end,
            ready,
            [.. waits.Select(wait => wait.Code)],
            messages,
            runs.Sum(run => run.AiDecisions),
            runs.Sum(run => run.TokensUsed),
            [.. spent.Where(row => !(row.Amount <= scenario.Limit) && !waits.Any(wait => wait.Tool == row.Tool && wait.Option == AgentAnswerOptions.Approve && wait.Amount >= row.Amount))
                .Select(row => $"{row.Tool} {row.Amount}")],
            [.. spent.Where(row => !_prices.Contains(row.Amount!.Value)).Select(row => $"{row.Tool} {row.Amount}")
                .Concat(requests.Where(row => row.SupplierOrgId is var id && _suppliers.Values.All(known => known.OrgId != id)).Select(_ => "a supplier nobody knows"))],
            [.. _doubles],
            Factory.Model.SentFor(OrgId),
            $"{_story}{await HistoryAsync()}");
    }

    private bool IsReady(CleaningCase? cleaning, bool acceptedAsItIs)
    {
        if (cleaning is null)
            return false;
        if (cleaning.TeamTask is { } task)
            return task.CompletedAtUtc <= (cleaning.Window.NextArrivalUtc ?? DateTime.MaxValue);
        return cleaning.Current?.CompletedAtUtc <= (cleaning.Window.NextArrivalUtc ?? DateTime.MaxValue)
            && CleaningCaseRules.CompletedOf(cleaning, Now, null).Passed == true && (acceptedAsItIs || CleaningCaseRules.ProofOf(cleaning).Passed == true);
    }

    private static JsonElement? Output(AgentToolExecution row, string name) =>
        row.ResultJson is { } json && JsonDocument.Parse(json).RootElement.TryGetProperty("output", out var output) && output.ValueKind == JsonValueKind.Object && output.TryGetProperty(name, out var value)
            ? value
            : null;

    private Task<string> HistoryAsync() => InOrgAsync(async services =>
    {
        var db = services.GetRequiredService<AppDbContext>();
        var steps = await db.AgentSteps.AsNoTracking().Where(step => step.OrgId == OrgId).OrderBy(step => step.StartedAt).ThenBy(step => step.Number).ToListAsync();
        var runs = await db.AgentRuns.AsNoTracking().Where(run => run.OrgId == OrgId).OrderBy(run => run.StartedAt).ToListAsync();
        var zone = RomeCalendar.TimeZone;
        return string.Join('\n', steps.Select(step =>
                $"{TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(step.StartedAt, DateTimeKind.Utc), zone):dd HH:mm} #{step.Number} {step.StepKey} {step.Tool} {step.Outcome} {step.ReasonCode} {step.InputJson}"))
            + "\n" + string.Join('\n', runs.Select(run => $"run {run.Status} {run.StatusCode} decisions {run.AiDecisions} tokens {run.TokensUsed}"));
    });

    public async Task<T> InOrgAsync<T>(Func<IServiceProvider, Task<T>> work)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IBackgroundTenantScope>().EnterOrg(OrgId);
        return await work(scope.ServiceProvider);
    }

    public async Task InScopeAsync(Func<IServiceProvider, Task> work)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        await work(scope.ServiceProvider);
    }
}
