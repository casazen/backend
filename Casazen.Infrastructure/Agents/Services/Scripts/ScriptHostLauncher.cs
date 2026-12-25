using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Casazen.Infrastructure.Agents.Services.Scripts;

public interface IScriptHostLauncher
{
    Process Start(string workingDirectory, int memoryMb);
}

public sealed class ScriptHostLauncher : IScriptHostLauncher
{
    // What the runtime, the parser and the interpreter keep in memory besides the data of the script.
    private const int RuntimeMemoryMb = 96;

    private static readonly string Runtime = Path.GetFullPath(
        Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..", OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"));

    private static readonly string Host = Path.Combine(AppContext.BaseDirectory, "agent-scripts", "Casazen.ScriptHost.dll");

    public Process Start(string workingDirectory, int memoryMb) =>
        Process.Start(CreateStartInfo(workingDirectory, memoryMb)) ?? throw new InvalidOperationException("The script process did not start.");

    internal static ProcessStartInfo CreateStartInfo(string workingDirectory, int memoryMb)
    {
        if (!File.Exists(Host))
            throw new FileNotFoundException("The script process is not part of this build.", Host);

        var start = new ProcessStartInfo(Runtime)
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add(Host);

        // The environment of the application holds every secret it has: nothing of it is inherited.
        start.Environment.Clear();
        start.Environment["DOTNET_EnableDiagnostics"] = "0";
        start.Environment["DOTNET_EnableWriteXorExecute"] = "0";
        start.Environment["DOTNET_GCHeapHardLimit"] = ((memoryMb + RuntimeMemoryMb) * 1024L * 1024L).ToString("X", CultureInfo.InvariantCulture);
        return start;
    }
}
