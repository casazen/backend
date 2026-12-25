using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Improvement;
using Casazen.Core.Agents.Models;
using Casazen.Core.Agents.Options;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Agents.Services.Improvement;

/// <summary>A lesson with what it holds already read.</summary>
public sealed record AgentWrittenLesson(AgentLesson Row, AgentLessonFacts Facts, AgentLessonFix Fix);

/// <summary>The lessons of one mistake: always of the same flow, so of one organization.</summary>
public sealed record AgentLessonGroup(string Signature, AgentErrorKind Kind, string Code, string? Tool, IReadOnlyList<AgentWrittenLesson> Lessons, AgentLessonPattern Pattern)
{
    public IReadOnlyList<string> Corrections => [.. Lessons.Select(lesson => lesson.Fix.Correction).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase)];

    /// <summary>One case is chance. Three are a habit, and one is enough when a person says what is wrong.</summary>
    public bool IsEnough => Lessons.Count >= AgentLessonPattern.MinCases || Corrections.Count > 0;
}

/// <summary>Writes a lesson for each mistake of the finished cases, once, and puts together the ones that repeat.</summary>
public sealed class AgentLessonBook(AppDbContext db, IOptions<AgentImprovementOptions> options, TimeProvider clock)
{
    public async Task WriteAsync(Guid orgId, Guid flowId, IReadOnlyList<AgentClosedCase> cases, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(cases);

        var runIds = cases.Select(closed => closed.Run.Id).ToList();
        var known = (await db.AgentLessons.AsNoTracking()
                .Where(lesson => lesson.OrgId == orgId && lesson.FlowId == flowId && lesson.RunId != null && runIds.Contains(lesson.RunId.Value))
                .Select(lesson => new { lesson.RunId, lesson.Signature })
                .ToListAsync(ct))
            .Select(lesson => (lesson.RunId!.Value, lesson.Signature))
            .ToHashSet();
        var now = clock.GetUtcNow().UtcDateTime;
        foreach (var closed in cases)
        {
            foreach (var signal in AgentCaseReview.SignalsOf(closed))
            {
                var signature = AgentLessonSignature.Of(flowId, signal.Kind, signal.Tool, signal.Code);
                if (!known.Add((closed.Run.Id, signature)))
                    continue;

                db.AgentLessons.Add(new AgentLesson
                {
                    OrgId = orgId,
                    FlowId = flowId,
                    RunId = closed.Run.Id,
                    Kind = signal.Kind,
                    Tool = signal.Tool,
                    Condition = signal.Code,
                    Cause = AgentJson.Serialize(signal.Facts),
                    Fix = AgentJson.Serialize(signal.Fix),
                    Signature = signature,
                    CreatedAt = now,
                });
            }
        }

        await db.SaveChangesAsync(ct);
    }

    /// <summary>The mistakes that repeat and still wait for an answer, the ones a person spoke about first.</summary>
    public async Task<IReadOnlyList<AgentLessonGroup>> GroupsAsync(Guid orgId, Guid flowId, IReadOnlyList<AgentClosedCase> cases, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(cases);

        var since = clock.GetUtcNow().UtcDateTime.AddDays(-options.Value.WindowDays);
        var rows = await db.AgentLessons
            .Where(lesson => lesson.OrgId == orgId && lesson.FlowId == flowId && lesson.CreatedAt >= since
                             && (lesson.Status == AgentLessonStatus.Open || lesson.Status == AgentLessonStatus.Grouped))
            .OrderBy(lesson => lesson.CreatedAt).ThenBy(lesson => lesson.Id)
            .ToListAsync(ct);
        var groups = new List<AgentLessonGroup>();
        foreach (var same in rows.GroupBy(lesson => lesson.Signature, StringComparer.Ordinal))
        {
            var lessons = same
                .Select(row => AgentLessonFacts.FromStored(row.Cause) is { } facts && AgentLessonFix.FromStored(row.Fix) is { } fix ? new AgentWrittenLesson(row, facts, fix) : null)
                .OfType<AgentWrittenLesson>()
                .ToList();
            if (lessons.Count == 0 || !AgentErrorKinds.CanBeImproved(lessons[0].Facts.Code))
                continue;

            var group = new AgentLessonGroup(same.Key, lessons[0].Row.Kind, lessons[0].Facts.Code, lessons[0].Row.Tool, lessons, PatternOf(lessons, cases));
            if (!group.IsEnough)
                continue;

            foreach (var lesson in lessons)
                lesson.Row.Status = AgentLessonStatus.Grouped;
            groups.Add(group);
        }

        await db.SaveChangesAsync(ct);
        return [.. groups.OrderByDescending(group => group.Corrections.Count > 0).ThenByDescending(group => group.Lessons.Count)];
    }

    /// <summary>The mistake has had its answer: the same cases do not ask again, and new ones start a new count.</summary>
    public Task CloseAsync(Guid orgId, Guid flowId, string signature, AgentLessonStatus status, CancellationToken ct) => db.AgentLessons
        .Where(lesson => lesson.OrgId == orgId && lesson.FlowId == flowId && lesson.Signature == signature
                         && (lesson.Status == AgentLessonStatus.Open || lesson.Status == AgentLessonStatus.Grouped))
        .ExecuteUpdateAsync(set => set.SetProperty(lesson => lesson.Status, status), ct);

    private static AgentLessonPattern PatternOf(List<AgentWrittenLesson> lessons, IReadOnlyList<AgentClosedCase> cases)
    {
        var bySupplier = lessons.Any(lesson => lesson.Facts.SupplierId is not null);
        IReadOnlyList<AgentCircumstance> all = bySupplier
            ? [.. cases.SelectMany(closed => closed.Requests.Select(request => new AgentCircumstance(DayOf(request.Day ?? closed.Day), request.SupplierId)))]
            : [.. cases.Select(closed => new AgentCircumstance(DayOf(closed.Day), null))];
        return AgentLessonPattern.Find([.. lessons.Select(lesson => new AgentCircumstance(lesson.Facts.Weekday, lesson.Facts.SupplierId))], all);

        static int? DayOf(DateOnly? day) => day is { } date ? AgentCaseReview.WeekdayOf(date) : null;
    }
}
