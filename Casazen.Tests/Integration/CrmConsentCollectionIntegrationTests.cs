using System.Net;
using System.Text;
using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Email;
using Casazen.Infrastructure.Email.Templates;
using Casazen.Infrastructure.Services;
using Casazen.Tests.Unit.Email;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using PlanTierEnum = Casazen.Core.Entities.Enums.PlanTier;

namespace Casazen.Tests.Integration;

/// <summary>
/// The web host with the text of the marketing consent and the soft opt-in notice versioned (the product owner's legal texts), the secret of the
/// signed links set and the e-mails recorded instead of queued, so a test can read every message a guest would receive (or prove there is none).
/// </summary>
public class ConsentCollectionFactory : CheckInWebApplicationFactory
{
    public const string MarketingVersion = "marketing-2026-10-test";
    public const string NoticeVersion = "notice-2026-10-test";

    private readonly RecordingEmailQueue _emails = new();

    public IReadOnlyList<(string? To, EmailContent Content, string Template)> SentEmails() => _emails.Snapshot();

    public bool RefuseEmails
    {
        get => _emails.Refuse;
        set => _emails.Refuse = value;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Gdpr:MarketingConsentVersion"] = MarketingVersion,
            ["Gdpr:SoftOptInNoticeVersion"] = NoticeVersion,
            ["SIGNED_LINK_SECRET"] = "integration-test-signed-link-secret",
        }));
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IEmailQueue>();
            services.AddSingleton<IEmailQueue>(_emails);
        });
    }
}

/// <summary>The same host with the soft opt-in of the stay turned on (<c>Features:CheckInSoftOptIn</c>).</summary>
public class CheckInSoftOptInFactory : ConsentCollectionFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?> { ["Features:CheckInSoftOptIn"] = "true" }));
    }
}

/// <summary>
/// The consents collected at the checkout of the booking site and at the online check-in feed the CRM, with the soft opt-in of the stay on. The checkout keeps the proof of what
/// each guest agreed to, per channel, in the same insert as the booking, and makes the matching contacts; the soft opt-in notice is recorded as
/// presented only when it is the one in force; a minor never becomes a marketing contact. An address given for the stay reaches the campaigns
/// with no confirmation e-mail: the guest who booked on the soft opt-in, unless they object at the check-in; another guest of the stay only with
/// the consent they ticked. Over HTTP, on the real host (PostgreSQL in CI), with the e-mails recorded.
/// </summary>
public class CrmConsentCollectionIntegrationTests : IClassFixture<CheckInSoftOptInFactory>
{
    private const string ConsentVersion = "2026-06-direct-checkout-v1";
    private readonly ConsentCollectionFactory _factory;

    public CrmConsentCollectionIntegrationTests(CheckInSoftOptInFactory factory)
    {
        _factory = factory;
        FakeStripeService.Reset();
    }

    [Fact]
    public async Task DirectCheckout_PerChannelConsent_RecordsHistoryAndContact_Test()
    {
        var property = await SeedPropertyAsync();
        using var client = _factory.CreateClient();
        var guestEmail = $"mario.{Guid.NewGuid():N}@example.com";

        var response = await PostAsync(
            client,
            Payload(property.Id, guestEmail, 40, consentEmail: true, consentWhatsApp: true, notice: ConsentCollectionFactory.NoticeVersion));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var bookingId = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("bookingId").GetGuid();
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var booking = await db.Bookings.IgnoreQueryFilters().AsNoTracking().Include(b => b.Guest).SingleAsync(b => b.Id == bookingId);

        var history = await db.GuestConsentRecords.IgnoreQueryFilters().AsNoTracking().Where(r => r.GuestId == booking.GuestId).ToListAsync();
        Assert.Equal(3, history.Count);
        Assert.Equal(
            2,
            history.Count(r => r is
            {
                Purpose: GuestConsentPurpose.Marketing,
                Action: GuestConsentAction.Granted,
                Source: GuestConsentSource.BookingCheckout,
                Version: ConsentCollectionFactory.MarketingVersion,
            }));
        var notice = Assert.Single(history, r => r.Purpose == GuestConsentPurpose.SoftOptInNotice);
        Assert.Equal(
            (GuestConsentAction.NoticePresented, ConsentCollectionFactory.NoticeVersion, GuestConsentSource.BookingCheckout),
            (notice.Action, notice.Version, notice.Source));
        Assert.True(booking.Guest.MarketingConsent);

        Assert.Null(notice.Note);
        Assert.Equal(
            new[] { GuestConsentChannelNote.Email, GuestConsentChannelNote.WhatsApp },
            history.Where(r => r.Purpose == GuestConsentPurpose.Marketing).Select(r => r.Note ?? string.Empty).Order().ToArray());

        var contacts = await db.GuestContacts.IgnoreQueryFilters().AsNoTracking().Where(c => c.OrgId == property.OrgId).ToListAsync();
        var email = Assert.Single(contacts, c => c.Channel == GuestContactChannel.Email);
        var whatsApp = Assert.Single(contacts, c => c.Channel == GuestContactChannel.WhatsApp);
        Assert.Equal(guestEmail, email.Value);
        Assert.Equal("+393331234567", whatsApp.Value);
        foreach (var contact in new[] { email, whatsApp })
        {
            Assert.Equal(GuestContactLegalBasis.Consent, contact.LegalBasis);
            Assert.Equal(GuestContactOrigin.DirectBooking, contact.Origin);
            Assert.Equal(GuestConsentSource.BookingCheckout, contact.ConsentSource);
            Assert.Equal(ConsentCollectionFactory.MarketingVersion, contact.BasisVersion);
            Assert.Equal(booking.GuestId, contact.GuestId);
        }

        Assert.Equal((GuestContactConfirmation.Unconfirmed, 0), (email.Confirmation, email.ConfirmationSentCount));
        Assert.DoesNotContain(_factory.SentEmails(), mail => mail.To == guestEmail && mail.Template == EmailTemplates.Names.MarketingConfirmation);
        Assert.True(CrmReachability.StayTied.CanReceiveMarketing(email));
        Assert.False(CrmReachability.StayTied.CanRequestConfirmation(email));
    }

