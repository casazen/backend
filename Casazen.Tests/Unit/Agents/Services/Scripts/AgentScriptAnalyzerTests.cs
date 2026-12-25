using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Options;
using Casazen.Infrastructure.Agents.Services.Scripts;
using Microsoft.Extensions.Options;
using Xunit;

namespace Casazen.Tests.Unit.Agents.Services.Scripts;

public class AgentScriptAnalyzerTests
{
    private const string ArrivalsScript = """
        const arrivi = casazen.bookings.arrivals({ days: 7 });
        return arrivi.map(a => ({ casa: a.propertyName, letti: a.bedsToPrepare }));
        """;

    [Fact]
    public void Analyze_ScriptOfTheAnalysis_PassesAndNamesTheToolItUses()
    {
        var analysis = Analyze(ArrivalsScript, "bookings.arrivals", "cleaning.find_window");

        Assert.Empty(analysis.Problems);
        Assert.True(analysis.Ok);
        Assert.Equal(["bookings.arrivals"], analysis.UsedFunctions);
    }

    [Fact]
    public void Analyze_OrdinaryModernJavaScript_Passes()
    {
        var analysis = Analyze("""
            "use strict";
            class Totale { #righe = 0; aggiungi(n) { this.#righe += n; return this; } get valore() { return this.#righe; } constructor() { this.nome = 'x'; } }
            const { giorni = 7, ...altro } = input ?? {};
            const perCasa = new Map();
            esterno: for (const { propertyId: casa, notti: [prima, ...resto] = [] } of casazen.bookings.arrivals({ giorni })) {
              for (let i = 0; i < resto.length; i++) { if (resto[i] < 0) continue esterno; }
              perCasa.set(casa, (perCasa.get(casa) ?? 0) + (prima || 0));
            }
            function* numeri(max) { let n = 0; while (true) { if (n >= max) return; yield n++; } }
            let tentativi = 0;
            do { tentativi++; } while (tentativi < 3);
            while (tentativi > 0) tentativi -= 1;
            for (;;) { try { JSON.parse('{'); } catch { break; } }
            const totale = new Totale().aggiungi([...numeri(4)].reduce((somma, n) => somma + n, 0)).valore;
            return { totale, altro, case: Object.fromEntries(perCasa), testo: `Case: ${perCasa.size}`.replace(/\s+/g, ' '), oggi: new Date().toISOString() };
            """, "bookings.arrivals");

        Assert.Empty(analysis.Problems);
    }

    [Theory]
    [InlineData("return eval('1')", "global.forbidden:eval@1")]
    [InlineData("return new Function('return 1')()", "global.forbidden:Function@1")]
    [InlineData("return globalThis", "global.forbidden:globalThis@1")]
    [InlineData("return process.env", "global.forbidden:process@1")]
    [InlineData("return require('fs')", "global.forbidden:require@1")]
    [InlineData("return System.IO.File", "global.forbidden:System@1")]
    [InlineData("return importNamespace('System')", "global.forbidden:importNamespace@1")]
    [InlineData("return new Proxy({}, {})", "global.forbidden:Proxy@1")]
    [InlineData("return new Intl.NumberFormat('it-IT').format(1)", "global.forbidden:Intl@1")]
    [InlineData("return Promise.resolve(1)", "global.forbidden:Promise@1")]
    [InlineData("const a = 1;\nreturn fetch('https://example.com')", "global.unknown:fetch@2")]
    [InlineData("console.log(1)", "global.unknown:console@1")]
    [InlineData("return { fetch }", "global.unknown:fetch@1")]
    [InlineData("return [].map.constructor('return 1')()", "property.forbidden:constructor@1")]
    [InlineData("return []['constructor']", "property.forbidden:constructor@1")]
    [InlineData("return [][`constructor`]", "property.forbidden:constructor@1")]
    [InlineData("const { constructor: c } = {}; return c", "property.forbidden:constructor@1")]
    [InlineData("Object.prototype.x = 1", "property.forbidden:prototype@1")]
    [InlineData("const a = {}; a.__proto__ = null", "property.forbidden:__proto__@1")]
    [InlineData("return { '__proto__': null }", "property.forbidden:__proto__@1")]
    [InlineData("return (1.5).toLocaleString('it-IT')", "property.forbidden:toLocaleString@1")]
    [InlineData("return import('fs')", "import.forbidden@1")]
    [InlineData("import fs from 'fs'", "code.syntax@1")]
    [InlineData("export const a = 1", "code.syntax@1")]
    [InlineData("with ({}) {}", "code.syntax@1")]
    [InlineData("debugger", "debugger.forbidden@1")]
    [InlineData("const f = async () => 1; return f()", "async.forbidden@1")]
    [InlineData("return 1 +", "code.syntax@1")]
    [InlineData("const a = 1;\nconst a = 2;", "code.syntax@2")]
    [InlineData("return /(/", "code.syntax@1")]
    public void Analyze_ForbiddenConstruct_IsReportedWithItsLine(string code, string problem)
    {
        var analysis = Analyze(code);

        Assert.False(analysis.Ok);
        Assert.Contains(problem, analysis.Problems);
    }

