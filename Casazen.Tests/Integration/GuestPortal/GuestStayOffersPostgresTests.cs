using System.Globalization;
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

public enum StayOfferEnding
{
    GuestAccepts,
    GuestAcceptsAndNobodyMayApply,
    HostRefusesWhatTheGuestAccepted,
    GuestDeclines,
    TimeRunsOut,
    HostWithdraws,
    NightsAreTaken,
    PriceChanges,
    HostChangesTheStay,
}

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
            Assert.Equal(world.Day(Last + 1), DateOnly.Parse(shown.GetProperty("departure").GetString()!, CultureInfo.InvariantCulture));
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

    // The two halves of a double click: the second reads the answer before the first writes it, and the stay after.
    [PostgresFact]
    public async Task Offer_AcceptedWhileItIsRead_IsAcceptedAndNotOver()
    {
        var world = await WorldAsync();
        var offer = await OfferAsync(world, Last + 1);
        var clock = new Mock<TimeProvider> { CallBase = true };
        clock.Setup(time => time.GetUtcNow()).Returns(() =>
        {
            Assert.Equal(HttpStatusCode.OK, Task.Run(() => AnswerAsync(world, offer.Id, "accept")).GetAwaiter().GetResult());
            return new DateTimeOffset(world.Now, TimeSpan.Zero);
        });

        var read = await world.InOrgAsync(services => ActivatorUtilities.CreateInstance<GuestStayOffers>(services, clock.Object).LatestAsync(world.OrgId, world.StayId, CancellationToken.None));

        clock.Verify(time => time.GetUtcNow(), Times.Once);
        Assert.Equal(GuestStayOfferState.Accepted, read!.State);
    }

    // The two halves of a double click: the first writes the yes of the guest, the second applies it, and then the first comes to apply it with the yes as it had written it.
    [PostgresFact]
    public async Task Accept_AppliedByTheOtherHalfAfterTheYesWasWritten_IsAcceptedAndNotStale()
    {
        var world = await WorldAsync();
        var offer = await OfferAsync(world, Last + 1);
        var stay = await world.StayAsync();
        var other = new List<HttpStatusCode>();
        var access = new Mock<Casazen.Core.Agents.Contracts.IAgentAccess>();
        access.Setup(a => a.CanAsync(world.OrgId, world.OwnerId, It.IsAny<string>(), world.HouseId, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            if (other.Count == 0)
                other.Add(Task.Run(() => AnswerAsync(world, offer.Id, "accept")).GetAwaiter().GetResult());
            return true;
        });

        var answer = await world.InOrgAsync(services =>
            ActivatorUtilities.CreateInstance<GuestStayOffers>(services, access.Object).AcceptAsync(stay, offer.Id, CancellationToken.None));

        Assert.Equal([HttpStatusCode.OK], other);
        Assert.Equal(GuestStayOfferState.Accepted, answer.State);
        Assert.NotNull(answer.Change?.ApprovedAt);
        Assert.Equal(GuestStayOfferState.Accepted, (await world.OfferAsync())!.State);
        Assert.Equal(world.Day(Last + 1), DateOnly.FromDateTime((await world.StayAsync()).CheckOutDate));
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

    [PostgresTheory]
    [InlineData(StayOfferEnding.GuestAccepts, "accepted")]
    [InlineData(StayOfferEnding.GuestAcceptsAndNobodyMayApply, "accepted_to_confirm")]
    [InlineData(StayOfferEnding.HostRefusesWhatTheGuestAccepted, "withdrawn")]
    [InlineData(StayOfferEnding.GuestDeclines, "declined")]
    [InlineData(StayOfferEnding.TimeRunsOut, "expired")]
    [InlineData(StayOfferEnding.HostWithdraws, "withdrawn")]
    [InlineData(StayOfferEnding.NightsAreTaken, "unavailable")]
    [InlineData(StayOfferEnding.PriceChanges, "unavailable")]
    [InlineData(StayOfferEnding.HostChangesTheStay, "unavailable")]
    public async Task LastOffer_TellsGuestAndHostHowItEnded(StayOfferEnding ending, string status)
    {
        var world = await WorldAsync();
        using var host = await ManagerAsync(world);
        var offer = await OfferAsync(world, Last + 1);
        Assert.All(await LastOffersAsync(world, host), last => Assert.Equal(JsonValueKind.Null, last.ValueKind));

        world.Wait(TimeSpan.FromMinutes(20));
        var ended = await EndAsync(world, host, offer, ending);
        world.Wait(TimeSpan.FromMinutes(20));

        Assert.All(await LastOffersAsync(world, host), last =>
        {
            Assert.Equal(offer.Id, last.GetProperty("id").GetGuid());
            Assert.Equal(status, last.GetProperty("status").GetString());
            Assert.Equal(ended, last.GetProperty("closedAt").GetDateTime());
            Assert.Equal(Written(world.Day(First)), last.GetProperty("checkIn").GetString());
            Assert.Equal(Written(world.Day(Last + 1)), last.GetProperty("checkOut").GetString());
            Assert.Equal(offer.Terms.NewTotal, last.GetProperty("total").GetDecimal());
            Assert.Equal("EUR", last.GetProperty("currency").GetString());
        });
    }

    // The guest of a cancelled stay has no portal any more: only the host is told.
    [PostgresFact]
    public async Task LastOffer_OfACancelledStay_IsUnavailable()
    {
        var world = await WorldAsync();
        using var host = await ManagerAsync(world);
        await OfferAsync(world, Last + 1);
        world.Wait(TimeSpan.FromMinutes(20));
        var ended = world.Now;
        await world.InOrgAsync(services =>
            services.GetRequiredService<IBookingCancellationService>().CancelAsync(new BookingCancellationRequest(world.StayId, null, "Prova", world.OwnerId), CancellationToken.None));

        world.Wait(TimeSpan.FromDays(2));
        var last = await HostLastOfferAsync(host, world.StayId);

        Assert.Equal("unavailable", last.GetProperty("status").GetString());
        Assert.Equal(ended, last.GetProperty("closedAt").GetDateTime());
    }

    [PostgresFact]
    public async Task LastOffer_StaysForAWeek()
    {
        var world = await WorldAsync();
        using var host = await ManagerAsync(world);
        var offer = await OfferAsync(world, Last + 1);
        await AnswerAsync(world, offer.Id, "decline");

        world.Wait(TimeSpan.FromDays(7));
        Assert.All(await LastOffersAsync(world, host), last => Assert.Equal("declined", last.GetProperty("status").GetString()));

        world.Wait(TimeSpan.FromSeconds(1));
        Assert.All(await LastOffersAsync(world, host), last => Assert.Equal(JsonValueKind.Null, last.ValueKind));
    }

    [PostgresFact]
    public async Task LastOffer_WithANewOneOpen_IsNothing()
    {
        var world = await WorldAsync();
        using var host = await ManagerAsync(world);
        await AnswerAsync(world, (await OfferAsync(world, Last + 1)).Id, "decline");
        world.Wait(TimeSpan.FromMinutes(5));
        var open = await OfferAsync(world, Last + 2);

        Assert.All(await LastOffersAsync(world, host), last => Assert.Equal(JsonValueKind.Null, last.ValueKind));
        Assert.Equal(open.Id, (await PortalAsync(world, client => client.GetFromJsonAsync<JsonElement>("stay-change"))).GetProperty("offer").GetProperty("id").GetGuid());
    }

    // An offer left without an answer ran out: the arrival of the guest, days later, does not turn it into nights that were not free.
    [PostgresFact]
    public async Task LastOffer_WithoutAnAnswer_IsStillExpiredAfterTheArrival()
    {
        var world = await WorldAsync();
        using var host = await ManagerAsync(world);
        world.Wait(TimeSpan.FromDays(First - 2));
        var offer = await OfferAsync(world, Last + 1);

        world.Wait(TimeSpan.FromDays(4));

        Assert.All(await LastOffersAsync(world, host), last =>
        {
            Assert.Equal("expired", last.GetProperty("status").GetString());
            Assert.Equal(offer.Terms.ExpiresAt, last.GetProperty("closedAt").GetDateTime());
        });
    }

    [PostgresFact]
    public async Task LastOffer_EndedByAChangeOfTheStay_StaysTheSameAfterItsTimeAndOtherChanges()
    {
        var world = await WorldAsync();
        using var host = await ManagerAsync(world);
        var offer = await OfferAsync(world, Last + 1);
        world.Wait(TimeSpan.FromMinutes(20));
        var ended = await EndAsync(world, host, offer, StayOfferEnding.HostChangesTheStay);

        world.Wait(TimeSpan.FromDays(2));
        await ChangeStayAsync(world, Last + 3);

        Assert.All(await LastOffersAsync(world, host), last =>
        {
            Assert.Equal("unavailable", last.GetProperty("status").GetString());
            Assert.Equal(ended, last.GetProperty("closedAt").GetDateTime());
        });
    }

    [PostgresFact]
    public async Task LastOffer_IsOnlyOfItsStayAndItsOrganization()
    {
        var world = await WorldAsync();
        using var host = await ManagerAsync(world);
        await AnswerAsync(world, (await OfferAsync(world, Last + 1)).Id, "decline");
        var neighbour = await world.AddStayAsync(world.HouseId, Last + 4, Last + 6);
        var other = await WorldAsync();
        using var stranger = await ManagerAsync(other);
        using var collaborator = factory.CreateAuthenticatedClient(await OrgTeamHttp.AddMemberAsync(factory, world.OrgId, OrgRole.Collaborator, ["short-rent"]));
        using var anonymous = factory.CreateClient();
        var path = $"/api/bookings/{world.StayId}/guest-stay-change";

        Assert.All(await LastOffersAsync(world, host), last => Assert.Equal("declined", last.GetProperty("status").GetString()));
        Assert.All(await LastOffersAsync(world, host, neighbour), last => Assert.Equal(JsonValueKind.Null, last.ValueKind));
        Assert.All(await LastOffersAsync(other, stranger), last => Assert.Equal(JsonValueKind.Null, last.ValueKind));
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await collaborator.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(path)).StatusCode);
    }

    private async Task<DateTime> EndAsync(StaySimulation world, HttpClient host, GuestStayOffer offer, StayOfferEnding ending)
    {
        var path = $"/api/bookings/{world.StayId}/guest-stay-change";
        switch (ending)
        {
            case StayOfferEnding.GuestAccepts:
                Assert.Equal(HttpStatusCode.OK, await AnswerAsync(world, offer.Id, "accept"));
                break;
            case StayOfferEnding.GuestAcceptsAndNobodyMayApply:
                await world.OwnerLosesAccessAsync();
                Assert.Equal(HttpStatusCode.OK, await AnswerAsync(world, offer.Id, "accept"));
                break;
            case StayOfferEnding.HostRefusesWhatTheGuestAccepted:
                await world.OwnerLosesAccessAsync();
                Assert.Equal(HttpStatusCode.OK, await AnswerAsync(world, offer.Id, "accept"));
                world.Wait(TimeSpan.FromHours(1));
                Assert.Equal(HttpStatusCode.NoContent, (await host.PostAsync($"{path}/{offer.Id}/decline", null)).StatusCode);
                break;
            case StayOfferEnding.GuestDeclines:
                Assert.Equal(HttpStatusCode.NoContent, await AnswerAsync(world, offer.Id, "decline"));
                break;
            case StayOfferEnding.TimeRunsOut:
                world.Wait(offer.Terms.ExpiresAt - world.Now);
                break;
            case StayOfferEnding.HostWithdraws:
                Assert.Equal(HttpStatusCode.NoContent, (await host.PostAsync($"{path}/offer/{offer.Id}/withdraw", null)).StatusCode);
                break;
            case StayOfferEnding.NightsAreTaken:
                await world.AddStayAsync(world.HouseId, Last, Last + 2);
                Assert.Equal(HttpStatusCode.Conflict, await AnswerAsync(world, offer.Id, "accept"));
                break;
            case StayOfferEnding.PriceChanges:
                await world.ChangeHouseAsync(house => house.NightlyRate = 150m);
                Assert.Equal(HttpStatusCode.Conflict, await AnswerAsync(world, offer.Id, "accept"));
                break;
            case StayOfferEnding.HostChangesTheStay:
                await ChangeStayAsync(world, Last + 2);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(ending), ending, null);
        }

        return world.Now;
    }

    private static Task ChangeStayAsync(StaySimulation world, int departure) => world.InOrgAsync(services =>
        services.GetRequiredService<IHostBookingService>().UpdateAsync(
            new HostBookingUpdate(world.StayId, Midnight(world.Day(First)), Midnight(world.Day(departure)), 2, 0, [], string.Empty, RequestedByUserId: world.OwnerId, CanMoveMoney: true, GuestWillPay: true),
            CancellationToken.None));

    private static DateTime Midnight(DateOnly day) => DateTime.SpecifyKind(day.ToDateTime(TimeOnly.MinValue), DateTimeKind.Utc);

    private static string Written(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    // Not the person who offered: that one may lose the access while the offer is open.
    private async Task<HttpClient> ManagerAsync(StaySimulation world) =>
        factory.CreateAuthenticatedClient(await OrgTeamHttp.AddMemberAsync(factory, world.OrgId, OrgRole.PropertyManager, ["short-rent"]));

    private async Task<JsonElement[]> LastOffersAsync(StaySimulation world, HttpClient host, Guid? stayId = null)
    {
        var guest = await PortalAsync(world, client => client.GetFromJsonAsync<JsonElement>("stay-change"), stayId);
        return [guest.GetProperty("lastOffer"), await HostLastOfferAsync(host, stayId ?? world.StayId)];
    }

    private static async Task<JsonElement> HostLastOfferAsync(HttpClient host, Guid stayId) =>
        (await host.GetFromJsonAsync<JsonElement>($"/api/bookings/{stayId}/guest-stay-change")).GetProperty("lastOffer");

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

    private async Task<T> PortalAsync<T>(StaySimulation world, Func<HttpClient, Task<T>> visit, Guid? stayId = null)
    {
        var token = await world.InOrgAsync(async services =>
            (await services.GetRequiredService<IGuestPortalLinkService>().GetOrCreateAsync(world.OrgId, stayId ?? world.StayId, null))!.Link.Token);
        using var client = factory.CreateClient();
        client.BaseAddress = new Uri(client.BaseAddress!, $"/api/public/guest-portal/{token}/");
        return await visit(client);
    }
}
