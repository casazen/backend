using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Models;
using Casazen.Core.Options;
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

public sealed record GroupConfirmationRequest(int Queued, int Remaining);

/// <summary>
/// The confirmation e-mail asked at once for the members of a group who wait for it (<see cref="CrmContactRules.ReasonNotConfirmed"/>). Only the
/// addresses the caller sees whose basis allows promotions once confirmed (<see cref="CrmReachability.AwaitingConfirmation"/>: never a
/// service-only address nor an OTA relay, which is not the guest's), not suppressed and never asked before: a repeated request asks nobody twice.
/// The org gets at most <c>Crm:ImportConfirmationDailyLimit</c> of these e-mails a day (Italian time), counting every confirmation sent that day,
/// and the e-mails are queued by <see cref="MarketingGroupConfirmationJob"/>, never inside the request.
/// </summary>
public sealed class MarketingGroupConfirmationService(
    AppDbContext db,
    ICrmProfileReadService profiles,
    IMarketingConfirmationService confirmation,
    IConditionEvaluator conditionEvaluator,
    IBackgroundJobClient jobs,
    IOptions<CrmOptions> options,
    TimeProvider timeProvider,
    ILogger<MarketingGroupConfirmationService> logger,
    IFeatureFlags? featureFlags = null,
    IConfiguration? configuration = null)
{
    private readonly CrmReachability _reachability = CrmReachability.For(featureFlags);

    public async Task<GroupConfirmationRequest> RequestAsync(HostScope scope, Guid segmentId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);

        var segment = await GuestSegmentScope.FindAsync(db, scope, segmentId, cancellationToken)
            ?? throw new NotFoundException("Segment not found") { Code = "segment_not_found", MessageKey = "segment_not_found" };
        if (GuestSegmentScope.ConditionOf(segment) is not { } condition || !MarketingSegmentRules.IsValid(condition, conditionEvaluator))
            return new GroupConfirmationRequest(0, 0);

        var reasons = await new MarketingAudienceQuery(db, timeProvider, _reachability).ReasonsAsync(condition, scope, null, null, cancellationToken);
        var waiting = reasons.Where(pair => pair.Value == CrmContactRules.ReasonNotConfirmed).Select(pair => pair.Key).ToList();
        if (waiting.Count == 0)
            return new GroupConfirmationRequest(0, 0);

        var candidates = Candidates(scope, waiting);
        var total = await candidates.CountAsync(cancellationToken);
        var capacity = Math.Max(0, options.Value.ImportConfirmationDailyLimit - await SentTodayAsync(scope.OrgId, cancellationToken));
        if (total == 0 || capacity == 0)
            return new GroupConfirmationRequest(0, total);

        var ids = await candidates
            .OrderBy(contact => contact.CreatedAt)
            .ThenBy(contact => contact.Id)
            .Select(contact => contact.Id)
            .Take(capacity)
            .ToArrayAsync(cancellationToken);
        var orgId = scope.OrgId;
        jobs.Enqueue<MarketingGroupConfirmationJob>(job => job.ExecuteAsync(orgId, ids, CancellationToken.None));

        logger.LogInformation(
            "Confirmation of {Count} contacts of group {SegmentId} of org {OrgId} queued ({Remaining} left)", ids.Length, segmentId, orgId, total - ids.Length);
        return new GroupConfirmationRequest(ids.Length, total - ids.Length);
    }

    public async Task<int> SendAsync(Guid orgId, IReadOnlyCollection<Guid> contactIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(contactIds);

        if (!await CommercialModuleAccess.HasAsync(db, orgId, "crm", configuration, cancellationToken)) return 0;
        var limit = options.Value.ImportConfirmationDailyLimit;
        var sentToday = await SentTodayAsync(orgId, cancellationToken);
        var queued = 0;
        foreach (var contactId in contactIds)
        {
            if (sentToday >= limit)
                break;

            if (await confirmation.SendConfirmationAsync(orgId, contactId, MarketingConfirmationTrigger.Host, cancellationToken)
                == MarketingConfirmationSendOutcome.Queued)
            {
                queued++;
                sentToday++;
            }
        }

        return queued;
    }

    private IQueryable<GuestContact> Candidates(HostScope scope, List<Guid> waitingProfiles)
    {
        var reached = profiles.ProfilesInScope(scope);
        return profiles.ContactsInScope(scope)
            .Where(_reachability.AwaitingConfirmation)
            .Where(contact => !contact.IsSuppressed
                && contact.ConfirmationSentCount == 0
                && contact.GuestCrmProfileId != null
                && waitingProfiles.Contains(contact.GuestCrmProfileId.Value)
                && reached.Any(profile => profile.Id == contact.GuestCrmProfileId));
    }

    private Task<int> SentTodayAsync(Guid orgId, CancellationToken cancellationToken)
    {
        var since = RomeCalendar.StartOfDayUtc(timeProvider.TodayInRomeAsDateOnly());
        return db.GuestContacts.CountAsync(contact => contact.OrgId == orgId && contact.ConfirmationSentAt >= since, cancellationToken);
    }
}
