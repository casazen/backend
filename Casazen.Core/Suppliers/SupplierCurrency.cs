using Casazen.Core.Entities;
using Casazen.Core.Features;
using Casazen.Core.Services;

namespace Casazen.Core.Suppliers;

// Catalogue prices remain denominated in the primary currency. No conversions.
public static class SupplierCurrency
{
    public static string Of(SupplierProfile? supplier) => StayCurrency.Normalize(supplier?.Currency);

    public static bool Serves(string? supplierCurrency, string? propertyCurrency) =>
        StayCurrency.Normalize(supplierCurrency) == StayCurrency.Normalize(propertyCurrency);

    // With CrossCurrencySuppliers on, the host may send a property's work to a supplier of another currency: the request, its price and its payment
    // stay in the property's currency, and nothing is converted by CasaZen.
    public static bool Serves(string? supplierCurrency, string? propertyCurrency, IFeatureFlags? featureFlags) =>
        featureFlags?.IsEnabled(FeatureFlags.CrossCurrencySuppliers) == true || Serves(supplierCurrency, propertyCurrency);

    public static bool ServesCleaning(SupplierProfile supplier, string? currency, IFeatureFlags? featureFlags) =>
        Serves(supplier.Currency, currency, featureFlags) || (supplier.AcceptsEurAndChfCleaning && StayCurrency.IsSupported(currency));

    public const string InvalidCode = "supplier_currency_invalid";

    public const string InvalidMessageKey = "SupplierCurrencyInvalid";

    public const string LockedCode = "supplier_currency_locked";

    public const string LockedMessageKey = "SupplierCurrencyLocked";
}
