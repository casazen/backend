using System.Globalization;
using Acornima;
using Acornima.Ast;

namespace Casazen.Infrastructure.Agents.Services.Scripts;

/// <summary>The numbers and the words written in a script: an amount or a recipient that was not there before is a decision, not an adaptation.</summary>
public static class AgentScriptConstants
{
    private static readonly ParserOptions Options = new() { AllowReturnOutsideFunction = true };

    /// <exception cref="ParseErrorException">The code is not a script.</exception>
    public static IReadOnlySet<string> Of(string code)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<Node>([new Parser(Options).ParseScript(code, strict: true)]);
        while (pending.TryPop(out var node))
        {
            switch (node)
            {
                case StringLiteral text:
                    found.Add(text.Value);
                    break;
                case NumericLiteral number:
                    found.Add(number.Value.ToString("R", CultureInfo.InvariantCulture));
                    break;
                case TemplateElement part when part.Value.Cooked is { Length: > 0 } text:
                    found.Add(text);
                    break;
                case Literal other:
                    found.Add(other.Raw);
                    break;
            }

            foreach (var child in node.ChildNodes)
                pending.Push(child);
        }

        return found;
    }
}
