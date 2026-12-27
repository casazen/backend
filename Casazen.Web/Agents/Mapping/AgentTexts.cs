using System.Globalization;
using System.Text.RegularExpressions;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Web.Agents.DTOs;
using Casazen.Web.Resources;
using Microsoft.Extensions.Localization;

namespace Casazen.Web.Agents.Mapping;

/// <summary>
/// The words of the codes of the engine. A code becomes the name of a resource (<c>amount.over_limit</c> → <c>AgentReasonAmountOverLimit</c>) whose <c>{names}</c> are the facts;
/// when a fact is missing the shorter text of the same code takes its place, so a sentence with a hole never comes out.
/// </summary>
public sealed partial class AgentTexts(IStringLocalizer<SharedResources> localizer, IEnumerable<AgentTextSource>? sources = null) : IAgentTextRenderer
{
    // A question about time that runs out offers to go on or to take over: there is nothing to accept.
    private const string AtRiskSuffix = ".at_risk";

    private readonly IReadOnlyList<AgentTextSource> _sources = sources?.ToList() ?? [];

    private const string FallbackLanguage = "it";

    private static readonly string[] HeldByTheStrategy = ["AgentQuestionDetailLimited", "AgentQuestionDetailLeftOut", "AgentQuestionDetailGapsLeft"];

    private static readonly string[] Variants = ["", "Short", "Bare"];

    public AgentQuestionText Question(AgentQuestion question, CultureInfo? culture = null)
    {
        ArgumentNullException.ThrowIfNull(question);

        using var language = Language.Use(culture);
        var facts = question.Facts;
        return new AgentQuestionText(
            question.Title ?? Find($"AgentQuestion{Pascal(question.Code)}", facts) ?? Of("AgentQuestionOther"),
            question.Detail ?? WithTheStrategy(Find($"AgentQuestion{Pascal(question.Code)}Detail", facts), facts),
            question.Options.ToDictionary(option => option.Key, option => Option(question, option.Key), StringComparer.Ordinal));
    }

    public string Reason(string? code, AgentStepOutcome? outcome, IReadOnlyDictionary<string, string>? facts)
    {
        // What a specialist wrote says more than its code.
        if (facts is not null && facts.TryGetValue("reason", out var reason) && reason.Length > 0)
            return reason;

        return (code is null ? null : Find($"AgentReason{Pascal(code)}", facts)) ?? Of($"AgentOutcome{outcome ?? AgentStepOutcome.Ok}");
    }

    /// <summary>
    /// What a trial says of a case where the flow would stop for a person. The yes a function waits for has the words of a question and none of a reason: without them
    /// the case would read «Fatto» next to «chiederebbe a te».
    /// </summary>
    public string Asked(string code, IReadOnlyDictionary<string, string>? facts)
    {
        ArgumentNullException.ThrowIfNull(code);
        if (facts?.GetValueOrDefault("reason") is { Length: > 0 } || Refusal(code) is not null)
            return Reason(code, null, facts);

        return Find($"AgentQuestion{Pascal(code)}", facts) ?? Reason(AgentReasons.ConfirmSimulated, null, null);
    }

    /// <param name="people">Their names by identifier: <c>null</c> for who has none to show.</param>
    /// <returns><c>null</c> for nobody, and for who is not in CasaZen any more.</returns>
    public AgentPersonDto? Person(string? id, IReadOnlyDictionary<string, string?> people)
    {
        ArgumentNullException.ThrowIfNull(people);

        return id is not null && people.TryGetValue(id, out var name) ? new AgentPersonDto(id, name ?? Of("AgentPersonUnnamed")) : null;
    }

    public string StepKind(AgentStepKind kind) => Of($"AgentStepKind{kind}");

    public string Check(string code) => Find($"AgentCheck{Pascal(code)}", null) ?? code;

    /// <summary>The name of a tool for a person. A tool with no text of its own keeps its code: better than a wrong word.</summary>
    public string Tool(string name) => Find($"AgentTool{Pascal(name)}", null) ?? name;

    public string? Refusal(string code) => Find($"AgentReason{Pascal(code)}", null);

    public string? Pick(AgentFlowText? text) =>
        text is null ? null : CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == FallbackLanguage ? NotEmpty(text.It) ?? NotEmpty(text.En) : NotEmpty(text.En) ?? NotEmpty(text.It);

    public string Trigger(AgentFlowTrigger? trigger) => trigger switch
    {
        { Kind: AgentTriggerKind.Event, Event: { } name } => Find($"AgentEvent{Pascal(name)}", null, trigger.OffsetHours is { } hours ? Offset(hours) : string.Empty) ?? name,
        { Kind: AgentTriggerKind.Schedule } => Schedule(trigger),
        { Kind: AgentTriggerKind.Webhook } => Of("AgentTriggerWebhook"),
        _ => Of("AgentTriggerRequest"),
    };

