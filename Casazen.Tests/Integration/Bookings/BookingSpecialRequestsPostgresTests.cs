using System.Net;
using System.Net.Http.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Tests.Integration.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration.Bookings;

public class BookingSpecialRequestsPostgresTests(OrgSettingsPanelsFactory factory) : IClassFixture<OrgSettingsPanelsFactory>
{
    private const string Manager = "PropertyOwner,PropertyManager";

    [PostgresFact]
    public async Task Handled_ClosesOnlyTheRequestOfThatBooking_AndCanBeRepeated()
    {
        var (host, property) = await HostAsync("handled");
        var stay = await factory.SeedStayAsync(property, DateTime.UtcNow.AddDays(3));
        var other = await factory.SeedStayAsync(property, DateTime.UtcNow.AddDays(9));
        await RaiseAsync(property, stay.Id, ActivityType.BookingSpecialRequest);
        await RaiseAsync(property, other.Id, ActivityType.BookingSpecialRequest);

        Assert.Equal(HttpStatusCode.NoContent, (await host.PostAsync(Url(stay.Id), null)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await host.PostAsync(Url(stay.Id), null)).StatusCode);

        Assert.Equal(0, await OpenAsync(stay.Id));
        Assert.Equal(1, await OpenAsync(other.Id));
    }

    [PostgresFact]
    public async Task Handled_OutOfTheReachOfTheCaller_IsNotFound_AndClosesNothing()
    {
        var (_, property) = await HostAsync("reach");
        var (stranger, _) = await HostAsync("reach-other");
        var stay = await factory.SeedStayAsync(property, DateTime.UtcNow.AddDays(3));
        await RaiseAsync(property, stay.Id, ActivityType.BookingSpecialRequest);
        var colleagueId = $"auth0|requests-colleague-{Guid.NewGuid():N}";
        await factory.SeedMemberAsync(property.OrgId, colleagueId);
        using var colleague = factory.CreateAuthenticatedClient(colleagueId, "PropertyOwner");

        Assert.Equal(HttpStatusCode.NotFound, (await stranger.PostAsync(Url(stay.Id), null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await colleague.PostAsync(Url(stay.Id), null)).StatusCode);
        Assert.Equal(1, await OpenAsync(stay.Id));
    }

    [PostgresFact]
    public async Task PoliceSend_OutOfTheReachOfTheCaller_IsNotFound()
    {
        var (_, property) = await HostAsync("send");
        var (stranger, _) = await HostAsync("send-other");
        var stay = await factory.SeedStayAsync(property, DateTime.UtcNow.AddDays(-1));

        Assert.Equal(HttpStatusCode.NotFound, (await stranger.PostAsJsonAsync($"/api/alloggiati/{stay.Id}/send", new { })).StatusCode);
    }

    private static string Url(Guid bookingId) => $"/api/bookings/{bookingId}/special-requests/handled";

    private async Task<(HttpClient Client, Property Property)> HostAsync(string name)
    {
        var ownerId = $"auth0|requests-{name}-{Guid.NewGuid():N}";
        var property = await factory.SeedPropertyAsync(ownerId);
        return (factory.CreateAuthenticatedClient(ownerId, Manager), property);
    }

    private async Task RaiseAsync(Property property, Guid bookingId, ActivityType type)
    {
        using var scope = factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IInternalActivityService>().CreateAsync(
            new CreateTodoRequest
            {
                Type = type,
                Action = ActivityAction.ReviewBooking,
                EntityType = InternalActivity.BookingEntityType,
                EntityId = bookingId,
                PropertyId = property.Id,
                Urgency = ActivityUrgency.Medium,
            },
            CancellationToken.None);
    }

    private async Task<int> OpenAsync(Guid bookingId)
    {
        using var scope = factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().InternalActivities.IgnoreQueryFilters()
            .CountAsync(a => a.EntityId == bookingId && a.CompletedAt == null && a.ActivityType == nameof(ActivityType.BookingSpecialRequest));
    }
}
