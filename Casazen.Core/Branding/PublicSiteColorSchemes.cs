namespace Casazen.Core.Branding;

/// <summary>
/// Colour schemes of the public booking site (<c>Org.PublicColorScheme</c>): light or dark, chosen apart from the theme. A <c>null</c>
/// stored value means <see cref="Light"/>, the look every site had before the choice existed. Keep in sync with the public site tokens of
/// the web app.
/// </summary>
public static class PublicSiteColorSchemes
{
    public const string Light = "light";
    public const string Dark = "dark";

    public const string Default = Light;

    public static IReadOnlyList<string> All { get; } = [Light, Dark];

    public static bool IsSupported(string? scheme) => scheme is not null && All.Contains(scheme, StringComparer.Ordinal);

    public static string Resolve(string? storedScheme)
    {
        var normalized = storedScheme?.Trim().ToLowerInvariant();
        return IsSupported(normalized) ? normalized! : Default;
    }
}
