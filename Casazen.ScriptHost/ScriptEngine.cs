using System.Text;
using System.Text.Json;
using Acornima.Ast;
using Casazen.Core.Agents;
using Jint;
using Jint.Native;
using Jint.Native.Json;
using Jint.Native.Object;
using Jint.Runtime;
using Jint.Runtime.Descriptors;
using Jint.Runtime.Interop;
using JsonSerializer = Jint.Native.Json.JsonSerializer;

namespace Casazen.ScriptHost;

internal sealed class ScriptEngine
{
    public const int StackBytes = 16 * 1024 * 1024;

    private const int MaxRecursion = 256;
    private const uint MaxArrayItems = 100_000;

    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);

    // Runs before the script and keeps only local references, so a script that alters the built-in objects cannot change what is declared.
    private const string Bootstrap = """
        (function (refuse) {
          const guard = (node, path) => new Proxy(Object.freeze(node), {
            get: (target, key) => typeof key === 'symbol' ? undefined : key in target ? target[key] : refuse(path + '.' + key),
          });
          const wrap = (node, path) => {
            for (const key in node) {
              if (typeof node[key] === 'object') node[key] = wrap(node[key], path + '.' + key);
            }
            return guard(node, path);
          };
          for (const type of [Number, String, Array, Date, BigInt, Object]) {
            for (const name of ['toLocaleString', 'toLocaleDateString', 'toLocaleTimeString', 'toLocaleUpperCase', 'toLocaleLowerCase']) delete type.prototype[name];
          }
          return { wrap, run: (evaluate, finish) => finish(evaluate()) };
        })
        """;

    // Intl and the toLocale functions would answer in English: the process has no language data.
    private static readonly string[] RemovedGlobals =
    [
        "Intl", "eval", "Function", "Proxy", "Reflect", "ShadowRealm", "SharedArrayBuffer", "Atomics", "WeakRef", "FinalizationRegistry",
    ];

    private readonly ScriptJob _job;
    private readonly ParentChannel _parent;
    private readonly ScriptClock _clock;
    private readonly Engine _engine;
    private readonly JsValue _run;
    private string? _outputJson;
    private JsValue? _toolError;
    private string _toolErrorCode = AgentScriptReasons.ToolFailed;

    public ScriptEngine(ScriptJob job, ParentChannel parent)
    {
        _job = job;
        _parent = parent;
        _clock = new ScriptClock(TimeSpan.FromMilliseconds(job.TimeoutMs));
        _engine = CreateEngine(job, _clock);

        var bootstrap = _engine.Call(
            _engine.Evaluate(Bootstrap), Host("refuse", _ => throw new ScriptStoppedException(AgentScriptReasons.FunctionNotDeclared))).AsObject();
        _run = bootstrap.Get("run");
        var casazen = _engine.Call(bootstrap.Get("wrap"), Declare(job.Functions), "casazen");
        foreach (var name in RemovedGlobals)
            _engine.Global.Delete(name);
        var random = new RepeatableRandom(job.Seed);
        _engine.Global.Get("Math").AsObject().FastSetProperty("random", new PropertyDescriptor(Host("random", _ => JsNumber.Create(random.Next())), true, false, true));
        _engine.Global.FastSetProperty("casazen", new PropertyDescriptor(casazen, false, true, false));
        _engine.Global.FastSetProperty("input", new PropertyDescriptor(new JsonParser(_engine).Parse(job.InputJson), false, true, false));
    }

    // Compiles the usual paths before the clock starts and before the runtime loses the right to open files.
    public void WarmUp()
    {
        var engine = CreateEngine(_job, new ScriptClock(TimeSpan.FromSeconds(30)));
        engine.Evaluate(Parse("""
            const rows = JSON.parse('[{"a":1,"b":"x y"},{"a":2,"b":"z"}]');
            class Box { constructor(v) { this.v = v; } get twice() { return this.v * 2; } }
            const seen = new Map(rows.map(({ a, ...rest }) => [a, { ...rest, box: new Box(a).twice }]));
            const text = [...seen.values()].map(r => `${r.b.replace(/\s+/g, '-')}`).sort((l, r) => l.localeCompare(r)).join();
            let total = Math.random();
            for (const row of rows) { try { total += row.a; if (row.a > 1) throw new Error('x'); } catch (e) { total += e.message.length; } }
            const day = new Date('2027-01-31T10:00:00Z');
            day.setDate(day.getDate() + 1);
            JSON.stringify({ text, total, big: String(2n ** 70n), day: day.toISOString(), n: (12.5).toFixed(2) });
            """));
    }

    public ScriptOutcome Run()
    {
        try
        {
            _clock.Start();
            var script = Parse(_job.Code);
            _engine.Call(_run, Host("evaluate", _ => _engine.Evaluate(script)), Host("finish", Finish));
            return new ScriptOutcome(AgentScriptReasons.Ok, _outputJson);
        }
        catch (ScriptStoppedException ex) { return new ScriptOutcome(ex.ReasonCode); }
        catch (TimeoutException) { return new ScriptOutcome(AgentScriptReasons.Timeout); }
        catch (MemoryLimitExceededException) { return new ScriptOutcome(AgentScriptReasons.Memory); }
        catch (OutOfMemoryException) { return new ScriptOutcome(AgentScriptReasons.Memory); }
        catch (StatementsCountOverflowException) { return new ScriptOutcome(AgentScriptReasons.TooManyStatements); }
        catch (RecursionDepthOverflowException) { return new ScriptOutcome(AgentScriptReasons.Recursion); }
        catch (InsufficientExecutionStackException) { return new ScriptOutcome(AgentScriptReasons.Recursion); }
        catch (ScriptPreparationException ex)
        {
            return ex.InnerException is Acornima.ParseErrorException error
                ? new ScriptOutcome(AgentScriptReasons.Syntax, Line: error.LineNumber, Column: error.Column)
                : new ScriptOutcome(AgentScriptReasons.Recursion);
        }
        catch (JavaScriptException ex)
        {
            var code = _toolError is not null && ReferenceEquals(ex.Error, _toolError) ? _toolErrorCode : AgentScriptReasons.Error;
            return new ScriptOutcome(code, Line: ex.Location.Start.Line, Column: ex.Location.Start.Column);
        }
        catch (Exception) { return new ScriptOutcome(AgentScriptReasons.Error); }
    }

    private static Prepared<Script> Parse(string code) => Engine.PrepareScript(code, strict: true, options: new ScriptPreparationOptions
    {
        ParsingOptions = new ScriptParsingOptions { CompileRegex = false },
        FoldConstants = false,
        StaticAnalysis = false,
    });

    private static Engine CreateEngine(ScriptJob job, ScriptClock clock) => new(options =>
    {
        options.Strict();
        options.DisableStringCompilation();
        options.Constraint(clock);
        options.MaxStatements(job.MaxStatements);
        options.LimitMemory(job.MemoryMb * 1024L * 1024L);
        options.LimitRecursion(MaxRecursion);
        options.MaxArraySize(MaxArrayItems);
        options.RegexTimeoutInterval(RegexTimeout);
        options.TimeSystem = new FrozenTime(job.Now, TimeZoneInfo.FindSystemTimeZoneById(job.TimeZone));
        options.AllowClrWrite(false);
        options.Interop.Enabled = false;
        options.Interop.AllowGetType = false;
        options.Interop.AllowSystemReflection = false;
        options.Interop.ArrayConversion = ArrayConversionMode.Copy;
        options.AgentCanSuspend = false;
        options.Constraints.StackOverflowGuard = true;
        options.Constraints.PromiseTimeout = RegexTimeout;
    });

    private ObjectInstance Declare(IReadOnlyList<string> functions)
    {
        var root = NewNode();
        foreach (var function in functions)
        {
            var node = root;
            var segments = function.Split('.');
            foreach (var segment in segments[..^1])
            {
                if (node.Get(segment) is not ObjectInstance child)
                    node.Set(segment, child = NewNode());
                node = child;
            }

            node.Set(segments[^1], Host(function, arguments => CallTool(function, arguments.At(0))));
        }

        return root;

        ObjectInstance NewNode() => _engine.Evaluate("Object.create(null)").AsObject();
    }

    private ClrFunction Host(string name, Func<JsValue[], JsValue> body) => new(_engine, name, (_, arguments) => body(arguments));

    private JsValue CallTool(string function, JsValue input)
    {
        var json = input.IsUndefined() ? "{}" : Serialize(input, AgentScriptReasons.CallInputInvalid);
        if (Encoding.UTF8.GetByteCount(json) > _job.MaxCallInputBytes)
            throw new ScriptStoppedException(AgentScriptReasons.CallInputInvalid);

        var reply = _clock.Pause(() => _parent.Call(function, json));
        if (reply.Kind == ToolReplyKind.Value)
            return new JsonParser(_engine).Parse(reply.Payload);

        var error = _engine.Intrinsics.Error.Construct(reply.Payload);
        error.Set("code", reply.Payload);
        _toolError = error;
        _toolErrorCode = reply.Kind == ToolReplyKind.Rejected ? AgentScriptReasons.ToolRejected : AgentScriptReasons.ToolFailed;
        throw new JavaScriptException(error);
    }

    private JsValue Finish(JsValue[] arguments)
    {
        var json = arguments.At(0).IsUndefined() ? "null" : Serialize(arguments.At(0), AgentScriptReasons.OutputInvalid);
        if (Encoding.UTF8.GetByteCount(json) > _job.MaxOutputBytes)
            throw new ScriptStoppedException(AgentScriptReasons.OutputTooLarge);
        _outputJson = json;
        return JsValue.Undefined;
    }

    private string Serialize(JsValue value, string invalid)
    {
        if (value.IsPromise())
            throw new ScriptStoppedException(invalid);
        try
        {
            var serialized = new JsonSerializer(_engine).Serialize(value);
            if (!serialized.IsString())
                throw new ScriptStoppedException(invalid);
            var json = serialized.AsString();
            // The application refuses deeper nesting than the default of its own reader.
            using var _ = JsonDocument.Parse(json);
            return json;
        }
        catch (Exception ex) when (ex is JavaScriptException or JsonException)
        {
            throw new ScriptStoppedException(invalid);
        }
    }
}

internal sealed class ScriptStoppedException(string reasonCode) : Exception
{
    public string ReasonCode { get; } = reasonCode;
}
