using System.Globalization;

namespace Casazen.Core.Agents;

public static class AgentAmounts
{
    private static readonly CultureInfo Italian = CultureInfo.GetCultureInfo("it-IT");

    /// <summary>«70 €», «69,50 €», «70 CHF»: the same in both languages, as in the rest of the app.</summary>
    public static string Format(decimal amount, string currency)
    {
        ArgumentNullException.ThrowIfNull(currency);
        var number = amount.ToString(amount == decimal.Truncate(amount) ? "#,0" : "#,0.00", Italian);
        return $"{number} {(string.Equals(currency, "EUR", StringComparison.OrdinalIgnoreCase) ? "€" : currency.ToUpperInvariant())}";
    }
}
