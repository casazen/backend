using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;

namespace Casazen.Core.Assistant;

/// <summary>
/// When the assistant may send a draft to the guest by itself. Every condition below has to hold; otherwise the draft waits for approval and the verdict lists every
/// condition that failed, so the host reads why.
/// </summary>
/// <remarks>
/// The host's switch and threshold are the only gates the host sets. The other conditions are the platform's and the host cannot lift them: a message about money,
/// a cancellation, a complaint, a damage, safety, legal matters or personal data, an urgent message, a message that matches no situation, and an answer built
/// on sources that disagree always go to a person.
/// </remarks>
public static class AutoSendRules
{
    public const string SwitchOffCode = "auto_send_off";
    public const string BelowThresholdCode = "confidence_below_threshold";
    public const string SensitiveCode = "sensitive_category";
    public const string SituationNotAutomaticCode = "situation_not_automatic";
    public const string UrgentCode = "urgent_message";
    public const string OutsideHoursCode = "outside_hours";
    public const string SourcesConflictCode = "sources_conflict";
    public const string BrokenRulesCode = "rules_broken";

    /// <param name="context">What the pipeline knows of the draft.</param>
    /// <param name="featureEnabled">The platform lets the assistant send by itself (<c>Features:AssistantAutoSend</c>).</param>
    /// <param name="localTime">The time of day at the property, for the hours of the rules.</param>
    public static AutoSendVerdict Evaluate(AutoSendContext context, bool featureEnabled, TimeOnly localTime)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!featureEnabled)
            return AutoSendVerdict.Refused(AutoSendVerdict.NotEnabledCode);

        var failures = new List<string>();
        if (!context.Rules.Enabled || !context.Rules.AutoSend)
            failures.Add(SwitchOffCode);

        if (context.Confidence.Score < context.Rules.ConfidenceThreshold)
            failures.Add(BelowThresholdCode);

        if (context.Confidence.BrokenRules.Count > 0)
            failures.Add(BrokenRulesCode);

        if (context.SensitiveCategories != SensitiveCategory.None)
            failures.Add(SensitiveCode);

        if (context.Mode == AssistantMode.Escalate || !AssistantModeRules.IsAllowed(context.Situation, AssistantMode.Automatic))
            failures.Add(SituationNotAutomaticCode);

        if (context.Urgency == AssistantUrgency.Urgent)
            failures.Add(UrgentCode);

        if (!WithinHours(context.Rules.HoursFrom, context.Rules.HoursTo, localTime))
            failures.Add(OutsideHoursCode);

        if (context.SourcesConflict)
            failures.Add(SourcesConflictCode);

        return failures.Count == 0 ? new AutoSendVerdict(true, []) : new AutoSendVerdict(false, failures);
    }

    /// <summary>
    /// Whether <paramref name="time"/> is in the window from <paramref name="from"/> (included) to <paramref name="to"/> (excluded); a window whose end comes before its
    /// start crosses midnight. No window (either end missing) is any time.
    /// </summary>
    public static bool WithinHours(TimeOnly? from, TimeOnly? to, TimeOnly time)
    {
        if (from is not { } start || to is not { } end)
            return true;

        return start <= end ? time >= start && time < end : time >= start || time < end;
    }
}
