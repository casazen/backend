namespace Casazen.Core.SiteProfile.Options;

public sealed class SearchConsoleOptions
{
    public const string Section = "Seo:SearchConsole";
    public string? Property { get; set; }
    public string? ClientEmail { get; set; }
    public string? PrivateKey { get; set; }
    public int DailyInspections { get; set; } = 100;

    public bool Configured => !string.IsNullOrWhiteSpace(Property)
        && !string.IsNullOrWhiteSpace(ClientEmail) && !string.IsNullOrWhiteSpace(PrivateKey);
}
