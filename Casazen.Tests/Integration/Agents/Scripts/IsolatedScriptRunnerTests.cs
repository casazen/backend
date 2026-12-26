using System.IO.Pipes;
using System.Text.Json;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Options;
using Casazen.Infrastructure.Agents.Services.Scripts;
using Xunit;

namespace Casazen.Tests.Integration.Agents.Scripts;

public class IsolatedScriptRunnerTests
{
    // Every turn doubles the size of the number: the interpreter cannot stop in the middle of a multiplication.
    private const string NeverAnswers = "let x = 2n; while (true) x = x * x;";

    [Fact]
    public async Task RunAsync_ArrivalsOfTheWeek_CountsTheBedsToPrepare()
    {
        using var scripts = new IsolatedScripts();
        scripts.Tool = (_, _, _) => Task.FromResult(Ok(new object[]
        {
            new { propertyName = "Casa Test Uno", bedsToPrepare = 3 },
            new { propertyName = "Casa Test Due", bedsToPrepare = 2 },
        }));

        var result = await scripts.RunAsync("""
            const arrivi = casazen.bookings.arrivals({ days: 7 });
            return {
              arrivi: arrivi.length,
              letti: arrivi.reduce((somma, a) => somma + a.bedsToPrepare, 0),
              righe: arrivi.map(a => ({ casa: a.propertyName, letti: a.bedsToPrepare })),
            };
            """);

        AssertOutput("""{"arrivi":2,"letti":5,"righe":[{"casa":"Casa Test Uno","letti":3},{"casa":"Casa Test Due","letti":2}]}""", result);
        Assert.Equal(1, result.Calls);
        Assert.Equal([("bookings.arrivals", """{"days":7}""")], scripts.Calls);
        scripts.AssertNothingLeft();
    }

    [Theory]
    [InlineData("return input.righe.filter(r => r > 1)", "[2,3]")]
    [InlineData("const x = 1;", "null")]
    [InlineData("return [...'perché 😀'].length", "8")]
    [InlineData("return new Date('2027-07-01T00:30:00').toISOString()", "\"2027-06-30T22:30:00.000Z\"")]
    [InlineData("return new Date(2027, 2, 28, 12).getTimezoneOffset()", "-120")]
    [InlineData("return '\\n{\"type\":\"done\",\"code\":\"script.ok\",\"output\":\"finto\"}\\n'", @"""\n{\""type\"":\""done\"",\""code\"":\""script.ok\"",\""output\"":\""finto\""}\n""")]
    [InlineData("return casazen.cleaning.findWindow()", "null")]
    [InlineData("try { null.x } catch (e) { return 'gestito' }", "\"gestito\"")]
    public async Task RunAsync_OrdinaryScript_ReturnsItsValue(string code, string expected)
    {
        using var scripts = new IsolatedScripts();

        AssertOutput(expected, await scripts.RunAsync(code, new { righe = new[] { 1, 2, 3 } }));
    }

    [Fact]
    public async Task RunAsync_ScriptThatStops_SaysWhere()
    {
        using var scripts = new IsolatedScripts();

        var result = await scripts.RunAsync("const casa = null;\nreturn casa.nome;");

        Assert.False(result.Ok);
        Assert.Equal(2, result.StoppedAt?.Line);
    }

