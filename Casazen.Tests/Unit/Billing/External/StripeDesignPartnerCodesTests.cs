using Casazen.Core.Billing.Services;
using Casazen.Infrastructure.Billing.External;
using Moq;
using Stripe;
using Xunit;

namespace Casazen.Tests.Unit.Billing.External;

public class StripeDesignPartnerCodesTests
{
    private static Mock<IStripeClient> Stripe(PromotionCode? promotion)
    {
        var client = new Mock<IStripeClient>();
        client.SetupGet(c => c.ApiBase).Returns("https://api.stripe.com");
        client.Setup(c => c.RequestAsync<StripeList<PromotionCode>>(HttpMethod.Get, "/v1/promotion_codes",
                It.Is<PromotionCodeListOptions>(o => o.Code == "TEST-PARTNER" && o.Active == true),
                It.IsAny<RequestOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StripeList<PromotionCode> { Data = promotion is null ? [] : [promotion] });
        return client;
    }

    private static PromotionCode Code(Coupon coupon) => new()
    {
        Id = "promo_test",
        Code = "TEST-PARTNER",
        Active = true,
        Promotion = new PromotionCodePromotion { Type = "coupon", Coupon = coupon },
    };

    private static Coupon Programme() => new()
    {
        Id = DesignPartner.Coupon,
        PercentOff = 30,
        Duration = "repeating",
        DurationInMonths = 36,
        Valid = true,
    };

    [Fact]
    public async Task FindAsync_CodeOfTheProgrammeCoupon_ReturnsTheAgreedTerms()
    {
        var found = await StripeDesignPartnerCodes.FindAsync(Stripe(Code(Programme())).Object, " test-partner ", CancellationToken.None);

        Assert.Equal(new Core.Billing.Models.DesignPartnerCode("TEST-PARTNER", "promo_test", 30m, 36), found);
    }

    [Fact]
    public async Task FindAsync_OtherCouponWithTheSameDiscount_IsNotAPartnerCode()
    {
        var other = Programme();
        other.Id = "black-friday-30";

        Assert.Null(await StripeDesignPartnerCodes.FindAsync(Stripe(Code(other)).Object, "TEST-PARTNER", CancellationToken.None));
    }

    [Fact]
    public async Task FindAsync_ExhaustedOrExpiredOrUnknownCode_IsRefused()
    {
        var used = Code(Programme());
        used.MaxRedemptions = 1;
        used.TimesRedeemed = 1;
        var expired = Code(Programme());
        expired.ExpiresAt = DateTime.UtcNow.AddMinutes(-1);

        Assert.Null(await StripeDesignPartnerCodes.FindAsync(Stripe(used).Object, "TEST-PARTNER", CancellationToken.None));
        Assert.Null(await StripeDesignPartnerCodes.FindAsync(Stripe(expired).Object, "TEST-PARTNER", CancellationToken.None));
        Assert.Null(await StripeDesignPartnerCodes.FindAsync(Stripe(null).Object, "TEST-PARTNER", CancellationToken.None));
        Assert.Null(await StripeDesignPartnerCodes.FindAsync(Stripe(null).Object, "no", CancellationToken.None));
    }
}
