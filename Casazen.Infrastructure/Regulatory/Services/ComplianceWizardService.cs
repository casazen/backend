using System.Globalization;
using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Options;
using Casazen.Core.Platform;
using Casazen.Core.Regulatory;
using Casazen.Core.Regulatory.GuestRegistration;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Casazen.Core.TouristTax;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Services;

public class ComplianceWizardService(
    AppDbContext db,
    IAlloggiatiWebService alloggiatiWebService,
    IStayLifecycleService stayLifecycle,
    ITouristTaxQuoteService touristTaxQuoteService,
    IPropertyComplianceStatusService complianceStatus,
    ILogger<ComplianceWizardService> logger,
    TimeProvider? timeProvider = null,
    IComplianceStatusService? statusService = null,
    IComplianceActivityFeeder? activityFeeder = null,
    IFeatureFlags? featureFlags = null,
    IBookingFlowSettingsService? flowSettings = null,
    ITicinoNotificationService? ticinoNotifications = null,
    ISwissNotificationService? swissNotifications = null,
    IOptions<SwissTouristTaxOptions>? swissTouristTax = null,
    OutsideDelivery? delivery = null) : IComplianceWizardService
{
    internal const int StatusSectionMaxItems = 50;

    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    public async Task<(Property Property, IReadOnlyList<ComplianceActivationStep> Steps)> GetActivationWizardAsync(
        Guid propertyId,
        CancellationToken cancellationToken = default)
    {
        var property = await LoadPropertyAsync(propertyId, cancellationToken)
            ?? throw new KeyNotFoundException($"Property {propertyId} not found");

        var steps = await BuildActivationStepsAsync(property, cancellationToken);
        return (property, steps);
    }

    public async Task<(Property Property, IReadOnlyList<ComplianceActivationStep> IncompleteBlockers)> CompleteActivationAsync(
        Guid propertyId,
        string userId,
        bool? tosAccepted,
        bool? remindersAcknowledged = null,
        CancellationToken cancellationToken = default)
    {
        var property = await LoadPropertyAsync(propertyId, cancellationToken)
            ?? throw new KeyNotFoundException($"Property {propertyId} not found");

        PropertyRentalModeRules.EnsureShortRent(property);

        if (tosAccepted != true)
            throw new DomainConflictException("activation_tos_required", "ActivationTosRequired");

        // Same evaluation and transitions as the re-evaluation after a change (CO-06): Active without blockers; with
        // blockers a pending or suspended property stays as it is and an active one is suspended. The reminders still open (the
        // documents, the safety checklist) need the host's acknowledgement (409 activation_reminders_ack_required otherwise).
        var check = await complianceStatus.ActivateAsync(
            propertyId, new HostActivation(userId, remindersAcknowledged == true), cancellationToken);
        if (check.Status == PropertyComplianceStatus.Active)
            logger.LogInformation("Property {PropertyId} compliance activated", propertyId);

        return (property, check.IncompleteSteps);
    }

    public async Task<ComplianceSummaryResult> GetSummaryAsync(HostScope scope, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var orgId = scope.OrgId;
        var today = _clock.TodayInRome();
        var policeSendIsReal = (delivery ?? OutsideDelivery.Default).Real;

        // AM-03: every section is the caller's own (the properties and stays it reaches), not the whole org's.
        // "Activate the property": the short-rent ones only (PM-01). A property in long-term mode has no listing to
        // activate. The sections about stays (check-in, check-out, Alloggiati, turnovers) are not filtered by rental
        // mode: they are duties of stays that happened, whatever the property is now.
        var pendingProperties = await db.Properties
            .AsNoTracking()
            .Where(PropertyRentalModeRules.IsShortRent)
            .Where(p => p.OrgId == orgId && p.ComplianceStatus != PropertyComplianceStatus.Active)
            // The essentials are entered: the CIN for an Italian property, which a Swiss one never has (E29/F02/US01/T02, NF-129: it is listed with what
            // its activation still lacks, the municipality and the structure number of Ticino, in the Missing of the item).
            .Where(p => p.Name != "" && p.Address != "" && p.City != ""
                        && ((p.CinCode != null && p.CinCode != "") || p.Country.Trim().ToUpper() == "CH"))
            .InScope(scope)
            .OrderBy(p => p.Name)
            .Select(p => new { p.Id, p.Name })
            .ToListAsync(cancellationToken);

        var checkInCandidates = await db.Bookings
            .AsNoTracking()
            .Include(b => b.Guest)
            .Where(b => b.OrgId == orgId)
            .InScope(scope)
            .Where(OpenableStayRules.CanShow)
            .Where(b => b.Status == BookingStatus.Confirmed || b.Status == BookingStatus.CheckedIn)
            .Where(AlloggiatiStatusRules.ItalianProperties) // casazen/backend#979: Alloggiati data, an Italian duty; Ticino has its own section
            .Where(b => b.NoShowAt == null)
            .Where(b => b.CheckInDate.Date <= today.AddDays(1))
            // Once the guest is in the house the data only serve the police.
            .Where(b => policeSendIsReal || b.Status == BookingStatus.Confirmed)
            .ToListAsync(cancellationToken);

        var checkInDecisions = await ListedStays.OfAsync(
            db, checkInCandidates.Select(b => b.Id).ToList(), today, cancellationToken);
        var incompleteCheckIns = new List<ComplianceSummaryItem>();
        foreach (var booking in checkInCandidates)
        {
            // A current stay with unfinished guest data stays: the Alloggiati screen is where the host completes it.
            // One that has ended, or that the screen cannot name, does not.
            if (!checkInDecisions.TryGetValue(booking.Id, out var decision) || !decision.Listed || decision.DataComplete)
                continue;

            incompleteCheckIns.Add(ComplianceSummaryItem.ForBooking(
                ComplianceCockpitAction.CompleteGuestCheckIn,
                booking.Id,
                $"{booking.Guest.FirstName} {booking.Guest.LastName}".Trim()) with
            {
                DueAt = ComplianceDeadlines.Of(
                    ComplianceCockpitAction.CompleteGuestCheckIn, booking.CheckInDate, booking.CheckOutDate, booking.ArrivedAt),
            });
        }

        var flow = flowSettings is null ? null : await flowSettings.GetAsync(orgId, cancellationToken);

        var checkoutDue = (await db.Bookings
                .AsNoTracking()
                .Where(b => b.OrgId == orgId)
                .InScope(scope)
                .Where(OpenableStayRules.CanShow)
                .Where(StayLifecycleRules.CheckOutDue(today))
                .OrderBy(b => b.CheckOutDate)
                .Select(b => new
                {
                    b.Id,
                    b.Status,
                    b.CheckInDate,
                    b.CheckOutDate,
                    b.ArrivedAt,
                    b.NoShowAt,
                    GuestName = (b.Guest.FirstName + " " + b.Guest.LastName).Trim(),
                })
                .ToListAsync(cancellationToken))
            .Where(b => !(flow is { RegistersDeparture: true }
                          && b.CheckOutDate.Date == today.Date
                          && b.NoShowAt is null
                          && (b.Status == BookingStatus.CheckedIn || flow.RegistersArrival)))
            .Select(b => ComplianceSummaryItem.ForBooking(ComplianceCockpitAction.CheckOut, b.Id, b.GuestName) with
            {
                DueAt = ComplianceDeadlines.Of(ComplianceCockpitAction.CheckOut, b.CheckInDate, b.CheckOutDate, b.ArrivedAt),
            })
            .ToList();

        var lights = statusService is not null && featureFlags is not null && featureFlags.IsEnabled(FeatureFlags.ComplianceTrafficLight);
        var status = lights ? await statusService!.EvaluateAsync(scope, cancellationToken) : null;
        if (status is not null && !policeSendIsReal)
            status = status with { Items = status.Items.Where(i => !IsAboutThePolice(i)).ToList() };
        var statusOfStay = (status?.Items ?? [])
            .Where(i => i.Kind == ComplianceItemKind.Alloggiati && i.BookingId is not null)
            .ToDictionary(i => i.BookingId!.Value);
        var supersededByStatus = statusOfStay.Values
            .Where(i => i.Action is ComplianceCockpitAction.UploadAlloggiatiReceipt or ComplianceCockpitAction.SendAlloggiatiManually)
            .Select(i => i.BookingId!.Value)
            .ToHashSet();

        var (alloggiatiFailures, alloggiatiManualRequired) = policeSendIsReal
            ? await GetAlloggiatiSectionsAsync(scope, today, status is null ? null : statusOfStay, supersededByStatus, cancellationToken)
            : (ComplianceSummarySection.Empty, ComplianceSummarySection.Empty);
        var turnoversPending = await GetTurnoversPendingAsync(scope, flow, cancellationToken);
        var (ticinoDays, ticinoProperties) = await GetTicinoNotificationsAsync(scope, cancellationToken);
        var swissDays = await GetSwissNotificationsAsync(scope, cancellationToken);

        ComplianceSummaryItem Lit(ComplianceSummaryItem item) => status is null ? item : WithOpenVerdict(item);

        var summary = new ComplianceSummaryResult(
            new ComplianceSummarySection(
                pendingProperties.Count,
                pendingProperties.Select(p => Lit(ComplianceSummaryItem.ForProperty(
                    ComplianceCockpitAction.ActivateProperty, p.Id, p.Name))).ToList()),
            new ComplianceSummarySection(incompleteCheckIns.Count, incompleteCheckIns.Select(Lit).ToList()),
            new ComplianceSummarySection(checkoutDue.Count, checkoutDue.Select(Lit).ToList()),
            alloggiatiFailures,
            alloggiatiManualRequired,
            new ComplianceSummarySection(
                turnoversPending.Count,
                turnoversPending.Items.Select(Lit).ToList()))
        {
            IdentityPending = StatusSection(status, i => i.Kind == ComplianceItemKind.Identity),
            ReceiptsToUpload = StatusSection(status, i => i.Kind == ComplianceItemKind.Alloggiati && i.Action == ComplianceCockpitAction.UploadAlloggiatiReceipt),
            ManualSendsRequired = StatusSection(status, i => i.Kind == ComplianceItemKind.Alloggiati && i.Action == ComplianceCockpitAction.SendAlloggiatiManually),
            ConnectionsToFix = StatusSection(status, i => i.Kind is ComplianceItemKind.Connection or ComplianceItemKind.Credentials),
            PeriodItems = StatusSection(
                status, i => i.Kind is ComplianceItemKind.Istat or ComplianceItemKind.TouristTax or ComplianceItemKind.MunicipalityRate),
            TicinoNotifications = new ComplianceSummarySection(
                ticinoDays.Count,
                ticinoDays.Take(StatusSectionMaxItems)
                    .Select(item => status is null ? item : WithVerdict(item, ComplianceLightRules.OpenAction(item.Action), item.Period))
                    .ToList()),
            SwissNotifications = new ComplianceSummarySection(
                swissDays.Count,
                swissDays.Take(StatusSectionMaxItems)
                    .Select(item => status is null ? item : WithVerdict(item, ComplianceLightRules.OpenAction(item.Action), item.Period))
                    .ToList()),
        };

        summary = await WithPlacesAsync(scope.OrgId, summary, cancellationToken);

        if (activityFeeder is not null && status is not null)
        {
            try
            {
                await activityFeeder.FeedAsync(scope, featureFlags?.IsEnabled(FeatureFlags.DashboardTodayCards) == true ? WithTicinoDays(status, ticinoDays, ticinoProperties) : status, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "The To do list of org {OrgId} could not be kept in step with the compliance cockpit", scope.OrgId);
            }
        }

        return summary;
    }

    private static bool IsAboutThePolice(ComplianceStatusItem item) =>
        item.Kind is ComplianceItemKind.Alloggiati or ComplianceItemKind.Connection or ComplianceItemKind.Credentials;

    // Two reads for the whole summary: the properties of the stays, then the properties named by the items. Both already in the caller's scope.
    private async Task<ComplianceSummaryResult> WithPlacesAsync(Guid orgId, ComplianceSummaryResult summary, CancellationToken cancellationToken)
    {
        var items = summary.AllItems.ToList();
        var bookingIds = items.Where(i => i.BookingId is not null).Select(i => i.BookingId!.Value).Distinct().ToList();
        var propertyOfBooking = bookingIds.Count == 0
            ? new Dictionary<Guid, Guid>()
            : await db.Bookings.AsNoTracking()
                .Where(b => b.OrgId == orgId && bookingIds.Contains(b.Id))
                .Select(b => new { b.Id, b.PropertyId })
                .ToDictionaryAsync(b => b.Id, b => b.PropertyId, cancellationToken);

        var propertyIds = items.Where(i => i.PropertyId is not null).Select(i => i.PropertyId!.Value)
            .Concat(propertyOfBooking.Values)
            .Distinct()
            .ToList();
        if (propertyIds.Count == 0)
            return summary;

        var places = await db.Properties.AsNoTracking()
            .Where(p => p.OrgId == orgId && propertyIds.Contains(p.Id))
            .Select(p => new { p.Id, p.Name, p.ShortCode })
            .ToDictionaryAsync(p => p.Id, cancellationToken);

        return summary.MapItems(item =>
        {
            var propertyId = item.PropertyId
                ?? (item.BookingId is { } bookingId && propertyOfBooking.TryGetValue(bookingId, out var ofStay) ? ofStay : (Guid?)null);
            return propertyId is { } id && places.TryGetValue(id, out var place)
                ? item with { PropertyName = place.Name, PropertyShortCode = place.ShortCode }
                : item;
        });
    }

    private async Task<(List<ComplianceSummaryItem> Days, IReadOnlyList<Guid> PropertyIds)> GetTicinoNotificationsAsync(HostScope scope, CancellationToken cancellationToken)
    {
        if (ticinoNotifications is null)
            return ([], []);

        var propertyIds = await db.Properties
            .AsNoTracking()
            .Where(PropertyRentalModeRules.IsShortRent)
            .Where(p => p.OrgId == scope.OrgId)
            .InScope(scope)
            .Select(p => p.Id)
            .ToListAsync(cancellationToken);
        if (propertyIds.Count == 0)
            return ([], []);

        var days = await ticinoNotifications.ListPendingDaysAsync(scope.OrgId, propertyIds, _clock.TodayInRomeAsDateOnly(), cancellationToken);
        var items = days
            .Select(d => ComplianceSummaryItem.ForProperty(ComplianceCockpitAction.NotifyTicinoPolice, d.PropertyId, d.PropertyName) with
            {
                DueAt = d.DueAtUtc,
                Period = d.Day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            })
            .ToList();
        return (items, propertyIds);
    }

    private static ComplianceStatusResult WithTicinoDays(
        ComplianceStatusResult status,
        IReadOnlyList<ComplianceSummaryItem> days,
        IReadOnlyList<Guid> propertyIds) =>
        status with
        {
            Items =
            [
                .. status.Items,
                .. days.Select(day => new ComplianceStatusItem(
                    ComplianceItemKind.Alloggiati,
                    day.Action,
                    day.PropertyId!.Value,
                    null,
                    day.Period,
                    day.PropertyName ?? string.Empty,
                    ComplianceLightRules.OpenAction(day.Action),
                    day.DueAt)),
            ],
            Evaluated = status.Evaluated with { PoliceNotificationPropertyIds = propertyIds.ToHashSet() },
        };

    private async Task<List<ComplianceSummaryItem>> GetSwissNotificationsAsync(HostScope scope, CancellationToken cancellationToken)
    {
        if (swissNotifications is null)
            return [];

        var propertyIds = await db.Properties
            .AsNoTracking()
            .Where(PropertyRentalModeRules.IsShortRent)
            .Where(p => p.OrgId == scope.OrgId)
            .InScope(scope)
            .Select(p => p.Id)
            .ToListAsync(cancellationToken);
        if (propertyIds.Count == 0)
            return [];

        var days = await swissNotifications.ListPendingDaysAsync(scope.OrgId, propertyIds, _clock.TodayInRomeAsDateOnly(), cancellationToken);
        return days
            .Select(d => ComplianceSummaryItem.ForProperty(ComplianceCockpitAction.NotifyGuestsAuthority, d.PropertyId, d.PropertyName) with
            {
                DueAt = d.DueAtUtc,
                Period = d.Day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            })
            .ToList();
    }

    private static ComplianceSummaryItem WithOpenVerdict(ComplianceSummaryItem item) =>
        WithVerdict(item, ComplianceLightRules.OpenAction(item.Action), null);

    /// <summary>
    /// An Alloggiati item of the cockpit that exists today (to send, to resolve) with the light the status gives its stay when the status asks
    /// for the same action; otherwise the light of an item the host has to act on.
    /// </summary>
    private static ComplianceSummaryItem WithStayVerdict(
        ComplianceSummaryItem item,
        IReadOnlyDictionary<Guid, ComplianceStatusItem>? statusOfStay) =>
        statusOfStay is null
            ? item
            : item.BookingId is { } bookingId && statusOfStay.TryGetValue(bookingId, out var stayStatus) && stayStatus.Action == item.Action
                ? WithVerdict(item, stayStatus.Verdict, null)
                : WithOpenVerdict(item);

    private static ComplianceSummaryItem WithVerdict(ComplianceSummaryItem item, ComplianceVerdict verdict, string? period) =>
        item with
        {
            Light = verdict.Light,
            Reason = verdict.Reason,
            Period = period,
            EvidenceClass = verdict.EvidenceClass,
            EvidenceSource = verdict.EvidenceSource,
            LastVerifiedAt = verdict.LastVerifiedAt,
            HandoffTopic = verdict.HandoffTopic,
        };

    private static ComplianceSummarySection StatusSection(ComplianceStatusResult? status, Func<ComplianceStatusItem, bool> belongs)
    {
        if (status is null)
            return ComplianceSummarySection.Empty;

        var matching = status.Items
            .Where(belongs)
            .OrderByDescending(i => i.Verdict.Light)
            .ThenBy(i => i.DueAt ?? DateTime.MaxValue)
            .ThenBy(i => i.Label, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(i => i.Period, StringComparer.Ordinal)
            .ToList();

        return new ComplianceSummarySection(
            matching.Count(i => i.Verdict.NeedsAttention),
            matching.Take(StatusSectionMaxItems).Select(ToSummaryItem).ToList());
    }

    private static ComplianceSummaryItem ToSummaryItem(ComplianceStatusItem item)
    {
        var summaryItem = item.BookingId is { } bookingId
            ? ComplianceSummaryItem.ForBooking(item.Action, bookingId, item.Label)
            : ComplianceSummaryItem.ForProperty(item.Action, item.PropertyId, item.Label);

        IReadOnlyList<ComplianceMissing> missing = item.Verdict.NeedsAttention
            ? [new ComplianceMissing(item.Verdict.Reason, MissingFieldOf(item.Kind))]
            : [];
        var automatic = item is { Kind: ComplianceItemKind.Alloggiati or ComplianceItemKind.Istat, Verdict: { Light: ComplianceLight.Yellow, NeedsAttention: false } };
        return WithVerdict(summaryItem with { DueAt = automatic ? null : item.DueAt, Missing = missing, Automatic = automatic }, item.Verdict, item.Period);
    }

    private static string MissingFieldOf(ComplianceItemKind kind) => kind switch
    {
        ComplianceItemKind.Alloggiati => "alloggiati",
        ComplianceItemKind.Identity => "identity",
        ComplianceItemKind.Connection => "connection",
        ComplianceItemKind.Credentials => "credentials",
        ComplianceItemKind.Istat => "istat",
        ComplianceItemKind.TouristTax => "touristTax",
        ComplianceItemKind.MunicipalityRate => "municipalityRate",
        _ => "compliance",
    };

    internal const int TurnoverSectionMaxItems = 10;

    private async Task<ComplianceSummarySection> GetTurnoversPendingAsync(
        HostScope scope,
        BookingFlowSettingsView? flow,
        CancellationToken cancellationToken)
    {
        var pending = db.StayCheckouts
            .AsNoTracking()
            .Where(c => c.OrgId == scope.OrgId && c.CompletedAt != null && c.PropertyReadyAt == null)
            .InScope(scope)
            .Where(c => c.Booking.Status == BookingStatus.CheckedOut);

        if (flow is { DeclaresReadyWhenCleaningDone: true })
        {
            pending = pending.Where(c => c.PropertyReady == false
                || !(db.ServiceRequests.Any(r => r.OrgId == c.OrgId
                                                 && r.BookingId == c.BookingId
                                                 && r.Category == ServiceCategories.Cleaning
                                                 && r.Status != ServiceRequestStatus.Annullato
                                                 && r.Status != ServiceRequestStatus.Rifiutato)
                     || db.InternalActivities.Any(a => a.OrgId == c.OrgId
                                                       && a.BookingId == c.BookingId
                                                       && a.Action == null
                                                       && a.ActivityType == InternalActivity.CleaningActivityType
                                                       && a.Status != InternalActivity.StatusCancelled)));
        }

        pending = pending
            .Where(c => c.Booking.Property != null && c.Booking.Guest != null && !c.Booking.Guest.IsDeleted
                && c.Booking.Property.Name != "" && c.Booking.Guest.FirstName != "" && c.Booking.Guest.LastName != "")
            .Where(c => !db.Bookings.Any(next =>
                next.PropertyId == c.Booking.PropertyId
                && next.Id != c.BookingId
                && (next.Status == BookingStatus.CheckedIn || next.Status == BookingStatus.CheckedOut)
                && next.CheckInDate >= c.Booking.CheckOutDate));

        var count = await pending.CountAsync(cancellationToken);
        var items = (await pending
                .OrderByDescending(c => c.CompletedAt)
                .Take(TurnoverSectionMaxItems)
                .Select(c => new
                {
                    c.BookingId,
                    PropertyName = c.Booking.Property.Name,
                    GuestName = (c.Booking.Guest.FirstName + " " + c.Booking.Guest.LastName).Trim(),
                })
                .ToListAsync(cancellationToken))
            .Select(c => ComplianceSummaryItem.ForBooking(
                ComplianceCockpitAction.ConfirmPropertyReady,
                c.BookingId,
                string.IsNullOrWhiteSpace(c.GuestName) ? c.PropertyName : $"{c.PropertyName} · {c.GuestName}"))
            .ToList();

        return new ComplianceSummarySection(count, items);
    }

    /// <summary>Most recent items listed per Alloggiati section; the count covers all of them.</summary>
    internal const int AlloggiatiSectionMaxItems = 10;

    /// <summary>
    /// Alloggiati sections of the cockpit (CO-11): errors/rejections, and communications the host must send on the
    /// portal. Every stay whose arrival day has come is counted until it is sent with a receipt or declared sent by
    /// the host, with or without a report row: CasaZen does not transmit, so nothing turns "done" on its own. A no-show (NF-45)
    /// owes no communication and is never listed.
    /// </summary>
    private async Task<(ComplianceSummarySection Failures, ComplianceSummarySection ManualRequired)> GetAlloggiatiSectionsAsync(
        HostScope scope,
        DateTime today,
        IReadOnlyDictionary<Guid, ComplianceStatusItem>? statusOfStay,
        IReadOnlySet<Guid> supersededByStatus,
        CancellationToken cancellationToken)
    {
        var stays = await db.Bookings
            .AsNoTracking()
            .Where(b => b.OrgId == scope.OrgId)
            .InScope(scope)
            .Where(OpenableStayRules.CanShow)
            .Where(AlloggiatiStatusRules.ItalianProperties)
            .Where(b => AlloggiatiStatusRules.ActiveBookingStatuses.Contains(b.Status) && b.NoShowAt == null)
            .Where(b => b.CheckInDate <= today)
            .Select(b => new
            {
                b.Id,
                b.GuestId,
                b.CheckInDate,
                b.CheckOutDate,
                b.ArrivedAt,
                GuestName = (b.Guest.FirstName + " " + b.Guest.LastName).Trim(),
            })
            .ToListAsync(cancellationToken);

        var listed = await ListedStays.OfAsync(db, stays.Select(b => b.Id).ToList(), today, cancellationToken);
        stays = stays.Where(b => listed.TryGetValue(b.Id, out var decision) && decision.Listed).ToList();

        var stayIds = stays.Select(b => b.Id).ToList();
        var reports = (await db.AlloggiatiWebReports
                .AsNoTracking()
                .Where(r => stayIds.Contains(r.BookingId))
                .Select(r => new { r.BookingId, r.GuestId, r.Status, r.UpdatedAt })
                .ToListAsync(cancellationToken))
            .ToLookup(r => r.BookingId);

        var failures = new List<(DateTime CheckIn, ComplianceSummaryItem Item)>();
        var manual = new List<(DateTime CheckIn, ComplianceSummaryItem Item)>();
        foreach (var stay in stays)
        {
            var ofStay = reports[stay.Id].ToList();
            var report = ofStay.FirstOrDefault(r => r.GuestId == stay.GuestId)
                ?? ofStay.OrderByDescending(r => r.UpdatedAt).FirstOrDefault();
            var status = AlloggiatiStatusRules.Effective(report?.Status, stay.CheckInDate, today);
            if (AlloggiatiStatusRules.IsFailure(status))
            {
                failures.Add((stay.CheckInDate, WithStayVerdict(
                    ComplianceSummaryItem.ForBooking(ComplianceCockpitAction.ResolveAlloggiatiFailure, stay.Id, stay.GuestName) with
                    {
                        DueAt = ComplianceDeadlines.Of(
                            ComplianceCockpitAction.ResolveAlloggiatiFailure, stay.CheckInDate, stay.CheckOutDate, stay.ArrivedAt),
                    },
                    statusOfStay)));
            }
            else if (status == AlloggiatiWebStatus.DaInviareManualmente && !supersededByStatus.Contains(stay.Id))
            {
                manual.Add((stay.CheckInDate, WithStayVerdict(
                    ComplianceSummaryItem.ForBooking(ComplianceCockpitAction.SendAlloggiati, stay.Id, stay.GuestName) with
                    {
                        DueAt = ComplianceDeadlines.Of(
                            ComplianceCockpitAction.SendAlloggiati, stay.CheckInDate, stay.CheckOutDate, stay.ArrivedAt),
                    },
                    statusOfStay)));
            }
        }

        return (Section(failures), Section(manual));

        static ComplianceSummarySection Section(List<(DateTime CheckIn, ComplianceSummaryItem Item)> items) =>
            new(items.Count, items
                .OrderByDescending(i => i.CheckIn)
                .Take(AlloggiatiSectionMaxItems)
                .Select(i => i.Item)
                .ToList());
    }

    public async Task<CheckoutWizardState> StartCheckoutWizardAsync(
        Guid bookingId,
        bool registerArrival = false,
        CancellationToken cancellationToken = default)
    {
        await stayLifecycle.StartCheckOutAsync(bookingId, registerArrival, cancellationToken);
        return await BuildCheckoutStateAsync(bookingId, cancellationToken);
    }

    public Task<CheckoutWizardState> GetCheckoutWizardAsync(Guid bookingId, CancellationToken cancellationToken = default) =>
        BuildCheckoutStateAsync(bookingId, cancellationToken);

    public async Task<CheckoutWizardState> SaveCheckoutProgressAsync(
        Guid bookingId,
        StayCheckoutProgress progress,
        CancellationToken cancellationToken = default)
    {
        await stayLifecycle.SaveCheckoutProgressAsync(bookingId, progress, cancellationToken);
        return await BuildCheckoutStateAsync(bookingId, cancellationToken);
    }

    public async Task<CheckoutWizardState> CompleteCheckoutWizardAsync(
        Guid bookingId,
        string userId,
        CompleteCheckoutWizardInput input,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!input.ConfirmDeparture)
            throw new DomainRuleException(BookingErrorCodes.DepartureNotConfirmed, "CheckoutDepartureNotConfirmed");

        var cleaning = input.CleaningChoice ?? (input.SupplierOrgId is null ? null : CheckoutCleaningChoice.Request);
        if ((cleaning == CheckoutCleaningChoice.Request && input.SupplierOrgId is null)
            || (cleaning == CheckoutCleaningChoice.Skip && input.SupplierOrgId is not null))
            throw new DomainRuleException(BookingErrorCodes.CleaningChoiceInvalid, "CheckoutCleaningChoiceInvalid");

        var turnover = cleaning == CheckoutCleaningChoice.Request && input.SupplierOrgId is { } supplierOrgId
            ? new StayTurnoverRequest(userId, supplierOrgId, input.ServiceCategory, input.ServiceNotes)
            : null;

        var checkOut = new StayCheckOut(input.RegisterArrival, turnover)
        {
            Wizard = new StayCheckoutDeclaration(
                cleaning == CheckoutCleaningChoice.Skip,
                input.TouristTaxCollection,
                input.PropertyReady == true,
                input.PropertyNotes)
            {
                TouristTaxNotDueReason = input.TouristTaxNotDueReason,
            },
        };
        await stayLifecycle.CheckOutAsync(bookingId, checkOut, cancellationToken);

        var state = await BuildCheckoutStateAsync(bookingId, cancellationToken);
        logger.LogInformation(
            "Checkout wizard completed for booking {BookingId} (cleaning: {Cleaning}, tourist tax: {TouristTax}, property ready: {PropertyReady})",
            bookingId,
            cleaning,
            input.TouristTaxCollection,
            state.PropertyReady);
        return state;
    }

    public async Task<CheckoutWizardState> ConfirmPropertyReadyAsync(
        Guid bookingId,
        string? notes,
        CancellationToken cancellationToken = default)
    {
        await stayLifecycle.ConfirmPropertyReadyAsync(bookingId, notes, cancellationToken);
        return await BuildCheckoutStateAsync(bookingId, cancellationToken);
    }

    private async Task<CheckoutWizardState> BuildCheckoutStateAsync(Guid bookingId, CancellationToken cancellationToken)
    {
        var booking = await db.Bookings
            .AsNoTracking()
            .Include(b => b.Property)
            .Include(b => b.Guest)
            .FirstOrDefaultAsync(b => b.Id == bookingId, cancellationToken)
            ?? throw new NotFoundException($"Booking {bookingId} not found") { Code = "booking_not_found", MessageKey = "BookingNotFound" };
        var checkout = await db.StayCheckouts
            .AsNoTracking()
            .FirstOrDefaultAsync(c => c.BookingId == bookingId, cancellationToken);

        var alloggiatiStatus = await alloggiatiWebService.GetStatusAsync(bookingId);
        var alloggiati = new CheckoutAlloggiatiSummary(
            alloggiatiStatus.Status,
            AlloggiatiStatusRules.IsSent(alloggiatiStatus.Status),
            alloggiatiStatus.DeadlineAt,
            alloggiatiStatus.IsOverdue,
            alloggiatiStatus.DataComplete);
        var touristTax = new CheckoutTouristTaxSummary(
            RecordedTouristTax(booking),
            await IsTouristTaxCollectedOnlineAsync(booking, cancellationToken),
            checkout?.TouristTaxCollection,
            checkout?.TouristTaxNotDueReason);
        var guestNotification = await CheckoutGuestNotificationAsync(booking, alloggiatiStatus.GuestNotification, cancellationToken);

        return new CheckoutWizardState(
            booking,
            checkout,
            BuildCheckoutSteps(booking, checkout, alloggiati, guestNotification),
            alloggiati,
            touristTax,
            guestNotification)
        {
            CleaningProposal = booking.Status == BookingStatus.CheckedOut
                ? null
                : await stayLifecycle.ProposeCleaningAsync(bookingId, cancellationToken),
        };
    }

    private async Task<CheckoutGuestNotification> CheckoutGuestNotificationAsync(
        Booking booking,
        GuestNotificationKind kind,
        CancellationToken cancellationToken)
    {
        var day = DateOnly.FromDateTime(booking.CheckInDate);
        if (kind == GuestNotificationKind.Alloggiati)
            return new CheckoutGuestNotification(kind, null, day, null);

        if (!AlloggiatiStatusRules.ActiveBookingStatuses.Contains(booking.Status) || booking.NoShowAt is not null)
            return new CheckoutGuestNotification(kind, SwissStayNotificationState.NotOwed, day, null);

        try
        {
            var (state, dueAt) = kind == GuestNotificationKind.Ticino
                ? await TicinoDayStateAsync(booking.PropertyId, day, cancellationToken)
                : await CantonDayStateAsync(booking.PropertyId, day, cancellationToken);
            return new CheckoutGuestNotification(kind, state, day, dueAt);
        }
        catch (Exception ex) when (ex is DomainException or NotFoundException)
        {
            logger.LogInformation(
                "Swiss notification of the arrival day of booking {BookingId} not readable in the checkout wizard: {Error}", booking.Id, ex.GetType().Name);
            return new CheckoutGuestNotification(kind, SwissStayNotificationState.Unknown, day, null);
        }
    }

    private async Task<(SwissStayNotificationState State, DateTime? DueAt)> TicinoDayStateAsync(
        Guid propertyId,
        DateOnly day,
        CancellationToken cancellationToken)
    {
        if (ticinoNotifications is null)
            return (SwissStayNotificationState.Unknown, null);

        var ticinoDay = await ticinoNotifications.GetDayAsync(propertyId, day, cancellationToken);
        return (ticinoDay.AlreadyDeclared ? SwissStayNotificationState.Notified : SwissStayNotificationState.ToNotify, ticinoDay.DueAtUtc);
    }

    private async Task<(SwissStayNotificationState State, DateTime? DueAt)> CantonDayStateAsync(
        Guid propertyId,
        DateOnly day,
        CancellationToken cancellationToken)
    {
        // The duty of the other cantons is read only behind the module of the regimes: while it is off nobody may read the host's answer.
        if (swissNotifications is null || featureFlags?.IsEnabled(FeatureFlags.GuestRegistrationRegimes) != true)
            return (SwissStayNotificationState.Unknown, null);

        var cantonDay = await swissNotifications.GetDayAsync(propertyId, day, cancellationToken);
        return cantonDay.EffectiveDuty switch
        {
            GuestRegistrationEffectiveDuty.NotRequired => (SwissStayNotificationState.NotRequired, null),
            GuestRegistrationEffectiveDuty.Required => (
                cantonDay.AlreadyDeclared ? SwissStayNotificationState.Notified : SwissStayNotificationState.ToNotify, cantonDay.DueAtUtc),
            _ => (SwissStayNotificationState.Unknown, cantonDay.DueAtUtc),
        };
    }

    private static decimal? RecordedTouristTax(Booking booking) =>
        booking.Source is BookingSource.Direct or BookingSource.Manual && booking.TouristTax > 0
            ? booking.TouristTax
            : null;

    private async Task<bool> IsTouristTaxCollectedOnlineAsync(Booking booking, CancellationToken cancellationToken)
    {
        if (booking.Source != BookingSource.Direct || booking.PaymentOption == PaymentOption.OnSite || booking.TouristTax <= 0)
            return false;

        return await db.Payments
            .AsNoTracking()
            .AnyAsync(p => p.BookingId == booking.Id
                           && p.StripePaymentIntentId != null
                           && (booking.PaymentOption != PaymentOption.Deposit || p.Description != BookingDepositRules.PaymentDescription)
                           && (p.Status == PaymentStatus.Completed || p.Status == PaymentStatus.PartiallyRefunded),
                cancellationToken);
    }

    private async Task<Property?> LoadPropertyAsync(Guid propertyId, CancellationToken cancellationToken) =>
        await db.Properties.FirstOrDefaultAsync(p => p.Id == propertyId, cancellationToken);

    private async Task<IReadOnlyList<ComplianceActivationStep>> BuildActivationStepsAsync(
        Property property,
        CancellationToken cancellationToken)
    {
        // Base data, CIN, documents and safety checklist: the single evaluation shared with the activation, the
        // re-evaluation after every change and the nightly check (CO-06).
        var blockingSteps = await complianceStatus.GetBlockingStepsAsync(property, cancellationToken);

        var touristTax = await ResolveTouristTaxAsync(property, cancellationToken);

        var icalComplete = await db.PropertyICalFeeds
            .AnyAsync(f => f.PropertyId == property.Id && f.ImportUrl != null && f.ImportUrl != "", cancellationToken);

        return
        [
            .. blockingSteps,
            BuildTouristTaxStep(touristTax),
            new ComplianceActivationStep(
                "ical",
                "Sincronizzazione calendario",
                icalComplete ? "complete" : "warning",
                false)
            {
                LabelKey = "ActivationStepIcal",
                MessageKey = icalComplete ? null : "ActivationIcalRecommended",
            },
        ];
    }

    /// <summary>
    /// Tourist tax step (PLANNING Wizard 1, step 5): a warning, never a blocker (A5-06). It shows the rate of the
    /// comune when CasaZen has one in force today, otherwise a warning with the public page of the comune, if any.
    /// </summary>
    private static ComplianceActivationStep BuildTouristTaxStep(TouristTaxActivationInfo touristTax)
    {
        var step = new ComplianceActivationStep(
            "tourist-tax",
            "Imposta di soggiorno",
            touristTax.Rate is null ? "warning" : "complete",
            false)
        {
            LabelKey = "ActivationStepTouristTax",
            TouristTax = touristTax,
        };

        if (touristTax.Switzerland is { } swiss)
        {
            return swiss.Gap switch
            {
                SwissTouristTaxGap.None => step with { Status = "complete" },
                SwissTouristTaxGap.MunicipalityUnknown => step with { MessageKey = "ActivationTouristTaxSwissMunicipalityUnknown" },
                _ => step with { MessageKey = "ActivationTouristTaxSwissNoRule", MessageArgs = [swiss.Canton ?? string.Empty] },
            };
        }

        if (touristTax.Rate is not null)
            return step;

        if (string.IsNullOrWhiteSpace(touristTax.City))
            return step with { MessageKey = "ActivationTouristTaxCityMissing" };

        return touristTax.CategoryRequired
            ? step with { MessageKey = "ActivationTouristTaxCategoryRequired", MessageArgs = [touristTax.City] }
            : step with { MessageKey = "ActivationTouristTaxNoRate", MessageArgs = [touristTax.City] };
    }

    private async Task<TouristTaxActivationInfo> ResolveTouristTaxAsync(
        Property property,
        CancellationToken cancellationToken)
    {
        var city = property.City?.Trim() ?? string.Empty;
        if (FiscalDocumentRules.IsSwiss(property.Country))
            return new TouristTaxActivationInfo(city, null, null) { Switzerland = await SwissTouristTaxAsync(property, cancellationToken) };

        if (city.Length == 0)
            return new TouristTaxActivationInfo(city, null, null);

        // Same lookup as the checkout and the calculator (BK-03): by the ISTAT code of the comune the host chose (SU-04),
        // by the normalized city name for a property without one; rate in force today in Europe/Rome and in season. The
        // property has no accommodation category, so category rates do not apply.
        var today = _clock.TodayInRomeAsDateOnly();
        var ratesInForce = await touristTaxQuoteService.GetRatesInForceAsync(
            TouristTaxComune.ForProperty(property), today, cancellationToken);
        var rate = TouristTaxCalculator.RateFor(ratesInForce, today);
        var categoryRequired = rate is null
            && ratesInForce.Any(r => !string.IsNullOrWhiteSpace(r.AccommodationCategory));

        // Only a page with an approved revision is public (SE-01); the wizard never links a draft or a withdrawn page.
        // The page of a comune is found by its ISTAT code: the one the host chose from the official list, or, for a property
        // without one, the comune that has exactly this name (a link to show, never stored).
        string? publicPageSlug = null;
        var pageCode = property.ComuneIstatCode ?? await FindComuneCodeByUniqueNameAsync(city, cancellationToken);
        if (pageCode is { } istatCode)
        {
            var hasPublicPage = await db.SeoContentPages
                .AsNoTracking()
                .AnyAsync(p => p.PageType == SeoPageType.TouristTaxCalc
                               && p.ComuneCode == istatCode
                               && p.PublishedRevisionId != null,
                    cancellationToken);
            if (hasPublicPage)
            {
                var name = await db.Comuni.AsNoTracking()
                    .Where(c => c.IstatCode == istatCode)
                    .Select(c => c.Name)
                    .FirstOrDefaultAsync(cancellationToken);
                publicPageSlug = string.IsNullOrEmpty(name) ? null : ComuneNames.Slugify(name);
            }
        }

        return new TouristTaxActivationInfo(city, rate, publicPageSlug) { CategoryRequired = categoryRequired };
    }

    private async Task<SwissActivationTouristTax> SwissTouristTaxAsync(Property property, CancellationToken cancellationToken)
    {
        var place = await new PropertySwissPlaceResolver(db).ResolveAsync(property, cancellationToken);
        if (place is not { IsKnown: true, CantonCode: { } found })
            return new SwissActivationTouristTax(null, SwissTouristTaxGap.MunicipalityUnknown, null, StayCurrency.SwissFranc, null, null, null);

        var canton = found.Trim().ToUpperInvariant();
        var rule = swissTouristTax?.Value.RuleOn(canton, _clock.TodayInRomeAsDateOnly());
        return rule is null
            ? new SwissActivationTouristTax(canton, SwissTouristTaxGap.CantonRateUnknown, null, StayCurrency.SwissFranc, null, null, null)
            : new SwissActivationTouristTax(
                canton,
                SwissTouristTaxGap.None,
                rule.RatePerPersonPerNight,
                StayCurrency.SwissFranc,
                SwissStayTouristTax.AgeRulesApply(canton) ? SwissStayTouristTax.TicinoMinimumAge : null,
                rule.ValidFrom,
                rule.SourceUrl);
    }

    /// <summary>ISTAT code of the only active comune with this name; <c>null</c> when none or more than one has it.</summary>
    private async Task<string?> FindComuneCodeByUniqueNameAsync(string city, CancellationToken cancellationToken)
    {
        var normalized = ComuneNames.Normalize(city);
        if (normalized.Length == 0)
            return null;

        var codes = await db.Comuni
            .AsNoTracking()
            .Where(c => c.IsActive && c.NormalizedName == normalized)
            .Select(c => c.IstatCode)
            .Take(2)
            .ToListAsync(cancellationToken);
        return codes.Count == 1 ? codes[0] : null;
    }

    /// <summary>
    /// The 5 steps of the check-out wizard (CO-17): stay summary and departure, Alloggiati, cleaning, tourist tax,
    /// property ready. None blocks the check-out except the confirmation of the departure: what is left open is shown
    /// (warning) and, for the property, stays in the cockpit as a turnover to close.
    /// </summary>
    private static IReadOnlyList<ComplianceActivationStep> BuildCheckoutSteps(
        Booking booking,
        StayCheckout? checkout,
        CheckoutAlloggiatiSummary alloggiati,
        CheckoutGuestNotification guestNotification)
    {
        var checkedOut = booking.Status == BookingStatus.CheckedOut;

        var departure = new ComplianceActivationStep(
            CheckoutWizardSteps.StaySummary,
            "Riepilogo soggiorno",
            checkedOut || checkout?.DepartureConfirmed == true ? "complete" : "pending",
            true)
        { LabelKey = "CheckoutStepStaySummary" };

        var policeStep = guestNotification.SwissState is { } swissState
            ? SwissNotificationStep(swissState)
            : AlloggiatiStep(alloggiati);

        var cleaningChosen = checkout?.CleaningChoice is not null || checkout?.CleaningRequestId is not null;
        var cleaning = new ComplianceActivationStep(
            CheckoutWizardSteps.Cleaning,
            "Pulizie",
            cleaningChosen ? "complete" : checkedOut ? "warning" : "pending",
            false)
        { LabelKey = "CheckoutStepCleaning" };

        var taxDeclared = checkout?.TouristTaxCollection is not null;
        var touristTax = new ComplianceActivationStep(
            CheckoutWizardSteps.TouristTax,
            "Imposta di soggiorno",
            taxDeclared ? "complete" : checkedOut ? "warning" : "pending",
            false)
        {
            LabelKey = "CheckoutStepTouristTax",
            MessageKey = !taxDeclared && checkedOut ? "CheckoutTouristTaxNotDeclared" : null,
        };

        var ready = checkout?.PropertyReadyAt is not null;
        var propertyReady = new ComplianceActivationStep(
            CheckoutWizardSteps.PropertyReady,
            "Proprietà pronta",
            ready ? "complete" : checkedOut ? "warning" : "pending",
            false)
        {
            LabelKey = "CheckoutStepPropertyReady",
            MessageKey = !ready && checkedOut ? "CheckoutPropertyNotReady" : null,
        };

        return [departure, policeStep, cleaning, touristTax, propertyReady];
    }

    private static ComplianceActivationStep AlloggiatiStep(CheckoutAlloggiatiSummary alloggiati)
    {
        var policeComplete = alloggiati.Sent || AlloggiatiStatusRules.IsNotDue(alloggiati.Status);
        return new ComplianceActivationStep(
            CheckoutWizardSteps.Alloggiati,
            "Alloggiati Web",
            policeComplete ? "complete" : "warning",
            false)
        {
            LabelKey = "CheckoutStepAlloggiati",
            MessageKey = policeComplete
                ? null
                : AlloggiatiStatusRules.IsFailure(alloggiati.Status)
                    ? "CheckoutAlloggiatiFailed"
                    : "CheckoutAlloggiatiNotSent",
        };
    }

    private static ComplianceActivationStep SwissNotificationStep(SwissStayNotificationState state)
    {
        var done = StayGuestNotification.IsDone(state);
        return new ComplianceActivationStep(
            CheckoutWizardSteps.Alloggiati,
            "Notifica degli ospiti",
            done ? "complete" : "warning",
            false)
        {
            LabelKey = "CheckoutStepGuestNotification",
            MessageKey = done
                ? null
                : state == SwissStayNotificationState.ToNotify
                    ? "CheckoutSwissNotificationNotDone"
                    : "CheckoutSwissNotificationToCheck",
        };
    }

}
