using System.Globalization;
using System.Net;
using System.Text;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.GuestPortal;
using Casazen.Core.GuestPortal.Contracts;
using Casazen.Core.Multitenancy;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Agents.Jobs;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Jobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration.Agents.Stays;

internal enum GuestReaction
{
    Accepts,
    AcceptsTwiceAtOnce,
    Declines,
    Ignores,
}

/// <summary>What the person answers to a question: words, a yes or a no. <c>null</c> leaves the question open.</summary>
internal sealed record PersonReply(string Option, string? Words = null)
{
    /// <summary>What the person writes to the guest with their own hands before they answer CasaZen.</summary>
    public string? ToGuest { get; init; }

    /// <summary>What changes between the question and its answer.</summary>
    public Func<StaySimulation, Task>? Meanwhile { get; init; }

    public static PersonReply Yes { get; } = new(AgentAnswerOptions.Approve);

    public static PersonReply No { get; } = new(AgentAnswerOptions.Reject);

    public static PersonReply Says(string words) => new(AgentAnswerOptions.Approve, words);
}

internal sealed record PersonQuestion(string Code, string Text, string Raw);

/// <summary>
/// One organization that lives through a case: a guest writes in the portal, the person answers what is asked, the clock jumps to the next hour that matters, and in between the engine
/// works as its jobs would make it work. Every step has its own services, as after a restart.
/// </summary>
internal sealed class StaySimulation(StaySimulationFactory factory)
{
    public const string GuestFirstName = "Zenobia";
    public const string GuestLastName = "Quattrocchi";
    public const string GuestPhone = "+39 333 0001122";

    public const int Arrival = 10;
    public const int Nights = 3;

    private const int MaxTurns = 200;

    private readonly HashSet<Guid> _left = [];
    private readonly StringBuilder _story = new();

    public StaySimulationFactory Factory { get; } = factory;

    public Guid OrgId { get; private set; }

    public string OwnerId { get; private set; } = string.Empty;

    public Guid HouseId { get; private set; }

    public Guid StayId { get; private set; }

    public Guid FlowId { get; private set; }

    public string GuestEmail { get; } = $"zenobia-{Guid.NewGuid():N}@example.com";

    public Func<PersonQuestion, PersonReply?> Person { get; set; } = _ => null;

    /// <summary>What happens after the offer is made and before the guest answers it.</summary>
    public Func<StaySimulation, Task>? BeforeTheAnswer { get; set; }

    public GuestReaction Guest { get; set; } = GuestReaction.Accepts;

    public List<PersonQuestion> Questions { get; } = [];

    public List<HttpStatusCode> GuestAnswers { get; } = [];

    public DateTime Now => Factory.Clock.GetUtcNow().UtcDateTime;

    public string Story => _story.ToString();

    public DateOnly Day(int day) => Factory.Today.AddDays(day);

