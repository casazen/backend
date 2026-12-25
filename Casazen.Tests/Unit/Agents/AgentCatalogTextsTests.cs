using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Resources;
using System.Text.RegularExpressions;
using Casazen.Core.Agents;
using Casazen.Core.Cleaning;
using Casazen.Core.Cleaning.Contracts;
using Casazen.Infrastructure.Agents;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Infrastructure.Agents.Tools;
using Casazen.Infrastructure.Cleaning;
using Casazen.Infrastructure.GuestPortal;
using Xunit;

namespace Casazen.Tests.Unit.Agents;

public partial class AgentCatalogTextsTests
{
    private static readonly CultureInfo English = CultureInfo.GetCultureInfo("en");

    public static TheoryData<string> Files() => ["agents", "cleaning", "stays", "pilots", "offers"];

    [Theory]
    [MemberData(nameof(Files))]
    public void Texts_HaveTheSameKeysAndTheSameFactsInBothLanguages(string file)
    {
        var resources = file switch
        {
            "agents" => AgentCatalogTexts.Resources,
            "cleaning" => CleaningTexts.Resources,
            "stays" => AgentStayTexts.Resources,
            "pilots" => AgentPilotTexts.Resources,
            _ => GuestStayTexts.Resources,
        };
        var italian = Read(resources, CultureInfo.InvariantCulture);
        var english = Read(resources, English);

        Assert.Equal(italian.Keys.Order(StringComparer.Ordinal), english.Keys.Order(StringComparer.Ordinal));
        Assert.All(italian, text =>
        {
            Assert.False(string.IsNullOrWhiteSpace(text.Value), text.Key);
            Assert.False(string.IsNullOrWhiteSpace(english[text.Key]), text.Key);
            Assert.Equal(Facts(text.Value), Facts(english[text.Key]));
        });
    }

    // A code a tool or a control answers with is what a person reads in the history: it never comes out as a code.
    [Fact]
    public void EveryCodeOfATool_HasAReason()
    {
        var codes = new[] { typeof(CleaningToolCodes), typeof(CleaningCaseCodes), typeof(StayToolCodes), typeof(GuestToolCodes), typeof(NewStayCodes), typeof(GuideToolCodes) }
            .SelectMany(type => type.GetFields(BindingFlags.Public | BindingFlags.Static))
            .Select(field => (string)field.GetRawConstantValue()!)
            .Append(BookingCleaningAssignRules.BookingNotFound)
            .Append(BookingCleaningAssignRules.StayNotDue)
            .Concat(
            [
                GuestReplyGuard.Invalid, GuestReplyGuard.Contacts, GuestReplyGuard.Secret, GuestReplyGuard.Amount, GuestReplyGuard.Hour, GuestReplyGuard.Date, GuestReplyGuard.Number,
                GuestReplyGuard.Promise, GuestReplyGuard.Unsupported,
            ]);

        foreach (var code in codes)
        {
            var key = $"AgentReason{AgentTextKeys.Pascal(code)}";
            foreach (var language in new[] { "it", "en" })
                Assert.False(string.IsNullOrWhiteSpace(AgentParts.Text(key, language)), $"{code} has no words in {language}: {key}.");
        }
    }

    // A question names facts that can be missing: a shorter one has to be there, or the person would read the code of the question.
    [Fact]
    public void EveryQuestionWithFacts_HasAShorterOne()
    {
        var texts = Read(AgentCatalogTexts.Resources, CultureInfo.InvariantCulture).Concat(Read(AgentStayTexts.Resources, CultureInfo.InvariantCulture)).ToDictionary(StringComparer.Ordinal);
        var alone = texts
            .Where(text => text.Key.StartsWith("AgentQuestion", StringComparison.Ordinal) && !text.Key.Contains("Detail", StringComparison.Ordinal) && !text.Key.EndsWith("Short", StringComparison.Ordinal))
            .Where(text => Facts(text.Value).Count > 0 && !texts.ContainsKey(text.Key + "Short"))
            .Select(text => text.Key);

        Assert.Empty(alone);
    }

    [Theory]
    [InlineData(HouseNotice.Ready, "it", "15:00")]
    [InlineData(HouseNotice.Late, "en", "16:30")]
    public void HouseNotice_SaysTheHour(HouseNotice notice, string language, string time)
    {
        var text = CleaningTexts.HouseNotice(notice, time, language);

        Assert.Contains(time, text, StringComparison.Ordinal);
        Assert.DoesNotContain("{", text, StringComparison.Ordinal);
    }

    private static Dictionary<string, string> Read(ResourceManager resources, CultureInfo culture) =>
        resources.GetResourceSet(culture, createIfNotExists: true, tryParents: false)!.Cast<DictionaryEntry>().ToDictionary(entry => (string)entry.Key, entry => (string)entry.Value!, StringComparer.Ordinal);

    private static List<string> Facts(string text) => [.. Fact().Matches(text).Select(match => match.Value).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];

    [GeneratedRegex(@"\{[A-Za-z0-9]+\}")]
    private static partial Regex Fact();
}
