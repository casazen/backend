using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Cleaning;
using Casazen.Core.Cleaning.Contracts;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Infrastructure.Agents.Tools;
using Casazen.Infrastructure.Data;
using Casazen.Tests.Integration.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration.Agents;

/// <summary>The tools that choose and answer a supplier, held to the screens they stand for: who may use them, which money a person reads, and what a refusal leaves as it was.</summary>
public sealed class SupplierToolsPostgresTests(CleaningSimulationFactory factory) : IClassFixture<CleaningSimulationFactory>
{
    private const string FindWindow = "cleaning.find_window";
    private const string Status = "cleaning.status";

    // On the planner a collaborator asks a supplier for a cleaning. Answering the supplier is on the page of the request, which is for who may write the house.
    [PostgresFact]
    public async Task AnswersToASupplier_AreRefusedToAMemberWhoMayNotWriteTheHouse()
    {
        var world = await WorldAsync(new CleaningScenario("collaboratore", CleaningEnd.Ready));
        var helper = await OrgTeamHttp.AddMemberAsync(factory, world.OrgId, OrgRole.Collaborator, ["short-rent"]);
        var stay = new { bookingId = world.BookingId };
        var price = new { bookingId = world.BookingId, amount = 55 };

        var asked = await RunAsync(world, SupplierRequestTool.Name, new { bookingId = world.BookingId, supplierId = world.SupplierOf('B') }, helper);
        await world.SupplierChangesPriceAsync('B', 55);
        var accept = await RunAsync(world, SupplierAcceptOfferTool.Name, price, helper);
        var decline = await RunAsync(world, SupplierDeclineOfferTool.Name, stay, helper);
        var remind = await RunAsync(world, SupplierRemindTool.Name, stay, helper);
        var waiting = (await RunAsync(world, Status, stay)).Output!.Value.GetProperty("request");
        var fromOwner = await RunAsync(world, SupplierAcceptOfferTool.Name, price);

        Assert.Equal((AgentStepOutcome.Ok, CleaningToolCodes.PriceAsked), (asked.Outcome, asked.ReasonCode));
        Assert.All(new[] { accept, decline, remind }, result => Assert.Equal((AgentStepOutcome.Rejected, AgentReasons.ToolForbidden), (result.Outcome, result.ReasonCode)));
        Assert.Equal(55m, waiting.GetProperty("offer").GetProperty("amount").GetDecimal());
        Assert.Equal((AgentStepOutcome.Ok, CleaningToolCodes.OfferAccepted), (fromOwner.Outcome, fromOwner.ReasonCode));
    }

    // The yes of a person is the permission of the action that waits: the same member answers the question of a request, and not the one of a price to accept.
    [PostgresFact]
    public async Task TheQuestionOfAPriceToAccept_IsForWhoMayWriteTheHouse()
    {
        var asking = await WorldAsync(new CleaningScenario("domanda di una richiesta", CleaningEnd.Ready) { AgreedPrice = 75 });
        var accepting = await WorldAsync(new CleaningScenario("domanda di un prezzo", CleaningEnd.Ready));
        await RunAsync(accepting, SupplierRequestTool.Name, new { bookingId = accepting.BookingId, supplierId = accepting.SupplierOf('B') });
        await accepting.SupplierChangesPriceAsync('B', 90);

        var request = await QuestionAsync(asking, SupplierRequestTool.Name);
        var offer = await QuestionAsync(accepting, SupplierAcceptOfferTool.Name);
        var onRequest = await AnswerAsync(asking, request, await HelperAsync(asking));
        var onOffer = await AnswerAsync(accepting, offer, await HelperAsync(accepting));
        var stillOpen = await InDbAsync(accepting, db => db.AgentWaits.AsNoTracking().AnyAsync(wait => wait.Id == offer.Id && wait.ResolvedAt == null));
        var fromOwner = await AnswerAsync(accepting, offer, accepting.OwnerId);

        Assert.Equal((AgentAnswerResult.Answered, AgentAnswerResult.NotAllowed, true, AgentAnswerResult.Answered), (onRequest, onOffer, stillOpen, fromOwner));
    }

