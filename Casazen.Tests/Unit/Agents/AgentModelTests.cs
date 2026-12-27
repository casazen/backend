using System.Net;
using System.Text;
using System.Text.Json;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Options;
using Casazen.Core.Services;
using Casazen.Infrastructure.Agents.External;
using Casazen.Infrastructure.Agents.Services;
using Xunit;

namespace Casazen.Tests.Unit.Agents;

public class AgentModelTests
{
    private const string OutputSchema = """{"type":"object","properties":{"urgent":{"type":"boolean"}},"required":["urgent"],"additionalProperties":false}""";

    private static readonly Guid OrgId = Guid.NewGuid();

    private static readonly AgentToolDescriptor FindWindow = new(
        "cleaning.find_window", 1, AgentToolEffect.Read, "agents.read", null,
        """{"type":"object","properties":{"bookingId":{"type":"string"},"minutes":{"type":"integer","maximum":600}},"required":["bookingId"],"additionalProperties":false}""",
        AgentConfirmation.Never, "Finds when the house is free.");

    private static readonly AgentToolDescriptor Request = new(
        "supplier.request", 1, AgentToolEffect.ExternalSend, "agents.write", null,
        """{"type":"object","properties":{"supplier":{"type":"string"},"text":{"type":"string"}},"required":["supplier","text"],"additionalProperties":false}""",
        AgentConfirmation.OverLimit, "Asks a supplier.");

    [Fact]
    public async Task DecideAsync_ToolCall_ReturnsTheToolWithItsOwnNameAndChargesTheReportedTokens()
    {
        var setup = new AgentModelSetup(Options(AiOptions.DeepSeekProvider, new AiOptions().Model), ChatCall("cleaning__find_window", """{"bookingId":"b1","minutes":120}""", "Cerco la finestra"));

        var reply = await setup.Model.DecideAsync(Ask("Trova la finestra") with { Tools = [FindWindow, Request] }, CancellationToken.None);

        Assert.Equal((AgentModelReplyKind.ToolCall, "cleaning.find_window", "call_a", "Cerco la finestra"), (reply.Kind, reply.ToolName, reply.ToolCallId, reply.Text));
        Assert.Equal(120, reply.Arguments!.Value.GetProperty("minutes").GetInt32());
        Assert.Equal((90, 10, true), (reply.PromptTokens, reply.CompletionTokens, reply.ProviderConfigured));
        Assert.Equal([100L], setup.Settled);
        Assert.Equal([(OrgId, "agents", 100L)], setup.Ledger.Records);

        var body = Json(Assert.Single(setup.Handler.Bodies));
        Assert.Equal(["cleaning__find_window", "supplier__request"], body.GetProperty("tools").EnumerateArray().Select(tool => tool.GetProperty("function").GetProperty("name").GetString()));
        Assert.Equal("object", body.GetProperty("tools")[0].GetProperty("function").GetProperty("parameters").GetProperty("type").GetString());
        Assert.Equal("auto", body.GetProperty("tool_choice").GetString());
        Assert.Equal("disabled", body.GetProperty("thinking").GetProperty("type").GetString());
        Assert.Equal(700, body.GetProperty("max_tokens").GetInt32());
        Assert.False(body.TryGetProperty("response_format", out _));
        Assert.False(body.TryGetProperty("parallel_tool_calls", out _));
        Assert.Equal("https://ai.example/v1/chat/completions", setup.Handler.Urls[0]);
        Assert.True(setup.Reserved[0] >= 700);
    }

    [Theory]
    [InlineData(AiModelTier.Economy, "light-model", "light-model")]
    [InlineData(AiModelTier.Standard, "light-model", "small-model")]
    [InlineData(AiModelTier.Economy, null, "small-model")]
    public async Task DecideAsync_LightModel_OnlyReadsAndSorts(AiModelTier tier, string? light, string asked)
    {
        var options = Options();
        options.LightModel = light;
        var setup = new AgentModelSetup(options, ChatText("ok"));

        await setup.Model.DecideAsync(Ask("Di che parla?") with { Tier = tier }, CancellationToken.None);

        Assert.Equal(asked, Json(Assert.Single(setup.Handler.Bodies)).GetProperty("model").GetString());
        Assert.Equal("small-model", options.Model);
    }

    [Fact]
    public async Task DecideAsync_Text_ReturnsItWithoutTheReasoning()
    {
        var setup = new AgentModelSetup(Options(), ChatText("<think>segreto</think>Tutto fatto"));

        var reply = await setup.Model.DecideAsync(Ask("Come va?"), CancellationToken.None);

        Assert.Equal((AgentModelReplyKind.Text, "Tutto fatto", null), (reply.Kind, reply.Text, reply.Arguments));
    }

