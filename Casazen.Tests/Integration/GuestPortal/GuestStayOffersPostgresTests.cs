using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.GuestPortal;
using Casazen.Core.GuestPortal.Contracts;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Email.Templates;
using Casazen.Infrastructure.GuestPortal.Services;
using Casazen.Tests.Integration.Agents.Stays;
using Casazen.Tests.Integration.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Casazen.Tests.Integration.GuestPortal;

/// <summary>An offer of other dates without any agent: what the guest agrees to, how long it holds and who still has to say yes.</summary>
[Collection(StaySimulations.Name)]
public sealed class GuestStayOffersPostgresTests(StaySimulationFactory factory)
{
    private const int First = StaySimulation.Arrival;
    private const int Last = StaySimulation.Arrival + StaySimulation.Nights;

    [PostgresFact]
    public async Task Offer_ShowsInThePortalAndToTheHost_AndHoldsNothing()
    {
        var world = await WorldAsync();
        var offer = await OfferAsync(world, Last + 1);

        var portal = await PortalAsync(world, client => client.GetFromJsonAsync<JsonElement>("stay-change"));
        var host = await factory.CreateAuthenticatedClient(world.OwnerId).GetFromJsonAsync<JsonElement>($"/api/bookings/{world.StayId}/guest-stay-change");

        foreach (var shown in new[] { portal.GetProperty("offer"), host.GetProperty("offer") })
        {
            Assert.Equal(offer.Id, shown.GetProperty("id").GetGuid());
            Assert.Equal(offer.Terms.NewTotal, shown.GetProperty("newTotal").GetDecimal());
            Assert.Equal(world.Day(Last + 1), DateOnly.Parse(shown.GetProperty("departure").GetString()!, System.Globalization.CultureInfo.InvariantCulture));
        }

        Assert.Equal(world.Day(Last), DateOnly.FromDateTime((await world.StayAsync()).CheckOutDate));
        Assert.Contains(factory.Notifications.Emails, mail => mail.To == world.GuestEmail && mail.Template == EmailTemplates.Names.GuestStayOffer);
    }

    [PostgresFact]
    public async Task Make_TwiceWithTheSameIdentifier_IsOneOffer()
    {
        var world = await WorldAsync();
        var id = Guid.NewGuid();

        var first = await OfferAsync(world, Last + 1, id: id);
        world.Wait(TimeSpan.FromMinutes(5));
        var second = await OfferAsync(world, Last + 1, id: id);

        Assert.Equal(first.Terms.ExpiresAt, second.Terms.ExpiresAt);
        Assert.Equal(1, await world.OffersMadeAsync());
    }

    [PostgresFact]
    public async Task NewOffer_TakesThePlaceOfTheOneBefore()
    {
        var world = await WorldAsync();
        var before = await OfferAsync(world, Last + 1);
        world.Wait(TimeSpan.FromMinutes(5));
        var after = await OfferAsync(world, Last + 2);

        Assert.Equal(HttpStatusCode.Conflict, await AnswerAsync(world, before.Id, "accept"));
        Assert.Equal(HttpStatusCode.OK, await AnswerAsync(world, after.Id, "accept"));
        Assert.Equal(world.Day(Last + 2), DateOnly.FromDateTime((await world.StayAsync()).CheckOutDate));
    }

    [PostgresFact]
    public async Task Decline_TwiceIsTheSame_AndNoLaterYesCounts()
    {
        var world = await WorldAsync();
        var offer = await OfferAsync(world, Last + 1);

        Assert.Equal(HttpStatusCode.NoContent, await AnswerAsync(world, offer.Id, "decline"));
        Assert.Equal(HttpStatusCode.NoContent, await AnswerAsync(world, offer.Id, "decline"));
        Assert.Equal(HttpStatusCode.Conflict, await AnswerAsync(world, offer.Id, "accept"));
        Assert.Equal(GuestStayOfferState.Declined, (await world.OfferAsync())!.State);
    }

