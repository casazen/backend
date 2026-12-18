using Casazen.Infrastructure.GuestPortal;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.GuestPortal;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Tests.Integration.Postgres;
using Casazen.Tests.Unit.Services;
using Casazen.Web.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration;

/// <summary>
/// E50/F01/US01/T02 (NF-153, AC-NF153-1, AC-NF153-3), over the real pipeline (PostgreSQL in CI), like <see cref="CrmMarketingFeatureFlagTests"/>: the
/// overview of the guest portal answers an anonymous caller from the token alone, with the shape of the contract and nothing reserved before the
/// check-in; a token that opens nothing is the same private 404; with the flag off the portal is a route that does not exist.
/// </summary>
public class GuestPortalOverviewIntegrationTests(GuestPortalEnabledFactory factory) : IClassFixture<GuestPortalEnabledFactory>
{
    private const string Address = "Via Riservata 12, scala B";

    [PostgresFact]
    public async Task Overview_BeforeCheckIn_ReturnsNoReservedData()
    {
        var token = await SeedStayWithLinkAsync();
        using var client = factory.CreateClient();

        var response = await client.GetAsync($"/api/public/guest-portal/{token}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        Assert.Equal("noindex", string.Join(",", response.Headers.GetValues("X-Robots-Tag")));
        var json = await response.Content.ReadAsStringAsync();
        using var body = JsonDocument.Parse(json);
        var root = body.RootElement;
        Assert.Equal(
            ["stay", "branding", "language", "sections", "nextStep", "canSeeReserved", "checkInCompleted", "features"],
            root.EnumerateObject().Select(p => p.Name));
        Assert.False(root.GetProperty("canSeeReserved").GetBoolean());
        Assert.False(root.GetProperty("checkInCompleted").GetBoolean());
        Assert.Equal("Casa del Portale", root.GetProperty("stay").GetProperty("propertyName").GetString());
        Assert.Equal("Ostuni", root.GetProperty("stay").GetProperty("city").GetString());
        Assert.Equal("confirmed", root.GetProperty("stay").GetProperty("status").GetString());
        Assert.True(root.GetProperty("stay").GetProperty("isOta").GetBoolean());
        Assert.Matches(@"^\d{4}-\d{2}-\d{2}$", root.GetProperty("stay").GetProperty("checkIn").GetString());
        Assert.Contains(root.GetProperty("sections").EnumerateArray(), s => s.GetProperty("key").GetString() == "stay");
        Assert.Equal("stay.welcome", root.GetProperty("nextStep").GetProperty("key").GetString());
        Assert.DoesNotContain(Address, json, StringComparison.Ordinal);
        Assert.DoesNotContain("address", json, StringComparison.OrdinalIgnoreCase);

        var unknown = await client.GetAsync("/api/public/guest-portal/Unknown_Token_0000000000000000000");
        await OrgTeamHttp.AssertProblemAsync(unknown, HttpStatusCode.NotFound, GuestPortalRules.LinkInvalidCode);
        Assert.Equal("no-store", unknown.Headers.CacheControl?.ToString());
    }

    [Fact]
    public async Task Overview_FlagOff_Returns404()
    {
        await using var off = factory.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?> { ["Features:GuestPortal"] = "false" })));
        using var client = off.CreateClient();

        var response = await client.GetAsync("/api/public/guest-portal/AbCdEfGhIjKlMnOpQrStUvWxYz012345");

        await OtaPartnerApiFeatureFlagTests.AssertNotFoundProblemAsync(response);
    }

    /// <summary>
    /// Permission rule (the token is the tenant of a portal request, whoever is signed in): a signed-in host of ANOTHER org and a signed-in user with no org
    /// at all open the stay of the token exactly as an anonymous guest does, though the tenant filter of their own request matches nothing of it; the stay
    /// is the one of the token, never the caller's, and a token that opens nothing is the same private 404 for them too.
    /// </summary>
    [PostgresFact]
    public async Task Overview_SignedInCallerOfAnotherOrgOrWithNoOrg_OpensTheStayOfTheToken()
    {
        var token = await SeedStayWithLinkAsync();
        var (otherOwnerId, _) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(factory);
        using var otherHost = factory.CreateAuthenticatedClient(otherOwnerId, roles: "PropertyOwner");
        using var noOrg = factory.CreateAuthenticatedClient($"auth0|ospite-senza-org-{Guid.NewGuid():N}");

        foreach (var client in new[] { otherHost, noOrg })
        {
            var response = await client.GetAsync($"/api/public/guest-portal/{token}");

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var stay = body.RootElement.GetProperty("stay");
            Assert.Equal("Casa del Portale", stay.GetProperty("propertyName").GetString());
            Assert.Equal("Ostuni", stay.GetProperty("city").GetString());
            Assert.Equal("confirmed", stay.GetProperty("status").GetString());
            Assert.False(body.RootElement.GetProperty("canSeeReserved").GetBoolean());

            var details = await client.GetAsync($"/api/public/guest-portal/{token}/stay");
            Assert.Equal(HttpStatusCode.OK, details.StatusCode);

            var unknown = await client.GetAsync("/api/public/guest-portal/Unknown_Token_0000000000000000000");
            await OrgTeamHttp.AssertProblemAsync(unknown, HttpStatusCode.NotFound, GuestPortalRules.LinkInvalidCode);
            Assert.Equal("no-store", unknown.Headers.CacheControl?.ToString());
        }
    }

    [PostgresFact]
    public async Task StayAndChat_UseTheTokenAndProtectTheGuide()
    {
        var token = await SeedStayWithLinkAsync();
        using var client = factory.CreateClient();
        var path = $"/api/public/guest-portal/{token}";

        var stay = await client.GetStringAsync($"{path}/stay");
        using var stayJson = JsonDocument.Parse(stay);
        Assert.Equal("BookingCom", stayJson.RootElement.GetProperty("bookingChannel").GetString());
        Assert.True(stayJson.RootElement.GetProperty("chatOpen").GetBoolean());
        Assert.False(stayJson.RootElement.GetProperty("reviewAvailable").GetBoolean());
        Assert.Contains("Informazioni pubbliche", stay, StringComparison.Ordinal);
        Assert.DoesNotContain(Address, stay, StringComparison.Ordinal);
        Assert.DoesNotContain("wifi-riservato", stay, StringComparison.Ordinal);

        var send = new HttpRequestMessage(HttpMethod.Post, $"{path}/chat")
        {
            Content = System.Net.Http.Json.JsonContent.Create(new { text = "A che ora posso arrivare?" })
        };
        send.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
        var sent = await client.SendAsync(send);
        Assert.Equal(HttpStatusCode.OK, sent.StatusCode);

        var chat = await client.GetStringAsync($"{path}/chat");
        Assert.Contains("A che ora posso arrivare?", chat, StringComparison.Ordinal);

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"{path}/cancellation")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.GetAsync($"{path}/review")).StatusCode);
        Assert.Equal("[]", await client.GetStringAsync($"{path}/documents"));
    }

    [PostgresFact]
    public async Task PostStay_OffersOneReviewAndKeepsExpiredChatReadOnly()
    {
        var token = await SeedStayWithLinkAsync(departureOffset: -8);
        using var client = factory.CreateClient();
        var path = $"/api/public/guest-portal/{token}";
        using var before = JsonDocument.Parse(await client.GetStringAsync($"{path}/stay"));
        Assert.True(before.RootElement.GetProperty("reviewAvailable").GetBoolean());
        Assert.False(before.RootElement.GetProperty("chatOpen").GetBoolean());

        using var review = await client.PostAsJsonAsync($"{path}/review", new { rating = 4, showName = false });
        Assert.Equal(HttpStatusCode.OK, review.StatusCode);
        using var after = JsonDocument.Parse(await client.GetStringAsync($"{path}/stay"));
        Assert.False(after.RootElement.GetProperty("reviewAvailable").GetBoolean());
    }

    [PostgresFact]
    public async Task OtaReviewInvite_UsesTheGuestPortalAndSharesTheRoutineAndHostMarker()
    {
        var token = await SeedStayWithLinkAsync(departureOffset: -2);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var reviews = scope.ServiceProvider.GetRequiredService<IHostReviewService>();
        var booking = await db.GuestPortalLinks.Where(l => l.Token == token)
            .Select(l => l.BookingId).SingleAsync();
        var stay = await db.Bookings.Include(b => b.Guest).Include(b => b.Property).SingleAsync(b => b.Id == booking);
        var count = factory.SentEmails().Count;

        Assert.False((await reviews.GetInviteStatusAsync(booking)).HasGuestEmail);
        Assert.Equal(ReviewInviteSkipReasons.NoEmail, (await reviews.RequestInviteAsync(stay.OrgId, booking)).Reason);
        stay.Guest.Email = $"synthetic-{Guid.NewGuid():N}@guest.booking.com";
        stay.Property.GuestPortalSetupJson = new GuestPortalSetup { ReviewsEnabled = false }.Write();
        await db.SaveChangesAsync();
        Assert.Equal(ReviewEligibility.ReviewsDisabled, (await reviews.GetInviteStatusAsync(booking)).Eligibility);
        Assert.Equal(ReviewInviteSkipReasons.ReviewsDisabled, (await reviews.RequestInviteAsync(stay.OrgId, booking)).Reason);
        Assert.Equal(count, factory.SentEmails().Count);

        stay.Property.GuestPortalSetupJson = new GuestPortalSetup { ReviewsEnabled = true }.Write();
        await db.SaveChangesAsync();
        Assert.Equal(ReviewEligibility.Eligible, (await reviews.GetInviteStatusAsync(booking)).Eligibility);
        await reviews.SendInviteAsync(booking, "host-of-test-booking");
        var mail = Assert.Single(factory.SentEmails().Skip(count));
        Assert.Equal(stay.Guest.Email, mail.To);
        Assert.Contains($"/s/{token}?page=review", mail.Content.HtmlBody, StringComparison.Ordinal);
        Assert.Equal(ReviewInviteSkipReasons.AlreadyInvited, (await reviews.RequestInviteAsync(stay.OrgId, booking)).Reason);
        Assert.Single(await db.ReviewInvites.Where(i => i.BookingId == booking).ToListAsync());

        using var client = factory.CreateClient();
        using var submitted = await client.PostAsJsonAsync($"/api/public/guest-portal/{token}/review", new { rating = 2, showName = false });
        Assert.Equal(HttpStatusCode.OK, submitted.StatusCode);
        Assert.Equal(ReviewInviteSkipReasons.AlreadyReviewed, (await reviews.RequestInviteAsync(stay.OrgId, booking)).Reason);
        Assert.Equal(count + 1, factory.SentEmails().Count);
    }

    [PostgresFact]
    public async Task PrivacyRequests_AreIdempotentAndScopedToTheStay()
    {
        var token = await SeedStayWithLinkAsync();
        var otherToken = await SeedStayWithLinkAsync();
        using var client = factory.CreateClient();
        var path = $"/api/public/guest-portal/{token}";
        var endpoint = $"{path}/privacy/requests";

        using var copy = await client.PostAsJsonAsync(endpoint, new { kind = "copy" });
        using var repeated = await client.PostAsJsonAsync(endpoint, new { kind = "copy" });
        using var erasure = await client.PostAsJsonAsync(endpoint, new { kind = "erasure" });
        Assert.Equal(HttpStatusCode.Accepted, copy.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, repeated.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, erasure.StatusCode);

        using var requests = JsonDocument.Parse(await client.GetStringAsync(endpoint));
        Assert.Equal(2, requests.RootElement.GetArrayLength());
        Assert.All(requests.RootElement.EnumerateArray(), request =>
        {
            Assert.Equal(JsonValueKind.Null, request.GetProperty("completedAt").ValueKind);
            Assert.Equal(30, (request.GetProperty("deadline").GetDateTime() -
                request.GetProperty("createdAt").GetDateTime()).TotalDays, precision: 3);
        });
        Assert.Equal("[]", await client.GetStringAsync($"/api/public/guest-portal/{otherToken}/privacy/requests"));
        using var foreign = await client.PostAsync($"{path}/documents/{Guid.NewGuid()}/correction-request", null);
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
    }

    [PostgresFact]
    public async Task PortalCheckIn_RejectsMissingOrOutdatedHouseRulesAcknowledgement()
    {
        var token = await SeedStayWithLinkAsync(withCheckIn: true);
        using var client = factory.CreateClient();
        var path = $"/api/public/checkin/stay_{token}";

        using var context = JsonDocument.Parse(await client.GetStringAsync(path));
        Assert.Equal("Rispetta il silenzio.", context.RootElement.GetProperty("houseRules").GetString());
        Assert.Equal(64, context.RootElement.GetProperty("houseRulesVersion").GetString()!.Length);

        using var refused = await client.PostAsync(path, System.Net.Http.Json.JsonContent.Create(new { guests = Array.Empty<object>() }));
        await OrgTeamHttp.AssertProblemAsync(refused, HttpStatusCode.Conflict, "guest_house_rules_acknowledgement_required");
    }

    [PostgresFact]
    public async Task PortalCheckIn_NewPhotoAfterACompletedCheckIn_OpensTheNewSessionAtTheIdentity()
    {
        var done = await SeedStayWithLinkAsync(completed: true);
        var asked = await SeedStayWithLinkAsync(withCheckIn: true, completed: true);
        using var client = factory.CreateClient();

        using var receipt = JsonDocument.Parse(await client.GetStringAsync($"/api/public/checkin/stay_{done}"));
        Assert.True(receipt.RootElement.GetProperty("completed").GetBoolean());
        Assert.False(receipt.RootElement.TryGetProperty("identityRequested", out _));

        using var context = JsonDocument.Parse(await client.GetStringAsync($"/api/public/checkin/stay_{asked}"));
        Assert.False(context.RootElement.GetProperty("completed").GetBoolean());
        Assert.True(context.RootElement.GetProperty("identityRequested").GetBoolean());

        using var overview = JsonDocument.Parse(await client.GetStringAsync($"/api/public/guest-portal/{asked}"));
        Assert.True(overview.RootElement.GetProperty("checkInCompleted").GetBoolean());
        Assert.True(overview.RootElement.GetProperty("identityRequested").GetBoolean());
    }

    [PostgresFact]
    public async Task PortalCheckIn_NewPhotoThenApprovedByThePerson_ShowsTheCheckInDoneAgain()
    {
        var asked = await SeedStayWithLinkAsync(withCheckIn: true, completed: true);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var link = await db.GuestPortalLinks.SingleAsync(l => l.Token == asked);
            var guestId = await db.Bookings.Where(b => b.Id == link.BookingId).Select(b => b.GuestId).SingleAsync();
            db.BiometricVerificationLogs.Add(new BiometricVerificationLog
            {
                OrgId = link.OrgId,
                BookingId = link.BookingId,
                GuestId = guestId,
                Method = VerificationMethod.Operator,
                Outcome = BiometricOutcome.Accept,
                ModelName = "operator",
                ModelVersion = "n/a",
                CreatedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }
        using var client = factory.CreateClient();

        using var context = JsonDocument.Parse(await client.GetStringAsync($"/api/public/checkin/stay_{asked}"));
        Assert.True(context.RootElement.GetProperty("completed").GetBoolean());

        using var overview = JsonDocument.Parse(await client.GetStringAsync($"/api/public/guest-portal/{asked}"));
        Assert.True(overview.RootElement.GetProperty("checkInCompleted").GetBoolean());
        Assert.False(overview.RootElement.TryGetProperty("identityRequested", out _));
    }

    [PostgresFact]
    public async Task GuestAccount_OpensOnlyStaysOfItsVerifiedEmail()
    {
        var token = await SeedStayWithLinkAsync();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var link = await db.GuestPortalLinks.SingleAsync(l => l.Token == token);
        var email = await db.Bookings.Where(b => b.Id == link.BookingId).Select(b => b.Guest.Email).SingleAsync();
        using var matching = factory.CreateAuthenticatedClient($"auth0|guest-{Guid.NewGuid():N}", email: email, emailVerified: true);
        using var unverified = factory.CreateAuthenticatedClient($"auth0|guest-{Guid.NewGuid():N}", email: email, emailVerified: false);
        using var other = factory.CreateAuthenticatedClient($"auth0|guest-{Guid.NewGuid():N}", email: $"{Guid.NewGuid():N}@example.com", emailVerified: true);

        var path = $"/api/guest/stays/{link.BookingId:D}/open";
        Assert.Equal(HttpStatusCode.Forbidden, (await unverified.GetAsync("/api/guest/stays")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.PostAsync(path, null)).StatusCode);
        using var response = await matching.PostAsync(path, null);
        response.EnsureSuccessStatusCode();
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.EndsWith($"/s/{token}", body.RootElement.GetProperty("url").GetString());
    }

    [PostgresFact]
    public async Task OtaLink_AddsOnlyThisStayToOneVerifiedAccountUntilRevoked()
    {
        var token = await SeedStayWithLinkAsync();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var link = await db.GuestPortalLinks.SingleAsync(l => l.Token == token);
        using var first = factory.CreateAuthenticatedClient($"auth0|guest-{Guid.NewGuid():N}", email: "guest-one@example.com", emailVerified: true);
        using var second = factory.CreateAuthenticatedClient($"auth0|guest-{Guid.NewGuid():N}", email: "guest-two@example.com", emailVerified: true);
        Task<HttpResponseMessage> Attach(HttpClient client) =>
            client.PostAsync("/api/guest/stays/attach", System.Net.Http.Json.JsonContent.Create(new { token }));
        var open = $"/api/guest/stays/{link.BookingId:D}/open";

        Assert.Equal(HttpStatusCode.NotFound, (await Attach(first)).StatusCode);
        var guest = await db.Bookings.Where(b => b.Id == link.BookingId).Select(b => b.Guest).SingleAsync();
        guest.Email = $"{Guid.NewGuid():N}@guest.booking.com";
        await db.SaveChangesAsync();
        Assert.Equal(HttpStatusCode.NoContent, (await Attach(first)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Attach(first)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Attach(second)).StatusCode);
        Assert.Contains(link.BookingId.ToString(), await first.GetStringAsync("/api/guest/stays"));
        Assert.Equal(HttpStatusCode.NotFound, (await second.PostAsync(open, null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await first.PostAsync(open, null)).StatusCode);

        link.RevokedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await first.PostAsync(open, null)).StatusCode);
    }

    [PostgresFact]
    public async Task PortalChat_LocalDraft_EditApproveOrReject_DeliversOnlyApprovedReply()
    {
        var token = await SeedStayWithLinkAsync(localDrafts: true);
        using var client = factory.CreateClient();
        var path = $"/api/public/guest-portal/{token}/chat";
        async Task Send(string question)
        {
            using var message = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(new { text = question, language = "en" }) };
            message.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
            using var response = await client.SendAsync(message);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var orgId = await db.GuestPortalLinks.Where(l => l.Token == token).Select(l => l.OrgId).SingleAsync();
        var host = new Casazen.Core.Authorization.HostScope(orgId);
        var approvals = scope.ServiceProvider.GetRequiredService<IApprovalQueueService>();
        var workspace = await db.Orgs.SingleAsync(org => org.Id == orgId);
        workspace.CommercialPaidAddonsJson = "[]";
        await db.SaveChangesAsync();
        const string manualQuestion = "Could you please call me?";
        await Send(manualQuestion);
        Assert.Empty(await approvals.GetPendingAsync(host));
        Assert.Contains(manualQuestion, await client.GetStringAsync(path));

        workspace.CommercialPaidAddonsJson = """["ai"]""";
        await db.SaveChangesAsync();
        await Send("Could I leave my bags with you?");
        var first = Assert.Single(await approvals.GetPendingAsync(host));
        Assert.Equal(GuestPortalQuickReplies.Acknowledgment("en"), first.ContentText);
        Assert.DoesNotContain(first.ContentText, await client.GetStringAsync(path));
        await approvals.EditAsync(host, first.Id, "Yes, please bring them to reception.", "reviewer");
        await approvals.ApproveAsync(host, first.Id, "reviewer");
        await approvals.ApproveAsync(host, first.Id, "reviewer");

        await Send("Can I move my booking to another week?");
        var second = Assert.Single(await approvals.GetPendingAsync(host));
        await approvals.RejectAsync(host, second.Id, "reviewer", "Needs a personal answer");
        var chat = await client.GetStringAsync(path);
        Assert.Contains("Yes, please bring them to reception.", chat);
        Assert.DoesNotContain(second.ContentText, chat);
        Assert.Equal(1, await db.GuestMessages.CountAsync(m => m.OrgId == orgId && m.Sender == GuestMessageSender.Host));
    }

    private async Task<string> SeedStayWithLinkAsync(bool withCheckIn = false, int departureOffset = 8, bool localDrafts = false, bool completed = false)
    {
        var ownerId = $"auth0|portale-{Guid.NewGuid():N}";
        var org = await factory.SeedOrgForOwnerAsync(ownerId);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var property = HostScopeScenario.NewProperty(org.Id, ownerId, "Casa del Portale");
        property.Address = Address;
        property.GuestHouseGuideJson = scope.ServiceProvider.GetRequiredService<GuestHouseGuideStorage>().Protect(property.Id, new GuestHouseGuide
        {
            Arrival = "Informazioni pubbliche",
            Wifi = "wifi-riservato",
            AutoReplies = localDrafts ? new(true, true, true, true, true) : null,
        });
        if (localDrafts) db.OrgAssistantRules.Add(new OrgAssistantRules { OrgId = org.Id, Enabled = true });
        var guest = new Guest { OrgId = org.Id, FirstName = "Anna", LastName = "Ospite", Email = $"{Guid.NewGuid():N}@example.com" };
        var today = TimeProvider.System.TodayInRome();
        var booking = new Booking
        {
            OrgId = org.Id,
            PropertyId = property.Id,
            GuestId = guest.Id,
            CheckInDate = today.AddDays(departureOffset - 3),
            CheckOutDate = today.AddDays(departureOffset),
            NumberOfGuests = 2,
            Status = BookingStatus.Confirmed,
            Source = BookingSource.BookingCom,
            BasePrice = 300m,
            TotalPrice = 300m,
        };
        db.Properties.Add(property);
        db.Guests.Add(guest);
        db.Bookings.Add(booking);
        if (completed)
        {
            db.GuestCheckInSessions.Add(new GuestCheckInSession
            {
                BookingId = booking.Id,
                OrgId = org.Id,
                TokenHash = Guid.NewGuid().ToString("N"),
                Status = GuestCheckInSessionStatus.Completo,
                CreatedAt = DateTime.UtcNow.AddDays(-1),
                ExpiresAt = DateTime.UtcNow.AddDays(7),
            });
        }
        if (withCheckIn)
        {
            property.HouseRules = "Rispetta il silenzio.";
            db.GuestCheckInSessions.Add(new GuestCheckInSession
            {
                BookingId = booking.Id,
                OrgId = org.Id,
                TokenHash = Guid.NewGuid().ToString("N"),
                ExpiresAt = DateTime.UtcNow.AddDays(7),
            });
        }
        await db.SaveChangesAsync();

        var links = scope.ServiceProvider.GetRequiredService<IGuestPortalLinkService>();
        return (await links.GetOrCreateAsync(org.Id, booking.Id, createdByUserId: null))!.Link.Token;
    }
}
