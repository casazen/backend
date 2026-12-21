using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Options;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Jobs;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Services;

public sealed record ImportedConfirmationRequest(int Queued, int Remaining);

/// <summary>
/// The confirmation e-mail asked for a whole imported list at once. Only the addresses imported with a declared consent or soft opt-in that
/// were never asked (<c>ConfirmationSentCount</c> 0), are not suppressed and are seen by the caller: an address in an old list is asked once,
/// with the words of a host that put the person in its list, never twice by a request repeated or a job run again. The org gets at most
/// <c>Crm:ImportConfirmationDailyLimit</c> of them a day (Italian time). The jobs of one org send one after the other, under a PostgreSQL
/// advisory lock of the org, and each counts the sends of the day once it holds the lock: two requests for different lists, run by two
/// workers together, cannot pass the limit. The e-mails are queued by a Hangfire job (<see cref="ImportedContactConfirmationJob"/>), never
/// inside the request; the logs carry ids and counts only.
/// </summary>
public sealed class ImportedContactConfirmationService(
    AppDbContext db,
    ICrmProfileReadService profiles,
    IMarketingConfirmationService confirmation,
    IBackgroundJobClient jobs,
    IOptions<CrmOptions> options,
    TimeProvider timeProvider,
    ILogger<ImportedContactConfirmationService> logger,
    IFeatureFlags? featureFlags = null,
    IConfiguration? configuration = null)
{
    public async Task<ImportedConfirmationRequest> RequestAsync(HostScope scope, Guid? propertyId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);

        var orgId = scope.OrgId;
        if (propertyId is { } property
            && !await db.Properties.Where(p => p.OrgId == orgId).InScope(scope).AnyAsync(p => p.Id == property, cancellationToken))
        {
            throw new DomainForbiddenException("property_unavailable", "Forbidden");
        }

        var candidates = Candidates(scope, propertyId);
        var total = await candidates.CountAsync(cancellationToken);
        var capacity = Math.Max(0, options.Value.ImportConfirmationDailyLimit - await SentTodayAsync(orgId, cancellationToken));
        if (total == 0 || capacity == 0)
            return new ImportedConfirmationRequest(0, total);

        var ids = await candidates
            .OrderBy(contact => contact.CreatedAt)
            .ThenBy(contact => contact.Id)
            .Select(contact => contact.Id)
            .Take(capacity)
            .ToArrayAsync(cancellationToken);
        jobs.Enqueue<ImportedContactConfirmationJob>(job => job.ExecuteAsync(orgId, ids, CancellationToken.None));

        logger.LogInformation(
            "Confirmation of {Count} imported contacts of org {OrgId} queued ({Remaining} left for the next days)", ids.Length, orgId, total - ids.Length);
        return new ImportedConfirmationRequest(ids.Length, total - ids.Length);
    }

    public async Task<int> SendAsync(Guid orgId, IReadOnlyCollection<Guid> contactIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(contactIds);

        await using var orgLock = await OrgSendLock.AcquireAsync(db, orgId, cancellationToken);
        if (!await CommercialModuleAccess.HasAsync(db, orgId, "crm", configuration, cancellationToken)) return 0;
        var limit = options.Value.ImportConfirmationDailyLimit;
        var sentToday = await SentTodayAsync(orgId, cancellationToken);
        var queued = 0;
        foreach (var contactId in contactIds)
        {
            if (sentToday >= limit)
                break;

            if (await confirmation.SendConfirmationAsync(orgId, contactId, MarketingConfirmationTrigger.Import, cancellationToken)
                == MarketingConfirmationSendOutcome.Queued)
            {
                queued++;
                sentToday++;
            }
        }

        return queued;
    }

    private IQueryable<GuestContact> Candidates(HostScope scope, Guid? propertyId)
    {
        var orgId = scope.OrgId;
        var reached = profiles.ProfilesInScope(scope);
        var query = profiles.ContactsInScope(scope)
            .Where(CrmReachability.For(featureFlags).AwaitingConfirmation)
            .Where(contact => contact.Origin == GuestContactOrigin.Imported
                && !contact.IsSuppressed
                && contact.ConfirmationSentCount == 0
                && contact.GuestCrmProfileId != null
                && reached.Any(profile => profile.Id == contact.GuestCrmProfileId));
        if (propertyId is { } property)
        {
            query = query.Where(contact => db.GuestContactSources.Any(source => source.OrgId == orgId
                && source.GuestContactId == contact.Id
                && source.PropertyId == property));
        }

        return query;
    }

    private Task<int> SentTodayAsync(Guid orgId, CancellationToken cancellationToken)
    {
        var since = RomeCalendar.StartOfDayUtc(timeProvider.TodayInRomeAsDateOnly());
        return db.GuestContacts.CountAsync(
            contact => contact.OrgId == orgId && contact.Origin == GuestContactOrigin.Imported && contact.ConfirmationSentAt >= since,
            cancellationToken);
    }

    /// <summary>
    /// A session advisory lock of the org on the connection of the context, held until the job has sent. Two orgs that share a key only wait for
    /// each other. Without PostgreSQL (the in-memory store of the unit tests) there is no concurrent writer and nothing is locked.
    /// </summary>
    private sealed class OrgSendLock : IAsyncDisposable
    {
        private const int LockClass = 0x43724D49;

        private static readonly TimeSpan LockWait = TimeSpan.FromMinutes(10);

        private readonly AppDbContext? _db;

        private readonly int _key;

        private OrgSendLock(AppDbContext? db, int key)
        {
            _db = db;
            _key = key;
        }

        public static async Task<OrgSendLock> AcquireAsync(AppDbContext db, Guid orgId, CancellationToken cancellationToken)
        {
            if (!db.Database.IsNpgsql())
                return new OrgSendLock(null, 0);

            var key = KeyOf(orgId);
            var commandTimeout = db.Database.GetCommandTimeout();
            await db.Database.OpenConnectionAsync(cancellationToken);
            try
            {
                // The job of the org that holds the lock may be sending a whole day's batch: waiting for it must outlast a plain query.
                db.Database.SetCommandTimeout(LockWait);
                await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_lock({LockClass}, {key})", cancellationToken);
            }
            catch
            {
                await db.Database.CloseConnectionAsync();
                throw;
            }
            finally
            {
                db.Database.SetCommandTimeout(commandTimeout);
            }

            return new OrgSendLock(db, key);
        }

        public async ValueTask DisposeAsync()
        {
            if (_db is null)
                return;

            try
            {
                await _db.Database.ExecuteSqlAsync($"SELECT pg_advisory_unlock({LockClass}, {_key})", CancellationToken.None);
            }
            finally
            {
                await _db.Database.CloseConnectionAsync();
            }
        }

        private static int KeyOf(Guid orgId)
        {
            var bytes = orgId.ToByteArray();
            return BitConverter.ToInt32(bytes, 0) ^ BitConverter.ToInt32(bytes, 4) ^ BitConverter.ToInt32(bytes, 8) ^ BitConverter.ToInt32(bytes, 12);
        }
    }
}
