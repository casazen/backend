using System.Security.Claims;
using Casazen.Core.Entities;
using Casazen.Core.Services;

namespace Casazen.Web.Infrastructure;

internal static class PreviousOffer
{
    public static bool Allowed(ClaimsPrincipal user, IConfiguration config, Org? org)
    {
        if (config.GetValue<bool>($"Features:{Core.Features.FeatureFlags.CurrentOfferOnly}")) return false;
        if (org is { OrgType: Core.Entities.Enums.OrgType.Host })
        {
            if (org.CommercialCatalog == CommercialCatalogs.Base31) return false;
            if (org.CommercialPaymentConfirmed || !string.IsNullOrWhiteSpace(org.SubscriptionId)) return true;
        }

        // Invite eligibility comes from the signed identity or from the server's list of individual subjects.
        var sub = user.FindFirstValue("sub") ?? user.FindFirstValue(ClaimTypes.NameIdentifier);
        return !string.IsNullOrWhiteSpace(sub) &&
            (user.HasClaim(c => c.Type == "https://casazen.app/previous_offer" &&
                               string.Equals(c.Value, "true", StringComparison.OrdinalIgnoreCase)) ||
             config.GetSection("Billing:PreviousOfferSubjects").GetChildren().Any(entry => entry.Value == sub));
    }
}
