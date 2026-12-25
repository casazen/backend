using System.Diagnostics;
using System.Text.Json;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Options;
using Casazen.Infrastructure.Agents.Services.Scripts;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Casazen.Tests.Unit.Agents.Services.Scripts;

// The process on the other side is replaced by a shell that says whatever a hostile script could say if it escaped the interpreter.
public class IsolatedScriptRunnerProtocolTests
{
    private const string Ready = """read job; echo '{"type":"ready","isolation":"linux-seccomp"}'; """;

    private readonly List<string> _called = [];

    [Theory]
    [InlineData("""echo '{"type":"done","code":"script.ok","output":1}'""")]
    [InlineData("""read job; echo '{"type":"refused"}'""")]
    [InlineData("""read job; echo '{"type":"ready","isolation":"none"}'; echo '{"type":"done","code":"script.ok","output":1}'""")]
    [InlineData("""read job; echo '{"type":"ready"}'""")]
    [InlineData("""read job; echo 'Unhandled exception'""")]
    [InlineData("""read job; exit 3""")]
    [InlineData("""exec sleep 60""")]
    public async Task RunAsync_ProcessThatDoesNotProveItsIsolation_RunsNoScript(string host)
    {
        var result = await RunAsync(host, options => options.StartupTimeoutMs = 1_500);

        AssertRefused(AgentScriptReasons.IsolationUnavailable, result);
    }

    [Theory]
    [InlineData("""echo 'not json'""", AgentScriptReasons.ProtocolViolation)]
    [InlineData("""echo '[1]'""", AgentScriptReasons.ProtocolViolation)]
    [InlineData("""echo '{"type":"ready","isolation":"linux-seccomp"}'""", AgentScriptReasons.ProtocolViolation)]
    [InlineData("""echo '{"type":"\ud800"}'""", AgentScriptReasons.ProtocolViolation)]
    [InlineData("""echo '{"\ud800utpu":1,"type":"done","code":"script.ok"}'""", AgentScriptReasons.ProtocolViolation)]
    [InlineData("""echo '{"type":"done"}'""", AgentScriptReasons.ProtocolViolation)]
    [InlineData("""echo '{"type":"done","code":"script.ok"}'""", AgentScriptReasons.ProtocolViolation)]
    [InlineData("""echo '{"type":"done","code":"connection string is x"}'""", AgentScriptReasons.ProtocolViolation)]
    [InlineData("""echo '{"type":"done","code":"script.needs_confirmation"}'""", AgentScriptReasons.ProtocolViolation)]
    [InlineData("""echo '{"type":"done","code":"script.memory"}'""", AgentScriptReasons.Memory)]
    [InlineData("""echo '{"type":"done","code":"script.ok","output":"\ud800"}'""", AgentScriptReasons.OutputInvalid)]
    [InlineData("""echo '{"type":"done","code":"script.ok","output":{"a\u0000":1}}'""", AgentScriptReasons.OutputInvalid)]
    [InlineData("""echo '{"type":"call","function":"payments.refund","input":{}}'""", AgentScriptReasons.FunctionNotDeclared)]
    [InlineData("""echo '{"type":"call","function":"cleaning.find_window","input":{}}'""", AgentScriptReasons.FunctionNotDeclared)]
    [InlineData("""echo '{"type":"call","function":7,"input":{}}'""", AgentScriptReasons.ProtocolViolation)]
    [InlineData("""echo '{"type":"call","function":"cleaning.findWindow"}'""", AgentScriptReasons.ProtocolViolation)]
    [InlineData("""echo '{"type":"call","function":"cleaning.findWindow","input":"\udc00"}'""", AgentScriptReasons.CallInputInvalid)]
    [InlineData("""kill -9 $$""", AgentScriptReasons.Terminated)]
    [InlineData("""printf '{"type":"done"'""", AgentScriptReasons.Terminated)]
    [InlineData("""head -c 400000 /dev/zero; echo""", AgentScriptReasons.ProtocolViolation)]
    [InlineData("""exec cat /dev/zero""", AgentScriptReasons.ProtocolViolation)]
    [InlineData("""exec sleep 60""", AgentScriptReasons.Timeout)]
    public async Task RunAsync_ForgedMessage_EndsWithACodeAndCallsNothing(string host, string reason)
    {
        var result = await RunAsync(Ready + host, options => options.TimeoutMs = 700);

        AssertRefused(reason, result);
        Assert.Empty(_called);
    }

