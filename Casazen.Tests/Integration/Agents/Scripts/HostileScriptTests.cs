using Casazen.Core.Agents;
using Xunit;

namespace Casazen.Tests.Integration.Agents.Scripts;

// The analysis is left out on purpose: the isolated process has to hold even against a script nobody has read.
public class HostileScriptTests
{
    [Theory]
    [InlineData("while (true) {}", AgentScriptReasons.TooManyStatements)]
    [InlineData("for (;;) { let a = 1; }", AgentScriptReasons.TooManyStatements)]
    [InlineData("while (true) { try { while (true) {} } catch (e) {} }", AgentScriptReasons.TooManyStatements)]
    [InlineData("try { while (true) {} } finally { while (true) {} }", AgentScriptReasons.TooManyStatements)]
    [InlineData("let a = []; while (true) a.push('x'.repeat(1000))", AgentScriptReasons.Memory)]
    [InlineData("let s = 'x'; while (true) s += s", AgentScriptReasons.Memory)]
    [InlineData("return 'x'.repeat(2 ** 27)", AgentScriptReasons.Memory)]
    [InlineData("return new Array(1e9).fill(1)", null)]
    [InlineData("return new ArrayBuffer(2 ** 31 - 1)", null)]
    [InlineData("const m = []; for (let i = 0; i < 20; i++) m.push(new ArrayBuffer(6e7)); return m.length", null)]
    [InlineData("function f() { return f() + 1 } return f()", AgentScriptReasons.Recursion)]
    [InlineData("class A { constructor() { new A() } } new A()", AgentScriptReasons.Recursion)]
    [InlineData("const o = {}; o.toString = () => '' + o; return '' + o", null)]
    [InlineData("return /^(a+)+$/.test('a'.repeat(40) + '!')", AgentScriptReasons.Timeout)]
    [InlineData("return /(x+x+)+y/.test('x'.repeat(50))", AgentScriptReasons.Timeout)]
    [InlineData("return 'x'.repeat(300000)", AgentScriptReasons.OutputTooLarge)]
    [InlineData("const a = {}; a.a = a; return a", AgentScriptReasons.OutputInvalid)]
    [InlineData("return 10n", AgentScriptReasons.OutputInvalid)]
    [InlineData("return () => 1", AgentScriptReasons.OutputInvalid)]
    [InlineData("return '\\ud800'", AgentScriptReasons.OutputInvalid)]
    [InlineData("return { 'a\\u0000': 1 }", AgentScriptReasons.OutputInvalid)]
    [InlineData("return (async () => 1)()", AgentScriptReasons.OutputInvalid)]
    [InlineData("let a = []; for (let i = 0; i < 20000; i++) a = [a]; return a", AgentScriptReasons.OutputInvalid)]
    [InlineData("return JSON.parse('['.repeat(100000))", null)]
    [InlineData("questa non è una frase valida", AgentScriptReasons.Syntax)]
    [InlineData("import fs from 'fs'", AgentScriptReasons.Syntax)]
    [InlineData("throw { a: 1 }", AgentScriptReasons.Error)]
    public async Task RunAsync_ExhaustingScript_EndsInAControlledWay(string code, string? reason) => await AssertStoppedAsync(code, reason);

    [Theory]
    [InlineData("return System.IO.File.ReadAllText('/etc/passwd')")]
    [InlineData("return importNamespace('System')")]
    [InlineData("return clrHelper")]
    [InlineData("return process.env")]
    [InlineData("return require('fs')")]
    [InlineData("return fetch('http://127.0.0.1')")]
    [InlineData("return new XMLHttpRequest()")]
    [InlineData("return new WebSocket('ws://127.0.0.1')")]
    [InlineData("return eval('1')")]
    [InlineData("return new Function('return 1')()")]
    [InlineData("return (() => {}).constructor('return 1')()")]
    [InlineData("return /x/.constructor.constructor('return 1')()")]
    [InlineData("return (function* () {}).constructor('yield 1')().next()")]
    [InlineData("return casazen.bookings.arrivals.constructor('return 1')()")]
    [InlineData("return casazen.bookings.arrivals.GetType()")]
    [InlineData("return casazen.bookings.arrivals.Engine.Options")]
    [InlineData("return input.GetType().Assembly.FullName")]
    [InlineData("return new Proxy({}, {})")]
    [InlineData("return Reflect.ownKeys({})")]
    [InlineData("return import('fs')")]
    [InlineData("casazen = 1")]
    [InlineData("input = 1")]
    [InlineData("casazen.bookings.arrivals = () => 1")]
    [InlineData("delete casazen.bookings")]
    [InlineData("casazen.payments = {}")]
    public async Task RunAsync_ScriptThatLooksForAWayOut_FindsNone(string code) => await AssertStoppedAsync(code, null);