    public string Subject(string type, AgentSubjectLabel? label)
    {
        if (type == AgentSubjectTypes.Organization)
            return Of("AgentSubjectOrganization");

        var date = label?.Date?.ToString("d MMMM", CultureInfo.CurrentUICulture);
        return string.Join(" · ", new[] { label?.Name, date }.Where(part => !string.IsNullOrWhiteSpace(part))) is { Length: > 0 } text ? text : Of("AgentSubjectUnknown");
    }

    public string Of(string key) => Raw(key) ?? key;

    // Whoever says yes reads that a change is smaller than the one asked, and why. The facts are there only for the changes the revenue strategy held.
    private string? WithTheStrategy(string? detail, IReadOnlyDictionary<string, string>? facts) =>
        string.Join(' ', new[] { detail }.Concat(HeldByTheStrategy.Select(key => Find(key, facts))).Where(text => text is not null)) is { Length: > 0 } text ? text : null;

    private string Option(AgentQuestion question, string key) => key switch
    {
        AgentAnswerOptions.Approve when question.Input is { Kind: AgentQuestionInput.TextKind } => Of("AgentOptionReply"),
        AgentAnswerOptions.Approve when question.Code.EndsWith(AtRiskSuffix, StringComparison.Ordinal) => Of("AgentOptionContinue"),
        AgentAnswerOptions.Approve => Find("AgentOptionApproveAmount", question.Facts) ?? Of("AgentOptionApprove"),
        AgentAnswerOptions.Reject when question.Input is { Kind: AgentQuestionInput.TextKind } || question.Code.EndsWith(AtRiskSuffix, StringComparison.Ordinal) => Of("AgentOptionTakeOver"),
        _ => Find($"AgentOption{Pascal(key)}", question.Facts) ?? key,
    };

    private string Schedule(AgentFlowTrigger trigger)
    {
        var culture = CultureInfo.CurrentUICulture;
        var italian = culture.TwoLetterISOLanguageName == FallbackLanguage;
        var time = AgentFlowDefinitionValidator.TryParseTime(trigger.Time, out var at) ? at.ToString(italian && at is { Minute: 0, Hour: > 1 } ? "%H" : "H:mm", CultureInfo.InvariantCulture) : string.Empty;
        if (trigger.Days.Count is 0 or 7)
            return localizer["AgentTriggerDaily", time].Value;

        var days = trigger.Days.Order().Select(day => culture.DateTimeFormat.GetDayName((DayOfWeek)(day % 7))).ToList();
        var list = days.Count == 1 ? days[0] : localizer["AgentListAnd", string.Join(", ", days[..^1]), days[^1]].Value;
        return localizer["AgentTriggerWeekly", list, time].Value;
    }

    private string Offset(int hours) => hours switch
    {
        1 => Of("AgentOffsetHour"),
        24 => Of("AgentOffsetDay"),
        > 0 when hours % 24 == 0 => localizer["AgentOffsetDays", hours / 24].Value,
        _ => localizer["AgentOffsetHours", hours].Value,
    };

    private string? Find(string key, IReadOnlyDictionary<string, string>? facts, params object[] arguments)
    {
        foreach (var variant in Variants)
        {
            if (Raw(key + variant) is not { } text)
                return null;

            var missing = false;
            var filled = Fact().Replace(text, match =>
            {
                if (facts is not null && facts.TryGetValue(match.Groups[1].Value, out var value) && value.Length > 0)
                    return value;

                missing = true;
                return string.Empty;
            });
            if (!missing)
                return arguments.Length == 0 ? filled : string.Format(CultureInfo.CurrentCulture, filled, arguments);
        }

        return null;
    }

    private string? Raw(string key) =>
        localizer[key] is { ResourceNotFound: false } text ? text.Value : _sources.Select(source => source.Find(key, CultureInfo.CurrentUICulture)).FirstOrDefault(found => found is not null);

    private static string? NotEmpty(string? text) => string.IsNullOrWhiteSpace(text) ? null : text;

    private static string Pascal(string code) => AgentTextKeys.Pascal(code);

    [GeneratedRegex(@"\{([A-Za-z]+)\}")]
    private static partial Regex Fact();

    private sealed class Language : IDisposable
    {
        private readonly CultureInfo _before = CultureInfo.CurrentUICulture;

        // A job has the language of the server, which is nobody's: Italian, as in the other texts written for the queue.
        public static Language Use(CultureInfo? culture)
        {
            var scope = new Language();
            if (culture is not null || scope._before.Equals(CultureInfo.InvariantCulture))
                CultureInfo.CurrentUICulture = culture ?? CultureInfo.GetCultureInfo(FallbackLanguage);
            return scope;
        }

        public void Dispose() => CultureInfo.CurrentUICulture = _before;
    }
}
