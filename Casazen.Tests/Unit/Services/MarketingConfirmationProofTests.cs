using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Options;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Email;
using Casazen.Infrastructure.Services;
using Casazen.Tests.Unit.Email;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Casazen.Tests.Unit.Services;

/// <summary>
/// E07/F04/US01/T01 (NF-90, CRM-03, AC-NF90-5): the proofs of the double opt-in. The link holds no personal data and a changed value is refused;
/// a person is never mailed more than the limit of confirmations and never within ten minutes of the last one; nothing is sent to an address that
/// opted out and an old link cannot bring it back; a wrong signature confirms nobody. On EF InMemory, the real services over the real keyed index.
/// </summary>
public class MarketingConfirmationProofTests
{
    private const string Secret = "a-long-random-secret-of-the-signed-links";
    private static readonly CancellationToken Ct = CancellationToken.None;

    [Fact]
    public void MarketingConfirmation_Link_CarriesNoAddressAndRejectsTampering_Test()
    {
        var clock = CrmTestWorld.Clock();
        var links = NewLinks(clock);
        var contactId = Guid.NewGuid();

        var link = links.Create(contactId);

        var values = QueryHelpers.ParseQuery(link.SignedQuery);
        Assert.Equal(["contactId", "expiresAt", "signature"], values.Keys.OrderBy(key => key, StringComparer.Ordinal));
        Assert.DoesNotContain("@", link.SignedQuery, StringComparison.Ordinal);
        Assert.Equal(contactId.ToString("D"), values["contactId"].ToString());
        var expiresAt = values["expiresAt"].ToString();
        var signature = values["signature"].ToString();
        Assert.Equal("2026-11-09T08:00:00Z", expiresAt);
        Assert.Matches("^[0-9a-f]{64}$", signature);

        var page = EmailTestHelpers.Links().MarketingConfirm(link.SignedQuery);
        Assert.StartsWith("https://casazen-app.test/marketing/confirm#contactId=", page, StringComparison.Ordinal);
        Assert.DoesNotContain("?", page, StringComparison.Ordinal);

        Assert.Equal(MarketingConfirmationCheck.Valid, links.Verify(contactId, expiresAt, signature));
        Assert.Equal(MarketingConfirmationCheck.Valid, links.Verify(contactId, expiresAt, signature.ToUpperInvariant()));

        Assert.Equal(MarketingConfirmationCheck.InvalidSignature, links.Verify(Guid.NewGuid(), expiresAt, signature));
        Assert.Equal(MarketingConfirmationCheck.InvalidSignature, links.Verify(contactId, "2026-12-31T08:00:00Z", signature));
        Assert.Equal(
            MarketingConfirmationCheck.InvalidSignature,
            links.Verify(contactId, expiresAt, signature[..^1] + (signature[^1] == '0' ? '1' : '0')));
        Assert.Equal(MarketingConfirmationCheck.InvalidSignature, links.Verify(contactId, expiresAt, string.Empty));
        Assert.Equal(MarketingConfirmationCheck.InvalidTimestamp, links.Verify(contactId, "tomorrow", signature));

        var unconfigured = NewLinks(CrmTestWorld.Clock(), secret: null);
        Assert.Throws<EmailConfigurationException>(() => unconfigured.Create(contactId));
        Assert.Equal(MarketingConfirmationCheck.NotConfigured, unconfigured.Verify(contactId, expiresAt, signature));

        clock.Advance(TimeSpan.FromHours(72) + TimeSpan.FromSeconds(1));
        Assert.Equal(MarketingConfirmationCheck.Expired, links.Verify(contactId, expiresAt, signature));
    }