    [Fact]
    public async Task RunAsync_OutputOverTheLimitOfTheRequest_IsRefusedHereToo()
    {
        var result = await RunAsync(Ready + """echo '{"type":"done","code":"script.ok","output":"0123456789"}'""", limits: new AgentScriptLimits(MaxOutputBytes: 11));

        AssertRefused(AgentScriptReasons.OutputTooLarge, result);
    }

    [Fact]
    public async Task RunAsync_ProcessThatIgnoresTheLimitOfCalls_IsStoppedAtTheLimit()
    {
        var result = await RunAsync(
            Ready + """while true; do echo '{"type":"call","function":"cleaning.findWindow","input":{}}'; read reply; done""", limits: new AgentScriptLimits(MaxCalls: 3));

        Assert.Equal(AgentScriptReasons.TooManyCalls, result.ReasonCode);
        Assert.Equal(3, result.Calls);
        Assert.Equal(["cleaning.find_window", "cleaning.find_window", "cleaning.find_window"], _called);
    }

    [Fact]
    public async Task RunAsync_ErrorsWrittenByTheProcess_NeitherBlockNorAppear()
    {
        var result = await RunAsync(Ready + """head -c 2000000 /dev/zero >&2; echo '{"type":"done","code":"script.ok","output":null}'""");

        Assert.True(result.Ok, result.ReasonCode);
        Assert.Equal(JsonValueKind.Null, result.Output?.ValueKind);
    }

    [Theory]
    [InlineData("supplier.busy", "supplier.busy")]
    [InlineData("Anna Rossi, +39 333", "tool.error")]
    public async Task RunAsync_RefusedCall_TellsTheScriptOnlyACode(string reason, string expected)
    {
        var result = await RunAsync(
            Ready + """echo '{"type":"call","function":"cleaning.findWindow","input":{}}'; read reply; printf '{"type":"done","code":"script.ok","output":%s}\n' "$reply" """,
            callTool: (_, _, _) => Task.FromResult(new AgentToolResult(AgentStepOutcome.Rejected, reason)));

        Assert.Equal("rejected", result.Output?.GetProperty("kind").GetString());
        Assert.Equal(expected, result.Output?.GetProperty("code").GetString());
    }

    [Fact]
    public async Task RunAsync_IndentedToolResult_StaysOnOneLine()
    {
        var value = JsonSerializer.Deserialize<JsonElement>("{\n  \"casa\": \"A\\nB\"\n}");

        var result = await RunAsync(
            Ready + """echo '{"type":"call","function":"cleaning.findWindow","input":{}}'; read -r reply; printf '{"type":"done","code":"script.ok","output":%s}\n' "$reply" """,
            callTool: (_, _, _) => Task.FromResult(new AgentToolResult(AgentStepOutcome.Ok, "ok", value)));

        Assert.Equal("A\nB", result.Output?.GetProperty("value").GetProperty("casa").GetString());
    }

    [Theory]
    [MemberData(nameof(RequestsRefusedBeforeStarting))]
    public async Task RunAsync_RequestOutsideTheLimits_StartsNoProcess(AgentScriptRequest request, string reason)
    {
        var launcher = new ShellLauncher("exit 0");
        using var runner = CreateRunner(launcher, new AgentScriptOptions());

        AssertRefused(reason, await runner.RunAsync(request, CallAsync, CancellationToken.None));
        Assert.Equal(0, launcher.Started);
    }

    public static TheoryData<AgentScriptRequest, string> RequestsRefusedBeforeStarting() => new()
    {
        { Request() with { Code = new string(' ', 70_000) }, AgentScriptReasons.CodeTooLarge },
        { Request() with { Input = JsonSerializer.SerializeToElement(new string('x', 1_100_000)) }, AgentScriptReasons.InputTooLarge },
        { Request() with { AllowedFunctions = ["cleaning.find_window", "cleaning.findWindow"] }, AgentScriptReasons.FunctionsInvalid },
    };

    [Fact]
    public async Task RunAsync_ProgramThatCannotStart_RunsNoScript()
    {
        using var runner = CreateRunner(new MissingLauncher(), new AgentScriptOptions());

        AssertRefused(AgentScriptReasons.IsolationUnavailable, await runner.RunAsync(Request(), CallAsync, CancellationToken.None));
    }

