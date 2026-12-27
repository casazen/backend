using System.Globalization;
using System.Reflection;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Infrastructure.Agents;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Infrastructure.Agents.Tools;
using Casazen.Web.Agents.Mapping;
using Casazen.Web.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Xunit;

namespace Casazen.Tests.Unit.Agents;

public class AgentTextsTests
{
    private static readonly IStringLocalizer<SharedResources> Localizer =
        new ServiceCollection().AddLogging().AddLocalization().BuildServiceProvider().GetRequiredService<IStringLocalizer<SharedResources>>();

    private static readonly AgentTexts Texts = new(Localizer);

    private static readonly AgentTexts WithCatalog = new(Localizer, [new AgentTextSource(AgentCatalogTexts.Resources)]);

    public static TheoryData<string> Codes => new(
        typeof(AgentReasons).GetFields(BindingFlags.Public | BindingFlags.Static).Where(constant => constant.IsLiteral).Select(constant => (string)constant.GetRawConstantValue()!));

    [Theory]
    [MemberData(nameof(Codes))]
    public void EveryReason_HasItsWordsInBothLanguages(string code)
    {
        var key = "AgentReason" + string.Concat(code.Split('.', '_').Select(part => char.ToUpperInvariant(part[0]) + part[1..]));

        var italian = In("it", () => Localizer[key]);
        var english = In("en", () => Localizer[key]);

        Assert.False(italian.ResourceNotFound, key);
        Assert.False(english.ResourceNotFound, key);
        Assert.NotEqual(italian.Value, english.Value);
        Assert.DoesNotContain("{", In("it", () => Texts.Reason(code, AgentStepOutcome.Ok, null)), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(SupplierAcceptOfferTool.Name, "Accetto la proposta di Pulizie Splendor per il 22 dicembre alle 11:00?")]
    [InlineData(AgentReasons.ToolAmountOverLimit, "Pulizie Splendor chiede 120 €. Il tuo limite è 100 €")]
    [InlineData(AgentReasons.ConfirmSimulated, "Qui il flusso chiederebbe a te")]
    [InlineData("function.without_words", "Qui il flusso chiederebbe a te")]
    public void Asked_InATrial_SaysTheQuestionThePersonWouldRead(string code, string expected)
    {
        var facts = new Dictionary<string, string> { ["who"] = "Pulizie Splendor", ["day"] = "22 dicembre", ["time"] = "11:00", ["amount"] = "120 €", ["limit"] = "100 €" };

        Assert.Equal(expected, In("it", () => WithCatalog.Asked(code, facts)));
    }

    [Fact]
    public void Reason_FactMissing_UsesTheTextWithoutIt()
    {
        var with = In("it", () => Texts.Reason(AgentReasons.LimitedByPerson, AgentStepOutcome.Ok, new Dictionary<string, string> { ["amount"] = "70 €" }));
        var without = In("it", () => Texts.Reason(AgentReasons.LimitedByPerson, AgentStepOutcome.Ok, null));

        Assert.Contains("70 €", with, StringComparison.Ordinal);
        Assert.DoesNotContain("{", without, StringComparison.Ordinal);
        Assert.NotEqual(with, without);
    }

    [Fact]
    public void Question_OverTheLimit_NamesTheAmountAndItsOptions()
    {
        var question = new AgentQuestion(
            AgentReasons.ToolAmountOverLimit, new Dictionary<string, string> { ["who"] = "Rossi", ["amount"] = "90 €", ["limit"] = "60 €" },
            [new AgentQuestionOption(AgentAnswerOptions.Approve, Primary: true), new AgentQuestionOption(AgentAnswerOptions.Reject)]);

        var text = Texts.Question(question, CultureInfo.GetCultureInfo("it"));

        Assert.Contains("90 €", $"{text.Title} {text.Detail}", StringComparison.Ordinal);
        Assert.Equal([AgentAnswerOptions.Approve, AgentAnswerOptions.Reject], text.Options.Keys.Order());
        Assert.All(text.Options.Values, label => Assert.False(string.IsNullOrWhiteSpace(label)));
    }

    // Over the limit there is one question for the two things to know: who is paid by card, and that the price is higher than the limit.
    [Theory]
    [InlineData("it", "carta")]
    [InlineData("en", "card")]
    public void Question_AboutTheCard_SaysThePriceAndTheLimitWhenItIsOver(string language, string card)
    {
        AgentQuestionText Of(params (string Name, string Value)[] facts) => WithCatalog.Question(
            new AgentQuestion(CleaningToolCodes.ChargesCard, facts.Append(("who", "Rossi")).ToDictionary(fact => fact.Item1, fact => fact.Item2), [new AgentQuestionOption(AgentAnswerOptions.Approve, Primary: true)]),
            CultureInfo.GetCultureInfo(language));

        var over = Of(("amount", "75 €"), ("limit", "60 €"));
        var within = Of(("amount", "50 €"));
        var unknown = Of();

        Assert.Contains(card, $"{over.Title} {over.Detail}", StringComparison.OrdinalIgnoreCase);
        Assert.Contains("75 €", over.Detail, StringComparison.Ordinal);
        Assert.Contains("60 €", over.Detail, StringComparison.Ordinal);
        Assert.Contains("50 €", within.Detail, StringComparison.Ordinal);
        Assert.All([over, within, unknown], text => Assert.DoesNotContain("{", $"{text.Title} {text.Detail}", StringComparison.Ordinal));
        Assert.False(string.IsNullOrWhiteSpace(unknown.Detail));
    }

    [Fact]
    public void Question_WrittenByTheAuthor_KeepsTheirWords()
    {
        var question = new AgentQuestion(AgentReasons.ConfirmStep, new Dictionary<string, string>(), [new AgentQuestionOption(AgentAnswerOptions.Approve)]) { Title = "Avviso l'ospite {ora}?" };

        Assert.Equal("Avviso l'ospite {ora}?", Texts.Question(question).Title);
    }

    [Theory]
    [InlineData("it")]
    [InlineData("en")]
    public void Triggers_AreSentences(string language)
    {
        AgentFlowTrigger[] triggers =
        [
            new() { Kind = AgentTriggerKind.Event, Event = "checkoutOccurred" },
            new() { Kind = AgentTriggerKind.Event, Event = "beforeCheckin", OffsetHours = 48 },
            new() { Kind = AgentTriggerKind.Event, Event = "beforeCheckin", OffsetHours = 3 },
            new() { Kind = AgentTriggerKind.Schedule, Time = "08:00" },
            new() { Kind = AgentTriggerKind.Schedule, Time = "08:30", Days = [1, 3, 7] },
            new() { Kind = AgentTriggerKind.Request },
        ];

        var labels = In(language, () => triggers.Select(Texts.Trigger).ToList());

        Assert.Equal(labels.Count, labels.Distinct().Count());
        Assert.All(labels, label => Assert.DoesNotContain("{", label, StringComparison.Ordinal));
        Assert.All(labels, label => Assert.DoesNotContain("Agent", label, StringComparison.Ordinal));
    }

    private static T In<T>(string language, Func<T> read)
    {
        var before = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);
        try
        {
            return read();
        }
        finally
        {
            CultureInfo.CurrentUICulture = before;
        }
    }
}