    [Fact]
    public async Task MarketingConfirmation_SendLimit_StopsAtMax_Test()
    {
        using var world = new Harness();
        var orgId = Guid.NewGuid();
        var contact = await world.ConsentAsync(orgId, "ospite@example.com");
        Assert.Equal(GuestContactConfirmation.Unconfirmed, contact.Confirmation);

        Assert.Equal(MarketingConfirmationSendOutcome.Queued, await world.Service.SendConfirmationAsync(orgId, contact.Id, Ct));

        world.Clock.Advance(TimeSpan.FromMinutes(9));
        Assert.Equal(MarketingConfirmationSendOutcome.TooSoon, await world.Service.SendConfirmationAsync(orgId, contact.Id, Ct));
        Assert.Single(world.Queue.Snapshot());

        world.Clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(MarketingConfirmationSendOutcome.Queued, await world.Service.SendConfirmationAsync(orgId, contact.Id, Ct));
        world.Clock.Advance(TimeSpan.FromMinutes(11));
        Assert.Equal(MarketingConfirmationSendOutcome.Queued, await world.Service.SendConfirmationAsync(orgId, contact.Id, Ct));

        world.Clock.Advance(TimeSpan.FromDays(5));
        Assert.Equal(MarketingConfirmationSendOutcome.LimitReached, await world.Service.SendConfirmationAsync(orgId, contact.Id, Ct));

        Assert.Equal(3, world.Queue.Snapshot().Count);
        var stored = await world.Db.GuestContacts.AsNoTracking().SingleAsync(c => c.Id == contact.Id, Ct);
        Assert.Equal((3, GuestContactConfirmation.Pending), (stored.ConfirmationSentCount, stored.Confirmation));

        var another = await world.ConsentAsync(orgId, "altro@example.com");
        world.Queue.Refuse = true;
        Assert.Equal(MarketingConfirmationSendOutcome.Unavailable, await world.Service.SendConfirmationAsync(orgId, another.Id, Ct));
        var untouched = await world.Db.GuestContacts.AsNoTracking().SingleAsync(c => c.Id == another.Id, Ct);
        Assert.Equal((0, GuestContactConfirmation.Unconfirmed), (untouched.ConfirmationSentCount, untouched.Confirmation));
    }

    [Fact]
    public async Task MarketingConfirmation_SuppressedContact_GetsNone_Test()
    {
        using var world = new Harness();
        var orgId = Guid.NewGuid();

        await world.Suppression.AddToSuppressionListAsync(orgId, "uscito@example.com", "unsubscribe", Ct);
        var late = await world.ConsentAsync(orgId, "uscito@example.com");
        Assert.True(late.IsSuppressed);
        Assert.Equal(MarketingConfirmationSendOutcome.Suppressed, await world.Service.SendConfirmationAsync(orgId, late.Id, Ct));

        var consented = await world.ConsentAsync(orgId, "ospite@example.com");
        var link = world.Links.Create(consented.Id);
        await world.Contacts.WithdrawAsync(orgId, consented.Id, "unsubscribe", GuestConsentSource.GuestPage, cancellationToken: Ct);
        Assert.Equal(MarketingConfirmationSendOutcome.Suppressed, await world.Service.SendConfirmationAsync(orgId, consented.Id, Ct));
        Assert.Empty(world.Queue.Snapshot());

        var values = QueryHelpers.ParseQuery(link.SignedQuery);
        var outcome = await world.Service.ConfirmAsync(consented.Id, values["expiresAt"].ToString(), values["signature"].ToString(), Ct);
        Assert.Equal(MarketingConfirmationOutcome.ContactSuppressed, outcome);
        var stored = await world.Db.GuestContacts.AsNoTracking().SingleAsync(c => c.Id == consented.Id, Ct);
        Assert.True(stored.IsSuppressed);
        Assert.NotEqual(GuestContactConfirmation.Confirmed, stored.Confirmation);
        Assert.False(CrmContactRules.CanReceiveMarketing(stored));
    }

