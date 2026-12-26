using System.Text.Json;
using System.Text.RegularExpressions;
using Casazen.Core.Agents.Contracts;
using Xunit;

namespace Casazen.Tests.Integration.Agents;

/// <summary>Who writes a script reads only the outline: a member it promises and the function does not give breaks every script that trusts it.</summary>
internal static partial class ToolOutline
{
    private sealed record Shape(bool IsList, Dictionary<string, (bool MayMiss, Shape? Inside)> Members);

    public static void AssertHolds(AgentToolDescriptor tool, JsonElement output)
    {
        Assert.NotNull(tool.Gives);
        var tokens = new Queue<string>(Token().Matches(tool.Gives).Select(match => match.Value));
        var shape = Read(tokens);
        Assert.Empty(tokens);
        Compare(tool.Name, shape, output);
    }

    private static Shape Read(Queue<string> tokens)
    {
        var isList = tokens.Peek() == "[";
        if (isList)
            tokens.Dequeue();

        Assert.Equal("{", tokens.Dequeue());
        var members = new Dictionary<string, (bool, Shape?)>(StringComparer.Ordinal);
        while (tokens.Peek() != "}")
        {
            var name = tokens.Dequeue();
            Shape? inside = null;
            if (tokens.Peek() == ":")
            {
                tokens.Dequeue();
                if (tokens.Peek() is "[" or "{")
                    inside = Read(tokens);
                else
                    tokens.Dequeue();
            }

            members.Add(name.TrimEnd('?'), (name.EndsWith('?'), inside));
            if (tokens.Peek() == ",")
                tokens.Dequeue();
        }

        tokens.Dequeue();
        if (isList)
            Assert.Equal("]", tokens.Dequeue());
        return new Shape(isList, members);
    }

    private static void Compare(string path, Shape shape, JsonElement value)
    {
        if (shape.IsList)
        {
            Assert.True(value.ValueKind == JsonValueKind.Array, $"{path} is not a list");
            foreach (var item in value.EnumerateArray())
                Compare($"{path}[]", shape with { IsList = false }, item);
            return;
        }

        Assert.True(value.ValueKind == JsonValueKind.Object, $"{path} is not an object");
        foreach (var (name, (mayMiss, inside)) in shape.Members)
        {
            var isThere = value.TryGetProperty(name, out var member);
            Assert.True(isThere || mayMiss, $"{path}.{name} is missing in {value.GetRawText()}");
            if (isThere && inside is not null)
                Compare($"{path}.{name}", inside, member);
        }
    }

    // The words after a colon say how a value is written, like «yyyy-MM-dd», «HH:mm» or «one|two».
    [GeneratedRegex(@"(?<=: )[^\[\]{},\s]+|\w+\??|[\[\]{}:,]", RegexOptions.CultureInvariant)]
    private static partial Regex Token();
}
