using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Options;
using Casazen.Infrastructure.Agents.Services.Scripts;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Casazen.Tests.Integration.Agents.Scripts;

// Runs scripts in the real isolated process, without the analysis that would refuse most hostile ones before they start.
internal sealed class IsolatedScripts(AgentScriptOptions? options = null) : IScriptHostLauncher, IDisposable
{
    private readonly ScriptHostLauncher _launcher = new();
    private readonly ConcurrentQueue<(int Id, string Folder)> _started = new();
    private IsolatedScriptRunner? _runner;

    public AgentScriptOptions Options { get; } = options ?? new AgentScriptOptions { MaxConcurrentProcesses = 1 };

    public ConcurrentQueue<(string Tool, string Input)> Calls { get; } = new();

    public int LastProcessId => _started.Last().Id;

    public Func<string, JsonElement, CancellationToken, Task<AgentToolResult>> Tool { get; set; } =
        (_, _, _) => Task.FromResult(new AgentToolResult(AgentStepOutcome.Ok, "ok"));

    private IsolatedScriptRunner Runner => _runner ??= new IsolatedScriptRunner(
        this, Microsoft.Extensions.Options.Options.Create(Options), NullLogger<IsolatedScriptRunner>.Instance);

    public Task<AgentScriptResult> RunAsync(string code, object? input = null, AgentScriptLimits? limits = null, CancellationToken ct = default) =>
        RunAsync(new AgentScriptRequest(code, ["bookings.arrivals", "cleaning.find_window"], JsonSerializer.SerializeToElement(input), limits ?? Options.ToLimits()), ct);

    public Task<AgentScriptResult> RunAsync(AgentScriptRequest request, CancellationToken ct = default) => Runner.RunAsync(
        request,
        (tool, value, token) =>
        {
            Calls.Enqueue((tool, value.GetRawText()));
            return Tool(tool, value, token);
        },
        ct);

    public void AssertNothingLeft()
    {
        Assert.NotEmpty(_started);
        Assert.All(_started, started =>
        {
            Assert.False(Directory.Exists($"/proc/{started.Id}"), $"The process {started.Id} is still there.");
            Assert.False(Directory.Exists(started.Folder), started.Folder);
        });
    }

    public void Dispose() => _runner?.Dispose();

    Process IScriptHostLauncher.Start(string workingDirectory, int memoryMb)
    {
        var process = _launcher.Start(workingDirectory, memoryMb);
        _started.Enqueue((process.Id, workingDirectory));
        return process;
    }
}
