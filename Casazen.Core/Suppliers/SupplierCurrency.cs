using Casazen.Core.Entities;
using Casazen.Core.Features;
using Casazen.Core.Services;

namespace Casazen.Core.Suppliers;

// A supplier's prices, requests and payments are in one currency and nothing is ever converted, so a supplier works only where the money is in that
// currency: a property in it, or a customer of its own showcase.
public static class SupplierCurrency
{
    public static string Of(SupplierProfile? supplier) => StayCurrency.Normalize(supplier?.Currency);

    public static bool Serves(string? supplierCurrency, string? propertyCurrency) =>
        StayCurrency.Normalize(supplierCurrency) == StayCurrency.Normalize(propertyCurrency);

    // With CrossCurrencySuppliers on, the host may send a property's work to a supplier of another currency: the request, its price and its payment
    // stay in the property's currency, and nothing is converted by CasaZen.
    public static bool Serves(string? supplierCurrency, string? propertyCurrency, IFeatureFlags? featureFlags) =>
        featureFlags?.IsEnabled(FeatureFlags.CrossCurrencySuppliers) == true || Serves(supplierCurrency, propertyCurrency);

    public const string InvalidCode = "supplier_currency_invalid";

    public const string InvalidMessageKey = "SupplierCurrencyInvalid";

    public const string LockedCode = "supplier_currency_locked";

    public const string LockedMessageKey = "SupplierCurrencyLocked";
}