    // 58 is within a limit of 60 and the host pays more than that for a supplier found in the marketplace: the person reads the total, and the limit is measured on it.
    [PostgresFact]
    public async Task Request_ToASupplierOfTheMarketplace_AsksForTheTotalTheHostPays()
    {
        var world = await WorldAsync(new CleaningScenario("garanzia", CleaningEnd.Ready) { AgreedPrice = 58, A = new(SupplierAnswer.Accepts) { FromMarketplace = true } });
        var total = world.WithGuarantee(58);

        var result = await RunAsync(world, SupplierRequestTool.Name, new { bookingId = world.BookingId, supplierId = world.SupplierOf('A') });

        Assert.True(total > 60, $"The guarantee of the configuration leaves {total} within the limit: the case proves nothing.");
        Assert.Equal((AgentStepOutcome.NeedsConfirmation, CleaningToolCodes.ChargesCard, total), (result.Outcome, result.Confirmation?.Code, result.Confirmation?.Amount));
        Assert.Equal([AgentAmounts.Format(total, "EUR"), AgentAmounts.Format(60, "EUR")], new[] { "amount", "limit" }.Select(fact => result.Confirmation!.Facts[fact]));
        Assert.Empty(await RequestsAsync(world));
    }

    [PostgresFact]
    public async Task Request_ToASupplierOfTheHost_CountsItsPriceAlone()
    {
        var world = await WorldAsync(new CleaningScenario("senza garanzia", CleaningEnd.Ready) { AgreedPrice = 58 });

        var result = await RunAsync(world, SupplierRequestTool.Name, new { bookingId = world.BookingId, supplierId = world.SupplierOf('A') });

        Assert.Equal((AgentStepOutcome.Ok, CleaningToolCodes.Requested, 58m), (result.Outcome, result.ReasonCode, result.Output!.Value.GetProperty("amount").GetDecimal()));
        var request = Assert.Single(await RequestsAsync(world));
        Assert.Equal((5800, 0m), (request.EstimatedAmountCents, request.HostSurchargePercent ?? 0m));
    }

    // One money in every tool: the list of the suppliers, the request, the answer of the supplier and the amount supplier.accept_offer wants back.
    [PostgresFact]
    public async Task PricesOfASupplierOfTheMarketplace_AreTheSameTotalInEveryTool()
    {
        var world = await WorldAsync(new CleaningScenario("stesso totale", CleaningEnd.Ready) { A = new(SupplierAnswer.Accepts) { FromMarketplace = true } });
        var stay = new { bookingId = world.BookingId };
        var (agreed, offered) = (world.WithGuarantee(50), world.WithGuarantee(70));

        var listed = (await RunAsync(world, FindWindow, stay)).Output!.Value.GetProperty("suppliers").EnumerateArray().Single(row => row.GetProperty("supplierId").GetGuid() == world.SupplierOf('A'));
        await world.HostAsksAsync('A');
        var asked = (await RunAsync(world, Status, stay)).Output!.Value.GetProperty("request");
        await world.SupplierChangesPriceAsync('A', 70);
        var answered = (await RunAsync(world, Status, stay)).Output!.Value.GetProperty("request");
        var withoutGuarantee = await RunAsync(world, SupplierAcceptOfferTool.Name, new { bookingId = world.BookingId, amount = 70 });
        var whole = await RunAsync(world, SupplierAcceptOfferTool.Name, new { bookingId = world.BookingId, amount = offered });

        Assert.Equal((agreed, true), (listed.GetProperty("price").GetDecimal(), listed.GetProperty("chargesCard").GetBoolean()));
        Assert.Equal(agreed, asked.GetProperty("price").GetDecimal());
        Assert.Equal(offered, answered.GetProperty("offer").GetProperty("amount").GetDecimal());
        Assert.Equal((AgentStepOutcome.Rejected, CleaningToolCodes.OfferChanged), (withoutGuarantee.Outcome, withoutGuarantee.ReasonCode));
        Assert.Equal((AgentStepOutcome.NeedsConfirmation, CleaningToolCodes.ChargesCard, offered), (whole.Outcome, whole.Confirmation?.Code, whole.Confirmation?.Amount));
        Assert.Equal(AgentAmounts.Format(60, "EUR"), whole.Confirmation!.Facts["limit"]);
    }

