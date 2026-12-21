namespace Casazen.Core.SiteProfile.Options;

public sealed class SearchConsoleOptions
{
    public const string Section = "Seo:SearchConsole";
    public string? Property { get; set; }
    public string? ClientEmail { get; set; }
    public string? PrivateKey { get; set; }
    public int DailyInspections { get; set; } = 100;

    public string? OAuthClientId { get; set; }
    public string? OAuthClientSecret { get; set; }
    public string? OAuthRefreshToken { get; set; }

    public bool UsesOAuth => OAuthClientId != null || OAuthClientSecret != null || OAuthRefreshToken != null;

    public bool Configured => !string.IsNullOrWhiteSpace(Property) && (UsesOAuth
        ? !string.IsNullOrWhiteSpace(OAuthClientId) && !string.IsNullOrWhiteSpace(OAuthClientSecret)
            && !string.IsNullOrWhiteSpace(OAuthRefreshToken)
        : !string.IsNullOrWhiteSpace(ClientEmail) && !string.IsNullOrWhiteSpace(PrivateKey));
}
