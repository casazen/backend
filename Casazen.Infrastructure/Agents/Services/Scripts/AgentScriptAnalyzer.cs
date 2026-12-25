using System.Text;
using Acornima;
using Acornima.Ast;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Options;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Agents.Services.Scripts;

// Reads the script without running it, with the same parser the isolated process uses. A problem is a stable code, with a name and a line when
// they help: "global.unknown:fetch@3". The analysis helps the author of the script; what a script can really do is decided by the isolated process.
public sealed class AgentScriptAnalyzer(IOptions<AgentScriptOptions> options) : IAgentScriptAnalyzer
{
    public const string TooLarge = "code.too_large";
    public const string Empty = "code.empty";
    public const string TooNested = "code.too_nested";
    public const string Syntax = "code.syntax";
    public const string FunctionsInvalid = "functions.invalid";
    public const string FunctionNotDeclared = "function.not_declared";
    public const string OneInputOnly = "function.one_input_only";
    public const string IndirectUse = "casazen.indirect_use";
    public const string GlobalUnknown = "global.unknown";
    public const string GlobalForbidden = "global.forbidden";
    public const string PropertyForbidden = "property.forbidden";
    public const string AsyncForbidden = "async.forbidden";
    public const string ImportForbidden = "import.forbidden";
    public const string DebuggerForbidden = "debugger.forbidden";
    public const string InfiniteLoop = "loop.infinite";

    private const int MaxDepth = 400;
    private const int MaxProblems = 50;

    private static readonly ParserOptions Options = new() { AllowReturnOutsideFunction = true };

    private static readonly HashSet<string> KnownGlobals = new(StringComparer.Ordinal)
    {
        "input", "undefined", "NaN", "Infinity", "Object", "Array", "String", "Number", "Boolean", "BigInt", "Symbol", "Math", "JSON", "Date", "RegExp",
        "Map", "Set", "WeakMap", "WeakSet", "Error", "TypeError", "RangeError", "SyntaxError", "ReferenceError", "EvalError", "URIError",
        "parseInt", "parseFloat", "isNaN", "isFinite", "encodeURIComponent", "decodeURIComponent", "encodeURI", "decodeURI",
    };

    private static readonly HashSet<string> ForbiddenGlobals = new(StringComparer.Ordinal)
    {
        "eval", "Function", "globalThis", "window", "self", "global", "process", "require", "module", "exports", "Proxy", "Reflect", "ShadowRealm",
        "Atomics", "SharedArrayBuffer", "WebAssembly", "System", "importNamespace", "clrHelper", "Intl", "Promise", "arguments",
    };

    private static readonly HashSet<string> ForbiddenProperties = new(StringComparer.Ordinal)
    {
        "constructor", "prototype", "__proto__", "__defineGetter__", "__defineSetter__", "__lookupGetter__", "__lookupSetter__", "setPrototypeOf",
        "getPrototypeOf", "callee", "caller", "toLocaleString", "toLocaleDateString", "toLocaleTimeString",
    };

    private readonly int _maxCodeBytes = options.Value.MaxCodeBytes;

    public AgentScriptAnalysis Analyze(string code, IReadOnlyList<string> allowedFunctions)
    {
        ArgumentNullException.ThrowIfNull(code);
        ArgumentNullException.ThrowIfNull(allowedFunctions);

        if (string.IsNullOrWhiteSpace(code))
            return Refused(Empty);
        if (Encoding.UTF8.GetByteCount(code) > _maxCodeBytes)
            return Refused(TooLarge);
        if (AgentScriptFunctions.ByJavaScriptName(allowedFunctions) is not { } declared)
            return Refused(FunctionsInvalid);

        Script script;
        try
        {
            script = new Parser(Options).ParseScript(code, strict: true);
        }
        catch (ParseErrorException ex)
        {
            return Refused($"{Syntax}@{ex.LineNumber}");
        }
        catch (InsufficientExecutionStackException)
        {
            return Refused(TooNested);
        }

        return ReadNodes(script) is { } nodes ? new Review(declared).Read(nodes) : Refused(TooNested);
    }

    private static AgentScriptAnalysis Refused(string problem) => new(false, [], [problem]);

    // Never recursive: this runs in the application, and a script nested deep enough would end its process.
    private static List<Visit>? ReadNodes(Node root)
    {
        var nodes = new List<Visit>();
        var pending = new Stack<Visit>([new Visit(root, null, 0)]);
        while (pending.TryPop(out var visit))
        {
            if (visit.Depth > MaxDepth)
                return null;
            nodes.Add(visit);
            foreach (var child in visit.Node.ChildNodes)
                pending.Push(new Visit(child, visit, visit.Depth + 1));
        }

        return nodes;
    }

    private sealed record Visit(Node Node, Visit? Parent, int Depth);

