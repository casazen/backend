using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Utilities;
using Casazen.Tests.Integration.Postgres;
using Xunit;

namespace Casazen.Tests.Integration;

public class HostDashboardMoneyPostgresTests(WorkspaceFeaturesFactory factory) : IClassFixture<WorkspaceFeaturesFactory>
{
    private const string Manager = "PropertyOwner,PropertyManager";

    [PostgresFact]
    public async Task Overview_ToCollect_CountsWhatTheGuestsOwe_SplitsTheOverdue_AndStaysInTheOrg()
    {
        var hostId = $"auth0|dash-money-{Guid.NewGuid():N}";
        var otherId = $"auth0|dash-money-other-{Guid.NewGuid():N}";
        var property = await factory.SeedPropertyAsync(hostId);
        var foreign = await factory.SeedPropertyAsync(otherId);
        var today = RomeCalendar.TodayAt(DateTimeOffset.UtcNow);
        var arrived = await factory.SeedBookingAsync(property, today.AddDays(-2));
        await factory.SeedBookingAsync(property, today.AddDays(3));
        await factory.SeedBookingAsync(property, today.AddDays(20));
        await factory.SeedBookingAsync(foreign, today.AddDays(3));
        await PayAsync(arrived, 100m);
        using var host = factory.CreateAuthenticatedClient(hostId, Manager);

        var response = await host.GetAsync("/api/dashboard/overview");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var overview = await response.Content.ReadFromJsonAsync<JsonElement>();
        var toCollect = overview.GetProperty("toCollect");
        Assert.Equal(600m, toCollect.GetProperty("amount").GetDecimal());
        Assert.Equal("EUR", toCollect.GetProperty("currency").GetString());
        Assert.Equal(2, toCollect.GetProperty("bookingCount").GetInt32());
        Assert.Equal(1, toCollect.GetProperty("overdueCount").GetInt32());
        var euro = Assert.Single(overview.GetProperty("revenueByCurrency").EnumerateArray());
        Assert.Equal("EUR", euro.GetProperty("currency").GetString());
        Assert.Equal(600m, euro.GetProperty("toCollect").GetDecimal());
        var overdue = toCollect.GetProperty("overdueAmount").GetDecimal();
        Assert.InRange(overdue, 0.01m, 599.99m);
        Assert.Equal(overdue, euro.GetProperty("toCollectOverdue").GetDecimal());
        Assert.Equal(1, euro.GetProperty("toCollectOverdueCount").GetInt32());
        Assert.Equal(2, euro.GetProperty("toCollectBookingCount").GetInt32());
    }

    [PostgresFact]
    public async Task Overview_WithoutPaymentRead_HasNoMoneyTiles()
    {
        var (ownerId, orgId) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(factory);
        var collaboratorId = await OrgTeamHttp.AddMemberAsync(factory, orgId, OrgRole.Collaborator, ["short-rent"]);
        using var owner = factory.CreateAuthenticatedClient(ownerId);
        using var collaborator = factory.CreateAuthenticatedClient(collaboratorId);

        var forOwner = await owner.GetFromJsonAsync<JsonElement>("/api/dashboard/overview");
        var forCollaborator = await collaborator.GetFromJsonAsync<JsonElement>("/api/dashboard/overview");

        Assert.Equal(0m, forOwner.GetProperty("toCollect").GetProperty("amount").GetDecimal());
        Assert.Empty(forOwner.GetProperty("revenueByCurrency").EnumerateArray());
        Assert.False(forCollaborator.TryGetProperty("toCollect", out _));
        Assert.False(forCollaborator.TryGetProperty("revenueByCurrency", out _));
    }

    [PostgresFact]
    public async Task Today_EveryArrivalSaysWhatIsStillToCollect()
    {
        var hostId = $"auth0|dash-today-pay-{Guid.NewGuid():N}";
        var property = await factory.SeedPropertyAsync(hostId);
        var booking = await factory.SeedBookingAsync(property, RomeCalendar.TodayAt(DateTimeOffset.UtcNow));
        await PayAsync(booking, 50m);
        using var host = factory.CreateAuthenticatedClient(hostId, Manager);

        var today = await host.GetFromJsonAsync<JsonElement>("/api/dashboard/today");

        var arrival = Assert.Single(today.GetProperty("arrivals").GetProperty("items").EnumerateArray(),
            a => a.GetProperty("bookingId").GetGuid() == booking.Id);
        var payment = arrival.GetProperty("payment");
        Assert.Equal(300m, payment.GetProperty("toCollect").GetDecimal());
        Assert.Equal("EUR", payment.GetProperty("currency").GetString());
        Assert.False(payment.GetProperty("overdue").GetBoolean());
    }

    private Task PayAsync(Booking booking, decimal amount) =>
        factory.WithDbAsync(async db =>
        {
            db.Payments.Add(new Payment
            {
                BookingId = booking.Id,
                OrgId = booking.OrgId,
                Amount = amount,
                Status = PaymentStatus.Completed,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        });
}
