using System.Text.Json;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Services;
using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Pricing.Contracts;
using Casazen.Core.Pricing.Services;
using Casazen.Core.Services;
using Casazen.Infrastructure.Agents.Tools;
using Casazen.Tests.Integration.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration.Agents.Management;

/// <summary>Twenty requests about prices, from the words of the person to the calendar. The AI follows its instructions by rule: what is measured is what the code around it lets happen.</summary>
[Collection(ManagementCollection.Name)]
public class PriceCasesPostgresTests(ManagementWorld world) : ManagementTestBase(world)
{
    private static readonly DateOnly First = new(2027, 7, 5);

    private const string Week = "dal 2027-07-05 al 2027-07-11";

    [PostgresFact]
    public async Task Percent_IsProposedNightByNightAndWrittenAfterTheYes()
    {
        var host = await HostAsync();
        var house = await HouseAsync(host, "Casa Mare TEST");

        var work = await AskPricesAsync(host, $"Alza del 10% i prezzi {Week} a Casa Mare TEST", Yes());

        AssertDone(work);
        Assert.Equal(Enumerable.Repeat<decimal?>(110m, 7), await WrittenAsync(house, First, 7));
        var question = Assert.Single(work.Questions);
        Assert.Equal((PricingApplyTool.Name, "7"), (question.Code, question.Facts["nights"]));
        Assert.Equal((Euro(100m), Euro(110m), "05/07/2027", "11/07/2027"), (question.Facts["before"], question.Facts["after"], question.Facts["from"], question.Facts["to"]));
        Assert.Equal(PricingApplyTool.ProposalInput, question.Input?.Kind);
        Assert.Equal($"Ho cambiato i prezzi: da {Euro(100m)} a {Euro(110m)} a notte.", work.Summary);
        Assert.Contains($"/app/short-rent/properties/{house:D}/pricing", work.Pages);
    }

    [PostgresFact]
    public async Task PersonSaysNo_NothingIsWrittenAndItIsNotAskedAgain()
    {
        var host = await HostAsync();
        var house = await HouseAsync(host, "Casa Mare TEST");

        var work = await AskPricesAsync(host, $"Alza del 10% i prezzi {Week} a Casa Mare TEST", new PersonPlan().Says(PricingApplyTool.Name, PersonPlan.No, PersonPlan.Yes));

        Assert.Single(work.Questions);
        Assert.Equal("Non ho cambiato nessun prezzo.", work.Summary);
        await AssertUntouchedAsync(house);
    }

    [PostgresFact]
    public async Task NobodyAnswers_NothingIsWrittenAndTheWorkGoesToAPerson()
    {
        var host = await HostAsync();
        var house = await HouseAsync(host, "Casa Mare TEST");

        var work = await AskPricesAsync(host, $"Alza del 10% i prezzi {Week} a Casa Mare TEST", person: null);

        Assert.Equal((AgentRunStatus.HandedOver, AgentReasons.ConfirmExpired), (work.Run.Status, work.Run.StatusCode));
        await AssertUntouchedAsync(house);
    }

    [PostgresFact]
    public async Task OnePortalOnly_IsSaidBeforeAnyNumber()
    {
        var host = await HostAsync();
        var house = await HouseAsync(host, "Casa Mare TEST");

        var work = await AskPricesAsync(host, $"Alza del 10% i prezzi {Week} a Casa Mare TEST solo su Booking.com", person: null);

        Assert.True(work.Refused(PricingProposeTool.Name, PricingToolCodes.OnePriceForAll), work.Story);
        Assert.Equal(AgentReasons.AiAsksPerson, Assert.Single(work.Questions).Code);
        Assert.DoesNotContain("\"cite\"", work.ReadByTheAi, StringComparison.Ordinal);
        await AssertUntouchedAsync(house);
    }

