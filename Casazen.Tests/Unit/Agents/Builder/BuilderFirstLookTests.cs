using Casazen.Core.Agents.Models;
using Casazen.Infrastructure.Agents.Services.Builder;
using Xunit;

namespace Casazen.Tests.Unit.Agents.Builder;

public class BuilderFirstLookTests
{
    private const string Discount = "sconto del 15% a chi prenota due settimane o più, su tutte e due le case";

    [Theory]
    [InlineData("action", Discount, "pricing.set_stay_discounts", "choice", nameof(FirstQuestion.LookAtTheFunction))]
    [InlineData("change", Discount, "pricing.set_stay_discounts", "choice", nameof(FirstQuestion.LookAtTheFunction))]
    [InlineData("action", "Prepare a summer newsletter for our returning guests", "marketing.prepare_campaign", "choice", nameof(FirstQuestion.LookAtTheFunction))]
    [InlineData("action", "salva il codice cin", "properties.set_cin", "house", nameof(FirstQuestion.Ask))]
    [InlineData("action", "alza un po' i prezzi", "pricing.apply", "amount", nameof(FirstQuestion.Ask))]
    [InlineData("action", "La Rocca non viene più: togli il soggiorno", null, "booking", nameof(FirstQuestion.Decide))]
    [InlineData("unclear", "le notti buche attaccate a un soggiorno vendile a chi deve ancora arrivare", null, "choice", nameof(FirstQuestion.Decide))]
    [InlineData("unclear", "automatizzami il lavoro", null, "choice", nameof(FirstQuestion.Ask))]
    [InlineData("unclear", "ridai a La Rocca la prima notte", null, "choice", nameof(FirstQuestion.Ask))]
    [InlineData("automation", "le notti buche attaccate a un soggiorno vendile a chi deve ancora arrivare", null, "choice", nameof(FirstQuestion.Ask))]
    public void At_AQuestionOfWhoUnderstands_IsAskedOnlyWhenNothingCanBeLookedAt(string intent, string words, string? function, string kind, string expected) =>
        Assert.Equal(expected, At(BuilderWholeCatalog.Skilled, intent, words, function, kind).ToString());

    [Fact]
    public void At_WithoutTheSkill_IsAsked() => Assert.Equal(FirstQuestion.Ask, At(BuilderWholeCatalog.Abilities, "action", Discount, "pricing.set_stay_discounts", "choice"));

    private static FirstQuestion At(BuilderAbilities abilities, string intent, string words, string? function, string kind)
    {
        var asked = new SaidQuestion("?", kind, null);
        var said = new Understanding { Intent = intent, Wish = intent == Understanding.Unclear ? string.Empty : words, Functions = function is null ? [] : [function], Question = asked };
        return BuilderFirstLook.At(BuilderWholeCatalog.Context(AgentRequestState.StartingFrom(words), abilities), said, asked);
    }
}
