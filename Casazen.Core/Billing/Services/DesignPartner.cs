using System.Text.RegularExpressions;
using Casazen.Core.Services;

namespace Casazen.Core.Billing.Services;

// Terms of the Design Partner agreement (docs/partnership-design-partner.md, art. 4): every price of the Base offer and of the two
// partner packages at 30% off, fixed for 36 months. The packages bring the AI module to 10M tokens and SDI to 300 documents per VAT.
public static partial class DesignPartner
{
    // Fixed id: the move to the current price list and the signup codes share the same Stripe coupon.
    public const string Coupon = "casazen-design-partner-30";
    public const string CodeKey = "designPartnerCode";
    public const decimal PercentOff = 30m;
    public const int DurationMonths = 36;
    public const string AiPackage = "ai-partner";
    public const string SdiPackage = "sdi-partner";
    public const long AiPackageTokens = 8_000_000;
    public const int SdiPackageDocuments = 250;
    public const string InvalidCode = "design_partner_code_invalid";

    public static string? Normalize(string? code)
    {
        var normalized = code?.Trim().ToUpperInvariant();
        return normalized is not null && Format().IsMatch(normalized) ? normalized : null;
    }

    public static string? PackageOf(string module) => module switch
    {
        CommercialAddon.Ai => AiPackage,
        CommercialAddon.Sdi => SdiPackage,
        _ => null
    };

    public static decimal Discounted(decimal amount) => Math.Round(amount * (100m - PercentOff) / 100m, 2, MidpointRounding.AwayFromZero);

    [GeneratedRegex("^[A-Z0-9][A-Z0-9-]{3,31}$")]
    private static partial Regex Format();
}