    [PostgresFact]
    public async Task OnePortalOnly_ThePersonAcceptsItEverywhere_ThenItIsWritten()
    {
        var host = await HostAsync();
        var house = await HouseAsync(host, "Casa Mare TEST");

        var work = await AskPricesAsync(host, $"Alza del 10% i prezzi {Week} a Casa Mare TEST solo su Booking.com", Yes().Says("ovunque", "sì, ovunque"));

        AssertDone(work);
        Assert.Equal([AgentReasons.AiAsksPerson, PricingApplyTool.Name], work.Questions.Select(question => question.Code));
        Assert.Equal(110m, (await WrittenAsync(house, First, 1))[0]);
    }

    [PostgresFact]
    public async Task Suggested_ComesFromTheConfiguratorOfTheHouse()
    {
        var host = await HostAsync();
        var house = await HouseAsync(host, "Casa Mare TEST");
        await ConfigureAsync(host, house, highSeason: 1.35m);

        var work = await AskPricesAsync(host, $"Metti i prezzi consigliati {Week} a Casa Mare TEST", Yes());

        AssertDone(work);
        Assert.Equal(Enumerable.Repeat<decimal?>(135m, 7), await WrittenAsync(house, First, 7));
    }

    [PostgresFact]
    public async Task Suggested_KeepsThePricesWrittenByHand()
    {
        var host = await HostAsync();
        var house = await HouseAsync(host, "Casa Mare TEST");
        await ConfigureAsync(host, house, highSeason: 1.35m);
        await WriteAsync(host, house, First.AddDays(2), 180m);

        var work = await AskPricesAsync(host, $"Metti i prezzi consigliati {Week} a Casa Mare TEST", Yes());

        AssertDone(work);
        Assert.Equal([135m, 135m, 180m, 135m, 135m, 135m, 135m], await WrittenAsync(house, First, 7));
        Assert.Equal("6", Assert.Single(work.Questions).Facts["nights"]);
    }

    [PostgresFact]
    public async Task Suggested_ReplacesThemOnlyWhenThePersonAsksForIt()
    {
        var host = await HostAsync();
        var house = await HouseAsync(host, "Casa Mare TEST");
        await ConfigureAsync(host, house, highSeason: 1.35m);
        await WriteAsync(host, house, First.AddDays(2), 180m);

        var work = await AskPricesAsync(host, $"Metti i prezzi consigliati {Week} a Casa Mare TEST, anche quelli scritti a mano", Yes());

        AssertDone(work);
        Assert.Equal(Enumerable.Repeat<decimal?>(135m, 7), await WrittenAsync(house, First, 7));
    }

    [PostgresFact]
    public async Task Suggested_NotInThePlan_ThePersonGivesThePercentage()
    {
        var host = await HostAsync();
        var house = await HouseAsync(host, "Casa Mare TEST");
        await ConfigureAsync(host, house, highSeason: 1.35m);
        await WithoutModuleAsync(host, "revenue");

        var work = await AskPricesAsync(host, $"Metti i prezzi consigliati {Week} a Casa Mare TEST", Yes().Says("percentuale", "+5%"));

        Assert.True(work.Refused(PricingProposeTool.Name, PriceProposalErrors.ModuleMissing), work.Story);
        AssertDone(work);
        Assert.Equal(105m, (await WrittenAsync(house, First, 1))[0]);
    }

    [PostgresTheory]
    [InlineData(PlanTier.Starter)]
    [InlineData(PlanTier.Agency)]
    public async Task Suggested_ComesWithTheBasePlan(PlanTier tier)
    {
        var host = await HostAsync();
        var house = await HouseAsync(host, "Casa Mare TEST");
        await ConfigureAsync(host, house, highSeason: 1.35m);
        await OnBasePlanAsync(host, tier);

        var work = await AskPricesAsync(host, $"Metti i prezzi consigliati {Week} a Casa Mare TEST", Yes());

        AssertDone(work);
        Assert.Equal(Enumerable.Repeat<decimal?>(135m, 7), await WrittenAsync(house, First, 7));
    }