    [Theory]
    [InlineData("return casazen.bookings.cancel({ id: 1 })", "function.not_declared:bookings.cancel@1")]
    [InlineData("return casazen.payments.refund.now()", "function.not_declared:payments.refund.now@1")]
    [InlineData("return casazen.bookings()", "function.not_declared:bookings@1")]
    [InlineData("return casazen.bookings.arrivals(1, 2)", "function.one_input_only:bookings.arrivals@1")]
    [InlineData("const c = casazen; return c.bookings.cancel()", "casazen.indirect_use@1")]
    [InlineData("return casazen['bookings'].cancel()", "casazen.indirect_use@1")]
    [InlineData("const { bookings } = casazen; return bookings.cancel()", "casazen.indirect_use@1")]
    [InlineData("return [1].map(casazen.bookings.arrivals)", "casazen.indirect_use@1")]
    [InlineData("const casazen = {}; return 1", "casazen.indirect_use@1")]
    [InlineData("return { casazen }", "casazen.indirect_use@1")]
    public void Analyze_CallThatCannotBeMatchedWithADeclaredFunction_IsReported(string code, string problem)
    {
        var analysis = Analyze(code, "bookings.arrivals");

        Assert.False(analysis.Ok);
        Assert.Contains(problem, analysis.Problems);
    }

    [Theory]
    [InlineData("while (true) {}")]
    [InlineData("while (1) { [1].forEach(() => { return; }); }")]
    [InlineData("for (;;) { const a = 1; }")]
    [InlineData("do { } while (!false)")]
    [InlineData("while (true) { for (const a of [1]) { break; } }")]
    [InlineData("while (true) { switch (1) { case 1: break; } }")]
    [InlineData("let i = 0; const max = 5; let n = 0; while (i < max) { n += 1; }")]
    [InlineData("let n = 0; for (let i = 0; i < 10; i--) { n += i; }")]
    [InlineData("let n = 0; for (let i = 10; i >= 0; i++) { n += i; }")]
    public void Analyze_LoopThatCannotEnd_IsReported(string code) => Assert.Contains("loop.infinite@1", Analyze(code).Problems);

    [Theory]
    [InlineData("while (true) { if (input.a) break; }")]
    [InlineData("while (true) { return 1; }")]
    [InlineData("while (true) { throw new Error('x'); }")]
    [InlineData("a: while (true) { for (;;) { break a; } }")]
    [InlineData("while (false) { }")]
    [InlineData("const coda = [1]; while (coda.length) { coda.pop(); }")]
    [InlineData("for (let i = 0; i < 10; i--) { i += 2; }")]
    [InlineData("for (let i = 10; i > 0; i--) { }")]
    [InlineData("let altro = true; const chiudi = () => { altro = false; }; while (altro) { chiudi(); }")]
    public void Analyze_LoopThatCanEnd_Passes(string code) => Assert.Empty(Analyze(code).Problems);

    [Fact]
    public void Analyze_SizeEmptinessAndNames_AreCheckedBeforeParsing()
    {
        Assert.Equal([AgentScriptAnalyzer.Empty], Analyze(" \n ").Problems);
        Assert.Equal([AgentScriptAnalyzer.TooLarge], Analyze("//" + new string('è', 40_000)).Problems);
        Assert.Equal([AgentScriptAnalyzer.FunctionsInvalid], Analyze("return 1", "Bookings.Arrivals").Problems);
    }

    public static TheoryData<string> DeeplyNestedScripts() =>
    [
        "return " + new string('(', 30_000) + "1" + new string(')', 30_000),
        "return " + new string('[', 30_000) + new string(']', 30_000),
        "return " + new string('!', 60_000) + "1",
        "return 1" + string.Concat(Enumerable.Repeat("+1", 30_000)),
        "return 1" + string.Concat(Enumerable.Repeat("**1", 20_000)),
        "return " + string.Concat(Enumerable.Repeat("1?1:", 15_000)) + "1",
        "return input" + string.Concat(Enumerable.Repeat(".a", 30_000)),
        "return input" + string.Concat(Enumerable.Repeat("()", 30_000)),
        "return " + string.Concat(Enumerable.Repeat("a=>", 20_000)) + "1",
        string.Concat(Enumerable.Repeat("if(1)", 12_000)) + ";",
        string.Concat(Enumerable.Repeat("if(1);else ", 5_000)) + ";",
        new string('{', 30_000) + new string('}', 30_000),
        "return " + string.Concat(Enumerable.Repeat("`${", 15_000)) + "1" + string.Concat(Enumerable.Repeat("}`", 15_000)),
        "return " + string.Concat(Enumerable.Repeat("{a:", 15_000)) + "1" + new string('}', 15_000),
        "return " + string.Concat(Enumerable.Repeat("()=>{return ", 5_000)) + "1" + new string('}', 5_000),
        "let " + new string('[', 30_000) + "a" + new string(']', 30_000) + "=input",
        "return " + string.Concat(Enumerable.Repeat("new ", 15_000)) + "input",
    ];

    // On the small stack of a pool thread: the application must refuse them, not end with them.
    [Theory]
    [MemberData(nameof(DeeplyNestedScripts))]
    public async Task Analyze_DeeplyNestedScript_IsRefusedWithoutExhaustingTheStack(string code)
    {
        var analysis = await Task.Run(() => Analyze(code));

        Assert.False(analysis.Ok);
        Assert.Single(analysis.Problems);
    }

    [Fact]
    public async Task Analyze_DeeplyNestedRegularExpression_IsReadWithoutExhaustingTheStack() =>
        Assert.Empty((await Task.Run(() => Analyze("return /" + new string('(', 30_000) + new string(')', 30_000) + "/.test('a')"))).Problems);

    [Fact]
    public void Analyze_ManyProblems_AreCapped() =>
        Assert.Equal(50, Analyze(string.Join('\n', Enumerable.Range(0, 200).Select(index => $"sconosciuto{index}();"))).Problems.Count);

    private static AgentScriptAnalysis Analyze(string code, params string[] functions) =>
        new AgentScriptAnalyzer(Options.Create(new AgentScriptOptions())).Analyze(code, functions);
}
