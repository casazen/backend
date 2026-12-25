using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;

namespace Casazen.Infrastructure.Agents.Services;

/// <summary>Whether a write waits for a person. The answer never comes from the AI: only from the tool, the limits of the flow and what a dry run of the tool found.</summary>
public static class AgentConfirmationRule
{
    /// <summary>The code of the question, or <c>null</c> when the write may go on.</summary>
    public static string? Of(AgentToolDescriptor tool, AgentToolResult preview, AgentExecutionLimits limits, bool askedByFlow)
    {
        ArgumentNullException.ThrowIfNull(tool);
        ArgumentNullException.ThrowIfNull(preview);
        ArgumentNullException.ThrowIfNull(limits);

        if (tool.Effect == AgentToolEffect.Read)
            return null;

        var amount = preview.Confirmation?.Amount;
        if (tool.Confirmation == AgentConfirmation.OverLimit && amount is > 0 && IsOver(amount.Value, preview.Confirmation!.Currency, limits))
            return AgentReasons.ToolAmountOverLimit;

        // What leaves CasaZen or cannot be taken back asks also when its tool forgot to say so.
        var always = tool.Confirmation == AgentConfirmation.Always || tool.Effect == AgentToolEffect.SensitiveWrite || preview.Outcome == AgentStepOutcome.NeedsConfirmation;
        var ownRequest = preview.Confirmation?.Code is { Length: > 0 } code ? code : AgentReasons.ToolNeedsConfirmation;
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
        return limits.MaxAmount is not { } most
               || !string.Equals(currency ?? limits.Currency, limits.Currency, StringComparison.OrdinalIgnoreCase)
               || amount > most;
    }
}