    [PostgresFact]
    public async Task Accept_AfterTheEnd_ChangesNothing()
    {
        var world = await WorldAsync();
        var offer = await OfferAsync(world, Last + 1);

        world.Wait(offer.Terms.ExpiresAt - world.Now);

        Assert.Equal(GuestStayOfferState.Expired, (await world.OfferAsync())!.State);
        Assert.Equal(HttpStatusCode.Conflict, await AnswerAsync(world, offer.Id, "accept"));
        Assert.Equal(world.Day(Last), DateOnly.FromDateTime((await world.StayAsync()).CheckOutDate));
    }

    [PostgresFact]
    public async Task Withdraw_ByTheHost_EndsTheOffer_AndNobodyElseCan()
    {
        var world = await WorldAsync();
        var offer = await OfferAsync(world, Last + 1);
        var other = await WorldAsync();
        var path = $"/api/bookings/{world.StayId}/guest-stay-change/offer/{offer.Id}/withdraw";

        Assert.Equal(HttpStatusCode.Unauthorized, (await factory.CreateClient().PostAsync(path, null)).StatusCode);
        Assert.Contains((await factory.CreateAuthenticatedClient(other.OwnerId).PostAsync(path, null)).StatusCode, new[] { HttpStatusCode.NotFound, HttpStatusCode.Forbidden });
        Assert.Equal(GuestStayOfferState.Open, (await world.OfferAsync())!.State);

        Assert.Equal(HttpStatusCode.NoContent, (await factory.CreateAuthenticatedClient(world.OwnerId).PostAsync(path, null)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, await AnswerAsync(world, offer.Id, "accept"));
        Assert.Equal(GuestStayOfferState.Withdrawn, (await world.OfferAsync())!.State);
    }

    // The link of a guest opens one stay: an offer made to somebody else is not there.
    [PostgresFact]
    public async Task Accept_WithTheLinkOfAnotherStay_IsRefused()
    {
        var world = await WorldAsync();
        var offer = await OfferAsync(world, Last + 1);
        var other = await WorldAsync();

        Assert.Equal(HttpStatusCode.Conflict, await AnswerAsync(other, offer.Id, "accept"));
        Assert.Equal(GuestStayOfferState.Open, (await world.OfferAsync())!.State);
    }

    [PostgresFact]
    public async Task Latest_WithTheAgentsOff_IsNothing()
    {
        var world = await WorldAsync();
        await OfferAsync(world, Last + 1);
        var off = new Mock<IFeatureFlags>();
        off.Setup(flags => flags.IsEnabled(It.IsAny<string>())).Returns((string name) => name != FeatureFlags.AgentEngine);

        Assert.Null(await world.InOrgAsync(services =>
            ActivatorUtilities.CreateInstance<GuestStayOffers>(services, off.Object).LatestAsync(world.OrgId, world.StayId, CancellationToken.None)));
    }

    // The person who offered agreed to give back 100: a yes that would now give back 130 goes to a person again, and so does one given for somebody who may not move money.
    [PostgresTheory]
    [InlineData(100, true, GuestStayOfferState.Accepted)]
    [InlineData(130, true, GuestStayOfferState.WaitsForHost)]
    [InlineData(100, false, GuestStayOfferState.WaitsForHost)]
    public async Task Accept_WithMoneyToGiveBack_FollowsWhatThePersonAgreed(int refundNow, bool mayPay, GuestStayOfferState expected)
    {
        var world = await WorldAsync();
        var stay = await world.StayAsync();
        var access = new Mock<Casazen.Core.Agents.Contracts.IAgentAccess>();
        access.Setup(a => a.CanAsync(world.OrgId, world.OwnerId, "payment.write", world.HouseId, It.IsAny<CancellationToken>())).ReturnsAsync(mayPay);
        access.Setup(a => a.CanAsync(world.OrgId, world.OwnerId, "booking.write", world.HouseId, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var saved = new List<HostBookingUpdate>();
        var bookings = new Mock<IHostBookingService>();
        bookings.Setup(b => b.UpdateAsync(It.IsAny<HostBookingUpdate>(), It.IsAny<CancellationToken>()))
            .Callback((HostBookingUpdate update, CancellationToken _) => saved.Add(update));
        var wish = new StayWish(world.Day(First), world.Day(Last - 1), 2, []);

        var state = await world.InOrgAsync(async services =>
        {
            BookingEditQuote Quote(decimal refund) => new("EUR", stay.TotalPrice, stay.TotalPrice - 100m, stay.TotalPrice, -100m, BookingSettlementAction.Refund, refund, 0m);
            var changes = new Mock<IGuestStayChangeService>();
            changes.Setup(c => c.IsOpen(It.IsAny<Booking>())).Returns(true);
            changes.Setup(c => c.QuoteAsync(It.IsAny<Booking>(), It.IsAny<StayWish>(), It.IsAny<CancellationToken>())).ReturnsAsync(Quote(refundNow));
            var offers = ActivatorUtilities.CreateInstance<GuestStayOffers>(services, changes.Object, bookings.Object, access.Object);
            var offer = await offers.MakeAsync(stay, wish, Quote(100m), Guid.NewGuid(), world.OwnerId, CancellationToken.None);
            return (await offers.AcceptAsync(stay, offer.Id, CancellationToken.None)).State;
        });

        Assert.Equal(expected, state);
        Assert.Equal(expected == GuestStayOfferState.Accepted ? 1 : 0, saved.Count);
        Assert.All(saved, update =>
        {
            Assert.True(update.CanMoveMoney);
            Assert.Equal(world.OwnerId, update.RequestedByUserId);
        });
    }

    // A payment that is still going leaves the offer where it was: the guest tries again, and nothing waits for the host.
    [PostgresFact]
    public async Task Accept_WhileSomethingElseIsGoingOn_LeavesTheOfferOpen()
    {
        var world = await WorldAsync();
        var offer = await OfferAsync(world, Last + 1);
        var bookings = new Mock<IHostBookingService>();
        bookings.Setup(b => b.UpdateAsync(It.IsAny<HostBookingUpdate>(), It.IsAny<CancellationToken>())).ThrowsAsync(new DomainConflictException("payment_in_progress", "PaymentInProgress"));

        var stay = await world.StayAsync();
        await Assert.ThrowsAsync<DomainConflictException>(() => world.InOrgAsync(services =>
            ActivatorUtilities.CreateInstance<GuestStayOffers>(services, bookings.Object).AcceptAsync(stay, offer.Id, CancellationToken.None)));

        Assert.Equal(GuestStayOfferState.Open, (await world.OfferAsync())!.State);
        Assert.Equal(0, await world.InOrgAsync(services => services.GetRequiredService<AppDbContext>().GuestStayChanges.CountAsync(change => change.BookingId == world.StayId)));
        Assert.Equal(HttpStatusCode.OK, await AnswerAsync(world, offer.Id, "accept"));
    }

    private async Task<StaySimulation> WorldAsync()
    {
        var world = new StaySimulation(factory);
        await world.BeginAsync(ProviderFault.None);
        await world.AddGuestStayAsync();
        return world;
    }

    private static async Task<GuestStayOffer> OfferAsync(StaySimulation world, int departure, Guid? id = null)
    {
        var stay = await world.StayAsync();
        var wish = new StayWish(world.Day(First), world.Day(departure), 2, []);
        return await world.InOrgAsync(async services =>
        {
            var quote = await services.GetRequiredService<IGuestStayChangeService>().QuoteAsync(stay, wish, CancellationToken.None);
            return await services.GetRequiredService<IGuestStayOffers>().MakeAsync(stay, wish, quote, id ?? Guid.NewGuid(), world.OwnerId, CancellationToken.None);
        });
    }

    private Task<HttpStatusCode> AnswerAsync(StaySimulation world, Guid offerId, string word) => PortalAsync(world, async client =>
    {
        using var response = await client.PostAsync($"stay-change/offer/{offerId}/{word}", null);
        return response.StatusCode;
    });

    private async Task<T> PortalAsync<T>(StaySimulation world, Func<HttpClient, Task<T>> visit)
    {
        var token = await world.InOrgAsync(async services => (await services.GetRequiredService<IGuestPortalLinkService>().GetOrCreateAsync(world.OrgId, world.StayId, null))!.Link.Token);
        using var client = factory.CreateClient();
        client.BaseAddress = new Uri(client.BaseAddress!, $"/api/public/guest-portal/{token}/");
        return await visit(client);
    }
}
