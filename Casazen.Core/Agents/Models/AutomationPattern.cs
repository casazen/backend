using System.Security.Cryptography;
using System.Text;

namespace Casazen.Core.Agents.Models;

/// <summary>The same action, in the same situation, again and again. Codes only: the words are written when somebody reads it.</summary>
/// <param name="Situation">The conditions without the choice, sorted.</param>
/// <param name="Weekday">For a weekly job, the day it is done on (<c>fri</c>).</param>
/// <param name="PropertyId">The house, when it always happens in the same one.</param>
public sealed record AutomationPattern(
    string ActionCode, string SubjectType, string? Moment, IReadOnlyList<string> Situation, string? Choice, string? Weekday, Guid? PropertyId, int Count, int WindowDays, decimal Consistency)
{
    public bool IsWeekly => Weekday is not null;

    /// <summary>Action, object, relative moment and conditions. The choice and the house are not part of it: when they change it is the same habit, described again.</summary>
    public string Signature() => Convert.ToHexStringLower(
        SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', ActionCode, SubjectType, IsWeekly ? $"weekly:{Weekday}" : Moment, string.Join(' ', Situation)))));

    /// <summary>A «no» is worth for the action in that situation, not only for that hour: otherwise the same proposal would come back a little different.</summary>
    public bool IsLike(string actionCode, AutomationSuggestionDetail refused)
    {
        ArgumentNullException.ThrowIfNull(refused);
        return ActionCode == actionCode
               && OperatorActionConditions.WithoutDay(Situation).SequenceEqual(OperatorActionConditions.WithoutDay(refused.Situation), StringComparer.Ordinal)
               && (Weekday is null || refused.Weekday is null || Weekday == refused.Weekday);
    }
}

public sealed record AutomationSuggestionDetail
{
    public string? SubjectType { get; init; }

    public string? Moment { get; init; }

    public IReadOnlyList<string> Situation { get; init; } = [];

    public string? Choice { get; init; }

    public string? Weekday { get; init; }

    public static AutomationSuggestionDetail Of(AutomationPattern pattern)
    {
        ArgumentNullException.ThrowIfNull(pattern);
        return new() { SubjectType = pattern.SubjectType, Moment = pattern.Moment, Situation = pattern.Situation, Choice = pattern.Choice, Weekday = pattern.Weekday };
    }

    public static AutomationSuggestionDetail FromStored(string json) => AgentJson.Read<AutomationSuggestionDetail>(json) ?? new();

    public string ToJson() => AgentJson.Serialize(this);
}

/// <summary>How many times one person did one action in one day and one situation: the row the database counts.</summary>
public sealed record OperatorActionCount(string ActionCode, string SubjectType, Guid? PropertyId, string? Moment, string? Conditions, DateOnly Day, int Times);
