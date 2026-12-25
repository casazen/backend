using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;

namespace Casazen.Infrastructure.Agents.Services;

/// <summary>The yes of a person, with the question they read when they gave it.</summary>
public sealed record AgentGivenYes(string? Code, decimal? Amount, string? Currency, IReadOnlyDictionary<string, string>? Facts);

/// <summary>Whether a write waits for a person. The answer never comes from the AI: only from the tool, the limits of the flow and what a dry run of the tool found.</summary>
public static class AgentConfirmationRule
{
    public const string AmountFact = "amount";

    public const string LimitFact = "limit";

    /// <summary>The code of the question, or <c>null</c> when the write may go on.</summary>
    public static string? Of(AgentToolDescriptor tool, AgentToolResult preview, AgentExecutionLimits limits, bool askedByFlow)
    {
        ArgumentNullException.ThrowIfNull(tool);
        ArgumentNullException.ThrowIfNull(preview);
        ArgumentNullException.ThrowIfNull(limits);

        if (tool.Effect == AgentToolEffect.Read)
            return null;

        // A tool that asks whatever the amount knows more than the amount says, for example that a card is charged: its question carries the amount and the limit too.
        var ownRequest = preview.Confirmation?.Code is { Length: > 0 } code ? code : AgentReasons.ToolNeedsConfirmation;
        var asksByItself = preview.Outcome == AgentStepOutcome.NeedsConfirmation;
        if (asksByItself && ownRequest != AgentReasons.ToolNeedsConfirmation)
            return ownRequest;

        var amount = preview.Confirmation?.Amount;
        if (tool.Confirmation == AgentConfirmation.OverLimit && amount is > 0 && IsOver(amount.Value, preview.Confirmation!.Currency, limits))
            return AgentReasons.ToolAmountOverLimit;

        // What leaves CasaZen or cannot be taken back asks also when its tool forgot to say so.
        var always = tool.Confirmation == AgentConfirmation.Always || tool.Effect == AgentToolEffect.SensitiveWrite || asksByItself;
        if (always || askedByFlow)
            return ownRequest;

        return limits.Autonomy != AgentAutonomy.Ask || (tool.Confirmation == AgentConfirmation.Never && tool.Effect == AgentToolEffect.ReversibleWrite)
            ? null
            : ownRequest;
    }

    public static bool IsOver(decimal amount, string? currency, AgentExecutionLimits limits)
    {
        ArgumentNullException.ThrowIfNull(limits);

        // With no limit written, or in a currency the limit does not speak of, no amount can be called within it.
        return limits.MaxAmount is not AgentExecutionLimits.Unlimited
               && (limits.MaxAmount is not { } most || !IsSameCurrency(currency, limits.Currency, limits) || amount > most);
    }

    /// <summary>Whether a yes is worth for the write as it is now: the same question, about the same facts, for an amount that is not higher.</summary>
    public static bool Covers(AgentGivenYes yes, string code, AgentConfirmationRequest? now, AgentExecutionLimits limits)
    {
        ArgumentNullException.ThrowIfNull(yes);
        return string.Equals(yes.Code, code, StringComparison.Ordinal) && IsWithin(yes, now, limits) && ShowsTheSame(yes.Facts, now);
    }

    public static bool IsWithin(AgentGivenYes yes, AgentConfirmationRequest? now, AgentExecutionLimits limits)
    {
        ArgumentNullException.ThrowIfNull(yes);
        ArgumentNullException.ThrowIfNull(limits);
        return now?.Amount is not { } amount || (yes.Amount is { } most && amount <= most && IsSameCurrency(yes.Currency, now.Currency, limits));
    }

    // The amount is compared as a number, because a lower one is inside the same yes, and the limit belongs to the flow and not to what is done.
    private static bool ShowsTheSame(IReadOnlyDictionary<string, string>? shown, AgentConfirmationRequest? now)
    {
        var (before, after) = (Compared(shown), Compared(now?.Facts));
        return before.Count == after.Count && before.All(fact => after.TryGetValue(fact.Key, out var same) && string.Equals(same, fact.Value, StringComparison.Ordinal));

        Dictionary<string, string> Compared(IReadOnlyDictionary<string, string>? facts) => (facts ?? new Dictionary<string, string>())
            .Where(fact => now?.Amount is null || fact.Key is not (AmountFact or LimitFact))
            .ToDictionary(fact => fact.Key, fact => fact.Value, StringComparer.Ordinal);
    }

    private static bool IsSameCurrency(string? one, string? other, AgentExecutionLimits limits) =>
        string.Equals(one ?? limits.Currency, other ?? limits.Currency, StringComparison.OrdinalIgnoreCase);
}