    [Fact]
    public async Task DirectCheckout_SoftOptInNoticeOutdated_Is409_Test()
    {
        var property = await SeedPropertyAsync();
        using var client = _factory.CreateClient();

        var outdated = await PostAsync(client, Payload(property.Id, $"old.{Guid.NewGuid():N}@example.com", 50, notice: "notice-2020-old"));

        Assert.Equal(HttpStatusCode.Conflict, outdated.StatusCode);
        var problem = JsonDocument.Parse(await outdated.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("direct_booking_soft_opt_in_notice_outdated", problem.GetProperty("code").GetString());
        Assert.False(string.IsNullOrWhiteSpace(problem.GetProperty("detail").GetString()));
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.False(await db.Bookings.IgnoreQueryFilters().AnyAsync(b => b.PropertyId == property.Id));
            Assert.False(await db.Guests.IgnoreQueryFilters().AnyAsync(g => g.OrgId == property.OrgId));
            Assert.False(await db.GuestConsentRecords.IgnoreQueryFilters().AnyAsync(r => r.OrgId == property.OrgId));
        }

        var current = await PostAsync(
            client, Payload(property.Id, $"new.{Guid.NewGuid():N}@example.com", 50, notice: ConsentCollectionFactory.NoticeVersion));
        var shownNone = await PostAsync(client, Payload(property.Id, $"none.{Guid.NewGuid():N}@example.com", 60));

        Assert.Equal(HttpStatusCode.OK, current.StatusCode);
        Assert.Equal(HttpStatusCode.OK, shownNone.StatusCode);
        using var verify = _factory.Services.CreateScope();
        var verifyDb = verify.ServiceProvider.GetRequiredService<AppDbContext>();
        var rows = await verifyDb.GuestConsentRecords.IgnoreQueryFilters().AsNoTracking().Where(r => r.OrgId == property.OrgId).ToListAsync();
        var presented = Assert.Single(rows);
        Assert.Equal((GuestConsentPurpose.SoftOptInNotice, ConsentCollectionFactory.NoticeVersion), (presented.Purpose, presented.Version));
    }

