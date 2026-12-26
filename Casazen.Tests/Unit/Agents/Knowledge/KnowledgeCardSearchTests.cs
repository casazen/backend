using System.Globalization;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Models;
using Casazen.Core.Services;
using Casazen.Infrastructure.Agents.Services.Builder;
using Casazen.Infrastructure.Agents.Services.Evaluations;
using Casazen.Infrastructure.Agents.Services.Knowledge;
using Casazen.Tests.Unit.Agents.Builder;
using Xunit;

namespace Casazen.Tests.Unit.Agents.Knowledge;

public class KnowledgeCardSearchTests
{
    private const string Title = "What CasaZen learned from requests like this";

    private static readonly BuilderShortlist Near = new(BuilderWholeCatalog.Skilled);

    public static IEnumerable<object[]> Taught => KnowledgeLibrary.Cases.Where(known => known.Card is not null && known.Split == KnowledgeCase.Train).Select(known => new object[] { known.Text, known.Card! });

    [Theory]
    [MemberData(nameof(Taught))]
    public void Cards_AreFoundByTheWordsOfTheirCases(string words, string card) => Assert.Contains(card, Near.Cards(words).Select(found => found.Key));

    [Theory]
    [InlineData("Quanto fa due più due?")]
    [InlineData("fammi vedere chi arriva domani")]
    [InlineData("")]
    public void Cards_AboutSomethingElse_AreNotGiven(string words) => Assert.Empty(Near.Cards(words));

    [Fact]
    public void Cards_WhoseFunctionIsNotThere_AreNotGiven()
    {
        var without = BuilderCatalog.WithRecipes(BuilderWholeCatalog.Abilities with { Tools = [.. BuilderWholeCatalog.Tools.Where(tool => tool.Name != "supplier.remind")] }, "it");

        Assert.DoesNotContain(without.Cards, card => card.Key == "fornitori.silenzio");
    }

    [Fact]
    public void Prompts_WithoutTheSkill_HaveNoCards()
    {
        var context = Context("Se la sera il fornitore non risponde mandagli un promemoria", BuilderWholeCatalog.Abilities);

        Assert.DoesNotContain(Title, BuilderPrompts.Understand(context, mayAsk: true), StringComparison.Ordinal);
        Assert.DoesNotContain(Title, Compose(context), StringComparison.Ordinal);
    }

    [Fact]
    public void Prompts_WithACard_NeverHaveTheWordsItIsFoundBy()
    {
        foreach (var card in KnowledgeLibrary.Cards)
        {
            var context = Context(card.Says[0], BuilderWholeCatalog.Skilled);
            var texts = new[] { BuilderPrompts.Understand(context, mayAsk: true), Compose(context) };

            Assert.Contains(card.Key, Near.Cards(card.Says[0]).Select(found => found.Key));
            Assert.Contains(card.When.TrimEnd('.'), texts[0], StringComparison.Ordinal);
            Assert.All(texts, text => Assert.All(card.Says, said => Assert.DoesNotContain(said, text.Replace(context.Said, string.Empty, StringComparison.Ordinal), StringComparison.Ordinal)));
        }
    }

    [Fact]
    public void Card_WithARecipe_LeadsToItsKey_AndToTheReadyFlow()
    {
        var context = Context("Se la sera il fornitore non risponde mandagli un promemoria", BuilderWholeCatalog.Skilled);

        Assert.Contains("ready: silent-suppliers", BuilderPrompts.Understand(context, mayAsk: true), StringComparison.Ordinal);
        Assert.Contains("silent-suppliers", Near.Ready(context.Said).Select(flow => flow.Key));
    }

    [Fact]
    public async Task Prompts_WithTwoOfTheLongestCards_StayUnderTheirCeilings()
    {
        const string Words = "Quando piove chiama il giardiniere";
        var cards = Enumerable.Range(1, 3).Select(number => new KnowledgeCard
        {
            Key = string.Create(CultureInfo.InvariantCulture, $"prova.{number}"),
            Area = "prova",
            Says = [Words, "chiama il giardiniere", "se piove il giardiniere", "giardiniere quando piove"],
            When = Long(20),
            Do = Long(26),
            Never = Long(8),
            Ask = Long(8),
            Outcome = AgentRequestOutcomes.Proposal,
        }).ToList();
        var context = Context(Words, BuilderCatalog.WithRecipes(BuilderWholeCatalog.Abilities, "it", cards));
        var plain = Context(Words, BuilderCatalog.WithRecipes(BuilderWholeCatalog.Abilities, "it", []));

        Assert.All(cards, card => Assert.InRange(AiTokenEstimator.Estimate(card.ForTheModel(withQuestion: true)), 80, KnowledgeCard.MostTokens));
        Assert.Equal(2, context.Near.Cards(Words).Count);
        var (understand, compose) = (await SizeAsync(BuilderPrompts.Understand(context, mayAsk: true), BuilderSchemas.Understanding), await SizeAsync(Compose(context), BuilderSchemas.Plan));
        Assert.True(understand < BuilderBill.MostToUnderstand && compose < BuilderBill.MostToCompose, $"{understand} {compose}");
        Assert.InRange(understand - await SizeAsync(BuilderPrompts.Understand(plain, mayAsk: true), BuilderSchemas.Understanding), 1, 300);
        Assert.InRange(compose - await SizeAsync(Compose(plain), BuilderSchemas.Plan), 1, 300);
    }

    private static string Long(int words) => string.Join(' ', Enumerable.Repeat("when", words));

    private static string Compose(BuilderContext context) =>
        BuilderPrompts.Compose(context, BuilderFocus.Of(context, new Understanding { Intent = Understanding.Automation, Wish = context.Said }, [], null), mayAsk: true, hasFlows: false);

    private static BuilderContext Context(string words, BuilderAbilities abilities) => BuilderWholeCatalog.Context(AgentRequestState.StartingFrom(words), abilities);

    private static Task<long> SizeAsync(string system, BuilderShape shape) => BuilderBill.InstructionsAsync(
        new AgentModelRequest(Guid.NewGuid(), system, [new AgentModelMessage(AgentModelRole.User, "{}")], [], shape.Schema, shape.Tier, 1_000, AgentTokenPurposes.Agents) { ResponseOutline = shape.Outline });
}
