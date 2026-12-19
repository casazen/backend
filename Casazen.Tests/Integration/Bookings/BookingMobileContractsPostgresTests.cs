using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Tests.Integration.Postgres;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Casazen.Tests.Integration;

public class BookingMobileContractsPostgresTests(WorkspaceFeaturesFactory factory) : IClassFixture<WorkspaceFeaturesFactory>
{
    private const string Manager = "PropertyOwner,PropertyManager";

    [PostgresFact]
    public async Task GuestSlots_CarryTheStayAlloggiatiStatus_AndARoleWithoutGuestReadSeesNoPersonalData()
    {
        var (ownerId, orgId) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(factory);
        var accountantId = await OrgTeamHttp.AddMemberAsync(factory, orgId, OrgRole.Accountant, ["short-rent"]);
        var property = await factory.SeedPropertyAsync(ownerId);
        var booking = await factory.SeedBookingAsync(property, DateTime.UtcNow.AddDays(8), b => b.NumberOfGuests = 2);
        await factory.WithDbAsync(async db =>
        {
            db.StayGuests.Add(new StayGuest
            {
                OrgId = booking.OrgId,
                BookingId = booking.Id,
                Position = 1,
                Type = StayGuestType.HeadOfFamily,
                FirstName = "Anna",
                LastName = "Verdi",
                DateOfBirth = new DateTime(1990, 5, 1, 0, 0, 0, DateTimeKind.Utc),
                DocumentNumber = "TESTCD5678",
            });
            await db.SaveChangesAsync();
        });
        using var owner = factory.CreateAuthenticatedClient(ownerId, Manager);
        using var accountant = factory.CreateAuthenticatedClient(accountantId);

        var full = await owner.GetFromJsonAsync<JsonElement>($"/api/bookings/{booking.Id}/guest-slots");
        var masked = await accountant.GetFromJsonAsync<JsonElement>($"/api/bookings/{booking.Id}/guest-slots");

        Assert.Equal("DaInviare", full.GetProperty("alloggiatiStatus").GetString());
        Assert.False(full.GetProperty("personalDataHidden").GetBoolean());
        var ownerRows = full.GetProperty("slots").EnumerateArray().ToList();
        Assert.Equal("DaInviare", ownerRows[0].GetProperty("alloggiatiStatus").GetString());
        Assert.Equal(JsonValueKind.Null, ownerRows[1].GetProperty("alloggiatiStatus").ValueKind);
        Assert.Equal("1990-05-01", ownerRows[0].GetProperty("dateOfBirth").GetString());
        Assert.EndsWith("678", ownerRows[0].GetProperty("documentNumberMasked").GetString());

        Assert.True(masked.GetProperty("personalDataHidden").GetBoolean());
        var row = masked.GetProperty("slots")[0];
        Assert.Equal("Anna", row.GetProperty("firstName").GetString());
        Assert.Equal(JsonValueKind.Null, row.GetProperty("dateOfBirth").ValueKind);
        Assert.Equal(JsonValueKind.Null, row.GetProperty("documentNumberMasked").ValueKind);
    }

    [PostgresFact]
    public async Task Search_EveryRowSaysWhatIsLeftToCollect()
    {
        var hostId = $"auth0|mc-collect-{Guid.NewGuid():N}";
        var property = await factory.SeedPropertyAsync(hostId);
        var booking = await factory.SeedBookingAsync(property, DateTime.UtcNow.AddDays(14));
        using var host = factory.CreateAuthenticatedClient(hostId, Manager);
        Assert.Equal(HttpStatusCode.Created, (await RecordPaymentAsync(host, booking.Id, 100m)).StatusCode);

        var page = await host.GetFromJsonAsync<JsonElement>($"/api/bookings/search?propertyId={property.Id}");

        var row = page.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetGuid() == booking.Id);
        Assert.Equal(250m, row.GetProperty("toCollect").GetDecimal());
    }

    [PostgresFact]
    public async Task VoidPayment_ManualPayment_IsCanceledWithItsAudit_TwiceIsTheSame_AndAnotherOrgGets404()
    {
        var hostId = $"auth0|mc-void-{Guid.NewGuid():N}";
        var otherId = $"auth0|mc-void-other-{Guid.NewGuid():N}";
        var property = await factory.SeedPropertyAsync(hostId);
        await factory.SeedPropertyAsync(otherId);
        var booking = await factory.SeedBookingAsync(property, DateTime.UtcNow.AddDays(16));
        using var host = factory.CreateAuthenticatedClient(hostId, Manager);
        using var other = factory.CreateAuthenticatedClient(otherId, Manager);
        var recorded = await RecordPaymentAsync(host, booking.Id, 120m);
        var paymentId = (await recorded.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        Assert.Equal(HttpStatusCode.NotFound, (await other.PostAsJsonAsync($"/api/payments/{paymentId}/void", new { reason = "TEST" })).StatusCode);
        var first = await host.PostAsJsonAsync($"/api/payments/{paymentId}/void", new { reason = "  Registrato per errore (TEST)  " });
        var again = await host.PostAsync($"/api/payments/{paymentId}/void", null);

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        var body = await first.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Canceled", body.GetProperty("status").GetString());
        Assert.Equal("Registrato per errore (TEST)", body.GetProperty("reason").GetString());
        await factory.WithDbAsync(async db =>
        {
            var stored = await db.Payments.IgnoreQueryFilters().AsNoTracking().SingleAsync(p => p.Id == paymentId);
            Assert.Equal(PaymentStatus.Canceled, stored.Status);
            Assert.Equal(hostId, stored.VoidedByUserId);
            Assert.NotNull(stored.VoidedAt);
        });
        var page = await host.GetFromJsonAsync<JsonElement>($"/api/bookings/search?propertyId={property.Id}");
        var row = page.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetGuid() == booking.Id);
        Assert.Equal(350m, row.GetProperty("toCollect").GetDecimal());
    }

    [PostgresFact]
    public async Task VoidPayment_APaymentNotRecordedByHand_IsRefused()
    {
        var hostId = $"auth0|mc-void-card-{Guid.NewGuid():N}";
        var property = await factory.SeedPropertyAsync(hostId);
        var booking = await factory.SeedBookingAsync(property, DateTime.UtcNow.AddDays(18));
        var paymentId = Guid.NewGuid();
        await factory.WithDbAsync(async db =>
        {
            db.Payments.Add(new Payment
            {
                Id = paymentId,
                BookingId = booking.Id,
                OrgId = booking.OrgId,
                Amount = 100m,
                Status = PaymentStatus.Completed,
                StripePaymentIntentId = $"pi_test_{Guid.NewGuid():N}",
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        });
        using var host = factory.CreateAuthenticatedClient(hostId, Manager);

        var response = await host.PostAsync($"/api/payments/{paymentId}/void", null);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal("payment_void_not_manual", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
    }

    private static async Task<HttpResponseMessage> RecordPaymentAsync(HttpClient client, Guid bookingId, decimal amount)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/payments")
        {
            Content = JsonContent.Create(new { bookingId, amount, method = "BankTransfer" }),
        };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
        return await client.SendAsync(request);
    }
}
