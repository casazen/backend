using Casazen.Core.Utilities;

namespace Casazen.Core.Options;

public sealed class SocialOptions
{
    public const string SectionName = "Social";
    public const string Meta = "meta";
    public const string Ayrshare = "ayrshare";

    // The provider of the connections made from now on; a connection made before keeps the provider stored on its row.
    public string Provider { get; set; } = Meta;
}

// Nothing here is validated at startup: a missing or invalid value only turns social publishing off and the health check «social» degraded.
public sealed class MetaSocialOptions
{
    public const string SectionName = "Social:Meta";

    // The web-app page Meta sends the host back to. Strict mode compares the redirect URI exactly, so RedirectUri must end with this path.
    public const string CallbackPath = "/app/short-rent/crm/social/meta-callback";

    public const string DefaultScopes =
        "pages_show_list,pages_read_engagement,pages_manage_posts,instagram_basic,instagram_content_publish";

    public string AppId { get; set; } = string.Empty;

    // Platform secret (Social__Meta__AppSecret on Railway, never in a committed file).
    public string AppSecret { get; set; } = string.Empty;

    // The Facebook Login for Business configuration; the scopes are used only when it is empty.
    public string ConfigId { get; set; } = string.Empty;

    public string Scopes { get; set; } = DefaultScopes;

    public string ApiVersion { get; set; } = "v27.0";

    public string RedirectUri { get; set; } = string.Empty;

    public bool IsConfigured => Problems().Count == 0;

    // Names the variables, never their values.
    public IReadOnlyList<string> Problems()
    {
        var problems = new List<string>();
        if (ConfigurationPlaceholder.IsMissing(AppId) || !AppId.Trim().All(char.IsAsciiDigit))
            problems.Add("Social__Meta__AppId");
        if (ConfigurationPlaceholder.IsMissing(AppSecret))
            problems.Add("Social__Meta__AppSecret");
        if (ConfigurationPlaceholder.IsMissing(ConfigId) && ConfigurationPlaceholder.IsMissing(Scopes))
            problems.Add("Social__Meta__ConfigId");
        if (!IsApiVersion(ApiVersion))
            problems.Add("Social__Meta__ApiVersion");
        if (!IsRedirectUri(RedirectUri))
            problems.Add("Social__Meta__RedirectUri");
        return problems;
    }

    public static bool IsApiVersion(string? value) =>
        value is { Length: >= 4 and <= 12 } && value[0] == 'v' && value[1..].Split('.') is [var major, var minor] &&
        major.Length > 0 && minor.Length > 0 && major.All(char.IsAsciiDigit) && minor.All(char.IsAsciiDigit);

    public static bool IsRedirectUri(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && uri.Query.Length == 0 &&
        uri.Fragment.Length == 0 && string.IsNullOrEmpty(uri.UserInfo) && value!.EndsWith(CallbackPath, StringComparison.Ordinal) &&
        uri.AbsolutePath == CallbackPath;
}