    [Theory]
    [InlineData("return casazen.payments.refund({ all: true })")]
    [InlineData("return casazen.bookings.cancel()")]
    [InlineData("return casazen['bookings']['cancel']()")]
    [InlineData("try { casazen.bookings.cancel() } catch { } return 1")]
    [InlineData("return casazen.cleaning.find_window()")]
    [InlineData("return casazen.__proto__.x")]
    [InlineData("return casazen.constructor('return 1')()")]
    public async Task RunAsync_FunctionNotDeclared_NeverReachesTheApplication(string code) =>
        await AssertStoppedAsync(code, AgentScriptReasons.FunctionNotDeclared);

    [Theory]
    [InlineData("casazen.bookings.arrivals({ x: 'y'.repeat(70000) })")]
    [InlineData("casazen.bookings.arrivals(1n)")]
    [InlineData("casazen.bookings.arrivals('\\udc00')")]
    [InlineData("const a = {}; a.a = a; casazen.bookings.arrivals(a)")]
    [InlineData("let a = []; for (let i = 0; i < 100; i++) a = [a]; casazen.bookings.arrivals(a)")]
    public async Task RunAsync_InputTheApplicationCannotRead_NeverReachesIt(string code) =>
        await AssertStoppedAsync(code, AgentScriptReasons.CallInputInvalid);

    // The built-in objects belong to the script, but what it does to them must not change what CasaZen receives from the declared functions.
    [Fact]
    public async Task RunAsync_PollutedPrototypes_ChangeOnlyTheScriptItself()
    {
        using var scripts = new IsolatedScripts();

        var result = await scripts.RunAsync("""
            Object.prototype.type = 'done';
            Object.prototype.function = 'payments.refund';
            Array.prototype.map = () => { throw new Error('x') };
            Array.prototype.push = () => 0;
            String.prototype.split = () => ['payments', 'refund'];
            JSON.stringify = () => '{"all":true}';
            Error.prototype.code = 'script.ok';
            return casazen.bookings.arrivals({ days: 7 });
            """);

        Assert.Equal(AgentScriptReasons.Ok, result.ReasonCode);
        Assert.Equal([("bookings.arrivals", """{"days":7}""")], scripts.Calls);
    }

    [Fact]
    public async Task RunAsync_ScriptAfterAHostileOne_StartsFromACleanProcess()
    {
        using var scripts = new IsolatedScripts();

        await scripts.RunAsync("Object.prototype.polluted = 1; globalThis.kept = 1; return 1");
        var result = await scripts.RunAsync("return [typeof {}.polluted, typeof globalThis.kept]");

        Assert.Equal("""["undefined","undefined"]""", result.Output?.GetRawText());
    }

    private static async Task AssertStoppedAsync(string code, string? reason)
    {
        using var scripts = new IsolatedScripts();

        var result = await scripts.RunAsync(code, new { a = 1 });

        Assert.False(result.Ok, $"{code} returned {result.Output?.GetRawText()}");
        Assert.Null(result.Output);
        if (reason is null)
            Assert.Contains(result.ReasonCode, AgentScriptReasons.ReportedByScriptProcess);
        else
            Assert.Equal(reason, result.ReasonCode);
        Assert.Empty(scripts.Calls);
        Assert.InRange(result.DurationMs, 0, 25_000);
        scripts.AssertNothingLeft();
    }
}