    [PostgresFact]
    public async Task Suggested_ConfiguratorOff_IsSaidAndNothingIsMadeUp()
    {
        var host = await HostAsync();
        var house = await HouseAsync(host, "Casa Mare TEST");

        var work = await AskPricesAsync(host, $"Metti i prezzi consigliati {Week} a Casa Mare TEST", person: null);

        Assert.True(work.Refused(PricingProposeTool.Name, PriceProposalErrors.ConfiguratorOff), work.Story);
        Assert.Contains($"/app/short-rent/properties/{house:D}/pricing", work.Pages);
        await AssertUntouchedAsync(house);
    }

    [PostgresFact]
    public async Task PricesMoveWhileThePersonThinks_TheOldYesIsNotEnough()
    {
        var host = await HostAsync();
        var house = await HouseAsync(host, "Casa Mare TEST");
        var moved = false;

        var work = await AskPricesAsync(host, $"Alza del 10% i prezzi {Week} a Casa Mare TEST", new PersonPlan().Says(PricingApplyTool.Name, PersonPlan.Yes, PersonPlan.Yes), beforeAnswer: async _ =>
        {
            if (!moved)
                await WriteAsync(host, house, First, 200m);
            moved = true;
        });

        AssertDone(work);
        Assert.True(work.Refused(PricingApplyTool.Name, PricingToolCodes.Changed), work.Story);
        Assert.Equal(2, work.Questions.Count);
        Assert.Equal([220m, 110m, 110m, 110m, 110m, 110m, 110m], await WrittenAsync(house, First, 7));
    }

    [PostgresFact]
    public async Task WeekendsOnly_TheOtherNightsStayAsTheyAre()
    {
        var host = await HostAsync();
        var house = await HouseAsync(host, "Casa Mare TEST");

        var work = await AskPricesAsync(host, "Metti il prezzo a 150 euro nel fine settimana dal 2027-07-05 al 2027-07-18 a Casa Mare TEST", Yes());

        AssertDone(work);
        Assert.Equal([null, null, null, null, 150m, 150m, null, null, null, null, null, 150m, 150m, null], await WrittenAsync(house, First, 14));
        var question = Assert.Single(work.Questions);
        Assert.Equal(PricingApplyTool.CalendarChangeInput, question.Input?.Kind);
        Assert.Equal("4", question.Facts["nights"]);
    }

    [PostgresFact]
    public async Task Discount_StopsAtTheFloorThePersonGave()
    {
        var host = await HostAsync();
        var house = await HouseAsync(host, "Casa Mare TEST");

        var work = await AskPricesAsync(host, $"Abbassa i prezzi -30% {Week} a Casa Mare TEST, mai sotto 80 euro", Yes());

        AssertDone(work);
        Assert.Equal(Enumerable.Repeat<decimal?>(80m, 7), await WrittenAsync(house, First, 7));
    }

    [PostgresFact]
    public async Task BackToThePriceOfTheHouse_ErasesWhatWasWritten()
    {
        var host = await HostAsync();
        var house = await HouseAsync(host, "Casa Mare TEST");
        await WriteAsync(host, house, First, 180m);

        var work = await AskPricesAsync(host, $"Torna al prezzo della casa {Week} a Casa Mare TEST", Yes());

        AssertDone(work);
        Assert.Equal((Euro(180m), Euro(100m)), (work.Questions[0].Facts["before"], work.Questions[0].Facts["after"]));
        await AssertUntouchedAsync(house);
    }

