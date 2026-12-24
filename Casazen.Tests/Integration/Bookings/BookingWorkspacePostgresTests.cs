using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Tests.Integration.Postgres;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Casazen.Tests.Integration;

public class BookingWorkspacePostgresTests(WorkspaceFeaturesFactory factory) : IClassFixture<WorkspaceFeaturesFactory>
{
    private const string Manager = "PropertyOwner,PropertyManager";

    [PostgresFact]
    public async Task Detail_CarriesTheChannelCodeAndShortCode_AndSearchFindsTheCode()
    {
        var hostId = $"auth0|ws-detail-{Guid.NewGuid():N}";
        var property = await factory.SeedPropertyAsync(hostId);
        var code = $"HM{Guid.NewGuid():N}"[..10].ToUpperInvariant();
        var booking = await factory.SeedBookingAsync(property, DateTime.UtcNow.AddDays(20), b =>
        {
            b.Source = BookingSource.Airbnb;
            b.ExternalId = code;
            b.OctorateReservationId = $"TEST{code}";
            b.SpecialRequests = "Arriviamo tardi (TEST)";
        });
        using var host = factory.CreateAuthenticatedClient(hostId, Manager);
        await host.PutAsJsonAsync($"/api/properties/{property.Id}/planner-identity", new { shortCode = "WS1" });

        var detail = await host.GetFromJsonAsync<JsonElement>($"/api/bookings/{booking.Id}");
        Assert.Equal(code, detail.GetProperty("externalCode").GetString());
        Assert.Equal("WS1", detail.GetProperty("propertyShortCode").GetString());
        Assert.Equal("Arriviamo tardi (TEST)", detail.GetProperty("channelNotes").GetString());

        var search = await host.GetFromJsonAsync<JsonElement>($"/api/bookings?q={code.ToLowerInvariant()}");
        var items = search.ValueKind == JsonValueKind.Array ? search : search.GetProperty("items");
        Assert.Contains(items.EnumerateArray(), b => b.GetProperty("id").GetGuid() == booking.Id);
    }

    [PostgresFact]
    public async Task Detail_CarriesTheCancellationPolicyAndTheGuestLanguage()
    {
        var hostId = $"auth0|ws-terms-{Guid.NewGuid():N}";
        var property = await factory.SeedPropertyAsync(hostId);
        var booking = await factory.SeedBookingAsync(property, DateTime.UtcNow.AddDays(30));
        await factory.WithDbAsync(async db =>
        {
            var policy = await db.CancellationPolicies.SingleAsync(p => p.Slug == "intermedia");
            var stored = await db.Properties.SingleAsync(p => p.Id == property.Id);
            stored.CancellationPolicyId = policy.Id;
            var guest = await db.Guests.SingleAsync(g => g.Id == booking.GuestId);
            guest.Country = "DE";
            await db.SaveChangesAsync();
        });
        using var host = factory.CreateAuthenticatedClient(hostId, Manager);

        var detail = await host.GetFromJsonAsync<JsonElement>($"/api/bookings/{booking.Id}");

        var terms = detail.GetProperty("cancellationPolicy");
        Assert.Equal("intermedia", terms.GetProperty("slug").GetString());
        Assert.Equal("FullRefund", terms.GetProperty("status").GetString());
        Assert.False(terms.GetProperty("customized").GetBoolean());
        Assert.False(terms.GetProperty("channelTermsApply").GetBoolean());
        Assert.Equal(DateOnly.FromDateTime(booking.CheckInDate), DateOnly.Parse(terms.GetProperty("noRefundFrom").GetString()!));
        var language = detail.GetProperty("guestLanguage");
        Assert.Equal("de", language.GetProperty("language").GetString());
        Assert.Equal("Country", language.GetProperty("source").GetString());
    }