    private sealed class Review(IReadOnlyDictionary<string, string> declaredFunctions)
    {
        private readonly HashSet<string> _names = new(StringComparer.Ordinal);
        private readonly HashSet<string> _changedNames = new(StringComparer.Ordinal);
        private readonly HashSet<Node> _calledRoots = new(ReferenceEqualityComparer.Instance);
        private readonly SortedSet<string> _used = new(StringComparer.Ordinal);
        private readonly List<(int Line, string Text)> _problems = [];

        public AgentScriptAnalysis Read(List<Visit> nodes)
        {
            foreach (var visit in nodes)
                CollectNames(visit.Node);
            foreach (var visit in nodes)
            {
                CheckCall(visit.Node);
                CheckStatement(visit.Node);
                CheckProperty(visit.Node);
            }

            foreach (var visit in nodes)
                CheckReference(visit);

            var problems = _problems.OrderBy(problem => problem.Line).Select(problem => $"{problem.Text}@{problem.Line}")
                .Distinct(StringComparer.Ordinal).Take(MaxProblems).ToList();
            return new AgentScriptAnalysis(problems.Count == 0, [.. _used], problems);
        }

        private void Report(Node node, string code, string? name = null) =>
            _problems.Add((node.Location.Start.Line, name is null ? code : $"{code}:{name}"));

        private void CollectNames(Node node)
        {
            switch (node)
            {
                case VariableDeclarator declarator:
                    Bind(declarator.Id, _names);
                    break;
                case IFunction function:
                    if (function.Id is { } functionName)
                        _names.Add(functionName.Name);
                    foreach (var parameter in function.Params)
                        Bind(parameter, _names);
                    break;
                case IClass { Id: { } className }:
                    _names.Add(className.Name);
                    break;
                case CatchClause { Param: { } parameter }:
                    Bind(parameter, _names);
                    break;
                case AssignmentExpression assignment:
                    Bind(assignment.Left, _changedNames);
                    break;
                case UpdateExpression update:
                    Bind(update.Argument, _changedNames);
                    break;
                case ForInStatement loop:
                    Bind(loop.Left, _changedNames);
                    break;
                case ForOfStatement loop:
                    Bind(loop.Left, _changedNames);
                    break;
            }
        }

        private static void Bind(Node pattern, HashSet<string> names)
        {
            var pending = new Stack<Node>([pattern]);
            while (pending.TryPop(out var node))
            {
                switch (node)
                {
                    case Identifier identifier:
                        names.Add(identifier.Name);
                        break;
                    case VariableDeclaration declaration:
                        foreach (var declarator in declaration.Declarations)
                            pending.Push(declarator.Id);
                        break;
                    case ObjectPattern value:
                        foreach (var property in value.Properties)
                            pending.Push(property is Property { Value: var target } ? target : property);
                        break;
                    case ArrayPattern value:
                        foreach (var element in value.Elements)
                        {
                            if (element is not null)
                                pending.Push(element);
                        }

                        break;
                    case AssignmentPattern value:
                        pending.Push(value.Left);
                        break;
                    case RestElement value:
                        pending.Push(value.Argument);
                        break;
                }
            }
        }

        private void CheckCall(Node node)
        {
            if (node is not CallExpression call)
                return;
            var segments = new Stack<string>();
            Node callee = call.Callee;
            while (callee is MemberExpression { Computed: false, Property: Identifier property } member)
            {
                segments.Push(property.Name);
                callee = member.Object;
            }

            if (callee is not Identifier { Name: AgentScriptFunctions.RootObject } root || segments.Count == 0)
                return;
            _calledRoots.Add(root);
            var name = string.Join('.', segments);
            if (declaredFunctions.TryGetValue(name, out var tool))
                _used.Add(tool);
            else
                Report(call, FunctionNotDeclared, name);
            if (call.Arguments.Count > 1)
                Report(call, OneInputOnly, name);
        }

        private void CheckStatement(Node node)
        {
            switch (node)
            {
                case ImportExpression or MetaProperty { Meta.Name: "import" }:
                    Report(node, ImportForbidden);
                    break;
                case DebuggerStatement:
                    Report(node, DebuggerForbidden);
                    break;
                case AwaitExpression or IFunction { Async: true } or ForOfStatement { Await: true }:
                    Report(node, AsyncForbidden);
                    break;
                case WhileStatement loop when IsConstantlyTrue(loop.Test) && !HasExit(loop.Body):
                case DoWhileStatement repeat when IsConstantlyTrue(repeat.Test) && !HasExit(repeat.Body):
                case ForStatement counter when (IsConstantlyTrue(counter.Test) || MovesAway(counter)) && !HasExit(counter.Body):
                    Report(node, InfiniteLoop);
                    break;
            }
        }