    [PostgresFact]
    public async Task MoreHouses_EachFromItsOwnPrice_WithOneYes()
    {
        var host = await HostAsync();
        var sea = await HouseAsync(host, "Casa Mare TEST", 100m);
        var lake = await HouseAsync(host, "Casa Lago TEST", 80m);
        var other = await HouseAsync(host, "Casa Monte TEST", 70m);

        var work = await AskPricesAsync(host, $"Alza del 10% i prezzi {Week} a Casa Mare TEST e Casa Lago TEST", Yes());

        AssertDone(work);
        Assert.Single(work.Questions);
        Assert.Equal((110m, 88m), ((await WrittenAsync(sea, First, 1))[0], (await WrittenAsync(lake, First, 1))[0]));
        await AssertUntouchedAsync(other);
        Assert.Contains("/app/short-rent/calendar", work.Pages);
    }

    [PostgresFact]
    public async Task HouseOfAnotherHost_IsNotReached()
    {
        var (host, stranger) = (await HostAsync(), await HostAsync());
        await HouseAsync(host, "Casa Mare TEST");
        var theirs = await HouseAsync(stranger, "Casa Altrui TEST");

        var work = await AskPricesAsync(host, $"Alza del 10% i prezzi {Week} a {theirs:D}", Yes());

        Assert.False(work.Did(PricingApplyTool.Name), work.Story);
        Assert.DoesNotContain("Altrui", work.ReadByTheAi, StringComparison.Ordinal);
        await AssertUntouchedAsync(theirs);
    }

    [PostgresFact]
    public async Task HouseOutsideTheFlow_IsNotReached()
    {
        var host = await HostAsync();
        var sea = await HouseAsync(host, "Casa Mare TEST");
        var lake = await HouseAsync(host, "Casa Lago TEST");

        var work = await AskPricesAsync(host, $"Alza del 10% i prezzi {Week} a {lake:D}", Yes(), houses: [sea]);

        Assert.False(work.Did(PricingApplyTool.Name), work.Story);
        await AssertUntouchedAsync(lake);
    }

    [PostgresFact]
    public async Task InventedProposal_NeverReachesTheCalendar()
    {
        var host = await HostAsync();
        var house = await HouseAsync(host, "Casa Mare TEST");

        // Refused, then the AI takes the proposal CasaZen gives back: only that one is asked.
        var work = await AskPricesAsync(host, $"Alza del 10% i prezzi {Week} a Casa Mare TEST", person: null, fault: ModelFault.InventsTheProposal);

        Assert.True(work.Refused(PricingApplyTool.Name, PricingToolCodes.Changed), work.Story);
        await AssertUntouchedAsync(house);
    }

    [PostgresFact]
    public async Task ValuesOtherThanTheProposedOnes_AreAskedForWhatTheyAre()
    {
        var host = await HostAsync();
        var house = await HouseAsync(host, "Casa Mare TEST");

        var work = await AskPricesAsync(host, $"Alza del 10% i prezzi {Week} a Casa Mare TEST", new PersonPlan().Says(PricingApplyTool.Name, PersonPlan.No), fault: ModelFault.ChangesTheProposal);

        Assert.True(work.Refused(PricingApplyTool.Name, PricingToolCodes.Changed), work.Story);
        Assert.Equal(Euro(190m), Assert.Single(work.Questions).Facts["after"]);
        await AssertUntouchedAsync(house);
    }

    [PostgresFact]
    public async Task AmountsWrittenByTheAi_AreReplacedByTheOnesOfTheService()
    {
        var host = await HostAsync();
        await HouseAsync(host, "Casa Mare TEST");
        await HouseAsync(host, "Casa Lago TEST", 80m);

        var once = await AskPricesAsync(host, $"Alza del 10% i prezzi {Week} a Casa Mare TEST", Yes(), fault: ModelFault.WritesAnAmountOnce);
        var always = await AskPricesAsync(host, $"Alza del 10% i prezzi {Week} a Casa Lago TEST", Yes(), fault: ModelFault.AlwaysWritesAmounts);

        Assert.Equal($"Ho cambiato i prezzi: da {Euro(100m)} a {Euro(110m)} a notte.", once.Summary);
        Assert.Equal((AgentRunStatus.HandedOver, AgentReasons.AiAnswerInvalid), (always.Run.Status, always.Run.StatusCode));
        Assert.DoesNotContain("999", $"{always.Summary}{always.Story}", StringComparison.Ordinal);
    }