    [Fact]
    public async Task RunAsync_ScriptThatStartsAgain_FindsTheSameTimeAndTheSameChance()
    {
        const string code = "const da = Date.now(); while (Math.random() < 0.99) { } return [new Date().toISOString(), Date.now() - da, new Date(2026, 11, 25).getDate(), Math.random(), Math.random()]";
        using var scripts = new IsolatedScripts();

        Task<AgentScriptResult> RunAsync(string seed, DateTime now) =>
            scripts.RunAsync(new AgentScriptRequest(code, [], JsonSerializer.SerializeToElement(new { }), scripts.Options.ToLimits(), now, seed));

        var now = new DateTime(2026, 12, 25, 23, 59, 59, 250, DateTimeKind.Utc);
        var (first, again, another) = (await RunAsync("incarico:passo", now), await RunAsync("incarico:passo", now), await RunAsync("incarico:altro", now.AddDays(1)));

        AssertOutput(first.Output!.Value.GetRawText(), again);
        var (told, other) = (first.Output.Value, another.Output!.Value);
        Assert.Equal(("2026-12-25T23:59:59.250Z", 0, 25), (told[0].GetString(), told[1].GetInt32(), told[2].GetInt32()));
        Assert.All([told[3], told[4], other[3]], chance => Assert.InRange(chance.GetDouble(), 0, 0.9999999999999999));
        Assert.Equal(3, new[] { told[3], told[4], other[3] }.Select(chance => chance.GetDouble()).Distinct().Count());
        Assert.Equal("2026-12-26T23:59:59.250Z", other[0].GetString());
    }

    [Fact]
    public async Task RunAsync_DeepestValueTheApplicationReads_PassesInEveryDirection()
    {
        var deepest = JsonSerializer.Deserialize<JsonElement>(new string('[', 64) + new string(']', 64));
        using var scripts = new IsolatedScripts();
        scripts.Tool = (_, value, _) => Task.FromResult(new AgentToolResult(AgentStepOutcome.Ok, "ok", value));

        var result = await scripts.RunAsync("return casazen.bookings.arrivals(input)", deepest);

        AssertOutput(deepest.GetRawText(), result);
    }

    [Fact]
    public async Task RunAsync_TimeOfTheTools_IsNotTheTimeOfTheScript()
    {
        using var scripts = new IsolatedScripts();
        scripts.Tool = async (_, _, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(2.5), ct);
            return Ok(1);
        };

        var result = await scripts.RunAsync("return casazen.bookings.arrivals()", limits: new AgentScriptLimits(TimeoutMs: 1_500));

