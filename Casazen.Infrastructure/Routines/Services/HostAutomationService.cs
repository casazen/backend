using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Routines.Contracts;
using Casazen.Core.Routines.Entities;
using Casazen.Core.Routines.Enums;
using Casazen.Core.Routines.Services;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Routines.Services.HostAutomations;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Routines.Services;

public sealed class HostAutomationService(
    AppDbContext db,
    IEnumerable<IHostAutomationWork> works,
    IFeatureFlags flags,
    IConfiguration configuration,
    TimeProvider clock,
    ILogger<HostAutomationService> logger) : IHostAutomationService
{
    private const int HistoryDays = 30;
    private const int HistoryLimit = 50;
    private const int FollowUpDays = 120;
    private static readonly TimeSpan RunningLimit = TimeSpan.FromHours(1);
    private static readonly TimeSpan RetryAfter = TimeSpan.FromHours(3);

    public async Task<IReadOnlyList<HostAutomationView>> ListAsync(Guid orgId, CancellationToken ct = default)
    {
        var saved = await db.HostAutomations.AsNoTracking().Where(a => a.OrgId == orgId).ToDictionaryAsync(a => a.Kind, ct);
        var hasAi = await HasAiAsync(orgId, ct);
        return Enum.GetValues<HostAutomationKind>()
            .Select(kind => new HostAutomationView(saved.GetValueOrDefault(kind) ?? HostAutomationRules.Default(orgId, kind), Available(kind, hasAi)))
            .ToList();
    }

    public async Task<HostAutomationView> SaveAsync(HostAutomation settings, string userId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        await EnsureValidAsync(settings, ct);
        var available = Available(settings.Kind, await HasAiAsync(settings.OrgId, ct));
        if (settings.Enabled && !available)
            throw new DomainRuleException(HostAutomationCodes.NeedsAi, "HostAutomationNeedsAi");

        var now = clock.GetUtcNow().UtcDateTime;
        var row = await db.HostAutomations.FirstOrDefaultAsync(a => a.OrgId == settings.OrgId && a.Kind == settings.Kind, ct);
        if (row is null)
        {
            row = new HostAutomation { OrgId = settings.OrgId, Kind = settings.Kind, CreatedAt = now };
            db.HostAutomations.Add(row);
        }

        row.Enabled = settings.Enabled;
        row.Mode = settings.Mode;
        row.DaysBefore = settings.DaysBefore;
        row.Condition = settings.Condition;
        row.PropertyIds = [.. settings.PropertyIds.Distinct()];
        row.OwnerIds = [.. settings.OwnerIds.Distinct()];
        row.UpdatedByUserId = userId;
        row.UpdatedAt = now;
        await db.SaveChangesAsync(ct);
        return new HostAutomationView(row, available);
    }

    public async Task<IReadOnlyList<HostAutomationCase>> PreviewAsync(HostAutomation settings, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        await EnsureValidAsync(settings, ct);
        return await WorkOf(settings.Kind).PastCasesAsync(settings, ct);
    }

    public async Task<HostAutomationRunResult> RunAsync(
        Guid orgId, HostAutomationKind kind, Guid subjectId, bool send, string userId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        var settings = await db.HostAutomations.AsNoTracking().FirstOrDefaultAsync(a => a.OrgId == orgId && a.Kind == kind && a.Enabled, ct);
        if (settings is null || settings.Mode == HostAutomationMode.Trial)
            throw new DomainConflictException(HostAutomationCodes.NotActive, "HostAutomationNotActive");

        var work = WorkOf(kind);
        var subject = await work.SubjectAsync(orgId, subjectId, ct) ?? throw Unknown();
        if (!subject.IsIn(settings))
            throw new DomainConflictException(HostAutomationCodes.NotActive, "HostAutomationNotActive");

        var act = settings.Mode == HostAutomationMode.Automatic || (send && kind != HostAutomationKind.BookingRequests);
        return await DoAsync(work, settings, subject, act, userId, ct);
    }

    public async Task<IReadOnlyList<HostAutomationProposal>> ProposalsAsync(Guid orgId, CancellationToken ct = default)
    {
        var active = await db.HostAutomations.AsNoTracking().Where(a => a.OrgId == orgId && a.Enabled).ToDictionaryAsync(a => a.Kind, ct);
        var since = clock.GetUtcNow().UtcDateTime.AddDays(-HistoryDays * 2);
        var runs = await db.HostAutomationRuns.AsNoTracking()
            .Where(r => r.OrgId == orgId && r.CreatedAt >= since
                && (r.Outcome == HostAutomationOutcome.Prepared || r.Outcome == HostAutomationOutcome.LeftToHost))
            .OrderBy(r => r.CreatedAt)
            .ToListAsync(ct);
        var proposals = new List<HostAutomationProposal>();
        foreach (var run in runs.Where(r => active.ContainsKey(r.Kind)))
        {
            var work = WorkOf(run.Kind);
            var subject = await work.SubjectAsync(orgId, run.SubjectId, ct);
            if (subject is null || subject.Key != run.Key || !subject.IsIn(active[run.Kind]) || !(await work.CheckAsync(active[run.Kind], subject, ct)).Go)
                continue;

            var (amount, currency) = run.Kind == HostAutomationKind.Balances ? await BalanceOfAsync(orgId, run.SubjectId, ct) : (null, null);
            proposals.Add(new HostAutomationProposal(
                run.Id, run.Kind, run.SubjectId, run.BookingId, run.PropertyId, run.Recommended, run.Code,
                run.Reasons.Split(',', StringSplitOptions.RemoveEmptyEntries), run.Text ?? string.Empty, amount, currency, run.CreatedAt));
        }

        return proposals;
    }

    public async Task<IReadOnlyList<HostAutomationFollowUp>> FollowingAsync(Guid orgId, CancellationToken ct = default)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var since = now.AddDays(-FollowUpDays);
        var sent = await db.HostAutomationRuns.AsNoTracking()
            .Where(r => r.OrgId == orgId && r.Outcome == HostAutomationOutcome.Sent && r.StartedAt >= since
                && db.HostAutomations.Any(a => a.OrgId == orgId && a.Kind == r.Kind && a.Enabled))
            .Select(r => new { r.Kind, r.SubjectId, r.BookingId, r.Key })
            .ToListAsync(ct);
        var yesterday = clock.TodayInRome().AddDays(-1);
        var bookingIds = sent.Where(r => r.BookingId != null).Select(r => r.BookingId!.Value).Distinct().ToList();
        var stays = await db.Bookings.AsNoTracking()
            .Where(b => b.OrgId == orgId && bookingIds.Contains(b.Id) && b.CheckInDate >= yesterday)
            .Select(b => new { b.Id, b.CheckInDate, b.Property.Timezone })
            .ToDictionaryAsync(b => b.Id, ct);
        var versionIds = sent.Where(r => r.Kind == HostAutomationKind.OwnerDocuments).Select(r => r.SubjectId).ToList();
        var documents = await db.OwnerDocumentVersions.AsNoTracking()
            .Where(v => v.OrgId == orgId && versionIds.Contains(v.Id) && v.ExpiresOn != null)
            .ToDictionaryAsync(v => v.Id, v => v.ExpiresOn!.Value, ct);

        var following = new List<HostAutomationFollowUp>();
        foreach (var run in sent)
        {
            if (run.BookingId is { } bookingId)
            {
                if (!stays.TryGetValue(bookingId, out var stay))
                    continue;
                var arrival = DateOnly.FromDateTime(stay.CheckInDate);
                if (run.Key.EndsWith($":{arrival:yyyyMMdd}", StringComparison.Ordinal) && HostAutomationRules.LocalDay(now, stay.Timezone) < arrival)
                    following.Add(new HostAutomationFollowUp(run.Kind, run.SubjectId, arrival));
            }
            else if (documents.TryGetValue(run.SubjectId, out var expires))
            {
                var returns = expires.AddDays(-HostAutomationRules.OwnerDocumentReturnsDaysBefore);
                if (clock.TodayInRomeAsDateOnly() < returns)
                    following.Add(new HostAutomationFollowUp(run.Kind, run.SubjectId, returns));
            }
        }

        return following;
    }

    public async Task<IReadOnlyList<HostAutomationHistoryItem>> HistoryAsync(Guid orgId, HostAutomationKind kind, CancellationToken ct = default)
    {
        var since = clock.GetUtcNow().UtcDateTime.AddDays(-HistoryDays);
        var runs = await db.HostAutomationRuns.AsNoTracking()
            .Where(r => r.OrgId == orgId && r.Kind == kind && r.StartedAt >= since && r.Outcome != HostAutomationOutcome.Running)
            .OrderByDescending(r => r.StartedAt).Take(HistoryLimit)
            .Select(r => new
            {
                r.Kind,
                r.Outcome,
                r.Code,
                r.StartedAt,
                Guest = db.Bookings.Where(b => b.Id == r.BookingId).Select(b => b.Guest).FirstOrDefault(),
                Document = r.BookingId != null ? null : (from v in db.OwnerDocumentVersions join d in db.OwnerDocuments on v.OwnerDocumentId equals d.Id where v.Id == r.SubjectId select d.Title).FirstOrDefault(),
                Property = db.Properties.Where(p => p.Id == r.PropertyId).Select(p => p.Name).FirstOrDefault(),
            })
            .ToListAsync(ct);
        return runs.Select(r => new HostAutomationHistoryItem(
            r.Kind, r.Outcome, r.Code, r.Guest is null ? r.Document : $"{r.Guest.FirstName} {r.Guest.LastName}".Trim(), r.Property, r.StartedAt)).ToList();
    }

    public async Task<IReadOnlyList<Guid>> ActiveOrgsAsync(CancellationToken ct = default) =>
        !flags.IsEnabled(FeatureFlags.DashboardTodayCards)
            ? []
            : await db.HostAutomations.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).AsNoTracking()
                .Where(a => a.Enabled).Select(a => a.OrgId).Distinct().ToListAsync(ct);

    public async Task<int> RunDueAsync(Guid orgId, CancellationToken ct = default)
    {
        if (!flags.IsEnabled(FeatureFlags.DashboardTodayCards))
            return 0;

        var acted = 0;
        foreach (var settings in await db.HostAutomations.AsNoTracking().Where(a => a.OrgId == orgId && a.Enabled).ToListAsync(ct))
        {
            var work = WorkOf(settings.Kind);
            foreach (var subject in await work.DueAsync(settings, ct))
            {
                if (work.OnlyInWritingHours && !HostAutomationRules.IsWritingHour(clock.GetUtcNow().UtcDateTime, subject.TimeZone))
                    continue;

                try
                {
                    // Turned off, or changed, while the job was running: the host has the last word.
                    if (await db.HostAutomations.AsNoTracking().FirstOrDefaultAsync(a => a.Id == settings.Id && a.Enabled && a.UpdatedAt == settings.UpdatedAt, ct) is null)
                        break;

                    var result = await DoAsync(work, settings, subject, settings.Mode == HostAutomationMode.Automatic, null, ct);
                    if (result.Outcome is HostAutomationOutcome.Sent or HostAutomationOutcome.Prepared or HostAutomationOutcome.Accepted)
                        acted++;
                }
                catch (Exception error) when (!ct.IsCancellationRequested)
                {
                    logger.LogError(error, "Automation {Kind} of org {OrgId} failed on {SubjectId}", settings.Kind, orgId, subject.Id);
                    db.ChangeTracker.Clear();
                }
            }

            if (work is BookingRequestAutomation requests && settings.Mode != HostAutomationMode.Trial)
                await requests.NotifyExpiringAsync(settings, ct);
        }

        return acted;
    }

    private async Task<HostAutomationRunResult> DoAsync(
        IHostAutomationWork work, HostAutomation settings, AutomationSubject subject, bool act, string? userId, CancellationToken ct)
    {
        var existing = await FindAsync(settings, subject, ct);
        if (Settled(existing, settings, act, userId, clock.GetUtcNow().UtcDateTime) is { } settled)
            return settled;

        var check = await work.CheckAsync(settings, subject, ct);
        if (!check.Go)
            return new HostAutomationRunResult(HostAutomationOutcome.Skipped, check.Code);

        if (await ClaimAsync(existing, settings, subject, userId, ct) is not { } run)
            return new HostAutomationRunResult(HostAutomationOutcome.Skipped, HostAutomationCodes.InProgress);

        AutomationResult result;
        try
        {
            result = settings.Mode == HostAutomationMode.Trial
                ? new AutomationResult(HostAutomationOutcome.Trial, check.Code)
                : act ? await work.ActAsync(settings, subject, ct) : await work.PrepareAsync(settings, subject, ct);
        }
        catch (Exception error) when (!ct.IsCancellationRequested)
        {
            // Nobody knows whether the message left: it is not tried again, the task stays with the host.
            logger.LogError(error, "Automation {Kind} of org {OrgId}: the outcome on {SubjectId} is unknown", settings.Kind, settings.OrgId, subject.Id);
            result = new AutomationResult(HostAutomationOutcome.Failed, HostAutomationCodes.OutcomeUnknown);
        }

        await CloseAsync(run.Id, result, ct);
        return new HostAutomationRunResult(result.Outcome, result.Code);
    }

    private static HostAutomationRunResult? Settled(HostAutomationRun? run, HostAutomation settings, bool act, string? userId, DateTime nowUtc)
    {
        if (run is null)
            return null;

        return run.Outcome switch
        {
            HostAutomationOutcome.Sent or HostAutomationOutcome.Accepted => new HostAutomationRunResult(run.Outcome, HostAutomationCodes.AlreadyDone),
            HostAutomationOutcome.Running => new HostAutomationRunResult(HostAutomationOutcome.Skipped, HostAutomationCodes.InProgress),
            // A person sends what was prepared; the job never turns an earlier proposal into a message.
            HostAutomationOutcome.Prepared or HostAutomationOutcome.LeftToHost => act && userId is not null ? null : new HostAutomationRunResult(run.Outcome, run.Code),
            HostAutomationOutcome.Trial => settings.Mode == HostAutomationMode.Trial ? new HostAutomationRunResult(run.Outcome, run.Code) : null,
            HostAutomationOutcome.Failed when run.Code == HostAutomationCodes.OutcomeUnknown => new HostAutomationRunResult(run.Outcome, run.Code),
            // The job runs every quarter of an hour: spaced tries outlast a payment page that is down for a while.
            _ => userId is null && (run.Attempts >= HostAutomationRun.MaxAttempts || run.CompletedAt > nowUtc - RetryAfter) ? new HostAutomationRunResult(run.Outcome, run.Code) : null,
        };
    }

    private async Task<HostAutomationRun?> FindAsync(HostAutomation settings, AutomationSubject subject, CancellationToken ct)
    {
        var run = await db.HostAutomationRuns.FirstOrDefaultAsync(r => r.OrgId == settings.OrgId && r.Kind == settings.Kind && r.Key == subject.Key, ct);
        if (run is null)
            return null;

        await db.Entry(run).ReloadAsync(ct);
        if (run.Outcome != HostAutomationOutcome.Running || run.StartedAt > clock.GetUtcNow().UtcDateTime - RunningLimit)
            return run;

        run.Outcome = HostAutomationOutcome.Failed;
        run.Code = HostAutomationCodes.OutcomeUnknown;
        run.CompletedAt = clock.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync(ct);
        return run;
    }

    // The row is taken before anything is sent, so two runs at the same moment cannot both write to the guest.
    private async Task<HostAutomationRun?> ClaimAsync(
        HostAutomationRun? run, HostAutomation settings, AutomationSubject subject, string? userId, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        if (run is null)
        {
            run = new HostAutomationRun
            {
                OrgId = settings.OrgId,
                Kind = settings.Kind,
                Key = subject.Key,
                SubjectId = subject.Id,
                PropertyId = subject.PropertyId,
                BookingId = subject.BookingId,
                CreatedAt = now,
            };
            db.HostAutomationRuns.Add(run);
        }
        else
        {
            run.Attempts++;
        }

        run.Outcome = HostAutomationOutcome.Running;
        run.Code = string.Empty;
        run.StartedAt = now;
        run.CompletedAt = null;
        run.RequestedByUserId = userId;
        try
        {
            await db.SaveChangesAsync(ct);
            return run;
        }
        catch (DbUpdateConcurrencyException)
        {
            db.Entry(run).State = EntityState.Detached;
            return null;
        }
        catch (DbUpdateException error) when (OrgTeamAccess.IsUniqueViolation(error, HostAutomationRun.KeyIndexName))
        {
            db.Entry(run).State = EntityState.Detached;
            return null;
        }
    }

    private async Task CloseAsync(Guid runId, AutomationResult result, CancellationToken ct)
    {
        // What the work left tracked is its own: only the row of the run is written here.
        db.ChangeTracker.Clear();
        var run = await db.HostAutomationRuns.FirstAsync(r => r.Id == runId, ct);
        run.Outcome = result.Outcome;
        run.Code = result.Code;
        run.Recommended = result.Recommended;
        run.Reasons = string.Join(',', result.Reasons ?? []);
        run.Text = result.Text;
        run.CompletedAt = clock.GetUtcNow().UtcDateTime;
        if (!result.Retry && result.Outcome is HostAutomationOutcome.Failed or HostAutomationOutcome.Skipped)
            run.Attempts = Math.Max(run.Attempts, HostAutomationRun.MaxAttempts);
        else if (!result.Tried)
            run.Attempts--;
        await db.SaveChangesAsync(ct);
    }

    private async Task<(decimal? Amount, string? Currency)> BalanceOfAsync(Guid orgId, Guid bookingId, CancellationToken ct)
    {
        var booking = await db.Bookings.AsNoTracking().Include(b => b.Payments).Include(b => b.Property)
            .FirstAsync(b => b.Id == bookingId && b.OrgId == orgId, ct);
        return (HostPaymentLinks.BalanceOf(booking, booking.Payments), StayCurrency.ForProperty(booking.Property));
    }

    private async Task EnsureValidAsync(HostAutomation settings, CancellationToken ct)
    {
        if (!HostAutomationRules.IsValid(settings))
            throw new DomainRuleException(HostAutomationCodes.Invalid, "HostAutomationInvalid");

        var properties = settings.PropertyIds.Distinct().ToList();
        var owners = settings.OwnerIds.Distinct().ToList();
        if (await db.Properties.CountAsync(p => p.OrgId == settings.OrgId && properties.Contains(p.Id), ct) != properties.Count
            || await db.PropertyOwners.CountAsync(o => o.OrgId == settings.OrgId && owners.Contains(o.Id), ct) != owners.Count)
            throw new DomainRuleException(HostAutomationCodes.UnknownTarget, "HostAutomationUnknownTarget");
    }

    private Task<bool> HasAiAsync(Guid orgId, CancellationToken ct) => CommercialModuleAccess.HasAsync(db, orgId, CommercialAddon.Ai, configuration, ct);

    private static bool Available(HostAutomationKind kind, bool hasAi) => kind != HostAutomationKind.BookingRequests || hasAi;

    private IHostAutomationWork WorkOf(HostAutomationKind kind) => works.First(w => w.Kind == kind);

    private static NotFoundException Unknown() => new("The work of the automation was not found") { Code = "not_found", MessageKey = "HostAutomationSubjectNotFound" };
}