    [Fact]
    public async Task DirectCheckout_WhatsAppWithoutAPhone_Is422_AndStoresNothing_Test()
    {
        var property = await SeedPropertyAsync();
        using var client = _factory.CreateClient();

        var withoutPhone = await PostAsync(
            client, Payload(property.Id, $"nophone.{Guid.NewGuid():N}@example.com", 70, consentWhatsApp: true, phone: null));
        var shortNumber = await PostAsync(
            client, Payload(property.Id, $"short.{Guid.NewGuid():N}@example.com", 70, consentWhatsApp: true, phone: "12"));

        foreach (var refused in new[] { withoutPhone, shortNumber })
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
            var problem = JsonDocument.Parse(await refused.Content.ReadAsStringAsync()).RootElement;
            Assert.Equal("direct_booking_whatsapp_requires_phone", problem.GetProperty("code").GetString());
            Assert.False(string.IsNullOrWhiteSpace(problem.GetProperty("detail").GetString()));
        }

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.False(await db.Bookings.IgnoreQueryFilters().AnyAsync(b => b.PropertyId == property.Id));
            Assert.False(await db.GuestConsentRecords.IgnoreQueryFilters().AnyAsync(r => r.OrgId == property.OrgId));
            Assert.False(await db.GuestContacts.IgnoreQueryFilters().AnyAsync(c => c.OrgId == property.OrgId));
        }

        var withPhone = await PostAsync(
            client, Payload(property.Id, $"phone.{Guid.NewGuid():N}@example.com", 70, consentWhatsApp: true));

        Assert.Equal(HttpStatusCode.OK, withPhone.StatusCode);
    }

    [Fact]
    public async Task CheckIn_MinorBooker_CreatesNoMarketingContact_Test()
    {
        var seed = await _factory.SeedConfirmedBookingWithTokenAsync(numberOfGuests: 1);
        var token = await CreateCheckInSessionAsync(seed.BookingId);
        using var client = _factory.CreateClient();

        var response = await client.PostAsync(
            $"/api/public/checkin/{token}",
            CheckInPayload(TimeProvider.System.TodayInRome().AddYears(-10), "Piccolo.Offerte@Example.it"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.True(json.RootElement.GetProperty("errors").TryGetProperty("MarketingConsentEmail", out _));
        await AssertNoMarketingTraceAsync(seed.BookingId, seed.GuestId);
        Assert.DoesNotContain(_factory.SentEmails(), mail => mail.To == "piccolo.offerte@example.it");
    }

    /// <summary>
    /// Another guest of the stay ticks the consent and types their address: the address is a consent of the check-in and reaches the campaigns
    /// at once, with no confirmation e-mail. The guest who booked, who saw the notice and did not object, is on the soft opt-in beside it.
    /// </summary>
    [Fact]
    public async Task CheckIn_CompanionConsent_IsReachableWithNoConfirmationEmail_Test()
    {
        var seed = await _factory.SeedConfirmedBookingWithTokenAsync(numberOfGuests: 1);
        var token = await CreateCheckInSessionAsync(seed.BookingId);
        using var client = _factory.CreateClient();

        var response = await client.PostAsync(
            $"/api/public/checkin/{token}",
            CheckInPayload(new DateTime(1990, 5, 15), "Luigi.Offerte@Example.it"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var contacts = await ContactsOfAsync(seed.BookingId);
        Assert.Equal(2, contacts.Count);
        var contact = Assert.Single(contacts, c => c.Value == "luigi.offerte@example.it");
        Assert.Equal(GuestContactChannel.Email, contact.Channel);
        Assert.Equal(GuestContactOrigin.CheckIn, contact.Origin);
        Assert.Equal(GuestContactLegalBasis.Consent, contact.LegalBasis);
        Assert.Equal(GuestConsentSource.GuestPortal, contact.ConsentSource);
        Assert.Equal(ConsentCollectionFactory.MarketingVersion, contact.BasisVersion);
        Assert.Equal(seed.GuestId, contact.GuestId);
        Assert.Equal((GuestContactConfirmation.Unconfirmed, 0), (contact.Confirmation, contact.ConfirmationSentCount));
        Assert.True(CrmReachability.StayTied.CanReceiveMarketing(contact));
        Assert.False(CrmReachability.StayTied.CanRequestConfirmation(contact));
        Assert.Equal(GuestContactLegalBasis.SoftOptIn, Assert.Single(contacts, c => c.Value == BookingAddressOf(seed)).LegalBasis);
        Assert.DoesNotContain(_factory.SentEmails(), mail => mail.Template == EmailTemplates.Names.MarketingConfirmation
            && (mail.To == "luigi.offerte@example.it" || mail.To == BookingAddressOf(seed)));
    }

    /// <summary>
    /// The guest who booked saw the soft opt-in notice (art. 130 c. 4 Codice privacy) and left the objection unticked: the address of the booking
    /// is a soft opt-in of the check-in, with the version of the notice, and reaches the campaigns with no confirmation e-mail. The notice shown is
    /// in the privacy history. Nobody else of the stay consented, so nothing else becomes a marketing contact.
    /// </summary>
    [Fact]
    public async Task CheckIn_PurchaserWithoutObjection_IsOnTheSoftOptInAndReachable_Test()
    {
        var seed = await _factory.SeedConfirmedBookingWithTokenAsync(numberOfGuests: 1);
        var token = await CreateCheckInSessionAsync(seed.BookingId);
        using var client = _factory.CreateClient();

        var context = JsonDocument.Parse(await client.GetStringAsync($"/api/public/checkin/{token}")).RootElement;
        var response = await client.PostAsync($"/api/public/checkin/{token}", CheckInPayload(new DateTime(1990, 5, 15), marketingEmail: null));

        Assert.Equal(ConsentCollectionFactory.NoticeVersion, context.GetProperty("softOptInNoticeVersion").GetString());
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var contact = Assert.Single(await ContactsOfAsync(seed.BookingId));
        Assert.Equal(BookingAddressOf(seed), contact.Value);
        Assert.Equal(
            (GuestContactOrigin.CheckIn, GuestContactLegalBasis.SoftOptIn, GuestConsentSource.GuestPortal, ConsentCollectionFactory.NoticeVersion),
            (contact.Origin, contact.LegalBasis, contact.ConsentSource, contact.BasisVersion));
        Assert.True(CrmReachability.StayTied.CanReceiveMarketing(contact));
        Assert.False(CrmReachability.StayTied.CanRequestConfirmation(contact));
        Assert.Null(CrmReachability.StayTied.ReachabilityReason(contact));
        Assert.DoesNotContain(_factory.SentEmails(), mail => mail.To == contact.Value);

        var history = await HistoryOfAsync(seed.GuestId);
        var notice = Assert.Single(history, r => r.Purpose == GuestConsentPurpose.SoftOptInNotice);
        Assert.Equal((GuestConsentAction.NoticePresented, ConsentCollectionFactory.NoticeVersion), (notice.Action, notice.Version));
        Assert.DoesNotContain(history, r => r.Purpose == GuestConsentPurpose.Marketing);
    }

    /// <summary>
    /// The guest who booked ticks «I don't want to receive offers and news»: the objection is an unsubscribe. The address of the booking is
    /// suppressed with source <c>checkin</c>, goes on the suppression list and is never reachable, the history has the withdrawal of the check-in
    /// after the notice, and no e-mail is sent. Neither the sync of the CRM nor a later notice of another purchase brings it back.
    /// </summary>
    [Fact]
    public async Task CheckIn_PurchaserWithObjection_IsSuppressedAndNeverReachable_Test()
    {
        var seed = await _factory.SeedConfirmedBookingWithTokenAsync(numberOfGuests: 1);
        var token = await CreateCheckInSessionAsync(seed.BookingId);
        using var client = _factory.CreateClient();

        var response = await client.PostAsync(
            $"/api/public/checkin/{token}", CheckInPayload(new DateTime(1990, 5, 15), marketingEmail: null, marketingObjection: true));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var contact = Assert.Single(await ContactsOfAsync(seed.BookingId));
        Assert.Equal(BookingAddressOf(seed), contact.Value);
        Assert.True(contact.IsSuppressed);
        Assert.Equal(CrmContactRules.SuppressionSourceCheckIn, contact.SuppressedSource);
        Assert.False(CrmReachability.StayTied.CanReceiveMarketing(contact));
        Assert.False(CrmReachability.StayTied.CanRequestConfirmation(contact));
        Assert.Equal(CrmContactRules.ReasonSuppressed, CrmReachability.StayTied.ReachabilityReason(contact));
        Assert.DoesNotContain(_factory.SentEmails(), mail => mail.To == contact.Value);

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.True(await db.SuppressionListEntries.IgnoreQueryFilters().AnyAsync(e => e.OrgId == contact.OrgId && e.Source == CrmContactRules.SuppressionSourceCheckIn));
            Assert.False((await db.Guests.IgnoreQueryFilters().AsNoTracking().SingleAsync(g => g.Id == seed.GuestId)).MarketingConsent);
        }

        var history = await HistoryOfAsync(seed.GuestId);
        var withdrawn = Assert.Single(history, r => r.Purpose == GuestConsentPurpose.Marketing);
        Assert.Equal(
            (GuestConsentAction.Withdrawn, GuestConsentSource.GuestPortal, GuestConsentChannelNote.Email, ConsentCollectionFactory.NoticeVersion),
            (withdrawn.Action, withdrawn.Source, withdrawn.Note, withdrawn.Version));
        Assert.Single(history, r => r.Purpose == GuestConsentPurpose.SoftOptInNotice);

        using (var scope = _factory.Services.CreateScope())
        {
            var crm = scope.ServiceProvider.GetRequiredService<ICrmContactService>();
            await crm.SyncFromGuestAsync(seed.GuestId);
            await crm.UpsertContactAsync(new CrmContactInput(
                contact.OrgId,
                GuestContactChannel.Email,
                contact.Value,
                GuestContactOrigin.CheckIn,
                contact.GuestCrmProfileId,
                seed.GuestId,
                "Luigi Verdi",
                null,
                BookingSource.Direct,
                new CrmBasisEvidence(ConsentCollectionFactory.NoticeVersion, DateTime.UtcNow.AddMinutes(1), GuestConsentSource.GuestPortal),
                true));
        }

        var after = Assert.Single(await ContactsOfAsync(seed.BookingId), c => c.Channel == GuestContactChannel.Email);
        Assert.True(after.IsSuppressed);
        Assert.False(CrmReachability.StayTied.CanReceiveMarketing(after));
    }

    /// <summary>
    /// The objection and a consent for the same person cannot stand together: an objection with the e-mail consent on the address of the
    /// booking, or with the WhatsApp consent (the phone of the booking), is a 400 on the objection and stores nothing. An objection with the
    /// consent of another guest on another address is two people's answers and goes through.
    /// </summary>
    [Fact]
    public async Task CheckIn_ObjectionWithTheConsentOfTheSamePerson_Is400_Test()
    {
        var seed = await _factory.SeedConfirmedBookingWithTokenAsync(numberOfGuests: 1);
        var token = await CreateCheckInSessionAsync(seed.BookingId);
        using var client = _factory.CreateClient();

        var sameAddress = await client.PostAsync(
            $"/api/public/checkin/{token}",
            CheckInPayload(new DateTime(1990, 5, 15), BookingAddressOf(seed).ToUpperInvariant(), marketingObjection: true));
        var whatsApp = await client.PostAsync(
            $"/api/public/checkin/{token}",
            CheckInPayload(new DateTime(1990, 5, 15), marketingEmail: null, marketingObjection: true, consentWhatsApp: true));

        foreach (var refused in new[] { sameAddress, whatsApp })
        {
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            using var json = JsonDocument.Parse(await refused.Content.ReadAsStringAsync());
            Assert.True(json.RootElement.GetProperty("errors").TryGetProperty("MarketingObjection", out _));
        }

        await AssertNoMarketingTraceAsync(seed.BookingId, seed.GuestId);

        var anotherGuest = await client.PostAsync(
            $"/api/public/checkin/{token}",
            CheckInPayload(new DateTime(1990, 5, 15), "Compagna.Viaggio@Example.it", marketingObjection: true));

        Assert.Equal(HttpStatusCode.OK, anotherGuest.StatusCode);
        var contacts = await ContactsOfAsync(seed.BookingId);
        Assert.True(Assert.Single(contacts, c => c.Value == BookingAddressOf(seed)).IsSuppressed);
        Assert.True(CrmReachability.StayTied.CanReceiveMarketing(Assert.Single(contacts, c => c.Value == "compagna.viaggio@example.it")));
    }

    /// <summary>
    /// The address of an OTA booking is a relay of the OTA, never the guest's: it gets no soft opt-in. The guest who booked may type their own
    /// address under the notice, and that one is the soft opt-in of the check-in; an address that is not one is a 400 and stores nothing.
    /// </summary>
    [Fact]
    public async Task CheckIn_OtaBooking_TheSoftOptInGoesOnTheAddressTypedUnderTheNotice_Test()
    {
        var seed = await _factory.SeedConfirmedBookingWithTokenAsync(numberOfGuests: 1);
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var booking = await db.Bookings.IgnoreQueryFilters().SingleAsync(b => b.Id == seed.BookingId);
            booking.Source = BookingSource.Airbnb;
            await db.SaveChangesAsync();
        }

        var token = await CreateCheckInSessionAsync(seed.BookingId);
        using var client = _factory.CreateClient();

        var invalid = await client.PostAsync(
            $"/api/public/checkin/{token}", CheckInPayload(new DateTime(1990, 5, 15), marketingEmail: null, softOptInEmail: "non-un-indirizzo"));

        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        using (var json = JsonDocument.Parse(await invalid.Content.ReadAsStringAsync()))
            Assert.True(json.RootElement.GetProperty("errors").TryGetProperty("SoftOptInEmail", out _));
        Assert.Empty(await ContactsOfAsync(seed.BookingId));

        var typed = await client.PostAsync(
            $"/api/public/checkin/{token}", CheckInPayload(new DateTime(1990, 5, 15), marketingEmail: null, softOptInEmail: "Vera.Ospite@Example.it"));

        Assert.Equal(HttpStatusCode.OK, typed.StatusCode);
        var contact = Assert.Single(await ContactsOfAsync(seed.BookingId));
        Assert.Equal("vera.ospite@example.it", contact.Value);
        Assert.Equal((GuestContactOrigin.CheckIn, GuestContactLegalBasis.SoftOptIn), (contact.Origin, contact.LegalBasis));
        Assert.True(CrmReachability.StayTied.CanReceiveMarketing(contact));
        Assert.DoesNotContain(_factory.SentEmails(), mail => mail.To == "vera.ospite@example.it");
    }

    private async Task<List<GuestContact>> ContactsOfAsync(Guid bookingId)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var orgId = await db.Bookings.IgnoreQueryFilters().Where(b => b.Id == bookingId).Select(b => b.OrgId).SingleAsync();
        return await db.GuestContacts.IgnoreQueryFilters().AsNoTracking().Where(c => c.OrgId == orgId).ToListAsync();
    }

    private async Task<List<GuestConsentRecord>> HistoryOfAsync(Guid guestId)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.GuestConsentRecords.IgnoreQueryFilters().AsNoTracking().Where(r => r.GuestId == guestId).ToListAsync();
    }

    private static string BookingAddressOf(ConfirmedBookingSeed seed) => $"guest-{seed.GuestId:N}@example.com";

    private async Task AssertNoMarketingTraceAsync(Guid bookingId, Guid guestId)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False(await db.MarketingConsentRecords.IgnoreQueryFilters().AnyAsync(r => r.BookingId == bookingId));
        Assert.False(await db.GuestConsentRecords.IgnoreQueryFilters().AnyAsync(r => r.GuestId == guestId && r.Purpose == GuestConsentPurpose.Marketing));
        var orgId = await db.Bookings.IgnoreQueryFilters().Where(b => b.Id == bookingId).Select(b => b.OrgId).SingleAsync();
        Assert.False(await db.GuestContacts.IgnoreQueryFilters().AnyAsync(c => c.OrgId == orgId));
    }

    private Task<string> CreateCheckInSessionAsync(Guid bookingId) => CreateCheckInSessionAsync(_factory, bookingId);

    internal static async Task<string> CreateCheckInSessionAsync(CasazenWebApplicationFactory factory, Guid bookingId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var booking = await db.Bookings.FindAsync(bookingId);
        var service = new GuestCheckInService(db, NullLogger<GuestCheckInService>.Instance);
        return await service.CreateSessionAsync(bookingId, booking!.OrgId);
    }

    internal static StringContent CheckInPayload(
        DateTime bookerBirthDate,
        string? marketingEmail,
        bool marketingObjection = false,
        bool consentWhatsApp = false,
        string? softOptInEmail = null)
    {
        var body = new
        {
            guests = new[]
            {
                new
                {
                    type = "SingleGuest",
                    firstName = "Luigi",
                    lastName = "Verdi",
                    gender = "Male",
                    dateOfBirth = bookerBirthDate.ToString("yyyy-MM-dd"),
                    bornInItaly = true,
                    birthComuneName = "Roma",
                    birthProvince = "RM",
                    citizenshipName = "Italia",
                    documentType = "Passport",
                    documentNumber = "YA1234567",
                    documentIssuePlaceName = "Roma",
                },
            },
            marketingConsentEmail = marketingEmail is not null,
            marketingConsentWhatsApp = consentWhatsApp,
            marketingEmail,
            marketingObjection,
            softOptInEmail,
        };
        return new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
    }

    private static Dictionary<string, object?> Payload(
        Guid propertyId,
        string guestEmail,
        int daysAhead,
        bool consentEmail = false,
        bool consentWhatsApp = false,
        string? notice = null,
        string? phone = "+393331234567")
    {
        var checkIn = TimeProvider.System.TodayInRome().AddDays(daysAhead);
        var fields = new Dictionary<string, object?>
        {
            ["propertyId"] = propertyId,
            ["checkInDate"] = checkIn.ToString("yyyy-MM-dd"),
            ["checkOutDate"] = checkIn.AddDays(3).ToString("yyyy-MM-dd"),
            ["numberOfAdults"] = 2,
            ["numberOfChildren"] = 0,
            ["guest"] = new
            {
                firstName = "Mario",
                lastName = "Rossi",
                email = guestEmail,
                phone,
                country = "IT",
            },
            ["consent"] = new { dataProcessing = true, consentVersion = ConsentVersion },
            ["paymentOption"] = "Immediate",
        };
        if (consentEmail)
            fields["marketingConsentEmail"] = true;
        if (consentWhatsApp)
            fields["marketingConsentWhatsApp"] = true;
        if (notice is not null)
            fields["softOptInNoticeVersion"] = notice;

        return fields;
    }

    private static Task<HttpResponseMessage> PostAsync(HttpClient client, object payload) =>
        client.PostAsync("/api/public/bookings", new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"));

    private async Task<Property> SeedPropertyAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var org = new OrgEntity
        {
            Name = "Consent Collection Org",
            Slug = $"ccc-{Guid.NewGuid():N}",
            DisplayName = "Consent Collection Org",
            ContactEmail = "ccc@example.com",
            PlanTier = PlanTierEnum.Pro,
            SubscriptionId = $"sub_test_{Guid.NewGuid():N}",
            SubscriptionStatus = SubscriptionStatus.Active,
            IsActive = true,
            StripeConnectedAccountId = "acct_test_connect_ready",
            ConnectChargesEnabled = true,
        };
        db.Orgs.Add(org);
        var property = new Property
        {
            OwnerId = $"auth0|owner-{Guid.NewGuid():N}",
            OrgId = org.Id,
            Name = "Consent Collection Villa",
            Slug = $"villa-{Guid.NewGuid():N}",
            Description = "Integration test property",
            Address = $"Via Consenso {Guid.NewGuid():N}",
            City = "Seveso",
            PostalCode = "20822",
            Bedrooms = 2,
            Bathrooms = 1,
            MaxGuests = 4,
            NightlyRate = 100m,
            CleaningFee = 20m,
            CinCode = "IT108040C2ABCDEFGH",
            IsActive = true,
            ComplianceStatus = PropertyComplianceStatus.Active,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        };
        db.Properties.Add(property);
        await db.SaveChangesAsync();
        return property;
    }
}

