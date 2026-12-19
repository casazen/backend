using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Services;

namespace Casazen.Infrastructure.Services;

// Listino 3.8 sells the AI module with a monthly token credit and 3 € top-ups. Base 3.1 workspaces and those that signed up
// through the commercial offer count tokens already. Workspaces of the add-on offers (catalogs 2 and 3) that pay for the
// AI module join with PreviousOfferAiCredit, at the listino price: before the flag their AI use was not counted.
public static class AiCreditOffer
{
    public static bool Counts(Org org, IFeatureFlags flags) =>
        org.CommercialCatalog >= CommercialCatalogs.Base31 || org.CommercialSignupJson is not null || PreviousOffer(org, flags);

    public static bool ListPrice(Org org, IFeatureFlags flags) =>
        org.CommercialCatalog >= CommercialCatalogs.Base31 || PreviousOffer(org, flags);

    public static bool PreviousOffer(Org org, IFeatureFlags flags) =>
        flags.IsEnabled(FeatureFlags.PreviousOfferAiCredit) && org.OrgType == OrgType.Host && org.CommercialSignupJson is null &&
        org.CommercialCatalog is CommercialCatalogs.Addons2026 or CommercialCatalogs.NativeIdentification &&
        CommercialAddon.Grants(CommercialEntitlements.ReadPaidModules(org.CommercialPaidAddonsJson), CommercialAddon.Ai, org.CommercialCatalog);
}
