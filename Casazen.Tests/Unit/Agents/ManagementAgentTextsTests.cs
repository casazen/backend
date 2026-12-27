using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;
using Casazen.Core.Entities;
using Casazen.Core.Enums;
using Casazen.Core.Owners.Contracts;
using Casazen.Core.Owners.Services;
using Casazen.Core.Pricing.Contracts;
using Casazen.Infrastructure.Agents;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Infrastructure.Agents.Tools;
using Xunit;

namespace Casazen.Tests.Unit.Agents;

public partial class ManagementAgentTextsTests
{
    [Fact]
    public void Texts_HaveTheSameKeysAndTheSameFactsInBothLanguages()
    {
        var (italian, english) = (Read(CultureInfo.InvariantCulture), Read(CultureInfo.GetCultureInfo("en")));

        Assert.Equal(italian.Keys.Order(StringComparer.Ordinal), english.Keys.Order(StringComparer.Ordinal));
        Assert.All(italian, text =>
        {
            Assert.False(string.IsNullOrWhiteSpace(text.Value) || string.IsNullOrWhiteSpace(english[text.Key]), text.Key);
            if (text.Key != AmenityListKey)
                Assert.Equal(Facts(text.Value), Facts(english[text.Key]));
        });
    }

    // Each language names the services in its own list.
    private const string AmenityListKey = "AgentQuestionPropertiesUpdateAmenitiesDetail";

    [Fact]
    public void EveryAnswerOfTheTools_HasItsWords()
    {
        Type[] answers =
        [
            typeof(PricingToolCodes), typeof(CalendarRuleToolCodes), typeof(CalendarOutlookToolCodes), typeof(StayDiscountToolCodes), typeof(AccountingToolCodes), typeof(NewHouseToolCodes),
            typeof(PriceProposalErrors),
        ];
        var codes = answers
            .SelectMany(type => type.GetFields(BindingFlags.Public | BindingFlags.Static))
            .Select(field => (string)field.GetRawConstantValue()!)
            .Append(OwnerPaymentsReportRequest.InvalidCode)
            .Append(PropertyAddress.DuplicateCode);
        var texts = Read(CultureInfo.InvariantCulture);

        Assert.All(codes, code => Assert.Contains($"AgentReason{AgentTextKeys.Pascal(code)}", texts.Keys));
    }

    [Fact]
    public void EveryQuestion_HasItsWords()
    {
        var texts = Read(CultureInfo.InvariantCulture);
        string[] codes =
        [
            PricingApplyTool.Name, CalendarApplyRulesTool.Name, CalendarApplyRulesTool.FillGaps, PricingSetStayDiscountsTool.Name, PropertiesCreateTool.Name, PropertiesSetCinTool.Name,
            PropertiesSetCinTool.OtherTown, PropertiesSetCinTool.NotOnPaper, PropertiesPublishTool.Name,
            .. new[] { "description", "title", "guests", "bathrooms", "area", "price", "rooms", "amenities" }.Select(what => $"{PropertiesUpdateTool.Name}_{what}"),
        ];

        Assert.All(codes, code => Assert.Contains($"AgentQuestion{AgentTextKeys.Pascal(code)}", texts.Keys));
    }

    // Without one of its facts a sentence leaves the place to a shorter one: without a shorter one the person would read a code.
    [Fact]
    public void EveryTextWithFacts_HasAShorterOne()
    {
        var texts = Read(CultureInfo.InvariantCulture);

        Assert.Empty(texts
            .Where(text => (text.Key.StartsWith("AgentQuestion", StringComparison.Ordinal) && !text.Key.Contains("Detail", StringComparison.Ordinal)) || text.Key.StartsWith("AgentReason", StringComparison.Ordinal))
            .Where(text => !text.Key.EndsWith("Short", StringComparison.Ordinal) && !text.Key.EndsWith("Bare", StringComparison.Ordinal))
            .Where(text => Facts(text.Value).Count > 0 && !texts.ContainsKey($"{text.Key}Short"))
            .Select(text => text.Key));
    }

    [Fact]
    public void EveryServiceOfAHouse_AndEveryLineOfTheReport_HasItsName()
    {
        Assert.All(Enum.GetValues<PropertyAmenity>(), amenity => Assert.NotEmpty(ManagementAgentTexts.Get($"Amenity{amenity}", "en")));
        Assert.All(Enum.GetValues<OwnerTransferState>(), state => Assert.NotEmpty(ManagementAgentTexts.Get($"OwnerReportState{state}", "it")));
        Assert.All(Enum.GetValues<OwnerNetStatus>(), status => Assert.NotEmpty(ManagementAgentTexts.Get($"OwnerReportStatus{status}", "it")));
        Assert.All(Enum.GetValues<OwnerReportPart>(), part => Assert.NotEmpty(ManagementAgentTexts.Get($"OwnerReport{part}", "it")));
    }

    private static Dictionary<string, string> Read(CultureInfo culture) =>
        ManagementAgentTexts.Resources.GetResourceSet(culture, createIfNotExists: true, tryParents: false)!.Cast<DictionaryEntry>()
            .ToDictionary(entry => (string)entry.Key, entry => (string)entry.Value!, StringComparer.Ordinal);

    private static List<string> Facts(string text) => [.. Fact().Matches(text).Select(match => match.Value).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];

    [GeneratedRegex(@"\{[A-Za-z]+\}")]
    private static partial Regex Fact();

    [Fact]
    public void EveryAnswerOfTheCampaignTools_AndTheirQuestion_HaveTheirWords()
    {
        var texts = Read(CultureInfo.InvariantCulture);
        var codes = typeof(MarketingToolCodes).GetFields(BindingFlags.Public | BindingFlags.Static).Select(field => (string)field.GetRawConstantValue()!);

        Assert.All(codes, code => Assert.Contains($"AgentReason{AgentTextKeys.Pascal(code)}", texts.Keys));
        Assert.Contains($"AgentQuestion{AgentTextKeys.Pascal(MarketingPrepareCampaignTool.Name)}", texts.Keys);
    }
}
