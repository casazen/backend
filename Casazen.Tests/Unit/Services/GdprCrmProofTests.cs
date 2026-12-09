using System.Reflection;
using System.Text.Json;
using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Models;
using Casazen.Core.Options;
using Casazen.Core.Repositories;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Casazen.Tests.Unit.Logging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Services;

/// <summary>
/// E07/F06/US02/T01 (NF-95, NF-20, art. 15, 17 and 20 GDPR): the rights of the guest cover what the CRM holds. The export has the per-channel
/// consents, the profile, the contacts and the messages and nothing of anybody else; the erasure deletes the person and keeps the opt-out as a row
/// with no personal data; a profile of several guests survives the erasure of one; the end of the marketing consent leaves the contacts reachable
/// for the stay and not suppressed. On EF InMemory, the real services over the real keyed index.
/// </summary>
public class GdprCrmProofTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly ICrmContactIndex Index = CrmTestIndex.Create();
    private static readonly DateTime ConsentAt = new(2026, 10, 1, 9, 30, 0, DateTimeKind.Utc);
    private static readonly DateTime OptOutAt = new(2026, 10, 15, 18, 0, 0, DateTimeKind.Utc);

    /// <summary>
    /// Proof test (privacy rule, art. 15 and 20): the export of a guest is complete. It holds the per-channel marketing consent (channels, address,
    /// confirmation, version, time, IP), the CRM profile with its aggregates, tags, language and country, the contacts with origin, confirmation,
    /// basis, version and suppression, and the messages exchanged with the host; and nothing of the keyed hashes, of the proposals of merge or of
    /// another guest.
    /// </summary>
    [Fact]
    public async Task GdprExport_IncludesCrmProfileContactsConsentsAndMessages_Test()
    {
        var store = CrmTestWorld.NewStore();
        var orgId = Guid.NewGuid();
        var world = await SeedMarioAndAnnaAsync(store, orgId);

        GuestDataExport export;
        await using (var db = CrmTestWorld.Open(store))
            export = await Service(db).ExportGuestDataAsync(orgId, world.MarioId, new HostScope(orgId), true, "auth0|host", Ct);

        var channel = Assert.Single(export.MarketingChannels);
        Assert.Equal(world.MarioBookingId, channel.BookingId);
        Assert.True(channel.ConsentEmail);
        Assert.True(channel.ConsentWhatsApp);
        Assert.True(channel.EmailConfirmed);
        Assert.Equal("mario.marketing@example.it", channel.MarketingEmail);
        Assert.Equal("marketing-v2", channel.ConsentTextVersion);
        Assert.Equal(ConsentAt, channel.ConsentTimestamp);
        Assert.Equal("203.0.113.7", channel.IpAddress);

        var profile = export.CrmProfile;
        Assert.NotNull(profile);
        Assert.Equal(world.MarioProfileId, profile.Id);
        Assert.Equal("it", profile.Language);
        Assert.Equal("Italia", profile.Country);
        Assert.Equal(new[] { "vip", "famiglia" }, profile.Tags);
        Assert.False(profile.SharedWithOtherGuests);
        Assert.Equal<int?>(2, profile.TotalStays);
        Assert.Equal<decimal?>(450m, profile.TotalSpend);

        Assert.Equal(4, export.Contacts.Count);
        Assert.Single(export.Contacts, c => c.Value == "lead@example.com");
        var email = Assert.Single(export.Contacts, c => c.Value == "mario.rossi@example.com");
        Assert.Equal("mario.rossi@example.com", email.Value);
        Assert.Equal("Mario Rossi", email.DisplayName);
        Assert.Equal(GuestContactOrigin.CheckIn, email.Origin);
        Assert.Equal(GuestContactConfirmation.Confirmed, email.Confirmation);
        Assert.Equal(GuestContactLegalBasis.Consent, email.LegalBasis);
        Assert.Equal("marketing-v2", email.BasisVersion);
        Assert.Equal(ConsentAt, email.BasisRecordedAt);
        Assert.Equal(GuestConsentSource.GuestPortal, email.ConsentSource);
        var optedOut = Assert.Single(export.Contacts, c => c.IsSuppressed);
        Assert.Equal("mario.old@example.com", optedOut.Value);
        Assert.Equal(OptOutAt, optedOut.SuppressedAt);
        Assert.Equal("unsubscribe", optedOut.SuppressedSource);
        var phone = Assert.Single(export.Contacts, c => c.Channel == GuestContactChannel.Phone);
        Assert.Equal("+393331234567", phone.Value);
        Assert.Equal(GuestContactLegalBasis.ServiceOnly, phone.LegalBasis);
        Assert.DoesNotContain(export.Contacts, c => c.Value.Contains("anna", StringComparison.OrdinalIgnoreCase));

        Assert.Equal(2, export.Messages.Count);
        Assert.Equal(
            new[] { GuestMessageSender.Guest, GuestMessageSender.Host },
            export.Messages.Select(m => m.Sender).ToArray());
        Assert.All(export.Messages, m => Assert.Equal(world.MarioBookingId, m.BookingId));
        Assert.Equal("Arriveremo verso le 18.", export.Messages[0].Text);
        Assert.Equal("Perfetto, vi aspettiamo.", export.Messages[1].Text);

        var json = JsonSerializer.Serialize(export);
        Assert.DoesNotContain(world.PhoneKeyHash, json, StringComparison.Ordinal);
        Assert.DoesNotContain(world.NameBirthKeyHash, json, StringComparison.Ordinal);
        Assert.DoesNotContain(world.CompositeKeyHash, json, StringComparison.Ordinal);
        Assert.DoesNotContain("anna.neri", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Siamo in due.", json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GdprExport_ProfileSharedWithOtherGuests_LeavesOutTheirAggregatesAndContacts_KeepsTheCategories_Test()
    {
        var store = CrmTestWorld.NewStore();
        var orgId = Guid.NewGuid();
        var world = await SeedSharedProfileAsync(store, orgId);
        await using (var seed = CrmTestWorld.Open(store))
        {
            var shared = await seed.GuestCrmProfiles.SingleAsync(p => p.Id == world.ProfileId, Ct);
            shared.MarketingCategoryOverridesJson = JsonSerializer.Serialize(new MarketingCategoryChoices { Interests = ["music"], TripType = ["couple"] });
            await seed.SaveChangesAsync(Ct);
        }

        GuestDataExport export;
        await using (var db = CrmTestWorld.Open(store))
            export = await Service(db).ExportGuestDataAsync(orgId, world.FirstGuestId, new HostScope(orgId), true, "auth0|host", Ct);

        var profile = export.CrmProfile;
        Assert.NotNull(profile);
        Assert.True(profile.SharedWithOtherGuests);
        Assert.Null(profile.TotalStays);
        Assert.Null(profile.TotalSpend);
        Assert.Null(profile.FirstStayAt);
        Assert.Null(profile.LastStayAt);
        Assert.Equal(["music"], profile.Categories?.Interests);
        Assert.Equal(["couple"], profile.Categories?.TripType);

        Assert.Equal(2, export.Contacts.Count);
        Assert.Contains(export.Contacts, c => c.Value == "mario.rossi@example.com");
        Assert.Contains(export.Contacts, c => c.Value == "mario.old@example.com");
        Assert.DoesNotContain(export.Contacts, c => c.Value is "luisa.verdi@example.com" or "lead@example.com");
    }

    /// <summary>
    /// Proof test (permission and scope rule): the messages of an export follow the rules of the message screens of the host. A guest with a stay at
    /// two properties: the owner's export holds both conversations; the export of a collaborator «Solo alcuni», who was given the first property
    /// only, holds the conversation of that stay and nothing of the other; a caller without <c>booking.read</c> gets none, and the rest of the
    /// export is the same. A scope of another org is refused, never widened.
    /// </summary>
    [Fact]
    public async Task GdprExport_Messages_OnlyOfThePropertiesTheCallerReaches_AndOnlyWithBookingRead_Test()
    {
        const string collaborator = "auth0|collaboratore";
        var store = CrmTestWorld.NewStore();
        var orgId = Guid.NewGuid();
        Guid guestId, grantedBookingId;
        await using (var seed = CrmTestWorld.Open(store))
        {
            var granted = NewProperty(orgId);
            var hidden = NewProperty(orgId);
            seed.Properties.AddRange(granted, hidden);
            seed.PropertyMemberAccesses.Add(new PropertyMemberAccess { OrgId = orgId, UserId = collaborator, PropertyId = granted.Id });
            var mario = CrmTestWorld.AddGuest(seed, orgId, "Mario", "Rossi", "mario.rossi@example.com");
            var atGranted = CrmTestWorld.AddBooking(seed, mario, granted.Id, BookingStatus.CheckedOut, BookingSource.Direct, -20, 3, 300m);
            var atHidden = CrmTestWorld.AddBooking(seed, mario, hidden.Id, BookingStatus.CheckedOut, BookingSource.Direct, -60, 3, 300m);
            AddConversation(seed, orgId, granted.Id, atGranted.Id, "Arriveremo verso le 18.", "Perfetto, vi aspettiamo.");
            AddConversation(seed, orgId, hidden.Id, atHidden.Id, "Ci sono le zanzare?", "Abbiamo le zanzariere.");
            await seed.SaveChangesAsync(Ct);
            guestId = mario.Id;
            grantedBookingId = atGranted.Id;
        }

        GuestDataExport wholeOrg, limited, withoutBookingRead;
        await using (var db = CrmTestWorld.Open(store))
            wholeOrg = await Service(db).ExportGuestDataAsync(orgId, guestId, new HostScope(orgId), true, "auth0|titolare", Ct);
        await using (var db = CrmTestWorld.Open(store))
            limited = await Service(db).ExportGuestDataAsync(orgId, guestId, new HostScope(orgId, GrantedToUserId: collaborator), true, collaborator, Ct);
        await using (var db = CrmTestWorld.Open(store))
            withoutBookingRead = await Service(db).ExportGuestDataAsync(orgId, guestId, new HostScope(orgId), false, "auth0|contabile", Ct);

        Assert.Equal(4, wholeOrg.Messages.Count);

        Assert.Equal(2, limited.Messages.Count);
        Assert.All(limited.Messages, m => Assert.Equal(grantedBookingId, m.BookingId));
        Assert.DoesNotContain(limited.Messages, m => m.Text.Contains("zanzar", StringComparison.OrdinalIgnoreCase));

        Assert.Empty(withoutBookingRead.Messages);
        Assert.Equal(wholeOrg.Bookings.Count, withoutBookingRead.Bookings.Count);
        Assert.Equal(wholeOrg.Contacts.Count, withoutBookingRead.Contacts.Count);

        await using var other = CrmTestWorld.Open(store);
        await Assert.ThrowsAsync<ArgumentException>(
            () => Service(other).ExportGuestDataAsync(orgId, guestId, new HostScope(Guid.NewGuid()), true, "auth0|altro", Ct));
    }

    [Fact]
    public async Task GdprErasure_RemovesContactsButKeepsTheOptOut_Test()
    {
        var store = CrmTestWorld.NewStore();
        var orgId = Guid.NewGuid();
        var world = await SeedMarioAndAnnaAsync(store, orgId);
        var serviceLog = new CapturingLogger<GdprService>();
        var eraserLog = new CapturingLogger<GuestDataEraser>();

        await using (var db = CrmTestWorld.Open(store))
            await Service(db, serviceLog, eraserLog).EraseGuestDataAsync(orgId, world.MarioId, "Richiesta dell'ospite", "auth0|host", Ct);

        await using var verify = CrmTestWorld.Open(store);

        var contacts = await verify.GuestContacts.AsNoTracking().Where(c => c.OrgId == orgId).ToListAsync(Ct);
        Assert.Equal(3, contacts.Count);
        Assert.Equal(2, contacts.Count(c => c.GuestId == world.AnnaId));
        var marker = Assert.Single(contacts, c => c.GuestId != world.AnnaId);
        Assert.Equal(Index.Hash("mario.old@example.com"), marker.ValueHash);
        Assert.Equal(GuestContactChannel.Email, marker.Channel);
        Assert.True(marker.IsSuppressed);
        Assert.Equal(OptOutAt, marker.SuppressedAt);
        Assert.Equal("unsubscribe", marker.SuppressedSource);
        Assert.Equal(string.Empty, marker.Value);
        Assert.Null(marker.DisplayName);
        Assert.Null(marker.ConsentIpAddress);
        Assert.Null(marker.GuestId);
        Assert.Null(marker.GuestCrmProfileId);
        Assert.Equal(string.Empty, marker.Language);
        Assert.Equal(GuestContactLegalBasis.None, marker.LegalBasis);
        Assert.Equal(string.Empty, marker.BasisVersion);
        Assert.Null(marker.BasisRecordedAt);
        Assert.Null(marker.ConsentSource);
        Assert.DoesNotContain(contacts, c => c.Value.Contains("mario", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(contacts, c => c.Value.Contains("lead", StringComparison.OrdinalIgnoreCase));

        var suppression = new SuppressionService(verify, Index, NullLogger<SuppressionService>.Instance);
        Assert.True(await suppression.IsSuppressedAsync(orgId, "mario.old@example.com", Ct));
        Assert.True(await verify.GuestContacts.AnyAsync(c => c.OrgId == orgId && c.ValueHash == Index.Hash("mario.old@example.com") && c.IsSuppressed, Ct));

        var profiles = await verify.GuestCrmProfiles.AsNoTracking().Where(p => p.OrgId == orgId).ToListAsync(Ct);
        Assert.DoesNotContain(profiles, p => p.Id == world.MarioProfileId);
        Assert.Contains(profiles, p => p.Id == world.AnnaProfileId);
        var proposals = await verify.GuestMergeCandidates.AsNoTracking().Where(m => m.OrgId == orgId).ToListAsync(Ct);
        var left = Assert.Single(proposals);
        Assert.Equal(world.UnrelatedProposalId, left.Id);

        var mario = await verify.Guests.AsNoTracking().SingleAsync(g => g.Id == world.MarioId, Ct);
        Assert.Null(mario.GuestCrmProfileId);
        Assert.True(mario.IsDeleted);
        Assert.Equal(1, await verify.GuestPrivacyAuditEntries.CountAsync(a => a.GuestId == world.MarioId && a.Action == GuestPrivacyAuditAction.Erased, Ct));

        var anna = await verify.Guests.AsNoTracking().SingleAsync(g => g.Id == world.AnnaId, Ct);
        Assert.Equal(world.AnnaProfileId, anna.GuestCrmProfileId);
        Assert.False(anna.IsDeleted);

        await using (var again = CrmTestWorld.Open(store))
            await Service(again).EraseGuestDataAsync(orgId, world.MarioId, "Richiesta dell'ospite", "auth0|host", Ct);
        await using var last = CrmTestWorld.Open(store);
        Assert.Equal(1, await last.GuestPrivacyAuditEntries.CountAsync(a => a.GuestId == world.MarioId, Ct));
        Assert.Equal(3, await last.GuestContacts.CountAsync(c => c.OrgId == orgId, Ct));

        var output = serviceLog.AllOutput + Environment.NewLine + eraserLog.AllOutput;
        Assert.Contains(world.MarioId.ToString(), output, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("example", output, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Mario", output, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Index.Hash("mario.old@example.com"), output, StringComparison.Ordinal);
        Assert.DoesNotContain(world.PhoneKeyHash, output, StringComparison.Ordinal);
    }

    /// <summary>
    /// Proof test (data rule): the erasure of one guest never deletes the data of another. A profile that other guests are linked to is kept
    /// when one of them is erased: only the guest's link and contacts go (the contact that carries a suppression stays as a bare marker, off the
    /// profile), and the profile loses its keyed hashes, its tags and its country, which may be the erased guest's. The other guest, its contact,
    /// the contact of the profile nobody is named for and the proposal of merge that involves the profile are as they were.
    /// </summary>
    [Fact]
    public async Task GdprErasure_ProfileOfOtherGuests_Survives_Test()
    {
        var store = CrmTestWorld.NewStore();
        var orgId = Guid.NewGuid();
        var world = await SeedSharedProfileAsync(store, orgId);

        await using (var db = CrmTestWorld.Open(store))
            await Service(db).EraseGuestDataAsync(orgId, world.FirstGuestId, "Richiesta dell'ospite", "auth0|host", Ct);

        await using var verify = CrmTestWorld.Open(store);

        var profile = await verify.GuestCrmProfiles.AsNoTracking().SingleAsync(p => p.Id == world.ProfileId, Ct);
        Assert.Null(profile.PhoneKeyHash);
        Assert.Null(profile.NameBirthKeyHash);
        Assert.Equal(string.Empty, profile.CompositeKeyHash);
        Assert.Equal("[]", profile.TagsJson);
        Assert.Equal(string.Empty, profile.Country);
        Assert.Null(profile.PrimaryGuestId);
        var second = await verify.Guests.AsNoTracking().SingleAsync(g => g.Id == world.SecondGuestId, Ct);
        Assert.Equal(world.ProfileId, second.GuestCrmProfileId);
        var first = await verify.Guests.AsNoTracking().SingleAsync(g => g.Id == world.FirstGuestId, Ct);
        Assert.Null(first.GuestCrmProfileId);

        var contacts = await verify.GuestContacts.AsNoTracking().Where(c => c.OrgId == orgId).ToListAsync(Ct);
        Assert.Equal(3, contacts.Count);
        Assert.DoesNotContain(contacts, c => c.Value == "mario.rossi@example.com");
        var marker = Assert.Single(contacts, c => c.ValueHash == Index.Hash("mario.old@example.com"));
        Assert.Equal(string.Empty, marker.Value);
        Assert.True(marker.IsSuppressed);
        Assert.Null(marker.GuestId);
        Assert.Null(marker.GuestCrmProfileId);
        var kept = Assert.Single(contacts, c => c.GuestId == world.SecondGuestId);
        Assert.Equal("luisa.verdi@example.com", kept.Value);
        Assert.Equal(world.ProfileId, kept.GuestCrmProfileId);
        Assert.Equal(GuestContactLegalBasis.Consent, kept.LegalBasis);
        var lead = Assert.Single(contacts, c => c.Value == "lead@example.com");
        Assert.Equal(world.ProfileId, lead.GuestCrmProfileId);

        Assert.Equal(1, await verify.GuestMergeCandidates.CountAsync(m => m.OrgId == orgId && (m.ProfileAId == world.ProfileId || m.ProfileBId == world.ProfileId), Ct));
    }

    /// <summary>
    /// Erasing one guest of a profile shared with another: the totals count the stays of the guest that is left only, and what was inferred or
    /// imported about the person (interests, trip type, imported stays, linked properties) goes, like the tags.
    /// </summary>
    [Fact]
    public async Task GdprErasure_SharedProfile_TotalsCountOnlyTheOtherGuest_CategoriesAndImportedHistoryCleared_Test()
    {
        var store = CrmTestWorld.NewStore();
        var orgId = Guid.NewGuid();
        var world = await SeedSharedProfileAsync(store, orgId);
        Guid propertyId;
        await using (var seed = CrmTestWorld.Open(store))
        {
            var property = NewProperty(orgId);
            seed.Properties.Add(property);
            propertyId = property.Id;
            var first = await seed.Guests.SingleAsync(g => g.Id == world.FirstGuestId, Ct);
            var second = await seed.Guests.SingleAsync(g => g.Id == world.SecondGuestId, Ct);
            CrmTestWorld.AddBooking(seed, first, property.Id, BookingStatus.CheckedOut, BookingSource.Direct, -90, 3, 300m);
            CrmTestWorld.AddBooking(seed, second, property.Id, BookingStatus.CheckedOut, BookingSource.Direct, -20, 2, 150m);
            var profile = await seed.GuestCrmProfiles.SingleAsync(p => p.Id == world.ProfileId, Ct);
            profile.TotalStays = 3;
            profile.TotalSpend = 450m;
            profile.ImportedStays = 1;
            profile.ImportedFirstStayAt = CrmTestWorld.Day(-700);
            profile.LinkedPropertyIdsJson = JsonSerializer.Serialize(new[] { Guid.NewGuid() });
            profile.MarketingCategoryOverridesJson = JsonSerializer.Serialize(new MarketingCategoryChoices { Interests = ["music"], TripType = ["couple"] });
            await seed.SaveChangesAsync(Ct);
        }

        await using (var db = CrmTestWorld.Open(store))
            await Service(db).EraseGuestDataAsync(orgId, world.FirstGuestId, "Richiesta dell'ospite", "auth0|host", Ct);

        await using var verify = CrmTestWorld.Open(store);
        var left = await verify.GuestCrmProfiles.AsNoTracking().SingleAsync(p => p.Id == world.ProfileId, Ct);
        Assert.Equal(1, left.TotalStays);
        Assert.Equal(150m, left.TotalSpend);
        Assert.Equal(CrmTestWorld.Day(-20), left.FirstStayAt);
        Assert.Equal(CrmTestWorld.Day(-20), left.LastStayAt);
        Assert.Equal([propertyId], CrmProfileAggregates.ParseIds(left.PropertyIdsJson));
        Assert.Equal("{}", left.MarketingCategoryOverridesJson);
        Assert.Equal(0, left.ImportedStays);
        Assert.Null(left.ImportedFirstStayAt);
        Assert.Equal("[]", left.LinkedPropertyIdsJson);
    }

    [Fact]
    public async Task GdprExport_GuestAloneInItsProfile_HoldsTheInterestsAndTripType_Test()
    {
        var store = CrmTestWorld.NewStore();
        var orgId = Guid.NewGuid();
        var world = await SeedMarioAndAnnaAsync(store, orgId);
        await using (var seed = CrmTestWorld.Open(store))
        {
            var profile = await seed.GuestCrmProfiles.SingleAsync(p => p.Id == world.MarioProfileId, Ct);
            profile.MarketingCategoryOverridesJson = JsonSerializer.Serialize(new MarketingCategoryChoices
            {
                Interests = ["music"],
                DismissedInterests = ["nightlife"],
                SuggestedInterests = ["cinema"],
                TripType = ["couple"],
            });
            await seed.SaveChangesAsync(Ct);
        }

        await using var db = CrmTestWorld.Open(store);
        var export = await Service(db).ExportGuestDataAsync(orgId, world.MarioId, new HostScope(orgId), true, "auth0|host", Ct);

        var categories = export.CrmProfile?.Categories;
        Assert.NotNull(categories);
        Assert.Equal(["music"], categories.Interests);
        Assert.Equal(["nightlife"], categories.DismissedInterests);
        Assert.Equal(["cinema"], categories.SuggestedInterests);
        Assert.Equal(["couple"], categories.TripType);
    }

    /// <summary>
    /// Guard for the columns added to the CRM profile: the erasure of a guest clears every column of a profile it shares with others and of a
    /// merged profile, unless the column is on the list of what is kept on purpose, with the reason. A new column that holds data about the person
    /// fails here until the eraser clears it or the list says why it stays.
    /// </summary>
    [Fact]
    public void GdprErasure_EveryProfileColumn_IsClearedOrKeptOnPurpose_Test()
    {
        var now = new DateTime(2026, 12, 5, 9, 0, 0, DateTimeKind.Utc);
        var keptOnShared = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [nameof(GuestCrmProfile.Id)] = "the profile of the guests who stay",
            [nameof(GuestCrmProfile.OrgId)] = "tenant",
            [nameof(GuestCrmProfile.CreatedAt)] = "not about the person",
            [nameof(GuestCrmProfile.MergedIntoProfileId)] = "a living profile points nowhere",
            [nameof(GuestCrmProfile.Language)] = "the language of the guests who stay",
            [nameof(GuestCrmProfile.MarketingConsentEmail)] = "the consent of the guests who stay, per contact",
            [nameof(GuestCrmProfile.MarketingConsentWhatsApp)] = "the consent of the guests who stay, per contact",
            [nameof(GuestCrmProfile.TotalStays)] = "recomputed from the bookings of the guests who stay",
            [nameof(GuestCrmProfile.TotalSpend)] = "recomputed from the bookings of the guests who stay",
            [nameof(GuestCrmProfile.FirstStayAt)] = "recomputed from the bookings of the guests who stay",
            [nameof(GuestCrmProfile.LastStayAt)] = "recomputed from the bookings of the guests who stay",
            [nameof(GuestCrmProfile.PropertyIdsJson)] = "recomputed from the bookings of the guests who stay",
        };
        var keptOnTombstone = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [nameof(GuestCrmProfile.Id)] = "what pointed at the tombstone still finds the survivor",
            [nameof(GuestCrmProfile.OrgId)] = "tenant",
            [nameof(GuestCrmProfile.CreatedAt)] = "not about the person",
            [nameof(GuestCrmProfile.MergedIntoProfileId)] = "the pointer to the survivor",
        };

        var shared = Filled(out var sharedBefore);
        GuestDataEraser.ClearSharedProfile(shared, shared.PrimaryGuestId!.Value, now);
        var tombstone = Filled(out var tombstoneBefore);
        GuestDataEraser.ClearTombstone(tombstone, now);

        Assert.Empty(Unchanged(shared, sharedBefore).Except(keptOnShared.Keys));
        Assert.Empty(Unchanged(tombstone, tombstoneBefore).Except(keptOnTombstone.Keys));

        static IEnumerable<PropertyInfo> Columns() => typeof(GuestCrmProfile).GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.CanWrite && p.Name is not nameof(GuestCrmProfile.Org) and not nameof(GuestCrmProfile.Guests));

        static GuestCrmProfile Filled(out Dictionary<string, object?> before)
        {
            var profile = new GuestCrmProfile();
            foreach (var column in Columns())
                column.SetValue(profile, Sentinel(Nullable.GetUnderlyingType(column.PropertyType) ?? column.PropertyType, column.Name));
            before = Columns().ToDictionary(column => column.Name, column => column.GetValue(profile), StringComparer.Ordinal);
            return profile;
        }

        static object Sentinel(Type type, string name) =>
            type == typeof(string) ? $"[\"{name}\"]"
            : type == typeof(Guid) ? Guid.NewGuid()
            : type == typeof(int) ? 7
            : type == typeof(decimal) ? 7m
            : type == typeof(bool) ? true
            : type == typeof(DateTime) ? new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc)
            : throw new InvalidOperationException($"Column {name} of type {type.Name}: give it a sentinel value.");

        static IEnumerable<string> Unchanged(GuestCrmProfile cleared, Dictionary<string, object?> before) =>
            Columns().Where(column => Equals(column.GetValue(cleared), before[column.Name])).Select(column => column.Name);
    }

    [Fact]
    public async Task GdprErasure_GuestsOfOneProfileErasedInTheSameRun_TakeTheProfileWithThem_Test()
    {
        var store = CrmTestWorld.NewStore();
        var orgId = Guid.NewGuid();
        var world = await SeedSharedProfileAsync(store, orgId);

        await using (var db = CrmTestWorld.Open(store))
        {
            var eraser = new GuestDataEraser(db, Mock.Of<IFileStorage>(), NullLogger<GuestDataEraser>.Instance);
            var first = await db.Guests.SingleAsync(g => g.Id == world.FirstGuestId, Ct);
            var second = await db.Guests.SingleAsync(g => g.Id == world.SecondGuestId, Ct);

            var afterFirst = await eraser.AnonymizeAsync(first, CrmTestWorld.Now.UtcDateTime, Ct);
            var afterSecond = await eraser.AnonymizeAsync(second, CrmTestWorld.Now.UtcDateTime, Ct);
            await db.SaveChangesAsync(Ct);

            Assert.False(afterFirst.CrmProfileRemoved);
            Assert.True(afterSecond.CrmProfileRemoved);
        }

        await using var verify = CrmTestWorld.Open(store);
        Assert.False(await verify.GuestCrmProfiles.AnyAsync(p => p.Id == world.ProfileId, Ct));
        Assert.Equal(0, await verify.GuestMergeCandidates.CountAsync(m => m.OrgId == orgId && (m.ProfileAId == world.ProfileId || m.ProfileBId == world.ProfileId), Ct));
        Assert.All(await verify.Guests.AsNoTracking().Where(g => g.OrgId == orgId).ToListAsync(Ct), g => Assert.Null(g.GuestCrmProfileId));

        var marker = Assert.Single(await verify.GuestContacts.AsNoTracking().Where(c => c.OrgId == orgId).ToListAsync(Ct));
        Assert.Equal(Index.Hash("mario.old@example.com"), marker.ValueHash);
        Assert.True(marker.IsSuppressed);
        Assert.Equal(string.Empty, marker.Value);
        Assert.Null(marker.GuestId);
        Assert.Null(marker.GuestCrmProfileId);
    }

    [Fact]
    public async Task GdprErasure_ProfileWithMergedProfiles_TakesTheTombstonesWithIt_Test()
    {
        var store = CrmTestWorld.NewStore();
        var orgId = Guid.NewGuid();
        var world = await SeedMergedProfilesAsync(store, orgId, withSecondGuest: false, firstGuestOnATombstone: false);

        await using (var db = CrmTestWorld.Open(store))
            await Service(db).EraseGuestDataAsync(orgId, world.FirstGuestId, "Richiesta dell'ospite", "auth0|host", Ct);

        await using var verify = CrmTestWorld.Open(store);
        AssertOnlyTheUnrelatedProfileIsLeft(await verify.GuestCrmProfiles.AsNoTracking().Where(p => p.OrgId == orgId).ToListAsync(Ct), world);
        Assert.Empty(await verify.GuestMergeCandidates.AsNoTracking().Where(m => m.OrgId == orgId).ToListAsync(Ct));
        Assert.Null((await verify.Guests.AsNoTracking().SingleAsync(g => g.Id == world.FirstGuestId, Ct)).GuestCrmProfileId);

        var marker = Assert.Single(await verify.GuestContacts.AsNoTracking().Where(c => c.OrgId == orgId).ToListAsync(Ct));
        Assert.Equal(Index.Hash("mario.old@example.com"), marker.ValueHash);
        Assert.True(marker.IsSuppressed);
        Assert.Equal(string.Empty, marker.Value);
        Assert.Null(marker.GuestId);
        Assert.Null(marker.GuestCrmProfileId);
    }

    /// <summary>
    /// Proof test (data and privacy rule, E07/F01/US03/T02): when the survivor stays because other guests are linked to it, what its tombstones hold
    /// cannot be told from their data, so the tombstones are emptied: tags, country, language, every keyed hash, the primary guest and the aggregates of
    /// their stays go, and only the pointer to the profile that took their place stays (the chain is intact). The survivor loses what it lost before; the
    /// other guest, its contact and the proposals are as they were, and the opt-out is a bare marker off the tombstone it was on.
    /// </summary>
    [Fact]
    public async Task GdprErasure_ProfileOfOtherGuestsWithMergedProfiles_EmptiesTheTombstonesAndKeepsThePointer_Test()
    {
        var store = CrmTestWorld.NewStore();
        var orgId = Guid.NewGuid();
        var world = await SeedMergedProfilesAsync(store, orgId, withSecondGuest: true, firstGuestOnATombstone: false);

        await using (var db = CrmTestWorld.Open(store))
            await Service(db).EraseGuestDataAsync(orgId, world.FirstGuestId, "Richiesta dell'ospite", "auth0|host", Ct);

        await using var verify = CrmTestWorld.Open(store);
        await AssertTheSurvivorStaysAndTheTombstonesAreEmptyAsync(verify, orgId, world);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GdprErasure_GuestLinkedToAMergedProfile_IsErasedThroughItsSurvivor_Test(bool otherGuestOnTheSurvivor)
    {
        var store = CrmTestWorld.NewStore();
        var orgId = Guid.NewGuid();
        var world = await SeedMergedProfilesAsync(store, orgId, withSecondGuest: otherGuestOnTheSurvivor, firstGuestOnATombstone: true);

        await using (var db = CrmTestWorld.Open(store))
            await Service(db).EraseGuestDataAsync(orgId, world.FirstGuestId, "Richiesta dell'ospite", "auth0|host", Ct);

        await using var verify = CrmTestWorld.Open(store);
        if (otherGuestOnTheSurvivor)
        {
            await AssertTheSurvivorStaysAndTheTombstonesAreEmptyAsync(verify, orgId, world);
        }
        else
        {
            AssertOnlyTheUnrelatedProfileIsLeft(await verify.GuestCrmProfiles.AsNoTracking().Where(p => p.OrgId == orgId).ToListAsync(Ct), world);
            Assert.Null((await verify.Guests.AsNoTracking().SingleAsync(g => g.Id == world.FirstGuestId, Ct)).GuestCrmProfileId);
        }
    }

    [Fact]
    public async Task GdprErasure_GuestsOfAProfileWithMergedProfilesErasedInTheSameRun_TakeAllOfItWithThem_Test()
    {
        var store = CrmTestWorld.NewStore();
        var orgId = Guid.NewGuid();
        var world = await SeedMergedProfilesAsync(store, orgId, withSecondGuest: true, firstGuestOnATombstone: false);

        await using (var db = CrmTestWorld.Open(store))
        {
            var eraser = new GuestDataEraser(db, Mock.Of<IFileStorage>(), NullLogger<GuestDataEraser>.Instance);
            var first = await db.Guests.SingleAsync(g => g.Id == world.FirstGuestId, Ct);
            var second = await db.Guests.SingleAsync(g => g.Id == world.SecondGuestId, Ct);

            var afterFirst = await eraser.AnonymizeAsync(first, CrmTestWorld.Now.UtcDateTime, Ct);
            var afterSecond = await eraser.AnonymizeAsync(second, CrmTestWorld.Now.UtcDateTime, Ct);
            await db.SaveChangesAsync(Ct);

            Assert.False(afterFirst.CrmProfileRemoved);
            Assert.True(afterSecond.CrmProfileRemoved);
        }

        await using var verify = CrmTestWorld.Open(store);
        AssertOnlyTheUnrelatedProfileIsLeft(await verify.GuestCrmProfiles.AsNoTracking().Where(p => p.OrgId == orgId).ToListAsync(Ct), world);
        Assert.Empty(await verify.GuestMergeCandidates.AsNoTracking().Where(m => m.OrgId == orgId).ToListAsync(Ct));
        Assert.All(await verify.Guests.AsNoTracking().Where(g => g.OrgId == orgId).ToListAsync(Ct), g => Assert.Null(g.GuestCrmProfileId));
        Assert.Equal(Index.Hash("mario.old@example.com"), Assert.Single(await verify.GuestContacts.AsNoTracking().Where(c => c.OrgId == orgId).ToListAsync(Ct)).ValueHash);
    }

    /// <summary>
    /// Proof test (privacy rule, art. 15 and 20, E07/F01/US03/T02): the export follows the same rule as the erasure. Of a profile that is the guest's
    /// alone the file has the profile at the end of the merges and, as <c>mergedProfiles</c>, what the profiles merged into it still hold (they go with
    /// it), and the contacts the merge left on them; of a profile other guests are linked to it has none of that: what a tombstone holds cannot be told
    /// from the others' data. Whichever profile of the chain the guest is linked to, the file speaks of the survivor.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task GdprExport_ProfileWithMergedProfiles_HoldsThemOnlyWhenTheProfileIsTheGuestsAlone_Test(bool otherGuestOnTheSurvivor, bool guestOnATombstone)
    {
        var store = CrmTestWorld.NewStore();
        var orgId = Guid.NewGuid();
        var world = await SeedMergedProfilesAsync(store, orgId, withSecondGuest: otherGuestOnTheSurvivor, firstGuestOnATombstone: guestOnATombstone);

        GuestDataExport export;
        await using (var db = CrmTestWorld.Open(store))
            export = await Service(db).ExportGuestDataAsync(orgId, world.FirstGuestId, new HostScope(orgId), true, "auth0|host", Ct);

        var profile = export.CrmProfile;
        Assert.NotNull(profile);
        Assert.Equal(world.SurvivorId, profile.Id);
        Assert.Equal(otherGuestOnTheSurvivor, profile.SharedWithOtherGuests);
        var json = JsonSerializer.Serialize(export);
        if (otherGuestOnTheSurvivor)
        {
            Assert.Empty(profile.MergedProfiles);
            foreach (var theirs in new[] { "tag-del-primo", "tag-del-secondo", "Francia", "Spagna" })
                Assert.DoesNotContain(theirs, json, StringComparison.Ordinal);

            Assert.Equal(2, export.Contacts.Count);
            Assert.DoesNotContain(export.Contacts, c => c.Value is "lead@example.com" or "lead.vecchio@example.com" or "luisa.verdi@example.com");
        }
        else
        {
            Assert.Equal(2, profile.MergedProfiles.Count);
            var first = Assert.Single(profile.MergedProfiles, m => m.Country == "Francia");
            Assert.Equal("fr", first.Language);
            Assert.Equal(new[] { "tag-del-primo" }, first.Tags);
            var second = Assert.Single(profile.MergedProfiles, m => m.Country == "Spagna");
            Assert.Equal("es", second.Language);
            Assert.Equal(new[] { "tag-del-secondo" }, second.Tags);

            Assert.Equal(4, export.Contacts.Count);
            Assert.Contains(export.Contacts, c => c.Value == "lead.vecchio@example.com");
            Assert.Contains(export.Contacts, c => c.Value == "mario.old@example.com");
        }

        Assert.DoesNotContain(Index.Hash("m.rossi@example.com|rossi|m"), json, StringComparison.Ordinal);
        Assert.DoesNotContain(Index.Hash("+393332000001"), json, StringComparison.Ordinal);
    }

    private static void AssertOnlyTheUnrelatedProfileIsLeft(List<GuestCrmProfile> profiles, MergedWorld world) =>
        Assert.Equal(world.UnrelatedProfileId, Assert.Single(profiles).Id);

    private static async Task AssertTheSurvivorStaysAndTheTombstonesAreEmptyAsync(AppDbContext verify, Guid orgId, MergedWorld world)
    {
        var profiles = await verify.GuestCrmProfiles.AsNoTracking().Where(p => p.OrgId == orgId).ToListAsync(Ct);
        Assert.Equal(4, profiles.Count);

        var survivor = Assert.Single(profiles, p => p.Id == world.SurvivorId);
        Assert.Null(survivor.MergedIntoProfileId);
        Assert.Null(survivor.PhoneKeyHash);
        Assert.Null(survivor.NameBirthKeyHash);
        Assert.Equal(string.Empty, survivor.CompositeKeyHash);
        Assert.Equal("[]", survivor.TagsJson);
        Assert.Equal(string.Empty, survivor.Country);

        foreach (var (id, pointsTo) in new[] { (world.FirstTombstoneId, world.SurvivorId), (world.SecondTombstoneId, world.FirstTombstoneId) })
        {
            var tombstone = Assert.Single(profiles, p => p.Id == id);
            Assert.Equal(pointsTo, tombstone.MergedIntoProfileId);
            Assert.Equal("[]", tombstone.TagsJson);
            Assert.Equal(string.Empty, tombstone.Country);
            Assert.Equal(string.Empty, tombstone.Language);
            Assert.Null(tombstone.PhoneKeyHash);
            Assert.Null(tombstone.NameBirthKeyHash);
            Assert.Equal(string.Empty, tombstone.CompositeKeyHash);
            Assert.Null(tombstone.PrimaryGuestId);
            Assert.Equal(0, tombstone.TotalStays);
            Assert.Equal(0m, tombstone.TotalSpend);
            Assert.Equal("[]", tombstone.PropertyIdsJson);
        }

        var unrelated = Assert.Single(profiles, p => p.Id == world.UnrelatedProfileId);
        Assert.Equal("[\"vip\",\"famiglia\"]", unrelated.TagsJson);
        Assert.NotNull(unrelated.PhoneKeyHash);

        Assert.Null((await verify.Guests.AsNoTracking().SingleAsync(g => g.Id == world.FirstGuestId, Ct)).GuestCrmProfileId);
        Assert.Equal(world.SurvivorId, (await verify.Guests.AsNoTracking().SingleAsync(g => g.Id == world.SecondGuestId, Ct)).GuestCrmProfileId);
        Assert.Equal(3, await verify.GuestMergeCandidates.CountAsync(m => m.OrgId == orgId, Ct));

        var contacts = await verify.GuestContacts.AsNoTracking().Where(c => c.OrgId == orgId).ToListAsync(Ct);
        Assert.Equal(4, contacts.Count);
        Assert.Equal(world.SurvivorId, Assert.Single(contacts, c => c.Value == "luisa.verdi@example.com").GuestCrmProfileId);
        Assert.Equal(world.SurvivorId, Assert.Single(contacts, c => c.Value == "lead@example.com").GuestCrmProfileId);
        Assert.Equal(world.FirstTombstoneId, Assert.Single(contacts, c => c.Value == "lead.vecchio@example.com").GuestCrmProfileId);
        var marker = Assert.Single(contacts, c => c.ValueHash == Index.Hash("mario.old@example.com"));
        Assert.True(marker.IsSuppressed);
        Assert.Equal(string.Empty, marker.Value);
        Assert.Null(marker.GuestId);
        Assert.Null(marker.GuestCrmProfileId);
    }

    /// <summary>
    /// Proof test (privacy rule): removing a guest who has no bookings takes its CRM data with it. The CRM backfill gives a profile and contacts to every
    /// guest, bookings or not, so the row would otherwise leave them behind. What <c>GuestService.DeleteGuestAsync</c> does for a guest nothing
    /// references: the files and the CRM data go, audited once, then the row. The contacts it gave and the lead of its profile are deleted, the profile
    /// and its proposal with them, and the opt-out stays as a bare marker that no longer points at the guest or at the profile.
    /// </summary>
    [Fact]
    public async Task GdprErasure_RemovalOfAGuestWithNoBookings_TakesItsCrmDataToo_Test()
    {
        var store = CrmTestWorld.NewStore();
        var orgId = Guid.NewGuid();
        var (guestId, profileId) = await SeedGuestWithNoBookingsAsync(store, orgId);

        await using (var db = CrmTestWorld.Open(store))
            await Service(db).EraseStoredFilesBeforeRemovalAsync(orgId, guestId, "auth0|host", Ct);
        await using (var db = CrmTestWorld.Open(store))
        {
            db.Guests.Remove(await db.Guests.SingleAsync(g => g.Id == guestId, Ct));
            await db.SaveChangesAsync(Ct);
        }

        await using var verify = CrmTestWorld.Open(store);
        Assert.False(await verify.Guests.AnyAsync(g => g.Id == guestId, Ct));
        Assert.False(await verify.GuestCrmProfiles.AnyAsync(p => p.Id == profileId, Ct));
        Assert.Equal(0, await verify.GuestMergeCandidates.CountAsync(m => m.OrgId == orgId && (m.ProfileAId == profileId || m.ProfileBId == profileId), Ct));

        var marker = Assert.Single(await verify.GuestContacts.AsNoTracking().Where(c => c.OrgId == orgId).ToListAsync(Ct));
        Assert.Equal(Index.Hash("carla.old@example.com"), marker.ValueHash);
        Assert.True(marker.IsSuppressed);
        Assert.Equal(string.Empty, marker.Value);
        Assert.Null(marker.DisplayName);
        Assert.Null(marker.GuestId);
        Assert.Null(marker.GuestCrmProfileId);

        Assert.Equal(1, await verify.GuestPrivacyAuditEntries.CountAsync(a => a.GuestId == guestId && a.Action == GuestPrivacyAuditAction.Erased, Ct));
    }

    [Fact]
    public async Task GdprErasure_OptedOutAddressComingBack_FindsItsMarkerAndStaysSuppressed_Test()
    {
        var store = CrmTestWorld.NewStore();
        var orgId = Guid.NewGuid();
        var world = await SeedMarioAndAnnaAsync(store, orgId);
        await using (var db = CrmTestWorld.Open(store))
            await Service(db).EraseGuestDataAsync(orgId, world.MarioId, "Richiesta dell'ospite", "auth0|host", Ct);

        Guid newGuestId;
        await using (var seed = CrmTestWorld.Open(store))
        {
            var giulia = CrmTestWorld.AddGuest(seed, orgId, "Giulia", "Bianchi", "Mario.Old@Example.com");
            await seed.SaveChangesAsync(Ct);
            newGuestId = giulia.Id;
        }

        await using (var db = CrmTestWorld.Open(store))
        {
            var returned = await CrmTestWorld.Contacts(db, CrmTestWorld.Clock()).UpsertContactAsync(
                new CrmContactInput(
                    orgId,
                    GuestContactChannel.Email,
                    "Mario.Old@Example.com",
                    GuestContactOrigin.DirectBooking,
                    GuestId: newGuestId,
                    DisplayName: "Giulia Bianchi",
                    BookedVia: BookingSource.Direct,
                    Notice: new CrmBasisEvidence("notice-v1", CrmTestWorld.Now.UtcDateTime),
                    PurchaseConfirmed: true),
                Ct);
            Assert.NotNull(returned);
        }

        await using var verify = CrmTestWorld.Open(store);
        var row = Assert.Single(await verify.GuestContacts.AsNoTracking().Where(c => c.OrgId == orgId && c.ValueHash == Index.Hash("mario.old@example.com")).ToListAsync(Ct));
        Assert.Equal("mario.old@example.com", row.Value);
        Assert.Equal(newGuestId, row.GuestId);

        Assert.True(row.IsSuppressed);
        Assert.Equal(OptOutAt, row.SuppressedAt);
        Assert.Equal("unsubscribe", row.SuppressedSource);
        Assert.True(row.LegalBasis <= GuestContactLegalBasis.ServiceOnly);
        Assert.False(CrmReachability.DoubleOptIn.CanReceiveMarketing(row));
        Assert.Equal(CrmContactRules.ReasonSuppressed, CrmReachability.DoubleOptIn.ReachabilityReason(row));
        Assert.True(await new SuppressionService(verify, Index, NullLogger<SuppressionService>.Instance).IsSuppressedAsync(orgId, "mario.old@example.com", Ct));
    }

    [Fact]
    public async Task GdprRetention_EndOfMarketingConsent_MovesConsentContactsToServiceOnlyWithoutSuppressing_Test()
    {
        var store = CrmTestWorld.NewStore();
        var clock = CrmTestWorld.Clock();
        var orgId = Guid.NewGuid();
        Guid dueId, freshId;
        await using (var seed = CrmTestWorld.Open(store))
        {
            var due = CrmTestWorld.AddGuest(seed, orgId, "Mario", "Rossi", "mario.rossi@example.com");
            due.MarketingConsent = true;
            due.MarketingConsentDate = CrmTestWorld.Day(-400);
            var fresh = CrmTestWorld.AddGuest(seed, orgId, "Anna", "Neri", "anna.neri@example.com");
            fresh.MarketingConsent = true;
            fresh.MarketingConsentDate = CrmTestWorld.Day(-30);
            dueId = due.Id;
            freshId = fresh.Id;
            seed.GuestContacts.AddRange(
                Contact(orgId, due.Id, null, GuestContactChannel.Email, "mario.rossi@example.com", "Mario Rossi", GuestContactLegalBasis.Consent),
                Contact(orgId, due.Id, null, GuestContactChannel.Email, "mario.soft@example.com", "Mario Rossi", GuestContactLegalBasis.SoftOptIn),
                Contact(orgId, due.Id, null, GuestContactChannel.Phone, "+393331234567", "Mario Rossi", GuestContactLegalBasis.Consent, suppressed: true),
                Contact(orgId, fresh.Id, null, GuestContactChannel.Email, "anna.neri@example.com", "Anna Neri", GuestContactLegalBasis.Consent));
            await seed.SaveChangesAsync(Ct);
        }

        await using (var db = CrmTestWorld.Open(store))
        {
            var options = new GdprOptions
            {
                Retention = new GdprRetentionOptions { Marketing = new RetentionPeriodOptions { Years = 1, Source = "Decisione del titolare del 2026-11" } },
            };
            var retention = new GuestDataRetentionService(
                db,
                new GuestDataEraser(db, Mock.Of<IFileStorage>(), NullLogger<GuestDataEraser>.Instance),
                Options.Create(options),
                clock,
                NullLogger<GuestDataRetentionService>.Instance);

            var result = await retention.ApplyAsync(Ct);

            var marketing = Assert.Single(result.Categories, c => c.Category == GuestDataCategory.Marketing);
            Assert.Equal(1, marketing.Guests);
        }

        await using var verify = CrmTestWorld.Open(store);
        Assert.False((await verify.Guests.AsNoTracking().SingleAsync(g => g.Id == dueId, Ct)).MarketingConsent);
        Assert.Equal(1, await verify.GuestConsentRecords.CountAsync(r => r.GuestId == dueId && r.Action == GuestConsentAction.Expired, Ct));

        var email = await verify.GuestContacts.AsNoTracking().SingleAsync(c => c.GuestId == dueId && c.Value == "mario.rossi@example.com", Ct);
        Assert.Equal(GuestContactLegalBasis.ServiceOnly, email.LegalBasis);
        Assert.False(email.IsSuppressed);
        Assert.Null(email.SuppressedAt);
        Assert.True(CrmContactRules.CanReceiveService(email));
        Assert.False(CrmReachability.DoubleOptIn.CanReceiveMarketing(email));

        var soft = await verify.GuestContacts.AsNoTracking().SingleAsync(c => c.GuestId == dueId && c.Value == "mario.soft@example.com", Ct);
        Assert.Equal(GuestContactLegalBasis.SoftOptIn, soft.LegalBasis);

        var suppressed = await verify.GuestContacts.AsNoTracking().SingleAsync(c => c.GuestId == dueId && c.Channel == GuestContactChannel.Phone, Ct);
        Assert.True(suppressed.IsSuppressed);
        Assert.Equal(OptOutAt, suppressed.SuppressedAt);

        var untouched = await verify.GuestContacts.AsNoTracking().SingleAsync(c => c.GuestId == freshId, Ct);
        Assert.Equal(GuestContactLegalBasis.Consent, untouched.LegalBasis);
    }

    [Fact]
    public async Task GdprRetention_EndOfMarketingConsent_IsNotUndoneByTheNextSyncOfTheGuest_Test()
    {
        var store = CrmTestWorld.NewStore();
        var clock = CrmTestWorld.Clock();
        var orgId = Guid.NewGuid();
        Guid guestId;
        await using (var seed = CrmTestWorld.Open(store))
        {
            var mario = CrmTestWorld.AddGuest(seed, orgId, "Mario", "Rossi", "mario.rossi@example.com");
            mario.MarketingConsent = true;
            mario.MarketingConsentDate = CrmTestWorld.Day(-400);
            seed.MarketingConsentRecords.Add(MarketingConsentOf(orgId, mario.Id, CrmTestWorld.Day(-400)));
            await seed.SaveChangesAsync(Ct);
            guestId = mario.Id;
        }

        async Task<GuestContact> MarketingAddressAsync()
        {
            await using var read = CrmTestWorld.Open(store);
            return await read.GuestContacts.AsNoTracking().SingleAsync(c => c.OrgId == orgId && c.ValueHash == Index.Hash("mario.marketing@example.it"), Ct);
        }

        async Task SyncAsync()
        {
            await using var db = CrmTestWorld.Open(store);
            await CrmTestWorld.Contacts(db, clock).SyncFromGuestAsync(guestId, Ct);
        }

        await SyncAsync();
        Assert.True(CrmReachability.DoubleOptIn.CanReceiveMarketing(await MarketingAddressAsync()));

        await using (var db = CrmTestWorld.Open(store))
        {
            var options = new GdprOptions
            {
                Retention = new GdprRetentionOptions { Marketing = new RetentionPeriodOptions { Years = 1, Source = "Decisione del titolare del 2026-11" } },
            };
            var retention = new GuestDataRetentionService(
                db,
                new GuestDataEraser(db, Mock.Of<IFileStorage>(), NullLogger<GuestDataEraser>.Instance),
                Options.Create(options),
                clock,
                NullLogger<GuestDataRetentionService>.Instance);
            await retention.ApplyAsync(Ct);
        }

        Assert.Equal(GuestContactLegalBasis.ServiceOnly, (await MarketingAddressAsync()).LegalBasis);

        await SyncAsync();
        var afterSync = await MarketingAddressAsync();
        Assert.Equal(GuestContactLegalBasis.ServiceOnly, afterSync.LegalBasis);
        Assert.False(CrmReachability.DoubleOptIn.CanReceiveMarketing(afterSync));
        Assert.False(afterSync.IsSuppressed);

        clock.Advance(TimeSpan.FromDays(1));
        await using (var seed = CrmTestWorld.Open(store))
        {
            seed.MarketingConsentRecords.Add(MarketingConsentOf(orgId, guestId, clock.GetUtcNow().UtcDateTime));
            await seed.SaveChangesAsync(Ct);
        }

        await SyncAsync();
        Assert.Equal(GuestContactLegalBasis.Consent, (await MarketingAddressAsync()).LegalBasis);
    }

    private static MarketingConsentRecord MarketingConsentOf(Guid orgId, Guid guestId, DateTime at) => new()
    {
        OrgId = orgId,
        BookingId = Guid.NewGuid(),
        GuestId = guestId,
        MarketingEmail = "mario.marketing@example.it",
        ConsentEmail = true,
        ConsentWhatsApp = false,
        EmailConfirmed = true,
        ConsentTimestamp = at,
        ConsentTextVersion = "marketing-v2",
        IpAddress = "203.0.113.7",
    };

    private sealed record MarioAndAnna(
        Guid MarioId,
        Guid AnnaId,
        Guid MarioProfileId,
        Guid AnnaProfileId,
        Guid MarioBookingId,
        Guid UnrelatedProposalId,
        string PhoneKeyHash,
        string NameBirthKeyHash,
        string CompositeKeyHash);

    private sealed record SharedProfile(Guid FirstGuestId, Guid SecondGuestId, Guid ProfileId);

    private static async Task<MarioAndAnna> SeedMarioAndAnnaAsync(DbContextOptions<AppDbContext> store, Guid orgId)
    {
        await using var seed = CrmTestWorld.Open(store);
        var property = NewProperty(orgId);
        seed.Properties.Add(property);

        var mario = CrmTestWorld.AddGuest(seed, orgId, "Mario", "Rossi", "mario.rossi@example.com", "+393331234567");
        var anna = CrmTestWorld.AddGuest(seed, orgId, "Anna", "Neri", "anna.neri@example.com");
        var marioProfile = NewProfile(orgId, mario.Id, "+393331234567", "rossi mario|1980-01-01", "mario.rossi@example.com|rossi|mario");
        var annaProfile = NewProfile(orgId, anna.Id, "+393339999999", "neri anna|1985-05-05", "anna.neri@example.com|neri|anna");
        var otherProfile = NewProfile(orgId, null, "+393338888888", "bianchi luca|1990-02-02", "luca.bianchi@example.com|bianchi|luca");
        mario.GuestCrmProfileId = marioProfile.Id;
        anna.GuestCrmProfileId = annaProfile.Id;
        seed.GuestCrmProfiles.AddRange(marioProfile, annaProfile, otherProfile);

        var marioBooking = CrmTestWorld.AddBooking(seed, mario, property.Id, BookingStatus.CheckedOut, BookingSource.Direct, -20, 3, 300m);
        var annaBooking = CrmTestWorld.AddBooking(seed, anna, property.Id, BookingStatus.CheckedOut, BookingSource.Direct, -15, 2, 150m);
        seed.MarketingConsentRecords.Add(new MarketingConsentRecord
        {
            OrgId = orgId,
            BookingId = marioBooking.Id,
            GuestId = mario.Id,
            MarketingEmail = "mario.marketing@example.it",
            ConsentEmail = true,
            ConsentWhatsApp = true,
            EmailConfirmed = true,
            ConsentTimestamp = ConsentAt,
            ConsentTextVersion = "marketing-v2",
            IpAddress = "203.0.113.7",
        });

        seed.GuestContacts.AddRange(
            Contact(orgId, mario.Id, marioProfile.Id, GuestContactChannel.Email, "mario.rossi@example.com", "Mario Rossi", GuestContactLegalBasis.Consent),
            Contact(orgId, mario.Id, marioProfile.Id, GuestContactChannel.Phone, "+393331234567", "Mario Rossi", GuestContactLegalBasis.ServiceOnly),
            Contact(orgId, mario.Id, marioProfile.Id, GuestContactChannel.Email, "mario.old@example.com", "Mario Rossi", GuestContactLegalBasis.ServiceOnly, suppressed: true),
            Contact(orgId, null, marioProfile.Id, GuestContactChannel.Email, "lead@example.com", "Lead", GuestContactLegalBasis.ServiceOnly),
            Contact(orgId, anna.Id, annaProfile.Id, GuestContactChannel.Email, "anna.neri@example.com", "Anna Neri", GuestContactLegalBasis.Consent),
            Contact(orgId, anna.Id, annaProfile.Id, GuestContactChannel.Phone, "+393339999999", "Anna Neri", GuestContactLegalBasis.ServiceOnly));

        seed.SuppressionListEntries.Add(new SuppressionListEntry { OrgId = orgId, EmailHash = Index.Hash("mario.old@example.com"), Source = "unsubscribe", AddedAt = OptOutAt });

        var withMario = NewProposal(orgId, marioProfile.Id, annaProfile.Id);
        var unrelated = NewProposal(orgId, annaProfile.Id, otherProfile.Id);
        seed.GuestMergeCandidates.AddRange(withMario, unrelated);

        AddConversation(seed, orgId, property.Id, marioBooking.Id, "Arriveremo verso le 18.", "Perfetto, vi aspettiamo.");
        AddConversation(seed, orgId, property.Id, annaBooking.Id, "Siamo in due.", "Benvenuti.");

        await seed.SaveChangesAsync(Ct);
        return new MarioAndAnna(
            mario.Id,
            anna.Id,
            marioProfile.Id,
            annaProfile.Id,
            marioBooking.Id,
            unrelated.Id,
            marioProfile.PhoneKeyHash!,
            marioProfile.NameBirthKeyHash!,
            marioProfile.CompositeKeyHash);
    }

    private static async Task<SharedProfile> SeedSharedProfileAsync(DbContextOptions<AppDbContext> store, Guid orgId)
    {
        await using var seed = CrmTestWorld.Open(store);
        var first = CrmTestWorld.AddGuest(seed, orgId, "Mario", "Rossi", "mario.rossi@example.com", "+393331234567");
        var second = CrmTestWorld.AddGuest(seed, orgId, "Luisa", "Verdi", "luisa.verdi@example.com", "+393331234567");
        var profile = NewProfile(orgId, first.Id, "+393331234567", "rossi mario|1980-01-01", "mario.rossi@example.com|rossi|mario");
        var other = NewProfile(orgId, null, "+393338888888", "bianchi luca|1990-02-02", "luca.bianchi@example.com|bianchi|luca");
        first.GuestCrmProfileId = profile.Id;
        second.GuestCrmProfileId = profile.Id;
        seed.GuestCrmProfiles.AddRange(profile, other);

        seed.GuestContacts.AddRange(
            Contact(orgId, first.Id, profile.Id, GuestContactChannel.Email, "mario.rossi@example.com", "Mario Rossi", GuestContactLegalBasis.Consent),
            Contact(orgId, first.Id, profile.Id, GuestContactChannel.Email, "mario.old@example.com", "Mario Rossi", GuestContactLegalBasis.ServiceOnly, suppressed: true),
            Contact(orgId, second.Id, profile.Id, GuestContactChannel.Email, "luisa.verdi@example.com", "Luisa Verdi", GuestContactLegalBasis.Consent),
            Contact(orgId, null, profile.Id, GuestContactChannel.Email, "lead@example.com", "Lead", GuestContactLegalBasis.ServiceOnly));
        seed.GuestMergeCandidates.Add(NewProposal(orgId, profile.Id, other.Id));

        await seed.SaveChangesAsync(Ct);
        return new SharedProfile(first.Id, second.Id, profile.Id);
    }

    private static async Task<(Guid GuestId, Guid ProfileId)> SeedGuestWithNoBookingsAsync(DbContextOptions<AppDbContext> store, Guid orgId)
    {
        await using var seed = CrmTestWorld.Open(store);
        var guest = CrmTestWorld.AddGuest(seed, orgId, "Carla", "Bruni", "carla.bruni@example.com");
        var profile = NewProfile(orgId, guest.Id, "+393335550000", "bruni carla|1990-03-03", "carla.bruni@example.com|bruni|carla");
        var other = NewProfile(orgId, null, "+393338888888", "bianchi luca|1990-02-02", "luca.bianchi@example.com|bianchi|luca");
        guest.GuestCrmProfileId = profile.Id;
        seed.GuestCrmProfiles.AddRange(profile, other);

        seed.GuestContacts.AddRange(
            Contact(orgId, guest.Id, profile.Id, GuestContactChannel.Email, "carla.bruni@example.com", "Carla Bruni", GuestContactLegalBasis.ServiceOnly),
            Contact(orgId, guest.Id, profile.Id, GuestContactChannel.Email, "carla.old@example.com", "Carla Bruni", GuestContactLegalBasis.ServiceOnly, suppressed: true),
            Contact(orgId, null, profile.Id, GuestContactChannel.Email, "lead.carla@example.com", "Lead", GuestContactLegalBasis.ServiceOnly));
        seed.GuestMergeCandidates.Add(NewProposal(orgId, profile.Id, other.Id));

        await seed.SaveChangesAsync(Ct);
        return (guest.Id, profile.Id);
    }

    private sealed record MergedWorld(Guid FirstGuestId, Guid SecondGuestId, Guid SurvivorId, Guid FirstTombstoneId, Guid SecondTombstoneId, Guid UnrelatedProfileId);

    /// <summary>
    /// A profile (the survivor) that two merges of duplicates led to (E07/F01/US03/T02): the first tombstone points to it and the second to the first, a
    /// chain. Each tombstone still holds what it held when it went: tags, country, language, keyed hashes, a primary guest and the aggregates of its stays.
    /// The first guest is linked to the survivor, or with <paramref name="firstGuestOnATombstone"/> still to the second tombstone (a link kept from before
    /// the merge); the second guest, when there is one, to the survivor. The first guest gave an address on consent and an old one that unsubscribed,
    /// which the merge left on the second tombstone; a lead nobody owns is on the survivor and another on the first tombstone; the proposals that decided
    /// the merges are kept as history, and another one pairs the survivor with an unrelated profile.
    /// </summary>
    private static async Task<MergedWorld> SeedMergedProfilesAsync(DbContextOptions<AppDbContext> store, Guid orgId, bool withSecondGuest, bool firstGuestOnATombstone)
    {
        await using var seed = CrmTestWorld.Open(store);
        var first = CrmTestWorld.AddGuest(seed, orgId, "Mario", "Rossi", "mario.rossi@example.com", "+393331234567");
        var second = CrmTestWorld.AddGuest(seed, orgId, "Luisa", "Verdi", "luisa.verdi@example.com");
        if (!withSecondGuest)
            seed.Guests.Remove(second);

        var survivor = NewProfile(orgId, first.Id, "+393331234567", "rossi mario|1980-01-01", "mario.rossi@example.com|rossi|mario");
        var firstTombstone = NewProfile(orgId, null, "+393332000001", "rossi m|1980-01-01", "m.rossi@example.com|rossi|m");
        var secondTombstone = NewProfile(orgId, first.Id, "+393332000002", "rossi mario f|1980-01-01", "mario.f@example.com|rossi|mario");
        var unrelated = NewProfile(orgId, null, "+393338888888", "bianchi luca|1990-02-02", "luca.bianchi@example.com|bianchi|luca");
        firstTombstone.MergedIntoProfileId = survivor.Id;
        firstTombstone.TagsJson = """["tag-del-primo"]""";
        firstTombstone.Country = "Francia";
        firstTombstone.Language = "fr";
        secondTombstone.MergedIntoProfileId = firstTombstone.Id;
        secondTombstone.TagsJson = """["tag-del-secondo"]""";
        secondTombstone.Country = "Spagna";
        secondTombstone.Language = "es";
        first.GuestCrmProfileId = firstGuestOnATombstone ? secondTombstone.Id : survivor.Id;
        second.GuestCrmProfileId = survivor.Id;
        seed.GuestCrmProfiles.AddRange(survivor, firstTombstone, secondTombstone, unrelated);

        seed.GuestContacts.AddRange(
            Contact(orgId, first.Id, survivor.Id, GuestContactChannel.Email, "mario.rossi@example.com", "Mario Rossi", GuestContactLegalBasis.Consent),
            Contact(orgId, first.Id, secondTombstone.Id, GuestContactChannel.Email, "mario.old@example.com", "Mario Rossi", GuestContactLegalBasis.ServiceOnly, suppressed: true),
            Contact(orgId, null, survivor.Id, GuestContactChannel.Email, "lead@example.com", "Lead", GuestContactLegalBasis.ServiceOnly),
            Contact(orgId, null, firstTombstone.Id, GuestContactChannel.Email, "lead.vecchio@example.com", "Lead", GuestContactLegalBasis.ServiceOnly));
        if (withSecondGuest)
            seed.GuestContacts.Add(Contact(orgId, second.Id, survivor.Id, GuestContactChannel.Email, "luisa.verdi@example.com", "Luisa Verdi", GuestContactLegalBasis.Consent));

        seed.SuppressionListEntries.Add(new SuppressionListEntry { OrgId = orgId, EmailHash = Index.Hash("mario.old@example.com"), Source = "unsubscribe", AddedAt = OptOutAt });

        var firstMerge = NewProposal(orgId, survivor.Id, firstTombstone.Id);
        firstMerge.Status = GuestMergeStatus.Merged;
        var secondMerge = NewProposal(orgId, firstTombstone.Id, secondTombstone.Id);
        secondMerge.Status = GuestMergeStatus.Merged;
        seed.GuestMergeCandidates.AddRange(firstMerge, secondMerge, NewProposal(orgId, survivor.Id, unrelated.Id));

        await seed.SaveChangesAsync(Ct);
        return new MergedWorld(first.Id, second.Id, survivor.Id, firstTombstone.Id, secondTombstone.Id, unrelated.Id);
    }

    private static GdprService Service(
        AppDbContext db,
        CapturingLogger<GdprService>? serviceLog = null,
        CapturingLogger<GuestDataEraser>? eraserLog = null)
    {
        var repository = new Mock<IGuestRepository>();
        repository
            .Setup(r => r.GetUsageAsync(It.IsAny<Guid>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GuestUsage(HasReferences: true, HasOpenBookings: false));

        return new GdprService(
            db,
            repository.Object,
            new GuestDataEraser(db, Mock.Of<IFileStorage>(), eraserLog ?? (ILogger<GuestDataEraser>)NullLogger<GuestDataEraser>.Instance),
            Options.Create(new GdprOptions()),
            CrmTestWorld.Clock(),
            serviceLog ?? (ILogger<GdprService>)NullLogger<GdprService>.Instance);
    }

    private static Property NewProperty(Guid orgId) => new()
    {
        OrgId = orgId,
        OwnerId = "auth0|owner",
        Name = "Casa del Lago",
        Address = "Via del Lago 1",
        City = "Como",
        MaxGuests = 4,
        Timezone = "Europe/Rome",
        Currency = "EUR",
    };

    private static GuestCrmProfile NewProfile(Guid orgId, Guid? primaryGuestId, string phone, string nameBirth, string composite) => new()
    {
        OrgId = orgId,
        CompositeKeyHash = Index.Hash(composite),
        Language = "it",
        Country = "Italia",
        TotalStays = 2,
        TotalSpend = 450m,
        TagsJson = """["vip","famiglia"]""",
        PropertyIdsJson = "[]",
        FirstStayAt = CrmTestWorld.Day(-40),
        LastStayAt = CrmTestWorld.Day(-10),
        PhoneKeyHash = Index.Hash(phone),
        NameBirthKeyHash = Index.Hash(nameBirth),
        PrimaryGuestId = primaryGuestId,
    };

    private static GuestContact Contact(
        Guid orgId,
        Guid? guestId,
        Guid? profileId,
        GuestContactChannel channel,
        string value,
        string name,
        GuestContactLegalBasis basis,
        bool suppressed = false) => new()
        {
            OrgId = orgId,
            GuestId = guestId,
            GuestCrmProfileId = profileId,
            Channel = channel,
            Value = value,
            ValueHash = Index.Hash(value),
            DisplayName = name,
            Language = "it",
            Origin = GuestContactOrigin.CheckIn,
            Confirmation = GuestContactConfirmation.Confirmed,
            ConfirmedAt = ConsentAt.AddMinutes(5),
            LegalBasis = basis,
            BasisVersion = "marketing-v2",
            BasisRecordedAt = ConsentAt,
            ConsentSource = GuestConsentSource.GuestPortal,
            ConsentIpAddress = "203.0.113.7",
            IsSuppressed = suppressed,
            SuppressedAt = suppressed ? OptOutAt : null,
            SuppressedSource = suppressed ? "unsubscribe" : null,
            CreatedAt = ConsentAt,
            UpdatedAt = ConsentAt,
        };

    private static GuestMergeCandidate NewProposal(Guid orgId, Guid profileId, Guid otherProfileId)
    {
        var first = profileId.CompareTo(otherProfileId) < 0 ? profileId : otherProfileId;
        var second = first == profileId ? otherProfileId : profileId;
        return new GuestMergeCandidate
        {
            OrgId = orgId,
            ProfileAId = first,
            ProfileBId = second,
            Score = 90,
            ReasonsJson = """["same_phone"]""",
        };
    }

    private static void AddConversation(AppDbContext db, Guid orgId, Guid propertyId, Guid bookingId, string guestText, string hostText)
    {
        var thread = new GuestThread
        {
            OrgId = orgId,
            PropertyId = propertyId,
            BookingId = bookingId,
            CreatedAt = ConsentAt,
            LastMessageAt = ConsentAt.AddHours(2),
        };
        db.GuestThreads.Add(thread);
        db.GuestMessages.AddRange(
            new GuestMessage { OrgId = orgId, ThreadId = thread.Id, Sender = GuestMessageSender.Guest, Text = guestText, CreatedAt = ConsentAt.AddHours(1) },
            new GuestMessage { OrgId = orgId, ThreadId = thread.Id, Sender = GuestMessageSender.Host, Text = hostText, CreatedAt = ConsentAt.AddHours(2), AuthorUserId = "auth0|host" });
    }
}
