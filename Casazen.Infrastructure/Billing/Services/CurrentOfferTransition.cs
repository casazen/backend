using Casazen.Core.Billing.Services;
using Casazen.Core.Entities;
using Casazen.Core.Services;
using Casazen.Infrastructure.Services;
using PlanTier = Casazen.Core.Entities.Enums.PlanTier;

namespace Casazen.Infrastructure.Billing.Services;

// Listino 3.8 includes in Base what the earlier offers sold as add-ons. A workspace keeps the AI and SDI modules it already
// has, paid or included in its plan, so the move never takes a function away; everything else becomes part of Base.
public static class CurrentOfferTransition
{
    public const string DesignPartnerCoupon = DesignPartner.Coupon;
    public const decimal DesignPartnerPercentOff = DesignPartner.PercentOff;
    public const int DesignPartnerMonths = DesignPartner.DurationMonths;

    public static CommercialSignup Signup(Org org, int billedProperties, bool keepsAi, bool keepsSdi)
    {
        var saved = CommercialSignup.Read(org.CommercialSignupJson);
        var agency = org.PlanTier == PlanTier.Agency;
        var profile = agency ? "agency" : saved?.Profile == "long-rent" ? "long-rent" : "owner";
        var rentalArea = profile == "long-rent" ? "LongTerm" : saved?.RentalArea;
        string[] addons = [.. new[] { (keepsAi, CommercialAddon.Ai), (keepsSdi, CommercialAddon.Sdi) }.Where(a => a.Item1).Select(a => a.Item2)];
        return new CommercialSignup
        {
            Catalog = CommercialCatalogs.Base31,
            Profile = profile,
            PlanTier = (agency ? PlanTier.Agency : PlanTier.Starter).ToString(),
            Rooms = Math.Clamp(billedProperties, 1, 10000),
            AgencyName = agency ? AgencyName(org) : null,
            Addons = addons,
            VatCount = keepsSdi ? Math.Max(1, org.CommercialVatAllowance) : 0,
            RentalArea = rentalArea,
        };
    }

    public static bool KeepsModule(Org org, string module, IReadOnlyCollection<string> paid)
    {
        string[] held = [.. paid, .. CommercialAddon.For(org.CommercialCatalog)
            .Where(addon => CommercialPricing.IsIncluded(org.PlanTier, addon.Code, org.CommercialCatalog)).Select(addon => addon.Code)];
        return CommercialAddon.Grants(held, module, org.CommercialCatalog);
    }

    public static bool IsDesignPartner(Org org, Microsoft.Extensions.Configuration.IConfiguration config) =>
        config.GetSection("Billing:Base31:DesignPartner:OrgIds").GetChildren()
            .Any(entry => Guid.TryParse(entry.Value, out var id) && id == org.Id);

    public static bool IsDesignPartnerCoupon(Stripe.Coupon coupon) => coupon is
    {
        Id: DesignPartnerCoupon, Valid: true, PercentOff: DesignPartnerPercentOff, AmountOff: null,
        Duration: "repeating", DurationInMonths: DesignPartnerMonths
    };

    private static string AgencyName(Org org)
    {
        var name = string.IsNullOrWhiteSpace(org.Name) || org.Name == Org.PlaceholderName ? org.DisplayName : org.Name;
        name = string.IsNullOrWhiteSpace(name) ? Org.PlaceholderName : name.Trim();
        return name.Length > 200 ? name[..200] : name;
    }
}
