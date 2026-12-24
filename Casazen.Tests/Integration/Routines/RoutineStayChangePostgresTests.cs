using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.GuestPortal.Events;
using Casazen.Core.Models;
using Casazen.Core.Multitenancy;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Jobs;
using Casazen.Infrastructure.Routines.Services;
using Casazen.Core.GuestPortal;
using Casazen.Tests.Integration.Postgres;
using Casazen.Tests.Unit.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Casazen.Tests.Integration.Routines;

public sealed class StayChangeRoutineFactory : TodayCardsFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"Features:{FeatureFlags.RoutineStayChanges}"] = "true",
        }));
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IAiProvider>();
            services.AddSingleton(RoutineRig.SelectAllOperations());
        });
    }
}

public class RoutineStayChangePostgresTests(StayChangeRoutineFactory factory) : IClassFixture<StayChangeRoutineFactory>
{
    private static DateTime Today => TimeProvider.System.TodayInRome();

    [PostgresFact]
    public async Task OneMoreNight_AskedInThePortal_IsAppliedByTheRoutine_AndTheGuestIsWritten()
    {
        var (stay, _) = await SeedStayAsync();
        await SeedRoutineAsync(stay.OrgId, """{"kinds":["Extend"],"maxExtraNights":2}""");
        var before = factory.Emails.Sent.Count;

        await AskAsync(stay, stay.CheckOutDate.AddDays(1));
        await DispatchAsync();
        await DispatchAsync();

        var changed = await ReadAsync(stay.Id);
        Assert.Equal(stay.CheckOutDate.AddDays(1), changed.CheckOutDate);
        Assert.NotNull((await ChangeOfAsync(stay.Id)).ApprovedAt);
        Assert.Equal(before + 1, factory.Emails.Sent.Count);
        var result = Assert.Single((await ExecutionsAsync(stay.OrgId)).Select(RoutineRig.ResultOf));
        Assert.Equal((RoutineActionType.ApplyStayChange, RoutineActionOutcomes.Done), (result.Actions.Single().Type, result.Actions.Single().Outcome));
    }

    [PostgresFact]
    public async Task ARequestOutsideTheLimits_OrInTestMode_StaysWithTheHost()
    {
        var (tooLong, _) = await SeedStayAsync();
        await SeedRoutineAsync(tooLong.OrgId, """{"kinds":["Extend"],"maxExtraNights":1}""");
        var (shorter, _) = await SeedStayAsync();
        await SeedRoutineAsync(shorter.OrgId, """{"kinds":["Shorten"]}""");
        var (tried, _) = await SeedStayAsync();
        await SeedRoutineAsync(tried.OrgId, """{"kinds":["Extend"]}""", testMode: true);

        await AskAsync(tooLong, tooLong.CheckOutDate.AddDays(2));
        await AskAsync(shorter, shorter.CheckOutDate.AddDays(-1));
        await AskAsync(tried, tried.CheckOutDate.AddDays(1));
        await DispatchAsync();

        foreach (var (stay, code) in new[] { (tooLong, RoutineCodes.StayChangeOutsideLimits), (shorter, RoutineCodes.StayChangeOutsideLimits), (tried, null) })
        {
            Assert.Equal(stay.CheckOutDate, (await ReadAsync(stay.Id)).CheckOutDate);
            var change = await ChangeOfAsync(stay.Id);
            Assert.Equal((null, null), (change.ApprovedAt, change.RejectedAt));
            Assert.Equal(code, RoutineRig.ResultOf(Assert.Single(await ExecutionsAsync(stay.OrgId))).Actions.Single().Code);
        }
    }

    [PostgresFact]
    public async Task TwoGuestsWhoWantTheSameNight_OnlyOneGetsIt()
    {
        var (first, property) = await SeedStayAsync();
        var second = await factory.SeedBookingAsync(property, first.CheckOutDate.AddDays(1), AsDirect);
        await SeedRoutineAsync(first.OrgId, """{"kinds":["Extend"]}""");
        await AskAsync(first, first.CheckOutDate.AddDays(1));
        await AskAsync(second, second.CheckOutDate, second.CheckInDate.AddDays(-1));

        var results = await Task.WhenAll(ApplyAsync(first), ApplyAsync(second));

        Assert.Equal([RoutineActionOutcomes.Blocked, RoutineActionOutcomes.Done], results.Select(r => r.Outcome).Order());
        var stays = new[] { await ReadAsync(first.Id), await ReadAsync(second.Id) };
        Assert.True(stays[0].CheckOutDate <= stays[1].CheckInDate);
        Assert.Single(new[] { await ChangeOfAsync(first.Id), await ChangeOfAsync(second.Id) }, change => change.ApprovedAt is null);
    }