    [PostgresFact]
    public async Task Money_SummarizesWhatCameInAndWhatIsDue()
    {
        var hostId = $"auth0|ws-money-{Guid.NewGuid():N}";
        var property = await factory.SeedPropertyAsync(hostId);
        var booking = await factory.SeedBookingAsync(property, DateTime.UtcNow.AddDays(10));
        await factory.WithDbAsync(async db =>
        {
            db.Payments.Add(new Payment
            {
                BookingId = booking.Id,
                OrgId = booking.OrgId,
                Amount = 100m,
                Status = PaymentStatus.Completed,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        });
        using var host = factory.CreateAuthenticatedClient(hostId, Manager);

        var money = await host.GetFromJsonAsync<JsonElement>($"/api/bookings/{booking.Id}/money");

        Assert.Equal(350m, money.GetProperty("total").GetDecimal());
        Assert.Equal(100m, money.GetProperty("collected").GetDecimal());
        Assert.Equal(250m, money.GetProperty("toCollectFromGuest").GetDecimal());
        Assert.Equal("Host", money.GetProperty("collector").GetString());
        Assert.Equal("Soggiorno", money.GetProperty("lines")[0].GetProperty("label").GetString());
    }

    [PostgresFact]
    public async Task Charges_AddCollectAndRemove_MoveWhatIsDueAndStayInTheOrg()
    {
        var hostId = $"auth0|ws-charge-{Guid.NewGuid():N}";
        var otherId = $"auth0|ws-charge-other-{Guid.NewGuid():N}";
        var property = await factory.SeedPropertyAsync(hostId);
        await factory.SeedPropertyAsync(otherId);
        var booking = await factory.SeedBookingAsync(property, DateTime.UtcNow.AddDays(11));
        using var host = factory.CreateAuthenticatedClient(hostId, Manager);
        using var other = factory.CreateAuthenticatedClient(otherId, Manager);
        var url = $"/api/bookings/{booking.Id}/charges";

        var created = await host.PostAsJsonAsync(url, new { name = "Late check-out TEST", amount = 30m });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.NotFound, (await other.PostAsJsonAsync(url, new { name = "Extra", amount = 1m })).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await host.PostAsJsonAsync(url, new { name = "Extra", amount = 0m })).StatusCode);

        var due = await host.GetFromJsonAsync<JsonElement>($"/api/bookings/{booking.Id}/money");
        Assert.Equal(380m, due.GetProperty("total").GetDecimal());
        Assert.Equal(380m, due.GetProperty("toCollectFromGuest").GetDecimal());

        var collected = await host.PostAsJsonAsync($"{url}/{id}/collect", new { method = "CashOnArrival" });
        Assert.Equal(HttpStatusCode.OK, collected.StatusCode);
        var after = await host.GetFromJsonAsync<JsonElement>($"/api/bookings/{booking.Id}/money");
        Assert.Equal(30m, after.GetProperty("collected").GetDecimal());
        var line = after.GetProperty("lines").EnumerateArray().Single(l => l.GetProperty("charge").ValueKind == JsonValueKind.Object);
        Assert.Equal("Cash", line.GetProperty("charge").GetProperty("settledWith").GetString());
        Assert.True(line.GetProperty("settled").GetBoolean());
        Assert.Equal(HttpStatusCode.Conflict, (await host.DeleteAsync($"{url}/{id}")).StatusCode);

        var second = await (await host.PostAsJsonAsync(url, new { name = "Culla TEST", amount = 12m })).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(HttpStatusCode.NoContent, (await host.DeleteAsync($"{url}/{second.GetProperty("id").GetGuid()}")).StatusCode);
        Assert.Equal(380m, (await host.GetFromJsonAsync<JsonElement>($"/api/bookings/{booking.Id}/money")).GetProperty("total").GetDecimal());
    }

    [PostgresFact]
    public async Task Money_EveryLineSaysWhetherItsFiscalDocumentIsIssued()
    {
        var hostId = $"auth0|ws-fiscal-{Guid.NewGuid():N}";
        var property = await factory.SeedPropertyAsync(hostId);
        var booking = await factory.SeedBookingAsync(property, DateTime.UtcNow.AddDays(12));
        using var host = factory.CreateAuthenticatedClient(hostId, Manager);

        var money = await host.GetFromJsonAsync<JsonElement>($"/api/bookings/{booking.Id}/money");

        var lines = money.GetProperty("lines").EnumerateArray().ToList();
        Assert.NotEmpty(lines);
        Assert.All(lines, line => Assert.Equal("ToIssue", line.GetProperty("fiscalDocument").GetString()));
    }

