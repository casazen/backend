using Casazen.Core.Authorization;
using Casazen.Core.Dashboard.Contracts;
using Casazen.Core.Dashboard.Entities;
using Casazen.Core.Dashboard.Reports;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Email;
using Casazen.Infrastructure.Email.Templates;
using Casazen.Infrastructure.External;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Dashboard.Reports;

public sealed class ReportEmailService(
    AppDbContext db,
    IUserAuthorizationSnapshotStore snapshots,
    IContextAuthorizationService permissions,
    IHostScopeResolver scopes,
    ReportEmailDocument document,
    IEmailService email,
    PublicSiteLinks links,
    IFeatureFlags featureFlags,
    ILogger<ReportEmailService> logger,
    IConfiguration? configuration = null,
    TimeProvider? timeProvider = null) : IReportEmailService
{
    // The provider remembers a delivery key for 24 hours: a retry later than this could send the same report twice.
    private static readonly TimeSpan RetryWindow = TimeSpan.FromHours(20);

    private const string RevenueModule = "revenue";

    private const string PaymentReadPermission = "payment.read";

    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    public async Task<ReportEmailSettings> GetAsync(Guid orgId, string userId, CancellationToken cancellationToken = default)
    {
        var saved = await db.ReportEmailSubscriptions.AsNoTracking()
            .FirstOrDefaultAsync(s => s.OrgId == orgId && s.UserId == userId, cancellationToken);
        return await SettingsOfAsync(orgId, userId, saved, cancellationToken);
    }

    public async Task<ReportEmailSettings?> EnableAsync(
        Guid orgId, string userId, ReportEmailChange change, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(change);

        if (change.Parts == ReportEmailParts.None || await AccessOfAsync(orgId, change.RecipientUserId, cancellationToken) is null)
            return null;

        var now = _clock.GetUtcNow().UtcDateTime;
        var saved = await db.ReportEmailSubscriptions.FirstOrDefaultAsync(s => s.OrgId == orgId && s.UserId == userId, cancellationToken);
        if (saved is null)
        {
            saved = new ReportEmailSubscription { OrgId = orgId, UserId = userId };
            db.Add(saved);
        }

        if (!saved.Enabled || saved.Frequency != change.Frequency)
            saved.EnabledAt = now;
        saved.Enabled = true;
        saved.RecipientUserId = change.RecipientUserId;
        saved.Frequency = change.Frequency;
        saved.Parts = change.Parts;
        saved.UpdatedAt = now;
        await db.SaveChangesAsync(cancellationToken);
        return await SettingsOfAsync(orgId, userId, saved, cancellationToken);
    }

    public async Task<ReportEmailSettings> DisableAsync(Guid orgId, string userId, CancellationToken cancellationToken = default)
    {
        var saved = await db.ReportEmailSubscriptions.FirstOrDefaultAsync(s => s.OrgId == orgId && s.UserId == userId, cancellationToken);
        if (saved is { Enabled: true })
        {
            saved.Enabled = false;
            saved.EnabledAt = null;
            saved.UpdatedAt = _clock.GetUtcNow().UtcDateTime;
            await db.SaveChangesAsync(cancellationToken);
        }

        return await SettingsOfAsync(orgId, userId, saved, cancellationToken);
    }

    public async Task<IReadOnlyList<Guid>> OpenDueDeliveriesAsync(DateOnly today, CancellationToken cancellationToken = default)
    {
        if (!featureFlags.IsEnabled(FeatureFlags.ReportsSuite))
            return [];

        var active = await db.ReportEmailSubscriptions.AsNoTracking()
            .Where(s => s.Enabled && s.EnabledAt != null)
            .OrderBy(s => s.Id)
            .ToListAsync(cancellationToken);
        var opened = new List<Guid>();
        foreach (var subscription in active)
        {
            if (ReportEmailSchedule.DuePeriod(subscription.Frequency, RomeCalendar.DateInRome(subscription.EnabledAt!.Value), today) is not { } period)
                continue;

            var existing = await db.ReportEmailDeliveries.AsNoTracking()
                .Where(d => d.SubscriptionId == subscription.Id && d.PeriodStart == period.From && d.PeriodEnd == period.To)
                .Select(d => new { d.Id, d.Status })
                .FirstOrDefaultAsync(cancellationToken);
            if (existing is not null)
            {
                // Its job may have been lost before it was queued. A second job is harmless: the provider sends the key of the row once.
                if (existing.Status == ReportEmailDeliveryStatus.Pending)
                    opened.Add(existing.Id);
                continue;
            }

            var delivery = new ReportEmailDelivery
            {
                OrgId = subscription.OrgId,
                SubscriptionId = subscription.Id,
                PeriodStart = period.From,
                PeriodEnd = period.To,
                CreatedAt = _clock.GetUtcNow().UtcDateTime,
            };
            db.Add(delivery);
            try
            {
                await db.SaveChangesAsync(cancellationToken);
                opened.Add(delivery.Id);
            }
            catch (DbUpdateException ex) when (OrgTeamAccess.IsUniqueViolation(ex, ReportEmailDelivery.PeriodIndexName))
            {
                logger.LogInformation("Report email of subscription {SubscriptionId} was opened by another run", subscription.Id);
            }
            finally
            {
                db.ChangeTracker.Clear();
            }
        }

        return opened;
    }

    public async Task DeliverAsync(Guid deliveryId, CancellationToken cancellationToken = default)
    {
        var delivery = await db.ReportEmailDeliveries.FirstOrDefaultAsync(d => d.Id == deliveryId, cancellationToken);
        if (delivery is null || delivery.Status != ReportEmailDeliveryStatus.Pending)
            return;

        if (_clock.GetUtcNow().UtcDateTime - delivery.CreatedAt > RetryWindow)
        {
            await CloseAsync(delivery, ReportEmailDeliveryStatus.Failed, "retry_window_over", cancellationToken);
            return;
        }

        var subscription = await db.ReportEmailSubscriptions.AsNoTracking()
            .FirstOrDefaultAsync(s => s.Id == delivery.SubscriptionId && s.OrgId == delivery.OrgId, cancellationToken);
        if (subscription is not { Enabled: true } || !featureFlags.IsEnabled(FeatureFlags.ReportsSuite))
        {
            await CloseAsync(delivery, ReportEmailDeliveryStatus.Skipped, "turned_off", cancellationToken);
            return;
        }

        var org = await db.Orgs.AsNoTracking()
            .Where(o => o.Id == delivery.OrgId && o.IsActive)
            .Select(o => new { o.Name, o.DisplayName, o.DefaultLanguage })
            .FirstOrDefaultAsync(cancellationToken);
        snapshots.Invalidate(subscription.UserId);
        snapshots.Invalidate(subscription.RecipientUserId);
        var asker = org is null ? null : await AccessOfAsync(delivery.OrgId, subscription.UserId, cancellationToken);
        var recipient = asker is null ? null : await AccessOfAsync(delivery.OrgId, subscription.RecipientUserId, cancellationToken);
        if (org is null || asker is null || recipient is null)
        {
            await CloseAsync(delivery, ReportEmailDeliveryStatus.Skipped, "no_permission", cancellationToken);
            return;
        }

        var parts = await CommercialModuleAccess.HasAsync(db, delivery.OrgId, RevenueModule, configuration, cancellationToken)
            ? subscription.Parts
            : subscription.Parts & ReportEmailParts.Overview;
        if (parts == ReportEmailParts.None)
        {
            await CloseAsync(delivery, ReportEmailDeliveryStatus.Skipped, "module_not_active", cancellationToken);
            return;
        }

        var culture = OrgInvitationEmails.CultureOf(org.DefaultLanguage);
        var name = string.IsNullOrWhiteSpace(org.DisplayName) ? org.Name : org.DisplayName;
        var pdf = await document.RenderAsync(
            new ReportEmailRequest(
                name, new ReportPeriod(delivery.PeriodStart, delivery.PeriodEnd), parts, culture,
                asker.Scope, recipient.Scope, OwnersHidden: !asker.SeesOwners || !recipient.SeesOwners),
            cancellationToken);
        if (pdf is null)
        {
            await CloseAsync(delivery, ReportEmailDeliveryStatus.Skipped, "no_properties", cancellationToken);
            return;
        }

        var content = EmailTemplates.ReportEmail(culture, name, pdf.PeriodLabel, links.IsConfigured ? links.HostReports() : null);
        var result = await email.SendOnceWithFileAsync(
            recipient.Email, content.Subject, content.HtmlBody, new EmailFile(pdf.FileName, "application/pdf", pdf.Content), $"report-email/{delivery.Id:N}");
        if (result.Success)
            await CloseAsync(delivery, ReportEmailDeliveryStatus.Sent, null, cancellationToken);
        else if (result.IsTransient)
            throw new EmailDeliveryException($"Report email {delivery.Id} not delivered: {result.ErrorDetail}");
        else
            await CloseAsync(delivery, ReportEmailDeliveryStatus.Failed, result.ErrorDetail, cancellationToken);
    }

    private async Task CloseAsync(ReportEmailDelivery delivery, ReportEmailDeliveryStatus status, string? reason, CancellationToken cancellationToken)
    {
        delivery.Status = status;
        delivery.Reason = reason is { Length: > ReportEmailDelivery.ReasonMaxLength } ? reason[..ReportEmailDelivery.ReasonMaxLength] : reason;
        delivery.ClosedAt = _clock.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync(cancellationToken);
        logger.LogInformation("Report email {DeliveryId} of org {OrgId} closed: {Status} {Reason}", delivery.Id, delivery.OrgId, status, reason);
    }

    private sealed record Access(string UserId, string Email, HostScope Scope, bool SeesOwners);

    private async Task<Access?> AccessOfAsync(Guid orgId, string userId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(userId))
            return null;

        var user = await db.Users.AsNoTracking()
            .Where(u => u.Id == userId && u.OrgId == orgId && u.IsActive)
            .Select(u => new { u.Id, u.Email })
            .FirstOrDefaultAsync(cancellationToken);
        if (user is null || string.IsNullOrWhiteSpace(user.Email))
            return null;
        if (!await permissions.HasPermissionAsync(userId, OrgRoleCatalog.ShortRent, PaymentReadPermission, cancellationToken))
            return null;
        if (await scopes.ResolveAsync(userId, new HashSet<string>(), orgId, cancellationToken) is not { } scope)
            return null;

        var member = (await snapshots.GetAsync(userId, cancellationToken)).OrgMember;
        var seesOwners = member is not null
            && OrgRoleCatalog.AgencyPermissionsOf(member.Role).Contains(AgencyPermissions.StatementView)
            && await db.Orgs.AnyAsync(o => o.Id == orgId && o.PlanTier == PlanTier.Agency, cancellationToken);
        return new Access(user.Id, user.Email.Trim(), scope, seesOwners);
    }

    private async Task<ReportEmailSettings> SettingsOfAsync(
        Guid orgId, string userId, ReportEmailSubscription? saved, CancellationToken cancellationToken)
    {
        var memberIds = await db.OrgMembers.AsNoTracking()
            .Where(m => m.OrgId == orgId && m.Status == OrgMemberStatus.Active && m.UserId != userId)
            .OrderBy(m => m.CreatedAt).ThenBy(m => m.Id)
            .Select(m => m.UserId)
            .ToListAsync(cancellationToken);
        var recipients = new List<ReportEmailRecipient>();
        foreach (var id in memberIds.Prepend(userId))
        {
            if (await AccessOfAsync(orgId, id, cancellationToken) is { } access)
                recipients.Add(new ReportEmailRecipient(access.UserId, access.Email, id == userId));
        }

        var enabled = saved is { Enabled: true };
        var frequency = saved?.Frequency ?? ReportEmailFrequency.Monthly;
        return new ReportEmailSettings(
            enabled,
            saved?.RecipientUserId ?? userId,
            frequency,
            saved?.Parts ?? (ReportEmailParts.Overview | ReportEmailParts.Margins | ReportEmailParts.Collections),
            enabled ? ReportEmailSchedule.NextDayOf(frequency, RomeCalendar.DateInRome(_clock.GetUtcNow().UtcDateTime)) : null,
            recipients);
    }
}
