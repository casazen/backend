using Casazen.Core.Agents;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Regulatory;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Agents.Services.Builtins;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.External;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Regulatory.External;

/// <summary>Whether this deployment may read the receipts of the police portal: only production holds real accounts.</summary>
public sealed record AlloggiatiReceiptDownloads(bool Allowed);

public sealed record AlloggiatiAccountTarget(Guid OrgId, Guid AccountKey);

/// <summary>
/// The daily receipts of every portal account kept in CasaZen, whoever sent the guests: the portal has one receipt for each account and day, so a stay the
/// channel manager or the host sent is in it like one CasaZen sent. It lists no guest, so it is archived beside the stays and never makes one «in order».
/// </summary>
public sealed class AlloggiatiAccountReceipts(AppDbContext db, DirectAlloggiatiSoap soap, IFileStorage storage,
    AlloggiatiReceiptDownloads downloads, IFeatureFlags flags, TimeProvider clock)
{
    public const int PortalDays = 30;

    /// <summary>After these days a receipt the portal does not have is no longer asked for every day; the first run of an account looks at all of <see cref="PortalDays"/>.</summary>
    public const int RetryDays = 7;

    public const string AuthenticationFailed = "alloggiati_authentication_failed";

    private const string ReceiptUnavailable = "alloggiati_receipt_unavailable";

    public bool Enabled => downloads.Allowed && flags.IsEnabled(FeatureFlags.HostTaskAutomation);

    /// <summary>
    /// The newest credentials of an account speak for it. Refused, they are not tried again until the host replaces them: repeated wrong passwords may
    /// lock the account of the portal.
    /// </summary>
    public async Task<IReadOnlyList<AlloggiatiAccountTarget>> AccountsAsync(CancellationToken ct)
    {
        if (!Enabled)
            return [];

        var credentials = db.PropertyQuesturaCredentials.AsNoTracking();
        if (AgentBuiltinSwitch.OffIn(db, flags, AgentBuiltinKeys.AlloggiatiReceipts) is { } off)
            credentials = credentials.Where(c => !off.Contains(c.OrgId));

        var rows = await credentials
            .Select(c => new { c.OrgId, c.AccountKey, c.UpdatedAt, c.LastVerificationOk })
            .ToListAsync(ct);
        return rows.GroupBy(c => new AlloggiatiAccountTarget(c.OrgId, c.AccountKey))
            .Where(account => account.MaxBy(c => c.UpdatedAt)!.LastVerificationOk != false)
            .Select(account => account.Key)
            .ToList();
    }

    public Task<int> DownloadAsync(AlloggiatiAccountTarget target, CancellationToken ct) => DownloadAsync(target, days: null, ct);

    /// <summary>The same download for the days somebody still looks for, however old: only the ones the archive does not have, and only what the portal keeps.</summary>
    /// <exception cref="TimeoutException">The same account is being read right now.</exception>
    public async Task<int> DownloadAsync(AlloggiatiAccountTarget target, IReadOnlyCollection<DateOnly>? days, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (!Enabled)
            return 0;

        await using var turn = await PostgresAdvisoryLocks.TryAcquireSessionLockAsync(
            db, PostgresAdvisoryLocks.Scope.AlloggiatiAccountReceipts, $"{target.OrgId:N}:{target.AccountKey:N}", ct);
        if (turn is null)
            return days is null ? 0 : throw new TimeoutException("The receipts of this police account are already being downloaded.");

        var rows = await db.PropertyQuesturaCredentials.AsNoTracking()
            .Where(c => c.OrgId == target.OrgId && c.AccountKey == target.AccountKey)
            .OrderByDescending(c => c.UpdatedAt)
            .ToListAsync(ct);
        if (rows.Count == 0 || rows[0].LastVerificationOk == false)
            return 0;

        var account = rows[0];
        var today = clock.TodayInRomeAsDateOnly();
        IReadOnlyList<IReadOnlyList<DateOnly>> wanted = days is null
            ? (await ArrivalsWithoutReceiptAsync(target, rows.Select(c => c.PropertyId).ToList(), account.LastVerificationOk is null, ct)).Select(AlloggiatiReceiptDays.Of).ToList()
            : (await WithoutReceiptAsync(target, days.Where(day => day >= today.AddDays(-PortalDays) && day < today), ct)).Select(day => new[] { day }).ToList();
        if (wanted.Count == 0)
            return 0;

        string token;
        try
        {
            token = await soap.TokenAsync(account, ct);
        }
        catch (InvalidDataException error) when (error.Message == AuthenticationFailed)
        {
            await RecordVerificationAsync(account, ok: false, ct);
            throw;
        }

        if (account.LastVerificationOk is null)
            await RecordVerificationAsync(account, ok: true, ct);

        var tried = new Dictionary<DateOnly, bool>();
        foreach (var either in wanted)
        {
            foreach (var day in either.Where(day => day < today))
            {
                if (!tried.TryGetValue(day, out var found))
                    tried[day] = found = await DownloadDayAsync(target, account, token, day, ct);
                if (found)
                    break;
            }
        }

        return tried.Values.Count(found => found);
    }

    private async Task<bool> DownloadDayAsync(AlloggiatiAccountTarget target, PropertyQuesturaCredentials account, string token, DateOnly day, CancellationToken ct)
    {
        byte[] pdf;
        try
        {
            pdf = await soap.ReceiptAsync(account.Username, token, day, ct);
        }
        catch (InvalidDataException error) when (error.Message == ReceiptUnavailable)
        {
            return false;
        }

        await DirectAlloggiatiReceipts.StoreAsync(db, storage, clock, target.OrgId, target.AccountKey, day, pdf, ct);
        await db.SaveChangesAsync(ct);
        return true;
    }

    private async Task<IReadOnlyList<DateOnly>> WithoutReceiptAsync(AlloggiatiAccountTarget target, IEnumerable<DateOnly> days, CancellationToken ct)
    {
        var asked = days.Distinct().Order().ToList();
        if (asked.Count == 0)
            return asked;

        var archived = await ArchivedAsync(target, asked[0].ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc), ct);
        return asked.Where(day => !archived.Contains(day)).ToList();
    }

    private async Task<IReadOnlySet<DateOnly>> ArchivedAsync(AlloggiatiAccountTarget target, DateTime from, CancellationToken ct) =>
        (await db.AlloggiatiReceipts.AsNoTracking()
            .Where(r => r.OrgId == target.OrgId && r.AccountKey == target.AccountKey && r.Mode == AlloggiatiMode.Live && r.ReceiptDate >= from)
            .Select(r => r.ReceiptDate)
            .ToListAsync(ct))
        .Select(DateOnly.FromDateTime).ToHashSet();

    private async Task<IReadOnlyList<DateTime>> ArrivalsWithoutReceiptAsync(
        AlloggiatiAccountTarget target, IReadOnlyCollection<Guid> propertyIds, bool firstRun, CancellationToken ct)
    {
        var today = clock.TodayInRome();
        var from = today.AddDays(-(firstRun ? PortalDays - 1 : RetryDays));
        var arrivals = (await db.Bookings.AsNoTracking()
                .Where(b => b.OrgId == target.OrgId && propertyIds.Contains(b.PropertyId) && b.NoShowAt == null)
                .Where(b => AlloggiatiStatusRules.ActiveBookingStatuses.Contains(b.Status) && b.CheckInDate >= from && b.CheckInDate < today)
                .Select(b => b.CheckInDate)
                .ToListAsync(ct))
            .Select(checkIn => checkIn.Date).Distinct().Order().ToList();
        if (arrivals.Count == 0)
            return arrivals;

        var archived = await ArchivedAsync(target, from, ct);
        return arrivals.Where(arrival => !AlloggiatiReceiptDays.Of(arrival).Any(archived.Contains)).ToList();
    }

    private Task<int> RecordVerificationAsync(PropertyQuesturaCredentials account, bool ok, CancellationToken ct) =>
        db.PropertyQuesturaCredentials
            .Where(c => c.Id == account.Id && c.CredentialVersion == account.CredentialVersion)
            .ExecuteUpdateAsync(set => set
                .SetProperty(c => c.LastVerificationOk, ok)
                .SetProperty(c => c.LastVerifiedAt, clock.GetUtcNow().UtcDateTime)
                .SetProperty(c => c.LastVerificationCode, ok ? "verified" : AuthenticationFailed), ct);
}