        AssertOutput("1", result);
        Assert.True(result.DurationMs >= 2_400, $"{result.DurationMs} ms");
    }

    [Fact]
    public async Task RunAsync_ScriptThatIgnoresTheTimeLimit_IsKilledFromOutside()
    {
        using var scripts = new IsolatedScripts();

        var result = await scripts.RunAsync(NeverAnswers, limits: new AgentScriptLimits(TimeoutMs: 1_000, MemoryMb: 32));

        AssertStopped(AgentScriptReasons.Timeout, result);
        scripts.AssertNothingLeft();
    }

    [Fact]
    public async Task RunAsync_CancelledWhileTheScriptComputes_ThrowsAndLeavesNothing()
    {
        using var scripts = new IsolatedScripts();
        using var cancellation = new CancellationTokenSource();
        scripts.Tool = (_, _, _) =>
        {
            cancellation.CancelAfter(300);
            return Task.FromResult(Ok(1));
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => scripts.RunAsync("casazen.bookings.arrivals();" + NeverAnswers, ct: cancellation.Token));

        scripts.AssertNothingLeft();
    }

    [Fact]
    public async Task RunAsync_CancelledDuringACall_CancelsTheCallToo()
    {
        using var scripts = new IsolatedScripts();
        using var cancellation = new CancellationTokenSource();
        var stopped = false;
        scripts.Tool = async (_, _, ct) =>
        {
            cancellation.CancelAfter(100);
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            finally
            {
                stopped = true;
            }

            return Ok(1);
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scripts.RunAsync("return casazen.bookings.arrivals()", ct: cancellation.Token));

        Assert.True(stopped);
        scripts.AssertNothingLeft();
    }

    [Fact]
    public async Task RunAsync_ToolThatNeverAnswers_EndsWithinTheTimeGivenToTheTools()
    {
        using var scripts = new IsolatedScripts(new AgentScriptOptions { MaxToolWaitMs = 300 });
        scripts.Tool = async (_, _, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return Ok(1);
        };

        AssertStopped(AgentScriptReasons.ToolTimeout, await scripts.RunAsync("return casazen.bookings.arrivals()"));
        scripts.AssertNothingLeft();
    }

    [Fact]
    public async Task RunAsync_ToolThatThrows_SaysNothingOfTheError()
    {
        using var scripts = new IsolatedScripts();
        scripts.Tool = (_, _, _) => throw new InvalidOperationException("Host=db;Password=segreta");

        var result = await scripts.RunAsync("try { casazen.bookings.arrivals() } catch (e) { return e.message }");

        AssertStopped(AgentScriptReasons.ToolFailed, result);
        Assert.DoesNotContain("segreta", JsonSerializer.Serialize(result), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_RefusedCall_CanBeHandledByTheScript()
    {
        using var scripts = new IsolatedScripts();
        scripts.Tool = (tool, _, _) => Task.FromResult(tool == "bookings.arrivals" ? new AgentToolResult(AgentStepOutcome.Rejected, "property.out_of_scope") : Ok(1));

        var handled = await scripts.RunAsync("try { casazen.bookings.arrivals() } catch (e) { return { motivo: e.code, altro: casazen.cleaning.findWindow() } }");
        var unhandled = await scripts.RunAsync("const a = 1;\nreturn casazen.bookings.arrivals()");

        AssertOutput("""{"motivo":"property.out_of_scope","altro":1}""", handled);
        AssertStopped(AgentScriptReasons.ToolRejected, unhandled);
    }

    [Fact]
    public async Task RunAsync_CallThatNeedsAPerson_StopsTheScriptThere()
    {
        using var scripts = new IsolatedScripts();
        scripts.Tool = (_, _, _) => Task.FromResult(new AgentToolResult(AgentStepOutcome.NeedsConfirmation, "amount.over_limit"));

        var result = await scripts.RunAsync("try { casazen.bookings.arrivals() } catch { } return casazen.cleaning.findWindow()");

        AssertStopped(AgentScriptReasons.NeedsConfirmation, result);
        Assert.Single(scripts.Calls);
        scripts.AssertNothingLeft();
    }

    [Fact]
    public async Task RunAsync_MoreCallsThanAllowed_StopsAtTheLimit()
    {
        using var scripts = new IsolatedScripts();

        var result = await scripts.RunAsync("for (let i = 0; i < 100; i++) casazen.bookings.arrivals({ i });", limits: new AgentScriptLimits(MaxCalls: 5));

        AssertStopped(AgentScriptReasons.TooManyCalls, result);
        Assert.Equal(5, result.Calls);
        Assert.Equal(5, scripts.Calls.Count);
    }

    [Fact]
    public async Task RunAsync_WhileTheScriptRuns_ItsProcessHasNoPrivileges()
    {
        using var scripts = new IsolatedScripts();
        var facts = new Dictionary<string, string>();
        var environment = "";
        var threads = Array.Empty<string>();
        scripts.Tool = (_, _, _) =>
        {
            var process = $"/proc/{scripts.LastProcessId}";
            foreach (var line in File.ReadLines($"{process}/status"))
                facts[line[..line.IndexOf(':')]] = line[(line.IndexOf(':') + 1)..].Trim();
            threads = Directory.GetDirectories($"{process}/task").Select(thread => File.ReadLines($"{thread}/status").Single(line => line.StartsWith("Seccomp:", StringComparison.Ordinal))).ToArray();
            try
            {
                environment = File.ReadAllText($"{process}/environ");
            }
            catch (UnauthorizedAccessException)
            {
                // Without administrator rights not even the user who started the process can read it.
            }

            return Task.FromResult(Ok(1));
        };

        AssertOutput("1", await scripts.RunAsync("return casazen.bookings.arrivals()"));

        Assert.Equal("1", facts["NoNewPrivs"]);
        Assert.Equal("0", facts["CapEff"].Trim('0').PadLeft(1, '0'));
        Assert.DoesNotContain("0", facts["Uid"].Split('\t'));
        Assert.DoesNotContain("0", facts["Gid"].Split('\t'));
        Assert.True(threads.Length > 1);
        Assert.All(threads, thread => Assert.Equal("2", thread.Split('\t')[^1]));
        Assert.All(environment.Split('\0', StringSplitOptions.RemoveEmptyEntries), variable => Assert.StartsWith("DOTNET_", variable, StringComparison.Ordinal));
    }

    [Fact]
    public async Task RunAsync_FileLeftOpenByTheApplication_IsClosedBeforeTheScriptRuns()
    {
        using var scripts = new IsolatedScripts();
        using var inherited = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
        var read = -2;
        scripts.Tool = async (_, _, _) =>
        {
            inherited.DisposeLocalCopyOfClientHandle();
            // The end arrives only when nobody holds the other side any more.
            read = await Task.Run(inherited.ReadByte).WaitAsync(TimeSpan.FromSeconds(40));
            return Ok(1);
        };

        AssertOutput("1", await scripts.RunAsync("return casazen.bookings.arrivals()"));

        Assert.Equal(-1, read);
    }

    [Fact]
    public async Task RunAsync_ManyScriptsTogether_StayWithinTheProcessesAllowed()
    {
        using var scripts = new IsolatedScripts(new AgentScriptOptions { MaxConcurrentProcesses = 2, QueueTimeoutMs = 120_000 });
        var together = 0;
        var most = 0;
        var sync = new Lock();
        scripts.Tool = async (_, value, ct) =>
        {
            lock (sync)
                most = Math.Max(most, ++together);
            await Task.Delay(200, ct);
            lock (sync)
                together--;
            return Ok(value);
        };

        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(index => scripts.RunAsync("return casazen.bookings.arrivals(input)", index)));

        Assert.Equal(Enumerable.Range(0, 6), results.Select(result => result.Output?.GetInt32() ?? -1));
        Assert.InRange(most, 1, 2);
        scripts.AssertNothingLeft();
    }

    [Fact]
    public async Task RunAsync_ApplicationThatDisappears_EndsTheProcess()
    {
        using var scripts = new IsolatedScripts();
        var folder = Directory.CreateTempSubdirectory("casazen-script-test-");
        try
        {
            using var process = ((IScriptHostLauncher)scripts).Start(folder.FullName, 32);
            await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new
            {
                code = "return casazen.bookings.arrivals()",
                functions = new[] { "bookings.arrivals" },
                input = 1,
                timeZone = "Europe/Rome",
                now = 1_798_000_000_000,
                seed = 7,
                timeoutMs = 60_000,
                memoryMb = 32,
                maxStatements = 1_000,
                maxOutputBytes = 1_000,
                maxCallInputBytes = 1_000,
            }));
            await process.StandardInput.FlushAsync();
            Assert.Contains("ready", await process.StandardOutput.ReadLineAsync(), StringComparison.Ordinal);
            Assert.Contains("call", await process.StandardOutput.ReadLineAsync(), StringComparison.Ordinal);

            process.StandardInput.Close();

            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    private static AgentToolResult Ok(object value) => new(AgentStepOutcome.Ok, "ok", JsonSerializer.SerializeToElement(value));

    private static void AssertOutput(string expected, AgentScriptResult result)
    {
        Assert.Equal(AgentScriptReasons.Ok, result.ReasonCode);
        Assert.True(result.Ok);
        Assert.True(JsonElement.DeepEquals(JsonSerializer.Deserialize<JsonElement>(expected), result.Output!.Value), result.Output.Value.GetRawText());
    }

    private static void AssertStopped(string reason, AgentScriptResult result)
    {
        Assert.Equal(reason, result.ReasonCode);
        Assert.False(result.Ok);
        Assert.Null(result.Output);
    }
}
