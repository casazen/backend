using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace Casazen.BrowserHost;

/// <summary>
/// A second process of this program, between the service and one Chromium. The two are joined by a pipe: when the service closes it, or ends in any way, killed included,
/// the keeper ends the browser with all that was born from it and then deletes its folder.
/// </summary>
internal static class BrowserKeeper
{
    public const string Mode = "--keep-browser";

    private const int SetChildSubreaper = 36;

    private const int Failed = 70;

    public static ProcessStartInfo Command(string folder, TimeSpan limit, string executable, IEnumerable<string> arguments)
    {
        var start = new ProcessStartInfo(Path.ChangeExtension(typeof(BrowserKeeper).Assembly.Location, null)) { RedirectStandardInput = true, WorkingDirectory = "/" };
        start.ArgumentList.Add(Mode);
        start.ArgumentList.Add(folder);
        start.ArgumentList.Add(((int)limit.TotalSeconds).ToString(CultureInfo.InvariantCulture));
        start.ArgumentList.Add(executable);
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);

        // The environment of this service holds its key: neither the keeper nor the browser gets any of it.
        start.Environment.Clear();
        start.Environment["PATH"] = "/usr/local/bin:/usr/bin:/bin";
        start.Environment["LANG"] = "C.UTF-8";
        start.Environment["DOTNET_ROOT"] = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", ".."));
        start.Environment["DOTNET_EnableDiagnostics"] = "0";
        return start;
    }

    /// <summary>The keepers and the browsers of the sessions below <paramref name="workFolder"/>, or of one of them.</summary>
    public static Regex CommandsOf(string workFolder, string? session = null) =>
        new($"(?:--user-data-dir=|{Mode}[\\0 ]){Regex.Escape(Path.Combine(workFolder, "x")[..^1])}{session ?? "[0-9a-f]{8}"}(?![0-9a-f])", RegexOptions.CultureInvariant);

    public static async Task<int> RunAsync(string[] args)
    {
        if (args is not [var folder, var seconds, var executable, .. var arguments])
            return Failed;
        // What the browser leaves without a parent comes back to this process, whatever group or session it moved to.
        if (prctl(SetChildSubreaper, 1, 0, 0, 0) != 0)
            return Failed;

        // Away from the terminal and the group of the service: what ends them must not end this first.
        _ = setsid();
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var terminated = PosixSignalRegistration.Create(PosixSignal.SIGTERM, End);
        using var interrupted = PosixSignalRegistration.Create(PosixSignal.SIGINT, End);
        using var hungUp = PosixSignalRegistration.Create(PosixSignal.SIGHUP, End);
        try
        {
            using var browser = Start(folder, executable, arguments);
            await Task.WhenAny(
                Console.OpenStandardInput().CopyToAsync(Stream.Null),
                browser.WaitForExitAsync(),
                asked.Task,
                Task.Delay(TimeSpan.FromSeconds(int.Parse(seconds, CultureInfo.InvariantCulture))));
            return browser.HasExited ? browser.ExitCode : 0;
        }
        catch (Win32Exception error)
        {
            await Console.Error.WriteLineAsync($"Chromium cannot be started: {error.NativeErrorCode}");
            return Failed;
        }
        finally
        {
            await ProcessTree.EndDescendantsAsync(Environment.ProcessId);
            await ChromiumProcess.DeleteAsync(folder);
        }

        void End(PosixSignalContext signal)
        {
            signal.Cancel = true;
            asked.TrySetResult();
        }
    }

    private static Process Start(string folder, string executable, string[] arguments)
    {
        var start = new ProcessStartInfo(executable)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = folder,
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        start.Environment.Clear();
        start.Environment["PATH"] = "/usr/local/bin:/usr/bin:/bin";
        start.Environment["HOME"] = folder;
        start.Environment["TMPDIR"] = folder;
        start.Environment["LANG"] = "C.UTF-8";

        var browser = Process.Start(start) ?? throw new InvalidOperationException("Chromium did not start");
        browser.StandardInput.Close();
        // Its output names the addresses it opens: it is read so that the pipe never fills up, and thrown away.
        _ = browser.StandardOutput.BaseStream.CopyToAsync(Stream.Null);
        _ = browser.StandardError.BaseStream.CopyToAsync(Stream.Null);
        return browser;
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int prctl(int option, nuint argument2, nuint argument3, nuint argument4, nuint argument5);

    [DllImport("libc", SetLastError = true)]
    private static extern int setsid();
}