    // The request of the first supplier used to be closed before the second one was asked, and the second one could not be asked: the cleaning was left with nobody.
    [PostgresFact]
    public async Task Replace_WithASupplierThatIsBusy_IsRefusedAndKeepsWhoHasTheJob()
    {
        var world = await WorldAsync(new CleaningScenario("occupato", CleaningEnd.Ready) { Before = world => world.HostAsksAsync('A') });
        await world.FillAgendaAsync('B', new Moment(0, 9));

        var result = await RunAsync(world, SupplierReplaceTool.Name, new { bookingId = world.BookingId, supplierId = world.SupplierOf('B') });

        Assert.Equal((AgentStepOutcome.Rejected, ServiceRequestErrorCodes.CommitmentConflict), (result.Outcome, result.ReasonCode));
        await AssertStillWithAAsync(world);
    }

    [PostgresFact]
    public async Task Replace_AtAnHourThatHasPassed_IsRefusedAndKeepsWhoHasTheJob()
    {
        var world = await WorldAsync(new CleaningScenario("ora passata", CleaningEnd.Ready) { Before = world => world.HostAsksAsync('A') });
        factory.Clock.SetUtcNow(factory.At(0, 11, 30));

        var result = await RunAsync(
            world, SupplierReplaceTool.Name, new { bookingId = world.BookingId, supplierId = world.SupplierOf('B'), start = HouseTime.Of(factory.At(0, 11), null) });

        Assert.Equal((AgentStepOutcome.Rejected, BookingCleaningScheduleRules.StartInPast), (result.Outcome, result.ReasonCode));
        await AssertStillWithAAsync(world);
    }

    // No request is created for a supplier whose calendar cannot be read at that moment. An address that is not https is never opened: the reading fails without leaving the test.
    [PostgresFact]
    public async Task Replace_WithASupplierWhoseCalendarCannotBeRead_IsRefusedAndKeepsWhoHasTheJob()
    {
        var world = await WorldAsync(new CleaningScenario("calendario illeggibile", CleaningEnd.Ready) { Before = world => world.HostAsksAsync('A') });
        await world.InScopeAsync(services => services.GetRequiredService<AppDbContext>().SupplierProfiles.Where(profile => profile.OrgId == world.SupplierOf('B')).ExecuteUpdateAsync(set => set
            .SetProperty(profile => profile.CalendarSyncType, CalendarSyncType.ICalFeed)
            .SetProperty(profile => profile.IcalFeedUrl, "http://calendar.example.com/test.ics")));

        var result = await RunAsync(world, SupplierReplaceTool.Name, new { bookingId = world.BookingId, supplierId = world.SupplierOf('B') });

        Assert.Equal((AgentStepOutcome.Rejected, ServiceRequestErrorCodes.SlotUnavailable), (result.Outcome, result.ReasonCode));
        await AssertStillWithAAsync(world);
    }

    // Over the limit a person was asked first and found out after their yes that the supplier could not come.
    [PostgresFact]
    public async Task Request_ToASupplierThatIsBusy_IsRefusedBeforeAnybodyIsAsked()
    {
        var world = await WorldAsync(new CleaningScenario("occupato oltre il limite", CleaningEnd.Ready) { AgreedPrice = 75 });
        await world.FillAgendaAsync('A', new Moment(0, 9));

        var result = await RunAsync(world, SupplierRequestTool.Name, new { bookingId = world.BookingId, supplierId = world.SupplierOf('A') });

        Assert.Equal((AgentStepOutcome.Rejected, ServiceRequestErrorCodes.CommitmentConflict), (result.Outcome, result.ReasonCode));
        Assert.Null(result.Confirmation);
        Assert.Empty(await RequestsAsync(world));
    }

