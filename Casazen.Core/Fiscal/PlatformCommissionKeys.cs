using System.Globalization;

namespace Casazen.Core.Fiscal;

public static class PlatformCommissionKeys
{
    private const string GuaranteeSuffix = "/guarantee";

    public static string For(DateOnly month, Guid orgId, string currency, bool guarantee) =>
        $"{month.ToString("yyyy-MM", CultureInfo.InvariantCulture)}/{orgId:N}/{currency.ToUpperInvariant()}{(guarantee ? GuaranteeSuffix : "")}";

    public static bool IsGuarantee(string? key) => key?.EndsWith(GuaranteeSuffix, StringComparison.Ordinal) == true;

    public static string Month(string? key) => key is { Length: >= 7 } ? key[..7] : "";

    // The description of the line of the e-invoice: FatturaPA documents are in Italian.
    public static string InvoiceLine(string? key) =>
        $"{(IsGuarantee(key) ? "Garanzia CasaZen" : "Commissioni CasaZen")} {Month(key)}".TrimEnd();
}
