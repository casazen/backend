using Casazen.Core.GuestPortal;
using Casazen.Core.Exceptions;
using Casazen.Infrastructure.Events;
using Casazen.Infrastructure.GuestPortal;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Options;
using Casazen.Core.Regulatory;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Core.SiteDocuments;
using Casazen.Core.Suppliers;
using Casazen.Core.TouristTax;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Email.Templates;
using Microsoft.Extensions.Configuration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Casazen.Infrastructure.Services;

/// <summary>
/// Guest self check-in portal (US-020). Since CO-12 the guest registers every person staying (<see cref="StayGuest"/>):
/// the first one is the booker's registration, as before, and its data is also kept on the booker's <see cref="Guest"/>.
/// </summary>
public class GuestCheckInService(
    AppDbContext db,
    ILogger<GuestCheckInService> logger,
    IStayGuestService? stayGuestService = null,
    IAlloggiatiCodeTableService? codeTableService = null,
    IOptions<GuestCheckInOptions>? options = null,
    TimeProvider? timeProvider = null,
    IOptions<GdprOptions>? gdprOptions = null,
    IPushNotificationService? pushNotifications = null,
    ICrmContactService? crmContacts = null,
    IMarketingConfirmationService? marketingConfirmation = null,
    ICrmContactIndex? contactIndex = null,
    IOptions<CrmOptions>? crmOptions = null,
    IInvoiceDataService? invoiceDataService = null,
    ICheckInLinkDeliveryService? linkDeliveries = null,
    ITicinoNotificationService? ticinoNotifications = null,
    PortalCheckInSessions? portalSessions = null,
    IFeatureFlags? featureFlags = null,
    IConfiguration? configuration = null) : IGuestCheckInService
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    private readonly ITicinoNotificationService _ticino = ticinoNotifications ?? new TicinoNotificationService(db);

    // The answer to «Ti serve la fattura?» (FIS-01): the container gives the service that records its event; built by hand it records none.
    private readonly IInvoiceDataService _invoiceData = invoiceDataService ?? new InvoiceDataService(db, timeProvider: timeProvider);
    private readonly GuestCheckInOptions _options = options?.Value ?? new GuestCheckInOptions();
    private readonly GdprOptions _gdpr = gdprOptions?.Value ?? new GdprOptions();

    private string? PrivacyVersion => GdprOptions.Normalize(_gdpr.PrivacyNoticeVersion) ?? GdprOptions.Normalize(_options.PrivacyNoticeVersion);
    private string? MarketingVersion => GdprOptions.Normalize(_gdpr.MarketingConsentVersion) ?? GdprOptions.Normalize(_options.MarketingConsentVersion);
    private string? SoftOptInNoticeVersion => GdprOptions.Normalize(_gdpr.SoftOptInNoticeVersion);

    private CrmReachability Reachability => CrmReachability.For(featureFlags);

    private string? SoftOptInNoticeOf(Booking booking) =>
        Reachability.CheckInSoftOptIn && CrmContactRules.IsPurchase(booking.Status) ? SoftOptInNoticeVersion : null;

    private readonly IAlloggiatiCodeTableService _codeTables =
        codeTableService ?? new AlloggiatiCodeTableService(db, NullLogger<AlloggiatiCodeTableService>.Instance);

    private readonly IStayGuestService _stayGuests = stayGuestService
        ?? new StayGuestService(
            db,
            codeTableService ?? new AlloggiatiCodeTableService(db, NullLogger<AlloggiatiCodeTableService>.Instance),
            ticinoNotifications: ticinoNotifications);

    /// <summary>Attempts of <see cref="IssueLinkAsync"/> when another link of the booking is issued at the same time.</summary>
    private const int MaxIssueAttempts = 3;

    private const string DocumentNumberMask = "*****";
    private const int DocumentNumberVisibleChars = 3;
    private const int DocumentNumberMinLengthForVisibleChars = 6;

    private const int MarketingEmailMaxLength = 255;

    private static readonly GuestCheckInSessionStatus[] OpenLinkStatuses =
    [
        GuestCheckInSessionStatus.Inviato,
        GuestCheckInSessionStatus.InCompilazione,
    ];

    private static readonly GuestCheckInSessionStatus[] CompletedStatuses =
    [
        GuestCheckInSessionStatus.Completo,
        GuestCheckInSessionStatus.AlloggiatiInviato,
    ];

    public async Task<string> CreateSessionAsync(Guid bookingId, Guid orgId)
    {
        await MakeRoomForNewSentSessionAsync(bookingId);
        return (await AddSessionAsync(bookingId, orgId)).Token;
    }

    public async Task<IssuedCheckInLink> IssueLinkAsync(Guid bookingId, Guid orgId)
    {
        for (var attempt = 1; ; attempt++)
        {
            await ExpireOpenSessionsAsync(bookingId);
            try
            {
                return await AddSessionAsync(bookingId, orgId);
            }
            catch (DbUpdateException ex) when (
                attempt < MaxIssueAttempts &&
                ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
            {
                // Another link of the booking was issued at the same time (host and send job): this one replaces it.
                logger.LogInformation("Check-in link of booking {BookingId} issued concurrently, replacing it", bookingId);
            }
        }
    }

    public async Task<IssuedCheckInLink> ReissueLinkAsync(Guid bookingId, Guid orgId)
    {
        var now = UtcNow();
        var open = await db.GuestCheckInSessions
            .Where(s => s.BookingId == bookingId && s.OrgId == orgId && OpenLinkStatuses.Contains(s.Status) && s.ExpiresAt >= now)
            .ToListAsync();

        IssuedCheckInLink link;
        if (open.Count == 0)
        {
            link = await IssueLinkAsync(bookingId, orgId);
        }
        else
        {
            var kept = open
                .OrderByDescending(s => s.Status == GuestCheckInSessionStatus.InCompilazione)
                .ThenByDescending(s => s.CreatedAt)
                .First();

            link = RenewLink(kept, now);

            foreach (var other in open.Where(s => s.Id != kept.Id))
            {
                ClearScannedDocument(other);
                other.Status = GuestCheckInSessionStatus.Scaduto;
                other.UpdatedAt = now;
            }

            await db.SaveChangesAsync();
            logger.LogInformation("Check-in link of booking {BookingId} renewed on session {SessionId}", bookingId, kept.Id);
        }

        await EndLinkDeliveryAsync(orgId, bookingId, CheckInLinkEndReasons.LinkReplaced);
        return link;
    }

    public async Task<IssuedCheckInLink?> ResumeForReminderAsync(
        Guid bookingId, Guid orgId, bool documentCorrection, CancellationToken ct)
    {
        var booking = await db.Bookings.AsNoTracking().Include(b => b.Property)
            .SingleOrDefaultAsync(b => b.Id == bookingId && b.OrgId == orgId, ct);
        if (booking is null || booking.NoShowAt is not null || !IsBookingEligibleForPublicCheckIn(booking.Status)
            || RomeCalendar.DateInRome(booking.CheckOutDate) < _clock.TodayInRomeAsDateOnly()
            || await StayLifecycleService.IsAlloggiatiSentAsync(db, bookingId, ct))
            return null;

        var sessions = await db.GuestCheckInSessions.Where(s => s.BookingId == bookingId && s.OrgId == orgId)
            .OrderByDescending(s => s.CreatedAt).ToListAsync(ct);
        var now = UtcNow();
        if (sessions.Any(s => s.Status == GuestCheckInSessionStatus.AlloggiatiInviato
            || (s.ReminderSentAt is { } reminder && RomeCalendar.DateInRome(reminder) >= _clock.TodayInRomeAsDateOnly())))
            return null;

        if (documentCorrection && !GuestCheckInReminderActions.NeedsDocument(booking, await _stayGuests.GetForBookingAsync(booking, ct)))
            return null;

        var completed = sessions.FirstOrDefault(s => s.Status == GuestCheckInSessionStatus.Completo);
        var session = completed ?? sessions.FirstOrDefault(s => s.IsOpen) ?? sessions.FirstOrDefault();
        if (session?.Status == GuestCheckInSessionStatus.AlloggiatiInviato
            || (!documentCorrection && (session is null || completed is not null)))
            return null;

        if (session is null)
        {
            var link = await AddSessionAsync(bookingId, orgId);
            session = await db.GuestCheckInSessions.SingleAsync(s => s.Id == link.SessionId, ct);
            session.ReminderSentAt = now;
            await db.SaveChangesAsync(ct);
            await EndLinkDeliveryAsync(orgId, bookingId, CheckInLinkEndReasons.LinkReplaced);
            return link;
        }

        // Reuse the session so its language, consent, document checks and attempt count survive the reminder.
        var replaced = sessions.Where(s => s.Id != session.Id && s.IsOpen).ToList();
        foreach (var other in replaced)
        {
            ClearScannedDocument(other);
            other.Status = GuestCheckInSessionStatus.Scaduto;
            other.UpdatedAt = now;
        }
        if (replaced.Count > 0)
            await db.SaveChangesAsync(ct);

        var renewed = RenewLink(session, now);
        if (!session.IsOpen)
            session.Status = GuestCheckInSessionStatus.Inviato;
        session.ReminderSentAt = now;
        await db.SaveChangesAsync(ct);
        await EndLinkDeliveryAsync(orgId, bookingId, CheckInLinkEndReasons.LinkReplaced);
        return renewed;
    }

    private IssuedCheckInLink RenewLink(GuestCheckInSession session, DateTime now)
    {
        var token = GenerateToken();
        session.TokenHash = HashToken(token);
        session.ExpiresAt = now.Add(_options.SessionLifetime);
        session.SentAt = null;
        session.LinkEmailStatus = GuestCheckInLinkEmailStatus.NotRequested;
        session.LinkEmailError = null;
        session.UpdatedAt = now;
        return new IssuedCheckInLink(session.Id, token, session.ExpiresAt);
    }

    public async Task<int> ExpireStaleSessionsAsync(CancellationToken cancellationToken = default)
    {
        var now = UtcNow();
        var stale = await db.GuestCheckInSessions
            .Where(s => OpenLinkStatuses.Contains(s.Status) && s.ExpiresAt < now)
            .ToListAsync(cancellationToken);

        foreach (var session in stale)
        {
            ClearScannedDocument(session);
            session.Status = GuestCheckInSessionStatus.Scaduto;
            session.UpdatedAt = now;
        }

        if (stale.Count > 0)
        {
            await db.SaveChangesAsync(cancellationToken);
            logger.LogInformation("Expired {Count} guest check-in links past their validity", stale.Count);
        }

        return stale.Count;
    }

    public static string HashToken(string token) => ComputeSha256Hex(token);

    private async Task<IssuedCheckInLink> AddSessionAsync(Guid bookingId, Guid orgId)
    {
        var rawToken = GenerateToken();
        var now = UtcNow();

        var session = new GuestCheckInSession
        {
            BookingId = bookingId,
            OrgId = orgId,
            TokenHash = ComputeSha256Hex(rawToken),
            ExpiresAt = now.Add(_options.SessionLifetime),
            Status = GuestCheckInSessionStatus.Inviato,
            SentAt = null,
            LinkEmailStatus = GuestCheckInLinkEmailStatus.NotRequested,
            CreatedAt = now,
            UpdatedAt = now,
        };

        db.GuestCheckInSessions.Add(session);
        try
        {
            await db.SaveChangesAsync();
        }
        catch (DbUpdateException)
        {
            db.Entry(session).State = EntityState.Detached;
            throw;
        }

        logger.LogInformation("Created guest check-in session {SessionId} for booking {BookingId}", session.Id, bookingId);
        return new IssuedCheckInLink(session.Id, rawToken, session.ExpiresAt);
    }

    private DateTime UtcNow() => _clock.GetUtcNow().UtcDateTime;

    public async Task<GuestCheckInSession?> GetSessionByTokenAsync(string token)
    {
        var session = await GetUsableSessionByTokenAsync(token);

        if (session is null)
            return null;

        if (IsCompleted(session.Status))
            return null;

        return session;
    }

    public async Task<GuestCheckInSession?> GetCompletedSessionByTokenAsync(string token)
    {
        var session = await GetUsableSessionByTokenAsync(token);
        return session is not null && IsCompleted(session.Status) ? session : null;
    }

    public async Task<GuestCheckInPublicView?> GetPublicViewAsync(string token)
    {
        var session = await GetUsableSessionByTokenAsync(token);
        if (session is null)
            return null;

        var booking = session.Booking;
        var orgSlug = await GetOrgSlugAsync(booking.OrgId);

        if (IsCompleted(session.Status))
            return new GuestCheckInPublicView { Status = session.Status, IsCompleted = true, OrgSlug = orgSlug };

        var guests = await _stayGuests.GetForBookingAsync(booking);
        var tables = await _codeTables.GetStatusAsync();

        // Two booleans and nothing of the stored data: the link is anonymous, the fiscal code, the VAT number, the address and the PEC never leave.
        var invoice = await _invoiceData.GetAsync(booking.Id);
        var privacyNoticeOrgSlug = await db.OrgSiteDocuments
            .IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .Where(d => d.OrgId == booking.OrgId && d.Kind == OrgSiteDocumentKind.Privacy)
            .OrderByDescending(d => d.Version)
            .Select(d => d.WithdrawnAt == null ? d.Org.Slug : null)
            .FirstOrDefaultAsync();
        var inTicino = await _ticino.IsPropertyInTicinoAsync(booking.PropertyId);
        var identityRequested = await db.GuestCheckInSessions
            .IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .AnyAsync(s => s.BookingId == session.BookingId && s.OrgId == session.OrgId && s.Id != session.Id
                && CompletedStatuses.Contains(s.Status) && s.CreatedAt < session.CreatedAt);
        return new GuestCheckInPublicView
        {
            IdentityRequested = identityRequested,
            InvoiceRequested = invoice?.InvoiceRequested ?? false,
            HasInvoiceData = invoice?.HasRecipientData ?? false,
            Status = session.Status,
            OrgSlug = orgSlug,
            SessionId = session.Id,
            PropertyName = booking.Property.Name,
            CheckInDate = booking.CheckInDate,
            CheckOutDate = booking.CheckOutDate,
            DeclaredGuests = Math.Max(1, booking.NumberOfGuests),
            Guests = guests.Select(ToPrefill).ToList(),
            DocumentCorrectionNeeded = GuestCheckInReminderActions.NeedsDocument(booking, guests),
            AvailableCodeTables = tables.Where(t => t.RowCount > 0).Select(t => t.Table).ToList(),
            PrivacyNoticeVersion = PrivacyVersion,
            PrivacyNoticeOrgSlug = privacyNoticeOrgSlug,
            MarketingConsentVersion = MarketingVersion,
            SoftOptInNoticeVersion = SoftOptInNoticeOf(booking),

            // Data minimization (ADR-030-R1): the page asks a statistical field only where the region requires it, as the ISTAT region table says
            // (E21/F01/US01/T01): none for a comune that is not in the list, for a region without a row and for a row that is not verified. A property
            // in canton Ticino asks the fields of the police file too (NF-132): the document of every adult, the home and the plate; any other Swiss
            // property the home its registration reads, and never the Italian place of birth.
            RequiredGuestFields = TicinoCheckInFields.AskedOf(
                await RequiredGuestFieldsAsync(booking.Property.ComuneIstatCode), inTicino, FiscalDocumentRules.IsSwiss(booking.Property.Country)),
            AskVehiclePlate = inTicino,
            Language = session.Language,
        };
    }

    private async Task<string?> GetOrgSlugAsync(Guid orgId)
    {
        return await db.Orgs
            .IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .Where(o => o.Id == orgId)
            .Select(o => o.Slug)
            .FirstOrDefaultAsync();
    }

    /// <summary>The statistical fields the region of the property requires of its guests: the ones its row of the region table names, none otherwise.</summary>
    private async Task<IReadOnlyList<string>> RequiredGuestFieldsAsync(string? comuneIstatCode) =>
        IstatRegionResolver.RequiredFields((await IstatRegionService.FindForComuneAsync(db, comuneIstatCode, CancellationToken.None))?.Rule);

    public async Task<GuestCheckInLanguageOutcome> SetLanguageAsync(string token, string language)
    {
        var normalized = GuestLanguages.Normalize(language);
        if (normalized is null)
            return GuestCheckInLanguageOutcome.Unsupported;

        var session = await GetUsableSessionByTokenAsync(token);
        if (session is null)
            return GuestCheckInLanguageOutcome.NotFound;
        if (IsCompleted(session.Status))
            return GuestCheckInLanguageOutcome.Completed;

        if (session.Language != normalized)
        {
            session.Language = normalized;
            session.UpdatedAt = UtcNow();
            await db.SaveChangesAsync();
        }

        logger.LogInformation("Language of check-in session {SessionId} set to {Language}", session.Id, normalized);
        return GuestCheckInLanguageOutcome.Saved;
    }

    private static StayGuestPrefill ToPrefill(StayGuest guest) => new()
    {
        Type = guest.Type,
        FirstName = guest.FirstName,
        LastName = guest.LastName,
        Gender = guest.Gender,
        DateOfBirth = guest.DateOfBirth,
        BornInItaly = guest.BornInItaly,
        BirthComuneCode = guest.BirthComuneCode,
        BirthComuneName = guest.BirthComuneName,
        BirthProvince = guest.BirthProvince,
        BirthCountryCode = guest.BirthCountryCode,
        BirthCountryName = guest.BirthCountryName,
        CitizenshipCode = guest.CitizenshipCode,
        CitizenshipName = guest.CitizenshipName,
        DocumentType = guest.DocumentType,
        DocumentTypeCode = guest.DocumentTypeCode,
        DocumentNumberMasked = MaskDocumentNumber(guest.DocumentNumber),
        DocumentIssuePlaceCode = guest.DocumentIssuePlaceCode,
        DocumentIssuePlaceName = guest.DocumentIssuePlaceName,
        DocumentIssuedOn = guest.DocumentIssuedOn,
        DocumentExpiresOn = guest.DocumentExpiresOn,
        ResidenceInItaly = guest.ResidenceInItaly,
        ResidenceComuneCode = guest.ResidenceComuneCode,
        ResidenceComuneName = guest.ResidenceComuneName,
        ResidenceProvince = guest.ResidenceProvince,
        ResidenceCountryCode = guest.ResidenceCountryCode,
        ResidenceCountryName = guest.ResidenceCountryName,

        ResidenceStreet = guest.ResidenceStreet,
        ResidencePostalCode = guest.ResidencePostalCode,
        ResidenceCityName = guest.ResidenceCityName,
        TourismType = guest.TourismType,
        TravelWay = guest.TravelWay,
        EducationLevel = guest.EducationLevel,
    };

    public static string? MaskDocumentNumber(string? documentNumber)
    {
        var value = documentNumber?.Trim();
        if (string.IsNullOrEmpty(value))
            return null;

        var visible = value.Length >= DocumentNumberMinLengthForVisibleChars
            ? value[^DocumentNumberVisibleChars..]
            : string.Empty;
        return DocumentNumberMask + visible;
    }

    private static bool IsCompleted(GuestCheckInSessionStatus status) =>
        status is GuestCheckInSessionStatus.Completo or GuestCheckInSessionStatus.AlloggiatiInviato;

    private async Task<GuestCheckInSession?> GetUsableSessionByTokenAsync(string token)
    {
        var tokenHash = ComputeSha256Hex(token);
        var sessions = db.GuestCheckInSessions.Where(s => s.TokenHash == tokenHash);
        if (portalSessions is not null && PortalCheckInSessions.IsProof(token))
            sessions = await portalSessions.ResolveAsync(token);

        var session = await sessions
            .Include(s => s.Booking)
                .ThenInclude(b => b.Property)
            .Include(s => s.Booking)
                .ThenInclude(b => b.Guest)
            .FirstOrDefaultAsync();

        if (session is null)
            return null;

        if (session.ExpiresAt < UtcNow() || session.Status == GuestCheckInSessionStatus.Scaduto)
            return null;

        if (!IsBookingEligibleForPublicCheckIn(session.Booking.Status) ||
            !await CommercialModuleAccess.HasAsync(db, session.OrgId, "identification", configuration))
            return null;

        if (session.Status == GuestCheckInSessionStatus.Inviato)
        {
            session.Status = GuestCheckInSessionStatus.InCompilazione;
            session.UpdatedAt = UtcNow();
            await db.SaveChangesAsync();
        }

        return session;
    }

    public async Task<GuestCheckInSession?> GetSessionForBookingAsync(Guid bookingId)
    {
        return await db.GuestCheckInSessions
            .AsNoTracking()
            .Where(s => s.BookingId == bookingId)
            .OrderByDescending(s => CompletedStatuses.Contains(s.Status))
            .ThenByDescending(s => s.CreatedAt)
            .FirstOrDefaultAsync();
    }

    public async Task<bool> RequestInvoiceAsync(string token, GuestCheckInInvoice invoice, CancellationToken ct)
    {
        var session = await GetUsableSessionByTokenAsync(token);
        if (session is null)
            return false;
        if (invoice.NeedInvoice)
        {
            if (invoice.Data.HasContent)
                await _invoiceData.SaveAsync(session.BookingId, invoice.Data, InvoiceDataSource.CheckIn, save: false, ct: ct);
            await _invoiceData.MarkRequestedAsync(session.BookingId, true, save: false, ct: ct);
            await db.SaveChangesAsync(ct);
        }

        return true;
    }

    public async Task<GuestCheckInSubmitResult> SubmitAsync(string token, GuestCheckInSubmitRequest request)
    {
        var session = await GetUsableSessionByTokenAsync(token);
        if (session is null)
            return new GuestCheckInSubmitResult { Success = false };

        if (session.ReminderSentAt is not null
            && await StayLifecycleService.IsAlloggiatiSentAsync(db, session.BookingId, CancellationToken.None))
            return new GuestCheckInSubmitResult { Success = false };

        if (IsCompleted(session.Status))
            return new GuestCheckInSubmitResult { Success = false, Duplicate = true, SessionId = session.Id };

        var houseRulesVersion = PortalCheckInSessions.IsProof(token)
            ? GuestHouseGuide.RulesVersion(session.Booking.Property.HouseRules) : null;
        if (houseRulesVersion is not null && request.HouseRulesVersion != houseRulesVersion)
            throw new DomainConflictException("guest_house_rules_acknowledgement_required", "GuestHouseRulesAcknowledgementRequired");

        // The marketing consent is offered only with a versioned text (Gdpr:MarketingConsentVersion, CO-15). The per-channel
        // consent (NF-05) is checked here too, and its errors come with the ones of the guests: one answer, every error.
        var marketingVersion = MarketingVersion;
        var (consentErrors, marketingEmail) = ValidateMarketingConsent(request, marketingVersion);
        // Without the soft opt-in of the stay the page offers no objection: a value sent anyway is not read.
        var objection = request.MarketingObjection && Reachability.CheckInSoftOptIn;
        if (objection && ObjectionContradictsConsent(request, marketingEmail, session.Booking.Guest.Email))
            consentErrors.Add(new StayGuestFieldError(null, nameof(request.MarketingObjection), CheckInValidationKeys.MarketingObjectionConflict));
        var softOptInNotice = SoftOptInNoticeOf(session.Booking);
        string? softOptInEmail = null;
        if (softOptInNotice is not null && !objection && !string.IsNullOrWhiteSpace(request.SoftOptInEmail))
        {
            softOptInEmail = NormalizeMarketingEmail(request.SoftOptInEmail);
            if (softOptInEmail is null)
                consentErrors.Add(new StayGuestFieldError(null, nameof(request.SoftOptInEmail), CheckInValidationKeys.MarketingEmailInvalid));
        }

        // Every guest: kinds and order, document only for single guests and heads, shape of the codes.
        var guestErrors = (await _stayGuests.ValidateAsync(session.Booking, request.Guests)).ToList();
        if (request.PrivacyNoticeAcknowledged == false)
            guestErrors.Add(new(null, nameof(request.PrivacyNoticeAcknowledged), "CheckInPrivacyAcknowledgementRequired"));
        if (IdentityVerificationFlowService.VerifiedNumberMismatch(session, request.Guests) is { } mismatch)
            guestErrors.Add(new(mismatch, nameof(StayGuestInput.DocumentNumber), "CheckInVerifiedNumberMismatch"));
        var capacity = Math.Max(1, session.Booking.NumberOfGuests);
        if (request.Guests.Count > capacity)
            guestErrors.Add(new(null, nameof(request.Guests), "CheckInBookingCapacity", capacity));
        else if (request.Guests.Count < capacity)
            guestErrors.Add(new(null, nameof(request.Guests), "CheckInBookingGuestCount", capacity));
        if (!VehiclePlates.IsValid(VehiclePlates.Normalize(request.VehiclePlate)))
            guestErrors.Add(new(null, StayGuestService.VehiclePlateField, CheckInValidationKeys.VehiclePlateInvalid, VehiclePlates.MaxLength));
        if (guestErrors.Count == 0)
        {
            var roster = await _stayGuests.GetForBookingAsync(session.Booking);
            foreach (var booked in roster.Where(row => row.Position < capacity))
            {
                var entry = request.Guests.ElementAtOrDefault(booked.Position);
                if ((!string.IsNullOrWhiteSpace(booked.FirstName) && !CheckInGuestMatch.SameName(booked.FirstName, entry?.FirstName)) ||
                    (!string.IsNullOrWhiteSpace(booked.LastName) && !CheckInGuestMatch.SameName(booked.LastName, entry?.LastName)))
                    guestErrors.Add(new(booked.Position, nameof(StayGuestInput.FirstName), "CheckInBookedGuestMismatch"));
            }

            var withDocument = await GuestsWithDocumentAsync(session.Booking, request.Guests);
            var useAlloggiati = TouristTaxComune.IsItalianCountry(session.Booking.Property.Country);
            for (var i = 0; i < request.Guests.Count; i++)
            {
                var entry = request.Guests[i];
                if (useAlloggiati && Enum.TryParse<StayGuestType>(entry.Type?.Trim(), true, out var type)
                    && AlloggiatiRecordRules.RequiresDocument(type)
                    && AlloggiatiRecordRules.IsMinor(entry.DateOfBirth, session.Booking.CheckInDate) == true)
                    guestErrors.Add(new(i, nameof(entry.DateOfBirth), "CheckInAlloggiatiAdultRequired"));

                var number = AlloggiatiRecordRules.NormalizeDocumentNumber(entry.DocumentNumber);
                if (withDocument.Contains(i) && (number.Length < 4 || !number.Any(char.IsAsciiDigit)))
                    guestErrors.Add(new(i, nameof(entry.DocumentNumber), "CheckInDocumentNumberPlausibility"));
            }
        }
        if (consentErrors.Count + guestErrors.Count > 0)
            return new GuestCheckInSubmitResult { Success = false, ValidationErrors = [.. consentErrors, .. guestErrors] };

        // FIS-01 (E06/F02/US01/T03): the optional answer to «Ti serve la fattura?». No answer, or a «no», changes nothing and never blocks the check-in.
        // A «yes» with data is checked now, as a whole and before anything is written: a data that is not valid is a 422 that names the field and
        // leaves the check-in unsaved, so the guest corrects it and sends again.
        var invoice = request.Invoice is { NeedInvoice: true } answer ? answer : null;
        if (invoice is { Data.HasContent: true })
            await _invoiceData.EnsureValidAsync(session.BookingId, invoice.Data, InvoiceDataSource.CheckIn);

        var now = UtcNow();
        var guest = await EnsureBookingOwnsMutableGuestAsync(session, now);

        var saved = await _stayGuests.ReplaceAsync(
            session.Booking, request.Guests, StayGuestAuthor.GuestPortal, save: false, vehiclePlate: request.VehiclePlate);
        if (!saved.Success)
            return new GuestCheckInSubmitResult { Success = false, ValidationErrors = saved.Errors };

        CopyToBooker(saved.Guests[0], guest);

        RecordPrivacyChoices(guest, session.Booking, request, marketingVersion, marketingEmail, softOptInNotice, objection, now);
        guest.DataProcessingPurpose = "Alloggiati Web guest registration (TULPS Art. 109)";
        guest.UpdatedAt = now;

        if (invoice is not null)
        {
            if (invoice.Data.HasContent)
                await _invoiceData.SaveAsync(session.BookingId, invoice.Data, InvoiceDataSource.CheckIn, save: false);

            await _invoiceData.MarkRequestedAsync(session.BookingId, needInvoice: true, save: false);
        }

        ClearScannedDocument(session);
        session.Status = GuestCheckInSessionStatus.Completo;
        session.CompletedAt = now;
        session.AcceptedHouseRulesVersion = houseRulesVersion;
        session.UpdatedAt = now;
        DomainEventRecorder.Add(db, session.Booking.OrgId, DomainEventType.OnlineCheckInCompleted, session.BookingId,
            new { session.BookingId, session.Booking.PropertyId }, now, dedupKey: null);

        await db.SaveChangesAsync();

        logger.LogInformation(
            "Guest check-in submitted for session {SessionId}, booking {BookingId}: {GuestCount} guests",
            session.Id, session.BookingId, saved.Guests.Count);

        await RecordCrmConsentsAsync(session.Booking, guest, request, marketingVersion, marketingEmail, softOptInNotice, softOptInEmail, objection, now);

        PushToHosts(session);

        await EndLinkDeliveryAsync(session);

        return new GuestCheckInSubmitResult
        {
            Success = true,
            SessionId = session.Id,
            BookingId = session.BookingId,
            GuestId = guest.Id,
        };
    }

    /// <summary>
    /// Tells the hosts of the booking that the guest completed the online check-in: a push to their phones and, through the push
    /// decorator, the entry of the bell and the live message of the open web sessions (<c>docs/documentazione-tecnica.md#15-applicazione-mobile-e-notifiche</c>).
    /// The text names the property only, never the guest or what was typed. Best effort after the check-in is saved: whatever goes
    /// wrong here is logged and never fails the guest's submit.
    /// </summary>
    private void PushToHosts(GuestCheckInSession session)
    {
        if (pushNotifications is null)
            return;

        try
        {
            var booking = session.Booking;
            var push = EmailTemplates.GuestCheckInCompletedPush(EmailTemplates.DefaultCulture, booking.Property.Name);
            pushNotifications.Enqueue(
                PushDeliveryKeys.GuestCheckInCompleted(session.Id),
                PushAudience.BookingHosts(booking.Id),
                new PushNotificationPayload(
                    push.Title, push.Body, PushTypes.GuestCheckInCompleted, booking.Id, PushRoutes.Booking(booking.Id)));
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex, "Push about the check-in of session {SessionId}, booking {BookingId} could not be prepared", session.Id, session.BookingId);
        }
    }

    private async Task EndLinkDeliveryAsync(GuestCheckInSession session)
    {
        if (linkDeliveries is null)
            return;

        try
        {
            await linkDeliveries.EndAsync(session.OrgId, session.BookingId, CheckInLinkEndReasons.CheckInCompleted);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "The delivery of the link of session {SessionId}, booking {BookingId} could not be ended", session.Id, session.BookingId);
        }
    }

    /// <summary>
    /// The delivery of the link of a booking, if it had one that waited (E23/F01/US01/T01), ends because <paramref name="reason"/> (a link replaced the one it carried), and the host's «To do» to
    /// carry the link closes. Best effort after the link is saved: whatever goes wrong here is logged and never fails the new link.
    /// </summary>
    private async Task EndLinkDeliveryAsync(Guid orgId, Guid bookingId, string reason)
    {
        if (linkDeliveries is null)
            return;

        try
        {
            await linkDeliveries.EndAsync(orgId, bookingId, reason);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "The delivery of the link of booking {BookingId} could not be ended ({Reason})", bookingId, reason);
        }
    }

    public async Task<string> RegenerateTokenAsync(Guid bookingId, Guid orgId) =>
        (await IssueLinkAsync(bookingId, orgId)).Token;

    private void ClearScannedDocument(GuestCheckInSession session)
    {
        session.EncryptedCheckInDocumentFront = null;
        session.EncryptedCheckInDocumentBack = null;
        session.CheckInDocumentIsSingle = false;
        db.Entry(session).Property(s => s.CheckInDocumentIsSingle).IsModified = true;
        db.Entry(session).Property(s => s.EncryptedCheckInDocumentFront).IsModified = true;
        db.Entry(session).Property(s => s.EncryptedCheckInDocumentBack).IsModified = true;
    }

    private async Task ExpireOpenSessionsAsync(Guid bookingId)
    {
        var openSessions = await db.GuestCheckInSessions
            .Where(s => s.BookingId == bookingId && OpenLinkStatuses.Contains(s.Status))
            .ToListAsync();
        if (openSessions.Count == 0)
            return;

        var now = UtcNow();
        foreach (var s in openSessions)
        {
            ClearScannedDocument(s);
            s.Status = GuestCheckInSessionStatus.Scaduto;
            s.UpdatedAt = now;
        }

        await db.SaveChangesAsync();
    }

    public async Task ExpireTokenAsync(string token)
    {
        var tokenHash = ComputeSha256Hex(token);
        var session = await db.GuestCheckInSessions
            .FirstOrDefaultAsync(s => s.TokenHash == tokenHash);

        if (session is null)
            return;

        ClearScannedDocument(session);
        session.Status = GuestCheckInSessionStatus.Scaduto;
        session.UpdatedAt = UtcNow();
        await db.SaveChangesAsync();
    }

    public async Task ExpireOtherActiveSessionsAsync(Guid bookingId, string tokenToKeep)
    {
        var tokenHashToKeep = ComputeSha256Hex(tokenToKeep);
        var activeSessions = await db.GuestCheckInSessions
            .Where(s =>
                s.BookingId == bookingId &&
                s.TokenHash != tokenHashToKeep &&
                OpenLinkStatuses.Contains(s.Status))
            .ToListAsync();

        foreach (var session in activeSessions)
        {
            ClearScannedDocument(session);
            session.Status = GuestCheckInSessionStatus.Scaduto;
            session.UpdatedAt = UtcNow();
        }

        await db.SaveChangesAsync();
    }

    private async Task MakeRoomForNewSentSessionAsync(Guid bookingId)
    {
        var sentSessions = await db.GuestCheckInSessions
            .Where(s => s.BookingId == bookingId && s.Status == GuestCheckInSessionStatus.Inviato)
            .OrderByDescending(s => s.CreatedAt)
            .ToListAsync();

        if (sentSessions.Count == 0)
            return;

        var hasInProgressSession = await db.GuestCheckInSessions
            .AnyAsync(s => s.BookingId == bookingId && s.Status == GuestCheckInSessionStatus.InCompilazione);

        var preserveOneUsableLink = !hasInProgressSession;
        var now = UtcNow();
        foreach (var session in sentSessions)
        {
            if (!preserveOneUsableLink)
                ClearScannedDocument(session);
            session.Status = preserveOneUsableLink
                ? GuestCheckInSessionStatus.InCompilazione
                : GuestCheckInSessionStatus.Scaduto;
            session.UpdatedAt = now;
            preserveOneUsableLink = false;
        }

        await db.SaveChangesAsync();
    }

    private static bool IsBookingEligibleForPublicCheckIn(BookingStatus status) =>
        status is BookingStatus.Confirmed or BookingStatus.CheckedIn;

    /// <summary>
    /// The marketing consent choices of the submission (CO-15, NF-05, contract on <c>PublicCheckInSubmitRequest</c>). Nothing
    /// ticked: no errors and no e-mail. Ticked without a versioned text: the consent is not offered, one error per ticked
    /// field. A channel ticked (e-mail, WhatsApp): the booker (first guest) must be of age and the marketing e-mail must be
    /// a plain address, which is returned normalized; with no channel ticked the e-mail is ignored. The legacy box
    /// (<see cref="GuestCheckInSubmitRequest.MarketingConsent"/>) has no further rule.
    /// </summary>
    private (List<StayGuestFieldError> Errors, string? MarketingEmail) ValidateMarketingConsent(
        GuestCheckInSubmitRequest request,
        string? marketingVersion)
    {
        var errors = new List<StayGuestFieldError>();
        var channels = new List<string>(2);
        if (request.MarketingConsentEmail)
            channels.Add(nameof(request.MarketingConsentEmail));
        if (request.MarketingConsentWhatsApp)
            channels.Add(nameof(request.MarketingConsentWhatsApp));

        var ticked = request.MarketingConsent ? [nameof(request.MarketingConsent), .. channels] : channels;
        if (ticked.Count == 0)
            return (errors, null);

        if (marketingVersion is null)
        {
            errors.AddRange(ticked.Select(field => new StayGuestFieldError(null, field, CheckInValidationKeys.MarketingConsentUnavailable)));
            return (errors, null);
        }

        if (channels.Count == 0)
            return (errors, null);

        if (request.Guests.FirstOrDefault()?.DateOfBirth is { } dateOfBirth
            && AlloggiatiRecordRules.IsMinor(dateOfBirth, _clock.TodayInRome()) == true)
        {
            errors.AddRange(channels.Select(field => new StayGuestFieldError(null, field, CheckInValidationKeys.MarketingConsentMinor)));
        }

        // An address is asked only for the e-mail channel, which is where the confirmation e-mail goes: a WhatsApp consent needs none.
        if (!request.MarketingConsentEmail)
            return (errors, null);

        var email = NormalizeMarketingEmail(request.MarketingEmail);
        if (email is null)
        {
            var key = string.IsNullOrWhiteSpace(request.MarketingEmail)
                ? CheckInValidationKeys.MarketingEmailRequired
                : CheckInValidationKeys.MarketingEmailInvalid;
            errors.Add(new StayGuestFieldError(null, nameof(request.MarketingEmail), key));
        }

        return (errors, errors.Count == 0 ? email : null);
    }

    public static string? NormalizeMarketingEmail(string? value)
    {
        var email = value?.Trim();
        if (string.IsNullOrEmpty(email)
            || email.Length > MarketingEmailMaxLength
            || email.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))
            || !MailAddress.TryCreate(email, out var parsed)
            || !string.IsNullOrEmpty(parsed.DisplayName)
            || !string.Equals(parsed.Address, email, StringComparison.OrdinalIgnoreCase)
            || !parsed.Host.Contains('.', StringComparison.Ordinal))
        {
            return null;
        }

        return ShowcaseBookingRules.NormalizeEmail(email);
    }

    /// <summary>
    /// The objection and the consents of the guest who booked are one person's answers: the legacy box, WhatsApp (the phone of the booking) and
    /// an e-mail consent for the address of the booking cannot stand with an objection. A consent typed for another address is another guest's.
    /// </summary>
    private static bool ObjectionContradictsConsent(GuestCheckInSubmitRequest request, string? marketingEmail, string? bookingEmail) =>
        request.MarketingConsent
        || request.MarketingConsentWhatsApp
        || (request.MarketingConsentEmail
            && CrmNormalizer.TryNormalizeEmail(marketingEmail, out var typed)
            && CrmNormalizer.TryNormalizeEmail(bookingEmail, out var booked)
            && string.Equals(typed, booked, StringComparison.Ordinal));

    /// <summary>
    /// CO-15 (A5-15): the Alloggiati registration is a legal obligation (art. 109 TULPS, art. 6.1.c GDPR), not a consent:
    /// only the version of the privacy notice presented is recorded. The marketing consent is optional and recorded only
    /// when the guest ticks it, with its version; an unticked box leaves an earlier consent as it is (it is not a
    /// withdrawal). Both rows carry the guest's IP and time as proof (art. 7.1 GDPR). The per-channel consent (NF-05) is one
    /// <see cref="MarketingConsentRecord"/> with the channels ticked and no other, the marketing e-mail, the booking, the time, the version of
    /// the text and the IP. With the soft opt-in of the stay (<see cref="CrmReachability.CheckInSoftOptIn"/>) the soft opt-in notice shown to
    /// the guest who booked (art. 130 c. 4 Codice privacy) is one row of its own, and the objection under it a withdrawal: both are written with
    /// the check-in, so they hold even when the CRM is closed.
    /// </summary>
    private void RecordPrivacyChoices(
        Guest guest,
        Booking booking,
        GuestCheckInSubmitRequest request,
        string? marketingVersion,
        string? marketingEmail,
        string? softOptInNotice,
        bool objection,
        DateTime now)
    {
        var ipAddress = ConsentIpOf(request);

        if (PrivacyVersion is { } noticeVersion)
        {
            db.GuestConsentRecords.Add(new GuestConsentRecord
            {
                OrgId = guest.OrgId,
                GuestId = guest.Id,
                Purpose = GuestConsentPurpose.PrivacyNotice,
                Action = request.PrivacyNoticeAcknowledged == true ? GuestConsentAction.NoticeAcknowledged : GuestConsentAction.NoticePresented,
                Version = noticeVersion,
                Source = GuestConsentSource.GuestPortal,
                IpAddress = ipAddress,
                RecordedAt = now,
            });
        }
        else
        {
            logger.LogWarning(
                "No check-in privacy notice version is configured: the privacy notice shown for guest {GuestId} is not recorded",
                guest.Id);
        }

        if (softOptInNotice is not null)
        {
            db.GuestConsentRecords.Add(new GuestConsentRecord
            {
                OrgId = guest.OrgId,
                GuestId = guest.Id,
                Purpose = GuestConsentPurpose.SoftOptInNotice,
                Action = GuestConsentAction.NoticePresented,
                Version = softOptInNotice,
                Source = GuestConsentSource.GuestPortal,
                IpAddress = ipAddress,
                RecordedAt = now,
            });
        }

        if (objection)
        {
            // Recorded after the notice it answers, at the same instant: the CRM sync reads a notice that a withdrawal does not follow.
            db.GuestConsentRecords.Add(new GuestConsentRecord
            {
                OrgId = guest.OrgId,
                GuestId = guest.Id,
                Purpose = GuestConsentPurpose.Marketing,
                Action = GuestConsentAction.Withdrawn,
                Version = softOptInNotice ?? string.Empty,
                Source = GuestConsentSource.GuestPortal,
                IpAddress = ipAddress,
                Note = GuestConsentChannelNote.Email,
                RecordedAt = now,
            });
            guest.MarketingConsent = false;
            guest.MarketingConsentDate = null;
        }

        if (request.MarketingConsent && marketingVersion is not null)
        {
            db.GuestConsentRecords.Add(new GuestConsentRecord
            {
                OrgId = guest.OrgId,
                GuestId = guest.Id,
                Purpose = GuestConsentPurpose.Marketing,
                Action = GuestConsentAction.Granted,
                Version = marketingVersion,
                Source = GuestConsentSource.GuestPortal,
                IpAddress = ipAddress,
                RecordedAt = now,
            });
            guest.MarketingConsent = true;
            guest.MarketingConsentDate = now;
        }

        var anyChannel = request.MarketingConsentEmail || request.MarketingConsentWhatsApp;
        if (anyChannel && marketingVersion is not null)
        {
            db.MarketingConsentRecords.Add(new MarketingConsentRecord
            {
                OrgId = booking.OrgId,
                BookingId = booking.Id,
                GuestId = guest.Id,
                MarketingEmail = request.MarketingConsentEmail ? marketingEmail : null,
                ConsentEmail = request.MarketingConsentEmail,
                ConsentWhatsApp = request.MarketingConsentWhatsApp,
                EmailConfirmed = false,
                ConsentTimestamp = now,
                ConsentTextVersion = marketingVersion,
                IpAddress = ipAddress ?? string.Empty,
            });
        }
    }

    private static string? ConsentIpOf(GuestCheckInSubmitRequest request)
    {
        var ip = request.ConsentIpAddress.Length > 50 ? request.ConsentIpAddress[..50] : request.ConsentIpAddress;
        return string.IsNullOrWhiteSpace(ip) ? null : ip;
    }

    /// <summary>
    /// Makes the CRM contacts of the marketing choices of the check-in (E07/F04/US01/T02, NF-90, CRM-03). With the double opt-in for everyone
    /// (<see cref="CrmReachability.DoubleOptIn"/>) only the ticked channels make a contact, and the e-mail one gets the double opt-in e-mail. With
    /// the soft opt-in of the stay (<see cref="CrmReachability.StayTied"/>) none of them asks the guest to confirm the address by e-mail: an
    /// address given at the check-in reaches the campaigns on its basis.
    /// <list type="bullet">
    /// <item>Only with the soft opt-in of the stay, the guest who booked, with the soft opt-in notice shown and no objection: the address of the booking, when it is the guest's (never
    /// an OTA relay), and the address typed under the notice become soft opt-in (origin <see cref="GuestContactOrigin.CheckIn"/> for a new
    /// contact; a suppressed one stays suppressed, a consent stays a consent).</item>
    /// <item>Only with the soft opt-in of the stay, the objection: the address of the booking is suppressed with source <c>checkin</c> and goes on the suppression list, so no later
    /// booking or notice makes it reachable again. The privacy history already has the row (<see cref="RecordPrivacyChoices"/>).</item>
    /// <item>A ticked e-mail channel: a consent on the address typed (another guest of the stay, or the guest who booked on another address),
    /// with source <see cref="GuestConsentSource.GuestPortal"/>, the version, the IP, the time and the default language of the org.</item>
    /// <item>A ticked WhatsApp channel: a consent on the phone of the booking, when it is known; otherwise the consent stays in the
    /// <see cref="MarketingConsentRecord"/> and the CRM sync picks it up when a phone exists.</item>
    /// </list>
    /// A box left unticked does nothing, not even to an earlier consent. Minors never get here: a submission whose booker is a minor is refused
    /// before. <b>Best effort and never fatal</b>: the check-in is saved, and without the key of the contact index (the CRM is closed in this
    /// environment) nothing is made; a failure is logged by id and error type, never by address, and the sync of the CRM makes the contact.
    /// </summary>
    private async Task RecordCrmConsentsAsync(
        Booking booking,
        Guest guest,
        GuestCheckInSubmitRequest request,
        string? marketingVersion,
        string? marketingEmail,
        string? softOptInNotice,
        string? softOptInEmail,
        bool objection,
        DateTime now)
    {
        var email = request.MarketingConsentEmail && marketingEmail is not null && marketingVersion is not null;
        var whatsApp = request.MarketingConsentWhatsApp && marketingVersion is not null;
        var bookingAddress = OwnAddressOf(booking);
        var softOptInAddresses = softOptInNotice is null || objection
            ? []
            : new[] { bookingAddress, softOptInEmail }.OfType<string>().Distinct(StringComparer.Ordinal).ToList();
        var objectedAddress = objection ? bookingAddress : null;
        if ((!email && !whatsApp && softOptInAddresses.Count == 0 && objectedAddress is null) || crmContacts is null || contactIndex is not { IsConfigured: true })
            return;

        try
        {
            var ipAddress = ConsentIpOf(request);
            var language = await db.Orgs.AsNoTracking()
                .Where(o => o.Id == booking.OrgId)
                .Select(o => o.DefaultLanguage)
                .FirstOrDefaultAsync();
            var displayName = $"{guest.FirstName} {guest.LastName}".Trim();

            foreach (var address in softOptInAddresses)
            {
                await crmContacts.UpsertContactAsync(new CrmContactInput(
                    booking.OrgId,
                    GuestContactChannel.Email,
                    address,
                    GuestContactOrigin.CheckIn,
                    guest.GuestCrmProfileId,
                    guest.Id,
                    displayName,
                    language,
                    address == bookingAddress ? booking.Source : null,
                    new CrmBasisEvidence(softOptInNotice!, now, GuestConsentSource.GuestPortal, ipAddress),
                    CrmContactRules.IsPurchase(booking.Status)));
            }

            if (objectedAddress is not null)
            {
                var contact = await crmContacts.UpsertContactAsync(new CrmContactInput(
                    booking.OrgId,
                    GuestContactChannel.Email,
                    objectedAddress,
                    GuestContactOrigin.CheckIn,
                    guest.GuestCrmProfileId,
                    guest.Id,
                    displayName,
                    language,
                    booking.Source));
                if (contact is not null)
                {
                    await crmContacts.WithdrawAsync(
                        booking.OrgId,
                        contact.Id,
                        CrmContactRules.SuppressionSourceCheckIn,
                        GuestConsentSource.GuestPortal,
                        recordHistory: false);
                }
            }

            if (email)
            {
                var contact = await crmContacts.RecordConsentAsync(new CrmConsentInput(
                    booking.OrgId,
                    GuestContactChannel.Email,
                    marketingEmail,
                    GuestContactOrigin.CheckIn,
                    marketingVersion!,
                    GuestConsentSource.GuestPortal,
                    ipAddress,
                    now,
                    language,
                    displayName,
                    guest.GuestCrmProfileId,
                    guest.Id));

                if (contact is not null && marketingConfirmation is not null && !Reachability.CheckInSoftOptIn)
                    await marketingConfirmation.SendConfirmationAsync(booking.OrgId, contact.Id);
            }

            if (whatsApp && CrmNormalizer.NormalizePhone(guest.PhoneNumber, crmOptions?.Value.DefaultCallingCode) is { } phone)
            {
                await crmContacts.RecordConsentAsync(new CrmConsentInput(
                    booking.OrgId,
                    GuestContactChannel.WhatsApp,
                    phone,
                    GuestContactOrigin.CheckIn,
                    marketingVersion!,
                    GuestConsentSource.GuestPortal,
                    ipAddress,
                    now,
                    language,
                    displayName,
                    guest.GuestCrmProfileId,
                    guest.Id));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(
                "The CRM contacts of the marketing choices of the check-in of booking {BookingId} could not be made ({Error}); the check-in holds the choices and the CRM sync makes the contacts",
                booking.Id,
                CrmDatabaseErrors.Describe(ex));
        }
    }

    /// <summary>The e-mail address of the booking when it is the guest's own: an OTA relay reaches the guest only through the OTA.</summary>
    private string? OwnAddressOf(Booking booking) =>
        CrmNormalizer.TryNormalizeEmail(booking.Guest.Email, out var address)
        && !OtaForwardAddress.IsForward(address, booking.Source, crmOptions?.Value.OtaForwardDomains ?? new CrmOptions().OtaForwardDomains)
            ? address
            : null;

    /// <summary>
    /// The positions of the guests whose document the check-in asks: a single guest or a head (the Alloggiati record) and, in canton Ticino, every guest
    /// the police file notifies on their own row (NF-132, <see cref="TicinoPoliceFile.NotifiedPositions"/>).
    /// </summary>
    private async Task<HashSet<int>> GuestsWithDocumentAsync(Booking booking, IReadOnlyList<StayGuestInput> guests)
    {
        var kinds = guests
            .Select(g => Enum.TryParse<StayGuestType>(g.Type, true, out var kind) && Enum.IsDefined(kind) ? kind : (StayGuestType?)null)
            .ToList();
        var positions = Enumerable.Range(0, guests.Count)
            .Where(i => kinds[i] is { } kind && AlloggiatiRecordRules.RequiresDocument(kind))
            .ToHashSet();
        if (await _ticino.IsPropertyInTicinoAsync(booking.PropertyId))
        {
            positions.UnionWith(TicinoPoliceFile.NotifiedPositions(
                guests.Select((g, i) => (i, kinds[i] ?? StayGuestType.SingleGuest, g.DateOfBirth is { } born ? DateOnly.FromDateTime(born) : (DateOnly?)null)),
                DateOnly.FromDateTime(booking.CheckInDate)));
        }

        return positions;
    }

    private static void CopyToBooker(StayGuest first, Guest booker)
    {
        booker.FirstName = first.FirstName;
        booker.LastName = first.LastName;
        booker.Gender = first.Gender;
        booker.DateOfBirth = first.DateOfBirth;
        booker.Nationality = first.CitizenshipName;
        booker.PlaceOfBirth = first.BornInItaly == true
            ? $"{first.BirthComuneName} ({first.BirthProvince})"
            : first.BirthCountryName;
        if (AlloggiatiRecordRules.RequiresDocument(first.Type))
        {
            booker.DocumentType = first.DocumentType;
            booker.DocumentNumber = first.DocumentNumber;
            booker.DocumentIssuingCountry = first.DocumentIssuePlaceName;
        }
    }

    private async Task<Guest> EnsureBookingOwnsMutableGuestAsync(GuestCheckInSession session, DateTime now)
    {
        var booking = session.Booking;
        var guest = booking.Guest;
        var guestIsShared = await db.Bookings.AnyAsync(b => b.GuestId == guest.Id && b.Id != booking.Id);
        if (!guestIsShared)
            return guest;

        var snapshot = guest.CreateSnapshot(now);
        snapshot.OrgId = booking.OrgId;
        db.Guests.Add(snapshot);
        booking.GuestId = snapshot.Id;
        booking.Guest = snapshot;

        logger.LogInformation(
            "Created guest snapshot {SnapshotGuestId} for public check-in booking {BookingId} from shared guest {GuestId}",
            snapshot.Id, booking.Id, guest.Id);

        return snapshot;
    }

    private static string GenerateToken()
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private static string ComputeSha256Hex(string input)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }
}
