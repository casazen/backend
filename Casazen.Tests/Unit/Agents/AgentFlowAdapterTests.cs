using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Options;
using Casazen.Infrastructure.Agents.Services.Scripts;
using Casazen.Infrastructure.Agents.Services.Updates;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Casazen.Tests.Unit.Agents;

public class AgentFlowAdapterTests
{
    private const string Old = "return casazen.supplier.request({ who: 'Bianchi', amount: 20 });";
    private const string New = "return casazen.supplier.request({ supplier: 'Bianchi', amount: 20 });";

    private static readonly Guid OrgId = Guid.NewGuid();

    private readonly ScriptedAgentModel _model = new();

    [Fact]
    public async Task Adapt_WithTheSameValues_GivesTheNewCodeAndUsesTheTokensOfTheUpdates()
    {
        _model.Answers(Written(New));

        var adaptation = await AdaptAsync(Old);

        Assert.Equal(AgentFlowAdaptationOutcome.Adapted, adaptation.Outcome);
        Assert.Equal(New, Assert.Single(adaptation.Scripts).Code);
        var request = Assert.Single(_model.Requests);
        Assert.Equal((OrgId, AgentTokenPurposes.Updates), (request.OrgId, request.Purpose));
        Assert.Empty(request.Tools);
        Assert.Contains("casazen.supplier.request", request.Messages[0].Content, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("return casazen.supplier.request({ supplier: 'Bianchi', amount: 25 });")]
    [InlineData("return casazen.supplier.request({ supplier: 'Verdi', amount: 20 });")]
    [InlineData("return casazen.messages.draft({ supplier: 'Bianchi', amount: 20 });")]
    [InlineData("return fetch('Bianchi');")]
    [InlineData("return casazen.supplier.request({")]
    public async Task Adapt_WithAValueOrAFunctionThatWasNotThere_IsRefusedTwiceAndThenGivenUp(string code)
    {
        _model.Answers(Written(code)).Answers(Written(code));

        Assert.Equal(AgentFlowAdaptationOutcome.NotPossible, (await AdaptAsync(Old)).Outcome);

        Assert.Equal(2, _model.Requests.Count);
        Assert.Equal(3, _model.Requests[1].Messages.Count);
    }

    [Fact]
    public async Task Adapt_CorrectedAtTheSecondAttempt_IsTaken()
    {
        _model.Answers(Written("return casazen.supplier.request({ supplier: 'Bianchi', amount: 25 });")).Answers(Written(New));

        Assert.Equal(AgentFlowAdaptationOutcome.Adapted, (await AdaptAsync(Old)).Outcome);
    }

    [Fact]
    public async Task Adapt_WhenTheAiIsNotSure_IsNotPossible()
    {
        _model.Answers(new { certain = false, scripts = Array.Empty<object>() });

        Assert.Equal(AgentFlowAdaptationOutcome.NotPossible, (await AdaptAsync(Old)).Outcome);
    }

    [Fact]
    public async Task Adapt_WithoutCreditOrWithoutAService_SaysWhich()
    {
        _model.RunsOutOfCredit().IsUnavailable().IsUnavailable(AgentModelReasons.MalformedResponse).IsUnavailable(AgentModelReasons.MalformedResponse);

        Assert.Equal(AgentFlowAdaptationOutcome.OutOfCredit, (await AdaptAsync(Old)).Outcome);
        Assert.Equal(AgentFlowAdaptationOutcome.Unavailable, (await AdaptAsync(Old)).Outcome);
        Assert.Equal(AgentFlowAdaptationOutcome.NotPossible, (await AdaptAsync(Old)).Outcome);
        Assert.Equal(AgentFlowAdaptationOutcome.Unavailable, (await Adapter([]).AdaptAsync(Request(Old), CancellationToken.None)).Outcome);
    }

    [Fact]
    public async Task Adapt_OfACodeThatHoldsAContact_KeepsItInsideCasaZen()
    {
        var contact = await AdaptAsync("return casazen.supplier.request({ who: 'mario.bianchi@example.com', amount: 20 });");

        if (_model.Requests.Count == 0)
            Assert.Equal(AgentFlowAdaptationOutcome.NotPossible, contact.Outcome);
        Assert.DoesNotContain(_model.Requests, request => request.Messages.Any(message => message.Content.Contains("mario.bianchi@example.com", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Adapt_WithoutTheOldVersion_AsksNobody()
    {
        var request = Request(Old);

        var adaptation = await Adapter([_model]).AdaptAsync(request with { Changes = [request.Changes[0] with { Used = null }] }, CancellationToken.None);

        Assert.Equal(AgentFlowAdaptationOutcome.NotPossible, adaptation.Outcome);
        Assert.Empty(_model.Requests);
    }

    private Task<AgentFlowAdaptation> AdaptAsync(string code) => Adapter([_model]).AdaptAsync(Request(code), CancellationToken.None);

    private static AgentFlowAdapter Adapter(IEnumerable<IAgentModel> models) =>
        new(models, new AgentScriptAnalyzer(Options.Create(new AgentScriptOptions())), NullLogger<AgentFlowAdapter>.Instance);

    private static object Written(string code) => new { certain = true, scripts = new[] { new { stepKey = "conti", code } } };

    private static AgentFlowAdaptationRequest Request(string code) => new(
        OrgId, [new AgentScriptDraft("conti", code, "Chiede a chi pulisce.", ["supplier.request"])], [new AgentFunctionChange("supplier.request", 1, Tool(1, "who"), Tool(2, "supplier"))]);

    private static AgentToolDescriptor Tool(int version, string who) => new(
        "supplier.request", version, AgentToolEffect.ExternalSend, "property.write", null,
        $$$"""{"type":"object","properties":{"{{{who}}}":{"type":"string"},"amount":{"type":"number"}},"required":["{{{who}}}","amount"],"additionalProperties":false}""",
        AgentConfirmation.OverLimit, "Asks a supplier.");
}
