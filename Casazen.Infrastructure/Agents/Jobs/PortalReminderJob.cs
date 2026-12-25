using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Options;
using Casazen.Core.Agents.Portals;
using Casazen.Core.Features;
using Casazen.Infrastructure.Agents.Services.Portals;
using Casazen.Infrastructure.Data;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Agents.Jobs;

/// <summary>Tells who has to sign in before the day it is needed, asks the delegate when nobody answers, and forgets the accesses that are over.</summary>
[DisableConcurrentExecution(timeoutInSeconds: 60)]
public sealed class PortalReminderJob(
    AppDbContext db, PortalStore store, PortalVault vault, PortalCodeChannels channels, IPortalCatalog catalog, IPortalBrowser browser,
    IFeatureFlags featureFlags, IOptionsMonitor<PortalOptions> options, ILogger<PortalReminderJob> logger)
{
    public const string RecurringJobId = "agent-portals";
    public const string Cron = "23 * * * *";

    private const int Batch = 500;

    [AutomaticRetry(Attempts = 0, OnAttemptsExceeded = AttemptsExceededAction.Delete)]
    public async Task ExecuteAsync(CancellationToken ct)
    {
        // What is over is forgotten also while the function is off: a secret has no reason to outlive its use.
        await ForgetAsync(ct);
        await ForgetConsentsAsync(ct);
        if (!featureFlags.IsOn(FeatureFlags.AgentBrowser))
            return;

        await RemindAsync(ct);
        await AskDelegatesAsync(ct);
    }

    private async Task ForgetAsync(CancellationToken ct)
    {
        var now = store.Now;
        var over = await db.PortalConnections.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).AsNoTracking()
            .Where(row => row.SessionCipher != null && (row.SessionExpiresAt == null || row.SessionExpiresAt <= now))
            .OrderBy(row => row.UpdatedAt).Take(Batch).ToListAsync(ct);
        foreach (var connection in over)
        {
            var work = vault.Work(connection);
            var dead = new[] { work.Pending is { } pending && pending.ExpiresAt <= now ? pending.BrowserSession : null, work.Assisted is { } assisted && assisted.ExpiresAt <= now ? assisted.BrowserSession : null };
            if (work.State is null && dead.All(session => session is null))
                continue;

            await OneAsync(connection, async () =>
            {
                await store.ChangeAsync(
                    connection.OrgId, connection.Id,
                    row =>
                    {
                        var current = vault.Work(row);
                        // The code of the check never came: the person starts again from the beginning.
                        if (row.Status == PortalConnectionStatus.Testing && current.Pending?.ExpiresAt <= store.Now)
                        {
                            row.Status = PortalConnectionStatus.Draft;
                            row.LastErrorCode = PortalReasons.CodeExpired;
                        }

                        vault.Put(row, current with
                        {
                            State = row.SessionExpiresAt > store.Now ? current.State : null,
                            Pending = current.Pending?.ExpiresAt > store.Now ? current.Pending : null,
                            Assisted = current.Assisted?.ExpiresAt > store.Now ? current.Assisted : null,
                        });
                    },
                    ct);
                foreach (var session in dead.OfType<string>())
                    await browser.CloseAsync(session);
            });
        }
    }

    private async Task ForgetConsentsAsync(CancellationToken ct)
    {
        if (options.CurrentValue.ConsentProofDays is not (> 0 and var days))
            return;

        var before = store.Now.AddDays(-days);
        // Counted from the end of the consent: until then it is what allows CasaZen to go in.
        var forgotten = await db.PortalConsentRecords.IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .Where(row => db.PortalConsentRecords.Any(end =>
                end.Act == PortalConsentAct.Withdrawn && end.ConnectionId == row.ConnectionId && end.UserId == row.UserId && end.AccessKind == row.AccessKind
                && end.At >= row.At && end.At < before))
            .ExecuteDeleteAsync(ct);
        if (forgotten > 0)
            logger.LogInformation("{Count} rows of the consents to the portals were over for longer than {Days} days and are deleted", forgotten, days);
    }

    private async Task RemindAsync(CancellationToken ct)
    {
        // The day of a filing is kept as its midnight in UTC, whatever the hour is in Italy.
        var today = store.Today.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var soon = today.AddDays(options.CurrentValue.ReminderDays);
        var due = await db.PortalConnections.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).AsNoTracking()
            .Where(row => row.NextNeededAt <= soon && row.Status == PortalConnectionStatus.Connected)
            .OrderBy(row => row.NextNeededAt).Take(Batch).ToListAsync(ct);
        foreach (var connection in due)
        {
            await OneAsync(connection, async () =>
            {
                if (connection.NextNeededAt < today)
                {
                    var next = catalog.Find(connection.PortalKey) is { } card ? PortalDue.Next(card, connection, store.Today) : null;
                    await store.ChangeAsync(connection.OrgId, connection.Id, row => row.NextNeededAt = next, ct);
                    return;
                }

                if (NeedsPerson(connection) && connection.HolderUserId is { } holder)
                    await store.RingAsync(connection.OrgId, holder, PortalNotificationTypes.AccessNeeded, connection.Id, $"portal-needed:{connection.Id:N}:{connection.NextNeededAt:yyyyMMdd}", ct);
            });
        }
    }

    private bool NeedsPerson(PortalConnection connection) => connection.AccessKind switch
    {
        PortalAccessKind.Assisted => !(connection.SessionExpiresAt > connection.NextNeededAt),
        PortalAccessKind.OtpEmail or PortalAccessKind.OtpSms => !channels.ArrivesAlone(connection.AccessKind, connection.OrgId),
        _ => false,
    };

    private async Task AskDelegatesAsync(CancellationToken ct)
    {
        var before = store.Now.AddHours(-options.CurrentValue.DelegateHours);
        var open = await db.AgentWaits.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).AsNoTracking()
            .Where(wait => wait.ResolvedAt == null && wait.Kind == AgentWaitKind.PersonalAccess && wait.EventType == PortalWaits.EventType && wait.EventEntityId != null && wait.CreatedAt <= before)
            .OrderBy(wait => wait.CreatedAt).Take(Batch)
            .Select(wait => new { wait.Id, wait.OrgId, ConnectionId = wait.EventEntityId!.Value })
            .ToListAsync(ct);
        foreach (var wait in open)
        {
            // A new password or an identity is of its holder; an access on a page can be done by the delegate with their own.
            if (await store.FindAsync(wait.OrgId, wait.ConnectionId, ct) is { } connection && vault.Secrets(connection).DelegateUserId is { } user)
                await OneAsync(connection, () => store.RingAsync(wait.OrgId, user, PortalNotificationTypes.AccessNeeded, connection.Id, $"portal-delegate:{wait.Id:N}", ct));
        }
    }

    private async Task OneAsync(PortalConnection connection, Func<Task> work)
    {
        try
        {
            await work();
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            logger.LogError(error, "The reminders of portal connection {ConnectionId} of org {OrgId} failed", connection.Id, connection.OrgId);
        }
    }
}
