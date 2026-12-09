namespace Casazen.Core.Exceptions;

public class AiBudgetExceededException : DomainRuleException
{
    public const string ErrorCode = "ai_budget_exhausted";

    public const string ErrorMessageKey = "AiBudgetExhaustedDetail";

    public AiBudgetExceededException() : base(ErrorCode, ErrorMessageKey) { }

    protected AiBudgetExceededException(string code, string messageKey) : base(code, messageKey) { }
}

/// <summary>
/// The org has used its AI credit of the month and its top-ups (DEC-GEN-90). It is an <see cref="AiBudgetExceededException"/>, so the AI helpers that fall back
/// without AI on an exhausted budget do the same here.
/// </summary>
public sealed class AiCreditExhaustedException() : AiBudgetExceededException(CreditErrorCode, CreditMessageKey)
{
    public const string CreditErrorCode = "ai_credit_exhausted";

    public const string CreditMessageKey = "AiCreditExhaustedDetail";
}
