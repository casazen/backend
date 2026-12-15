namespace Casazen.Web.Infrastructure;

/// <summary>
/// Whether a request for a promotional link has no person behind it: link previews of social networks and chats, mail scanners that open
/// every link of an e-mail, search and AI crawlers, scripts and browser prefetch. The user agent is read up to
/// <see cref="MaxReadLength"/> characters and never logged or stored.
/// </summary>
/// <remarks>
/// The tokens are the bots', not the brands': the in-app browsers of the networks the links are posted on carry the brand
/// (<c>[LinkedInApp]</c>, <c>Telegram-Android</c>, <c>FBAN/FBIOS</c>) and are people, and a bare <c>bot</c> matches phone models such as CUBOT.
/// </remarks>
public static class AutomatedVisit
{
    public const int MaxReadLength = 1024;

    private static readonly string[] AutomatedTokens =
    [
        "Googlebot", "Google-InspectionTool", "GoogleOther", "Storebot-Google", "AdsBot-Google", "Mediapartners-Google", "bingbot", "BingPreview",
        "msnbot", "Slurp", "DuckDuckBot", "DuckAssistBot", "Baiduspider", "YandexBot", "Sogou", "Exabot", "Applebot", "PetalBot", "Bytespider",
        "Amazonbot", "facebookexternalhit", "Facebot", "meta-externalagent", "meta-externalfetcher", "Twitterbot", "LinkedInBot", "Slackbot",
        "Slack-ImgProxy", "TelegramBot", "Discordbot", "SkypeUriPreview", "Pinterestbot", "redditbot", "Embedly", "Iframely", "vkShare",
        "GPTBot", "OAI-SearchBot", "ChatGPT-User", "ClaudeBot", "Claude-User", "Claude-SearchBot", "Claude-Web", "anthropic-ai", "PerplexityBot",
        "Perplexity-User", "MistralAI-User", "CCBot", "cohere-ai", "YouBot", "SemrushBot", "AhrefsBot", "MJ12bot", "DotBot", "Screaming Frog",
        "crawler", "spider", "HeadlessChrome", "python-requests", "python-urllib", "aiohttp", "curl/", "Wget/", "Go-http-client", "okhttp",
        "Java/", "Apache-HttpClient", "libwww-perl", "node-fetch", "axios/", "undici", "Barracuda", "Mimecast", "Proofpoint",
        "Microsoft Office", "ms-office",
    ];

    public static bool IsAutomated(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        return IsAutomatedUserAgent(request.Headers.UserAgent.ToString())
            || HeaderContains(request, "Sec-Purpose", "prefetch")
            || HeaderContains(request, "Purpose", "prefetch")
            || HeaderContains(request, "X-Purpose", "preview")
            || HeaderContains(request, "X-Moz", "prefetch");
    }

    public static bool IsAutomatedUserAgent(string? userAgent)
    {
        if (string.IsNullOrWhiteSpace(userAgent))
            return true;

        var header = userAgent.Length > MaxReadLength ? userAgent[..MaxReadLength] : userAgent;
        return header.TrimStart().StartsWith("WhatsApp/", StringComparison.OrdinalIgnoreCase)
            || AutomatedTokens.Any(token => header.Contains(token, StringComparison.OrdinalIgnoreCase));
    }

    private static bool HeaderContains(HttpRequest request, string name, string value) =>
        request.Headers.TryGetValue(name, out var values)
        && values.Any(v => v is not null && v.Contains(value, StringComparison.OrdinalIgnoreCase));
}
