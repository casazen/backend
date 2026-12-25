namespace Casazen.Core.Agents.Models;

/// <summary>What the API and the service of the isolated browser say to each other. The source is compiled into both programs, so they cannot drift apart.</summary>
public static class PortalBrowserProtocol
{
    public const string SessionsPath = "/sessions";

    public const string HealthPath = "/health";

    public const int MinKeyLength = 32;
}

/// <param name="Hosts">The only sites the browser may show.</param>
/// <param name="ResourceHosts">Sites the pages may load files from; «*.example.org» covers the names below it.</param>
/// <param name="SecretHosts">The only sites a user name, a password or a code can be typed on.</param>
/// <param name="State">What an earlier session returned as its state: the person is still signed in.</param>
public sealed record PortalBrowserSession(
    IReadOnlyList<string> Hosts,
    IReadOnlyList<string> ResourceHosts,
    IReadOnlyList<string> SecretHosts,
    int MaxSeconds,
    int IdleSeconds,
    int? Width = null,
    int? Height = null,
    string? State = null);

public sealed record PortalBrowserSessionId(string Id);

public static class PortalLocatorKinds
{
    public const string Css = "css";
    public const string Label = "label";
    public const string Role = "role";
    public const string Text = "text";

    /// <summary>An element of the last outline.</summary>
    public const string Ref = "ref";

    /// <summary>The address shown contains this path.</summary>
    public const string Path = "path";

    public const string Host = "host";

    /// <summary>A message box the page opened: old sites say «wrong password» this way.</summary>
    public const string Dialog = "dialog";

    public static readonly IReadOnlySet<string> OfAnElement = new HashSet<string>(StringComparer.Ordinal) { Css, Label, Role, Ref, Text };

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal) { Css, Label, Role, Ref, Text, Path, Host, Dialog };
}

public sealed record PortalLocator(string By, string Value, string? Name = null);

public sealed record PortalExpectation(string Name, IReadOnlyList<PortalLocator> Any);

public static class PortalBrowserActions
{
    public const string Open = "open";
    public const string Wait = "wait";
    public const string Fill = "fill";
    public const string Click = "click";
    public const string Select = "select";
    public const string Check = "check";
    public const string Read = "read";
    public const string Table = "table";
    public const string Download = "download";
    public const string Outline = "outline";
    public const string State = "state";
    public const string Frame = "frame";
    public const string Pointer = "pointer";
    public const string Type = "type";
    public const string Key = "key";
    public const string Scroll = "scroll";
}

public static class PortalSecretKinds
{
    public const string User = "user";
    public const string Password = "password";
    public const string Code = "code";
}

public sealed record PortalBrowserAction(string Kind)
{
    public string? Url { get; init; }

    public IReadOnlyList<PortalLocator> Target { get; init; } = [];

    public string? Value { get; init; }

    /// <summary>One of <see cref="PortalSecretKinds"/>: the value is typed only on a site and in a field meant for it.</summary>
    public string? Secret { get; init; }

    public IReadOnlyList<PortalExpectation> Expect { get; init; } = [];

    public int TimeoutMs { get; init; } = 15_000;

    /// <summary>Says yes to the message box this action opens. Any other box is closed with a no.</summary>
    public bool AcceptDialog { get; init; }

    public int? MaxBytes { get; init; }

    public IReadOnlyList<string> FileTypes { get; init; } = [];

    /// <summary>Of a state: the only sites whose access is worth keeping. The one of an identity provider is not.</summary>
    public IReadOnlyList<string> Hosts { get; init; } = [];

    public double X { get; init; }

    public double Y { get; init; }

    // The generated text of a record would carry the value typed into the page.
    public override string ToString() => $"{nameof(PortalBrowserAction)} {Kind}";
}

public static class PortalBrowserErrors
{
    public const string NotFound = "not_found";
    public const string Ambiguous = "ambiguous";
    public const string Timeout = "timeout";
    public const string HostNotAllowed = "host_not_allowed";
    public const string SecretNotAllowed = "secret_not_allowed";
    public const string Captcha = "captcha";

    /// <summary>The site answered 401, 403 or 429, or said it does not serve automated browsers.</summary>
    public const string Refused = "refused";

    /// <summary>The site answered 5xx or did not answer.</summary>
    public const string SiteDown = "site_down";

    public const string DownloadRejected = "download_rejected";
    public const string InvalidAction = "invalid_action";
    public const string SessionGone = "session_gone";
    public const string Busy = "busy";
    public const string BrowserFailed = "browser_failed";
}

public sealed record PortalBrowserReply(bool Ok, string? Error = null)
{
    /// <summary>The name of the expectation that came true.</summary>
    public string? Matched { get; init; }

    /// <summary>The page asks to prove it is a person who uses it.</summary>
    public bool Captcha { get; init; }

    public string? Text { get; init; }

    public IReadOnlyList<IReadOnlyList<string>>? Rows { get; init; }

    public PortalFile? File { get; init; }

    public PortalOutline? Outline { get; init; }

    public string? State { get; init; }

    /// <summary>A picture of the page for the person who signs in: a password shows as dots, and nobody keeps it.</summary>
    public byte[]? Image { get; init; }

    public int Width { get; init; }

    public int Height { get; init; }

    /// <summary>Only the name of the site: a whole address can carry a token.</summary>
    public string? Host { get; init; }

    public override string ToString() => $"{nameof(PortalBrowserReply)} {(Ok ? "ok" : Error)}";
}

public sealed record PortalFile(string Name, string ContentType, byte[] Content);

public sealed record PortalOutline(string Title, string Text, IReadOnlyList<PortalOutlineItem> Items);

public sealed record PortalOutlineItem(string Ref, string Role, string Name, string? Type = null);
