using System.Globalization;
using Casazen.Core.Assistant;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Routines.Contracts;
using Casazen.Core.Routines.Entities;
using Casazen.Core.Routines.Enums;
using Casazen.Core.Routines.Services;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Email;
using Casazen.Infrastructure.Email.Templates;
using Casazen.Infrastructure.External;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Routines.Services.HostAutomations;

public sealed class BookingRequestAutomation(
    AppDbContext db,
    IHostBookingService hostBookings,
    IBookingService bookings,
    IAiProvider ai,
    IAiRuntimeSettings aiSettings,
    IPushNotificationService push,
    INotificationPreferenceService preferences,
    IConfiguration configuration,
    TimeProvider clock,
    ILogger<BookingRequestAutomation> logger,
    IGuestEmailLanguageProvider? guestLanguage = null) : IHostAutomationWork
{
    private static readonly TimeSpan NoticeBeforeExpiry = TimeSpan.FromHours(1);

    public HostAutomationKind Kind => HostAutomationKind.BookingRequests;

    public bool OnlyInWritingHours => false;

    public async Task<IReadOnlyList<AutomationSubject>> DueAsync(HostAutomation settings, CancellationToken ct)
    {
        var requests = Awaiting(settings.OrgId);
        if (settings.PropertyIds.Length > 0)
            requests = requests.Where(b => settings.PropertyIds.Contains(b.PropertyId));
        return (await requests.OrderBy(b => b.RequestExpiresAt).Take(200).ToListAsync(ct)).Select(SubjectOf).ToList();
    }

    public async Task<AutomationSubject?> SubjectAsync(Guid orgId, Guid subjectId, CancellationToken ct)
    {
        var booking = await db.Bookings.AsNoTracking().Include(b => b.Property).FirstOrDefaultAsync(b => b.Id == subjectId && b.OrgId == orgId, ct);
        return booking is null ? null : SubjectOf(booking);
    }

    public async Task<AutomationCheck> CheckAsync(HostAutomation settings, AutomationSubject subject, CancellationToken ct)
    {
        if (!await Awaiting(settings.OrgId).AnyAsync(b => b.Id == subject.Id, ct))
            return new AutomationCheck(false, HostAutomationCodes.RequestClosed);
        return await CommercialModuleAccess.HasAsync(db, settings.OrgId, CommercialAddon.Ai, configuration, ct)
            ? new AutomationCheck(true, HostAutomationCodes.WouldPropose)
            : new AutomationCheck(false, HostAutomationCodes.NeedsAi);
    }

    public async Task<AutomationResult> PrepareAsync(HostAutomation settings, AutomationSubject subject, CancellationToken ct)
    {
        var booking = await Awaiting(settings.OrgId).FirstAsync(b => b.Id == subject.Id, ct);
        var verdict = BookingRequestDecision.Evaluate(await FactsAsync(booking, ct), settings.Condition);
        var prepared = verdict.Recommended || settings.Condition == BookingRequestCondition.Any;
        var code = verdict.Recommended ? HostAutomationCodes.Prepared : verdict.Code;
        return new AutomationResult(
            prepared ? HostAutomationOutcome.Prepared : HostAutomationOutcome.LeftToHost,
            code, verdict.Recommended, verdict.Reasons, await ReplyAsync(booking, verdict, ct));
    }

    public async Task<AutomationResult> ActAsync(HostAutomation settings, AutomationSubject subject, CancellationToken ct)
    {
        var booking = await Awaiting(settings.OrgId).FirstOrDefaultAsync(b => b.Id == subject.Id, ct);
        if (booking is null)
            return new AutomationResult(HostAutomationOutcome.Skipped, HostAutomationCodes.RequestClosed);

        var verdict = BookingRequestDecision.Evaluate(await FactsAsync(booking, ct), BookingRequestCondition.AllChecks);
        if (!verdict.AllChecksPassed || settings.Condition != BookingRequestCondition.AllChecks
            || !await CommercialModuleAccess.HasAsync(db, settings.OrgId, "direct-booking", configuration, ct))
            return await PrepareAsync(settings, subject, ct);

        try
        {
            await hostBookings.ConfirmAsync(booking.Id, ct);
            return new AutomationResult(HostAutomationOutcome.Accepted, HostAutomationCodes.Accepted, true, verdict.Reasons);
        }
        catch (DomainException error)
        {
            logger.LogWarning("Booking request {BookingId} was not accepted automatically: {Code}", booking.Id, error.Code);
            return new AutomationResult(HostAutomationOutcome.LeftToHost, BookingRequestDecision.DatesTaken, false, [BookingRequestDecision.DatesTaken]);
        }
    }

    public async Task<IReadOnlyList<HostAutomationCase>> PastCasesAsync(HostAutomation settings, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var from = now.AddDays(-180);
        var requests = db.Bookings.AsNoTracking()
            .Where(b => b.OrgId == settings.OrgId && b.Source == BookingSource.Direct && b.PaymentOption == PaymentOption.OnSite
                && b.GuestEmailVerifiedAt != null && b.GuestEmailVerifiedAt >= from
                && (b.Status != BookingStatus.Pending || b.RequestExpiresAt < now));
        if (settings.PropertyIds.Length > 0)
            requests = requests.Where(b => settings.PropertyIds.Contains(b.PropertyId));
        var past = await requests.Include(b => b.Guest).Include(b => b.Property)
            .OrderByDescending(b => b.GuestEmailVerifiedAt).ThenBy(b => b.Id).Take(StayAutomationReader.PastCases).ToListAsync(ct);

        var cases = new List<HostAutomationCase>(past.Count);
        foreach (var booking in past)
        {
            var asked = booking.GuestEmailVerifiedAt!.Value;
            var free = !await db.Bookings.AsNoTracking()
                .Where(PropertyOccupancy.BookingTakesNightIn(booking.PropertyId, booking.CheckInDate, booking.CheckOutDate))
                .AnyAsync(b => b.Id != booking.Id && b.CreatedAt <= asked, ct);
            // The site itself had set this price when the guest asked, and nobody could change it before the request arrived.
            var facts = new BookingRequestFacts(free, booking.BasePrice, booking.BasePrice, await RatingAsync(booking, asked, ct));
            var verdict = BookingRequestDecision.Evaluate(facts, settings.Condition);
            var accepts = verdict.AllChecksPassed && settings.Mode == HostAutomationMode.Automatic;
            cases.Add(new HostAutomationCase(
                booking.Id, StayAutomationReader.GuestName(booking), booking.Property.Name,
                StayAutomationReader.ArrivalOf(booking), DateOnly.FromDateTime(booking.CheckOutDate), verdict.Recommended,
                HostAutomationRules.LocalDay(DateTime.SpecifyKind(asked, DateTimeKind.Utc), booking.Property.Timezone),
                accepts ? HostAutomationCodes.WouldAccept : verdict.Code, Rating: facts.GuestRating));
        }

        return cases;
    }

    public async Task NotifyExpiringAsync(HostAutomation settings, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var until = now.Add(NoticeBeforeExpiry);
        var requests = Awaiting(settings.OrgId).Where(b => b.RequestExpiresAt <= until);
        if (settings.PropertyIds.Length > 0)
            requests = requests.Where(b => settings.PropertyIds.Contains(b.PropertyId));
        foreach (var booking in await requests.ToListAsync(ct))
        {
            var text = EmailTemplates.BookingRequestExpiringPush(EmailTemplates.DefaultCulture, booking.Property.Name);
            var people = await preferences.ResolveAsync(new NotificationEventContext(booking.OrgId, NotificationEventType.AiDraftToApprove, booking.PropertyId), ct);
            // After the quiet hours the request has expired: a notice kept for later would be useless.
            foreach (var person in people.Where(p => p.NowChannels.HasFlag(NotificationChannels.MobilePush)))
            {
                push.Enqueue(
                    PushDeliveryKeys.BookingRequestExpiring(booking.Id, booking.RequestExpiresAt!.Value, person.UserId),
                    PushAudience.User(booking.OrgId, person.UserId),
                    new PushNotificationPayload(text.Title, text.Body, PushTypes.BookingRequestExpiring, booking.Id, PushRoutes.Booking(booking.Id)));
            }
        }
    }

    private IQueryable<Booking> Awaiting(Guid orgId) => db.Bookings.AsNoTracking()
        .Where(b => b.OrgId == orgId)
        .Where(OnSiteRequests.IsAwaitingHostApproval(clock.GetUtcNow().UtcDateTime))
        .Include(b => b.Property)
        .Include(b => b.Guest);

    private static AutomationSubject SubjectOf(Booking booking) =>
        new(booking.Id, $"request:{booking.Id:N}", booking.PropertyId, booking.Id, booking.Property?.Timezone);

    private async Task<BookingRequestFacts> FactsAsync(Booking booking, CancellationToken ct)
    {
        var taken = await PropertyICalSyncService.HasOverlappingBlockAsync(db, booking.PropertyId, booking.CheckInDate, booking.CheckOutDate, ct)
            || await db.Bookings.AsNoTracking()
                .Where(PropertyOccupancy.BookingTakesNightIn(booking.PropertyId, booking.CheckInDate, booking.CheckOutDate))
                .AnyAsync(b => b.Id != booking.Id, ct);
        return new BookingRequestFacts(!taken, booking.BasePrice, await ListPriceAsync(booking, ct), await RatingAsync(booking, clock.GetUtcNow().UtcDateTime, ct));
    }

    private async Task<decimal?> ListPriceAsync(Booking booking, CancellationToken ct)
    {
        try
        {
            var quote = await bookings.PriceHostStayAsync(
                booking.Property, booking.CheckInDate, booking.CheckOutDate, booking.NumberOfAdults, booking.NumberOfChildren,
                childrenAges: null, booking.TravelsWithPets, ct);
            return quote.BasePrice;
        }
        catch (DomainException)
        {
            return null;
        }
    }

    // The only rating CasaZen holds about a guest is the one this organization gave after an earlier stay; the portals do not pass theirs on.
    private async Task<decimal?> RatingAsync(Booking booking, DateTime before, CancellationToken ct)
    {
        if (booking.Guest?.GuestCrmProfileId is not { } profileId)
            return null;

        var reviews = await db.OtaReviews.AsNoTracking()
            .Where(r => r.OrgId == booking.OrgId && r.BookingId != booking.Id && r.HostReviewState == OtaReviewActionState.Sent
                && r.HostReviewSentAt != null && r.HostReviewSentAt <= before && r.Booking.Guest.GuestCrmProfileId == profileId)
            .ToListAsync(ct);
        var ratings = reviews.Select(OtaReviewService.HostRatingOf).OfType<decimal>().ToList();
        return ratings.Count == 0 ? null : ratings.Average();
    }

    private async Task<string?> ReplyAsync(Booking booking, BookingRequestVerdict verdict, CancellationToken ct)
    {
        if (!(await aiSettings.GetEffectiveAsync(ct)).IsExternalProviderActive())
            return null;

        var culture = guestLanguage is null
            ? CultureInfo.GetCultureInfo("it-IT")
            : await guestLanguage.CultureOrAsync(booking.OrgId, booking.Id, EmailTemplates.DefaultCulture, cancellationToken: ct);
        var guest = $"{booking.Guest?.FirstName} {booking.Guest?.LastName}".Trim();
        var names = new AssistantPromptNames([booking.Guest?.FirstName, booking.Guest?.LastName, guest], [], [booking.BookingCode]);
        var words = AssistantPromptBuilder.Minimize(booking.SpecialRequests, names, PiiScrubber.Scrub);
        var request = BookingRequestPrompt.Build(
            verdict, (booking.CheckOutDate - booking.CheckInDate).Days, booking.NumberOfGuests, culture.TwoLetterISOLanguageName, words);
        using var credit = AiCreditScope.Enter(booking.OrgId);
        try
        {
            var answer = await ai.GenerateAsync(request, AiModelTier.Standard, $"booking-request:{booking.Id:N}", ct);
            return answer.ProviderConfigured ? BookingRequestPrompt.ParseReply(answer.Content) : null;
        }
        catch (Exception error) when (!ct.IsCancellationRequested)
        {
            // The decision and its reasons do not need the AI: only the words are missing.
            logger.LogWarning("No reply was written for booking request {BookingId} ({ErrorType})", booking.Id, error.GetType().Name);
            return null;
        }
    }
}