    [PostgresFact]
    public async Task GuestSlots_OneRowPerExpectedGuest_AndTheDocumentNumberOnlyMasked()
    {
        var hostId = $"auth0|ws-slots-{Guid.NewGuid():N}";
        var otherId = $"auth0|ws-slots-other-{Guid.NewGuid():N}";
        var property = await factory.SeedPropertyAsync(hostId);
        await factory.SeedPropertyAsync(otherId);
        var booking = await factory.SeedBookingAsync(property, DateTime.UtcNow.AddDays(8), b => b.NumberOfGuests = 3);
        const string documentNumber = "TESTAB1234";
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
                DocumentNumber = documentNumber,
            });
            await db.SaveChangesAsync();
        });
        using var host = factory.CreateAuthenticatedClient(hostId, Manager);
        using var other = factory.CreateAuthenticatedClient(otherId, Manager);

        var response = await host.GetAsync($"/api/bookings/{booking.Id}/guest-slots");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var raw = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain(documentNumber, raw, StringComparison.Ordinal);
        var slots = JsonDocument.Parse(raw).RootElement;
        Assert.Equal(3, slots.GetProperty("expected").GetInt32());
        Assert.Equal(1, slots.GetProperty("saved").GetInt32());
        var rows = slots.GetProperty("slots").EnumerateArray().ToList();
        Assert.Equal(3, rows.Count);
        Assert.Equal("ToComplete", rows[0].GetProperty("status").GetString());
        Assert.EndsWith("234", rows[0].GetProperty("documentNumberMasked").GetString());
        Assert.Equal("Empty", rows[2].GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"/api/bookings/{booking.Id}/guest-slots")).StatusCode);
    }

    [PostgresFact]
    public async Task PaymentReminder_SoonAfterTheLastLink_IsTooSoon()
    {
        var hostId = $"auth0|ws-remind-{Guid.NewGuid():N}";
        var property = await factory.SeedPropertyAsync(hostId);
        var booking = await factory.SeedBookingAsync(property, DateTime.UtcNow.AddDays(9), b => b.PaymentLinkSentAt = DateTime.UtcNow.AddHours(-1));
        using var host = factory.CreateAuthenticatedClient(hostId, Manager);

        var response = await host.PostAsync($"/api/bookings/{booking.Id}/payment-link/remind", null);

        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.Equal("payment_reminder_too_soon", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
    }

    [PostgresFact]
    public async Task Notes_RoundTrip_AndStayInTheOrg()
    {
        var hostId = $"auth0|ws-notes-{Guid.NewGuid():N}";
        var otherId = $"auth0|ws-notes-other-{Guid.NewGuid():N}";
        var property = await factory.SeedPropertyAsync(hostId);
        await factory.SeedPropertyAsync(otherId);
        var booking = await factory.SeedBookingAsync(property, DateTime.UtcNow.AddDays(5));
        using var host = factory.CreateAuthenticatedClient(hostId, Manager);
        using var other = factory.CreateAuthenticatedClient(otherId, Manager);

        var created = await host.PostAsJsonAsync($"/api/bookings/{booking.Id}/notes", new { audience = "Cleaning", text = "Lasciare due set di asciugamani" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var note = await created.Content.ReadFromJsonAsync<JsonElement>();
        var noteId = note.GetProperty("id").GetGuid();
        Assert.True(note.GetProperty("canEdit").GetBoolean());

        Assert.Equal(HttpStatusCode.UnprocessableEntity,
            (await host.PostAsJsonAsync($"/api/bookings/{booking.Id}/notes", new { audience = "Staff", text = "  " })).StatusCode);
        Assert.Equal(HttpStatusCode.OK,
            (await host.PutAsJsonAsync($"/api/bookings/{booking.Id}/notes/{noteId}", new { text = "Tre set" })).StatusCode);
        var list = await host.GetFromJsonAsync<JsonElement>($"/api/bookings/{booking.Id}/notes?audience=Cleaning");
        Assert.Equal("Tre set", list.EnumerateArray().Single().GetProperty("text").GetString());

        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"/api/bookings/{booking.Id}/notes")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.DeleteAsync($"/api/bookings/{booking.Id}/notes/{noteId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await host.DeleteAsync($"/api/bookings/{booking.Id}/notes/{noteId}")).StatusCode);
    }

    [PostgresFact]
    public async Task SummaryPdf_IsAPdf_AndAnotherOrgGets404()
    {
        var hostId = $"auth0|ws-pdf-{Guid.NewGuid():N}";
        var otherId = $"auth0|ws-pdf-other-{Guid.NewGuid():N}";
        var property = await factory.SeedPropertyAsync(hostId);
        await factory.SeedPropertyAsync(otherId);
        var booking = await factory.SeedBookingAsync(property, DateTime.UtcNow.AddDays(5));
        using var host = factory.CreateAuthenticatedClient(hostId, Manager);
        using var other = factory.CreateAuthenticatedClient(otherId, Manager);

        var pdf = await host.GetAsync($"/api/bookings/{booking.Id}/summary.pdf?lang=en");

        Assert.Equal(HttpStatusCode.OK, pdf.StatusCode);
        Assert.Equal("application/pdf", pdf.Content.Headers.ContentType?.MediaType);
        var bytes = await pdf.Content.ReadAsByteArrayAsync();
        Assert.Equal("%PDF", System.Text.Encoding.ASCII.GetString(bytes, 0, 4));
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"/api/bookings/{booking.Id}/summary.pdf")).StatusCode);
    }
}