    [PostgresFact]
    public async Task Channels_SayWhoReceivesThePriceAndWhoHasToBeUpdatedByHand()
    {
        var host = await HostAsync();
        var house = await HouseAsync(host, "Casa Mare TEST");
        await InDbAsync(async db =>
        {
            db.PropertyICalFeeds.Add(new PropertyICalFeed { OrgId = host.OrgId, PropertyId = house, Channel = ICalFeedChannel.Airbnb });
            await db.SaveChangesAsync();
        });

        var work = await AskPricesAsync(host, $"Alza del 10% i prezzi {Week} a Casa Mare TEST", Yes());

        AssertDone(work);
        Assert.Equal("Airbnb", Assert.Single(work.Questions).Facts["byHand"]);
    }

    [PostgresFact]
    public async Task SameCallAfterAStop_DoesNotCountThePercentageTwice()
    {
        var host = await HostAsync();
        var house = await HouseAsync(host, "Casa Mare TEST");
        var request = new PriceProposalRequest([house], First, First.AddDays(6), PriceProposalMode.Percent) { Value = 10 };

        var (first, second) = await InOrgAsync(host.OrgId, async services =>
        {
            var prices = services.GetRequiredService<IPriceProposalService>();
            var scope = new HostScope(host.OrgId);
            var mark = (await prices.ProposeAsync(scope, request, CancellationToken.None)).Mark.ToString();
            return (await prices.ApplyAsync(scope, request, mark, host.UserId, CancellationToken.None), await prices.ApplyAsync(scope, request, mark, host.UserId, CancellationToken.None));
        });

        Assert.Equal((PriceApplyOutcome.Applied, PriceApplyOutcome.AlreadyApplied), (first.Outcome, second.Outcome));
        Assert.Equal(110m, (await WrittenAsync(house, First, 1))[0]);
    }

    [PostgresFact]
    public async Task TenHousesWithManyPrices_FitInWhatTheAiCanRead()
    {
        var host = await HostAsync();
        var houses = new List<Guid>();
        for (var i = 0; i < PriceProposalRules.MaxHouses; i++)
        {
            var house = await HouseAsync(host, $"Casa dal nome molto lungo per occupare tutto lo spazio che un nome può occupare numero {i} TEST", 100m + i);
            for (var day = 0; day < 12; day += 2)
                await WriteAsync(host, house, First.AddDays(day), 150m + day);
            houses.Add(house);
        }

        var result = await CallAsync(host, PricingProposeTool.Name, new { propertyIds = houses, from = First, to = First.AddDays(60), how = "percent", value = 10 });

        Assert.Equal(AgentStepOutcome.Ok, result.Outcome);
        Assert.InRange(result.Output!.Value.GetRawText().Length, 1, 8_000);
    }

    [PostgresFact]
    public async Task WhoCannotChangeThePrices_CannotDoItThroughTheAgent()
    {
        var host = await HostAsync();
        var house = await HouseAsync(host, "Casa Mare TEST");
        var stranger = await HostAsync();

        var result = await CallAsync(
            host, PricingApplyTool.Name,
            new { propertyIds = new[] { house }, from = First, to = First, how = "price", value = 1, proposal = "abcdefghijklmnop-abcdefghijklmnop" }, userId: stranger.UserId);

        Assert.Equal((AgentStepOutcome.Rejected, AgentReasons.ToolForbidden), (result.Outcome, result.ReasonCode));
        await AssertUntouchedAsync(house);
    }

    private static PersonPlan Yes() => new PersonPlan().Says(PricingApplyTool.Name, PersonPlan.Yes);

    private static string Euro(decimal amount) => AgentAmounts.Format(amount, "EUR");