/// <summary>The default host, no soft opt-in notice versioned, with the soft opt-in of the stay turned on.</summary>
public class SoftOptInWithoutNoticeFactory : CasazenWebApplicationFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?> { ["Features:CheckInSoftOptIn"] = "true", ["Features:CheckInIdentityVerification"] = "true" }));
    }
}

public class CrmConsentCollectionWithoutNoticeIntegrationTests : IClassFixture<SoftOptInWithoutNoticeFactory>
{
    private readonly CasazenWebApplicationFactory _factory;

    public CrmConsentCollectionWithoutNoticeIntegrationTests(SoftOptInWithoutNoticeFactory factory)
    {
        _factory = factory;
        FakeStripeService.Reset();
    }

    [Fact]
    public async Task DirectCheckout_NoNoticeConfigured_RefusesAVersionAndTheOrgPublishesNone_Test()
    {
        var property = await SeedPropertyAsync();
        using var client = _factory.CreateClient();

        var org = JsonDocument.Parse(await client.GetStringAsync($"/api/public/orgs/{await SlugOfAsync(property.OrgId)}")).RootElement;
        var refused = await PostAsync(client, Payload(property.Id, notice: "notice-2026-10"));
        var plain = await PostAsync(client, Payload(property.Id, notice: null));

        Assert.Equal(JsonValueKind.Null, org.GetProperty("softOptInNoticeVersion").ValueKind);
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal(
            "direct_booking_soft_opt_in_notice_outdated",
            JsonDocument.Parse(await refused.Content.ReadAsStringAsync()).RootElement.GetProperty("code").GetString());
        Assert.Equal(HttpStatusCode.OK, plain.StatusCode);
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False(await db.GuestConsentRecords.IgnoreQueryFilters().AnyAsync(r => r.OrgId == property.OrgId));
    }

