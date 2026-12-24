using Casazen.Core.Dashboard.Contracts;

namespace Casazen.Web.Dashboard.DTOs;

public sealed record WorkLogTodayDto(int People, int CasaZen);

public sealed record WorkKindCountDto(string Kind, int Count);

public sealed record WorkLogSummaryDto(WorkLogTodayDto Today, IReadOnlyList<WorkKindCountDto> LastMonth)
{
    public static WorkLogSummaryDto From(WorkLogSummary summary) => new(
        new WorkLogTodayDto(summary.PeopleToday, summary.CasaZenToday),
        summary.LastMonth.Select(c => new WorkKindCountDto(c.Kind.ToString(), c.Count)).ToList());
}
