namespace Casazen.Core.Utilities;

/// <summary>
/// True when a setting is empty or still one of the placeholders committed in <c>appsettings.json</c>, the <c>secrets/*.example.json</c> files
/// or the docs (<c>YOUR_…</c>, <c>your-domain…</c>, <c>dev-xxxxxxxx…</c>, <c>sk_live_...</c>, <c>[whsec_…]</c>): a copied example file must
/// behave as if the value were not set, not as a real key that every call then fails with.
/// </summary>
public static class ConfigurationPlaceholder
{
    public static bool IsMissing(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return true;

        var trimmed = value.Trim();
        return trimmed.Contains("YOUR_", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("your-", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("xxxxxxxx", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("...", StringComparison.Ordinal)
            || trimmed.Contains('…')
            || trimmed.StartsWith('[');
    }
}