    /// <summary>
    /// Without a versioned soft opt-in notice the check-in offers none: the context names no version, the guest who booked gets no soft opt-in
    /// and the address of the booking is never a marketing contact.
    /// </summary>
    [Fact]
    public async Task CheckIn_NoNoticeConfigured_GivesNoSoftOptIn_Test()
    {
        var seed = await _factory.SeedConfirmedBookingWithTokenAsync(numberOfGuests: 1);
        var token = await CrmConsentCollectionIntegrationTests.CreateCheckInSessionAsync(_factory, seed.BookingId);
        using var client = _factory.CreateClient();

        var context = JsonDocument.Parse(await client.GetStringAsync($"/api/public/checkin/{token}")).RootElement;
        var response = await client.PostAsync(
            $"/api/public/checkin/{token}", CrmConsentCollectionIntegrationTests.CheckInPayload(new DateTime(1990, 5, 15), marketingEmail: null));

        Assert.False(context.TryGetProperty("softOptInNoticeVersion", out var version) && version.ValueKind != JsonValueKind.Null);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var contacts = await db.GuestContacts.IgnoreQueryFilters().AsNoTracking().Where(c => c.GuestId == seed.GuestId).ToListAsync();
        Assert.DoesNotContain(contacts, CrmReachability.StayTied.CanReceiveMarketing);
        Assert.DoesNotContain(contacts, c => c.LegalBasis >= GuestContactLegalBasis.SoftOptIn);
        Assert.False(await db.GuestConsentRecords.IgnoreQueryFilters().AnyAsync(r => r.GuestId == seed.GuestId && r.Purpose == GuestConsentPurpose.SoftOptInNotice));
    }

