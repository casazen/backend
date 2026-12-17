using Casazen.Core.Entities;
using Casazen.Core.Services;

namespace Casazen.Core.Suppliers;

// Catalogue prices remain denominated in the primary currency. No conversions.
public static class SupplierCurrency
{
    public static string Of(SupplierProfile? supplier) => StayCurrency.Normalize(supplier?.Currency);

    public static bool Serves(string? supplierCurrency, string? propertyCurrency) =>
        StayCurrency.Normalize(supplierCurrency) == StayCurrency.Normalize(propertyCurrency);

    public static bool ServesCleaning(SupplierProfile supplier, string? currency) =>
        Serves(supplier.Currency, currency) || (supplier.AcceptsEurAndChfCleaning && StayCurrency.IsSupported(currency));

    public const string InvalidCode = "supplier_currency_invalid";

    public const string InvalidMessageKey = "SupplierCurrencyInvalid";

    public const string LockedCode = "supplier_currency_locked";

    public const string LockedMessageKey = "SupplierCurrencyLocked";
}
