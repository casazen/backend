using System.Globalization;
using System.Reflection;
using System.Resources;
using System.Text.RegularExpressions;
using Casazen.Core.Agents;
using Casazen.Infrastructure.Agents;
using Casazen.Infrastructure.Agents.Services;
using Xunit;

namespace Casazen.Tests.Unit.Agents;

public partial class AgentAutomationTextsTests
{
    private static readonly IReadOnlyDictionary<string, string> Italian = TextsIn(CultureInfo.InvariantCulture);

    private static readonly IReadOnlyDictionary<string, string> English = TextsIn(CultureInfo.GetCultureInfo("en"));

    public static TheoryData<string> Codes => [.. CodesOf(typeof(AgentScriptReasons)).Concat(CodesOf(typeof(AgentWebhookReasons)))];

    [Theory]
    [MemberData(nameof(Codes))]
    public void EveryReason_HasASentenceThatStandsWithoutFacts(string code)
    {
        var key = $"AgentReason{AgentTextKeys.Pascal(code)}";

        foreach (var texts in new[] { Italian, English })
        {
            Assert.Contains(key, texts.Keys);
            Assert.DoesNotContain("{", texts.GetValueOrDefault($"{key}Short") ?? texts[key], StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Texts_InTheTwoLanguages_HaveTheSameKeysAndTheSameFacts()
    {
        Assert.Equal(Italian.Keys.Order(StringComparer.Ordinal), English.Keys.Order(StringComparer.Ordinal));
        Assert.All(Italian, text =>
        {
            Assert.False(string.IsNullOrWhiteSpace(text.Value));
            Assert.Equal(FactsOf(text.Value), FactsOf(English[text.Key]));
        });
    }

    private static List<string> FactsOf(string text) => [.. Fact().Matches(text).Select(match => match.Value).Distinct().Order(StringComparer.Ordinal)];

    private static IEnumerable<string> CodesOf(Type reasons) =>
        reasons.GetFields(BindingFlags.Public | BindingFlags.Static).Where(field => field.IsLiteral).Select(field => (string)field.GetRawConstantValue()!);

    private static IReadOnlyDictionary<string, string> TextsIn(CultureInfo culture)
    {
        var set = AgentAutomationTexts.Resources.GetResourceSet(culture, createIfNotExists: true, tryParents: false) ?? throw new MissingManifestResourceException();
        return set.Cast<System.Collections.DictionaryEntry>().ToDictionary(entry => (string)entry.Key, entry => (string)entry.Value!, StringComparer.Ordinal);
    }

    [GeneratedRegex(@"\{[A-Za-z0-9]+\}")]
    private static partial Regex Fact();
}
