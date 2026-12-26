using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Regulatory;
using Casazen.Core.Regulatory.Contracts;

namespace Casazen.Infrastructure.Agents.Tools;

public sealed record ComplianceExpectedInput(Guid? PropertyId, int? Limit);

public sealed class ComplianceExpectedTool(ComplianceDesk desk) : AgentTool<ComplianceExpectedInput>, IAgentToolModule
{
    private const int DefaultLimit = 20;

    public string Module => ComplianceDesk.Module;

    public override AgentToolDescriptor Descriptor { get; } = new(
        "compliance.expected", 1, AgentToolEffect.Read, "booking.read", null,
        """
        {
          "type": "object",
          "properties": {
            "propertyId": { "type": "string", "format": "uuid" },
            "limit": { "type": "integer", "minimum": 1, "maximum": 50, "description": "The most problems and arrivals in each list. Twenty when missing." }
          },
          "additionalProperties": false
        }
        """,
        AgentConfirmation.Never,
        "The arrivals of the last 30 days and the ISTAT months that need a report, against what the police and the region answered. \"proven\" has its receipt, \"waiting\" is still in time, "
        + "\"toCheck\" needs a person. Counts, identifiers and dates, never who the guests are.")
    {
        Gives = "{today, arrivals: {proven, waiting, toCheck}, istatMonths: {proven, waiting, toCheck}, receiptsToDownload, accountsRefused, problemsTotal, problems: [{code, text, propertyId?, day?, dueAt?}], waiting: [{bookingId, propertyId, arrival, guests, why, dueAt?}]}",
    };

    protected override async Task<AgentToolResult> ExecuteAsync(ComplianceExpectedInput input, AgentToolCall call, CancellationToken ct)
    {
        var limit = input.Limit ?? DefaultLimit;
        var review = await desk.ReadAsync(call, input.PropertyId, ct);
        return Done(
            new
            {
                today = review.Today,
                arrivals = ComplianceDesk.Count(review.Arrivals.Select(a => a.State)),
                istatMonths = ComplianceDesk.Count(review.IstatMonths.Select(m => m.State)),
                receiptsToDownload = review.Accounts.Where(a => !a.Refused).Sum(a => a.Wanted.Count),
                accountsRefused = review.Accounts.Count(a => a.Refused),
                problemsTotal = review.Problems.Count,
                problems = ComplianceDesk.Problems(review, await desk.CultureAsync(call.OrgId, ct), limit),
                waiting = review.Arrivals.Where(a => a.State == ComplianceReviewState.Waiting).OrderBy(a => a.Arrival).ThenBy(a => a.BookingId).Take(limit)
                    .Select(a => new { bookingId = a.BookingId, propertyId = a.PropertyId, arrival = a.Arrival, guests = a.Guests, why = a.Code, dueAt = a.DueAt }).ToList(),
            },
            ComplianceOutcome.CodeOf(review));
    }
}

public sealed record IstatOutcomeInput(Guid? PropertyId, string? Month);

public sealed class IstatOutcomeFetchTool(ComplianceDesk desk) : AgentTool<IstatOutcomeInput>, IAgentToolModule
{
    private const int MostMonths = 100;

    public string Module => ComplianceDesk.Module;

    public override AgentToolDescriptor Descriptor { get; } = new(
        "istat.outcome.fetch", 1, AgentToolEffect.Read, "booking.read", null,
        """
        {
          "type": "object",
          "properties": {
            "propertyId": { "type": "string", "format": "uuid" },
            "month": { "type": "string", "pattern": "^[0-9]{4}-[0-9]{2}$", "description": "This month or the one before, as 2027-01. Both when missing." }
          },
          "additionalProperties": false
        }
        """,
        AgentConfirmation.Never,
        "What the region answered to the ISTAT reports, house by house and month by month. \"link\" says how they get there: \"direct\" CasaZen sends after a yes, \"toVerify\" CasaZen does not "
        + "send to that region yet, \"none\" a person uses the site of the region. It never sends.")
    {
        Gives = "{total, counts: {proven, waiting, toCheck}, months: [{propertyId, month: yyyy-MM, state, why, dueAt?}]}",
    };

    protected override async Task<AgentToolResult> ExecuteAsync(IstatOutcomeInput input, AgentToolCall call, CancellationToken ct)
    {
        var review = await desk.ReadAsync(call, input.PropertyId, ct);
        var months = review.IstatMonths.Where(m => input.Month is null || m.Month.ToString("yyyy-MM", System.Globalization.CultureInfo.InvariantCulture) == input.Month).ToList();
        return Done(
            new
            {
                total = months.Count,
                counts = ComplianceDesk.Count(months.Select(m => m.State)),
                months = months.OrderByDescending(m => m.State).ThenBy(m => m.Month).ThenBy(m => m.PropertyId).Take(MostMonths).Select(m => new
                {
                    propertyId = m.PropertyId,
                    month = m.Month.ToString("yyyy-MM", System.Globalization.CultureInfo.InvariantCulture),
                    state = m.State,
                    why = m.Code,
                    link = m.Link,
                    daysToCheck = m.Days,
                    dueAt = m.DueAt,
                }).ToList(),
            },
            months.Any(m => m.Link == IstatLink.ToVerify) ? ComplianceAgentCodes.RegionToVerify : AgentReasons.Done);
    }
}

public static class ComplianceOutcome
{
    public static string CodeOf(ComplianceReview review)
    {
        ArgumentNullException.ThrowIfNull(review);
        if (review.Problems.Count > 0)
            return ComplianceAgentCodes.ToCheck;

        return review.Arrivals.All(a => a.State == ComplianceReviewState.Proven) && review.IstatMonths.All(m => m.State == ComplianceReviewState.Proven)
            ? ComplianceAgentCodes.Proven
            : ComplianceAgentCodes.OnlyWaiting;
    }
}
