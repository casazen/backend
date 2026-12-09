using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Options;
using Casazen.Core.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Casazen.Tests.Unit.Services;

/// <summary>
/// E07/F01/US02/T02 (NF-89, CRM-02): the proofs of the rules of who may be written to. A forward address of an online travel agency is never
/// marketable whatever consent is recorded on it; a later booking cannot lower a consent and nothing re-enables a suppressed contact; an old yes/no
/// consent is not enough to write to someone. On EF InMemory, the real service over the real keyed index and the real suppression list.
/// </summary>
public class CrmContactProofTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    /// <summary>
    /// Privacy rule: a forward address is never reachable for marketing, whatever consent is recorded on it. The address arrives with an OTA
    /// booking, then from a portal of Octorate with no value of its own (<c>OtherChannel</c>, an OTA like the others), then, on a relay domain of
    /// the list, with a direct one; the guest ticks the marketing box on it and confirms it; the contact stays an OTA forward on service only, the
    /// consent is in the privacy history, and the rule says no even to a contact forged with a confirmed consent.
    /// </summary>
    [Fact]
    public async Task CrmContact_OtaForwardAddress_NeverMarketable_Test()
    {
        await using var db = CrmTestWorld.Open(CrmTestWorld.NewStore());
        var clock = CrmTestWorld.Clock();
        var options = new CrmOptions { OtaForwardDomains = ["relay.example.org"] };
        var contacts = CrmTestWorld.Contacts(db, clock, options);
        var orgId = Guid.NewGuid();
        var guest = CrmTestWorld.AddGuest(db, orgId, "Giulia", "Bianchi", "giulia@example.com");
        await db.SaveChangesAsync(Ct);

        var viaChannel = await contacts.UpsertContactAsync(
            new CrmContactInput(orgId, GuestContactChannel.Email, "Reservation-77@guest.example.com", GuestContactOrigin.Manual, GuestId: guest.Id, BookedVia: BookingSource.Airbnb),
            Ct);
        Assert.NotNull(viaChannel);
        Assert.Equal(GuestContactOrigin.OtaForward, viaChannel.Origin);
        Assert.Equal(GuestContactLegalBasis.ServiceOnly, viaChannel.LegalBasis);

        var consented = await contacts.RecordConsentAsync(
            new CrmConsentInput(orgId, GuestContactChannel.Email, "reservation-77@guest.example.com", GuestContactOrigin.CheckIn, "consent-v1", GuestConsentSource.GuestPortal, GuestId: guest.Id),
            Ct);
        Assert.NotNull(consented);
        Assert.Equal(viaChannel.Id, consented.Id);
        var confirmed = await contacts.MarkConfirmedAsync(orgId, consented.Id, Ct);
        Assert.NotNull(confirmed);
        Assert.Equal(GuestContactConfirmation.Confirmed, confirmed.Confirmation);

        db.ChangeTracker.Clear();
        var stored = await db.GuestContacts.AsNoTracking().SingleAsync(c => c.Id == viaChannel.Id, Ct);
        Assert.Equal(GuestContactOrigin.OtaForward, stored.Origin);
        Assert.Equal(GuestContactLegalBasis.ServiceOnly, stored.LegalBasis);
        Assert.False(CrmReachability.StayTied.CanReceiveMarketing(stored));
        Assert.Equal(CrmContactRules.ReasonOtaForward, CrmReachability.StayTied.ReachabilityReason(stored));
        Assert.True(CrmContactRules.CanReceiveService(stored));
        Assert.Single(await db.GuestConsentRecords.AsNoTracking().Where(r => r.Purpose == GuestConsentPurpose.Marketing && r.Action == GuestConsentAction.Granted).ToListAsync(Ct));

        var viaPortal = await contacts.UpsertContactAsync(
            new CrmContactInput(orgId, GuestContactChannel.Email, "portal-31@guest.example.com", GuestContactOrigin.Manual, GuestId: guest.Id, BookedVia: BookingSource.OtherChannel),
            Ct);
        Assert.NotNull(viaPortal);
        Assert.Equal(GuestContactOrigin.OtaForward, viaPortal.Origin);
        Assert.Equal(GuestContactLegalBasis.ServiceOnly, viaPortal.LegalBasis);
        Assert.False(CrmReachability.StayTied.CanReceiveMarketing(viaPortal));
        Assert.Equal(CrmContactRules.ReasonOtaForward, CrmReachability.StayTied.ReachabilityReason(viaPortal));

        var onRelay = await contacts.UpsertContactAsync(
            new CrmContactInput(orgId, GuestContactChannel.Email, "abc123@relay.example.org", GuestContactOrigin.DirectBooking, GuestId: guest.Id, BookedVia: BookingSource.Direct, PurchaseConfirmed: true),
            Ct);
        Assert.NotNull(onRelay);
        Assert.Equal(GuestContactOrigin.OtaForward, onRelay.Origin);
        Assert.False(CrmReachability.StayTied.CanReceiveMarketing(onRelay));

        var forged = new GuestContact
        {
            Channel = GuestContactChannel.Email,
            Origin = GuestContactOrigin.OtaForward,
            LegalBasis = GuestContactLegalBasis.Consent,
            Confirmation = GuestContactConfirmation.Confirmed,
        };
        Assert.False(CrmReachability.StayTied.CanReceiveMarketing(forged));
    }

    [Fact]
    public async Task CrmContact_WeakerBasisNeverOverwritesStronger_SuppressionSticky_Test()
    {
        await using var db = CrmTestWorld.Open(CrmTestWorld.NewStore());
        var clock = CrmTestWorld.Clock();
        var contacts = CrmTestWorld.Contacts(db, clock);
        var orgId = Guid.NewGuid();
        var guest = CrmTestWorld.AddGuest(db, orgId, "Mario", "Rossi", "ospite@example.com");
        await db.SaveChangesAsync(Ct);

        var consent = await contacts.RecordConsentAsync(
            new CrmConsentInput(orgId, GuestContactChannel.Email, "ospite@example.com", GuestContactOrigin.CheckIn, "consent-v1", GuestConsentSource.GuestPortal, GuestId: guest.Id, IpAddress: "203.0.113.5"),
            Ct);
        Assert.NotNull(consent);
        await contacts.MarkConfirmedAsync(orgId, consent.Id, Ct);
        Assert.True(CrmReachability.StayTied.CanReceiveMarketing(consent));

        var later = await contacts.UpsertContactAsync(
            new CrmContactInput(orgId, GuestContactChannel.Email, "OSPITE@example.com", GuestContactOrigin.DirectBooking, GuestId: guest.Id, BookedVia: BookingSource.Direct, PurchaseConfirmed: true),
            Ct);
        Assert.NotNull(later);
        Assert.Equal(consent.Id, later.Id);
        Assert.Equal(GuestContactLegalBasis.Consent, later.LegalBasis);
        Assert.Equal(GuestContactConfirmation.Confirmed, later.Confirmation);
        Assert.Equal("consent-v1", later.BasisVersion);
        Assert.Single(await db.GuestContacts.AsNoTracking().ToListAsync(Ct));

        var withdrawn = await contacts.WithdrawAsync(orgId, consent.Id, "unsubscribe", GuestConsentSource.GuestPortal, cancellationToken: Ct);
        Assert.NotNull(withdrawn);
        Assert.True(withdrawn.IsSuppressed);
        Assert.Equal("unsubscribe", withdrawn.SuppressedSource);
        Assert.Equal(GuestContactLegalBasis.ServiceOnly, withdrawn.LegalBasis);
        Assert.False(CrmReachability.StayTied.CanReceiveMarketing(withdrawn));
        Assert.Equal(CrmContactRules.ReasonSuppressed, CrmReachability.StayTied.ReachabilityReason(withdrawn));
        Assert.True(CrmContactRules.CanReceiveService(withdrawn));
        Assert.Single(await db.SuppressionListEntries.AsNoTracking().Where(e => e.OrgId == orgId).ToListAsync(Ct));
        var history = await db.GuestConsentRecords.AsNoTracking().Where(r => r.Action == GuestConsentAction.Withdrawn).ToListAsync(Ct);
        Assert.Equal("consent-v1", Assert.Single(history).Version);

        await contacts.RecordConsentAsync(
            new CrmConsentInput(orgId, GuestContactChannel.Email, "ospite@example.com", GuestContactOrigin.CheckIn, "consent-v2", GuestConsentSource.GuestPortal, GuestId: guest.Id),
            Ct);
        await contacts.UpsertContactAsync(
            new CrmContactInput(orgId, GuestContactChannel.Email, "ospite@example.com", GuestContactOrigin.DirectBooking, GuestId: guest.Id, BookedVia: BookingSource.Direct, PurchaseConfirmed: true),
            Ct);
        await contacts.MarkConfirmedAsync(orgId, consent.Id, Ct);
        await contacts.WithdrawAsync(orgId, consent.Id, "unsubscribe", GuestConsentSource.GuestPortal, cancellationToken: Ct);

        db.ChangeTracker.Clear();
        var stored = await db.GuestContacts.AsNoTracking().SingleAsync(c => c.Id == consent.Id, Ct);
        Assert.True(stored.IsSuppressed);
        Assert.False(CrmReachability.StayTied.CanReceiveMarketing(stored));
        Assert.Equal(CrmContactRules.ReasonSuppressed, CrmReachability.StayTied.ReachabilityReason(stored));
        Assert.Single(await db.GuestConsentRecords.AsNoTracking().Where(r => r.Action == GuestConsentAction.Withdrawn).ToListAsync(Ct));
        Assert.Single(await db.SuppressionListEntries.AsNoTracking().Where(e => e.OrgId == orgId).ToListAsync(Ct));
    }

    /// <summary>
    /// The old consents become contacts on the rule of today: the yes/no flag of the guest, with no record of where it was given, waits for the
    /// confirmation; a consent the check-in recorded per channel was given for the stay and reaches the campaigns with no confirmation; a
    /// confirmed one stays confirmed. A second sync changes nothing.
    /// </summary>
    [Fact]
    public async Task CrmContact_LegacyConsent_OnlyTheFlagWithNoSourceWaitsForTheConfirmation_Test()
    {
        var store = CrmTestWorld.NewStore();
        var orgId = Guid.NewGuid();
        var propertyId = Guid.NewGuid();
        Guid legacy;
        Guid unconfirmed;
        Guid confirmed;
        await using (var seed = CrmTestWorld.Open(store))
        {
            var flagOnly = CrmTestWorld.AddGuest(seed, orgId, "Anna", "Verdi", "anna.verdi@example.com");
            flagOnly.MarketingConsent = true;
            flagOnly.MarketingConsentDate = CrmTestWorld.Day(-40);
            CrmTestWorld.AddBooking(seed, flagOnly, propertyId, BookingStatus.CheckedOut, BookingSource.Direct, -40, 2, 200m);
            var notConfirmed = CrmTestWorld.AddGuest(seed, orgId, "Luca", "Neri", "luca.neri@example.com");
            var notConfirmedStay = CrmTestWorld.AddBooking(seed, notConfirmed, propertyId, BookingStatus.CheckedOut, BookingSource.Direct, -30, 2, 220m);
            var sure = CrmTestWorld.AddGuest(seed, orgId, "Carla", "Bruni", "carla.bruni@example.com");
            var sureStay = CrmTestWorld.AddBooking(seed, sure, propertyId, BookingStatus.CheckedOut, BookingSource.Direct, -20, 2, 240m);
            seed.MarketingConsentRecords.Add(ConsentOf(notConfirmedStay, notConfirmed, confirmed: false));
            seed.MarketingConsentRecords.Add(ConsentOf(sureStay, sure, confirmed: true));
            await seed.SaveChangesAsync(Ct);
            legacy = flagOnly.Id;
            unconfirmed = notConfirmed.Id;
            confirmed = sure.Id;
        }

        await using var db = CrmTestWorld.Open(store);
        var clock = CrmTestWorld.Clock();
        var matching = CrmTestWorld.Matching(db, clock);
        var contacts = CrmTestWorld.Contacts(db, clock);
        foreach (var guestId in new[] { legacy, unconfirmed, confirmed })
        {
            var guest = await db.Guests.SingleAsync(g => g.Id == guestId, Ct);
            await matching.FindOrCreateProfileAsync(guest, Ct);
            await contacts.SyncFromGuestAsync(guestId, Ct);
        }

        async Task<GuestContact> EmailOf(string address)
        {
            db.ChangeTracker.Clear();
            var hash = CrmTestIndex.Create().Hash(address);
            return await db.GuestContacts.AsNoTracking().SingleAsync(c => c.Channel == GuestContactChannel.Email && c.ValueHash == hash, Ct);
        }

        var oldFlag = await EmailOf("anna.verdi@example.com");
        Assert.Equal(GuestContactLegalBasis.Consent, oldFlag.LegalBasis);
        Assert.Equal(GuestContactConfirmation.Unconfirmed, oldFlag.Confirmation);
        Assert.False(CrmReachability.StayTied.CanReceiveMarketing(oldFlag));
        Assert.Equal(CrmContactRules.ReasonNotConfirmed, CrmReachability.StayTied.ReachabilityReason(oldFlag));

        var perChannel = await EmailOf("luca.neri@example.com");
        Assert.Equal(GuestContactLegalBasis.Consent, perChannel.LegalBasis);
        Assert.Equal(GuestContactConfirmation.Unconfirmed, perChannel.Confirmation);
        Assert.Equal(GuestConsentSource.GuestPortal, perChannel.ConsentSource);
        Assert.True(CrmReachability.StayTied.CanReceiveMarketing(perChannel));
        Assert.False(CrmReachability.StayTied.CanRequestConfirmation(perChannel));

        var doubleOptIn = await EmailOf("carla.bruni@example.com");
        Assert.Equal(GuestContactLegalBasis.Consent, doubleOptIn.LegalBasis);
        Assert.Equal(GuestContactConfirmation.Confirmed, doubleOptIn.Confirmation);
        Assert.True(CrmReachability.StayTied.CanReceiveMarketing(doubleOptIn));
        Assert.Null(CrmReachability.StayTied.ReachabilityReason(doubleOptIn));

        var before = await db.GuestContacts.AsNoTracking().OrderBy(c => c.Id).Select(c => new { c.Id, c.LegalBasis, c.Confirmation, c.ConfirmedAt, c.BasisVersion, c.BasisRecordedAt, c.UpdatedAt }).ToListAsync(Ct);
        clock.Advance(TimeSpan.FromDays(1));
        foreach (var guestId in new[] { legacy, unconfirmed, confirmed })
            await contacts.SyncFromGuestAsync(guestId, Ct);

        db.ChangeTracker.Clear();
        var after = await db.GuestContacts.AsNoTracking().OrderBy(c => c.Id).Select(c => new { c.Id, c.LegalBasis, c.Confirmation, c.ConfirmedAt, c.BasisVersion, c.BasisRecordedAt, c.UpdatedAt }).ToListAsync(Ct);
        Assert.Equal(before, after);
    }

    [Fact]
    public async Task CrmContact_ConsentHistory_NamesTheChannelOfEachConsent_Test()
    {
        await using var db = CrmTestWorld.Open(CrmTestWorld.NewStore());
        var contacts = CrmTestWorld.Contacts(db, CrmTestWorld.Clock());
        var orgId = Guid.NewGuid();
        var guest = CrmTestWorld.AddGuest(db, orgId, "Anna", "Verdi", "anna@example.com");
        await db.SaveChangesAsync(Ct);

        await contacts.RecordConsentAsync(
            new CrmConsentInput(orgId, GuestContactChannel.Email, "anna@example.com", GuestContactOrigin.CheckIn, "consent-v1", GuestConsentSource.GuestPortal, GuestId: guest.Id),
            Ct);
        await contacts.RecordConsentAsync(
            new CrmConsentInput(orgId, GuestContactChannel.WhatsApp, "+393331112222", GuestContactOrigin.CheckIn, "consent-v1", GuestConsentSource.GuestPortal, GuestId: guest.Id),
            Ct);

        var notes = await db.GuestConsentRecords.AsNoTracking()
            .Where(r => r.Purpose == GuestConsentPurpose.Marketing && r.Action == GuestConsentAction.Granted)
            .Select(r => r.Note ?? string.Empty)
            .ToListAsync(Ct);
        Assert.Equal(new[] { GuestConsentChannelNote.Email, GuestConsentChannelNote.WhatsApp }, notes.Order().ToArray());
    }

    [Fact]
    public async Task CrmContact_ConfirmedConsent_KeepsItsEvidenceAgainstALaterUnconfirmedOne_Test()
    {
        await using var db = CrmTestWorld.Open(CrmTestWorld.NewStore());
        var clock = CrmTestWorld.Clock();
        var contacts = CrmTestWorld.Contacts(db, clock);
        var orgId = Guid.NewGuid();

        var confirmedFirst = await contacts.RecordConsentAsync(
            new CrmConsentInput(orgId, GuestContactChannel.Email, "ospite@example.com", GuestContactOrigin.CheckIn, "consent-v1", GuestConsentSource.GuestPortal, IpAddress: "203.0.113.5"),
            Ct);
        Assert.NotNull(confirmedFirst);
        var confirmed = await contacts.MarkConfirmedAsync(orgId, confirmedFirst.Id, Ct);
        Assert.NotNull(confirmed);
        var recordedAt = confirmed.BasisRecordedAt;
        var waiting = await contacts.RecordConsentAsync(
            new CrmConsentInput(orgId, GuestContactChannel.Email, "in-attesa@example.com", GuestContactOrigin.CheckIn, "consent-v1", GuestConsentSource.GuestPortal, IpAddress: "203.0.113.5"),
            Ct);
        Assert.NotNull(waiting);

        clock.Advance(TimeSpan.FromDays(3));
        foreach (var address in new[] { "ospite@example.com", "in-attesa@example.com" })
        {
            await contacts.RecordConsentAsync(
                new CrmConsentInput(orgId, GuestContactChannel.Email, address, GuestContactOrigin.WelcomePage, "consent-v2", GuestConsentSource.WelcomePage, IpAddress: "198.51.100.7"),
                Ct);
        }

        db.ChangeTracker.Clear();
        var kept = await db.GuestContacts.AsNoTracking().SingleAsync(c => c.Id == confirmedFirst.Id, Ct);
        Assert.Equal(
            ("consent-v1", GuestConsentSource.GuestPortal, "203.0.113.5", GuestContactConfirmation.Confirmed),
            (kept.BasisVersion, kept.ConsentSource, kept.ConsentIpAddress, kept.Confirmation));
        Assert.Equal(recordedAt, kept.BasisRecordedAt);
        Assert.True(CrmReachability.StayTied.CanReceiveMarketing(kept));

        var replaced = await db.GuestContacts.AsNoTracking().SingleAsync(c => c.Id == waiting.Id, Ct);
        Assert.Equal(
            ("consent-v2", GuestConsentSource.WelcomePage, "198.51.100.7", GuestContactConfirmation.Unconfirmed),
            (replaced.BasisVersion, replaced.ConsentSource, replaced.ConsentIpAddress, replaced.Confirmation));
    }

    /// <summary>
    /// Permission rule: every guest that gave an address and every house it was left at are kept with the contact, once each, whoever wrote it
    /// first and however often it is written again. A caller limited to some houses sees the address only through them: one source too few
    /// hides it from a collaborator who should see it, one too many shows it to a collaborator of another house.
    /// </summary>
    [Fact]
    public async Task CrmContact_Sources_RecordEveryGiverAndHouseOnce_Test()
    {
        await using var db = CrmTestWorld.Open(CrmTestWorld.NewStore());
        var contacts = CrmTestWorld.Contacts(db, CrmTestWorld.Clock());
        var orgId = Guid.NewGuid();
        var houseId = Guid.NewGuid();
        var mario = CrmTestWorld.AddGuest(db, orgId, "Mario", "Rossi", "famiglia.rossi@example.com");
        var lucia = CrmTestWorld.AddGuest(db, orgId, "Lucia", "Rossi", "famiglia.rossi@example.com");
        await db.SaveChangesAsync(Ct);

        var byMario = new CrmContactInput(orgId, GuestContactChannel.Email, "famiglia.rossi@example.com", GuestContactOrigin.DirectBooking, GuestId: mario.Id);
        var first = await contacts.UpsertContactAsync(byMario, Ct);
        var again = await contacts.UpsertContactAsync(byMario, Ct);
        var byLucia = await contacts.UpsertContactAsync(
            new CrmContactInput(orgId, GuestContactChannel.Email, "Famiglia.Rossi@example.com", GuestContactOrigin.CheckIn, GuestId: lucia.Id),
            Ct);
        var welcome = new CrmConsentInput(
            orgId, GuestContactChannel.Email, "famiglia.rossi@example.com", GuestContactOrigin.WelcomePage, "welcome-v1", GuestConsentSource.WelcomePage, PropertyId: houseId, Anonymous: true);
        var atHouse = await contacts.RecordConsentAsync(welcome, Ct);
        await contacts.RecordConsentAsync(welcome, Ct);

        Assert.NotNull(first);
        Assert.All(new[] { again, byLucia, atHouse }, contact => Assert.Equal(first.Id, contact?.Id));
        db.ChangeTracker.Clear();
        var stored = await db.GuestContacts.AsNoTracking().SingleAsync(Ct);
        Assert.Equal(mario.Id, stored.GuestId);
        var sources = await db.GuestContactSources.AsNoTracking().Where(source => source.GuestContactId == first.Id).ToListAsync(Ct);
        Assert.Equal(3, sources.Count);
        Assert.All(sources, source => Assert.Equal(orgId, source.OrgId));
        Assert.True(sources.Where(source => source.GuestId != null).Select(source => source.GuestId!.Value).ToHashSet().SetEquals([mario.Id, lucia.Id]));
        Assert.Equal(houseId, Assert.Single(sources, source => source.PropertyId != null).PropertyId);
        Assert.All(sources, source => Assert.True(source.GuestId is null ^ source.PropertyId is null));
    }

    /// <summary>
    /// Privacy rule: a consent typed on the welcome page of a house is anonymous, anyone holding the printed code can type any address, so it
    /// proves nothing about who owns it. It is recorded on an address with no basis or with the service messages only, to be confirmed by e-mail
    /// as every consent; it never replaces a soft opt-in, a consent, a confirmation or the evidence they rest on, nor the language of the person.
    /// The house of the form becomes a source only of the addresses it made or whose consent it recorded, never of one the host holds already.
    /// A consent given where the guest is known (the guest page, the check-in) still upgrades the same addresses.
    /// </summary>
    [Fact]
    public async Task CrmContact_AnonymousConsent_NeverReplacesABasisWorthMore_Test()
    {
        await using var db = CrmTestWorld.Open(CrmTestWorld.NewStore());
        var clock = CrmTestWorld.Clock();
        var contacts = CrmTestWorld.Contacts(db, clock);
        var orgId = Guid.NewGuid();
        var houseId = Guid.NewGuid();
        var customer = CrmTestWorld.AddGuest(db, orgId, "Carlo", "Diretti", "cliente@example.com");
        var stayer = CrmTestWorld.AddGuest(db, orgId, "Sara", "Servizi", "servizio@example.com");
        await db.SaveChangesAsync(Ct);

        var softOptIn = await contacts.UpsertContactAsync(
            new CrmContactInput(
                orgId, GuestContactChannel.Email, "cliente@example.com", GuestContactOrigin.DirectBooking, GuestId: customer.Id, Language: "it",
                BookedVia: BookingSource.Direct, Notice: new CrmBasisEvidence("notice-v1", CrmTestWorld.Day(-30)), PurchaseConfirmed: true),
            Ct);
        var consent = await contacts.RecordConsentAsync(
            new CrmConsentInput(orgId, GuestContactChannel.Email, "confermato@example.com", GuestContactOrigin.CheckIn, "consent-v1", GuestConsentSource.GuestPortal, IpAddress: "203.0.113.5"),
            Ct);
        Assert.NotNull(consent);
        await contacts.MarkConfirmedAsync(orgId, consent.Id, Ct);
        var serviceOnly = await contacts.UpsertContactAsync(
            new CrmContactInput(orgId, GuestContactChannel.Email, "servizio@example.com", GuestContactOrigin.Manual, GuestId: stayer.Id),
            Ct);
        Assert.Equal(GuestContactLegalBasis.SoftOptIn, softOptIn?.LegalBasis);
        Assert.Equal(GuestContactLegalBasis.ServiceOnly, serviceOnly?.LegalBasis);

        clock.Advance(TimeSpan.FromDays(3));
        foreach (var address in new[] { "cliente@example.com", "confermato@example.com", "servizio@example.com", "nuovo@example.com" })
        {
            await contacts.RecordConsentAsync(
                new CrmConsentInput(
                    orgId, GuestContactChannel.Email, address, GuestContactOrigin.WelcomePage, "welcome-v9", GuestConsentSource.WelcomePage, IpAddress: "198.51.100.7",
                    Language: "en", PropertyId: houseId, Anonymous: true),
                Ct);
        }

        db.ChangeTracker.Clear();
        var all = await db.GuestContacts.AsNoTracking().ToListAsync(Ct);
        var direct = all.Single(c => c.Id == softOptIn!.Id);
        Assert.Equal(
            (GuestContactLegalBasis.SoftOptIn, "notice-v1", GuestContactConfirmation.Unconfirmed, "it"),
            (direct.LegalBasis, direct.BasisVersion, direct.Confirmation, direct.Language));
        var confirmed = all.Single(c => c.Id == consent.Id);
        Assert.Equal(
            (GuestContactLegalBasis.Consent, "consent-v1", GuestConsentSource.GuestPortal, "203.0.113.5", GuestContactConfirmation.Confirmed),
            (confirmed.LegalBasis, confirmed.BasisVersion, confirmed.ConsentSource, confirmed.ConsentIpAddress, confirmed.Confirmation));
        Assert.True(CrmReachability.StayTied.CanReceiveMarketing(confirmed));
        foreach (var upgraded in new[] { all.Single(c => c.Id == serviceOnly!.Id), all.Single(c => c.Value == "nuovo@example.com") })
        {
            Assert.Equal(
                (GuestContactLegalBasis.Consent, "welcome-v9", GuestConsentSource.WelcomePage, GuestContactConfirmation.Unconfirmed),
                (upgraded.LegalBasis, upgraded.BasisVersion, upgraded.ConsentSource, upgraded.Confirmation));
            Assert.False(CrmReachability.StayTied.CanReceiveMarketing(upgraded));
            Assert.True(CrmReachability.StayTied.CanRequestConfirmation(upgraded));
        }

        var atHouse = await db.GuestContactSources.AsNoTracking().Where(source => source.PropertyId == houseId).Select(source => source.GuestContactId).ToListAsync(Ct);
        Assert.True(atHouse.ToHashSet().SetEquals([serviceOnly!.Id, all.Single(c => c.Value == "nuovo@example.com").Id]));

        var known = await contacts.RecordConsentAsync(
            new CrmConsentInput(
                orgId, GuestContactChannel.Email, "cliente@example.com", GuestContactOrigin.GuestPage, "consent-v2", GuestConsentSource.GuestPortal, GuestId: customer.Id),
            Ct);
        Assert.Equal(
            (GuestContactLegalBasis.Consent, "consent-v2"),
            (known?.LegalBasis, known?.BasisVersion));
    }

    private static MarketingConsentRecord ConsentOf(Booking booking, Guest guest, bool confirmed) => new()
    {
        OrgId = booking.OrgId,
        BookingId = booking.Id,
        GuestId = guest.Id,
        MarketingEmail = guest.Email,
        ConsentEmail = true,
        ConsentWhatsApp = false,
        EmailConfirmed = confirmed,
        ConsentTimestamp = booking.CreatedAt,
        ConsentTextVersion = "consent-v1",
    };
}