    private static Dictionary<string, object?> Payload(Guid propertyId, string? notice)
    {
        var checkIn = TimeProvider.System.TodayInRome().AddDays(40);
        var fields = new Dictionary<string, object?>
        {
            ["propertyId"] = propertyId,
            ["checkInDate"] = checkIn.ToString("yyyy-MM-dd"),
            ["checkOutDate"] = checkIn.AddDays(3).ToString("yyyy-MM-dd"),
            ["numberOfAdults"] = 2,
            ["numberOfChildren"] = 0,
            ["guest"] = new
            {
                firstName = "Mario",
                lastName = "Rossi",
                email = $"mario.{Guid.NewGuid():N}@example.com",
                phone = "+393331234567",
                country = "IT",
            },
            ["consent"] = new { dataProcessing = true, consentVersion = "2026-06-direct-checkout-v1" },
            ["paymentOption"] = "Immediate",
        };
        if (notice is not null)
            fields["softOptInNoticeVersion"] = notice;

        return fields;
    }

    private static Task<HttpResponseMessage> PostAsync(HttpClient client, object payload) =>
        client.PostAsync("/api/public/bookings", new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"));

    private async Task<string> SlugOfAsync(Guid orgId)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.Orgs.AsNoTracking().Where(o => o.Id == orgId).Select(o => o.Slug).SingleAsync();
    }

