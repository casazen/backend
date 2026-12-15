namespace Casazen.Core.Options;

public sealed class SocialPublishingOptions
{
    public const string SectionName = "Social:Ayrshare";

    public string BaseUrl { get; set; } = "https://api.ayrshare.com/";

    // Platform secret (Social__Ayrshare__ApiKey on Railway, never in a committed file); without it publishing is not offered.
    public string ApiKey { get; set; } = string.Empty;

    public string LinkDomain { get; set; } = string.Empty;

    public string LinkRedirectUrl { get; set; } = string.Empty;

    public bool IsConfigured => !string.IsNullOrWhiteSpace(ApiKey);
}
