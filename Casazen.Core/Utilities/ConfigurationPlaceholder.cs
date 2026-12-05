namespace Casazen.Core.Utilities;

/// <summary>
/// True when a setting is empty or still one of the placeholders committed in <c>appsettings.json</c>, the <c>secrets/*.example.json</c> files
/// or the docs (<c>YOUR_…</c>, <c>your-domain</c>, <c>your-api</c>, <c>dev-xxxxxxxx</c>, <c>sk_live_...</c>, <c>[whsec_…]</c>). The match is that
/// example token: a live address whose name contains <c>your-</c>, or another real setting that happens to contain <c>...</c> or <c>xxxxxxxx</c>,
/// stays set.
/// </summary>
public static class ConfigurationPlaceholder
{
    private static readonly HashSet<string> ExampleLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        "your-domain",
        "your-tenant",
        "your-frontend",
        "your-api",
        "your-backend",
        "your-public-domain",
        "your-project-ref",
        "your-database-password",
        "dev-xxxxxxxx",
    };

    private static readonly HashSet<string> DottedKeyPrefixes = new(StringComparer.Ordinal)
    {
        "sk_live_",
        "sk_test_",
        "pk_live_",
        "pk_test_",
        "rk_live_",
        "rk_test_",
        "whsec_",
        "re_",
    };

    public static bool IsMissing(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return true;

        var trimmed = value.Trim();
        return trimmed.Contains("YOUR_", StringComparison.OrdinalIgnoreCase)
            || HasExampleToken(trimmed)
            || IsDottedKeyPlaceholder(trimmed)
            || trimmed.Contains('…')
            || trimmed.StartsWith('[');
    }

    private static bool HasExampleToken(string value)
    {
        foreach (var label in value.Split('.', '/', ':', '@', '?', '=', '&', '#'))
        {
            if (IsExampleLabel(label))
                return true;
        }

        return false;
    }

    private static bool IsExampleLabel(string label) =>
        ExampleLabels.Contains(label) || label.StartsWith("your-backend-", StringComparison.OrdinalIgnoreCase);

    // sk_live_... and the same shape on the other key prefixes: the dots stand in for the secret. A value that merely contains "..." is real.
    private static bool IsDottedKeyPlaceholder(string value)
    {
        const string dots = "...";
        if (!value.EndsWith(dots, StringComparison.Ordinal))
            return false;

        var prefix = value[..^dots.Length];
        return prefix.Length == 0 || DottedKeyPrefixes.Contains(prefix);
    }
}