    public string Date(int day) => Day(day).ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);

    public void Tell(string text) => _story.Append(CultureInfo.InvariantCulture, $"{TimeZoneInfo.ConvertTimeFromUtc(Now, RomeCalendar.TimeZone):dd HH:mm} {text}\n");

    public async Task BeginAsync(ProviderFault fault, Action<Property>? house = null)
    {
        Factory.Clock.SetUtcNow(Factory.At(0, 10));
        Factory.Provider.Begin(StayPolicies.For(fault), fault);
        (OwnerId, OrgId) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(Factory);
        await InDbAsync(async db =>
        {
            CommercialTestWorkspace.Activate(await db.Orgs.SingleAsync(org => org.Id == OrgId), "ai");
            await db.SaveChangesAsync();
            // The clock goes back to the same day for every case: together they would spend the month of the whole platform.
            await db.PlatformAiBudgets.ExecuteUpdateAsync(set => set.SetProperty(budget => budget.TokensUsedThisMonth, 0L));
        });
        HouseId = await AddHouseAsync("Casa Limone", house);
    }

    public async Task<Guid> AddHouseAsync(string name, Action<Property>? change = null)
    {
        var property = new Property
        {
            OwnerId = OwnerId,
            OrgId = OrgId,
            Name = name,
            Address = $"Via di Prova {Guid.NewGuid():N}",
            City = "Trento",
            PostalCode = "38122",
            Bedrooms = 2,
            Bathrooms = 1,
            MaxGuests = 4,
            NightlyRate = 100m,
            IsActive = true,
            CheckInFrom = new TimeOnly(15, 0),
            CheckOutBy = new TimeOnly(10, 0),
        };
        change?.Invoke(property);
        await InDbAsync(db =>
        {
            db.Properties.Add(property);
            return db.SaveChangesAsync();
        });
        return property.Id;
    }

    /// <summary>The stay of the case, priced as CasaZen prices it.</summary>
    public async Task AddGuestStayAsync(Action<Booking>? change = null, int arrival = Arrival, int nights = Nights) =>
        StayId = await AddStayAsync(HouseId, arrival, arrival + nights, booking =>
        {
            booking.Guest.FirstName = GuestFirstName;
            booking.Guest.LastName = GuestLastName;
            booking.Guest.Email = GuestEmail;
            booking.Guest.PhoneNumber = GuestPhone;
            change?.Invoke(booking);
        });

    public async Task<Guid> AddStayAsync(Guid houseId, int from, int to, Action<Booking>? change = null)
    {
        var guest = new Guest { OrgId = OrgId, FirstName = "Altro", LastName = "Ospite", Email = $"altro-{Guid.NewGuid():N}@example.com" };
        var booking = new Booking
        {
            OrgId = OrgId,
            PropertyId = houseId,
            GuestId = guest.Id,
            Guest = guest,
            CheckInDate = Utc(from),
            CheckOutDate = Utc(to),
            NumberOfGuests = 2,
            NumberOfAdults = 2,
            Status = BookingStatus.Confirmed,
            Source = BookingSource.Direct,
            ConfirmedAt = Now,
        };
        change?.Invoke(booking);
        await InOrgAsync(async services =>
        {
            var db = services.GetRequiredService<AppDbContext>();
            var house = await db.Properties.AsNoTracking().SingleAsync(row => row.Id == houseId);
            var price = await services.GetRequiredService<IBookingService>().PriceHostStayAsync(
                house, booking.CheckInDate, booking.CheckOutDate, booking.NumberOfGuests - booking.NumberOfChildren, booking.NumberOfChildren,
                [.. Enumerable.Repeat(8, booking.NumberOfChildren)]);
            (booking.BasePrice, booking.CleaningFee, booking.TouristTax, booking.TouristTaxAmount) = (price.Lodging.NetTotal, price.CleaningFee, price.TouristTax.AmountOrZero, price.TouristTax.AmountOrZero);
            booking.TotalPrice = price.TotalPrice;
            db.Bookings.Add(booking);
            return await db.SaveChangesAsync();
        });
        return booking.Id;
    }

    public Task BlockNightsAsync(int from, int to) => InDbAsync(async db =>
    {
        var feed = new PropertyICalFeed { OrgId = OrgId, PropertyId = HouseId, Channel = ICalFeedChannel.Airbnb, ImportUrl = $"https://ical.example/{Guid.NewGuid():N}.ics" };
        db.Add(feed);
        db.CalendarBlocks.Add(new CalendarBlock
        {
            OrgId = OrgId,
            PropertyId = HouseId,
            StartUtc = Utc(from),
            EndUtc = Utc(to),
            Source = CalendarBlockSource.ICalImport,
            FeedId = feed.Id,
            ExternalUid = $"{Guid.NewGuid():N}@airbnb.com",
        });
        await db.SaveChangesAsync();
    });

    public Task ChangeHouseAsync(Action<Property> change) => InDbAsync(async db =>
    {
        change(await db.Properties.SingleAsync(row => row.Id == HouseId));
        await db.SaveChangesAsync();
    });

    public Task WriteGuideAsync(GuestHouseGuide guide) => InOrgAsync(async services =>
        await services.GetRequiredService<IGuestHouseGuideWriter>().SaveTextAsync(OrgId, HouseId, _ => guide, CancellationToken.None));

    public Task<GuestHouseGuide> GuideAsync() => InOrgAsync(async services =>
        (await services.GetRequiredService<IGuestHouseGuideWriter>().ReadAsync(OrgId, HouseId, CancellationToken.None))!);

    public async Task PublishAsync(AgentFlowDefinition definition, decimal? limit = null) => FlowId = await InOrgAsync(async services =>
    {
        var flows = services.GetRequiredService<IAgentFlowService>();
        var flow = await flows.CreateAsync(OrgId, OwnerId, new AgentFlowDraft($"Flusso TEST {Guid.NewGuid():N}", definition, AgentAutonomy.WithinLimits), CancellationToken.None);
        if (limit is null)
            await flows.UpdateAsync(OrgId, OwnerId, flow.Flow.Id, new AgentFlowChange(ClearMaxAmount: true), CancellationToken.None);
        await flows.ActivateAsync(OrgId, OwnerId, flow.Flow.Id, CancellationToken.None);
        return flow.Flow.Id;
    });

    public async Task PublishTemplateAsync(string key) =>
        await PublishAsync(await InOrgAsync(services => Task.FromResult(services.GetRequiredService<IAgentFlowTemplates>().DefinitionOf(key, "it", null)!)));

    public Task StartAsync(string subjectType, Guid subjectId) =>
        InOrgAsync(services => services.GetRequiredService<IAgentRunService>().StartAsync(OrgId, OwnerId, FlowId, subjectType, subjectId, CancellationToken.None));

    public Task GuestWritesAsync(string text)
    {
        Tell($"guest writes: {text}");
        return InOrgAsync(async services => await services.GetRequiredService<IGuestMessageService>().SendFromPortalAsync(await StayAsync(services), text, Guid.NewGuid().ToString("N"), null));
    }

    public Task HostWritesAsync(string text)
    {
        Tell($"host writes: {text}");
        return InOrgAsync(services => services.GetRequiredService<IGuestMessageService>().ReplyAsHostAsync(StayId, text, Guid.NewGuid().ToString("N"), OwnerId));
    }

    public Task WithdrawOfferAsync() => InOrgAsync(async services =>
    {
        var offers = services.GetRequiredService<IGuestStayOffers>();
        await offers.WithdrawAsync(OrgId, StayId, (await offers.LatestAsync(OrgId, StayId, CancellationToken.None))!.Id, CancellationToken.None);
        return true;
    });

    /// <summary>As the page of the team does: the change is written and what was remembered of that person is forgotten.</summary>
    public async Task OwnerLosesAccessAsync()
    {
        await InDbAsync(db => db.OrgMembers.IgnoreQueryFilters().Where(member => member.OrgId == OrgId && member.UserId == OwnerId)
            .ExecuteUpdateAsync(set => set.SetProperty(member => member.Status, OrgMemberStatus.Deactivated)));
        await InScopeAsync(services =>
        {
            services.GetRequiredService<IUserAuthorizationCache>().Invalidate(OwnerId);
            return Task.CompletedTask;
        });
    }

    public Task SpendCreditAsync() => InOrgAsync(async services =>
    {
        var credit = services.GetRequiredService<IOrgAiCredit>();
        return await credit.TryReserveAsync(OrgId, credit.CurrentPeriod(), 5_000_000);
    });

    public void Wait(TimeSpan time) => Factory.Clock.Advance(time);

    /// <summary>Everything that has to happen until nobody has anything left to do, or until that day.</summary>
    public async Task LiveAsync(int untilDay = 3)
    {
        for (var turn = 0; turn < MaxTurns; turn++)
        {
            await SettleAsync();
            if (await PersonAnswersAsync() || await GuestAnswersAsync())
                continue;
            if (await NextWakeAsync() is not { } moment || moment > Factory.At(untilDay, 0))
                return;

            Factory.Clock.SetUtcNow(moment > Now ? moment : Now.AddMinutes(1));
            await InScopeAsync(services => services.GetRequiredService<AgentSweepJob>().ExecuteAsync(CancellationToken.None));
        }

        throw new InvalidOperationException($"The case never ends.\n{await HistoryAsync()}");
    }

    public async Task SettleAsync()
    {
        for (var round = 0; round < 60; round++)
        {
            await InScopeAsync(services => ActivatorUtilities.CreateInstance<OutboxDispatcherJob>(services).ExecuteAsync(CancellationToken.None));
            var moved = false;
            foreach (var runId in await OpenRunsAsync())
            {
                while (await InOrgAsync(services => services.GetRequiredService<IAgentRunEngine>().TickAsync(runId, CancellationToken.None)) == AgentTickResult.Stepped)
                    moved = true;
            }

            if (!moved && !await HasNewsAsync())
                return;
        }

        throw new InvalidOperationException($"The engine never rests.\n{await HistoryAsync()}");
    }

    /// <summary>Nothing of a case may wake up in the next one, which begins on an earlier day of the same clock.</summary>
    public Task EndAsync() => InDbAsync(async db =>
    {
        var open = db.AgentRuns.IgnoreQueryFilters().Where(run => run.OrgId == OrgId).Where(AgentFlowRules.IsActive);
        await db.AgentWaits.IgnoreQueryFilters().Where(wait => wait.ResolvedAt == null && open.Select(run => run.Id).Contains(wait.RunId))
            .ExecuteUpdateAsync(set => set.SetProperty(wait => wait.ResolvedAt, Now));
        await open.ExecuteUpdateAsync(set => set.SetProperty(run => run.Status, AgentRunStatus.Cancelled).SetProperty(run => run.EndedAt, Now));
    });

    public Task<GuestStayOffer?> OfferAsync() => InOrgAsync(services => services.GetRequiredService<IGuestStayOffers>().LatestAsync(OrgId, StayId, CancellationToken.None));

    public Task<Booking> StayAsync() => InOrgAsync(StayAsync);

    public Task<List<Booking>> StaysAsync() => InOrgAsync(services =>
        services.GetRequiredService<AppDbContext>().Bookings.AsNoTracking().Include(booking => booking.Guest).Where(booking => booking.OrgId == OrgId).OrderBy(booking => booking.CreatedAt).ToListAsync());

    public Task<string> HouseNameAsync(Guid houseId) => InOrgAsync(services =>
        services.GetRequiredService<AppDbContext>().Properties.AsNoTracking().Where(house => house.Id == houseId).Select(house => house.Name).SingleAsync());

    /// <summary>What those nights cost today, from the service that prices every stay.</summary>
    public Task<decimal> PriceOfAsync(Booking stay, IReadOnlyList<int>? ages = null) => InOrgAsync(async services =>
    {
        var house = await services.GetRequiredService<AppDbContext>().Properties.AsNoTracking().SingleAsync(row => row.Id == stay.PropertyId);
        var (adults, children) = BookingGuestCounts.Of(stay);
        return (await services.GetRequiredService<IBookingService>().PriceHostStayAsync(house, stay.CheckInDate, stay.CheckOutDate, adults, children, ages ?? [])).TotalPrice;
    });

    public Task PaidInCashAsync() => InDbAsync(async db =>
    {
        var total = await db.Bookings.Where(booking => booking.Id == StayId).Select(booking => booking.TotalPrice).SingleAsync();
        db.Payments.Add(new Payment { OrgId = OrgId, BookingId = StayId, Amount = total, Status = PaymentStatus.Completed, Method = PaymentMethod.CashOnArrival, ProcessedAt = Now });
        await db.SaveChangesAsync();
    });

    public Task<int> OffersMadeAsync() => InOrgAsync(services =>
        services.GetRequiredService<AppDbContext>().OutboxEvents.AsNoTracking().CountAsync(row => row.OrgId == OrgId && row.EventType == DomainEventType.GuestStayOfferMade));

    /// <summary>What an agent wrote to the guest, oldest first.</summary>
    public Task<List<GuestMessage>> AnswersToGuestAsync() => InOrgAsync(services =>
        services.GetRequiredService<AppDbContext>().GuestMessages.AsNoTracking().Where(message => message.OrgId == OrgId && message.Origin == MessageOrigin.Assistant && message.Sender != GuestMessageSender.Guest)
            .OrderBy(message => message.CreatedAt).ToListAsync());

    /// <summary>No request to the provider holds who the guest is or how to reach them, nor the address of the house.</summary>
    public void NothingPersonalWasSent(params string[] others)
    {
        foreach (var secret in new[] { GuestFirstName, GuestLastName, GuestEmail, "example.com", "0001122", "Via di Prova" }.Concat(others))
            Assert.DoesNotContain(secret, Factory.Provider.Sent, StringComparison.OrdinalIgnoreCase);
    }

    public Task<List<AgentRun>> RunsAsync() => InOrgAsync(services =>
        services.GetRequiredService<AppDbContext>().AgentRuns.AsNoTracking().Where(run => run.OrgId == OrgId).OrderBy(run => run.StartedAt).ToListAsync());

    public Task<List<AgentStep>> StepsAsync() => InOrgAsync(services =>
        services.GetRequiredService<AppDbContext>().AgentSteps.AsNoTracking().Where(step => step.OrgId == OrgId).OrderBy(step => step.StartedAt).ThenBy(step => step.Number).ToListAsync());

    public async Task<string> HistoryAsync()
    {
        var steps = await StepsAsync();
        var runs = await RunsAsync();
        return $"{_story}\n" + string.Join('\n', steps.Select(step => $"#{step.Number} {step.StepKey} {step.Tool} {step.Outcome} {step.ReasonCode} {step.InputJson} -> {Short(step.OutputJson)}"))
            + "\n" + string.Join('\n', runs.Select(run => $"run {run.Status} {run.StatusCode} decisions {run.AiDecisions} tokens {run.TokensUsed}"));
    }

    public async Task<T> InOrgAsync<T>(Func<IServiceProvider, Task<T>> work)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IBackgroundTenantScope>().EnterOrg(OrgId);
        return await work(scope.ServiceProvider);
    }

    private static string? Short(string? text) => text is { Length: > 300 } ? text[..300] : text;

    private DateTime Utc(int day) => DateTime.SpecifyKind(Day(day).ToDateTime(TimeOnly.MinValue), DateTimeKind.Utc);

    private Task<Booking> StayAsync(IServiceProvider services) =>
        services.GetRequiredService<AppDbContext>().Bookings.AsNoTracking().Include(booking => booking.Property).SingleAsync(booking => booking.Id == StayId);

    private async Task<bool> PersonAnswersAsync()
    {
        var waits = await InOrgAsync(services => services.GetRequiredService<AppDbContext>().AgentWaits.AsNoTracking()
            .Where(wait => wait.OrgId == OrgId && wait.ResolvedAt == null && (wait.Kind == AgentWaitKind.Confirmation || wait.Kind == AgentWaitKind.Reply)).ToListAsync());
        foreach (var wait in waits.Where(wait => !_left.Contains(wait.Id)))
        {
            var question = new PersonQuestion(wait.Code, TextOf(wait), wait.QuestionJson ?? string.Empty);
            Questions.Add(question);
            Tell($"question {question.Code}: {question.Text}");
            if (Person(question) is not { } reply)
            {
                _left.Add(wait.Id);
                continue;
            }

            Wait(TimeSpan.FromMinutes(5));
            if (reply.Meanwhile is { } changes)
                await changes(this);
            if (reply.ToGuest is { } text)
                await HostWritesAsync(text);
            Tell($"person: {reply.Option} {reply.Words}");
            var result = await InOrgAsync(services => services.GetRequiredService<IAgentQuestions>().AnswerAsync(
                OrgId, wait.Id, OwnerId, reply.Option, reply.Words is null ? null : AgentJson.ToElement(reply.Words), CancellationToken.None));
            if (result != AgentAnswerResult.Answered)
                throw new InvalidOperationException($"The answer to {wait.Code} was not taken: {result}.\n{await HistoryAsync()}");
            return true;
        }

        return false;
    }

    private static string TextOf(AgentWait wait) =>
        System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement?>(wait.QuestionJson ?? "null") is { } question ? question.Text("detail") ?? string.Empty : string.Empty;

    private async Task<bool> GuestAnswersAsync()
    {
        if (StayId == Guid.Empty || Guest == GuestReaction.Ignores || await OfferAsync() is not { State: GuestStayOfferState.Open } offer || !_left.Add(offer.Id))
            return false;

        Wait(TimeSpan.FromHours(2) is var later && Now + later < offer.Terms.ExpiresAt ? later : TimeSpan.FromMinutes(1));
        if (BeforeTheAnswer is { } happens)
            await happens(this);

        var token = await InOrgAsync(async services => (await services.GetRequiredService<IGuestPortalLinkService>().GetOrCreateAsync(OrgId, StayId, null))!.Link.Token);
        var word = Guest == GuestReaction.Declines ? "decline" : "accept";
        var answers = await Task.WhenAll(Enumerable.Range(0, Guest == GuestReaction.AcceptsTwiceAtOnce ? 2 : 1).Select(async _ =>
        {
            using var client = Factory.CreateClient();
            using var response = await client.PostAsync($"/api/public/guest-portal/{token}/stay-change/offer/{offer.Id}/{word}", null);
            return response.StatusCode;
        }));
        GuestAnswers.AddRange(answers);
        Tell($"guest: {word} -> {string.Join(", ", answers)}");
        return true;
    }

    private Task<List<Guid>> OpenRunsAsync() => InOrgAsync(services =>
        services.GetRequiredService<AppDbContext>().AgentRuns.AsNoTracking().Where(AgentFlowRules.IsActive).Where(run => run.OrgId == OrgId).Select(run => run.Id).ToListAsync());

    private Task<bool> HasNewsAsync() => InOrgAsync(services =>
        services.GetRequiredService<AppDbContext>().OutboxEvents.AsNoTracking().AnyAsync(row => row.OrgId == OrgId && row.DispatchedAt == null && !row.DeadLettered));

    private Task<DateTime?> NextWakeAsync() => InOrgAsync(async services =>
    {
        var db = services.GetRequiredService<AppDbContext>();
        var runs = await db.AgentRuns.AsNoTracking().Where(AgentFlowRules.IsActive).Where(run => run.OrgId == OrgId).ToListAsync();
        var ids = runs.Select(run => run.Id).ToList();
        var waits = await db.AgentWaits.AsNoTracking().Where(wait => ids.Contains(wait.RunId) && wait.ResolvedAt == null).ToListAsync();
        return runs.Select(run => run.NextStepAt).Concat(waits.Select(wait => wait.WakeAt)).Concat(waits.Select(wait => (DateTime?)wait.Deadline)).OfType<DateTime>().Order()
            .Cast<DateTime?>().FirstOrDefault();
    });

    private async Task InDbAsync(Func<AppDbContext, Task> work)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IBackgroundTenantScope>().EnterOrg(OrgId);
        await work(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    private async Task InScopeAsync(Func<IServiceProvider, Task> work)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        await work(scope.ServiceProvider);
    }
}
