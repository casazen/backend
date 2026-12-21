namespace Casazen.Core.Services;

public sealed record ReportCurrencyChoice(string Currency, IReadOnlyList<string> Currencies);

// The amounts of a stay are in the currency of its property (StayCurrency) and amounts of two currencies are never added up nor
// converted, so a money figure covers only the properties of one currency: the one asked for when the scope has it, otherwise the one
// most properties of the scope are in, EUR on a tie.
public static class ReportCurrencyRules
{
    public static ReportCurrencyChoice Choose(IEnumerable<string?> propertyCurrencies, string? requested)
    {
        ArgumentNullException.ThrowIfNull(propertyCurrencies);

        var counts = propertyCurrencies
            .Select(StayCurrency.Normalize)
            .GroupBy(currency => currency, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        var currencies = counts.Keys.Order(StringComparer.Ordinal).ToList();

        if (!string.IsNullOrWhiteSpace(requested) && counts.ContainsKey(StayCurrency.Normalize(requested)))
            return new ReportCurrencyChoice(StayCurrency.Normalize(requested), currencies);

        var most = counts
            .OrderByDescending(count => count.Value)
            .ThenBy(count => count.Key == StayCurrency.Default ? 0 : 1)
            .ThenBy(count => count.Key, StringComparer.Ordinal)
            .Select(count => count.Key)
            .FirstOrDefault() ?? StayCurrency.Default;
        return new ReportCurrencyChoice(most, currencies);
    }

    public static bool TryParse(string? value, out string? currency)
    {
        currency = null;
        if (string.IsNullOrWhiteSpace(value))
            return true;

        if (!StayCurrency.IsSupported(value))
            return false;

        currency = StayCurrency.Normalize(value);
        return true;
    }

    public static string Symbol(string currency) =>
        StayCurrency.Normalize(currency) == StayCurrency.Euro ? "€" : StayCurrency.Normalize(currency);
}
