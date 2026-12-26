using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Options;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Agents.Services.Scripts;

public sealed class IsolatedScriptRunner(IScriptHostLauncher launcher, IOptions<AgentScriptOptions> options, ILogger<IsolatedScriptRunner> logger)
    : IAgentScriptRunner, IDisposable
{
    private const int MessageOverheadBytes = 4 * 1024;
    private static readonly TimeSpan KillTimeout = TimeSpan.FromSeconds(5);

    private readonly AgentScriptOptions _options = options.Value;
    private readonly SemaphoreSlim _processes = new(options.Value.MaxConcurrentProcesses);

    public async Task<AgentScriptResult> RunAsync(
        AgentScriptRequest request, Func<string, JsonElement, CancellationToken, Task<AgentToolResult>> callTool, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(callTool);

        if (Encoding.UTF8.GetByteCount(request.Code) > _options.MaxCodeBytes)
            return Refused(AgentScriptReasons.CodeTooLarge);
        if (request.Input.ValueKind != JsonValueKind.Undefined && Encoding.UTF8.GetByteCount(request.Input.GetRawText()) > _options.MaxInputBytes)
            return Refused(AgentScriptReasons.InputTooLarge);
        if (AgentScriptFunctions.ByJavaScriptName(request.AllowedFunctions) is not { } tools)
            return Refused(AgentScriptReasons.FunctionsInvalid);
        if (!await _processes.WaitAsync(_options.QueueTimeoutMs, ct))
            return Refused(AgentScriptReasons.Busy);

        try
        {
            return await RunProcessAsync(request, tools, callTool, ct);
        }
        finally
        {
            _processes.Release();
        }
    }

    public void Dispose() => _processes.Dispose();

    private static AgentScriptResult Refused(string reason) => new(false, reason, null, 0, 0);

    private async Task<AgentScriptResult> RunProcessAsync(
        AgentScriptRequest request, IReadOnlyDictionary<string, string> tools,
        Func<string, JsonElement, CancellationToken, Task<AgentToolResult>> callTool, CancellationToken ct)
    {
        var limits = _options.Restrict(request.Limits);
        var elapsed = Stopwatch.StartNew();
        string? directory = null;
        Process? process = null;
        try
        {
            try
            {
                directory = Directory.CreateTempSubdirectory("casazen-script-").FullName;
                process = launcher.Start(directory, limits.MemoryMb);
            }
            catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException or InvalidOperationException or PlatformNotSupportedException)
            {
                logger.LogError(ex, "The isolated process of the scripts cannot start: no script runs.");
                return new AgentScriptResult(false, AgentScriptReasons.IsolationUnavailable, null, 0, (int)elapsed.ElapsedMilliseconds);
            }

            _ = DiscardErrorsAsync(process.StandardError.BaseStream);
            var channel = new ScriptHostChannel(
                process.StandardInput.BaseStream, process.StandardOutput.BaseStream,
                Math.Max(limits.MaxOutputBytes, _options.MaxCallInputBytes) + MessageOverheadBytes);
            var session = new ScriptHostSession(channel, request, limits, tools, _options, callTool, logger);
            try
            {
                var output = await session.RunAsync(ct);
                return Report(new AgentScriptResult(true, AgentScriptReasons.Ok, output, session.Calls, (int)elapsed.ElapsedMilliseconds), session);
            }
            catch (ScriptEndedException ex)
            {
                return Report(new AgentScriptResult(false, ex.ReasonCode, null, session.Calls, (int)elapsed.ElapsedMilliseconds) { StoppedAt = session.StoppedAt }, session);
            }
        }
        finally
        {
            if (process is not null)
                await StopAsync(process);
            if (directory is not null)
                Delete(directory);
        }
    }

    private AgentScriptResult Report(AgentScriptResult result, ScriptHostSession session)
    {
        var level = result.ReasonCode switch
        {
            AgentScriptReasons.IsolationUnavailable => LogLevel.Error,
            AgentScriptReasons.ProtocolViolation or AgentScriptReasons.Terminated => LogLevel.Warning,
            _ => LogLevel.Information,
        };
        logger.Log(level, "Script ended with {ReasonCode} at line {Line} after {Calls} calls in {DurationMs} ms.",
            result.ReasonCode, session.Line, result.Calls, result.DurationMs);
        return result;
    }

    // Read so that the process never blocks on it, never logged: it may quote the script or its data.
    private static async Task DiscardErrorsAsync(Stream errors)
    {
        var buffer = new byte[4096];
        try
        {
            while (await errors.ReadAsync(buffer) > 0)
            {
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
        {
        }
    }

    private async Task StopAsync(Process process)
    {
        using (process)
        {
            try
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None).WaitAsync(KillTimeout, CancellationToken.None);
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or TimeoutException or AggregateException)
            {
                logger.LogError(ex, "The isolated process {ProcessId} of a script did not stop.", process.Id);
            }
        }
    }

    private void Delete(string directory)
    {
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "The empty folder of a script was not deleted.");
        }
    }
}
