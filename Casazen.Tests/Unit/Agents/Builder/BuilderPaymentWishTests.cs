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

    private static AgentFlowDefinition Of(AgentFlowStep step) => new() { Steps = [step] };
}
