namespace Casazen.Core.Services;

/// <summary>The AI credit of an org for one calendar month (UTC).</summary>
public sealed record AiCreditStatus(DateOnly Period, long IncludedTokens, long TopUpTokens, long UsedTokens)
{
    public long RemainingTokens => Math.Max(0, IncludedTokens + TopUpTokens - UsedTokens);
}

/// <summary>
/// Monthly token credit of the AI add-on (DEC-GEN-90): one row per org and month, created on first use with the credit of the month. What is left at the end of
/// the month is not carried over; the top-ups bought in a month add to that month.
/// </summary>
public interface IOrgAiCredit
{
    DateOnly CurrentPeriod();

    Task<AiCreditStatus> GetAsync(Guid orgId, CancellationToken cancellationToken = default);

    /// <summary>Takes <paramref name="tokens"/> from the credit of the month, only when they fit in what is left.</summary>
    Task<bool> TryReserveAsync(Guid orgId, DateOnly period, long tokens, CancellationToken cancellationToken = default);

    Task SettleAsync(Guid orgId, DateOnly period, long delta, CancellationToken cancellationToken = default);

    /// <summary>Adds a paid top-up to the credit of the month, once per Stripe Checkout session. False when the session was already counted.</summary>
    Task<bool> AddTopUpAsync(Guid orgId, string checkoutSessionId, long tokens, CancellationToken cancellationToken = default);
}
