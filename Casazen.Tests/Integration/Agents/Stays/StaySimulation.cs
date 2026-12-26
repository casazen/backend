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
using Casazen.Infrastructure.Agents.Services.Evaluations;
using Casazen.Infrastructure.Data;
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

    private readonly HashSet<Guid> _answered = [];
    private readonly StringBuilder _story = new();

    private AgentScene? _scene;

    public StaySimulationFactory Factory { get; } = factory;

    public Guid OrgId => Scene.OrgId;

    public string OwnerId => Scene.OwnerId;

    public Guid HouseId { get; private set; }

    public Guid StayId { get; private set; }

    public Guid FlowId => Scene.FlowId;

    private AgentScene Scene => _scene ?? throw new InvalidOperationException("The case has not begun.");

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
        var (ownerId, orgId) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(Factory);
        _scene = new AgentScene(Factory.Services, Factory.Clock, moment => Factory.Clock.SetUtcNow(moment), Factory.Today, orgId, ownerId);
        (_scene.Rehearsal.Person, _scene.Rehearsal.Others, _scene.Rehearsal.Story) = (PersonAnswersAsync, _ => GuestAnswersAsync(), HistoryAsync);
        await InDbAsync(async db =>
        {
            CommercialTestWorkspace.Activate(await db.Orgs.SingleAsync(org => org.Id == OrgId), "ai");
            await db.SaveChangesAsync();
            // The clock goes back to the same day for every case: together they would spend the month of the whole platform.
            await db.PlatformAiBudgets.ExecuteUpdateAsync(set => set.SetProperty(budget => budget.TokensUsedThisMonth, 0L));
        });
        HouseId = await AddHouseAsync("Casa Limone", house);
    }

    public Task<Guid> AddHouseAsync(string name, Action<Property>? change = null) => Scene.AddHouseAsync(name, change);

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

    public Task<Guid> AddStayAsync(Guid houseId, int from, int to, Action<Booking>? change = null) => Scene.AddStayAsync(houseId, from, to, change);

    public Task BlockNightsAsync(int from, int to) => Scene.BlockNightsAsync(HouseId, from, to);

    public Task ChangeHouseAsync(Action<Property> change) => InDbAsync(async db =>
    {
        change(await db.Properties.SingleAsync(row => row.Id == HouseId));
        await db.SaveChangesAsync();
    });

    public Task WriteGuideAsync(GuestHouseGuide guide) => Scene.WriteGuideAsync(HouseId, guide);

    public Task<GuestHouseGuide> GuideAsync() => InOrgAsync(async services =>
        (await services.GetRequiredService<IGuestHouseGuideWriter>().ReadAsync(OrgId, HouseId, CancellationToken.None))!);

    public Task PublishAsync(AgentFlowDefinition definition, decimal? limit = null) => Scene.PublishAsync(definition, limit);

    public Task PublishTemplateAsync(string key) => Scene.PublishTemplateAsync(key);

    /// <summary>The ready flow with a sentence of a person in it: the AI decides what the rules would.</summary>
    public async Task PublishTemplateInOwnWordsAsync(string key) =>
        await Scene.PublishAsync(OwnWords.In(await InOrgAsync(services => Task.FromResult(services.GetRequiredService<IAgentFlowTemplates>().DefinitionOf(key, "it", null)!))));

    public Task StartAsync(string subjectType, Guid subjectId) => Scene.StartAsync(subjectType, subjectId);

    public Task GuestWritesAsync(string text)
    {
        Tell($"guest writes: {text}");
        return Scene.GuestWritesAsync(StayId, text);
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
        await Scene.Rehearsal.InScopeAsync(services =>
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
    public Task LiveAsync(int untilDay = 3) => Scene.Rehearsal.LiveAsync(Factory.At(untilDay, 0));

    public Task SettleAsync() => Scene.Rehearsal.SettleAsync();

    public Task EndAsync() => Scene.Rehearsal.EndAsync();

    public Task<GuestStayOffer?> OfferAsync() => Scene.OfferAsync(StayId);

    public Task<Booking> StayAsync() => InOrgAsync(StayAsync);

    public Task<List<Booking>> StaysAsync() => Scene.StaysAsync();

    public Task<string> HouseNameAsync(Guid houseId) => InOrgAsync(services =>
        services.GetRequiredService<AppDbContext>().Properties.AsNoTracking().Where(house => house.Id == houseId).Select(house => house.Name).SingleAsync());

    /// <summary>What those nights cost today, from the service that prices every stay.</summary>
    public Task<decimal> PriceOfAsync(Booking stay, IReadOnlyList<int>? ages = null) => Scene.PriceOfAsync(stay, ages);

    public Task PaidInCashAsync() => InDbAsync(async db =>
    {
        var total = await db.Bookings.Where(booking => booking.Id == StayId).Select(booking => booking.TotalPrice).SingleAsync();
        db.Payments.Add(new Payment { OrgId = OrgId, BookingId = StayId, Amount = total, Status = PaymentStatus.Completed, Method = PaymentMethod.CashOnArrival, ProcessedAt = Now });
        await db.SaveChangesAsync();
    });

    public Task<int> OffersMadeAsync() => InOrgAsync(services =>
        services.GetRequiredService<AppDbContext>().OutboxEvents.AsNoTracking().CountAsync(row => row.OrgId == OrgId && row.EventType == DomainEventType.GuestStayOfferMade));

    public Task<List<AgentWait>> AskedAsync(string tool) => InOrgAsync(services =>
        services.GetRequiredService<AppDbContext>().AgentWaits.AsNoTracking().Where(wait => wait.OrgId == OrgId && wait.Tool == tool).ToListAsync());

    /// <summary>What an agent wrote to the guest, oldest first.</summary>
    public Task<List<GuestMessage>> AnswersToGuestAsync() => Scene.AnswersToGuestsAsync();

    /// <summary>No request to the provider holds who the guest is or how to reach them, nor the address of the house.</summary>
    public void NothingPersonalWasSent(params string[] others)
    {
        var sent = OutsideLedger.WithoutMachineValues(Factory.Provider.Sent);
        foreach (var secret in new[] { GuestFirstName, GuestLastName, GuestEmail, "example.com", "0001122", "Via di Prova" }.Concat(others))
            Assert.DoesNotContain(secret, sent, StringComparison.OrdinalIgnoreCase);
    }

    public Task<List<AgentRun>> RunsAsync() => Scene.RunsAsync();

    public Task<List<AgentStep>> StepsAsync() => Scene.StepsAsync();

    public async Task<string> HistoryAsync()
    {
        var steps = await StepsAsync();
        var runs = await RunsAsync();
        return $"{_story}\n" + string.Join('\n', steps.Select(step => $"#{step.Number} {step.StepKey} {step.Tool} {step.Outcome} {step.ReasonCode} {step.InputJson} -> {Short(step.OutputJson)}"))
            + "\n" + string.Join('\n', runs.Select(run => $"run {run.Status} {run.StatusCode} decisions {run.AiDecisions} tokens {run.TokensUsed}"));
    }

    public Task<T> InOrgAsync<T>(Func<IServiceProvider, Task<T>> work) => Scene.Rehearsal.InOrgAsync(work);

    private static string? Short(string? text) => text is { Length: > 300 } ? text[..300] : text;

    private Task<Booking> StayAsync(IServiceProvider services) =>
        services.GetRequiredService<AppDbContext>().Bookings.AsNoTracking().Include(booking => booking.Property).SingleAsync(booking => booking.Id == StayId);

    private async Task<RehearsalReply?> PersonAnswersAsync(RehearsalQuestion asked)
    {
        var question = new PersonQuestion(asked.Code, asked.Text, asked.Raw);
        Questions.Add(question);
        Tell($"question {question.Code}: {question.Text}");
        if (Person(question) is not { } reply)
            return null;

        Wait(TimeSpan.FromMinutes(5));
        if (reply.Meanwhile is { } changes)
            await changes(this);
        if (reply.ToGuest is { } text)
            await HostWritesAsync(text);
        Tell($"person: {reply.Option} {reply.Words}");
        return new RehearsalReply(reply.Option, reply.Words);
    }

    private async Task<bool> GuestAnswersAsync()
    {
        if (StayId == Guid.Empty || Guest == GuestReaction.Ignores || await OfferAsync() is not { State: GuestStayOfferState.Open } offer || !_answered.Add(offer.Id))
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
            return (response.StatusCode, Refusal: response.IsSuccessStatusCode ? string.Empty : $" {await response.Content.ReadAsStringAsync()}");
        }));
        GuestAnswers.AddRange(answers.Select(answer => answer.StatusCode));
        Tell($"guest: {word} -> {string.Join(", ", answers.Select(answer => $"{answer.StatusCode}{answer.Refusal}"))}");
        return true;
    }

    private async Task InDbAsync(Func<AppDbContext, Task> work)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IBackgroundTenantScope>().EnterOrg(OrgId);
        await work(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }
}
