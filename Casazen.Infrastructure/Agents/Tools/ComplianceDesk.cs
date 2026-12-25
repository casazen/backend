using System.Globalization;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Regulatory.Contracts;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Regulatory;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Agents.Tools;

/// <summary>The evening check as the agents read it: the houses the tool may touch, and the problems in words a person already understands.</summary>
public sealed class ComplianceDesk(AppDbContext db, IComplianceReview reviews, IAgentToolScope scope)
{
    public const string Module = "compliance";

    private const int MostStays = 5;

    public async Task<ComplianceReview> ReadAsync(AgentToolCall call, Guid? propertyId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(call);

        var review = (await reviews.ReadAsync(call.OrgId, ct)).Of(scope.PropertyIds);
        return propertyId is { } house ? review.Of([house]) : review;
    }

    public async Task<CultureInfo> CultureAsync(Guid orgId, CancellationToken ct) =>
        ComplianceReviewTexts.CultureOf(await db.Orgs.AsNoTracking().Where(o => o.Id == orgId).Select(o => o.DefaultLanguage).FirstOrDefaultAsync(ct));

    public static object Count(IEnumerable<ComplianceReviewState> states)
    {
        var counted = states.CountBy(state => state).ToDictionary(pair => pair.Key, pair => pair.Value);
        return new
        {
            proven = counted.GetValueOrDefault(ComplianceReviewState.Proven),
            waiting = counted.GetValueOrDefault(ComplianceReviewState.Waiting),
            toCheck = counted.GetValueOrDefault(ComplianceReviewState.ToCheck),
        };
    }

    // What expires first comes first: the list is cut.
    public static IReadOnlyList<object> Problems(ComplianceReview review, CultureInfo culture, int most) =>
        review.Problems.OrderBy(problem => problem.LastDay ?? DateOnly.MaxValue).ThenBy(problem => problem.Day).ThenBy(problem => problem.PropertyId).Take(most)
            .Select(object (problem) => new
            {
                code = problem.Code,
                text = ComplianceReviewTexts.Of(problem, review.Today, culture),
                propertyId = problem.PropertyId,
                day = problem.Day,
                expected = problem.Expected,
                found = problem.Found,
                stays = problem.IsIstat ? (int?)null : problem.BookingIds.Count,
                bookingIds = problem.IsIstat ? null : problem.BookingIds.Take(MostStays).ToList(),
                portalKeepsUntil = problem.LastDay,
                dueAt = problem.DueAt,
            })
            .ToList();
}
