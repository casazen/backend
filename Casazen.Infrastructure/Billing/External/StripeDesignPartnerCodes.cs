using Casazen.Core.Billing.Contracts;
using Casazen.Core.Billing.Models;
using Casazen.Core.Billing.Services;
using Microsoft.Extensions.Configuration;
using Stripe;

namespace Casazen.Infrastructure.Billing.External;

public sealed class StripeDesignPartnerCodes(IConfiguration configuration) : IDesignPartnerCodes
{
    public Task<DesignPartnerCode?> FindAsync(string code, CancellationToken ct) =>
        string.IsNullOrWhiteSpace(configuration["Stripe:SecretKey"])
            ? Task.FromResult<DesignPartnerCode?>(null)
            : FindAsync(new StripeClient(configuration["Stripe:SecretKey"]), code, ct);

    // Only a code of the program grants the agreed terms: any other Stripe promotion code is not a partner code.
    internal static async Task<DesignPartnerCode?> FindAsync(IStripeClient client, string code, CancellationToken ct)
    {
        if (DesignPartner.Normalize(code) is not { } normalized) return null;
        var codes = await new PromotionCodeService(client).ListAsync(new PromotionCodeListOptions
        {
            Code = normalized,
            Active = true,
            Limit = 1,
            Expand = ["data.promotion.coupon"],
        }, cancellationToken: ct);
        var promotion = codes.Data.FirstOrDefault();
        var coupon = promotion?.Promotion?.Coupon;
        var now = DateTime.UtcNow;
        if (promotion is null || coupon is null || !Program(promotion.Metadata, coupon.Metadata) ||
            promotion.ExpiresAt <= now || promotion.MaxRedemptions <= promotion.TimesRedeemed ||
            coupon is not { Valid: true, PercentOff: DesignPartner.PercentOff, Duration: "repeating", DurationInMonths: DesignPartner.DurationMonths, AmountOff: null })
            return null;
        return new DesignPartnerCode(normalized, promotion.Id, DesignPartner.PercentOff, DesignPartner.DurationMonths);
    }

    private static bool Program(Dictionary<string, string>? promotion, Dictionary<string, string>? coupon) =>
        coupon?.GetValueOrDefault(DesignPartner.ProgramKey) == DesignPartner.Program &&
        promotion?.GetValueOrDefault(DesignPartner.ProgramKey) is null or DesignPartner.Program;
}
