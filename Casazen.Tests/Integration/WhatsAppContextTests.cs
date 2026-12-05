using System.Security.Cryptography;
using System.Text;
using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Options;
using Casazen.Core.Services;
using Casazen.Infrastructure.Services;
using Casazen.Tests.Integration.Postgres;
using Casazen.Tests.Unit.Messages;
using Casazen.Tests.Unit.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Casazen.Tests.Integration;

public sealed class WhatsAppContextTests
{
    [PostgresFact]
    public async Task ContextMatchesWithinAgencyAndConfirmedBookingsShowTheOriginalChat()
    {
        await using var database = await PostgresTestDatabase.CreateMigratedAsync();
        await using var db = database.CreateContext();
        var world = await MessageHubTestKit.SeedAsync(db);
        var scope = world.Scope.OrgWide;
        var ct = CancellationToken.None;
        var thread = new WhatsAppThread
        {
            OrgId = scope.OrgId,
            Recipient = "393341283753",
            DisplayName = "Contatto",
            PhoneNumberId = "123",
            BusinessNumber = "+390001",
            ContactHash = "test-hash"
        };
        var directBooking = world.GrantedDirectBooking;
        var channelBooking = world.GrantedChannelBooking;
        var other = await db.Guests.FirstAsync(g => g.OrgId == world.Scope.OtherOrgId);
        var guest = await db.Guests.SingleAsync(g => g.Id == directBooking.GuestId);
        db.SupplierProfiles.Add(new SupplierProfile { OrgId = world.Scope.SupplierOrgId, LegalName = "Studio pulizie", Phone = "+39 334-1283753" });
        guest.PhoneNumber = other.PhoneNumber = "334 1283753";
        var second = new Guest { OrgId = scope.OrgId, FirstName = "Famiglia", LastName = "Conti", PhoneNumber = "+39 (334) 1283753", Email = "family@example.test" };
        db.Guests.Add(second);
        thread.Messages.Add(new WhatsAppMessage { OrgId = scope.OrgId, IdempotencyKey = "test", Text = $"Pulizie per {BookingCodes.Format(channelBooking.BookingCode)}?", SentAt = DateTime.UtcNow });
        db.WhatsAppThreads.Add(thread);
        await db.SaveChangesAsync(ct);

        var index = new Mock<ICrmContactIndex>();
        index.SetupGet(i => i.IsConfigured).Returns(true);
        index.Setup(i => i.Hash(It.IsAny<string>())).Returns((string s) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(s))));
        var options = Options.Create(new CrmOptions());
        var contacts = new CrmContactService(db, index.Object, Mock.Of<ISuppressionService>(), options, TimeProvider.System, NullLogger<CrmContactService>.Instance);
        var service = new WhatsAppContextService(db, options, index.Object, contacts);
        var access = new ChatContextAccess(true, true, true);
        var view = await service.ReadAsync(scope, thread.Id, access, null, ct);
        Assert.Empty(view.Linked);
        Assert.Contains(view.Candidates, c => c.Kind == ChatTarget.Supplier && c.Id == world.Scope.SupplierOrgId && c.LastJobId.HasValue);
        Assert.Contains(view.Candidates, c => c.Kind == ChatTarget.Booking && c.Id == channelBooking.Id);
        Assert.Contains(view.Candidates, c => c.Kind == ChatTarget.Booking && c.Id == directBooking.Id);
        Assert.Contains(view.Candidates, c => c.Kind == ChatTarget.Guest && c.Id == guest.Id);
        Assert.Contains(view.Candidates, c => c.Kind == ChatTarget.Guest && c.Id == second.Id);
        Assert.DoesNotContain(view.Candidates, c => c.Id == other.Id);
        Assert.True(view.CanSaveLead);

        Assert.Contains((await service.ReadAsync(scope, thread.Id, access, "conti", ct)).Candidates, c => c.Id == second.Id);
        Assert.DoesNotContain((await service.ReadAsync(scope, thread.Id, new(false, false, false), "conti", ct)).Candidates, c => c.Kind == ChatTarget.Guest);
        await Assert.ThrowsAsync<NotFoundException>(() => service.SetAsync(scope, thread.Id, access, ChatTarget.Guest, other.Id, true, ct));
        await Assert.ThrowsAsync<NotFoundException>(() => service.ReadAsync(world.Scope.Restricted, thread.Id, access, null, ct));
        await Assert.ThrowsAsync<NotFoundException>(() => service.ReadAsync(new HostScope(world.Scope.OtherOrgId), thread.Id, access, null, ct));

        foreach (var booking in new[] { channelBooking, directBooking })
        {
            await service.SetAsync(scope, thread.Id, access, ChatTarget.Booking, booking.Id, true, ct);
            await service.SetAsync(scope, thread.Id, access, ChatTarget.Booking, booking.Id, true, ct);
            var rows = await MessageHubTestKit.Service(db, flags: new Casazen.Tests.Unit.Services.TestFeatureFlags(Casazen.Core.Features.FeatureFlags.WhatsAppHub)).ListAsync(scope, new(BookingId: booking.Id), 1, 20);
            Assert.Single(rows.Items, row => row.Channel == MessageHubChannel.WhatsApp);
            Assert.Contains(rows.Items, row => row.Channel != MessageHubChannel.WhatsApp);
        }
        await service.SetAsync(scope, thread.Id, access, ChatTarget.Supplier, world.Scope.SupplierOrgId, true, ct);
        await service.SaveLeadAsync(scope, thread.Id, access, ct);
        await service.SaveLeadAsync(scope, thread.Id, access, ct);
        var linked = await service.ReadAsync(scope, thread.Id, access, null, ct);
        Assert.Equal(4, linked.Linked.Count);
        Assert.False(linked.CanSaveLead);
        Assert.Equal("+" + thread.Recipient, linked.LeadPhone);
        var lead = await db.GuestContacts.SingleAsync(c => c.OrgId == scope.OrgId && c.Channel == GuestContactChannel.WhatsApp);
        Assert.True(lead.LegalBasis is GuestContactLegalBasis.None or GuestContactLegalBasis.ServiceOnly);
        Assert.Contains(linked.Linked, c => c.Kind == ChatTarget.Lead && c.Id == lead.Id);
        await service.SetAsync(scope, thread.Id, access, ChatTarget.Booking, channelBooking.Id, false, ct);
        var after = await MessageHubTestKit.Service(db, flags: new Casazen.Tests.Unit.Services.TestFeatureFlags(Casazen.Core.Features.FeatureFlags.WhatsAppHub)).ListAsync(scope, new(BookingId: channelBooking.Id), 1, 20);
        Assert.DoesNotContain(after.Items, row => row.Channel == MessageHubChannel.WhatsApp);
        Assert.Equal(1, await db.WhatsAppThreads.CountAsync(t => t.Id == thread.Id));
    }

    /// <summary>
    /// A number in the CRM suggests the other guests of its profile only to a caller that sees that number: a caller limited to the houses it
    /// created does not reach the profile through the number a guest left at a colleague's house, and once that guest is erased nobody does. A
    /// live guest with the same phone is still suggested.
    /// </summary>
    [PostgresFact]
    public async Task ContextFromTheNumberOfAContact_SuggestsItsProfileOnlyToWhoSeesTheContact()
    {
        await using var database = await PostgresTestDatabase.CreateMigratedAsync();
        await using var db = database.CreateContext();
        var world = await MessageHubTestKit.SeedAsync(db);
        var ct = CancellationToken.None;
        var orgId = world.Scope.OrgId;
        var ofAColleague = HostScopeScenario.NewProperty(orgId, "auth0|collega-che-ha-creato-la-casa", "Casa del collega");
        db.Properties.Add(ofAColleague);
        var profile = new GuestCrmProfile
        {
            OrgId = orgId,
            CompositeKeyHash = Guid.NewGuid().ToString("N"),
            PropertyIdsJson = "[]",
            TagsJson = "[]",
            FirstStayAt = DateTime.UtcNow,
            LastStayAt = DateTime.UtcNow,
        };
        db.GuestCrmProfiles.Add(profile);
        var atHome = new Guest { OrgId = orgId, FirstName = "Anna", LastName = "Profilo", Email = $"{Guid.NewGuid():N}@example.com", GuestCrmProfileId = profile.Id };
        var atTheColleagues = new Guest { OrgId = orgId, FirstName = "Bruno", LastName = "Profilo", Email = $"{Guid.NewGuid():N}@example.com", GuestCrmProfileId = profile.Id };
        var samePhone = new Guest { OrgId = orgId, FirstName = "Carla", LastName = "Telefono", Email = $"{Guid.NewGuid():N}@example.com", PhoneNumber = "+39 347 999-0001" };
        db.Guests.AddRange(atHome, atTheColleagues, samePhone);
        db.Bookings.AddRange(
            Stay(orgId, world.Scope.Granted.Id, atHome.Id, 30),
            Stay(orgId, ofAColleague.Id, atTheColleagues.Id, 40),
            Stay(orgId, world.Scope.Granted.Id, samePhone.Id, 50));
        var thread = new WhatsAppThread
        {
            OrgId = orgId,
            Recipient = "393479990001",
            DisplayName = "Numero del profilo",
            PhoneNumberId = "123",
            BusinessNumber = "+390001",
            ContactHash = "profile-hash",
        };
        db.WhatsAppThreads.Add(thread);
        await db.SaveChangesAsync(ct);

        var index = new Mock<ICrmContactIndex>();
        index.SetupGet(i => i.IsConfigured).Returns(true);
        index.Setup(i => i.Hash(It.IsAny<string>())).Returns((string s) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(s))));
        var options = Options.Create(new CrmOptions());
        var contacts = new CrmContactService(db, index.Object, Mock.Of<ISuppressionService>(), options, TimeProvider.System, NullLogger<CrmContactService>.Instance);
        var service = new WhatsAppContextService(db, options, index.Object, contacts);
        var access = new ChatContextAccess(true, true, true);
        Assert.NotNull(await contacts.RecordConsentAsync(new CrmConsentInput(
            orgId,
            GuestContactChannel.WhatsApp,
            "+393479990001",
            GuestContactOrigin.GuestPage,
            "whatsapp-v1",
            GuestConsentSource.GuestPage,
            GuestCrmProfileId: profile.Id,
            GuestId: atTheColleagues.Id), ct));

        var orgWide = await service.ReadAsync(world.Scope.OrgWide, thread.Id, access, null, ct);
        var owned = await service.ReadAsync(world.Scope.OwnedByOwner, thread.Id, access, null, ct);

        Assert.Contains(orgWide.Candidates, c => c.Kind == ChatTarget.Guest && c.Id == atHome.Id);
        Assert.DoesNotContain(owned.Candidates, c => c.Kind == ChatTarget.Guest && c.Id == atHome.Id);
        Assert.Contains(owned.Candidates, c => c.Kind == ChatTarget.Guest && c.Id == samePhone.Id);

        atTheColleagues.ErasureRequested = true;
        await db.SaveChangesAsync(ct);
        var afterErasure = await service.ReadAsync(world.Scope.OrgWide, thread.Id, access, null, ct);

        Assert.DoesNotContain(afterErasure.Candidates, c => c.Kind == ChatTarget.Guest && (c.Id == atHome.Id || c.Id == atTheColleagues.Id));
        Assert.Contains(afterErasure.Candidates, c => c.Kind == ChatTarget.Guest && c.Id == samePhone.Id);
    }

    private static Booking Stay(Guid orgId, Guid propertyId, Guid guestId, int daysAhead) => new()
    {
        OrgId = orgId,
        PropertyId = propertyId,
        GuestId = guestId,
        CheckInDate = HostScopeScenario.Day(2026, 10, 9).AddDays(daysAhead),
        CheckOutDate = HostScopeScenario.Day(2026, 10, 9).AddDays(daysAhead + 2),
        NumberOfGuests = 2,
        NumberOfAdults = 2,
        Status = BookingStatus.Confirmed,
        Source = BookingSource.Direct,
        BasePrice = 200m,
        TotalPrice = 200m,
    };
}