    [PostgresFact]
    public async Task TheTrial_SaysWhichStaysTheGuestCouldNotChange()
    {
        var (stay, property) = await SeedStayAsync();
        var fromAirbnb = await factory.SeedBookingAsync(property, stay.CheckOutDate.AddDays(5), b => b.Source = BookingSource.Airbnb);
        await SeedRoutineAsync(stay.OrgId, """{"kinds":["Extend"]}""", testMode: true);
        await using var scope = factory.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IBackgroundTenantScope>().EnterOrg(stay.OrgId);
        var routineId = await scope.ServiceProvider.GetRequiredService<AppDbContext>().Routines.Select(r => r.Id).SingleAsync();
        var routines = scope.ServiceProvider.GetRequiredService<IRoutineService>();
        async Task<RoutineSimulatedAction> TryOn(Booking booking) => Assert.Single((await routines.SimulateAsync(stay.OrgId, routineId, new { BookingId = booking.Id })).Actions);

        Assert.False((await TryOn(stay)).WouldBlock);
        Assert.Equal((true, RoutineCodes.StayChangeClosed), ((await TryOn(fromAirbnb)).WouldBlock, (await TryOn(fromAirbnb)).Code));
    }

    [PostgresFact]
    public async Task ARequestOfAnotherOrg_OrDeclinedMeanwhile_IsNeverApplied()
    {
        var (stay, _) = await SeedStayAsync();
        var (stranger, _) = await SeedStayAsync();
        await AskAsync(stay, stay.CheckOutDate.AddDays(1));

        Assert.Equal(RoutineCodes.StayChangeMissing, (await ApplyAsync(stay, stranger.OrgId)).Code);
        await factory.WithDbAsync(db => db.GuestStayChanges.IgnoreQueryFilters().Where(c => c.BookingId == stay.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(c => c.RejectedAt, DateTime.UtcNow)));
        Assert.Equal(RoutineCodes.StayChangeMissing, (await ApplyAsync(stay)).Code);
        Assert.Equal(stay.CheckOutDate, (await ReadAsync(stay.Id)).CheckOutDate);
    }

    private static void AsDirect(Booking booking)
    {
        booking.Source = BookingSource.Direct;
        booking.PaymentOption = PaymentOption.OnSite;
    }

    private async Task<(Booking Stay, Property Property)> SeedStayAsync()
    {
        var property = await factory.SeedPropertyAsync($"auth0|stay-change-{Guid.NewGuid():N}");
        await factory.WithDbAsync(async db =>
        {
            CommercialTestWorkspace.Activate(await db.Orgs.SingleAsync(o => o.Id == property.OrgId), "ai");
            await db.SaveChangesAsync();
        });
        return (await factory.SeedBookingAsync(property, Today.AddDays(20), AsDirect), property);
    }

    private Task SeedRoutineAsync(Guid orgId, string config, bool testMode = false) => factory.WithDbAsync(async db =>
    {
        db.Routines.Add(new Routine
        {
            OrgId = orgId,
            Name = "Notti in più TEST",
            EventType = RoutineEventType.StayChangeRequested,
            EventConfig = "{}",
            ConditionJson = "{}",
            ActionsJson = RoutineRig.Actions(("ApplyStayChange", config)),
            Active = true,
            TestMode = testMode,
        });
        await db.SaveChangesAsync();
    });

    private async Task AskAsync(Booking stay, DateTime departure, DateTime? arrival = null)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var link = (await scope.ServiceProvider.GetRequiredService<IGuestPortalLinkService>().GetOrCreateAsync(stay.OrgId, stay.Id, createdByUserId: null))!.Link.Token;
        using var guest = factory.CreateClient();
        object Asked(decimal? expectedTotal) => new
        {
            arrival = DateOnly.FromDateTime(arrival ?? stay.CheckInDate),
            departure = DateOnly.FromDateTime(departure),
            adults = stay.NumberOfGuests,
            childrenAges = Array.Empty<int>(),
            expectedTotal,
        };

        var quote = await guest.PostAsJsonAsync($"/api/public/guest-portal/{link}/stay-change/quote", Asked(null));
        Assert.True(quote.IsSuccessStatusCode, await quote.Content.ReadAsStringAsync());
        var total = (await quote.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("newTotal").GetDecimal();
        Assert.Equal(HttpStatusCode.OK, (await guest.PostAsJsonAsync($"/api/public/guest-portal/{link}/stay-change", Asked(total))).StatusCode);
    }

    private async Task DispatchAsync()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await ActivatorUtilities.CreateInstance<OutboxDispatcherJob>(scope.ServiceProvider).ExecuteAsync(CancellationToken.None);
    }

    private async Task<RoutineActionResult> ApplyAsync(Booking stay, Guid? orgId = null)
    {
        var change = await ChangeOfAsync(stay.Id);
        Assert.True(RoutineAction.TryParse(RoutineRig.Json("""{"type":"ApplyStayChange","config":{"kinds":["Extend"]}}"""), out var action));
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<RoutineStayChangeAction>().ExecuteAsync(
            orgId ?? stay.OrgId, 0, action, RoutinePayload.Normalize(new GuestStayChangeRequestedPayload(stay.Id, stay.PropertyId, change.Id)), CancellationToken.None);
    }

    private async Task<Booking> ReadAsync(Guid id)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().Bookings.IgnoreQueryFilters().AsNoTracking().SingleAsync(b => b.Id == id);
    }

    private async Task<GuestStayChange> ChangeOfAsync(Guid bookingId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().GuestStayChanges.IgnoreQueryFilters().AsNoTracking().SingleAsync(c => c.BookingId == bookingId);
    }

    private async Task<List<RoutineExecution>> ExecutionsAsync(Guid orgId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().RoutineExecutions.IgnoreQueryFilters().AsNoTracking().Where(e => e.OrgId == orgId).ToListAsync();
    }
}
