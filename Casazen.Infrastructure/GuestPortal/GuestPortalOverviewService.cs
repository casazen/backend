using System.Globalization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.GuestPortal;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Bookings.Services;
using Casazen.Infrastructure.Octorate;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.GuestPortal;

/// <inheritdoc cref="IGuestPortalOverviewService"/>
/// <remarks>
/// <list type="bullet">
/// <item><b>Sections</b>: every registered <see cref="IGuestPortalSection"/> is asked, one after the other, in order; one that is not offered
/// (<c>null</c>) is left out, one that throws is logged with the id of the link and its key and left out, never a 500. A key registered twice keeps
/// the first.</item>
/// <item><b>Next step</b>: the registered <see cref="IGuestPortalNextStep"/> are asked by priority, lowest first; the first step that opens a section of
/// the overview wins. One that throws is logged and skipped.</item>
/// <item><b>Features</b>: the paid services need every <see cref="IGuestPortalPolicy"/> to agree (one that throws counts as a «no»); the services of
/// the suppliers need them and <c>Features:GuestPortalSupplierServices</c>; the automatic replies <c>Features:GuestPortalAutoReplies</c>.</item>
/// <item><b>Reserved data</b>: the summary carries the name and the town of the house, never its address; nothing reserved is read here.</item>
/// </list>
/// </remarks>
public sealed class GuestPortalOverviewService(
    AppDbContext db,
    IEnumerable<IGuestPortalSection> sections,
    IEnumerable<IGuestPortalNextStep> nextSteps,
    IEnumerable<IGuestPortalPolicy> policies,
    IFeatureFlags featureFlags,
    ILogger<GuestPortalOverviewService> logger,
    IHostEnvironment hostEnvironment,
    GuestSupplierOrders supplierOrders,
    IConfiguration configuration) : IGuestPortalOverviewService
{
    public async Task<GuestPortalOverview?> GetAsync(PortalContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        var facts = await (
                from b in db.Bookings.IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
                join p in db.Properties.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]) on b.PropertyId equals p.Id
                join o in db.Orgs on b.OrgId equals o.Id
                where b.Id == context.BookingId && b.OrgId == context.OrgId && p.OrgId == context.OrgId
                select new { b.BookingCode, b.NumberOfGuests, GuestFirstName = b.Guest.FirstName, PropertyName = p.Name, p.City, p.CheckInFrom, p.CheckOutBy, p.PhotoUrls, Org = o })
            .AsNoTracking()
            .FirstOrDefaultAsync(cancellationToken);
        if (facts is null)
            return null;

        var stay = new GuestPortalStay(
            facts.PropertyName,
            facts.City,
            IsoDay(context.CheckInDate),
            IsoDay(context.CheckOutDate),
            Math.Max(0, (context.CheckOutDate.Date - context.CheckInDate.Date).Days),
            facts.NumberOfGuests,
            StatusWord(context.Status),
            BookingCodes.Format(facts.BookingCode),
            context.IsOta,
            context.IsDirect);

        var times = await AgreedStayTimes.ForBookingAsync(db, context.OrgId, context.BookingId,
            facts.CheckInFrom, facts.CheckOutBy, cancellationToken);
        stay = stay with
        {
            AgreedCheckInTime = times.EarlyCheckIn ? times.Arrival.ToString("HH:mm", CultureInfo.InvariantCulture) : null,
            AgreedCheckOutTime = times.LateCheckOut ? times.Departure.ToString("HH:mm", CultureInfo.InvariantCulture) : null,
        };

        var views = await SectionsAsync(context, cancellationToken);
        var nextStep = await NextStepAsync(context, views, cancellationToken);
        var policyAllowsSales = await CanShowPaidServicesAsync(context, cancellationToken);
        var workspace = CommercialEntitlements.Resolve(facts.Org, configuration);
        var features = new GuestPortalFeatures(
            policyAllowsSales && workspace.Active,
            policyAllowsSales && featureFlags.IsEnabled(FeatureFlags.GuestPortalSupplierServices) &&
                await HasSupplierServicesAsync(context, workspace, cancellationToken),
            featureFlags.IsEnabled(FeatureFlags.GuestPortalAutoReplies) && workspace.Modules.Contains(CommercialAddon.Ai),
            await HasSyncedChannelConversationAsync(context, cancellationToken));

        var redesign = featureFlags.IsEnabled(FeatureFlags.GuestPortalRedesign);
        return new GuestPortalOverview(
            stay,
            GuestPortalBranding.From(facts.Org),
            context.Language,
            views,
            nextStep,
            context.CanSeeReserved,
            context.CheckInCompleted,
            features,
            redesign ? Photos(facts.PhotoUrls, facts.Org.HeroImageUrl) : null,
            redesign ? new GuestPortalWelcome(FirstName(facts.GuestFirstName), Clock(facts.CheckInFrom), Clock(facts.CheckOutBy)) : null,
            context.IdentityRequested);
    }

    // Only the first word of the first name: the greeting must not echo a full name a host typed into the wrong field.
    internal static string? FirstName(string? value)
    {
        var first = value?.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        return string.IsNullOrEmpty(first) ? null : first;
    }

    private static string? Clock(TimeOnly? time) => time?.ToString("HH:mm", CultureInfo.InvariantCulture);

    internal const int MaxPhotos = 8;

    // Only https photos: the portal page is served over https and a mixed-content image would break or leak the visit.
    internal static IReadOnlyList<string> Photos(IEnumerable<string>? propertyPhotos, string? orgHero)
    {
        var photos = (propertyPhotos ?? []).Select(url => url?.Trim()).Where(IsHttps).Distinct(StringComparer.Ordinal).Take(MaxPhotos).ToList();
        if (photos.Count == 0 && IsHttps(orgHero?.Trim()))
            photos.Add(orgHero!.Trim());
        return photos!;
    }

    private static bool IsHttps(string? url) =>
        !string.IsNullOrEmpty(url) && Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps;

    internal static string IsoDay(DateTime day) =>
        DateOnly.FromDateTime(day).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    internal static string StatusWord(BookingStatus status) => status switch
    {
        BookingStatus.Confirmed => "confirmed",
        BookingStatus.CheckedIn => "checkedIn",
        BookingStatus.CheckedOut => "checkedOut",
        BookingStatus.Cancelled => "cancelled",
        _ => "pending",
    };

    private async Task<bool> HasSupplierServicesAsync(PortalContext context, CommercialEntitlements workspace, CancellationToken ct)
    {
        var ordersEnabled = GuestSupplierCheckout.OrdersEnabled(configuration);
        if (!workspace.Modules.Contains("operations"))
            return ordersEnabled && await supplierOrders.ForStay(context).AnyAsync(ct);

        return ordersEnabled || await supplierOrders.PublishedTrustedServices(context.OrgId, context.PropertyId,
            await supplierOrders.AllowsRegionalSuppliersAsync(context.OrgId, context.PropertyId, ct)).AnyAsync(ct);
    }

    private async Task<bool> HasSyncedChannelConversationAsync(PortalContext context, CancellationToken ct)
    {
        if (!context.IsOta || !featureFlags.IsEnabled(FeatureFlags.OctorateConnector)
            || OtaChannelMapper.Of(context.Source) is not { } channel)
            return false;

        var environment = OctorateEnvironments.Of(hostEnvironment);
        var conversations =
            from thread in db.OtaMessageThreads
            join mapping in db.OctorateListingMappings
                on new { thread.OrgId, thread.PropertyId, thread.OctorateAccommodationId }
                equals new { mapping.OrgId, mapping.PropertyId, mapping.OctorateAccommodationId }
            join sync in db.OtaMessageSyncStates
                on new { mapping.OrgId, mapping.ConnectionId, mapping.OctorateAccommodationId }
                equals new { sync.OrgId, sync.ConnectionId, sync.OctorateAccommodationId }
            join connection in db.OctorateConnections
                on new { mapping.OrgId, mapping.ConnectionId } equals new { connection.OrgId, ConnectionId = connection.Id }
            where thread.OrgId == context.OrgId && thread.PropertyId == context.PropertyId && thread.BookingId == context.BookingId
                && thread.ChannelSource == channel && thread.Kind == OtaThreadKind.Reservation && !thread.IsArchived && thread.AnonymizedAt == null
                && mapping.Status == OctorateMappingStatus.Confirmed && connection.Status == OctorateConnectionStatus.Connected
                && connection.Environment == environment
                && sync.LastRecentPassAt != null && sync.LastError == null
            select thread;
        return await conversations.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).AnyAsync(ct);
    }

    private async Task<List<GuestPortalSectionView>> SectionsAsync(PortalContext context, CancellationToken cancellationToken)
    {
        var views = new List<GuestPortalSectionView>();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var section in sections.OrderBy(s => s.Order).ThenBy(s => s.Key, StringComparer.Ordinal))
        {
            GuestPortalSectionStatus? status;
            try
            {
                status = await section.GetStateAsync(context, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Guest portal section {SectionKey} failed for link {LinkId}: left out of the overview", section.Key, context.LinkId);
                continue;
            }

            if (status is null)
                continue;

            if (!keys.Add(section.Key))
            {
                logger.LogWarning("Guest portal section {SectionKey} is registered twice: {SectionType} is left out", section.Key, section.GetType().Name);
                continue;
            }

            views.Add(new GuestPortalSectionView(section.Key, section.Order, GuestPortalSectionStates.WireName(status.State), status.Badge));
        }

        return views;
    }

    private async Task<GuestPortalStep?> NextStepAsync(
        PortalContext context,
        IReadOnlyCollection<GuestPortalSectionView> views,
        CancellationToken cancellationToken)
    {
        foreach (var proposer in nextSteps.OrderBy(p => p.Priority))
        {
            GuestPortalStep? step;
            try
            {
                step = await proposer.GetAsync(context, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Guest portal next step {Proposer} failed for link {LinkId}: skipped", proposer.GetType().Name, context.LinkId);
                continue;
            }

            if (step is not null && views.Any(v => string.Equals(v.Key, step.Section, StringComparison.Ordinal)))
                return step;
        }

        return null;
    }

    private async Task<bool> CanShowPaidServicesAsync(PortalContext context, CancellationToken cancellationToken)
    {
        foreach (var policy in policies)
        {
            try
            {
                if (!await policy.CanShowPaidServicesAsync(context, cancellationToken))
                    return false;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Guest portal policy {Policy} failed for link {LinkId}: the paid services are hidden", policy.GetType().Name, context.LinkId);
                return false;
            }
        }

        return true;
    }
}
