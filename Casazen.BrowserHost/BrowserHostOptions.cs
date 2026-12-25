using Casazen.Core.Agents.Models;

namespace Casazen.BrowserHost;

public sealed class BrowserHostOptions
{
    public const string Section = "Browser";

    /// <summary>The secret the API presents. Without it the service does not start.</summary>
    public string Key { get; set; } = string.Empty;

    public string Executable { get; set; } = "/usr/bin/chromium";

    /// <summary>The sandbox of Chromium. Where the machine does not allow it Chromium does not start, and only the operator can decide to go without.</summary>
    public bool Sandbox { get; set; } = true;

    /// <summary>A short path: Chromium opens a socket below it, and the system allows about 100 characters.</summary>
    public string WorkFolder { get; set; } = Path.Combine(Path.GetTempPath(), "casazen-browser");

    public int MaxSessions { get; set; } = 2;

    public int MaxSessionSeconds { get; set; } = 900;

    public int MaxIdleSeconds { get; set; } = 300;

    public int MaxDownloadBytes { get; set; } = 10 * 1024 * 1024;

    /// <summary>Names that answer on this machine, for the made-up site of the tests: «portale.test» → «127.0.0.1:5010». Refused in production.</summary>
    public Dictionary<string, string> LocalHosts { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public string? Problem(bool production)
    {
        if (!OperatingSystem.IsLinux())
            return "only Linux gives what it takes to close a browser with all its processes";
        if (Key.Length < PortalBrowserProtocol.MinKeyLength)
            return $"Browser:Key needs at least {PortalBrowserProtocol.MinKeyLength} characters";
        if (production && LocalHosts.Count > 0)
            return "Browser:LocalHosts is only for development and tests";
        return MaxSessions < 1 || MaxSessionSeconds < 30 || MaxIdleSeconds < 10 || MaxDownloadBytes < 1024
            ? "Browser: a limit is too low"
            : null;
    }
}
