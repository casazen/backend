using System.Text.Json;
using Casazen.Core.Agents.Improvement;
using Casazen.Core.Agents.Models;
using Xunit;

namespace Casazen.Tests.Unit.Agents.Improvement;

/// <summary>An improvement may move words, order and hours. Whatever gives a flow more than it has is for a person.</summary>
public class AgentImprovementGuardTests
{
    private const string Flow = """
        {
          "schema": 2,
          "goal": { "text": "La casa è pronta", "checks": ["steps.completed"] },
          "triggers": [{ "kind": "schedule", "time": "08:00", "days": [1, 7] }],
          "steps": [
            { "key": "cerca", "kind": "agent", "agentName": "Pulizie", "message": "Trova chi pulisce. Chiedi prima a Anna.", "tools": ["supplier.list"] },
            { "key": "chiedi", "kind": "confirm", "after": ["cerca"], "message": "Procedo?" },
            { "key": "manda", "kind": "agent", "agentName": "Messaggi", "after": ["chiedi"], "message": "Avvisa.", "tools": ["supplier.request"] },
            { "key": "fine", "kind": "agent", "agentName": "Messaggi", "after": ["cerca"], "message": "Riassumi.", "tools": [] }
          ],
          "limits": { "maxSteps": 12, "maxTokens": 60000, "maxAmount": 60, "currency": "EUR" },
          "ask": ["amount.over_limit"]
        }
        """;

    private static readonly Guid Known = Guid.NewGuid();

    private static AgentFlowDefinition Before => AgentFlowDefinition.Parse(JsonDocument.Parse(Flow).RootElement);

    public static TheoryData<string, AgentFlowPatch> Allowed => new()
    {
        { "words", new AgentFlowPatch { Steps = [new("cerca", Message: $"Trova chi pulisce. La domenica chiedi prima a Marco ({Known}).")] } },
        { "hour", new AgentFlowPatch { Triggers = [new(0, Time: "07:00")] } },
        { "fewer days", new AgentFlowPatch { Triggers = [new(0, Days: [1])] } },
        { "a condition on a last step", new AgentFlowPatch { Steps = [new("fine", When: "step.cerca.ok")] } },
        { "a later step", new AgentFlowPatch { Steps = [new("fine", After: ["manda"])] } },
    };

    public static TheoryData<string, AgentFlowPatch> Refused => new()
    {
        { "an amount", new AgentFlowPatch { Steps = [new("cerca", Message: "Accetta fino a 200 euro.")] } },
        { "an address", new AgentFlowPatch { Steps = [new("cerca", Message: "Scrivi a pulizie@example.com")] } },
        { "a phone", new AgentFlowPatch { Steps = [new("cerca", Message: "Chiama il +39 333 1234567")] } },
        { "a link", new AgentFlowPatch { Steps = [new("cerca", Message: "Apri https://example.com/x")] } },
        { "somebody unknown", new AgentFlowPatch { Steps = [new("cerca", Message: "Chiedi a Luca (11111111-2222-3333-4444-555555555555)")] } },
        { "no question", new AgentFlowPatch { Steps = [new("manda", Message: "Manda senza chiedere conferma")] } },
        { "the words of a question", new AgentFlowPatch { Steps = [new("chiedi", Message: "Va bene?")] } },
        { "before the question", new AgentFlowPatch { Steps = [new("manda", After: ["cerca"])] } },
        { "a condition others wait for", new AgentFlowPatch { Steps = [new("cerca", When: "deadline.at_risk")] } },
        { "more days", new AgentFlowPatch { Triggers = [new(0, Days: [1, 3, 7])] } },
        { "every day", new AgentFlowPatch { Triggers = [new(0, Days: [])] } },
    };

    [Theory]
    [MemberData(nameof(Allowed))]
    public void Problems_WordsOrderAndHours_AreAllowed(string what, AgentFlowPatch patch)
    {
        ArgumentNullException.ThrowIfNull(what);

        var after = patch.Apply(Before);

        Assert.NotNull(after);
        Assert.Empty(AgentImprovementGuard.Problems(Before, after, new HashSet<Guid> { Known }));
    }

    [Theory]
    [MemberData(nameof(Refused))]
    public void Problems_WhatGivesTheFlowMore_IsRefused(string what, AgentFlowPatch patch)
    {
        ArgumentNullException.ThrowIfNull(what);

        var after = patch.Apply(Before);

        Assert.NotNull(after);
        Assert.NotEmpty(AgentImprovementGuard.Problems(Before, after, new HashSet<Guid> { Known }));
    }

    [Fact]
    public void Problems_AnythingOutsideThePatch_IsRefused()
    {
        var before = Before;
        AgentFlowDefinition[] others =
        [
            before with { Limits = before.Limits! with { MaxAmount = 500 } },
            before with { Ask = [] },
            before with { Goal = before.Goal! with { Checks = [] } },
            before with { Steps = [before.Steps[0] with { Tools = ["supplier.list", "payment.request"] }, .. before.Steps.Skip(1)] },
            before with { Steps = [.. before.Steps.Where(step => step.Key != "chiedi")] },
        ];

        Assert.All(others, after => Assert.NotEmpty(AgentImprovementGuard.Problems(before, after, new HashSet<Guid>())));
    }

    [Fact]
    public void Apply_PatchOfNothing_IsNoVersion()
    {
        Assert.Null(new AgentFlowPatch().Apply(Before));
        Assert.Null(new AgentFlowPatch { Steps = [new("cerca", Message: "Trova chi pulisce. Chiedi prima a Anna.")] }.Apply(Before));
        Assert.Null(new AgentFlowPatch { Steps = [new("altro", Message: "Ciao")] }.Apply(Before));
        Assert.Null(new AgentFlowPatch { Triggers = [new(3, Time: "07:00")] }.Apply(Before));
    }

    [Fact]
    public void Readable_IdentifiersInTheWords_AreNotShown()
    {
        var names = new Dictionary<Guid, string> { [Known] = "Marco" };

        Assert.Equal("Chiedi prima a Marco, poi agli altri.", AgentMentions.Readable($"Chiedi prima a Marco ({Known}), poi agli altri.", names));
        Assert.Equal("Chiedi a Marco o …", AgentMentions.Readable($"Chiedi a {Known} o {Guid.NewGuid()}", names));
    }
}
