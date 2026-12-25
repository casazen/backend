using System.Text.Json;
using System.Text.RegularExpressions;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Infrastructure.Agents.Services.Outside;
using Casazen.Web.Agents.Mcp;
using Xunit;

namespace Casazen.Tests.Unit.Agents.Mcp;

public partial class AgentOutsideTextsTests
{
    public static TheoryData<string> Writes() => [.. AgentParts.Tools.Where(tool => tool.Effect != AgentToolEffect.Read).Select(tool => tool.Name).Distinct(StringComparer.Ordinal)];

    // Who says yes reads every value that will be used: a field with no name of its own would come out as a word of the code.
    [Theory]
    [MemberData(nameof(Writes))]
    public void EveryFieldOfAWrite_HasANameInBothLanguages(string name)
    {
        foreach (var tool in AgentParts.Tools.Where(tool => tool.Name == name))
        {
            using var schema = JsonDocument.Parse(tool.InputSchema);
            var missing = Keys(schema.RootElement, null)
                .Distinct(StringComparer.Ordinal)
                .Where(key => new[] { "it", "en" }.Any(language => string.IsNullOrWhiteSpace(AgentParts.Text(key, language))))
                .ToList();

            Assert.True(missing.Count == 0, $"{name}: add to AgentConnectionTexts, in both languages, {string.Join(", ", missing)}.");
        }
    }

    [Fact]
    public void EveryCode_HasAReasonInBothLanguages()
    {
        foreach (var key in AgentOutsideCodes.All.Select(code => $"AgentReason{AgentTextKeys.Pascal(code)}").Append("AgentOutsideAskedBy").Append($"AgentTool{AgentTextKeys.Pascal(AgentMcpTools.StatusTool)}"))
            Assert.All(new[] { "it", "en" }, language => Assert.False(string.IsNullOrWhiteSpace(AgentParts.Text(key, language)), key));
    }

    [Fact]
    public void Names_AreAcceptedByTheAssistants_AndNeverTheSame()
    {
        var names = AgentParts.Tools.Select(tool => tool.Name).Distinct(StringComparer.Ordinal).Select(AgentOutsideTools.NameOf).Append(AgentMcpTools.StatusTool).ToList();

        Assert.All(names, name => Assert.Matches(ToolName(), name));
        Assert.Equal(names.Count, names.Distinct(StringComparer.Ordinal).Count());
    }

    private static IEnumerable<string> Keys(JsonElement schema, string? field)
    {
        if (schema.TryGetProperty("enum", out var values) && field is not null)
        {
            foreach (var value in values.EnumerateArray().Where(value => value.ValueKind == JsonValueKind.String))
                yield return AgentOutsideWords.LabelKeyOf(field, value.GetString());
        }

        if (schema.TryGetProperty("items", out var items))
        {
            foreach (var key in Keys(items, field))
                yield return key;
        }

        if (!schema.TryGetProperty("properties", out var properties))
            yield break;

        foreach (var property in properties.EnumerateObject())
        {
            yield return AgentOutsideWords.LabelKeyOf(property.Name);
            foreach (var key in Keys(property.Value, property.Name))
                yield return key;
        }
    }

    [GeneratedRegex("^[a-zA-Z0-9_-]{1,64}$")]
    private static partial Regex ToolName();
}