    private async Task<Property> SeedPropertyAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var org = new OrgEntity
        {
            Name = "No Notice Org",
            Slug = $"nno-{Guid.NewGuid():N}",
            DisplayName = "No Notice Org",
            ContactEmail = "nno@example.com",
            PlanTier = PlanTierEnum.Pro,
            SubscriptionId = $"sub_test_{Guid.NewGuid():N}",
            SubscriptionStatus = SubscriptionStatus.Active,
            IsActive = true,
            StripeConnectedAccountId = "acct_test_connect_ready",
            ConnectChargesEnabled = true,
        };
        db.Orgs.Add(org);
        var property = new Property
        {
            OwnerId = $"auth0|owner-{Guid.NewGuid():N}",
            OrgId = org.Id,
            Name = "No Notice Villa",
            Slug = $"villa-{Guid.NewGuid():N}",
            Description = "Integration test property",
            Address = $"Via Informativa {Guid.NewGuid():N}",
            City = "Seveso",
            PostalCode = "20822",
            Bedrooms = 2,
            Bathrooms = 1,
            MaxGuests = 4,
            NightlyRate = 100m,
            CleaningFee = 20m,
            CinCode = "IT108040C2ABCDEFGH",
            IsActive = true,
            ComplianceStatus = PropertyComplianceStatus.Active,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        };
        db.Properties.Add(property);
        await db.SaveChangesAsync();
        return property;
    }
}

