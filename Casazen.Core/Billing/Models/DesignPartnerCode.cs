namespace Casazen.Core.Billing.Models;

public sealed record DesignPartnerCode(string Code, string PromotionCodeId, decimal PercentOff, int DurationMonths);
