using Casazen.Core.Entities;
using Casazen.Core.Options;
using Casazen.Core.Regulatory;
using Casazen.Core.Services;
using Casazen.Core.SiteDocuments;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Data.Encryption;
using Casazen.Infrastructure.Services;
using Casazen.Tests.Unit.Logging;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Services;

public class GuestCheckInServiceTests
{
    private record Seed(AppDbContext Db, Guid BookingId, Guid GuestId, Guid OrgId) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() => await Db.DisposeAsync();
    }

    private static AppDbContext NewDb() =>
        new(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"checkin-{Guid.NewGuid()}")
            .Options);

    private static async Task<Seed> SeedAsync(int capacity = 1)
    {
        var db = NewDb();
        var orgId = Guid.NewGuid();
        var guestId = Guid.NewGuid();
        var bookingId = Guid.NewGuid();
        var propertyId = Guid.NewGuid();

        db.Orgs.Add(CommercialTestWorkspace.Create(orgId, "identification"));
        db.Guests.Add(new Guest
        {
            Id = guestId,
            FirstName = "Mario",
            LastName = "Rossi",
            Email = "mario@example.com",
        });

        db.Properties.Add(new Property
        {
            Id = propertyId,
            OrgId = orgId,
            OwnerId = "owner-test",
            Name = "Test Property",
            Address = "Via Roma 1",
            City = "Roma",
            PostalCode = "00100",
            NightlyRate = 100m,
            IsActive = true,
        });

        db.Bookings.Add(new Booking
        {
            Id = bookingId,
            PropertyId = propertyId,
            NumberOfGuests = capacity,
            GuestId = guestId,
            OrgId = orgId,
            CheckInDate = TimeProvider.System.TodayInRome().AddDays(3),
            CheckOutDate = TimeProvider.System.TodayInRome().AddDays(6),
            Status = BookingStatus.Confirmed,
            Source = BookingSource.Direct,
        });

        await db.SaveChangesAsync();
        return new Seed(db, bookingId, guestId, orgId);
    }

    [Theory]
    [InlineData(CommercialCatalogs.Addons2026, false)]
    [InlineData(CommercialCatalogs.NativeIdentification, true)]
    public async Task ExistingGuestLinkRequiresIdentificationAndActivePlan(int catalog, bool native)
    {
        await using var seed = await SeedAsync();
        var org = await seed.Db.Orgs.SingleAsync();
        org.CommercialCatalog = catalog;
        await seed.Db.SaveChangesAsync();
        var service = new GuestCheckInService(seed.Db, NullLogger<GuestCheckInService>.Instance,
            configuration: CommercialTestWorkspace.Configuration);
        var token = await service.CreateSessionAsync(seed.BookingId, seed.OrgId);
        Assert.NotNull(await service.GetPublicViewAsync(token));

        org.CommercialPaidAddonsJson = "[]";
        await seed.Db.SaveChangesAsync();

        if (native)
        {
            Assert.NotNull(await service.GetPublicViewAsync(token));
            Assert.NotNull(await service.GetSessionByTokenAsync(token));
            org.CommercialPaymentConfirmed = false;
            await seed.Db.SaveChangesAsync();
        }
        Assert.Null(await service.GetPublicViewAsync(token));
        Assert.Null(await service.GetSessionByTokenAsync(token));
    }

    [Fact]
    public async Task PublicView_LinksOnlyTheCurrentlyPublishedPropertyPrivacyNotice()
    {
        await using var seed = await SeedAsync();
        var svc = new GuestCheckInService(seed.Db, NullLogger<GuestCheckInService>.Instance, configuration: CommercialTestWorkspace.Configuration);
        var token = await svc.CreateSessionAsync(seed.BookingId, seed.OrgId);
        var org = await seed.Db.Orgs.SingleAsync(o => o.Id == seed.OrgId);
        org.Slug = "test-property";
        seed.Db.OrgSiteDocuments.Add(new OrgSiteDocument { Org = org, Kind = OrgSiteDocumentKind.Privacy, Version = 1 });
        await seed.Db.SaveChangesAsync();

        Assert.Equal(org.Slug, (await svc.GetPublicViewAsync(token))?.PrivacyNoticeOrgSlug);

        seed.Db.OrgSiteDocuments.Add(new OrgSiteDocument
        {
            Org = org,
            Kind = OrgSiteDocumentKind.Privacy,
            Version = 2,
            WithdrawnAt = DateTime.UtcNow,
        });
        await seed.Db.SaveChangesAsync();
        Assert.Null((await svc.GetPublicViewAsync(token))?.PrivacyNoticeOrgSlug);
    }

    private static async Task<Casazen.Core.Entities.Org> AddOrgAsync(Seed seed, string slug)
    {
        var org = await seed.Db.Orgs.SingleAsync(o => o.Id == seed.OrgId);
        org.Slug = org.Name = org.DisplayName = slug;
        await seed.Db.SaveChangesAsync();
        return org;
    }

    private static async Task<(Guid BookingId, Guid OrgId)> AddStayOfAnotherOrgAsync(AppDbContext db, string slug)
    {
        var orgId = Guid.NewGuid();
        var guestId = Guid.NewGuid();
        var propertyId = Guid.NewGuid();
        var bookingId = Guid.NewGuid();

        db.Orgs.Add(CommercialTestWorkspace.Activate(new Casazen.Core.Entities.Org { Id = orgId, Slug = slug, Name = slug, DisplayName = slug }, "identification"));
        db.Guests.Add(new Guest { Id = guestId, FirstName = "Anna", LastName = "Bianchi", Email = "anna@example.com" });
        db.Properties.Add(new Property
        {
            Id = propertyId,
            OrgId = orgId,
            OwnerId = "owner-other",
            Name = "Other Property",
            Address = "Via Milano 2",
            City = "Milano",
            PostalCode = "20100",
            NightlyRate = 100m,
            IsActive = true,
        });
        db.Bookings.Add(new Booking
        {
            Id = bookingId,
            PropertyId = propertyId,
            NumberOfGuests = 1,
            GuestId = guestId,
            OrgId = orgId,
            CheckInDate = TimeProvider.System.TodayInRome().AddDays(3),
            CheckOutDate = TimeProvider.System.TodayInRome().AddDays(6),
            Status = BookingStatus.Confirmed,
            Source = BookingSource.Direct,
        });

        await db.SaveChangesAsync();
        return (bookingId, orgId);
    }

    [Fact]
    public async Task GetPublicView_PublishedPrivacyNotice_ReturnsTheOrgSlugAndTheNoticeSlug()
    {
        await using var seed = await SeedAsync();
        var org = await AddOrgAsync(seed, "agenzia-uno");
        seed.Db.OrgSiteDocuments.Add(new OrgSiteDocument { Org = org, Kind = OrgSiteDocumentKind.Privacy, Version = 1 });
        await seed.Db.SaveChangesAsync();
        var svc = new GuestCheckInService(seed.Db, NullLogger<GuestCheckInService>.Instance, configuration: CommercialTestWorkspace.Configuration);
        var token = await svc.CreateSessionAsync(seed.BookingId, seed.OrgId);

        var view = await svc.GetPublicViewAsync(token);

        Assert.NotNull(view);
        Assert.Equal("agenzia-uno", view.OrgSlug);
        Assert.Equal("agenzia-uno", view.PrivacyNoticeOrgSlug);
    }

    [Fact]
    public async Task GetPublicView_WithdrawnPrivacyNotice_ReturnsTheOrgSlugAndNoNoticeSlug()
    {
        await using var seed = await SeedAsync();
        var org = await AddOrgAsync(seed, "agenzia-uno");
        seed.Db.OrgSiteDocuments.Add(new OrgSiteDocument
        {
            Org = org,
            Kind = OrgSiteDocumentKind.Privacy,
            Version = 1,
            WithdrawnAt = DateTime.UtcNow,
        });
        await seed.Db.SaveChangesAsync();
        var svc = new GuestCheckInService(seed.Db, NullLogger<GuestCheckInService>.Instance, configuration: CommercialTestWorkspace.Configuration);
        var token = await svc.CreateSessionAsync(seed.BookingId, seed.OrgId);

        var view = await svc.GetPublicViewAsync(token);

        Assert.NotNull(view);
        Assert.Equal("agenzia-uno", view.OrgSlug);
        Assert.Null(view.PrivacyNoticeOrgSlug);
    }

    [Fact]
    public async Task GetPublicView_NoPrivacyNotice_ReturnsTheOrgSlugAndNoNoticeSlug()
    {
        await using var seed = await SeedAsync();
        await AddOrgAsync(seed, "agenzia-uno");
        var svc = new GuestCheckInService(seed.Db, NullLogger<GuestCheckInService>.Instance, configuration: CommercialTestWorkspace.Configuration);
        var token = await svc.CreateSessionAsync(seed.BookingId, seed.OrgId);

        var view = await svc.GetPublicViewAsync(token);

        Assert.NotNull(view);
        Assert.False(view.IsCompleted);
        Assert.Equal("agenzia-uno", view.OrgSlug);
        Assert.Null(view.PrivacyNoticeOrgSlug);
    }

    [Fact]
    public async Task GetPublicView_CompletedSession_ReturnsTheOrgSlugAndNothingOfTheStay()
    {
        await using var seed = await SeedAsync();
        var org = await AddOrgAsync(seed, "agenzia-uno");
        seed.Db.OrgSiteDocuments.Add(new OrgSiteDocument { Org = org, Kind = OrgSiteDocumentKind.Privacy, Version = 1 });
        await seed.Db.SaveChangesAsync();
        var svc = new GuestCheckInService(seed.Db, NullLogger<GuestCheckInService>.Instance, configuration: CommercialTestWorkspace.Configuration);
        var token = await svc.CreateSessionAsync(seed.BookingId, seed.OrgId);
        Assert.True((await svc.SubmitAsync(token, BuildValidSubmitRequest())).Success);

        var view = await svc.GetPublicViewAsync(token);

        Assert.NotNull(view);
        Assert.True(view.IsCompleted);
        Assert.Equal(GuestCheckInSessionStatus.Completo, view.Status);
        Assert.Equal("agenzia-uno", view.OrgSlug);
        Assert.Null(view.PrivacyNoticeOrgSlug);
        Assert.Null(view.SessionId);
        Assert.Null(view.PropertyName);
        Assert.Null(view.CheckInDate);
        Assert.Null(view.Guests);
    }

    [Fact]
    public async Task GetPublicView_TwoOrgsInTheSameDatabase_EachLinkCarriesTheSlugOfItsOwnOrg()
    {
        await using var seed = await SeedAsync();
        await AddOrgAsync(seed, "agenzia-uno");
        var other = await AddStayOfAnotherOrgAsync(seed.Db, "agenzia-due");
        var svc = new GuestCheckInService(seed.Db, NullLogger<GuestCheckInService>.Instance, configuration: CommercialTestWorkspace.Configuration);
        var ownToken = await svc.CreateSessionAsync(seed.BookingId, seed.OrgId);
        var otherToken = await svc.CreateSessionAsync(other.BookingId, other.OrgId);

        Assert.Equal("agenzia-uno", (await svc.GetPublicViewAsync(ownToken))?.OrgSlug);
        Assert.Equal("agenzia-due", (await svc.GetPublicViewAsync(otherToken))?.OrgSlug);
    }

    [Fact]
    public async Task CreateSession_StoresHashedToken_ReturnsRawToken()
    {
        await using var seed = await SeedAsync();
        var svc = new GuestCheckInService(seed.Db, NullLogger<GuestCheckInService>.Instance, configuration: CommercialTestWorkspace.Configuration);

        var rawToken = await svc.CreateSessionAsync(seed.BookingId, seed.OrgId);

        Assert.NotNull(rawToken);
        Assert.Equal(64, rawToken.Length);

        var session = await seed.Db.GuestCheckInSessions.FirstAsync();
        Assert.NotEqual(rawToken, session.TokenHash);
        Assert.Equal(GuestCheckInSessionStatus.Inviato, session.Status);
    }

    [Fact]
    public async Task CreateSession_WhenUnopenedSessionExists_PreservesPreviousTokenAndCreatesReplacement()
    {
        await using var seed = await SeedAsync();
        var svc = new GuestCheckInService(seed.Db, NullLogger<GuestCheckInService>.Instance, configuration: CommercialTestWorkspace.Configuration);
        var firstToken = await svc.CreateSessionAsync(seed.BookingId, seed.OrgId);

        var replacementToken = await svc.CreateSessionAsync(seed.BookingId, seed.OrgId);

        Assert.NotEqual(firstToken, replacementToken);
        var sessions = await seed.Db.GuestCheckInSessions
            .OrderBy(s => s.CreatedAt)
            .ToListAsync();
        Assert.Equal(2, sessions.Count);
        Assert.Equal(GuestCheckInSessionStatus.InCompilazione, sessions[0].Status);
        Assert.Equal(GuestCheckInSessionStatus.Inviato, sessions[1].Status);

        var previousSession = await svc.GetSessionByTokenAsync(firstToken);
        Assert.NotNull(previousSession);
        Assert.Equal(GuestCheckInSessionStatus.InCompilazione, previousSession.Status);
    }

    [Fact]
    public async Task GetSessionByToken_ValidToken_TransitionsToInCompilazione()
    {
        await using var seed = await SeedAsync();
        var svc = new GuestCheckInService(seed.Db, NullLogger<GuestCheckInService>.Instance, configuration: CommercialTestWorkspace.Configuration);
        var token = await svc.CreateSessionAsync(seed.BookingId, seed.OrgId);

        var session = await svc.GetSessionByTokenAsync(token);

        Assert.NotNull(session);
        Assert.Equal(GuestCheckInSessionStatus.InCompilazione, session.Status);
    }

    [Fact]
    public async Task GetSessionByToken_ExpiredToken_ReturnsNull()
    {
        await using var seed = await SeedAsync();
        var svc = new GuestCheckInService(seed.Db, NullLogger<GuestCheckInService>.Instance, configuration: CommercialTestWorkspace.Configuration);
        var token = await svc.CreateSessionAsync(seed.BookingId, seed.OrgId);

        var sess = await seed.Db.GuestCheckInSessions.FirstAsync();
        sess.ExpiresAt = DateTime.UtcNow.AddMinutes(-1);
        await seed.Db.SaveChangesAsync();

        var result = await svc.GetSessionByTokenAsync(token);
        Assert.Null(result);
    }

    [Fact]
    public async Task GetSessionByToken_CancelledBooking_ReturnsNull()
    {
        await using var seed = await SeedAsync();
        var svc = new GuestCheckInService(seed.Db, NullLogger<GuestCheckInService>.Instance, configuration: CommercialTestWorkspace.Configuration);
        var token = await svc.CreateSessionAsync(seed.BookingId, seed.OrgId);

        var booking = await seed.Db.Bookings.FindAsync(seed.BookingId);
        booking!.Status = BookingStatus.Cancelled;
        await seed.Db.SaveChangesAsync();

        var result = await svc.GetSessionByTokenAsync(token);

        Assert.Null(result);
        var session = await seed.Db.GuestCheckInSessions.FirstAsync();
        Assert.Equal(GuestCheckInSessionStatus.Inviato, session.Status);
    }

    [Fact]
    public async Task GetSessionByToken_InvalidToken_ReturnsNull()
    {
        await using var seed = await SeedAsync();
        var svc = new GuestCheckInService(seed.Db, NullLogger<GuestCheckInService>.Instance, configuration: CommercialTestWorkspace.Configuration);

        var result = await svc.GetSessionByTokenAsync("000000000000000000000000000000000000000000000000000000000000abcd");
        Assert.Null(result);
    }

    [Theory]
    [InlineData("CheckInPrivacyAcknowledgementRequired")]
    [InlineData("CheckInBookingCapacity")]
    [InlineData("CheckInBookedGuestMismatch")]
    [InlineData("CheckInDocumentNumberInvalid")]
    public async Task Submit_RejectsInconsistentRegistrationBeforeSaving(string reason)
    {
        await using var seed = await SeedAsync();
        var service = new GuestCheckInService(seed.Db, NullLogger<GuestCheckInService>.Instance, configuration: CommercialTestWorkspace.Configuration);
        var token = await service.CreateSessionAsync(seed.BookingId, seed.OrgId);
        var request = BuildValidSubmitRequest(documentNumber: reason == "CheckInDocumentNumberInvalid" ? "ASDFGH" : "AB1234567");
        if (reason == "CheckInPrivacyAcknowledgementRequired")
            request.PrivacyNoticeAcknowledged = false;
        if (reason == "CheckInBookingCapacity")
            request.Guests = [request.Guests[0], request.Guests[0]];
        if (reason == "CheckInBookedGuestMismatch")
        {
            var booked = (await seed.Db.Guests.FindAsync(seed.GuestId))!;
            booked.FirstName = "Luca";
            await seed.Db.SaveChangesAsync();
        }
        var result = await service.SubmitAsync(token, request);
        Assert.Contains(result.ValidationErrors, e => e.MessageKey == reason);
        Assert.Empty(await seed.Db.StayGuests.ToListAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Submit_PartialGroup_RequiresEveryoneBeforeCompleting(bool includeOneMember)
    {
        await using var seed = await SeedAsync(capacity: 3);
        var service = new GuestCheckInService(seed.Db, NullLogger<GuestCheckInService>.Instance, configuration: CommercialTestWorkspace.Configuration);
        var token = await service.CreateSessionAsync(seed.BookingId, seed.OrgId);
        var request = BuildValidSubmitRequest(type: "HeadOfGroup");
        if (includeOneMember)
            request.Guests = [request.Guests[0], Member("Anna", type: "GroupMember")];

        var result = await service.SubmitAsync(token, request);

        Assert.False(result.Success);
        Assert.Contains(result.ValidationErrors, error => error.MessageKey == "CheckInBookingGuestCount");
        Assert.Empty(await seed.Db.StayGuests.ToListAsync());
    }

    [Fact]
    public async Task Submit_ValidDataWithConsent_ReturnsSuccess()
    {
        await using var seed = await SeedAsync();
        var svc = new GuestCheckInService(seed.Db, NullLogger<GuestCheckInService>.Instance, configuration: CommercialTestWorkspace.Configuration);
        var token = await svc.CreateSessionAsync(seed.BookingId, seed.OrgId);
        var pending = (await svc.GetSessionByTokenAsync(token))!;
        pending.EncryptedCheckInDocumentFront = [1, 2, 3];
        pending.EncryptedCheckInDocumentBack = [4, 5, 6];
        await seed.Db.SaveChangesAsync();
        seed.Db.ChangeTracker.Clear();

        var result = await svc.SubmitAsync(token, BuildValidSubmitRequest());

        Assert.True(result.Success);
        Assert.False(result.Duplicate);
        Assert.Equal(seed.BookingId, result.BookingId);
        Assert.Equal(seed.GuestId, result.GuestId);

        var session = await seed.Db.GuestCheckInSessions.FirstAsync();
        Assert.Equal(GuestCheckInSessionStatus.Completo, session.Status);
        Assert.Null(session.EncryptedCheckInDocumentFront);
        Assert.Null(session.EncryptedCheckInDocumentBack);

        var guest = await seed.Db.Guests.FindAsync(seed.GuestId);
        Assert.Equal("YA1234567", guest!.DocumentNumber);
        Assert.Equal(Gender.Male, guest.Gender);

        var stayGuest = await seed.Db.StayGuests.SingleAsync();
        Assert.Equal(StayGuestType.SingleGuest, stayGuest.Type);
        Assert.Equal(0, stayGuest.Position);
        Assert.Equal(seed.GuestId, stayGuest.GuestId);
        Assert.Equal(seed.OrgId, stayGuest.OrgId);
        Assert.Equal("Roma", stayGuest.BirthComuneName);
        Assert.Equal("RM", stayGuest.BirthProvince);
    }

    [Theory]
    [InlineData("HeadOfFamily", "FamilyMember")]
    [InlineData("HeadOfGroup", "GroupMember")]
    public async Task Submit_PartyOfThree_SavesOneRowPerGuestInOrderAndDocumentOnlyForTheHead(string headType, string memberType)
    {
        await using var seed = await SeedAsync(capacity: 3);
        var svc = new GuestCheckInService(seed.Db, NullLogger<GuestCheckInService>.Instance, configuration: CommercialTestWorkspace.Configuration);
        var token = await svc.CreateSessionAsync(seed.BookingId, seed.OrgId);
        var request = BuildValidSubmitRequest(type: headType);
        request.Guests =
        [
            request.Guests[0],
            Member("Anna", documentNumber: "IGNORED123", type: memberType),
            Member("Luca", dateOfBirth: new DateTime(2019, 6, 1), type: memberType),
        ];

        var result = await svc.SubmitAsync(token, request);

        Assert.True(result.Success, string.Join(", ", result.ValidationErrors.Select(e => $"{e.Index}.{e.Field}")));
        var rows = await seed.Db.StayGuests.OrderBy(s => s.Position).ToListAsync();
        Assert.Equal(
            new[] { headType, memberType, memberType },
            rows.Select(r => r.Type.ToString()));
        Assert.Equal(new[] { "Mario", "Anna", "Luca" }, rows.Select(r => r.FirstName));
        Assert.Equal("YA1234567", rows[0].DocumentNumber);
        Assert.All(rows.Skip(1), r =>
        {
            Assert.Equal(string.Empty, r.DocumentNumber);
            Assert.Null(r.DocumentType);
            Assert.Null(r.GuestId);
        });
    }

    [Fact]
    public async Task Submit_GroupLeaderUnderEighteenOnArrival_ReturnsDateOfBirthError()
    {
        await using var seed = await SeedAsync(capacity: 2);
        var booking = (await seed.Db.Bookings.FindAsync(seed.BookingId))!;
        var service = new GuestCheckInService(seed.Db, NullLogger<GuestCheckInService>.Instance, configuration: CommercialTestWorkspace.Configuration);
        var token = await service.CreateSessionAsync(seed.BookingId, seed.OrgId);
        var request = BuildValidSubmitRequest(type: "HeadOfGroup", dateOfBirth: booking.CheckInDate.AddYears(-18).AddDays(1));
        request.Guests = [request.Guests[0], Member("Anna", type: "GroupMember")];

        var result = await service.SubmitAsync(token, request);

        Assert.False(result.Success);
        AssertSingleError(result, 0, nameof(StayGuestInput.DateOfBirth), "CheckInAlloggiatiAdultRequired");
        Assert.Empty(await seed.Db.StayGuests.ToListAsync());
    }

    [Fact]
    public async Task Submit_HeadOfFamilyWithoutDocument_ReturnsDocumentErrorsOnTheHeadOnly()
    {
        await using var seed = await SeedAsync(capacity: 2);
        var svc = new GuestCheckInService(seed.Db, NullLogger<GuestCheckInService>.Instance, configuration: CommercialTestWorkspace.Configuration);
        var token = await svc.CreateSessionAsync(seed.BookingId, seed.OrgId);
        var request = BuildValidSubmitRequest(type: "HeadOfFamily", documentType: "", documentNumber: "");
        request.Guests = [request.Guests[0], Member("Anna")];

        var result = await svc.SubmitAsync(token, request);

        Assert.False(result.Success);
        Assert.Equal(
            new[] { "0.DocumentType", "0.DocumentNumber" },
            result.ValidationErrors.Select(e => $"{e.Index}.{e.Field}"));
        Assert.Empty(seed.Db.StayGuests);
    }

    [Fact]
    public async Task Submit_MemberWithoutHead_ReturnsCompositionError()
    {
        await using var seed = await SeedAsync(capacity: 2);
        var svc = new GuestCheckInService(seed.Db, NullLogger<GuestCheckInService>.Instance, configuration: CommercialTestWorkspace.Configuration);
        var token = await svc.CreateSessionAsync(seed.BookingId, seed.OrgId);
        var request = BuildValidSubmitRequest();
        request.Guests = [request.Guests[0], Member("Anna")];

        var result = await svc.SubmitAsync(token, request);

        Assert.False(result.Success);
        var error = Assert.Single(result.ValidationErrors);
        Assert.Equal((1, "Type", CheckInValidationKeys.MemberWithoutHead), (error.Index, error.Field, error.MessageKey));
        Assert.Equal("Guests[1].Type", error.ModelStateKey("Guests"));
    }

    [Fact]
    public async Task Submit_InvalidDocumentType_ReturnsValidationFailureWithoutCompletingSession()
    {
        await using var seed = await SeedAsync();
        var svc = new GuestCheckInService(seed.Db, NullLogger<GuestCheckInService>.Instance, configuration: CommercialTestWorkspace.Configuration);
        var token = await svc.CreateSessionAsync(seed.BookingId, seed.OrgId);
        _ = await svc.GetSessionByTokenAsync(token);

        var result = await svc.SubmitAsync(token, BuildValidSubmitRequest(documentType: "AlienPermit"));

        Assert.False(result.Success);
        Assert.False(result.Duplicate);
        AssertSingleError(result, 0, nameof(StayGuestInput.DocumentType), CheckInValidationKeys.DocumentTypeInvalid);

        var session = await seed.Db.GuestCheckInSessions.FirstAsync();
        Assert.Equal(GuestCheckInSessionStatus.InCompilazione, session.Status);

        var guest = await seed.Db.Guests.FindAsync(seed.GuestId);
        Assert.Equal(string.Empty, guest!.DocumentNumber);
        Assert.Null(guest.DocumentType);
        Assert.Null(guest.ConsentDate);
    }

    [Fact]
    public async Task Submit_SharedGuest_CreatesSnapshotBeforeWritingCheckInData()
    {
        await using var seed = await SeedAsync();
        var sharedBookingId = await AddBookingSharingGuestAsync(seed.Db, seed.GuestId);
        var svc = new GuestCheckInService(seed.Db, NullLogger<GuestCheckInService>.Instance, configuration: CommercialTestWorkspace.Configuration);
        var token = await svc.CreateSessionAsync(seed.BookingId, seed.OrgId);
        _ = await svc.GetSessionByTokenAsync(token);

        var result = await svc.SubmitAsync(token, BuildValidSubmitRequest());

        Assert.True(result.Success);
        Assert.True(result.GuestId.HasValue);
        var snapshotGuestId = result.GuestId.Value;
        Assert.NotEqual(seed.GuestId, snapshotGuestId);

        var originalGuest = await seed.Db.Guests.AsNoTracking().SingleAsync(g => g.Id == seed.GuestId);
        Assert.Equal(string.Empty, originalGuest.DocumentNumber);
        Assert.Null(originalGuest.ConsentDate);

        var snapshot = await seed.Db.Guests.AsNoTracking().SingleAsync(g => g.Id == snapshotGuestId);
        Assert.Equal("YA1234567", snapshot.DocumentNumber);
        Assert.Equal(Gender.Male, snapshot.Gender);

        var submittedBooking = await seed.Db.Bookings.AsNoTracking().SingleAsync(b => b.Id == seed.BookingId);
        Assert.Equal(snapshotGuestId, submittedBooking.GuestId);

        var sharedBooking = await seed.Db.Bookings.AsNoTracking().SingleAsync(b => b.Id == sharedBookingId);
        Assert.Equal(seed.GuestId, sharedBooking.GuestId);
    }

    [Fact]
    public async Task Submit_CancelledBooking_ReturnsFailureWithoutUpdatingGuest()
    {
        await using var seed = await SeedAsync();
        var svc = new GuestCheckInService(seed.Db, NullLogger<GuestCheckInService>.Instance, configuration: CommercialTestWorkspace.Configuration);
        var token = await svc.CreateSessionAsync(seed.BookingId, seed.OrgId);

        var booking = await seed.Db.Bookings.FindAsync(seed.BookingId);
        booking!.Status = BookingStatus.Cancelled;
        await seed.Db.SaveChangesAsync();

        var result = await svc.SubmitAsync(token, BuildValidSubmitRequest());

        Assert.False(result.Success);
        Assert.False(result.Duplicate);

        var guest = await seed.Db.Guests.FindAsync(seed.GuestId);
        Assert.Equal(string.Empty, guest!.DocumentNumber);
        Assert.Null(guest.Gender);
        Assert.Null(guest.ConsentDate);
    }

    [Fact]
    public async Task Submit_DuplicateSubmit_ReturnsDuplicate()
    {
        await using var seed = await SeedAsync();
        var svc = new GuestCheckInService(seed.Db, NullLogger<GuestCheckInService>.Instance, configuration: CommercialTestWorkspace.Configuration);
        var token = await svc.CreateSessionAsync(seed.BookingId, seed.OrgId);
        _ = await svc.GetSessionByTokenAsync(token);

        var req = BuildValidSubmitRequest();
        _ = await svc.SubmitAsync(token, req);

        var secondResult = await svc.SubmitAsync(token, req);

        Assert.False(secondResult.Success);
        Assert.True(secondResult.Duplicate);
    }

    private sealed class RecordingPush : IPushNotificationService
    {
        public List<(string Key, PushAudience Audience, PushNotificationPayload Payload)> Calls { get; } = [];

        public Exception? Throws { get; init; }

        public bool Enqueue(string deliveryKey, PushAudience audience, PushNotificationPayload payload)
        {
            if (Throws is not null)
                throw Throws;

            Calls.Add((deliveryKey, audience, payload));
            return true;
        }
    }

    [Fact]
    public async Task Submit_ValidData_TellsTheHostsOfTheBookingOnce_NamingThePropertyOnly()
    {
        await using var seed = await SeedAsync();
        var push = new RecordingPush();
        var svc = new GuestCheckInService(seed.Db, NullLogger<GuestCheckInService>.Instance, pushNotifications: push, configuration: CommercialTestWorkspace.Configuration);
        var token = await svc.CreateSessionAsync(seed.BookingId, seed.OrgId);

        var result = await svc.SubmitAsync(token, BuildValidSubmitRequest());

        Assert.True(result.Success);
        var session = await seed.Db.GuestCheckInSessions.SingleAsync();
        var (key, audience, payload) = Assert.Single(push.Calls);
        Assert.Equal(PushDeliveryKeys.GuestCheckInCompleted(session.Id), key);
        Assert.Equal(PushAudience.BookingHosts(seed.BookingId), audience);
        Assert.Equal(PushTypes.GuestCheckInCompleted, payload.Type);
        Assert.Equal(seed.BookingId, payload.BookingId);
        Assert.Equal(PushRoutes.Booking(seed.BookingId), payload.Route);
        Assert.Contains("Test Property", payload.Body);
        foreach (var name in new[] { "Mario", "Rossi", "Luigi", "Verdi" })
            Assert.DoesNotContain(name, payload.Title + payload.Body);
    }

    [Fact]
    public async Task Submit_DataTheFormRefuses_TellsNobody()
    {
        await using var seed = await SeedAsync();
        var push = new RecordingPush();
        var svc = new GuestCheckInService(seed.Db, NullLogger<GuestCheckInService>.Instance, pushNotifications: push, configuration: CommercialTestWorkspace.Configuration);
        var token = await svc.CreateSessionAsync(seed.BookingId, seed.OrgId);

        var result = await svc.SubmitAsync(token, BuildValidSubmitRequest(gender: null));

        Assert.False(result.Success);
        Assert.Empty(push.Calls);
    }

    [Fact]
    public async Task Submit_SentTwice_TellsTheHostsForTheFirstOnly()
    {
        await using var seed = await SeedAsync();
        var push = new RecordingPush();
        var svc = new GuestCheckInService(seed.Db, NullLogger<GuestCheckInService>.Instance, pushNotifications: push, configuration: CommercialTestWorkspace.Configuration);
        var token = await svc.CreateSessionAsync(seed.BookingId, seed.OrgId);

        _ = await svc.SubmitAsync(token, BuildValidSubmitRequest());
        var second = await svc.SubmitAsync(token, BuildValidSubmitRequest());

        Assert.True(second.Duplicate);
        Assert.Single(push.Calls);
    }

    [Fact]
    public async Task Submit_TheQueueFails_TheCheckInIsStillCompleted()
    {
        await using var seed = await SeedAsync();
        var push = new RecordingPush { Throws = new InvalidOperationException("hangfire is down") };
        var svc = new GuestCheckInService(seed.Db, NullLogger<GuestCheckInService>.Instance, pushNotifications: push, configuration: CommercialTestWorkspace.Configuration);
        var token = await svc.CreateSessionAsync(seed.BookingId, seed.OrgId);

        var result = await svc.SubmitAsync(token, BuildValidSubmitRequest());

        Assert.True(result.Success);
        Assert.Equal(GuestCheckInSessionStatus.Completo, (await seed.Db.GuestCheckInSessions.SingleAsync()).Status);
    }

    [Fact]
    public async Task GetSessionByToken_CompletedSession_ReturnsNullButSubmitReturnsDuplicate()
    {
        await using var seed = await SeedAsync();
        var svc = new GuestCheckInService(seed.Db, NullLogger<GuestCheckInService>.Instance, configuration: CommercialTestWorkspace.Configuration);
        var token = await svc.CreateSessionAsync(seed.BookingId, seed.OrgId);
        _ = await svc.GetSessionByTokenAsync(token);
        _ = await svc.SubmitAsync(token, BuildValidSubmitRequest());

        var contextSession = await svc.GetSessionByTokenAsync(token);
        var duplicateSubmit = await svc.SubmitAsync(token, BuildValidSubmitRequest());

        Assert.Null(contextSession);
        Assert.False(duplicateSubmit.Success);
        Assert.True(duplicateSubmit.Duplicate);
    }

    [Fact]
    public async Task Submit_NoConsentTicked_CompletesTheCheckInBecauseAlloggiatiIsALegalObligation()
    {
        await using var seed = await SeedAsync();
        var svc = new GuestCheckInService(seed.Db, NullLogger<GuestCheckInService>.Instance, configuration: CommercialTestWorkspace.Configuration);
        var token = await svc.CreateSessionAsync(seed.BookingId, seed.OrgId);

        var result = await svc.SubmitAsync(token, BuildValidSubmitRequest());

        Assert.True(result.Success);
        var guest = await seed.Db.Guests.AsNoTracking().SingleAsync(g => g.Id == seed.GuestId);
        Assert.False(guest.MarketingConsent);
        Assert.Null(guest.DataProcessingConsentDate);
        Assert.Empty(await seed.Db.GuestConsentRecords.ToListAsync());
    }

    [Fact]
    public async Task Submit_MarketingConsentWithoutConfiguredVersion_ReturnsMarketingUnavailableAndSavesNothing()
    {
        await using var seed = await SeedAsync();
        var svc = new GuestCheckInService(seed.Db, NullLogger<GuestCheckInService>.Instance, configuration: CommercialTestWorkspace.Configuration);
        var token = await svc.CreateSessionAsync(seed.BookingId, seed.OrgId);
        var request = BuildValidSubmitRequest();
        request.MarketingConsent = true;

        var result = await svc.SubmitAsync(token, request);

        Assert.False(result.Success);
        AssertSingleError(result, null, nameof(GuestCheckInSubmitRequest.MarketingConsent), CheckInValidationKeys.MarketingConsentUnavailable);
        var guest = await seed.Db.Guests.AsNoTracking().SingleAsync(g => g.Id == seed.GuestId);
        Assert.False(guest.MarketingConsent);
        Assert.Equal(string.Empty, guest.DocumentNumber);
    }

    [Fact]
    public async Task Submit_VersionsConfiguredAndMarketingTicked_RecordsNoticeAndConsentWithVersionTimeAndIp()
    {
        await using var seed = await SeedAsync();
        var now = new DateTimeOffset(2026, 10, 1, 9, 30, 0, TimeSpan.Zero);
        var svc = NewServiceWithVersions(seed.Db, now);
        var token = await svc.CreateSessionAsync(seed.BookingId, seed.OrgId);
        var request = BuildValidSubmitRequest();
        request.MarketingConsent = true;
        request.ConsentIpAddress = "203.0.113.7";

        var result = await svc.SubmitAsync(token, request);

        Assert.True(result.Success);
        var records = await seed.Db.GuestConsentRecords.AsNoTracking().OrderBy(r => r.Purpose).ToListAsync();
        Assert.Collection(
            records,
            notice => Assert.Equal(
                (GuestConsentPurpose.PrivacyNotice, GuestConsentAction.NoticePresented, "notice-v3", GuestConsentSource.GuestPortal, "203.0.113.7", now.UtcDateTime, seed.GuestId),
                (notice.Purpose, notice.Action, notice.Version, notice.Source, notice.IpAddress, notice.RecordedAt, notice.GuestId)),
            marketing => Assert.Equal(
                (GuestConsentPurpose.Marketing, GuestConsentAction.Granted, "marketing-v2", "203.0.113.7", now.UtcDateTime),
                (marketing.Purpose, marketing.Action, marketing.Version, marketing.IpAddress, marketing.RecordedAt)));
        var guest = await seed.Db.Guests.AsNoTracking().SingleAsync(g => g.Id == seed.GuestId);
        Assert.True(guest.MarketingConsent);
        Assert.Equal(now.UtcDateTime, guest.MarketingConsentDate);
    }

    [Fact]
    public async Task Submit_MarketingUnticked_KeepsAConsentGivenBefore()
    {
        await using var seed = await SeedAsync();
        var grantedAt = new DateTime(2026, 5, 1, 8, 0, 0, DateTimeKind.Utc);
        var booker = await seed.Db.Guests.SingleAsync(g => g.Id == seed.GuestId);
        booker.MarketingConsent = true;
        booker.MarketingConsentDate = grantedAt;
        await seed.Db.SaveChangesAsync();
        var svc = NewServiceWithVersions(seed.Db, new DateTimeOffset(2026, 10, 1, 9, 30, 0, TimeSpan.Zero));
        var token = await svc.CreateSessionAsync(seed.BookingId, seed.OrgId);

        var result = await svc.SubmitAsync(token, BuildValidSubmitRequest());

        Assert.True(result.Success);
        var guest = await seed.Db.Guests.AsNoTracking().SingleAsync(g => g.Id == seed.GuestId);
        Assert.True(guest.MarketingConsent);
        Assert.Equal(grantedAt, guest.MarketingConsentDate);
        Assert.DoesNotContain(await seed.Db.GuestConsentRecords.ToListAsync(), r => r.Purpose == GuestConsentPurpose.Marketing);
    }

    /// <summary>
    /// Privacy proof (NF-05, Q1-05): the per-channel consent is recorded only for the channels the guest ticked, never implied
    /// by the other channel or by the legacy box, with the time, the text version and the IP as proof; it is not confirmed (no
    /// marketing send before the double opt-in) and it does not set the guest flag the campaigns read.
    /// </summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Submit_PerChannelConsent_RecordsOnlyTheChannelsTheGuestTickedAndNothingIsConfirmed(bool email, bool whatsApp)
    {
        await using var seed = await SeedAsync();
        var now = new DateTimeOffset(2026, 10, 1, 9, 30, 0, TimeSpan.Zero);
        var svc = NewServiceWithVersions(seed.Db, now);
        var token = await svc.CreateSessionAsync(seed.BookingId, seed.OrgId);
        var request = BuildValidSubmitRequest();
        request.MarketingConsentEmail = email;
        request.MarketingConsentWhatsApp = whatsApp;
        request.MarketingEmail = "  Marketing.Luigi@Example.IT ";
        request.ConsentIpAddress = "203.0.113.7";

        var result = await svc.SubmitAsync(token, request);

        Assert.True(result.Success);
        var record = await seed.Db.MarketingConsentRecords.AsNoTracking().SingleAsync();
        Assert.Equal((email, whatsApp, false), (record.ConsentEmail, record.ConsentWhatsApp, record.EmailConfirmed));
        Assert.Equal(
            (email ? "marketing.luigi@example.it" : null, "marketing-v2", now.UtcDateTime, "203.0.113.7"),
            (record.MarketingEmail, record.ConsentTextVersion, record.ConsentTimestamp, record.IpAddress));
        Assert.Equal((seed.OrgId, seed.BookingId, seed.GuestId), (record.OrgId, record.BookingId, record.GuestId));
        var guest = await seed.Db.Guests.AsNoTracking().SingleAsync(g => g.Id == seed.GuestId);
        Assert.False(guest.MarketingConsent);
        Assert.DoesNotContain(await seed.Db.GuestConsentRecords.ToListAsync(), r => r.Purpose == GuestConsentPurpose.Marketing);
    }

    [Fact]
    public async Task Submit_WhatsAppOnly_NeedsNoAddressAndCompletesTheCheckIn()
    {
        await using var seed = await SeedAsync();
        var svc = NewServiceWithVersions(seed.Db, DateTimeOffset.UtcNow);
        var token = await svc.CreateSessionAsync(seed.BookingId, seed.OrgId);
        var request = BuildValidSubmitRequest();
        request.MarketingConsentWhatsApp = true;
        request.MarketingEmail = null;

        var result = await svc.SubmitAsync(token, request);

        Assert.True(result.Success);
        var record = await seed.Db.MarketingConsentRecords.AsNoTracking().SingleAsync();
        Assert.Equal((true, false, (string?)null), (record.ConsentWhatsApp, record.EmailConfirmed, record.MarketingEmail));
    }

    [Fact]
    public async Task Submit_LegacyBoxOnly_KeepsTheGuestConsentAndRecordsNoChannel()
    {
        await using var seed = await SeedAsync();
        var svc = NewServiceWithVersions(seed.Db, new DateTimeOffset(2026, 10, 1, 9, 30, 0, TimeSpan.Zero));
        var token = await svc.CreateSessionAsync(seed.BookingId, seed.OrgId);
        var request = BuildValidSubmitRequest();
        request.MarketingConsent = true;
        request.MarketingEmail = "luigi@example.it";

        var result = await svc.SubmitAsync(token, request);

        Assert.True(result.Success);
        Assert.Empty(await seed.Db.MarketingConsentRecords.ToListAsync());
        Assert.True((await seed.Db.Guests.AsNoTracking().SingleAsync(g => g.Id == seed.GuestId)).MarketingConsent);
        Assert.Contains(await seed.Db.GuestConsentRecords.ToListAsync(), r => r.Purpose == GuestConsentPurpose.Marketing);
    }

    [Fact]
    public async Task Submit_NoChannelTicked_IgnoresTheMarketingEmailAndCompletesTheCheckIn()
    {
        await using var seed = await SeedAsync();
        var svc = NewServiceWithVersions(seed.Db, DateTimeOffset.UtcNow);
        var token = await svc.CreateSessionAsync(seed.BookingId, seed.OrgId);
        var request = BuildValidSubmitRequest();
        request.MarketingEmail = "typed-then-unticked";

        var result = await svc.SubmitAsync(token, request);

        Assert.True(result.Success);
        Assert.Empty(await seed.Db.MarketingConsentRecords.ToListAsync());
    }

    [Theory]
    [InlineData(null, CheckInValidationKeys.MarketingEmailRequired)]
    [InlineData("   ", CheckInValidationKeys.MarketingEmailRequired)]
    [InlineData("not-an-email", CheckInValidationKeys.MarketingEmailInvalid)]
    public async Task Submit_ChannelTickedWithoutAUsableMarketingEmail_ReturnsTheEmailErrorAndSavesNothing(string? email, string key)
    {
        await using var seed = await SeedAsync();
        var svc = NewServiceWithVersions(seed.Db, DateTimeOffset.UtcNow);
        var token = await svc.CreateSessionAsync(seed.BookingId, seed.OrgId);
        var request = BuildValidSubmitRequest();
        request.MarketingConsentEmail = true;
        request.MarketingEmail = email;

        var result = await svc.SubmitAsync(token, request);

        Assert.False(result.Success);
        AssertSingleError(result, null, nameof(GuestCheckInSubmitRequest.MarketingEmail), key);
        Assert.Empty(await seed.Db.MarketingConsentRecords.ToListAsync());
        Assert.Equal(GuestCheckInSessionStatus.InCompilazione, (await seed.Db.GuestCheckInSessions.SingleAsync()).Status);
    }

    [Fact]
    public async Task Submit_ChannelsTickedWithoutAVersionedText_ReturnsUnavailableOnEachTickedFieldAndSavesNothing()
    {
        await using var seed = await SeedAsync();
        var svc = new GuestCheckInService(seed.Db, NullLogger<GuestCheckInService>.Instance, configuration: CommercialTestWorkspace.Configuration);
        var token = await svc.CreateSessionAsync(seed.BookingId, seed.OrgId);
        var request = BuildValidSubmitRequest();
        request.MarketingConsentEmail = true;
        request.MarketingConsentWhatsApp = true;
        request.MarketingEmail = "luigi@example.it";

        var result = await svc.SubmitAsync(token, request);

        Assert.False(result.Success);
        Assert.Equal(
            [
                (nameof(GuestCheckInSubmitRequest.MarketingConsentEmail), CheckInValidationKeys.MarketingConsentUnavailable),
                (nameof(GuestCheckInSubmitRequest.MarketingConsentWhatsApp), CheckInValidationKeys.MarketingConsentUnavailable),
            ],
            result.ValidationErrors.Select(e => (e.Field, e.MessageKey)));
        Assert.Empty(await seed.Db.MarketingConsentRecords.ToListAsync());
    }

    [Fact]
    public async Task Submit_ChannelTickedByAMinorBooker_ReturnsTheMinorErrorOnTheChannelAndSavesNothing()
    {
        await using var seed = await SeedAsync();
        var svc = NewServiceWithVersions(seed.Db, new DateTimeOffset(2026, 10, 1, 9, 30, 0, TimeSpan.Zero));
        var token = await svc.CreateSessionAsync(seed.BookingId, seed.OrgId);
        var request = BuildValidSubmitRequest(dateOfBirth: new DateTime(2008, 10, 2, 0, 0, 0, DateTimeKind.Utc));
        request.MarketingConsentEmail = true;
        request.MarketingEmail = "luigi@example.it";

        var result = await svc.SubmitAsync(token, request);

        Assert.False(result.Success);
        AssertSingleError(result, null, nameof(GuestCheckInSubmitRequest.MarketingConsentEmail), CheckInValidationKeys.MarketingConsentMinor);
        Assert.Empty(await seed.Db.MarketingConsentRecords.ToListAsync());

        var adult = BuildValidSubmitRequest(dateOfBirth: new DateTime(2008, 10, 1, 0, 0, 0, DateTimeKind.Utc));
        adult.MarketingConsentEmail = true;
        adult.MarketingEmail = "luigi@example.it";
        Assert.True((await svc.SubmitAsync(token, adult)).Success);
        Assert.Single(await seed.Db.MarketingConsentRecords.ToListAsync());
    }

    [Theory]
    [InlineData("mario.rossi@example.it", "mario.rossi@example.it")]
    [InlineData("  Mario.Rossi@Example.IT ", "mario.rossi@example.it")]
    [InlineData("mario+offerte@example.co.uk", "mario+offerte@example.co.uk")]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData("mario", null)]
    [InlineData("mario@", null)]
    [InlineData("@example.it", null)]
    [InlineData("mario@example", null)]
    [InlineData("Mario Rossi <mario@example.it>", null)]
    [InlineData("mario rossi@example.it", null)]
    [InlineData("mario@example.it, anna@example.it", null)]
    public void NormalizeMarketingEmail_Value_IsTrimmedLowercaseOrNullWhenNotAPlainAddress(string? value, string? expected)
    {
        Assert.Equal(expected, GuestCheckInService.NormalizeMarketingEmail(value));
    }

    [Fact]
    public void NormalizeMarketingEmail_LongerThanTheColumn_IsNull()
    {
        var atTheLimit = new string('a', 255 - "@example.it".Length) + "@example.it";

        Assert.Equal(atTheLimit, GuestCheckInService.NormalizeMarketingEmail(atTheLimit));
        Assert.Null(GuestCheckInService.NormalizeMarketingEmail("a" + atTheLimit));
    }

    [Fact]
    public async Task GetPublicView_VersionsConfigured_ExposesThemToThePortal()
    {
        await using var seed = await SeedAsync();
        var svc = NewServiceWithVersions(seed.Db, DateTimeOffset.UtcNow);
        var token = await svc.CreateSessionAsync(seed.BookingId, seed.OrgId);

        var view = await svc.GetPublicViewAsync(token);

        Assert.Equal(("notice-v3", "marketing-v2"), (view!.PrivacyNoticeVersion, view.MarketingConsentVersion));
    }

    private static GuestCheckInService NewServiceWithVersions(AppDbContext db, DateTimeOffset now) =>
        new(
            db,
            NullLogger<GuestCheckInService>.Instance,
            timeProvider: new FixedTimeProvider(now),
            configuration: CommercialTestWorkspace.Configuration,
            gdprOptions: Options.Create(new GdprOptions { PrivacyNoticeVersion = " notice-v3 ", MarketingConsentVersion = "marketing-v2" }));

    [Fact]
    public async Task Submit_MissingGender_ReturnsFieldRequiredForGender()
    {
        await using var seed = await SeedAsync();
        var svc = new GuestCheckInService(seed.Db, NullLogger<GuestCheckInService>.Instance, configuration: CommercialTestWorkspace.Configuration);
        var token = await svc.CreateSessionAsync(seed.BookingId, seed.OrgId);
        var request = BuildValidSubmitRequest(gender: null);

        var result = await svc.SubmitAsync(token, request);

        Assert.False(result.Success);
        AssertSingleError(result, 0, nameof(StayGuestInput.Gender), CheckInValidationKeys.FieldRequired);
    }

    [Fact]
    public async Task Submit_GenderOther_ReturnsGenderInvalidWithoutCompletingSession()
    {
        await using var seed = await SeedAsync();
        var svc = new GuestCheckInService(seed.Db, NullLogger<GuestCheckInService>.Instance, configuration: CommercialTestWorkspace.Configuration);
        var token = await svc.CreateSessionAsync(seed.BookingId, seed.OrgId);
        var request = BuildValidSubmitRequest(gender: Gender.Other);

        var result = await svc.SubmitAsync(token, request);

        Assert.False(result.Success);
        AssertSingleError(result, 0, nameof(StayGuestInput.Gender), CheckInValidationKeys.GenderInvalid);
        var session = await seed.Db.GuestCheckInSessions.FirstAsync();
        Assert.Equal(GuestCheckInSessionStatus.InCompilazione, session.Status);
        var guest = await seed.Db.Guests.FindAsync(seed.GuestId);
        Assert.Null(guest!.Gender);
    }

    [Fact]
    public async Task GetPublicView_OpenSession_ReturnsContextWithMaskedDocumentNumber()
    {
        await using var seed = await SeedAsync();
        var guest = await seed.Db.Guests.FindAsync(seed.GuestId);
        guest!.DocumentNumber = "YA1234567";
        guest.Gender = Gender.Female;
        await seed.Db.SaveChangesAsync();
        var svc = new GuestCheckInService(seed.Db, NullLogger<GuestCheckInService>.Instance, configuration: CommercialTestWorkspace.Configuration);
        var token = await svc.CreateSessionAsync(seed.BookingId, seed.OrgId);

        var view = await svc.GetPublicViewAsync(token);

        Assert.NotNull(view);
        Assert.False(view.IsCompleted);
        Assert.Equal(GuestCheckInSessionStatus.InCompilazione, view.Status);
        Assert.Equal("Test Property", view.PropertyName);
        Assert.Equal(1, view.DeclaredGuests);
        Assert.NotNull(view.Guests);
        var prefill = Assert.Single(view.Guests);
        Assert.Equal(StayGuestType.SingleGuest, prefill.Type);
        Assert.Equal("Mario", prefill.FirstName);
        Assert.Equal(Gender.Female, prefill.Gender);
        Assert.Equal("*****567", prefill.DocumentNumberMasked);
        Assert.NotNull(view.AvailableCodeTables);
        Assert.Empty(view.AvailableCodeTables);
    }

    [Fact]
    public async Task GetPublicView_CompletedSession_ReturnsOnlyCompletedStatus()
    {
        await using var seed = await SeedAsync();
        var svc = new GuestCheckInService(seed.Db, NullLogger<GuestCheckInService>.Instance, configuration: CommercialTestWorkspace.Configuration);
        var token = await svc.CreateSessionAsync(seed.BookingId, seed.OrgId);
        var submit = await svc.SubmitAsync(token, BuildValidSubmitRequest());
        Assert.True(submit.Success);

        var view = await svc.GetPublicViewAsync(token);

        Assert.NotNull(view);
        Assert.True(view.IsCompleted);
        Assert.Equal(GuestCheckInSessionStatus.Completo, view.Status);
        Assert.Null(view.SessionId);
        Assert.Null(view.PropertyName);
        Assert.Null(view.CheckInDate);
        Assert.Null(view.CheckOutDate);
        Assert.Null(view.Guests);
    }

    [Fact]
    public async Task GetPublicView_ExpiredToken_ReturnsNull()
    {
        await using var seed = await SeedAsync();
        var svc = new GuestCheckInService(seed.Db, NullLogger<GuestCheckInService>.Instance, configuration: CommercialTestWorkspace.Configuration);
        var token = await svc.CreateSessionAsync(seed.BookingId, seed.OrgId);
        var session = await seed.Db.GuestCheckInSessions.FirstAsync();
        session.ExpiresAt = DateTime.UtcNow.AddMinutes(-1);
        await seed.Db.SaveChangesAsync();

        var view = await svc.GetPublicViewAsync(token);

        Assert.Null(view);
    }

    [Theory]
    [InlineData("YA1234567", "*****567")]
    [InlineData("  CA12345AB ", "*****5AB")]
    [InlineData("AB1234", "*****234")]
    [InlineData("AB123", "*****")]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData(null, null)]
    public void MaskDocumentNumber_Value_HidesAllButLastCharacters(string? documentNumber, string? expected)
    {
        Assert.Equal(expected, GuestCheckInService.MaskDocumentNumber(documentNumber));
    }

    [Fact]
    public async Task RegenerateToken_ExpiresPreviousSession_ReturnsNewToken()
    {
        await using var seed = await SeedAsync();
        var svc = new GuestCheckInService(seed.Db, NullLogger<GuestCheckInService>.Instance, configuration: CommercialTestWorkspace.Configuration);
        var firstToken = await svc.CreateSessionAsync(seed.BookingId, seed.OrgId);

        var newToken = await svc.RegenerateTokenAsync(seed.BookingId, seed.OrgId);

        Assert.NotEqual(firstToken, newToken);
        var sessions = await seed.Db.GuestCheckInSessions.ToListAsync();
        Assert.Equal(2, sessions.Count);
        var expired = sessions.Single(s => s.Status == GuestCheckInSessionStatus.Scaduto);
        Assert.NotNull(expired);
    }

    [Fact]
    public async Task ExpireToken_ValidToken_MarksSessionExpired()
    {
        await using var seed = await SeedAsync();
        var svc = new GuestCheckInService(seed.Db, NullLogger<GuestCheckInService>.Instance, configuration: CommercialTestWorkspace.Configuration);
        var token = await svc.CreateSessionAsync(seed.BookingId, seed.OrgId);

        var pending = (await svc.GetSessionByTokenAsync(token))!;
        pending.EncryptedCheckInDocumentFront = [1, 2, 3];
        await seed.Db.SaveChangesAsync();

        await svc.ExpireTokenAsync(token);

        var session = await seed.Db.GuestCheckInSessions.SingleAsync();
        Assert.Equal(GuestCheckInSessionStatus.Scaduto, session.Status);
        Assert.Null(session.EncryptedCheckInDocumentFront);
    }

    [Fact]
    public async Task ExpireOtherActiveSessions_KeepsReplacementTokenActive()
    {
        await using var seed = await SeedAsync();
        var svc = new GuestCheckInService(seed.Db, NullLogger<GuestCheckInService>.Instance, configuration: CommercialTestWorkspace.Configuration);
        _ = await svc.CreateSessionAsync(seed.BookingId, seed.OrgId);
        var replacementToken = await svc.CreateSessionAsync(seed.BookingId, seed.OrgId);

        await svc.ExpireOtherActiveSessionsAsync(seed.BookingId, replacementToken);

        var replacement = await svc.GetSessionByTokenAsync(replacementToken);
        Assert.NotNull(replacement);

        var sessions = await seed.Db.GuestCheckInSessions.ToListAsync();
        Assert.Single(sessions, s => s.Status == GuestCheckInSessionStatus.Scaduto);
        Assert.Single(sessions, s => s.Status == GuestCheckInSessionStatus.InCompilazione);
    }

    [Fact]
    public async Task ExpireOtherActiveSessions_DoesNotExpireCompletedSession()
    {
        await using var seed = await SeedAsync();
        var svc = new GuestCheckInService(seed.Db, NullLogger<GuestCheckInService>.Instance, configuration: CommercialTestWorkspace.Configuration);
        var completedToken = await svc.CreateSessionAsync(seed.BookingId, seed.OrgId);
        _ = await svc.GetSessionByTokenAsync(completedToken);
        var submit = await svc.SubmitAsync(completedToken, BuildValidSubmitRequest());
        Assert.True(submit.Success);

        var replacementToken = await svc.CreateSessionAsync(seed.BookingId, seed.OrgId);
        await svc.ExpireOtherActiveSessionsAsync(seed.BookingId, replacementToken);

        var sessions = await seed.Db.GuestCheckInSessions.ToListAsync();
        Assert.Single(sessions, s => s.Status == GuestCheckInSessionStatus.Completo);
        Assert.Single(sessions, s => s.Status == GuestCheckInSessionStatus.Inviato);
    }

    [Fact]
    public async Task GetPublicView_TicinoProperty_AsksTheFieldsOfThePoliceFileAndThePlate_OtherPropertiesNot()
    {
        await using var ticino = await SeedTicinoAsync(capacity: 2);
        await using var rome = await SeedAsync(capacity: 2);
        var ticinoService = new GuestCheckInService(ticino.Db, NullLogger<GuestCheckInService>.Instance, configuration: CommercialTestWorkspace.Configuration);
        var romeService = new GuestCheckInService(rome.Db, NullLogger<GuestCheckInService>.Instance, configuration: CommercialTestWorkspace.Configuration);

        var ticinoView = await ticinoService.GetPublicViewAsync(await ticinoService.CreateSessionAsync(ticino.BookingId, ticino.OrgId));
        var romeView = await romeService.GetPublicViewAsync(await romeService.CreateSessionAsync(rome.BookingId, rome.OrgId));

        Assert.NotNull(ticinoView);
        Assert.True(ticinoView.AskVehiclePlate);
        Assert.Equal(TicinoCheckInFields.Required, ticinoView.RequiredGuestFields);
        Assert.NotNull(romeView);
        Assert.False(romeView.AskVehiclePlate);
        Assert.Empty(romeView.RequiredGuestFields!);
    }

    [Fact]
    public async Task Submit_Ticino_TheSecondAdultNeedsADocument_ThenTheDocumentTheHomeAndThePlateAreSaved()
    {
        await using var seed = await SeedTicinoAsync(capacity: 3);
        var svc = new GuestCheckInService(seed.Db, NullLogger<GuestCheckInService>.Instance, configuration: CommercialTestWorkspace.Configuration);
        var token = await svc.CreateSessionAsync(seed.BookingId, seed.OrgId);
        var child = Member("Luca", dateOfBirth: new DateTime(2019, 6, 1, 0, 0, 0, DateTimeKind.Utc));

        var refused = await svc.SubmitAsync(token, new GuestCheckInSubmitRequest { Guests = [TicinoHead("Via Test Nassa 15"), Member("Anna"), child] });

        Assert.False(refused.Success);
        Assert.Equal(["1.DocumentType", "1.DocumentNumber"], refused.ValidationErrors.Select(e => $"{e.Index}.{e.Field}"));
        Assert.Empty(seed.Db.StayGuests);

        var saved = await svc.SubmitAsync(token, new GuestCheckInSubmitRequest
        {
            Guests = [TicinoHead("Via Test Nassa 15"), Member("Anna", documentNumber: "AB1234567"), child],
            VehiclePlate = " ti 123 456 ",
        });

        Assert.True(saved.Success, string.Join(", ", saved.ValidationErrors.Select(e => $"{e.Index}.{e.Field}")));
        var rows = await seed.Db.StayGuests.AsNoTracking().OrderBy(s => s.Position).ToListAsync();
        Assert.Equal(
            ("Via Test Nassa 15", "CH-6900", "Bellinzona"),
            (rows[0].ResidenceStreet, rows[0].ResidencePostalCode, rows[0].ResidenceCityName));
        Assert.Equal((GuestDocumentType.Passport, "AB1234567"), (rows[1].DocumentType!.Value, rows[1].DocumentNumber));
        Assert.Null(rows[2].DocumentType);
        Assert.Equal(string.Empty, rows[2].DocumentNumber);
        Assert.Equal("TI123456", (await seed.Db.Bookings.AsNoTracking().SingleAsync(b => b.Id == seed.BookingId)).VehiclePlate);
    }

    [Fact]
    public async Task GetPublicView_SwissPropertyOutsideTicino_AsksTheHomeOfTheGuestsAndNoPlate()
    {
        await using var seed = await SeedSwissAsync(capacity: 2);
        var svc = new GuestCheckInService(seed.Db, NullLogger<GuestCheckInService>.Instance, configuration: CommercialTestWorkspace.Configuration);

        var view = await svc.GetPublicViewAsync(await svc.CreateSessionAsync(seed.BookingId, seed.OrgId));

        Assert.NotNull(view);
        Assert.False(view.AskVehiclePlate);
        Assert.Equal(TicinoCheckInFields.SwissHome, view.RequiredGuestFields);
    }

    [Fact]
    public async Task Submit_SwissStay_NeedsNeitherSexNorPlaceOfBirthNorPlaceOfIssue()
    {
        await using var seed = await SeedSwissAsync(capacity: 1);
        var svc = new GuestCheckInService(seed.Db, NullLogger<GuestCheckInService>.Instance, configuration: CommercialTestWorkspace.Configuration);
        var token = await svc.CreateSessionAsync(seed.BookingId, seed.OrgId);

        var result = await svc.SubmitAsync(token, new GuestCheckInSubmitRequest { Guests = [SwissGuest()] });

        Assert.True(result.Success, string.Join(", ", result.ValidationErrors.Select(e => $"{e.Index}.{e.Field}")));
        var row = await seed.Db.StayGuests.AsNoTracking().SingleAsync();
        Assert.Null(row.Gender);
        Assert.Null(row.BornInItaly);
        Assert.Equal((GuestDocumentType.IdentityCard, "CA1234567"), (row.DocumentType!.Value, row.DocumentNumber));
    }

    [Fact]
    public async Task Submit_ItalianStay_StillNeedsSexPlaceOfBirthAndPlaceOfIssue()
    {
        await using var seed = await SeedAsync();
        var svc = new GuestCheckInService(seed.Db, NullLogger<GuestCheckInService>.Instance, configuration: CommercialTestWorkspace.Configuration);
        var token = await svc.CreateSessionAsync(seed.BookingId, seed.OrgId);

        var result = await svc.SubmitAsync(token, new GuestCheckInSubmitRequest { Guests = [SwissGuest()] });

        Assert.False(result.Success);
        Assert.Equal(
            ["0.Gender", "0.BornInItaly", "0.DocumentIssuePlaceName"],
            result.ValidationErrors.Select(e => $"{e.Index}.{e.Field}"));
    }

    [Fact]
    public async Task Submit_AnInvalidPlate_IsAFieldErrorAndNothingIsSaved()
    {
        await using var seed = await SeedTicinoAsync(capacity: 1);
        var svc = new GuestCheckInService(seed.Db, NullLogger<GuestCheckInService>.Instance, configuration: CommercialTestWorkspace.Configuration);
        var token = await svc.CreateSessionAsync(seed.BookingId, seed.OrgId);
        var request = BuildValidSubmitRequest();
        request.VehiclePlate = "TI 12/34";

        var result = await svc.SubmitAsync(token, request);

        AssertSingleError(result, null, StayGuestService.VehiclePlateField, CheckInValidationKeys.VehiclePlateInvalid);
        Assert.Empty(seed.Db.StayGuests);
        Assert.Null((await seed.Db.Bookings.AsNoTracking().SingleAsync()).VehiclePlate);
    }

    [Fact]
    public async Task StayGuestSwissFields_NoPersonalDataInLogs_Test()
    {
        await using var seed = await SeedTicinoAsync(capacity: 2);
        var logger = new CapturingLogger<GuestCheckInService>();
        var svc = new GuestCheckInService(seed.Db, logger, configuration: CommercialTestWorkspace.Configuration);
        var token = await svc.CreateSessionAsync(seed.BookingId, seed.OrgId);

        var result = await svc.SubmitAsync(token, new GuestCheckInSubmitRequest
        {
            Guests = [TicinoHead("Via Test Nassa 15"), Member("Anna", documentNumber: "AB1234567")],
            VehiclePlate = "TITEST99",
        });

        Assert.True(result.Success, string.Join(", ", result.ValidationErrors.Select(e => $"{e.Index}.{e.Field}")));
        Assert.NotEmpty(logger.Entries);
        foreach (var personal in new[] { "Via Test Nassa", "CH-6900", "Bellinzona", "TITEST99", "AB1234567" })
            Assert.DoesNotContain(personal, logger.AllOutput, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void StayGuestSwissFields_AreEncryptedAtRest_LikeTheDocument()
    {
        using var db = new AppDbContext(
            new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options,
            tenantContext: null,
            EncryptionProvider);
        (Type Entity, string Property, string Value)[] columns =
        [
            (typeof(StayGuest), nameof(StayGuest.ResidenceStreet), "Via Test Nassa 15"),
            (typeof(StayGuest), nameof(StayGuest.ResidencePostalCode), "CH-6900"),
            (typeof(StayGuest), nameof(StayGuest.ResidenceCityName), "Bellinzona"),
            (typeof(Booking), nameof(Booking.VehiclePlate), "TITEST99"),
        ];

        foreach (var (entity, property, value) in columns)
        {
            var column = db.Model.FindEntityType(entity)!.FindProperty(property)!;
            var converter = Assert.IsType<EncryptedStringConverter>(column.GetValueConverter());
            Assert.Null(column.GetMaxLength());

            var stored = (string)converter.ConvertToProvider(value)!;
            Assert.StartsWith(EncryptedColumns.ProtectedPayloadPrefix, stored, StringComparison.Ordinal);
            Assert.NotEqual(value, stored);
            Assert.Equal(value, converter.ConvertFromProvider(stored));
            Assert.Contains(EncryptedColumns.All, c => c.EntityType == entity && c.Property == property && c.Purpose == EncryptedColumns.GuestDocumentPurpose);
        }
    }

    [Fact]
    public async Task StayGuestSwissFields_AreErasedWithTheGuestsOfTheStay()
    {
        await using var seed = await SeedTicinoAsync(capacity: 1);
        var booking = await seed.Db.Bookings.SingleAsync();
        booking.VehiclePlate = "TITEST99";
        seed.Db.StayGuests.Add(new StayGuest
        {
            BookingId = booking.Id,
            OrgId = booking.OrgId,
            Position = 0,
            FirstName = "Test",
            LastName = "Bernasconi",
            ResidenceStreet = "Via Test Nassa 15",
            ResidencePostalCode = "CH-6900",
            ResidenceCityName = "Bellinzona",
        });
        await seed.Db.SaveChangesAsync();
        var eraser = new GuestDataEraser(seed.Db, Mock.Of<IFileStorage>(), NullLogger<GuestDataEraser>.Instance);

        await eraser.AnonymizeStayGuestsOfBookingsAsync([booking.Id], DateTime.UtcNow, CancellationToken.None);
        await seed.Db.SaveChangesAsync();

        var row = await seed.Db.StayGuests.AsNoTracking().SingleAsync();
        Assert.Null(row.ResidenceStreet);
        Assert.Null(row.ResidencePostalCode);
        Assert.Null(row.ResidenceCityName);
        Assert.Null((await seed.Db.Bookings.AsNoTracking().SingleAsync()).VehiclePlate);
    }

    private static readonly IDataProtectionProvider EncryptionProvider = TestDataProtection.Shared;

    private static async Task<Seed> SeedTicinoAsync(int capacity)
    {
        var seed = await SeedAsync(capacity);
        var property = await seed.Db.Properties.SingleAsync();
        property.Country = "CH";
        property.City = "Lugano";
        property.PostalCode = "6900";
        property.SwissMunicipalityCode = "5192";
        if (!await seed.Db.SwissMunicipalities.AnyAsync(m => m.MunicipalityCode == "5192"))
            seed.Db.SwissMunicipalities.Add(new SwissMunicipality { MunicipalityCode = "5192", CantonCode = "TI", OfficialName = "Lugano (TEST)" });
        await seed.Db.SaveChangesAsync();
        return seed;
    }

    private static async Task<Seed> SeedSwissAsync(int capacity)
    {
        var seed = await SeedAsync(capacity);
        var property = await seed.Db.Properties.SingleAsync();
        property.Country = "CH";
        property.City = "Zürich";
        property.PostalCode = "8001";
        property.SwissMunicipalityCode = "261";
        if (!await seed.Db.SwissMunicipalities.AnyAsync(m => m.MunicipalityCode == "261"))
            seed.Db.SwissMunicipalities.Add(new SwissMunicipality { MunicipalityCode = "261", CantonCode = "ZH", OfficialName = "Zürich (TEST)" });
        await seed.Db.SaveChangesAsync();
        return seed;
    }

    private static StayGuestInput SwissGuest() => new()
    {
        Type = "SingleGuest",
        FirstName = "Mario",
        LastName = "Rossi",
        DateOfBirth = new DateTime(1990, 5, 15, 0, 0, 0, DateTimeKind.Utc),
        CitizenshipName = "Italia",
        DocumentType = "IdentityCard",
        DocumentNumber = "CA1234567",
    };

    private static StayGuestInput TicinoHead(string? street) => new()
    {
        Type = "HeadOfFamily",
        FirstName = "Mario",
        LastName = "Rossi",
        DateOfBirth = new DateTime(1990, 5, 15, 0, 0, 0, DateTimeKind.Utc),
        Gender = Gender.Male,
        BornInItaly = true,
        BirthComuneName = "Roma",
        BirthProvince = "rm",
        CitizenshipName = "Italia",
        DocumentType = "Passport",
        DocumentNumber = "YA1234567",
        DocumentIssuePlaceName = "Roma",
        ResidenceStreet = street,
        ResidencePostalCode = street is null ? null : " ch-6900 ",
        ResidenceCityName = street is null ? null : "Bellinzona",
    };

    private static async Task<Guid> AddBookingSharingGuestAsync(AppDbContext db, Guid guestId)
    {
        var orgId = Guid.NewGuid();
        var propertyId = Guid.NewGuid();
        var bookingId = Guid.NewGuid();

        db.Properties.Add(new Property
        {
            Id = propertyId,
            OrgId = orgId,
            OwnerId = "owner-shared",
            Name = "Shared Guest Property",
            Address = "Via Milano 1",
            City = "Milano",
            PostalCode = "20100",
            NightlyRate = 120m,
            IsActive = true,
        });

        db.Bookings.Add(new Booking
        {
            Id = bookingId,
            PropertyId = propertyId,
            GuestId = guestId,
            OrgId = orgId,
            CheckInDate = TimeProvider.System.TodayInRome().AddDays(10),
            CheckOutDate = TimeProvider.System.TodayInRome().AddDays(12),
            Status = BookingStatus.Confirmed,
            Source = BookingSource.Direct,
        });

        await db.SaveChangesAsync();
        return bookingId;
    }

    private static void AssertSingleError(GuestCheckInSubmitResult result, int? index, string field, string key)
    {
        var error = Assert.Single(result.ValidationErrors);
        Assert.Equal((index, field, key), (error.Index, error.Field, error.MessageKey));
    }

    private static GuestCheckInSubmitRequest BuildValidSubmitRequest(
        string type = "SingleGuest",
        string documentType = "Passport",
        string documentNumber = "YA1234567",
        Gender? gender = Gender.Male,
        DateTime? dateOfBirth = null) => new()
        {
            Guests =
        [
            new StayGuestInput
            {
                Type = type,
                FirstName = "Mario",
                LastName = "Rossi",
                DateOfBirth = dateOfBirth ?? new DateTime(1990, 5, 15, 0, 0, 0, DateTimeKind.Utc),
                Gender = gender,
                BornInItaly = true,
                BirthComuneName = "Roma",
                BirthProvince = "rm",
                CitizenshipName = "Italia",
                DocumentType = documentType,
                DocumentNumber = documentNumber,
                DocumentIssuePlaceName = "Roma",
            },
        ],
        };

    private static StayGuestInput Member(string firstName, string? documentNumber = null, DateTime? dateOfBirth = null, string type = "FamilyMember") => new()
    {
        Type = type,
        FirstName = firstName,
        LastName = "Verdi",
        DateOfBirth = dateOfBirth ?? new DateTime(1992, 1, 20, 0, 0, 0, DateTimeKind.Utc),
        Gender = Gender.Female,
        BornInItaly = false,
        BirthCountryName = "Francia",
        CitizenshipName = "Italia",
        DocumentType = documentNumber is null ? null : "Passport",
        DocumentNumber = documentNumber,
    };
}