/// <summary>
/// With the soft opt-in of the stay turned off (<c>Features:CheckInSoftOptIn</c>, the default) the check-in works as before it: the page shows no
/// soft opt-in notice, an objection sent anyway is not read, the guest who booked gets no soft opt-in, and the e-mail consent ticked at the
/// check-in waits for the double opt-in, whose e-mail is queued at once.
/// </summary>
public class CrmConsentCollectionFlagOffIntegrationTests : IClassFixture<ConsentCollectionFactory>
{
    private readonly ConsentCollectionFactory _factory;

    public CrmConsentCollectionFlagOffIntegrationTests(ConsentCollectionFactory factory) => _factory = factory;

    [Fact]
    public async Task CheckIn_FlagOff_NoSoftOptIn_AndTheEmailConsentQueuesItsConfirmation_Test()
    {
        var seed = await _factory.SeedConfirmedBookingWithTokenAsync(numberOfGuests: 1);
        var token = await CrmConsentCollectionIntegrationTests.CreateCheckInSessionAsync(_factory, seed.BookingId);
        using var client = _factory.CreateClient();

        var context = JsonDocument.Parse(await client.GetStringAsync($"/api/public/checkin/{token}")).RootElement;
        var response = await client.PostAsync(
            $"/api/public/checkin/{token}",
            CrmConsentCollectionIntegrationTests.CheckInPayload(new DateTime(1990, 5, 15), "Luigi.Offerte@Example.it", marketingObjection: true));

        Assert.False(context.TryGetProperty("softOptInNoticeVersion", out var version) && version.ValueKind != JsonValueKind.Null);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var orgId = await db.Bookings.IgnoreQueryFilters().Where(b => b.Id == seed.BookingId).Select(b => b.OrgId).SingleAsync();

        var contact = Assert.Single(await db.GuestContacts.IgnoreQueryFilters().AsNoTracking().Where(c => c.OrgId == orgId).ToListAsync());
        Assert.Equal("luigi.offerte@example.it", contact.Value);
        Assert.Equal(
            (GuestContactOrigin.CheckIn, GuestContactLegalBasis.Consent, GuestConsentSource.GuestPortal, false),
            (contact.Origin, contact.LegalBasis, contact.ConsentSource, contact.IsSuppressed));
        Assert.Equal((GuestContactConfirmation.Pending, 1), (contact.Confirmation, contact.ConfirmationSentCount));
        Assert.Single(
            _factory.SentEmails(),
            mail => mail.To == "luigi.offerte@example.it" && mail.Template == EmailTemplates.Names.MarketingConfirmation);
        Assert.False(CrmReachability.DoubleOptIn.CanReceiveMarketing(contact));
        Assert.True(CrmReachability.DoubleOptIn.CanRequestConfirmation(contact));

        var history = await db.GuestConsentRecords.IgnoreQueryFilters().AsNoTracking().Where(r => r.GuestId == seed.GuestId).ToListAsync();
        Assert.DoesNotContain(history, r => r.Purpose == GuestConsentPurpose.SoftOptInNotice);
        Assert.DoesNotContain(history, r => r.Action == GuestConsentAction.Withdrawn);
        Assert.False(await db.SuppressionListEntries.IgnoreQueryFilters().AnyAsync(e => e.OrgId == orgId));
    }
}