        private void CheckProperty(Node node)
        {
            var (key, computed) = node switch
            {
                MemberExpression member => (member.Property, member.Computed),
                IProperty property => (property.Key, property.Computed),
                _ => (null, false),
            };
            var name = key switch
            {
                Identifier identifier when !computed => identifier.Name,
                StringLiteral literal => literal.Value,
                TemplateLiteral { Expressions.Count: 0 } template => template.Quasis[0].Value.Cooked,
                _ => null,
            };
            // The constructor of a class is a definition, not a way to reach the one of a built-in object.
            if (name is not null && ForbiddenProperties.Contains(name) && node is not MethodDefinition { Kind: PropertyKind.Constructor })
                Report(node, PropertyForbidden, name);
        }

        private void CheckReference(Visit visit)
        {
            if (visit.Node is not Identifier identifier || IsOnlyAName(identifier, visit.Parent?.Node))
                return;
            var name = identifier.Name;
            if (name == AgentScriptFunctions.RootObject)
            {
                if (!_calledRoots.Contains(identifier))
                    Report(identifier, IndirectUse);
            }
            else if (ForbiddenGlobals.Contains(name))
            {
                Report(identifier, GlobalForbidden, name);
            }
            else if (!KnownGlobals.Contains(name) && !_names.Contains(name))
            {
                Report(identifier, GlobalUnknown, name);
            }
        }

        private static bool IsOnlyAName(Identifier identifier, Node? parent) => parent switch
        {
            MemberExpression { Computed: false } member => ReferenceEquals(member.Property, identifier),
            // In { total } the same name is both the key and the value that is read.
            Property { Computed: false } property => ReferenceEquals(property.Key, identifier) && !ReferenceEquals(property.Value, identifier),
            IProperty { Computed: false } property => ReferenceEquals(property.Key, identifier),
            LabeledStatement label => ReferenceEquals(label.Label, identifier),
            BreakStatement or ContinueStatement or MetaProperty => true,
            _ => false,
        };

        // A condition made only of fixed values never changes: the loop does not start or does not end.
        private bool IsConstantlyTrue(Node? test)
        {
            if (test is null)
                return true;
            var pending = new Stack<Node>([test]);
            while (pending.TryPop(out var node))
            {
                switch (node)
                {
                    case BooleanLiteral { Value: false } when ReferenceEquals(node, test):
                    case NumericLiteral { Value: 0 } when ReferenceEquals(node, test):
                    case NullLiteral when ReferenceEquals(node, test):
                        return false;
                    case Literal:
                        break;
                    case Identifier identifier when _names.Contains(identifier.Name) && !_changedNames.Contains(identifier.Name):
                        break;
                    case BinaryExpression or NonUpdateUnaryExpression:
                        foreach (var child in node.ChildNodes)
                            pending.Push(child);
                        break;
                    default:
                        return false;
                }
            }

            return true;
        }

        private static bool MovesAway(ForStatement loop)
        {
            if (loop is not { Test: BinaryExpression { Left: Identifier counter } test, Update: UpdateExpression { Argument: Identifier moved } update }
                || counter.Name != moved.Name)
                return false;
            var wrong = test.Operator switch
            {
                Operator.LessThan or Operator.LessThanOrEqual => Operator.Decrement,
                Operator.GreaterThan or Operator.GreaterThanOrEqual => Operator.Increment,
                _ => Operator.Unknown,
            };
            return update.Operator == wrong && !Changes(loop.Body, counter.Name);
        }

        private static bool Changes(Node body, string name)
        {
            var changed = new HashSet<string>(StringComparer.Ordinal);
            foreach (var node in Descendants(body))
            {
                if (node is AssignmentExpression assignment)
                    Bind(assignment.Left, changed);
                else if (node is UpdateExpression update)
                    Bind(update.Argument, changed);
            }

            return changed.Contains(name);
        }

        private static bool HasExit(Node body)
        {
            var pending = new Stack<(Node Node, bool Inner)>([(body, false)]);
            while (pending.TryPop(out var item))
            {
                switch (item.Node)
                {
                    case ReturnStatement or ThrowStatement:
                    case BreakStatement { Label: not null }:
                    case BreakStatement when !item.Inner:
                        return true;
                    case IFunction or IClass:
                        continue;
                }

                var inner = item.Inner || item.Node is WhileStatement or DoWhileStatement or ForStatement or ForInStatement or ForOfStatement or SwitchStatement;
                foreach (var child in item.Node.ChildNodes)
                    pending.Push((child, inner));
            }

            return false;
        }

        private static IEnumerable<Node> Descendants(Node root)
        {
            var pending = new Stack<Node>([root]);
            while (pending.TryPop(out var node))
            {
                yield return node;
                foreach (var child in node.ChildNodes)
                    pending.Push(child);
            }
        }
    }
}
