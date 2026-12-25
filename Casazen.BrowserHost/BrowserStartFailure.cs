using System.Globalization;
using System.Runtime.InteropServices;

namespace Casazen.BrowserHost;

/// <summary>Why Chromium did not start. The keeper says it with its exit code: what Chromium writes can hold addresses and stays inside the keeper.</summary>
internal enum BrowserStartFailure
{
    Unknown = 70,
    Missing = 71,
    NotAllowed = 72,
    NoSandbox = 73,
    SandboxAsRoot = 74,
    MissingLibrary = 75,
}

internal sealed class BrowserStartException(string reason) : Exception(reason);

internal static class BrowserStartFailures
{
    private const int NoSuchFile = 2;

    private const int PermissionDenied = 13;

    // As Chromium and the loader of Linux write them.
    private static readonly (string Words, BrowserStartFailure Failure)[] Signs =
    [
        ("Running as root without --no-sandbox", BrowserStartFailure.SandboxAsRoot),
        ("No usable sandbox", BrowserStartFailure.NoSandbox),
        ("SUID sandbox helper", BrowserStartFailure.NoSandbox),
        ("setuid sandbox", BrowserStartFailure.NoSandbox),
        ("Failed to move to new namespace", BrowserStartFailure.NoSandbox),
        ("error while loading shared libraries", BrowserStartFailure.MissingLibrary),
    ];

    public static BrowserStartFailure? In(string output)
    {
        foreach (var (words, failure) in Signs)
        {
            if (output.Contains(words, StringComparison.Ordinal))
                return failure;
        }

        return null;
    }

    public static BrowserStartFailure Of(int systemError) => systemError switch
    {
        NoSuchFile => BrowserStartFailure.Missing,
        PermissionDenied => BrowserStartFailure.NotAllowed,
        _ => BrowserStartFailure.Unknown,
    };

    /// <summary>For the log of the service: words of this program only.</summary>
    public static string Say(int exitCode) => (BrowserStartFailure)exitCode switch
    {
        BrowserStartFailure.Unknown => "the keeper could not run Chromium",
        BrowserStartFailure.Missing => "there is no program at Browser:Executable",
        BrowserStartFailure.NotAllowed => "the system does not allow the program at Browser:Executable to run",
        BrowserStartFailure.NoSandbox =>
            "this machine does not let Chromium make its sandbox. It takes user namespaces open to every user, or chrome-sandbox owned by root with mode 4755 "
            + "in a container with the SYS_ADMIN capability and without «no new privileges». No site is opened until then",
        BrowserStartFailure.SandboxAsRoot => "Chromium gives no sandbox to root: this service needs a user of its own",
        BrowserStartFailure.MissingLibrary => "a system library Chromium needs is not installed",
        _ => string.Create(CultureInfo.InvariantCulture, $"Chromium ended at once with code {exitCode}"),
    };

    public static string SayKeeper(int systemError) =>
        string.Create(CultureInfo.InvariantCulture, $"the keeper of Chromium cannot run: {Marshal.GetPInvokeErrorMessage(systemError)} ({systemError})");
}
