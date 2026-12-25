using System.Text.Json;
using System.Text.Json.Nodes;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Models;
using Xunit;

namespace Casazen.Tests.Unit.Agents;

public class AgentFlowDefinitionValidatorTests
{
    private static IReadOnlyList<AgentFlowProblem> Validate(Action<JsonObject> change)
    {
        var json = JsonNode.Parse(AgentFlowSamples.Cleaning)!.AsObject();
        change(json);
        return AgentFlowDefinitionValidator.Validate(AgentFlowSamples.Parse(json.ToJsonString()), AgentFlowSamples.Vocabulary);
    }

    private static JsonObject Step(JsonObject json, int index) => json["steps"]!.AsArray()[index]!.AsObject();

    [Fact]
    public void Validate_CompleteDefinition_HasNoProblem() => Assert.Empty(Validate(_ => { }));

    [Fact]
    public void Parse_StoredText_KeepsEveryMember()
    {
        var definition = AgentFlowSamples.Parse(AgentFlowSamples.Cleaning);

        Assert.Equal(definition.ToJson(), AgentFlowDefinition.FromStored(definition.ToJson())!.ToJson());
        Assert.Contains("\"maxAiDecisions\":4", definition.ToJson(), StringComparison.Ordinal);
        Assert.Contains("\"kind\":\"agent\"", definition.ToJson(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{ "schema": 2, "colour": "red" }""")]
    [InlineData("""{ "schema": 2, "steps": [{ "key": "a", "kind": "agent", "sql": "x" }] }""")]
    [InlineData("""{ "schema": 2, "steps": [{ "key": "a", "kind": "shell" }] }""")]
    [InlineData("""{ "schema": 2, "steps": [{ "key": "a", "kind": 3 }] }""")]
    [InlineData("""{ "schema": 2, "steps": null }""")]
    [InlineData("""[]""")]
    public void Parse_UnknownMemberKindOrShape_IsRefused(string json) =>
        Assert.Throws<JsonException>(() => AgentFlowSamples.Parse(json));

    [Fact]
    public void Validate_AnotherSchema_StopsThere() =>
        Assert.Equal([new AgentFlowProblem("definition.schema_unsupported", "schema")], Validate(json => json["schema"] = 3));

    public static TheoryData<string, string, Action<JsonObject>> Broken => new()
    {
        { "goal.missing", "goal.text", json => json.Remove("goal") },
        { "goal.checks_missing", "goal.checks", json => json["goal"]!["checks"] = new JsonArray() },
        { "goal.check_unknown", "goal.checks[0]", json => json["goal"]!["checks"] = new JsonArray("house.shiny") },
        { "goal.deadline_invalid", "goal.deadline", json => json["goal"]!["deadline"]!["before"] = "someday" },
        { "trigger.event_unknown", "triggers[0].event", json => json["triggers"]![0]!["event"] = "fullMoon" },
        { "trigger.offset_invalid", "triggers[0].offsetHours", json => json["triggers"]![0]!["event"] = "beforeCheckin" },
        { "trigger.offset_invalid", "triggers[0].offsetHours", json => json["triggers"]![0]!["offsetHours"] = 2 },
        { "trigger.time_invalid", "triggers[0].time", json => json["triggers"]![0] = new JsonObject { ["kind"] = "schedule", ["time"] = "25:00" } },
        { "trigger.days_invalid", "triggers[0].days", json => json["triggers"]![0] = new JsonObject { ["kind"] = "schedule", ["time"] = "08:00", ["days"] = new JsonArray(8) } },
        { "trigger.fields_invalid", "triggers[0].fields", json => json["triggers"]![0] = new JsonObject { ["kind"] = "webhook", ["fields"] = new JsonArray("con spazio") } },
        { "trigger.fields_invalid", "triggers[0].fields", json => json["triggers"]![0]!["fields"] = new JsonArray("stato") },
        { "steps.missing", "steps", json => json["steps"] = new JsonArray() },
        { "step.key_invalid", "steps[0].key", json => Step(json, 0)["key"] = "Pulizie di casa" },
        { "step.key_duplicate", "steps[1].key", json => Step(json, 1)["key"] = "pulizie" },
        { "step.after_unknown", "steps[1].after[0]", json => Step(json, 1)["after"] = new JsonArray("altro") },
        { "steps.cycle", "steps", json => Step(json, 0)["after"] = new JsonArray("avviso") },
        { "step.tool_unknown", "steps[0].tools[0]", json => Step(json, 0)["tools"] = new JsonArray("bank.transfer") },
        { "step.tools_missing", "steps[0].tools", json => Step(json, 0).Remove("tools") },
        { "step.skill_unknown", "steps[0].skills[0]", json => Step(json, 0)["skills"] = new JsonArray("magic") },
        { "step.checks_missing", "steps[1].input", json => Step(json, 1).Remove("input") },
        { "step.check_unknown", "steps[1].input[0]", json => Step(json, 1)["input"] = new JsonArray("house.shiny") },
        { "step.when_unknown", "steps[2].when", json => Step(json, 2)["when"] = "moon.full" },
        { "step.when_unknown", "steps[2].when", json => Step(json, 2)["when"] = "step.controllo.maybe" },
        { "step.message_missing", "steps[2].message", json => Step(json, 2).Remove("message") },
        { "step.on_reject_invalid", "steps[1].onReject", json => Step(json, 1)["onReject"]!["to"] = "avviso" },
        { "step.on_reject_invalid", "steps[1].onReject", json => Step(json, 1)["onReject"]!["max"] = 9 },
        { "loop.missing", "loop", json => json.Remove("loop") },
        { "loop.max_ai_decisions_invalid", "loop.maxAiDecisions", json => json["loop"]!.AsObject().Remove("maxAiDecisions") },
        { "loop.on_failure_invalid", "loop.onFailure", json => json["loop"]!["onFailure"] = "pray" },
        { "limits.missing", "limits", json => json.Remove("limits") },
        { "limits.max_steps_invalid", "limits.maxSteps", json => json["limits"]!["maxSteps"] = 0 },
        { "limits.max_amount_invalid", "limits.maxAmount", json => json["limits"]!["maxAmount"] = -1 },
        { "limits.currency_invalid", "limits.currency", json => json["limits"]!["currency"] = "euro" },
        { "ask.missing", "ask", json => json["ask"] = new JsonArray() },
        { "ask.unknown", "ask[0]", json => json["ask"] = new JsonArray("weather.bad") },
    };

    [Theory]
    [MemberData(nameof(Broken))]
    public void Validate_BrokenDefinition_NamesTheProblemAndItsPlace(string code, string path, Action<JsonObject> change) =>
        Assert.Contains(new AgentFlowProblem(code, path), Validate(change));

    [Fact]
    public void Validate_MoreThanThreeAgentsOrTwelveTools_IsRefused()
    {
        var problems = Validate(json =>
        {
            for (var i = 0; i < 3; i++)
            {
                var agent = Step(json, 0).DeepClone().AsObject();
                agent["key"] = $"altro-{i}";
                agent["tools"] = new JsonArray([.. Enumerable.Repeat("messages.draft", 13).Select(name => JsonValue.Create(name))]);
                json["steps"]!.AsArray().Add(agent);
            }
        });

        Assert.Contains(problems, problem => problem.Code == "agents.too_many");
        Assert.Contains(problems, problem => problem.Code == "step.tools_too_many");
    }

    [Fact]
    public void Validate_FlowWithoutAi_NeedsNoLoopNorQuestions() =>
        Assert.Empty(Validate(json =>
        {
            json["steps"]!.AsArray().RemoveAt(0);
            Step(json, 0).Remove("after");
            Step(json, 0).Remove("onReject");
            json.Remove("loop");
            json.Remove("ask");
            json["goal"]!["checks"] = new JsonArray();
        }));
}