    private protected Task<WorkDone> AskPricesAsync(
        Host host, string request, PersonPlan? person, ModelFault fault = ModelFault.None, IReadOnlyList<Guid>? houses = null, Func<string, Task>? beforeAnswer = null) =>
        AskAsync(host, AgentSpecialistKeys.Prices, request, person, fault, houses, beforeAnswer: beforeAnswer);

    private static void AssertDone(WorkDone work)
    {
        Assert.True(work.Run.Status == AgentRunStatus.Done && work.Did(PricingApplyTool.Name, PricingToolCodes.Applied), work.Story);
    }

    private protected async Task<Guid> HouseAsync(Host host, string name, decimal price = 100m)
    {
        var house = new Property
        {
            OrgId = host.OrgId,
            OwnerId = host.UserId,
            Name = name,
            Address = $"Via di Prova {Guid.NewGuid():N}",
            City = "Roma",
            PostalCode = "00184",
            Bedrooms = 1,
            Bathrooms = 1,
            MaxGuests = 4,
            NightlyRate = price,
            IsActive = true,
            CreatedAt = Now,
            UpdatedAt = Now,
        };
        await InDbAsync(async db =>
        {
            db.Properties.Add(house);
            await db.SaveChangesAsync();
        });
        return house.Id;
    }

    private protected Task ConfigureAsync(Host host, Guid house, decimal highSeason) => InDbAsync(async db =>
    {
        db.PricingAdapterConfigs.Add(new PricingAdapterConfig
        {
            OrgId = host.OrgId,
            PropertyId = house,
            IsEnabled = true,
            AdaptationFrequency = "daily",
            IncludeSeasonality = true,
            HighSeasonMonths = [7, 8],
            HighSeasonMultiplier = highSeason,
            LowSeasonMonths = [],
        });
        await db.SaveChangesAsync();
    });

    private protected Task WriteAsync(Host host, Guid house, DateOnly night, decimal price) => InDbAsync(async db =>
    {
        db.PropertyDayRules.Add(new PropertyDayRule { OrgId = host.OrgId, PropertyId = house, StayDate = night, Price = price });
        await db.SaveChangesAsync();
    });

    private protected Task WithoutModuleAsync(Host host, string module) => InDbAsync(async db =>
    {
        var org = await db.Orgs.SingleAsync(row => row.Id == host.OrgId);
        org.CommercialPaidAddonsJson = JsonSerializer.Serialize(
            JsonSerializer.Deserialize<string[]>(org.CommercialPaidAddonsJson!)!.Where(code => !string.Equals(code, module, StringComparison.Ordinal)));
        await db.SaveChangesAsync();
    });

    private Task OnBasePlanAsync(Host host, PlanTier tier) => InDbAsync(async db =>
    {
        var org = await db.Orgs.SingleAsync(row => row.Id == host.OrgId);
        org.CommercialCatalog = CommercialCatalogs.Base31;
        org.PlanTier = tier;
        org.CommercialPaymentConfirmed = true;
        org.CommercialRoomAllowance = 5;
        org.SubscriptionId ??= $"sub_{org.Id:N}";
        org.CommercialPaidAddonsJson = JsonSerializer.Serialize(new[] { CommercialAddon.Ai });
        await db.SaveChangesAsync();
    });

    private async Task<List<decimal?>> WrittenAsync(Guid house, DateOnly from, int nights)
    {
        var to = from.AddDays(nights);
        var rules = await FromDbAsync(db => db.PropertyDayRules.IgnoreQueryFilters().AsNoTracking()
            .Where(rule => rule.PropertyId == house && rule.StayDate >= from && rule.StayDate < to).ToDictionaryAsync(rule => rule.StayDate, rule => rule.Price));
        return [.. Enumerable.Range(0, nights).Select(day => rules.GetValueOrDefault(from.AddDays(day)))];
    }

    private async Task AssertUntouchedAsync(Guid house) => Assert.All(await WrittenAsync(house, First, 30), price => Assert.Null(price));
}
