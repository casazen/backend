using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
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

    private const int Failed = (int)BrowserStartFailure.Unknown;

    // Enough for what Chromium says before it gives up.
    private const int OutputBytes = 64 * 1024;

    private static readonly TimeSpan LastWords = TimeSpan.FromSeconds(1);

    private static readonly string RuntimeFolder = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", ".."));

    /// <summary>This program, to be started once more apart from the one that asks.</summary>
    public static ProcessStartInfo Program()
    {
        var library = typeof(BrowserKeeper).Assembly.Location;
        if (Path.GetFileName(Environment.ProcessPath) == Path.GetFileNameWithoutExtension(library))
            return new ProcessStartInfo(Environment.ProcessPath!);

        // Inside another program the file that runs by itself is only a copy next to the library, and a copy can lose the permission to run: the artifacts of the CI do.
        var start = new ProcessStartInfo(Path.Combine(RuntimeFolder, "dotnet"));
        start.ArgumentList.Add(library);
        return start;
    }

    public static ProcessStartInfo Command(string folder, TimeSpan limit, string executable, IEnumerable<string> arguments)
    {
        var start = Program();
        start.RedirectStandardInput = true;
        start.WorkingDirectory = "/";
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
        start.Environment["DOTNET_ROOT"] = RuntimeFolder;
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
            var said = BeginningOfAsync(browser.StandardError.BaseStream);
            await Task.WhenAny(
                Console.OpenStandardInput().CopyToAsync(Stream.Null),
                browser.WaitForExitAsync(),
                asked.Task,
                Task.Delay(TimeSpan.FromSeconds(int.Parse(seconds, CultureInfo.InvariantCulture))));
            if (!browser.HasExited)
                return 0;

            // The last words can still be on their way through the script that starts it, and a child can keep the output open for ever.
            await Task.WhenAny(said, Task.Delay(LastWords));
            await ProcessTree.EndDescendantsAsync(Environment.ProcessId);
            return (int?)BrowserStartFailures.In(await said) ?? browser.ExitCode;
        }
        catch (Win32Exception error)
        {
            return (int)BrowserStartFailures.Of(error.NativeErrorCode);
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
        _ = browser.StandardOutput.BaseStream.CopyToAsync(Stream.Null);
        return browser;
    }

    /// <summary>The output names the addresses that are opened: only its beginning is looked at, here, and the rest is read so that the pipe never fills up.</summary>
    private static async Task<string> BeginningOfAsync(Stream output)
    {
        var beginning = new byte[OutputBytes];
        var length = await output.ReadAtLeastAsync(beginning, beginning.Length, throwOnEndOfStream: false);
        await output.CopyToAsync(Stream.Null);
        return Encoding.UTF8.GetString(beginning, 0, length);
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int prctl(int option, nuint argument2, nuint argument3, nuint argument4, nuint argument5);

    [DllImport("libc", SetLastError = true)]
    private static extern int setsid();
}