    [Theory]
    [InlineData(CrmContactRules.SuppressionSourceBounce)]
    [InlineData(CrmContactRules.SuppressionSourceComplaint)]
    [InlineData(CrmContactRules.SuppressionSourceProvider)]
    public async Task MarketingConfirmation_ContactSuppressedByADeliveryFailure_IsUndeliverableNotAnOptOut_Test(string source)
    {
        using var world = new Harness();
        var orgId = Guid.NewGuid();
        var consented = await world.ConsentAsync(orgId, "ospite@example.com");
        var link = world.Links.Create(consented.Id);
        await world.Suppression.AddToSuppressionListAsync(orgId, "ospite@example.com", source, Ct);

        var values = QueryHelpers.ParseQuery(link.SignedQuery);
        var outcome = await world.Service.ConfirmAsync(consented.Id, values["expiresAt"].ToString(), values["signature"].ToString(), Ct);

        Assert.Equal(MarketingConfirmationOutcome.ContactUndeliverable, outcome);
        var stored = await world.Db.GuestContacts.AsNoTracking().SingleAsync(c => c.Id == consented.Id, Ct);
        Assert.True(stored.IsSuppressed);
        Assert.NotEqual(GuestContactConfirmation.Confirmed, stored.Confirmation);
    }

    [Fact]
    public async Task MarketingConfirmation_Confirm_NeedsTheSignatureAndIsIdempotent_Test()
    {
        using var world = new Harness();
        var orgId = Guid.NewGuid();
        var guest = CrmTestWorld.AddGuest(world.Db, orgId, "Mario", "Rossi", "mario@example.com");
        await world.Db.SaveChangesAsync(Ct);
        var contact = (await world.Contacts.RecordConsentAsync(
            new CrmConsentInput(
                orgId, GuestContactChannel.Email, "Mario.Offerte@Example.com", GuestContactOrigin.CheckIn, "consent-v1", GuestConsentSource.GuestPortal, GuestId: guest.Id),
            Ct))!;
        world.Db.MarketingConsentRecords.Add(new MarketingConsentRecord
        {
            OrgId = orgId,
            BookingId = Guid.NewGuid(),
            GuestId = guest.Id,
            MarketingEmail = "mario.offerte@example.com",
            ConsentEmail = true,
            EmailConfirmed = false,
            ConsentTextVersion = "consent-v1",
        });
        await world.Db.SaveChangesAsync(Ct);
        Assert.False(CrmContactRules.CanReceiveMarketing(contact));

        Assert.Equal(MarketingConfirmationSendOutcome.Queued, await world.Service.SendConfirmationAsync(orgId, contact.Id, Ct));
        var values = QueryHelpers.ParseQuery(world.Links.Create(contact.Id).SignedQuery);
        var expiresAt = values["expiresAt"].ToString();
        var signature = values["signature"].ToString();

        var forged = await world.Service.ConfirmAsync(contact.Id, expiresAt, world.Links.Create(Guid.NewGuid()).SignedQuery.Split("signature=")[1], Ct);
        Assert.Equal(MarketingConfirmationOutcome.InvalidSignature, forged);
        Assert.NotEqual(GuestContactConfirmation.Confirmed, (await world.Db.GuestContacts.AsNoTracking().SingleAsync(c => c.Id == contact.Id, Ct)).Confirmation);

        Assert.Equal(MarketingConfirmationOutcome.Confirmed, await world.Service.ConfirmAsync(contact.Id, expiresAt, signature, Ct));
        Assert.Equal(MarketingConfirmationOutcome.AlreadyConfirmed, await world.Service.ConfirmAsync(contact.Id, expiresAt, signature, Ct));

        world.Db.ChangeTracker.Clear();
        var stored = await world.Db.GuestContacts.AsNoTracking().SingleAsync(c => c.Id == contact.Id, Ct);
        Assert.Equal(GuestContactConfirmation.Confirmed, stored.Confirmation);
        Assert.NotNull(stored.ConfirmedAt);
        Assert.True(CrmContactRules.CanReceiveMarketing(stored));
        Assert.True((await world.Db.MarketingConsentRecords.AsNoTracking().SingleAsync(Ct)).EmailConfirmed);

        var ghost = Guid.NewGuid();
        var ghostValues = QueryHelpers.ParseQuery(world.Links.Create(ghost).SignedQuery);
        Assert.Equal(
            MarketingConfirmationOutcome.ContactNotFound,
            await world.Service.ConfirmAsync(ghost, ghostValues["expiresAt"].ToString(), ghostValues["signature"].ToString(), Ct));
    }