    [Fact]
    public async Task RunAsync_MoreScriptsThanProcesses_WaitsThenAnswersBusyAndRecovers()
    {
        var launcher = new ShellLauncher(Ready + """echo '{"type":"call","function":"cleaning.findWindow","input":{}}'; read reply; echo '{"type":"done","code":"script.ok","output":1}'""");
        using var runner = CreateRunner(launcher, new AgentScriptOptions { MaxConcurrentProcesses = 1, QueueTimeoutMs = 200 });
        var calling = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<AgentToolResult>(TaskCreationOptions.RunContinuationsAsynchronously);

        var first = runner.RunAsync(Request(), (_, _, _) => { calling.SetResult(); return release.Task; }, CancellationToken.None);
        await calling.Task.WaitAsync(TimeSpan.FromSeconds(20));
        var second = await runner.RunAsync(Request(), CallAsync, CancellationToken.None);
        release.SetResult(new AgentToolResult(AgentStepOutcome.Ok, "ok"));

        AssertRefused(AgentScriptReasons.Busy, second);
        Assert.True((await first).Ok);
        Assert.True((await runner.RunAsync(Request(), CallAsync, CancellationToken.None)).Ok);
        Assert.Equal(2, launcher.Started);
    }

    [Theory]
    [InlineData("""exec sleep 60""")]
    [InlineData("""sleep 60 & sleep 60; true""")]
    [InlineData("""echo '{"type":"done","code":"script.ok","output":1}'; exec sleep 60""")]
    [InlineData("""trap '' TERM HUP INT; while true; do :; done""")]
    public async Task RunAsync_AnyEnding_LeavesNoProcessAndNoFolder(string host)
    {
        var launcher = new ShellLauncher(Ready + host);
        using var runner = CreateRunner(launcher, new AgentScriptOptions { TimeoutMs = 500 });

        await runner.RunAsync(Request(), CallAsync, CancellationToken.None);

        AssertGone(launcher);
    }

    [Fact]
    public async Task RunAsync_Cancelled_ThrowsAndLeavesNothingBehind()
    {
        var launcher = new ShellLauncher(Ready + "exec sleep 60");
        using var runner = CreateRunner(launcher, new AgentScriptOptions { TimeoutMs = 60_000 });
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(700));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runner.RunAsync(Request(), CallAsync, cancellation.Token));

        AssertGone(launcher);
    }

    private static void AssertGone(ShellLauncher launcher)
    {
        Assert.False(Directory.Exists(launcher.WorkingDirectory));
        // The shell leads the working folder of its children: none of them may still be in it.
        foreach (var process in Directory.EnumerateDirectories("/proc").Where(path => int.TryParse(Path.GetFileName(path), out _)))
        {
            string? folder = null;
            try
            {
                folder = File.ResolveLinkTarget(Path.Combine(process, "cwd"), returnFinalTarget: false)?.FullName;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }

            Assert.False(folder?.StartsWith(launcher.WorkingDirectory!, StringComparison.Ordinal) ?? false, $"{process} is still running.");
        }
    }

    private static void AssertRefused(string reason, AgentScriptResult result)
    {
        Assert.Equal(reason, result.ReasonCode);
        Assert.False(result.Ok);
        Assert.Null(result.Output);
    }

    private async Task<AgentScriptResult> RunAsync(
        string host, Action<AgentScriptOptions>? configure = null, AgentScriptLimits? limits = null,
        Func<string, JsonElement, CancellationToken, Task<AgentToolResult>>? callTool = null)
    {
        var options = new AgentScriptOptions();
        configure?.Invoke(options);
        using var runner = CreateRunner(new ShellLauncher(host), options);
        return await runner.RunAsync(Request() with { Limits = limits ?? options.ToLimits() }, callTool ?? CallAsync, CancellationToken.None);
    }

    private Task<AgentToolResult> CallAsync(string tool, JsonElement input, CancellationToken ct)
    {
        _called.Add(tool);
        return Task.FromResult(new AgentToolResult(AgentStepOutcome.Ok, "ok"));
    }

    private static AgentScriptRequest Request() => new("return 1", ["cleaning.find_window"], default, new AgentScriptLimits());

    private static IsolatedScriptRunner CreateRunner(IScriptHostLauncher launcher, AgentScriptOptions options) =>
        new(launcher, Options.Create(options), NullLogger<IsolatedScriptRunner>.Instance);

    private sealed class ShellLauncher(string script) : IScriptHostLauncher
    {
        public int Started { get; private set; }

        public string? WorkingDirectory { get; private set; }

        public Process Start(string workingDirectory, int memoryMb)
        {
            Started++;
            WorkingDirectory = workingDirectory;
            var start = new ProcessStartInfo("/bin/sh")
            {
                WorkingDirectory = workingDirectory,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add(script);
            return Process.Start(start)!;
        }
    }

    private sealed class MissingLauncher : IScriptHostLauncher
    {
        public Process Start(string workingDirectory, int memoryMb) => Process.Start("/nonexistent/casazen-script-host");
    }
}
