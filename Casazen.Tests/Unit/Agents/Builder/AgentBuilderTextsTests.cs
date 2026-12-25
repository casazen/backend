using System.Collections;
using System.Globalization;
using System.Text.RegularExpressions;
using Casazen.Core.Agents.Models;
using Casazen.Infrastructure.Agents;
using Xunit;

namespace Casazen.Tests.Unit.Agents.Builder;

public partial class AgentBuilderTextsTests
{
    private static Dictionary<string, string> Texts(CultureInfo culture) => AgentBuilderTexts.Resources.GetResourceSet(culture, true, false)!
        .Cast<DictionaryEntry>().ToDictionary(entry => (string)entry.Key, entry => (string)entry.Value!, StringComparer.Ordinal);

    [Fact]
    public void Resources_HaveTheSameKeysAndTheSameFacts_InBothLanguages()
    {
        var (italian, english) = (Texts(CultureInfo.InvariantCulture), Texts(CultureInfo.GetCultureInfo("en")));

        Assert.Equal(italian.Keys.Order(StringComparer.Ordinal), english.Keys.Order(StringComparer.Ordinal));
        Assert.All(italian, text => Assert.Equal(Facts(text.Value), Facts(english[text.Key])));
        Assert.All(italian.Concat(english), text => Assert.False(string.IsNullOrWhiteSpace(text.Value), text.Key));
    }

    [Fact]
    public void Resources_HaveEveryTextTheCodeAsksFor_AndNoOther()
    {
        var texts = Texts(CultureInfo.InvariantCulture).Keys.ToHashSet(StringComparer.Ordinal);
        var sources = SourceFiles().Select(File.ReadAllText).ToList();
        var asked = sources.SelectMany(source => Asked().Matches(source).Select(match => match.Groups[1].Value)).ToHashSet(StringComparer.Ordinal);

        Assert.NotEmpty(asked);
        Assert.DoesNotContain(asked, key => !texts.Contains(key));
        Assert.DoesNotContain(texts, key => !IsBuilt(key) && !sources.Exists(source => source.Contains($"\"{key}\"", StringComparison.Ordinal)));
    }

    [Fact]
    public void Resources_HaveTheTextsWhoseKeyIsPutTogether()
    {
        var texts = Texts(CultureInfo.InvariantCulture);

        Assert.All(Enum.GetNames<AgentRequestNameKind>(), kind =>
        {
            Assert.True(texts.ContainsKey($"Which{kind}"), $"Which{kind}");
            if (kind != nameof(AgentRequestNameKind.Guest))
                Assert.True(texts.ContainsKey($"Unknown{kind}"), $"Unknown{kind}");
        });
    }

    private static bool IsBuilt(string key) => key.StartsWith("Page_", StringComparison.Ordinal) || Built().IsMatch(key);

    private static IEnumerable<string> SourceFiles()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Casazen.sln")))
            directory = directory.Parent;
        var root = directory?.FullName ?? throw new InvalidOperationException("Casazen.sln not found above the test output folder.");
        return Directory.EnumerateFiles(Path.Combine(root, "Casazen.Infrastructure", "Agents", "Services", "Builder"), "*.cs").Append(Path.Combine(root, "Casazen.Web", "Agents", "Mapping", "AgentRequestMapper.cs"));
    }

    private static IEnumerable<string> Facts(string text) => Fact().Matches(text).Select(match => match.Value).Order(StringComparer.Ordinal);

    [GeneratedRegex(@"\{\d+\}")]
    private static partial Regex Fact();

    [GeneratedRegex("AgentBuilderTexts\\.Of\\(\"(\\w+)\"")]
    private static partial Regex Asked();

    [GeneratedRegex("^(Which|Unknown|Missing)[A-Z][a-z]+$")]
    private static partial Regex Built();
}
