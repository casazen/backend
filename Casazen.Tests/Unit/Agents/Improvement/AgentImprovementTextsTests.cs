using System.Collections;
using System.Globalization;
using System.Resources;
using System.Text.RegularExpressions;
using Casazen.Core.Agents.Enums;
using Casazen.Infrastructure.Agents;
using Xunit;

namespace Casazen.Tests.Unit.Agents.Improvement;

public partial class AgentImprovementTextsTests
{
    [Fact]
    public void Texts_InTheTwoLanguages_HaveTheSameKeysAndTheSameFacts()
    {
        var (italian, english) = (TextsIn(CultureInfo.InvariantCulture), TextsIn(CultureInfo.GetCultureInfo("en")));

        Assert.Equal(italian.Keys.Order(StringComparer.Ordinal), english.Keys.Order(StringComparer.Ordinal));
        Assert.All(italian, text => Assert.Equal(FactsOf(text.Value), FactsOf(english[text.Key])));
    }

    [Theory]
    [InlineData(AgentStepOutcome.Ok)]
    [InlineData(AgentStepOutcome.Rejected)]
    [InlineData(AgentStepOutcome.Failed)]
    [InlineData(AgentStepOutcome.Skipped)]
    public void Conditions_OnHowAStepEnded_HaveTheirWords(AgentStepOutcome outcome)
    {
        Assert.NotNull(AgentImprovementTexts.Find($"AgentWhen{outcome}", CultureInfo.GetCultureInfo("it"), "x"));
        Assert.NotNull(AgentImprovementTexts.Find($"AgentWhenNot{outcome}", CultureInfo.GetCultureInfo("it"), "x"));
    }

    private static List<string> FactsOf(string text) => [.. Fact().Matches(text).Select(match => match.Value).Distinct().Order(StringComparer.Ordinal)];

    private static Dictionary<string, string> TextsIn(CultureInfo culture) =>
        (AgentImprovementTexts.Resources.GetResourceSet(culture, createIfNotExists: true, tryParents: false) ?? throw new MissingManifestResourceException())
        .Cast<DictionaryEntry>().ToDictionary(entry => (string)entry.Key, entry => (string)entry.Value!, StringComparer.Ordinal);

    [GeneratedRegex(@"\{\d\}")]
    private static partial Regex Fact();
}