    [Fact]
    public async Task MarketingConfirmation_Email_IsInTheContactLanguageAndEncodesTheOrgName_Test()
    {
        using var world = new Harness();
        var org = new OrgEntity
        {
            Name = "Org Test",
            Slug = $"org-{Guid.NewGuid():N}",
            DisplayName = "<script>alert(1)</script> Villa",
            ContactEmail = "org@example.com",
            PlanTier = PlanTier.Starter,
            IsActive = true,
        };
        world.Db.Orgs.Add(org);
        await world.Db.SaveChangesAsync(Ct);

        var english = await world.ConsentAsync(org.Id, "guest.en@example.com", language: "en");
        var italian = await world.ConsentAsync(org.Id, "ospite.it@example.com");
        Assert.Equal(MarketingConfirmationSendOutcome.Queued, await world.Service.SendConfirmationAsync(org.Id, english.Id, Ct));
        Assert.Equal(MarketingConfirmationSendOutcome.Queued, await world.Service.SendConfirmationAsync(org.Id, italian.Id, Ct));

        var sent = world.Queue.Snapshot();
        var toEnglish = Assert.Single(sent, mail => mail.To == "guest.en@example.com");
        var toItalian = Assert.Single(sent, mail => mail.To == "ospite.it@example.com");
        Assert.All(sent, mail => Assert.Equal("marketing-confirmation", mail.Template));
        Assert.StartsWith("Confirm your subscription", toEnglish.Content.Subject, StringComparison.Ordinal);
        Assert.Contains("<html lang=\"en\">", toEnglish.Content.HtmlBody, StringComparison.Ordinal);
        Assert.StartsWith("Conferma l'iscrizione", toItalian.Content.Subject, StringComparison.Ordinal);
        Assert.Contains("<html lang=\"it\">", toItalian.Content.HtmlBody, StringComparison.Ordinal);
        foreach (var mail in sent)
        {
            Assert.DoesNotContain("<script>", mail.Content.HtmlBody, StringComparison.Ordinal);
            Assert.Contains("&lt;script&gt;", mail.Content.HtmlBody, StringComparison.Ordinal);
            Assert.DoesNotContain("@example.com", mail.Content.HtmlBody, StringComparison.Ordinal);
            Assert.Contains("/marketing/confirm#contactId=", mail.Content.HtmlBody, StringComparison.Ordinal);
            Assert.DoesNotContain("{0}", mail.Content.HtmlBody, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// Abuse rule: anybody holding the printed code of a welcome page can post the form again with the same address, so a request from the form
    /// never takes the last send: the host (or the person on the guest page) can still ask once more. The ten minutes between two sends hold for
    /// every trigger.
    /// </summary>
    [Fact]
    public async Task MarketingConfirmation_PublicForm_NeverTakesTheLastSend_Test()
    {
        using var world = new Harness();
        var orgId = Guid.NewGuid();
        var contact = await world.ConsentAsync(orgId, "ospite@example.com");

        Assert.Equal(MarketingConfirmationSendOutcome.Queued, await world.Service.SendConfirmationAsync(orgId, contact.Id, MarketingConfirmationTrigger.PublicForm, Ct));
        world.Clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(MarketingConfirmationSendOutcome.TooSoon, await world.Service.SendConfirmationAsync(orgId, contact.Id, MarketingConfirmationTrigger.PublicForm, Ct));
        world.Clock.Advance(TimeSpan.FromMinutes(6));
        Assert.Equal(MarketingConfirmationSendOutcome.Queued, await world.Service.SendConfirmationAsync(orgId, contact.Id, MarketingConfirmationTrigger.PublicForm, Ct));
        world.Clock.Advance(TimeSpan.FromMinutes(11));
        Assert.Equal(MarketingConfirmationSendOutcome.LimitReached, await world.Service.SendConfirmationAsync(orgId, contact.Id, MarketingConfirmationTrigger.PublicForm, Ct));

        Assert.Equal(MarketingConfirmationSendOutcome.Queued, await world.Service.SendConfirmationAsync(orgId, contact.Id, MarketingConfirmationTrigger.Host, Ct));
        world.Clock.Advance(TimeSpan.FromMinutes(11));
        Assert.Equal(MarketingConfirmationSendOutcome.LimitReached, await world.Service.SendConfirmationAsync(orgId, contact.Id, MarketingConfirmationTrigger.Host, Ct));
        Assert.Equal(3, world.Queue.Snapshot().Count);
    }

    /// <summary>
    /// Transparency rule: the request says «you asked to receive our news», which is false for a person the host put in its list (a line of an
    /// imported file, a past guest of a direct booking). When the host asks for such a person the message says so instead, in the person's
    /// language; when the person asked (the welcome page, the guest page) the message is the request, even for an imported address.
    /// </summary>
    [Fact]
    public async Task MarketingConfirmation_HostAskingForAPersonWhoNeverAsked_SendsTheInvitation_Test()
    {
        using var world = new Harness();
        var org = await world.OrgAsync("Villa Test");
        var imported = await world.ImportedAsync(org.Id, "importato@example.com", GuestContactLegalBasis.SoftOptIn, "it");
        var importedEn = await world.ImportedAsync(org.Id, "imported.en@example.com", GuestContactLegalBasis.Consent, "en");
        var askedOnTheForm = await world.ImportedAsync(org.Id, "dal-modulo@example.com", GuestContactLegalBasis.Consent, "it");
        var consented = await world.ConsentAsync(org.Id, "consenso@example.com");

        Assert.Equal(MarketingConfirmationSendOutcome.Queued, await world.Service.SendConfirmationAsync(org.Id, imported.Id, MarketingConfirmationTrigger.Host, Ct));
        Assert.Equal(MarketingConfirmationSendOutcome.Queued, await world.Service.SendConfirmationAsync(org.Id, importedEn.Id, MarketingConfirmationTrigger.Import, Ct));
        Assert.Equal(MarketingConfirmationSendOutcome.Queued, await world.Service.SendConfirmationAsync(org.Id, askedOnTheForm.Id, MarketingConfirmationTrigger.PublicForm, Ct));
        Assert.Equal(MarketingConfirmationSendOutcome.Queued, await world.Service.SendConfirmationAsync(org.Id, consented.Id, MarketingConfirmationTrigger.Host, Ct));

        var sent = world.Queue.Snapshot();
        Assert.All(sent, mail => Assert.Equal("marketing-confirmation", mail.Template));
        var invitation = Assert.Single(sent, mail => mail.To == "importato@example.com").Content;
        Assert.Equal("Vuoi ricevere le offerte di Villa Test?", invitation.Subject);
        Assert.Contains("ti ha inserito nella sua lista", invitation.HtmlBody, StringComparison.Ordinal);
        var invitationEn = Assert.Single(sent, mail => mail.To == "imported.en@example.com").Content;
        Assert.Equal("Would you like the offers of Villa Test?", invitationEn.Subject);
        Assert.Contains("added you to its list", invitationEn.HtmlBody, StringComparison.Ordinal);
        foreach (var request in new[] { "dal-modulo@example.com", "consenso@example.com" })
        {
            var content = Assert.Single(sent, mail => mail.To == request).Content;
            Assert.StartsWith("Conferma l'iscrizione", content.Subject, StringComparison.Ordinal);
            Assert.DoesNotContain("ti ha inserito nella sua lista", content.HtmlBody, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// Abuse rule: the confirmation of a whole imported list writes to people who never asked, so it asks each address once. A send of the list
    /// that runs again (a retried job) finds the address already asked and sends nothing; the host can still ask that one person again.
    /// </summary>
    [Fact]
    public async Task MarketingConfirmation_ImportTrigger_AsksEachAddressOnce_Test()
    {
        using var world = new Harness();
        var org = await world.OrgAsync("Villa Test");
        var imported = await world.ImportedAsync(org.Id, "importato@example.com", GuestContactLegalBasis.SoftOptIn, "it");

        Assert.Equal(MarketingConfirmationSendOutcome.Queued, await world.Service.SendConfirmationAsync(org.Id, imported.Id, MarketingConfirmationTrigger.Import, Ct));
        world.Clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(MarketingConfirmationSendOutcome.LimitReached, await world.Service.SendConfirmationAsync(org.Id, imported.Id, MarketingConfirmationTrigger.Import, Ct));
        Assert.Single(world.Queue.Snapshot());

        Assert.Equal(MarketingConfirmationSendOutcome.Queued, await world.Service.SendConfirmationAsync(org.Id, imported.Id, MarketingConfirmationTrigger.Host, Ct));
        var stored = await world.Db.GuestContacts.AsNoTracking().SingleAsync(c => c.Id == imported.Id, Ct);
        Assert.Equal((2, GuestContactConfirmation.Pending), (stored.ConfirmationSentCount, stored.Confirmation));
    }

    private static MarketingConfirmationLinks NewLinks(TimeProvider clock, string? secret = Secret) =>
        new(Configuration(secret), Options.Create(new CrmOptions()), clock);

    private static IConfiguration Configuration(string? secret) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(secret is null ? new Dictionary<string, string?>() : new Dictionary<string, string?> { ["SIGNED_LINK_SECRET"] = secret })
            .Build();

    private sealed class Harness : IDisposable
    {
        public Harness()
        {
            Db = CrmTestWorld.Open(CrmTestWorld.NewStore());
            Clock = CrmTestWorld.Clock();
            Contacts = CrmTestWorld.Contacts(Db, Clock);
            Suppression = new SuppressionService(Db, CrmTestIndex.Create(), NullLogger<SuppressionService>.Instance);
            Queue = new RecordingEmailQueue();
            Links = NewLinks(Clock);
            Service = new MarketingConfirmationService(
                Db,
                Links,
                EmailTestHelpers.Links(),
                Queue,
                Contacts,
                Options.Create(new CrmOptions()),
                Clock,
                NullLogger<MarketingConfirmationService>.Instance);
        }

        public AppDbContext Db { get; }

        public FakeTimeProvider Clock { get; }

        public CrmContactService Contacts { get; }

        public SuppressionService Suppression { get; }

        public RecordingEmailQueue Queue { get; }

        public MarketingConfirmationLinks Links { get; }

        public MarketingConfirmationService Service { get; }

        public async Task<GuestContact> ConsentAsync(Guid orgId, string address, string? language = null) =>
            (await Contacts.RecordConsentAsync(
                new CrmConsentInput(
                    orgId,
                    GuestContactChannel.Email,
                    address,
                    GuestContactOrigin.GuestPage,
                    "consent-v1",
                    GuestConsentSource.GuestPage,
                    IpAddress: "203.0.113.5",
                    Language: language),
                Ct))!;

        public async Task<OrgEntity> OrgAsync(string displayName)
        {
            var org = new OrgEntity
            {
                Name = "Org Test",
                Slug = $"org-{Guid.NewGuid():N}",
                DisplayName = displayName,
                ContactEmail = "org@example.com",
                PlanTier = PlanTier.Starter,
                IsActive = true,
            };
            Db.Orgs.Add(org);
            await Db.SaveChangesAsync(Ct);
            return org;
        }

        public async Task<GuestContact> ImportedAsync(Guid orgId, string address, GuestContactLegalBasis basis, string language)
        {
            var contact = new GuestContact
            {
                OrgId = orgId,
                Channel = GuestContactChannel.Email,
                Value = address,
                ValueHash = Guid.NewGuid().ToString("N"),
                Language = language,
                Origin = GuestContactOrigin.Imported,
                LegalBasis = basis,
                ConsentSource = GuestConsentSource.HistoricalImport,
                BasisVersion = "import-v1",
                BasisRecordedAt = CrmTestWorld.Day(-1),
                CreatedAt = CrmTestWorld.Day(-1),
                UpdatedAt = CrmTestWorld.Day(-1),
            };
            Db.GuestContacts.Add(contact);
            await Db.SaveChangesAsync(Ct);
            return contact;
        }

        public void Dispose() => Db.Dispose();
    }
}
