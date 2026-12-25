using System.Text;
using Acornima;
using Acornima.Ast;
using Casazen.Core.Agents;

namespace Casazen.Infrastructure.Agents.Services.Scripts;

public static class AgentScriptCalls
{
    private static readonly ParserOptions Options = new() { AllowReturnOutsideFunction = true };

    /// <summary>Gives a function another name where the code calls it. A text that only looks like a call, for example in a message, stays as the person wrote it.</summary>
    /// <returns>The same code when it cannot be read: whoever checks it afterwards finds the old name.</returns>
    public static string Renamed(string code, string function, string replacement)
    {
        ArgumentNullException.ThrowIfNull(code);

        Script script;
        try
        {
            script = new Parser(Options).ParseScript(code, strict: true);
        }
        catch (ParseErrorException)
        {
            return code;
        }

        var places = new List<Acornima.Range>();
        var pending = new Stack<Node>([script]);
        while (pending.TryPop(out var node))
        {
            if (node is MemberExpression member && NameOf(member) == function)
                places.Add(member.Range);
            foreach (var child in node.ChildNodes)
                pending.Push(child);
        }

        var renamed = new StringBuilder(code);
        foreach (var place in places.OrderByDescending(place => place.Start))
            renamed.Remove(place.Start, place.End - place.Start).Insert(place.Start, $"{AgentScriptFunctions.RootObject}.{replacement}");
        return renamed.ToString();
    }

    private static string? NameOf(MemberExpression member)
    {
        var segments = new Stack<string>();
        Node at = member;
        while (at is MemberExpression { Computed: false, Property: Identifier property } outer)
        {
            segments.Push(property.Name);
            at = outer.Object;
        }

        return at is Identifier { Name: AgentScriptFunctions.RootObject } ? string.Join('.', segments) : null;
    }
}