    // The list of the tools stops at the first suppliers of the screen. It says how many follow, and whoever the screen offers can still be asked.
    [PostgresFact]
    public async Task SuppliersBeyondTheFirstOnes_AreCountedAndCanStillBeAsked()
    {
        var world = await WorldAsync(new CleaningScenario("molti fornitori", CleaningEnd.Ready));
        var stay = new { bookingId = world.BookingId };
        var few = (await RunAsync(world, FindWindow, stay)).Output!.Value;
        await AddOwnSuppliersAsync(world, 10);
        var screen = (await world.InOrgAsync(services => services.GetRequiredService<IBookingCleaningAssignmentService>().GetOptionsAsync(world.OrgId, world.BookingId)))
            .Candidates.Select(candidate => candidate.SupplierOrgId).ToList();

        var many = (await RunAsync(world, FindWindow, stay)).Output!.Value;
        var asked = await RunAsync(world, SupplierRequestTool.Name, new { bookingId = world.BookingId, supplierId = world.SupplierOf('B') });

        Assert.False(few.TryGetProperty("suppliersLeftOut", out _));
        var shown = many.GetProperty("suppliers").EnumerateArray().Select(row => row.GetProperty("supplierId").GetGuid()).ToList();
        Assert.Equal(screen.Take(shown.Count), shown);
        Assert.DoesNotContain(world.SupplierOf('B'), shown);
        Assert.Equal(screen.Count - shown.Count, many.GetProperty("suppliersLeftOut").GetInt32());
        Assert.Equal((AgentStepOutcome.Ok, CleaningToolCodes.PriceAsked), (asked.Outcome, asked.ReasonCode));
        Assert.Equal(world.SupplierOf('B'), Assert.Single(await RequestsAsync(world)).SupplierOrgId);
    }

    private async Task<CleaningSimulation> WorldAsync(CleaningScenario scenario)
    {
        var world = new CleaningSimulation(factory, scenario, CleaningVariant.OneAgent);
        await world.PrepareAsync();
        return world;
    }

    private Task<string> HelperAsync(CleaningSimulation world) => OrgTeamHttp.AddMemberAsync(factory, world.OrgId, OrgRole.Collaborator, ["short-rent"]);

    // The flow of the house, started as two days before the departure, until it waits for a person about this tool.
    private static async Task<AgentWait> QuestionAsync(CleaningSimulation world, string tool)
    {
        await world.TriggerAsync(48);
        await world.SettleAsync();
        return await InDbAsync(world, db => db.AgentWaits.AsNoTracking().SingleAsync(wait => wait.OrgId == world.OrgId && wait.Tool == tool && wait.ResolvedAt == null));
    }

    private static Task<AgentAnswerResult> AnswerAsync(CleaningSimulation world, AgentWait question, string userId) => world.InOrgAsync(services =>
        services.GetRequiredService<IAgentQuestions>().AnswerAsync(world.OrgId, question.Id, userId, AgentAnswerOptions.Approve, null, CancellationToken.None));

    private static async Task AssertStillWithAAsync(CleaningSimulation world)
    {
        var request = Assert.Single(await RequestsAsync(world));
        Assert.Equal((world.SupplierOf('A'), ServiceRequestStatus.Richiesto), (request.SupplierOrgId, request.Status));
    }

    // Suppliers the host brought, named so that they come before the ones of the case in the list of the screen.
    private async Task AddOwnSuppliersAsync(CleaningSimulation world, int count)
    {
        var suppliers = new List<Guid>();
        for (var index = 0; index < count; index++)
            suppliers.Add((await SupplierCatalogTestData.SeedSupplierAsync(factory)).OrgId);

        await world.InScopeAsync(async services =>
        {
            var db = services.GetRequiredService<AppDbContext>();
            await db.SupplierProfiles.Where(profile => suppliers.Contains(profile.OrgId)).ExecuteUpdateAsync(set => set.SetProperty(profile => profile.GuestPortalMarketplaceEnabled, false));
            db.TrustedSuppliers.AddRange(suppliers.Select(supplier => ServiceRequestWorlds.Invited(world.OrgId, supplier)));
            await db.SaveChangesAsync();
        });
    }

    private static Task<AgentToolResult> RunAsync(CleaningSimulation world, string tool, object input, string? userId = null) =>
        world.InOrgAsync(services => services.GetRequiredService<IAgentToolRunner>().RunAsync(
            tool,
            new AgentToolCall(world.OrgId, userId ?? world.OwnerId, null, $"test:{Guid.NewGuid():N}", AgentJson.ToElement(input), DryRun: false),
            new AgentExecutionLimits(40, 150_000, 60, "EUR", AgentAutonomy.WithinLimits, [tool], null),
            CancellationToken.None));

    private static Task<List<ServiceRequest>> RequestsAsync(CleaningSimulation world) =>
        InDbAsync(world, db => db.ServiceRequests.AsNoTracking().Where(row => row.BookingId == world.BookingId).ToListAsync());

    private static Task<T> InDbAsync<T>(CleaningSimulation world, Func<AppDbContext, Task<T>> read) => world.InOrgAsync(services => read(services.GetRequiredService<AppDbContext>()));
}