    [Fact]
    public async Task DecideAsync_Structured_AsksForJsonAndReadsItEvenInsideAFence()
    {
        var setup = new AgentModelSetup(Options(AiOptions.DeepSeekProvider, new AiOptions().Model), ChatText("Ecco:\n```json\n{\"urgent\":true}\n```"));

        var reply = await setup.Model.DecideAsync(Ask("È urgente?") with { ResponseSchema = OutputSchema }, CancellationToken.None);

        Assert.Equal(AgentModelReplyKind.Structured, reply.Kind);
        Assert.True(reply.Arguments!.Value.GetProperty("urgent").GetBoolean());
        var body = Json(setup.Handler.Bodies[0]);
        Assert.Equal("json_object", body.GetProperty("response_format").GetProperty("type").GetString());
        Assert.Contains("\"urgent\"", body.GetProperty("messages")[0].GetProperty("content").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task DecideAsync_OpenAi_SendsTheSchemaAndOneToolAtATime()
    {
        var setup = new AgentModelSetup(Options(AiOptions.OpenAiProvider, "openai-schema"), ChatText("""{"urgent":false}"""));

        var reply = await setup.Model.DecideAsync(Ask("È urgente?") with { ResponseSchema = OutputSchema, Tools = [FindWindow] }, CancellationToken.None);

        Assert.Equal(AgentModelReplyKind.Structured, reply.Kind);
        var body = Json(setup.Handler.Bodies[0]);
        Assert.Equal("boolean", body.GetProperty("response_format").GetProperty("json_schema").GetProperty("schema").GetProperty("properties").GetProperty("urgent").GetProperty("type").GetString());
        Assert.False(body.GetProperty("parallel_tool_calls").GetBoolean());
    }

    [Theory]
    [InlineData(AiOptions.SchemaAnswers, false, "json_schema")]
    [InlineData(AiOptions.ObjectAnswers, false, "json_object")]
    [InlineData(AiOptions.SchemaAnswers, true, null)]
    [InlineData("Schema", false, "json_schema")]
    [InlineData(" OBJECT ", false, "json_object")]
    [InlineData(null, false, null)]
    public async Task DecideAsync_CompatibleService_HoldsTheAnswerOnlyWhenAskedAndWithNoFunctions(string? format, bool withTools, string? sent)
    {
        var options = Options(model: $"held-{format}-{withTools}");
        options.AnswerFormat = format;
        var setup = new AgentModelSetup(options, ChatText("""{"urgent":true}"""));

        var reply = await setup.Model.DecideAsync(Ask("È urgente?") with { ResponseSchema = OutputSchema, Tools = withTools ? [FindWindow] : [] }, CancellationToken.None);

        Assert.Equal(AgentModelReplyKind.Structured, reply.Kind);
        Assert.Equal(sent, FormOf(Assert.Single(setup.Handler.Bodies)));
    }

    [Fact]
    public async Task DecideAsync_CompatibleServiceThatRefusesTheSchema_GivesItUpAtOnceAndAsksForAnObjectFromThenOn()
    {
        // The refusal does not say what was refused: the form of the answer goes first, and the same request without it says whether that was it.
        var setup = new AgentModelSetup(Held("held-refused"), Status(HttpStatusCode.BadRequest), Urgent, Urgent, Urgent);
        var request = Ask("È urgente?") with { ResponseSchema = OutputSchema };

        for (var asked = 0; asked < 3; asked++)
            Assert.Equal(AgentModelReplyKind.Structured, (await setup.Model.DecideAsync(request, CancellationToken.None)).Kind);

        Assert.Equal(["json_schema", null, "json_object", "json_object"], setup.Handler.Bodies.Select(FormOf));
    }

    [Fact]
    public async Task DecideAsync_CompatibleServiceThatHoldsNoAnswer_IsAskedInTheInstructionsFromThenOn()
    {
        var setup = new AgentModelSetup(Held("held-nothing"), Status(HttpStatusCode.BadRequest), Urgent, Status(HttpStatusCode.UnprocessableEntity), Urgent, Urgent);
        var request = Ask("È urgente?") with { ResponseSchema = OutputSchema };

        for (var asked = 0; asked < 3; asked++)
            Assert.Equal(AgentModelReplyKind.Structured, (await setup.Model.DecideAsync(request, CancellationToken.None)).Kind);

        Assert.Equal(["json_schema", null, "json_object", null, null], setup.Handler.Bodies.Select(FormOf));
    }

    [Fact]
    public async Task DecideAsync_CompatibleServiceThatRefusesASwitchOfTheReasoning_KeepsTheFormOfTheAnswer()
    {
        var setup = new AgentModelSetup(Held("held-switch"), Status(HttpStatusCode.BadRequest), Status(HttpStatusCode.BadRequest), Urgent, Urgent);
        var request = Ask("È urgente?") with { ResponseSchema = OutputSchema };

        Assert.Equal(AgentModelReplyKind.Structured, (await setup.Model.DecideAsync(request, CancellationToken.None)).Kind);
        Assert.Equal(AgentModelReplyKind.Structured, (await setup.Model.DecideAsync(request, CancellationToken.None)).Kind);

        Assert.Equal(["json_schema", null, null, "json_schema"], setup.Handler.Bodies.Select(FormOf));
        Assert.Equal([true, true, false, false], setup.Handler.Bodies.Select(body => Json(body).TryGetProperty("reasoning_effort", out _)));
    }

    [Fact]
    public async Task DecideAsync_CompatibleServiceThatRefusesTheRequestItself_StopsAfterTheFormAndTheSwitches()
    {
        var setup = new AgentModelSetup(Held("held-wrong"), [.. Enumerable.Repeat(Status(HttpStatusCode.BadRequest), 5)]);

        var reply = await setup.Model.DecideAsync(Ask("È urgente?") with { ResponseSchema = OutputSchema }, CancellationToken.None);

        Assert.Equal((AgentModelReplyKind.Unavailable, AgentModelReasons.ProviderError), (reply.Kind, reply.Text));
        Assert.Equal(["json_schema", null, null, null, null], setup.Handler.Bodies.Select(FormOf));
    }

    [Fact]
    public async Task DecideAsync_CompatibleServiceThatRefusesOneSchema_StillAsksTheOthersWithTheirs()
    {
        const string other = """{"type":"object","properties":{"late":{"type":"boolean"}},"required":["late"],"additionalProperties":false}""";
        var setup = new AgentModelSetup(Held("held-one"), Status(HttpStatusCode.BadRequest), Urgent, ChatText("""{"late":true}"""));

        Assert.Equal(AgentModelReplyKind.Structured, (await setup.Model.DecideAsync(Ask("È urgente?") with { ResponseSchema = OutputSchema }, CancellationToken.None)).Kind);
        Assert.Equal(AgentModelReplyKind.Structured, (await setup.Model.DecideAsync(Ask("È in ritardo?") with { ResponseSchema = other }, CancellationToken.None)).Kind);

        Assert.Equal(["json_schema", null, "json_schema"], setup.Handler.Bodies.Select(FormOf));
    }

    [Fact]
    public async Task DecideAsync_CompatibleServiceThatRefusedTheSchema_IsStillAskedForAnObjectWhenThatIsTheSetting()
    {
        var request = Ask("È urgente?") with { ResponseSchema = OutputSchema };
        var schema = new AgentModelSetup(Held("held-two-lists"), Status(HttpStatusCode.BadRequest), Urgent);
        var objects = Options(model: "held-two-lists");
        objects.AnswerFormat = AiOptions.ObjectAnswers;
        var later = new AgentModelSetup(objects, Urgent);

        Assert.Equal(AgentModelReplyKind.Structured, (await schema.Model.DecideAsync(request, CancellationToken.None)).Kind);
        Assert.Equal(AgentModelReplyKind.Structured, (await later.Model.DecideAsync(request, CancellationToken.None)).Kind);

        Assert.Equal(["json_schema", null], schema.Handler.Bodies.Select(FormOf));
        Assert.Equal("json_object", FormOf(Assert.Single(later.Handler.Bodies)));
    }

    [Fact]
    public async Task DecideAsync_StructuredOutputRefused_IsAskedInTheInstructionsFromThenOn()
    {
        var setup = new AgentModelSetup(Options(AiOptions.OpenAiProvider, "openai-old"), Status(HttpStatusCode.BadRequest), ChatText("""{"urgent":true}"""), ChatText("""{"urgent":true}"""));
        var request = Ask("È urgente?") with { ResponseSchema = OutputSchema };

        Assert.Equal(AgentModelReplyKind.Structured, (await setup.Model.DecideAsync(request, CancellationToken.None)).Kind);
        Assert.Equal(AgentModelReplyKind.Structured, (await setup.Model.DecideAsync(request, CancellationToken.None)).Kind);

        Assert.Equal([true, false, false], setup.Handler.Bodies.Select(body => Json(body).TryGetProperty("response_format", out _)));
    }

    [Fact]
    public async Task DecideAsync_Anthropic_SendsToolsAndReadsTheToolUse()
    {
        var setup = new AgentModelSetup(Options(AiOptions.AnthropicProvider, "messages-tools"), Message(
            """[{"type":"text","text":"Vado"},{"type":"tool_use","id":"toolu_1","name":"cleaning__find_window","input":{"bookingId":"b1"}}]""", "tool_use"));

        var reply = await setup.Model.DecideAsync(Ask("Trova la finestra") with { Tools = [FindWindow] }, CancellationToken.None);

        Assert.Equal((AgentModelReplyKind.ToolCall, "cleaning.find_window", "toolu_1", 50, 5), (reply.Kind, reply.ToolName, reply.ToolCallId, reply.PromptTokens, reply.CompletionTokens));
        var body = Json(setup.Handler.Bodies[0]);
        Assert.Equal("https://anthropic.example/v1/messages", setup.Handler.Urls[0]);
        Assert.True(body.GetProperty("tool_choice").GetProperty("disable_parallel_tool_use").GetBoolean());
        Assert.Equal("cleaning__find_window", body.GetProperty("tools")[0].GetProperty("name").GetString());
        Assert.Equal("object", body.GetProperty("tools")[0].GetProperty("input_schema").GetProperty("type").GetString());
        Assert.False(body.TryGetProperty("temperature", out _));
        Assert.StartsWith("Sei un agente", body.GetProperty("system")[0].GetProperty("text").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task DecideAsync_AnthropicRefusesOptionalFields_WalksDownAndRemembers()
    {
        var answer = Message("""[{"type":"text","text":"{\"urgent\":true}"}]""");
        var setup = new AgentModelSetup(Options(AiOptions.AnthropicProvider, "messages-walk"), Status(HttpStatusCode.BadRequest), Status(HttpStatusCode.BadRequest), answer, answer);
        var request = Ask("È urgente?") with { ResponseSchema = OutputSchema };

        Assert.Equal(AgentModelReplyKind.Structured, (await setup.Model.DecideAsync(request, CancellationToken.None)).Kind);
        Assert.Equal(AgentModelReplyKind.Structured, (await setup.Model.DecideAsync(request, CancellationToken.None)).Kind);

        var bodies = setup.Handler.Bodies.Select(Json).ToList();
        Assert.Equal([true, false, false, false], bodies.Select(body => body.TryGetProperty("thinking", out _)));
        Assert.Equal([false, true, false, false], bodies.Select(body => body.GetProperty("output_config").TryGetProperty("effort", out _)));
        Assert.All(bodies, body => Assert.False(body.GetProperty("output_config").GetProperty("format").GetProperty("schema").GetProperty("additionalProperties").GetBoolean()));
    }

    [Fact]
    public async Task DecideAsync_AnthropicStructuredOutput_LeavesOutTheBoundsItRefuses()
    {
        const string schema = """{"type":"object","properties":{"n":{"type":"integer","minimum":1},"k":{"oneOf":[{"type":"string","pattern":"^a$"},{"type":"null"}]}},"required":["n"]}""";
        var setup = new AgentModelSetup(Options(AiOptions.AnthropicProvider, "messages-bounds"), Message("""[{"type":"text","text":"{\"n\":2,\"k\":\"a\"}"}]"""));

        var reply = await setup.Model.DecideAsync(Ask("Quanti?") with { ResponseSchema = schema }, CancellationToken.None);

        Assert.Equal(AgentModelReplyKind.Structured, reply.Kind);
        var sent = Json(setup.Handler.Bodies[0]).GetProperty("output_config").GetProperty("format").GetProperty("schema");
        Assert.False(sent.GetProperty("additionalProperties").GetBoolean());
        Assert.Equal(["n"], sent.GetProperty("required").EnumerateArray().Select(name => name.GetString()));
        Assert.Equal("integer", sent.GetProperty("properties").GetProperty("n").GetProperty("type").GetString());
        Assert.False(sent.GetProperty("properties").GetProperty("n").TryGetProperty("minimum", out _));
        var choices = sent.GetProperty("properties").GetProperty("k").GetProperty("anyOf");
        Assert.Equal(["string", "null"], choices.EnumerateArray().Select(choice => choice.GetProperty("type").GetString()));
        Assert.All(choices.EnumerateArray(), choice => Assert.False(choice.TryGetProperty("pattern", out _)));
    }

    [Theory]
    [InlineData("""{"type":"object","additionalProperties":{"type":"string"}}""", "open-members")]
    [InlineData("""{"type":"object","properties":{"free":{"type":"object"}}}""", "open-inside")]
    public async Task DecideAsync_AnthropicObjectWithFreeMembers_IsAskedOnlyInTheInstructions(string schema, string model)
    {
        var setup = new AgentModelSetup(Options(AiOptions.AnthropicProvider, model), Message("""[{"type":"text","text":"{\"free\":{}}"}]"""));

        await setup.Model.DecideAsync(Ask("Che cosa sai?") with { ResponseSchema = schema }, CancellationToken.None);

        var body = Json(setup.Handler.Bodies[0]);
        Assert.False(body.TryGetProperty("output_config", out _));
        Assert.Contains(schema, body.GetProperty("system")[0].GetProperty("text").GetString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(AiOptions.AnthropicProvider, "messages-tool-schema")]
    [InlineData(AiOptions.OpenAiProvider, "chat-tool-schema")]
    public async Task DecideAsync_SchemaOfATool_ReachesTheProviderAsItIs(string provider, string model)
    {
        const string schema =
            """{"type":"object","properties":{"fields":{"type":"object","additionalProperties":{"$ref":"#/$defs/text"}},"note":{"$ref":"#/$defs/text"}},"required":["fields"],"$defs":{"text":{"type":"string","maxLength":200}}}""";
        var setup = new AgentModelSetup(Options(provider, model), provider == AiOptions.AnthropicProvider ? Message("""[{"type":"text","text":"ok"}]""") : ChatText("ok"));

        await setup.Model.DecideAsync(Ask("Vai") with { Tools = [FindWindow with { InputSchema = schema }] }, CancellationToken.None);

        var tool = Json(setup.Handler.Bodies[0]).GetProperty("tools")[0];
        var sent = provider == AiOptions.AnthropicProvider ? tool.GetProperty("input_schema") : tool.GetProperty("function").GetProperty("parameters");
        Assert.True(JsonElement.DeepEquals(Json(schema), sent), sent.GetRawText());
    }

    [Fact]
    public async Task DecideAsync_SeveralToolCalls_KeepsOnlyTheFirst()
    {
        var setup = new AgentModelSetup(Options(), Ok(
            """{"choices":[{"finish_reason":"tool_calls","message":{"content":null,"tool_calls":[{"id":"a","function":{"name":"cleaning__find_window","arguments":"{\"bookingId\":\"b1\"}"}},{"id":"b","function":{"name":"supplier__request","arguments":"{\"supplier\":\"s\",\"text\":\"t\"}"}}]}}]}"""));

        var reply = await setup.Model.DecideAsync(Ask("Vai") with { Tools = [FindWindow, Request] }, CancellationToken.None);

        Assert.Equal(("cleaning.find_window", "a"), (reply.ToolName, reply.ToolCallId));
        Assert.Single(setup.Handler.Bodies);
    }

    [Theory]
    [InlineData("supplier__pay", "{}", "does not exist")]
    [InlineData("cleaning__find_window", """{"minutes":900}""", "$.bookingId: required; $.minutes: maximum")]
    [InlineData("cleaning__find_window", """{"bookingId":"b1","admin":true}""", "$: unexpected_member")]
    [InlineData("cleaning__find_window", """{"bookingId":""", "$: not_one_json_object")]
    [InlineData("cleaning__find_window", """{"bookingId":"\ud800"}""", "$: not_one_json_object")]
    [InlineData("cleaning__find_window", """["b1"]""", "$: not_one_json_object")]
    public async Task DecideAsync_UnusableToolCall_IsCorrectedOnce(string tool, string arguments, string explanation)
    {
        var setup = new AgentModelSetup(Options(), ChatCall(tool, arguments), ChatCall("cleaning__find_window", """{"bookingId":"b1"}"""));

        var reply = await setup.Model.DecideAsync(Ask("Vai") with { Tools = [FindWindow] }, CancellationToken.None);

        Assert.Equal((AgentModelReplyKind.ToolCall, 180, 20), (reply.Kind, reply.PromptTokens, reply.CompletionTokens));
        Assert.Equal([100L, 100L], setup.Settled);
        Assert.Equal(200, setup.Ledger.Records.Sum(record => record.Tokens));
        var messages = Json(setup.Handler.Bodies[1]).GetProperty("messages");
        Assert.Contains(explanation, messages[messages.GetArrayLength() - 1].GetProperty("content").GetString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("supplier__pay", "{}", AgentModelReasons.UnknownTool)]
    [InlineData("cleaning__find_window", "{}", AgentModelReasons.InvalidArguments)]
    public async Task DecideAsync_StillUnusableAfterTheCorrection_EndsWithAReasonAndNoException(string tool, string arguments, string reason)
    {
        var setup = new AgentModelSetup(Options(), ChatCall(tool, arguments), ChatCall(tool, arguments), ChatCall("cleaning__find_window", """{"bookingId":"b1"}"""));

        var reply = await setup.Model.DecideAsync(Ask("Vai") with { Tools = [FindWindow] }, CancellationToken.None);

        Assert.Equal((AgentModelReplyKind.Unavailable, reason, true, null), (reply.Kind, reply.Text, reply.ProviderConfigured, reply.ToolName));
        Assert.Equal(2, setup.Handler.Bodies.Count);
    }

    [Theory]
    [InlineData("""{"urgent":"forse"}""", AgentModelReasons.InvalidAnswer)]
    [InlineData("non lo so", AgentModelReasons.InvalidAnswer)]
    [InlineData("", AgentModelReasons.EmptyAnswer)]
    public async Task DecideAsync_StructuredAnswerNeverValid_EndsWithAReason(string text, string reason)
    {
        var setup = new AgentModelSetup(Options(), ChatText(text), ChatText(text));

        var reply = await setup.Model.DecideAsync(Ask("È urgente?") with { ResponseSchema = OutputSchema }, CancellationToken.None);

        Assert.Equal((AgentModelReplyKind.Unavailable, reason), (reply.Kind, reply.Text));
        Assert.Equal(2, setup.Handler.Bodies.Count);
    }

    [Theory]
    [InlineData("Hai due prenotazioni a gennaio.", AgentPlainWords.Any, true)]
    [InlineData("Per quante persone?", AgentPlainWords.Questions, true)]
    [InlineData("Per quale casa? Dimmelo e procedo.", AgentPlainWords.Questions, true)]
    [InlineData("Ho creato la prenotazione.", AgentPlainWords.Questions, false)]
    [InlineData("Ho creato la prenotazione. Serve altro? Dimmelo.", AgentPlainWords.Questions, false)]
    [InlineData("Le trovi in /app/bookings?status=confirmed e nel calendario", AgentPlainWords.Questions, false)]
    [InlineData("Per quante persone?", AgentPlainWords.None, false)]
    [InlineData("Ecco: {\"urgent\":", AgentPlainWords.Any, false)]
    [InlineData("<function=cleaning__find_window>", AgentPlainWords.Any, false)]
    public async Task DecideAsync_WordsInThePlaceOfTheForm_AreEnoughOnlyWhenTheCallerSaysSo(string text, AgentPlainWords words, bool areEnough)
    {
        var setup = new AgentModelSetup(Options(), ChatText(text), ChatText(text));

        var reply = await setup.Model.DecideAsync(Ask("Quante?") with { ResponseSchema = OutputSchema, PlainWords = words }, CancellationToken.None);

        Assert.Equal(areEnough ? (AgentModelReplyKind.Text, text) : (AgentModelReplyKind.Unavailable, AgentModelReasons.InvalidAnswer), (reply.Kind, reply.Text));
        Assert.Equal(areEnough ? 1 : 2, setup.Handler.Bodies.Count);
    }

    [Theory]
    [InlineData("<tool_call>\n<function=cleaning__find_window>\n<parameter=bookingId>\n12\n</parameter>\n</function>\n</tool_call>")]
    [InlineData("<function=cleaning.find_window><parameter=bookingId>12</parameter></function>")]
    [InlineData("<tool_call>{\"name\":\"cleaning__find_window\",\"arguments\":{\"bookingId\":\"12\"}}</tool_call>")]
    [InlineData("<tool_call>\n<function=cleaning__find_window>\n<parameter=bookingId>\n12\n</parameter>")]
    [InlineData("<tool_call><function=cleaning__find_window><parameter=bookingId>12</parameter></tool_call>")]
    public async Task DecideAsync_CallWrittenInTheText_IsACall(string text)
    {
        var setup = new AgentModelSetup(Options(), ChatText(text));

        var reply = await setup.Model.DecideAsync(Ask("Vai") with { Tools = [FindWindow], ResponseSchema = OutputSchema }, CancellationToken.None);

        Assert.Equal((AgentModelReplyKind.ToolCall, "cleaning.find_window", "12"), (reply.Kind, reply.ToolName, reply.Arguments?.GetProperty("bookingId").GetString()));
        Assert.Single(setup.Handler.Bodies);
    }

    [Theory]
    [InlineData("L'ospite scrive: <function=cleaning__find_window><parameter=bookingId>12</parameter></function>", AgentModelReasons.InvalidAnswer)]
    [InlineData("<function=supplier__pay></function>", AgentModelReasons.UnknownTool)]
    [InlineData("<function=cleaning__find_window><parameter=bookingId>12</parameter><parameter=note>a me", AgentModelReasons.InvalidAnswer)]
    [InlineData("<function=cleaning__find_window></function>", AgentModelReasons.InvalidArguments)]
    public async Task DecideAsync_CallWrittenInTheText_HasToBeAllowedAndWhole(string text, string reason)
    {
        var setup = new AgentModelSetup(Options(), ChatText(text), ChatText(text));

        var reply = await setup.Model.DecideAsync(Ask("Vai") with { Tools = [FindWindow], ResponseSchema = OutputSchema }, CancellationToken.None);

        Assert.Equal((AgentModelReplyKind.Unavailable, reason), (reply.Kind, reply.Text));
    }

    [Fact]
    public async Task DecideAsync_AnswerRefusedByTheProvider_IsNotAskedAgain()
    {
        var setup = new AgentModelSetup(Options(), Ok("""{"choices":[{"finish_reason":"content_filter","message":{"content":""}}]}"""));

        var reply = await setup.Model.DecideAsync(Ask("Vai"), CancellationToken.None);

        Assert.Equal((AgentModelReplyKind.Unavailable, AgentModelReasons.Refused), (reply.Kind, reply.Text));
        Assert.Single(setup.Handler.Bodies);
    }

    [Theory]
    [InlineData("<html>bad gateway</html>")]
    [InlineData("{}")]
    [InlineData("""{"choices":[]}""")]
    [InlineData("""{"choices":[{"message":null}]}""")]
    [InlineData("[]")]
    public async Task DecideAsync_MalformedResponse_IsUnavailable(string body)
    {
        var setup = new AgentModelSetup(Options(), Ok(body));

        var reply = await setup.Model.DecideAsync(Ask("Vai"), CancellationToken.None);

        Assert.Equal((AgentModelReplyKind.Unavailable, AgentModelReasons.MalformedResponse), (reply.Kind, reply.Text));
        Assert.Single(setup.Settled);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task DecideAsync_ProviderError_IsUnavailableAndChargesOnlyTheQuestion(HttpStatusCode status)
    {
        var setup = new AgentModelSetup(Options(), Status(status));

        var reply = await setup.Model.DecideAsync(Ask("Vai"), CancellationToken.None);

        Assert.Equal((AgentModelReplyKind.Unavailable, AgentModelReasons.ProviderError, true), (reply.Kind, reply.Text, reply.ProviderConfigured));
        Assert.Single(setup.Handler.Bodies);
        Assert.Equal([setup.Reserved[0] - 700], setup.Settled);
        Assert.Equal((setup.Settled[0], 0L), (reply.PromptTokens, reply.CompletionTokens));
    }

    [Fact]
    public async Task DecideAsync_Timeout_IsUnavailable()
    {
        var setup = new AgentModelSetup(Options(), _ => throw new TaskCanceledException("timeout", new TimeoutException()));

        var reply = await setup.Model.DecideAsync(Ask("Vai"), CancellationToken.None);

        Assert.Equal((AgentModelReplyKind.Unavailable, AgentModelReasons.ProviderTimeout), (reply.Kind, reply.Text));
        Assert.Single(setup.Settled);
    }

    [Fact]
    public async Task DecideAsync_CancelledByTheCaller_RaisesAndSettles()
    {
        using var cancelled = new CancellationTokenSource();
        var setup = new AgentModelSetup(Options(), _ =>
        {
            cancelled.Cancel();
            throw new TaskCanceledException();
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => setup.Model.DecideAsync(Ask("Vai"), cancelled.Token));

        Assert.Single(setup.Settled);
    }

    [Fact]
    public async Task DecideAsync_NoCreditLeft_NeverReachesTheProvider()
    {
        var setup = new AgentModelSetup(Options()) { Refusal = _ => new AiCreditExhaustedException() };

        var reply = await setup.Model.DecideAsync(Ask("Vai"), CancellationToken.None);

        Assert.Equal((AgentModelReplyKind.OutOfCredit, 0, 0, true), (reply.Kind, reply.PromptTokens, reply.CompletionTokens, reply.ProviderConfigured));
        Assert.Empty(setup.Handler.Bodies);
        Assert.Empty(setup.Ledger.Records);
    }

    [Fact]
    public async Task DecideAsync_CreditEndsBeforeTheCorrection_ReportsTheTokensAlreadyUsed()
    {
        var setup = new AgentModelSetup(Options(), ChatCall("supplier__pay", "{}")) { Refusal = call => call == 2 ? new AiCreditExhaustedException() : null };

        var reply = await setup.Model.DecideAsync(Ask("Vai") with { Tools = [FindWindow] }, CancellationToken.None);

        Assert.Equal((AgentModelReplyKind.OutOfCredit, 90, 10), (reply.Kind, reply.PromptTokens, reply.CompletionTokens));
        Assert.Single(setup.Handler.Bodies);
    }

    [Fact]
    public async Task DecideAsync_PlatformBudgetFinished_IsNotTheCreditOfTheOrg()
    {
        var setup = new AgentModelSetup(Options()) { Refusal = _ => new AiBudgetExceededException() };

        var reply = await setup.Model.DecideAsync(Ask("Vai"), CancellationToken.None);

        Assert.Equal((AgentModelReplyKind.Unavailable, AgentModelReasons.PlatformBudget), (reply.Kind, reply.Text));
        Assert.Empty(setup.Handler.Bodies);
    }

    [Theory]
    [InlineData(AiOptions.StubProvider, "sk-test")]
    [InlineData(AiOptions.DeepSeekProvider, "")]
    public async Task DecideAsync_NoProvider_DecidesNothingAndCostsNothing(string provider, string key)
    {
        var options = Options(provider);
        options.ApiKey = key;
        var setup = new AgentModelSetup(options);

        var reply = await setup.Model.DecideAsync(Ask("Vai") with { Tools = [FindWindow] }, CancellationToken.None);

        Assert.Equal((AgentModelReplyKind.Unavailable, AgentModelReasons.NotConfigured, false), (reply.Kind, reply.Text, reply.ProviderConfigured));
        Assert.Empty(setup.Reserved);
        Assert.Empty(setup.Handler.Bodies);
    }

    [Fact]
    public async Task DecideAsync_ChargesTheOrgOfTheRequestAndGivesTheScopeBack()
    {
        var other = Guid.NewGuid();
        var setup = new AgentModelSetup(Options(), ChatText("ok"));

        using (AiCreditScope.Enter(other))
        {
            await setup.Model.DecideAsync(Ask("Vai") with { Purpose = AgentTokenPurposes.Updates }, CancellationToken.None);
            Assert.Equal(other, AiCreditScope.Current);
        }

        Assert.Equal([OrgId], setup.Payers);
        Assert.Equal("updates", Assert.Single(setup.Ledger.Records).Purpose);
    }

    [Fact]
    public async Task DecideAsync_PersonalData_NeverLeavesAndNamesComeBackOnlyInTheArguments()
    {
        var setup = new AgentModelSetup(Options(), ChatCall("supplier__request", """{"supplier":"[fornitore_1]","text":"Arriva [ospite_1]"}""", "Chiedo a [fornitore_1]"));
        setup.Directory.People = [new AgentPromptPerson(AgentPersonKind.Guest, "Maria Rossi"), new AgentPromptPerson(AgentPersonKind.Supplier, "Marco Bianchi")];

        var reply = await setup.Model.DecideAsync(
            Ask("Maria Rossi (maria@example.com, 338 123 4567, codice porta 4821) vuole Marco Bianchi") with { System = "Sei l'agente di Marco Bianchi", Tools = [Request] },
            CancellationToken.None);

        Assert.Equal("Chiedo a [fornitore_1]", reply.Text);
        Assert.Equal(("Marco Bianchi", "Arriva Maria Rossi"), (reply.Arguments!.Value.GetProperty("supplier").GetString(), reply.Arguments.Value.GetProperty("text").GetString()));
        var sent = setup.Handler.Bodies[0];
        foreach (var secret in new[] { "Maria", "Rossi", "Marco", "Bianchi", "example.com", "4567", "4821" })
            Assert.DoesNotContain(secret, sent, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(OrgId, setup.Directory.AskedFor);
        Assert.DoesNotContain("Maria", setup.Logger.AllOutput, StringComparison.Ordinal);
        Assert.DoesNotContain("sk-test", setup.Logger.AllOutput, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Scrivi a [email]")]
    [InlineData("Scrivi a [ospite_8]")]
    public async Task DecideAsync_HiddenValueInTheArguments_NeverReachesTheTool(string text)
    {
        var arguments = JsonSerializer.Serialize(new { supplier = "s1", text });
        var setup = new AgentModelSetup(Options(), ChatCall("supplier__request", arguments), ChatCall("supplier__request", arguments));

        var reply = await setup.Model.DecideAsync(Ask("Vai") with { Tools = [Request] }, CancellationToken.None);

        Assert.Equal((AgentModelReplyKind.Unavailable, AgentModelReasons.InvalidArguments), (reply.Kind, reply.Text));
        Assert.Contains("$.text: hidden_or_unknown_placeholder", setup.Handler.Bodies[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task DecideAsync_ShieldOfTheCaller_KeepsTheNumbersBetweenTwoCalls()
    {
        var setup = new AgentModelSetup(Options(), ChatText("ok [ospite_1]"), ChatText("ok"));
        var shield = new AgentPromptShield();
        shield.Know([new AgentPromptPerson(AgentPersonKind.Guest, "Maria Rossi"), new AgentPromptPerson(AgentPersonKind.Guest, "Anna Verdi")]);

        using (AgentPromptShield.Enter(shield))
        {
            var reply = await setup.Model.DecideAsync(Ask("Maria Rossi"), CancellationToken.None);
            await setup.Model.DecideAsync(Ask("Anna Verdi e Maria Rossi"), CancellationToken.None);
            Assert.Equal("ok Maria Rossi", shield.Restore(reply.Text!));
        }

        Assert.Contains("[ospite_2] e [ospite_1]", setup.Handler.Bodies[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task DecideAsync_History_PairsEachCallWithItsResultAndTellsTheRestInWords()
    {
        IReadOnlyList<AgentModelMessage> history =
        [
            new(AgentModelRole.User, "Vai"),
            new(AgentModelRole.Assistant, "", "call:1", "cleaning.find_window", """{"bookingId":"b1"}"""),
            new(AgentModelRole.Tool, """{"from":"11:00"}""", "call:1", "cleaning.find_window"),
            new(AgentModelRole.Tool, "orfano", "call:9", "supplier.request"),
            new(AgentModelRole.Assistant, "Fatto"),
        ];
        var chat = new AgentModelSetup(Options(), ChatText("ok"));
        var anthropic = new AgentModelSetup(Options(AiOptions.AnthropicProvider, "messages-history"), Message("""[{"type":"text","text":"ok"}]"""));

        await chat.Model.DecideAsync(Ask("x") with { Messages = history, Tools = [FindWindow] }, CancellationToken.None);
        await anthropic.Model.DecideAsync(Ask("x") with { Messages = history, Tools = [FindWindow] }, CancellationToken.None);

        var sent = Json(chat.Handler.Bodies[0]).GetProperty("messages").EnumerateArray().ToList();
        Assert.Equal(["system", "user", "assistant", "tool", "user", "assistant", "user"], sent.Select(message => message.GetProperty("role").GetString()));
        Assert.Equal("cleaning__find_window", sent[2].GetProperty("tool_calls")[0].GetProperty("function").GetProperty("name").GetString());
        Assert.Equal(sent[2].GetProperty("tool_calls")[0].GetProperty("id").GetString(), sent[3].GetProperty("tool_call_id").GetString());
        Assert.Contains("orfano", sent[4].GetProperty("content").GetString(), StringComparison.Ordinal);
        var blocks = Json(anthropic.Handler.Bodies[0]).GetProperty("messages");
        Assert.Equal("b1", blocks[1].GetProperty("content")[0].GetProperty("input").GetProperty("bookingId").GetString());
        Assert.Equal(("tool_result", "call_1"), (blocks[2].GetProperty("content")[0].GetProperty("type").GetString(), blocks[2].GetProperty("content")[0].GetProperty("tool_use_id").GetString()));
    }

    [Fact]
    public async Task DecideAsync_ToolWhoseSchemaCannotBeEnforced_IsNotOffered()
    {
        var setup = new AgentModelSetup(Options(), ChatText("ok"));

        await setup.Model.DecideAsync(Ask("Vai") with { Tools = [FindWindow, Request with { InputSchema = """{"type":"object","patternProperties":{}}""" }] }, CancellationToken.None);

        Assert.Single(Json(setup.Handler.Bodies[0]).GetProperty("tools").EnumerateArray());
        Assert.Contains("supplier.request", setup.Logger.AllOutput, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DecideAsync_UnknownPurpose_IsAMistakeOfTheCaller() =>
        await Assert.ThrowsAsync<ArgumentException>(() => new AgentModelSetup(Options()).Model.DecideAsync(Ask("Vai") with { Purpose = "other" }, CancellationToken.None));

    [Theory]
    [InlineData("cleaning.find_window", "cleaning__find_window")]
    [InlineData("mcp:server/tool", "mcp_server_tool")]
    public void WireName_HasOnlyTheCharactersTheProvidersAccept(string name, string expected) => Assert.Equal(expected, AgentToolSet.WireName(name));

    [Fact]
    public void WireName_LongNames_StayDifferentAndShort()
    {
        var first = AgentToolSet.WireName(new string('a', 80) + "1");
        var second = AgentToolSet.WireName(new string('a', 80) + "2");

        Assert.Equal((64, 64), (first.Length, second.Length));
        Assert.NotEqual(first, second);
    }

    [Theory]
    [InlineData(AiOptions.CompatibleProvider, """{"choices":[{"finish_reason":"stop","message":{"role":"assistant","content":"ok"}}],"usage":{"prompt_tokens":90,"completion_tokens":10,"prompt_tokens_details":{"cached_tokens":64}}}""", 90)]
    [InlineData(AiOptions.AnthropicProvider, """{"id":"msg_1","type":"message","role":"assistant","model":"small-model","content":[{"type":"text","text":"ok"}],"stop_reason":"end_turn","stop_sequence":null,"usage":{"input_tokens":26,"output_tokens":10,"cache_read_input_tokens":64,"cache_creation_input_tokens":0}}""", 90)]
    public async Task DecideAsync_TokensOfTheCacheOfTheProvider_AreToldApart(string provider, string body, int prompt)
    {
        var setup = new AgentModelSetup(Options(provider, $"cache-{provider}"), Ok(body));

        var reply = await setup.Model.DecideAsync(Ask("Ciao") with { Label = new AgentModelCallLabel(OrgId, "understand", 1) }, CancellationToken.None);

        Assert.Equal((prompt, 64, 10), (reply.PromptTokens, reply.CachedTokens, reply.CompletionTokens));
        Assert.Contains("stage understand, round 1, 90 tokens in, 64 of them cached, 10 out, result ok", setup.Logger.AllOutput, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DecideAsync_AnswerInAShortForm_PutsTheRulesFirstAndCorrectsTheSpelling()
    {
        var setup = new AgentModelSetup(Options(), ChatText("""{"Urgent":"true","note":null}"""));

        var reply = await setup.Model.DecideAsync(Ask("È urgente?") with { ResponseSchema = OutputSchema, ResponseOutline = AgentJsonSchema.Parse(OutputSchema).Outline() }, CancellationToken.None);

        Assert.Equal((AgentModelReplyKind.Structured, 1), (reply.Kind, reply.Calls));
        Assert.Equal("""{"urgent":true}""", reply.Arguments!.Value.GetRawText());
        var system = Json(setup.Handler.Bodies[0]).GetProperty("messages")[0].GetProperty("content").GetString()!;
        Assert.EndsWith("Sei un agente", system, StringComparison.Ordinal);
        Assert.Contains("{urgent: boolean}", system, StringComparison.Ordinal);
        Assert.DoesNotContain(OutputSchema, system, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task DecideAsync_AnswersThatCannotBeRead_AreNotAskedMoreThanAllowed(int most)
    {
        var setup = new AgentModelSetup(Options(), ChatText("non lo so"), ChatText("Luca Rossi dice di no"));

        var reply = await setup.Model.DecideAsync(Ask("È urgente?") with { ResponseSchema = OutputSchema, MaxCalls = most, Label = new AgentModelCallLabel(OrgId, "compose", 1) }, CancellationToken.None);

        Assert.Equal((AgentModelReplyKind.Unavailable, most, most), (reply.Kind, reply.Calls, setup.Handler.Bodies.Count));
        Assert.Contains($"round {most}, 90 tokens in, 0 of them cached, 10 out, result {AgentModelReasons.InvalidAnswer}", setup.Logger.AllOutput, StringComparison.Ordinal);
        Assert.DoesNotContain("urgente", setup.Logger.AllOutput, StringComparison.Ordinal);
        Assert.DoesNotContain("Rossi", setup.Logger.AllOutput, StringComparison.Ordinal);
    }

    private static AgentModelRequest Ask(string text) =>
        new(OrgId, "Sei un agente", [new AgentModelMessage(AgentModelRole.User, text)], [], null, AiModelTier.Economy, 700, AgentTokenPurposes.Agents);

    private static Func<int, HttpResponseMessage> Urgent => ChatText("""{"urgent":true}""");

    private static AiOptions Held(string model)
    {
        var options = Options(model: model);
        options.AnswerFormat = AiOptions.SchemaAnswers;
        return options;
    }

    private static string? FormOf(string body) => Json(body).TryGetProperty("response_format", out var held) ? held.GetProperty("type").GetString() : null;

    private static AiOptions Options(string provider = AiOptions.CompatibleProvider, string model = "small-model") => new()
    {
        Provider = provider,
        ApiKey = "sk-test",
        Model = model,
        OpenAiBaseUrl = "https://ai.example/v1",
        AnthropicBaseUrl = "https://anthropic.example",
    };

    private static JsonElement Json(string text)
    {
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static Func<int, HttpResponseMessage> Ok(string body) => _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static Func<int, HttpResponseMessage> Message(string content, string stopReason = "end_turn") => Ok(
        $$$"""{"id":"msg_1","type":"message","role":"assistant","model":"small-model","content":{{{content}}},"stop_reason":"{{{stopReason}}}","stop_sequence":null,"usage":{"input_tokens":50,"output_tokens":5}}""");

    private static Func<int, HttpResponseMessage> Status(HttpStatusCode status) => _ => new HttpResponseMessage(status) { Content = new StringContent("{}") };

    private static Func<int, HttpResponseMessage> ChatText(string text) => Ok(JsonSerializer.Serialize(new
    {
        choices = new[] { new { finish_reason = "stop", message = new { role = "assistant", content = text } } },
        usage = new { prompt_tokens = 90, completion_tokens = 10 },
    }));

    private static Func<int, HttpResponseMessage> ChatCall(string tool, string arguments, string? text = null) => Ok(JsonSerializer.Serialize(new
    {
        choices = new[]
        {
            new
            {
                finish_reason = "tool_calls",
                message = new { role = "assistant", content = text, tool_calls = new[] { new { id = "call_a", type = "function", function = new { name = tool, arguments } } } },
            },
        },
        usage = new { prompt_tokens = 90, completion_tokens = 10 },
    }));
}
