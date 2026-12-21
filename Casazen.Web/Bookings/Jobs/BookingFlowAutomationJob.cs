using Casazen.Core.Entities;
using Casazen.Core.Features;
using Casazen.Infrastructure.Bookings.Services;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Hangfire;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Web.BackgroundJobs;

public sealed class BookingFlowAutomationJob(
    AppDbContext db,
    IBookingFlowSettingsService flowSettings,
    IStayLifecycleService stayLifecycle,
    ILogger<BookingFlowAutomationJob> logger,
    TimeProvider? timeProvider = null,
    IFeatureFlags? features = null)
{
    public const string RecurringJobId = "booking-flow-automation";

    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    [DisableConcurrentExecution(JobLockTimeouts.DefaultSeconds)]
    public Task ExecuteAsync() => RunAsync(agreementsOnly: false);

    [DisableConcurrentExecution(JobLockTimeouts.DefaultSeconds)]
    public Task ExecuteAgreementsAsync() => RunAsync(agreementsOnly: true);

    private async Task RunAsync(bool agreementsOnly)
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        var today = _clock.TodayInRome();
        var timed = features?.IsEnabled(FeatureFlags.BookingFlowAgreedTimes) == true;
        var orders = db.GuestHostExtraOrders.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]);
        var agreed = orders.Where(o => o.AgreedTime != null && o.AgreedCalendar != null);
        // Candidate dates span both sides of the international date line. Only local instants decide the transition.
        var latest = today.AddDays(1);
        var arrivalLimit = latest.AddDays(1);
        var oldest = today.AddDays(-1 - BookingFlowRules.AutomationLookbackDays);

        // A code release alone cannot confirm physical entry. Leave these arrivals to the host.
        var codes = db.PropertyAccessCodes.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]);
        var stays = await db.Bookings
            .IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .AsNoTracking()
            .Where(b => b.NoShowAt == null && (!agreementsOnly || agreed.Any(o => o.OrgId == b.OrgId && o.BookingId == b.Id)))
            .Where(b =>
                (b.Status == BookingStatus.Confirmed &&
                    ((b.CheckInDate >= oldest && b.CheckInDate < arrivalLimit) || (b.CheckOutDate >= oldest && b.CheckOutDate <= latest))) ||
                (b.Status == BookingStatus.CheckedIn && b.CheckOutDate <= latest &&
                    (b.CheckOutDate >= oldest || b.CheckoutWizardStartedAt != null)))
            .Where(b => b.Status != BookingStatus.Confirmed ||
                !codes.Any(c => c.OrgId == b.OrgId && c.PropertyId == b.PropertyId))
            .Select(b => new Stay(b.Id, b.OrgId, b.Status, b.CheckInDate, b.CheckOutDate, b.Property.CheckOutBy,
                b.Property.Timezone, b.Property.CheckInFrom, b.CheckoutWizardStartedAt != null, b.ExpectedArrivalTime))
            .ToListAsync();
        if (stays.Count == 0)
            return;

        var agreements = await AgreedStayTimes.ForBookingsAsync(orders, stays.Select(s => s.Id), CancellationToken.None);
        if (!timed)
        {
            var first = today.AddDays(-BookingFlowRules.AutomationLookbackDays);
            stays.RemoveAll(s => !agreements.Contains((s.OrgId, s.Id)) && (agreementsOnly ||
                !(s.Status == BookingStatus.Confirmed && s.CheckInDate >= first && s.CheckInDate < today ||
                  s.CheckOutDate <= today && (s.CheckOutDate >= first || s.WizardStarted))));
            if (stays.Count == 0)
                return;
        }

        var flows = await flowSettings.GetManyAsync(stays.Select(s => s.OrgId).ToList());
        int arrivals = 0, departures = 0;
        foreach (var stay in stays)
        {
            var flow = flows[stay.OrgId];
            try
            {
                var times = AgreedStayTimes.Resolve(
                    stay.CheckInFrom, stay.CheckOutBy, agreements[(stay.OrgId, stay.Id)]);
                var step = StepOf(stay, flow, today, now, times);
                if (!timed)
                {
                    // Turning off new agreements must neither invalidate a paid time nor change unrelated transitions.
                    var legacy = agreementsOnly ? null : StepOf(stay, flow, today, now);
                    if (times.LateCheckOut && legacy == BookingFlowAutomaticStep.Departure)
                        legacy = null;
                    step = step switch
                    {
                        BookingFlowAutomaticStep.Arrival when times.EarlyCheckIn => step,
                        BookingFlowAutomaticStep.Departure when times.LateCheckOut => step,
                        _ => legacy,
                    };
                }
                switch (step)
                {
                    case BookingFlowAutomaticStep.Departure:
                        if (await stayLifecycle.CheckOutAutomaticallyAsync(stay.Id, registerArrival: stay.Status == BookingStatus.Confirmed) is not null)
                            departures++;
                        break;
                    case BookingFlowAutomaticStep.Arrival:
                        if (await stayLifecycle.RegisterArrivalAutomaticallyAsync(stay.Id) is not null)
                            arrivals++;
                        break;
                }
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "The booking flow could not move booking {BookingId} of org {OrgId}", stay.Id, stay.OrgId);
            }
        }

        if (arrivals + departures > 0)
            logger.LogInformation("Booking flow: {Arrivals} arrivals and {Departures} departures registered automatically", arrivals, departures);
    }

    public static BookingFlowAutomaticStep? StepOf(Stay stay, BookingFlowSettingsView flow, DateTime todayInRome, DateTime nowUtc,
        AgreedStayTimes? times = null)
    {
        if (stay.Status is not (BookingStatus.Confirmed or BookingStatus.CheckedIn))
            return null;

        if (times is not null)
        {
            var localDate = TimeZoneInfo.ConvertTimeFromUtc(nowUtc, RomeCalendar.ZoneOf(stay.Timezone)).Date;
            var oldest = localDate.AddDays(-BookingFlowRules.AutomationLookbackDays);
            if (stay.CheckOutDate.Date < oldest && !(stay.Status == BookingStatus.CheckedIn && stay.WizardStarted))
                return null;
        }

        var departureDue = times is null
            ? stay.CheckOutDate.Date <= todayInRome.Date && CheckOutInstantUtc(stay) <= nowUtc
            : times.DepartureUtc(stay.CheckOutDate, stay.Timezone) <= nowUtc;
        if (flow.RegistersDeparture && departureDue && (stay.Status == BookingStatus.CheckedIn || flow.RegistersArrival))
            return BookingFlowAutomaticStep.Departure;

        if (flow.RegistersArrival && stay.Status == BookingStatus.Confirmed && (times is null
            ? stay.CheckInDate.Date < todayInRome.Date
            : times.RegistrationUtc(stay.CheckInDate, stay.Timezone, stay.ExpectedArrivalTime) <= nowUtc))
            return BookingFlowAutomaticStep.Arrival;

        return null;
    }

    public static DateTime CheckOutInstantUtc(Stay stay) =>
        RomeCalendar.ToUtc(
            DateOnly.FromDateTime(stay.CheckOutDate),
            stay.CheckOutBy ?? BookingFlowRules.FallbackCheckOutTime,
            RomeCalendar.ZoneOf(stay.Timezone));

    public sealed record Stay(
        Guid Id,
        Guid OrgId,
        BookingStatus Status,
        DateTime CheckInDate,
        DateTime CheckOutDate,
        TimeOnly? CheckOutBy,
        string? Timezone,
        TimeOnly? CheckInFrom = null,
        bool WizardStarted = false,
        string? ExpectedArrivalTime = null);
}
