using Casazen.Core.Agents;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Infrastructure.Agents.Services.Builder;
using Xunit;

namespace Casazen.Tests.Unit.Agents.Builder;

public class BuilderPaymentWishTests
{
    [Theory]
    [InlineData("Ogni venerdì dimmi quali lavori hanno finito i fornitori, senza preparare pagamenti", true)]
    [InlineData("Tell me which jobs are finished, without preparing any payment", true)]
    [InlineData("Fammi l'elenco dei lavori senza pagare nessuno", true)]
    [InlineData("Paga il fornitore quando finisce, senza pagare due volte lo stesso lavoro", false)]
    [InlineData("Quando ha finito paga il fornitore, ma non pagare se mancano le foto", false)]
    [InlineData("Prepara i pagamenti senza chiedermelo", false)]
    [InlineData("Apri la pagina dei lavori senza avvisarmi", false)]
    public void PaysAgainstTheWish_ReadsWhatThePersonDidNotWant(string said, bool isAgainst) =>
        Assert.Equal(isAgainst, BuilderTrade.PaysAgainstTheWish(said, Of(new AgentFlowStep { Key = "paga", Kind = AgentStepKind.Builtin, Target = AgentBuiltinKeys.SupplierPayment })));

    [Fact]
    public void PaysAgainstTheWish_WithoutAPayment_IsFalse() =>
        Assert.False(BuilderTrade.PaysAgainstTheWish("L'elenco dei lavori, senza preparare pagamenti", Of(new AgentFlowStep { Key = "elenco", Kind = AgentStepKind.Script, Tools = ["supplier.requests"] })));

    [Theory]
    [InlineData("If the cleaner says the job is done but there are no photos, ask them to add the pictures", true)]
    [InlineData("Quando il fornitore ha finito controlla le foto", true)]
    [InlineData("Quando le foto della pulizia vanno bene paga Pulizie Splendor", false)]
    [InlineData("prima guardi lista e immagini, poi mi prepari quanto devo all'impresa", false)]
    [InlineData("i conti con le imprese li chiudo il venerdì: fammeli trovare pronti", false)]
    [InlineData("Salda le pulizie finite entro 80 euro", false)]
    [InlineData("Se arriva un preventivo fino a 70 euro accettalo, sopra chiedimi", true)]
    [InlineData("Quando accetto il preventivo da 70 euro paga il fornitore", false)]
    [InlineData("Quando chi pulisce manda il prezzo accettalo tu se sta sotto i 50 euro, il resto lo decido io", true)]
    [InlineData("Accept the price of the cleaner when it is under 50 euros", true)]
    [InlineData("Quando il prezzo è sotto i 50 euro paga subito il fornitore", false)]
    public void PaysWithoutBeingAsked_IsAPaymentNobodySpokeOf(string said, bool isExtra) => Assert.Equal(
        isExtra, BuilderTrade.PaysWithoutBeingAsked(said, ["cleaning.proof"], Of(new AgentFlowStep { Key = "paga", Kind = AgentStepKind.Builtin, Target = AgentBuiltinKeys.SupplierPayment })));

    [Fact]
    public void PaysWithoutBeingAsked_WhenTheJobWasUnderstoodAsAPayment_IsFalse() => Assert.False(BuilderTrade.PaysWithoutBeingAsked(
        "Chiudi i lavori finiti", [BuilderTrade.PreparePayment], Of(new AgentFlowStep { Key = "paga", Kind = AgentStepKind.Builtin, Target = AgentBuiltinKeys.SupplierPayment })));

    [Fact]
    public void WhyNotToPay_NamesTheStepThatPays_AndTheFunctionThatDoesWhatWasAsked()
    {
        var flow = new AgentFlowDefinition
        {
            Steps =
            [
                new AgentFlowStep { Key = "controlla-prezzo", Kind = AgentStepKind.Script },
                new AgentFlowStep { Key = "accetta-automatico", Kind = AgentStepKind.Builtin, Target = AgentBuiltinKeys.SupplierPayment },
            ],
        };

        var why = BuilderTrade.WhyNotToPay([BuilderTrade.AcceptOffer, "supplier.decline_offer"], flow);

        Assert.Contains("accetta-automatico pays a supplier", why, StringComparison.Ordinal);
        Assert.DoesNotContain("controlla-prezzo", why, StringComparison.Ordinal);
        Assert.Contains("done by supplier.accept_offer or supplier.decline_offer, called in a script step", why, StringComparison.Ordinal);
    }

    [Fact]
    public void WhyNotToPay_WhenEveryFunctionTheyAskedForIsCalled_OnlySaysToTakeThePaymentOut()
    {
        var flow = new AgentFlowDefinition
        {
            Steps =
            [
                new AgentFlowStep { Key = "foto", Kind = AgentStepKind.Script, Tools = ["cleaning.proof"] },
                new AgentFlowStep { Key = "paga", Kind = AgentStepKind.Agent, Tools = [BuilderTrade.PreparePayment] },
            ],
        };

        var why = BuilderTrade.WhyNotToPay(["cleaning.proof", BuilderTrade.PreparePayment], flow);

        Assert.Contains("paga pays a supplier. Take out every step about the payment", why, StringComparison.Ordinal);
        Assert.DoesNotContain("script step", why, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("se arriva un preventivo x la pulizia fino a 70 euro accettalo", true)]
    [InlineData("When a supplier sends a quote under 70 euros accept it", true)]
    [InlineData("If the quote comes in under my limit accept it", true)]
    [InlineData("Quando una casa si libera chiedi un preventivo per la pulizia", false)]
    [InlineData("Quando arriva un ospite manda la guida", false)]
    public void MissesTheOffer_IsAFlowThatDoesNotWaitForThePrice(string said, bool isMissing)
    {
        var fromTheDeparture = new AgentFlowDefinition { Triggers = [new AgentFlowTrigger { Kind = AgentTriggerKind.Event, Event = "checkoutOccurred" }] };
        var fromTheOffer = new AgentFlowDefinition { Triggers = [new AgentFlowTrigger { Kind = AgentTriggerKind.Event, Event = "supplierQuoteReceived" }] };

        Assert.Equal(isMissing, BuilderTrade.MissesTheOffer(said, fromTheDeparture));
        Assert.False(BuilderTrade.MissesTheOffer(said, fromTheOffer));
    }

    [Theory]
    [InlineData("quando finiscono la pulizia controlla che ci siano le foto", true)]
    [InlineData("quando la pulizia è finita di' all'ospite che può entrare", true)]
    [InlineData("As soon as the cleaning is done tell the guest", true)]
    [InlineData("quando parte un ospite chiedi la pulizia", false)]
    [InlineData("quando il fornitore accetta la pulizia avvisami", false)]
    public void MissesTheEnd_IsAFlowThatStartsBeforeTheWorkIsDone(string said, bool isMissing)
    {
        static AgentFlowDefinition From(string start) => new() { Triggers = [new AgentFlowTrigger { Kind = AgentTriggerKind.Event, Event = start }] };

        Assert.Equal(isMissing, BuilderTrade.MissesTheEnd(said, From("supplierJobAgreed")));
        Assert.False(BuilderTrade.MissesTheEnd(said, From("activityCompleted")));
    }

    private static AgentFlowDefinition Of(AgentFlowStep step) => new() { Steps = [step] };
}
