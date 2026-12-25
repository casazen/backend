using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Infrastructure.Agents.Services.Updates;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Agents;

public class AgentFlowTransformationsTests
{
    private static readonly AgentFlowDefinition Definition = AgentFlowSamples.Parse(AgentFlowSamples.Cleaning);

    [Theory]
    [InlineData("return casazen.supplier.request({ a: 1 });", "return casazen.supplier.ask({ a: 1 });")]
    [InlineData("return casazen .supplier\n.request({});", "return casazen.supplier.ask({});")]
    [InlineData("return casazen.supplier.requestAll({});", "return casazen.supplier.requestAll({});")]
    [InlineData("return mycasazen.supplier.request({});", "return mycasazen.supplier.request({});")]
    [InlineData("return casazen.messages.draft({ text: 'casazen.supplier.request' });", "return casazen.messages.draft({ text: 'casazen.supplier.request' });")]
    [InlineData("return `casazen.supplier.request ${casazen.supplier.request({}).id}`;", "return `casazen.supplier.request ${casazen.supplier.ask({}).id}`;")]
    [InlineData("return casazen.supplier.request({", "return casazen.supplier.request({")]
    public void Rename_ChangesTheCallsAndNothingElse(string code, string expected)
    {
        var content = new AgentFunctionRename("supplier.request", 1, "supplier.ask", 1).Apply(
            new AgentFlowContent(Definition, [new AgentScriptDraft("conti", code, "Chiede.", ["supplier.request", "messages.draft"])]));

        var script = Assert.Single(content.Scripts);
        Assert.Equal(expected, script.Code);
        Assert.Equal(["supplier.ask", "messages.draft"], script.AllowedFunctions);
        Assert.Contains("supplier.ask", content.Definition.Steps[0].Tools);
        Assert.DoesNotContain("supplier.request", content.Definition.Steps[0].Tools);
    }

    [Fact]
    public void Path_GoesThroughEveryRelease()
    {
        var known = new AgentFlowTransformations([new AgentFunctionRename("a.b", 1, "a.c", 1), new AgentFunctionRename("a.c", 1, "a.d", 3)]);

        var path = known.PathOf("a.b", 1, Catalog(("a.b", 1, "string"), ("a.c", 1, "string"), ("a.d", 3, "string")));

        Assert.Equal(("a.d", 3, 2, false), (path.Function, path.Version, path.Steps.Count, path.HasHole));
    }

    [Theory]
    [InlineData("string", false)]
    [InlineData("number", true)]
    public void Path_OverAVersionNobodyTransformed_IsGoodOnlyIfItTakesTheSameCalls(string typeOfTheSecond, bool hole)
    {
        var known = new AgentFlowTransformations([new AgentFunctionRename("a.b", 2, "a.c", 1)]);

        Assert.Equal(hole, known.PathOf("a.b", 1, Catalog(("a.b", 1, "string"), ("a.b", 2, typeOfTheSecond), ("a.c", 1, "string"))).HasHole);
    }

    [Fact]
    public void Path_OfTwoNamesThatPointToEachOther_Ends()
    {
        var known = new AgentFlowTransformations([new AgentFunctionRename("a.b", 1, "a.c", 1), new AgentFunctionRename("a.c", 1, "a.b", 1)]);

        Assert.Equal(2, known.PathOf("a.b", 1, Catalog(("a.b", 1, "string"), ("a.c", 1, "string"))).Steps.Count);
    }

    [Fact]
    public void Transformations_ThatCannotBeTold_StopTheApplication()
    {
        Assert.Throws<InvalidOperationException>(() => new AgentFlowTransformations([new AgentFunctionRename("a.b", 1, "a.c", 1), new AgentFunctionRename("a.b", 1, "a.d", 1)]));
        Assert.Throws<InvalidOperationException>(() => new AgentFlowTransformations([new AgentFunctionRename("a.b", 2, "a.b", 2)]));
    }

    private static IAgentToolCatalog Catalog(params (string Name, int Version, string Type)[] tools)
    {
        var catalog = new Mock<IAgentToolCatalog>();
        catalog.Setup(known => known.Find(It.IsAny<string>(), It.IsAny<int?>())).Returns<string, int?>((name, version) =>
            tools.Where(tool => tool.Name == name && (version is null || tool.Version == version)).Select(tool =>
            {
                var schema = $$$"""{"type":"object","properties":{"x":{"type":"{{{tool.Type}}}"}},"additionalProperties":false}""";
                var descriptor = new AgentToolDescriptor(tool.Name, tool.Version, AgentToolEffect.Read, "property.read", null, schema, AgentConfirmation.Never, "Does it.");
                return Mock.Of<IAgentTool>(found => found.Descriptor == descriptor);
            }).LastOrDefault());
        return catalog.Object;
    }
}
