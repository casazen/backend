using System.Globalization;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Agents.Services.Updates;

/// <summary>Writes what an update did, in both languages: the first item says what happened, the others what is possible from now on.</summary>
public sealed class AgentUpdateNotices(AppDbContext db, IAgentToolReleases releases, IEnumerable<AgentTextSource> sources, TimeProvider clock)
{
    private const int MaxNews = 10;

    private static readonly CultureInfo Italian = CultureInfo.GetCultureInfo("it");
    private static readonly CultureInfo English = CultureInfo.GetCultureInfo("en");

    /// <summary>Added to the context, not saved: it goes with what it tells about.</summary>
    public AgentFlowNotice Add(AgentFlow flow, AgentUpdateNews news)
    {
        ArgumentNullException.ThrowIfNull(flow);
        ArgumentNullException.ThrowIfNull(news);

        var notice = new AgentFlowNotice
        {
            OrgId = flow.OrgId,
            FlowId = flow.Id,
            FromVersion = news.FromVersion,
            ToVersion = news.ToVersion,
            ItemsJson = AgentJson.Serialize(ItemsOf(news)),
            UserId = flow.OwnerUserId,
            Status = news.Status,
            CreatedAt = clock.GetUtcNow().UtcDateTime,
        };
        db.AgentFlowNotices.Add(notice);
        return notice;
    }

    /// <summary>What was still to do and no longer is: the person must not find it next to what was done.</summary>
    public async Task CloseAsync(AgentFlow flow, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(flow);

        var now = clock.GetUtcNow().UtcDateTime;
        await db.AgentFlowNotices
            .Where(notice => notice.OrgId == flow.OrgId && notice.FlowId == flow.Id && notice.SeenAt == null && notice.Status != AgentFlowNoticeStatus.Applied)
            .ExecuteUpdateAsync(set => set.SetProperty(notice => notice.SeenAt, now), ct);
    }

    private List<AgentNoticeItem> ItemsOf(AgentUpdateNews news)
    {
        var key = news.Status switch
        {
            AgentFlowNoticeStatus.Applied when news.Cases == 0 => "AgentUpdateAppliedNoCases",
            AgentFlowNoticeStatus.Applied when news.Cases == 1 => "AgentUpdateAppliedOneCase",
            AgentFlowNoticeStatus.Available when news.Stopped => "AgentUpdateAvailableStopped",
            _ => $"AgentUpdate{news.Status}",
        };
        List<AgentNoticeItem> items = [new(In("AgentUpdateTitle"), In(key, ("functions", NamesOf(news.Changes)), ("count", In(news.Cases))))];
        if (news.Status is AgentFlowNoticeStatus.Applied or AgentFlowNoticeStatus.Available)
        {
            items.AddRange(news.Changes
                .SelectMany(change => releases.After(change.Latest?.Name ?? change.Name, change.Latest?.Name == change.Name ? change.UsedVersion : 0).Select(release => (change, release)))
                .Where(row => row.release.News is { It.Length: > 0, En.Length: > 0 })
                .Take(MaxNews)
                .Select(row => new AgentNoticeItem(row.release.News, WhereOf(news.Definition, row.change, row.release))));
        }

        return items;
    }

    private AgentFlowText WhereOf(AgentFlowDefinition definition, AgentFunctionChange change, AgentToolRelease release)
    {
        var step = definition.Steps.FirstOrDefault(step => step.Tools.Contains(change.Name, StringComparer.Ordinal));
        return step?.Name is { } name ? In("AgentUpdateWhere", ("step", name))
            : step?.AgentName is { Length: > 0 } agent ? In("AgentUpdateWhere", ("step", new AgentFlowText(agent, agent)))
            : release.Title;
    }

    private AgentFlowText NamesOf(IReadOnlyList<AgentFunctionChange> changes)
    {
        var some = In("AgentUpdateSomeFunction");
        return new AgentFlowText(ListIn(Italian, some.It), ListIn(English, some.En));

        string ListIn(CultureInfo culture, string otherwise) =>
            string.Join(", ", changes.Select(change => (TitleOf(change.Latest?.Name, culture) ?? TitleOf(change.Name, culture)) is { } title ? $"«{title}»" : otherwise).Distinct(StringComparer.Ordinal));
    }

    private string? TitleOf(string? function, CultureInfo culture) =>
        function is null ? null : sources.Select(source => source.Find($"AgentTool{AgentTextKeys.Pascal(function)}", culture)).FirstOrDefault(text => !string.IsNullOrWhiteSpace(text));

    private static AgentFlowText In(int number) => new(number.ToString(Italian), number.ToString(English));

    private static AgentFlowText In(string key, params (string Name, AgentFlowText Value)[] facts) =>
        new(Write(key, Italian, facts.Select(fact => (fact.Name, fact.Value.It))), Write(key, English, facts.Select(fact => (fact.Name, fact.Value.En))));

    private static string Write(string key, CultureInfo culture, IEnumerable<(string Name, string Value)> facts) =>
        facts.Aggregate(
            AgentAutomationTexts.Resources.GetString(key, culture) ?? throw new InvalidOperationException($"The text {key} is missing."),
            (text, fact) => text.Replace($"{{{fact.Name}}}", fact.Value, StringComparison.Ordinal));
}

/// <param name="Definition">The version in use before the update: where the functions were used.</param>
/// <param name="Stopped">The flow does not work until the person decides.</param>
public sealed record AgentUpdateNews(
    AgentFlowNoticeStatus Status, int FromVersion, int ToVersion, AgentFlowDefinition Definition, IReadOnlyList<AgentFunctionChange> Changes, int Cases = 0, bool Stopped = false);
