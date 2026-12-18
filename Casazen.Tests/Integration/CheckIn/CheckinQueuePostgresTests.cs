using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Core.CheckIn.Entities;
using Casazen.Core.CheckIn.Services;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Multitenancy;
using Casazen.Infrastructure.CheckIn.Services;
using Casazen.Tests.Integration.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration;

public class CheckinQueuePostgresTests(WorkspaceFeaturesFactory factory) : IClassFixture<WorkspaceFeaturesFactory>
{
    private const string Manager = "PropertyOwner,PropertyManager";

    [PostgresFact]
    public async Task Queue_ListsTheCallersBookingsByBucket_AndAnotherOrgSeesNone()
    {
        var hostId = $"auth0|queue-{Guid.NewGuid():N}";
        var otherId = $"auth0|queue-other-{Guid.NewGuid():N}";
        var property = await factory.SeedPropertyAsync(hostId);
        var otherProperty = await factory.SeedPropertyAsync(otherId);
        var booking = await factory.SeedBookingAsync(property, DateTime.UtcNow.AddDays(3));
        await ActivateIdentificationAsync(property.OrgId, otherProperty.OrgId);
        using var host = factory.CreateAuthenticatedClient(hostId, Manager);
        using var other = factory.CreateAuthenticatedClient(otherId, Manager);

        var queue = await host.GetFromJsonAsync<JsonElement>($"/api/checkin-queue?filter=awaitingGuest&propertyId={property.Id}");
        var item = Assert.Single(queue.GetProperty("items").EnumerateArray());
        Assert.Equal(booking.Id, item.GetProperty("bookingId").GetGuid());
        Assert.Equal("Europe/Rome", item.GetProperty("timezone").GetString());
        Assert.Equal(JsonValueKind.Null, item.GetProperty("caseKind").ValueKind);
        Assert.Contains(item.GetProperty("steps").EnumerateArray(), s => s.GetProperty("key").GetString() == "checkin");
        Assert.Equal(1, queue.GetProperty("counts").GetProperty("awaitingGuest").GetInt32());
        Assert.Equal(0, queue.GetProperty("counts").GetProperty("toVerify").GetInt32());

        var foreign = await other.GetFromJsonAsync<JsonElement>($"/api/checkin-queue?filter=awaitingGuest&propertyId={property.Id}");
        Assert.Empty(foreign.GetProperty("items").EnumerateArray());
        Assert.Equal(0, foreign.GetProperty("counts").GetProperty("awaitingGuest").GetInt32());
    }

    [PostgresFact]
    public async Task Queue_RefusesAPeriodTooLong_AndAPageTooBig()
    {
        var hostId = $"auth0|queue-limits-{Guid.NewGuid():N}";
        var property = await factory.SeedPropertyAsync(hostId);
        await ActivateIdentificationAsync(property.OrgId);
        using var host = factory.CreateAuthenticatedClient(hostId, Manager);

        var period = await host.GetAsync("/api/checkin-queue?from=2026-01-01&to=2026-06-01");
        var page = await host.GetAsync("/api/checkin-queue?pageSize=500");

        Assert.Equal(HttpStatusCode.UnprocessableEntity, period.StatusCode);
        Assert.Contains(CheckinQueueErrors.PeriodInvalid, await period.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, page.StatusCode);
        Assert.Contains(CheckinQueueErrors.PageInvalid, await page.Content.ReadAsStringAsync());
    }

    [PostgresFact]
    public async Task Alerts_ClaimEachBookingAndEventOnce_AndStayInTheirOrg()
    {
        var hostId = $"auth0|queue-alerts-{Guid.NewGuid():N}";
        var otherId = $"auth0|queue-alerts-other-{Guid.NewGuid():N}";
        var property = await factory.SeedPropertyAsync(hostId);
        var otherProperty = await factory.SeedPropertyAsync(otherId);
        var soon = await factory.SeedBookingAsync(property, DateTime.UtcNow.AddDays(1));
        var later = await factory.SeedBookingAsync(property, DateTime.UtcNow.AddDays(20));

        var first = await RaiseAsync(property.OrgId, soon.Id, later.Id);
        var second = await RaiseAsync(property.OrgId, soon.Id, later.Id);
        var foreign = await RaiseAsync(otherProperty.OrgId, soon.Id);

        Assert.Equal(1, first);
        Assert.Equal(0, second);
        Assert.Equal(0, foreign);
        await factory.WithDbAsync(async db =>
        {
            var claims = await db.Set<CheckinQueueAlert>().IgnoreQueryFilters().Where(a => a.BookingId == soon.Id || a.BookingId == later.Id).ToListAsync();
            var claim = Assert.Single(claims);
            Assert.Equal(soon.Id, claim.BookingId);
            Assert.Equal(property.OrgId, claim.OrgId);
            Assert.Equal(CheckinQueueEvents.Incomplete48h, claim.Event);
        });
    }

    [PostgresFact]
    public async Task Preferences_OfferTheQueueEvents_WhenTheFlagIsOn()
    {
        var hostId = $"auth0|queue-prefs-{Guid.NewGuid():N}";
        await factory.SeedPropertyAsync(hostId);
        using var host = factory.CreateAuthenticatedClient(hostId, Manager);

        var body = await host.GetStringAsync("/api/me/notification-preferences");

        Assert.Contains(nameof(NotificationEventType.IdentityToVerify), body);
        Assert.Contains(nameof(NotificationEventType.CheckInIncompleteBeforeArrival), body);
    }

    private async Task<int> RaiseAsync(Guid orgId, params Guid[] bookingIds)
    {
        using var scope = factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<IBackgroundTenantScope>().EnterOrg(orgId);
        return await scope.ServiceProvider.GetRequiredService<CheckinQueueAlerts>().RaiseDueAsync(orgId, bookingIds, CancellationToken.None);
    }

    private Task ActivateIdentificationAsync(params Guid[] orgIds) =>
        factory.WithDbAsync(async db =>
        {
            foreach (var org in await db.Orgs.Where(o => orgIds.Contains(o.Id)).ToListAsync())
                CommercialTestWorkspace.Activate(org, "identification");
            await db.SaveChangesAsync();
        });
}
