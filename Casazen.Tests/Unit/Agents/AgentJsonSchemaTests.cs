using System.Text.Json;
using Casazen.Core.Agents.Models;
using Xunit;

namespace Casazen.Tests.Unit.Agents;

public class AgentJsonSchemaTests
{
    [Theory]
    [InlineData("""{"type":"string"}""", "\"a\"", "1")]
    [InlineData("""{"type":["string","null"]}""", "null", "true")]
    [InlineData("""{"type":"integer"}""", "3.0", "3.5")]
    [InlineData("""{"type":"number","minimum":0,"maximum":60}""", "60", "60.01")]
    [InlineData("""{"type":"number","exclusiveMinimum":0}""", "0.1", "0")]
    [InlineData("""{"type":"number","multipleOf":0.5}""", "1.5", "1.2")]
    [InlineData("""{"enum":["a",1,null]}""", "1", "\"b\"")]
    [InlineData("""{"const":{"a":1}}""", """{"a":1}""", """{"a":2}""")]
    [InlineData("""{"type":"string","minLength":2,"maxLength":3}""", "\"\\ud83d\\ude00\\ud83d\\ude00\\ud83d\\ude00\"", "\"abcd\"")]
    [InlineData("""{"type":"string","pattern":"^\\d{2}$"}""", "\"12\"", "\"12\\n\"")]
    [InlineData("""{"type":"string","pattern":"^\\d+$"}""", "\"12\"", "\"\u0661\u0662\"")]
    [InlineData("""{"type":"string","format":"date"}""", "\"2026-12-27\"", "\"27/12/2026\"")]
    [InlineData("""{"type":"string","format":"date-time"}""", "\"2026-12-27T10:00:00Z\"", "\"2026-12-27\"")]
    [InlineData("""{"type":"string","format":"time"}""", "\"10:30\"", "\"25:00\"")]
    [InlineData("""{"type":"string","format":"uuid"}""", "\"6f9619ff-8b86-d011-b42d-00cf4fc964ff\"", "\"6f9619ff\"")]
    [InlineData("""{"type":"string","format":"email"}""", "\"a@example.com\"", "\"A <a@example.com>\"")]
    [InlineData("""{"type":"string","format":"uri"}""", "\"https://example.com/a\"", "\"javascript:alert(1)\"")]
    [InlineData("""{"type":"array","minItems":1,"maxItems":2,"uniqueItems":true,"items":{"type":"integer"}}""", "[1,2]", "[1,1]")]
    [InlineData("""{"type":"object","additionalProperties":{"type":"integer"}}""", """{"x":1}""", """{"x":"1"}""")]
    [InlineData("""{"type":"object","minProperties":1}""", """{"x":1}""", "{}")]
    [InlineData("""{"anyOf":[{"type":"string"},{"type":"integer"}]}""", "1", "true")]
    [InlineData("""{"oneOf":[{"type":"integer"},{"type":"number","minimum":10}]}""", "3", "12")]
    [InlineData("""{"allOf":[{"type":"integer"},{"minimum":2}]}""", "2", "1")]
    [InlineData("""{"not":{"type":"null"}}""", "1", "null")]
    [InlineData("""{"$defs":{"day":{"type":"string","format":"date"}},"type":"object","properties":{"at":{"$ref":"#/$defs/day"}}}""", """{"at":"2026-12-27"}""", """{"at":"x"}""")]
    public void Validate_AcceptsTheValidValueAndRefusesTheOther(string schema, string valid, string invalid)
    {
        var parsed = AgentJsonSchema.Parse(schema);

        Assert.Empty(parsed.Validate(Json(valid)));
        Assert.NotEmpty(parsed.Validate(Json(invalid)));
    }

    [Fact]
    public void Validate_ErrorsCarryPathAndCodeButNeverTheValueNorAnUnknownName()
    {
        var schema = AgentJsonSchema.Parse(
            """{"type":"object","properties":{"guests":{"type":"array","items":{"type":"object","properties":{"age":{"type":"integer"}}}},"day":{"type":"string"}},"required":["day"],"additionalProperties":false}""");

        var errors = schema.Validate(Json("""{"guests":[{"age":1},{"age":"Maria Rossi"}],"IT60X0542811101000000123456":true}"""));

        Assert.Equal(["$.day: required", "$.guests[1].age: type", "$: unexpected_member"], errors);
    }

    [Fact]
    public void Validate_DuplicatedMember_ChecksBothValues()
    {
        var schema = AgentJsonSchema.Parse("""{"type":"object","properties":{"amount":{"type":"number","maximum":60}}}""");

        Assert.NotEmpty(schema.Validate(Json("""{"amount":900,"amount":10}""")));
    }

    [Fact]
    public void Validate_SchemaThatRefersToItself_EndsWithAnError()
    {
        Assert.NotEmpty(AgentJsonSchema.Parse("""{"$ref":"#"}""").Validate(Json("1")));
        Assert.Empty(AgentJsonSchema.Parse("""{"type":"object","properties":{"next":{"$ref":"#"}},"additionalProperties":false}""").Validate(Json("""{"next":{"next":{}}}""")));
    }

    [Fact]
    public void Validate_ManyErrors_StopsAtTheLimit()
    {
        var schema = AgentJsonSchema.Parse("""{"type":"array","items":{"type":"string"}}""");

        Assert.Equal(AgentJsonSchema.MaxErrors, schema.Validate(Json($"[{string.Join(',', Enumerable.Range(0, 500))}]")).Count);
    }

    [Fact]
    public void Validate_PatternThatNeverEnds_CountsAsNotMatched()
    {
        var schema = AgentJsonSchema.Parse("""{"type":"string","pattern":"^(a+)+$"}""");

        Assert.Equal(["$: pattern"], schema.Validate(Json($"\"{new string('a', 40)}!\"")));
    }

    [Theory]
    [InlineData("")]
    [InlineData("{")]
    [InlineData("[]")]
    [InlineData("""{"type":"text"}""")]
    [InlineData("""{"type":"object","patternProperties":{}}""")]
    [InlineData("""{"type":"string","format":"iban"}""")]
    [InlineData("""{"type":"string","pattern":"("}""")]
    [InlineData("""{"$ref":"#/$defs/missing"}""")]
    [InlineData("""{"$ref":"https://example.com/schema.json"}""")]
    [InlineData("""{"type":"object","properties":{"a":{"maxLenght":3}}}""")]
    public void Parse_SchemaThatCannotBeEnforcedInFull_Raises(string schema) =>
        Assert.ThrowsAny<JsonException>(() => AgentJsonSchema.Parse(schema));

    [Fact]
    public void KeepDeclared_DropsWhatTheSchemaDoesNotNameAtEveryLevel()
    {
        var schema = AgentJsonSchema.Parse(
            """{"type":"object","properties":{"day":{"type":"string"},"people":{"type":"array","items":{"type":"object","properties":{"age":{"type":"integer"}}}},"extra":{"type":"object"}}}""");

        var kept = schema.KeepDeclared(Json("""{"day":"x","command":"pay","people":[{"age":3,"tool":"y"}],"extra":{"z":1}}"""));

        Assert.Equal("""{"day":"x","people":[{"age":3}],"extra":{}}""", kept.GetRawText());
    }

    [Theory]
    [InlineData("""{"type":"object","properties":{"id":{"type":"string","format":"uuid","description":"The stay."},"nights":{"type":"integer","minimum":1,"maximum":30}},"required":["id"],"additionalProperties":false}""", "{id: uuid /*The stay*/, nights?: integer 1..30}")]
    [InlineData("""{"type":"array","maxItems":3,"items":{"enum":["a","b"]}}""", "(\"a\"|\"b\")[] ≤3")]
    [InlineData("""{"$defs":{"day":{"type":["string","null"],"format":"date"}},"type":"object","properties":{"at":{"$ref":"#/$defs/day"}}}""", "{at?: date}")]
    [InlineData("""{"anyOf":[{"type":"string","maxLength":10},{"type":"null"},{"type":"boolean"}]}""", "string ≤10|boolean")]
    [InlineData("""{"type":"object"}""", "object")]
    public void Outline_SaysTheSameInAShorterWay(string schema, string outline) => Assert.Equal(outline, AgentJsonSchema.Parse(schema).Outline());

    [Theory]
    [InlineData("""{"Status":"DONE","tools":"a.b","amount":"70.5","notAsked":1,"note":null,"isReady":"true"}""", """{"status":"done","tools":["a.b"],"amount":70.5,"isReady":true}""")]
    [InlineData("""{"status":"need_more","tools":["a.b",null],"note":12}""", """{"status":"needMore","tools":["a.b"],"note":"12"}""")]
    [InlineData("""{"status":"other","amount":"seventy"}""", """{"status":"other","amount":"seventy"}""")]
    public void Fit_CorrectsTheSpellingAndNothingElse(string written, string fitted)
    {
        var schema = AgentJsonSchema.Parse(
            """{"type":"object","properties":{"status":{"enum":["done","needMore"]},"tools":{"type":"array","items":{"type":"string"}},"amount":{"type":"number"},"note":{"type":"string"},"isReady":{"type":"boolean"}},"required":["status"]}""");

        Assert.Equal(fitted, schema.Fit(Json(written)).GetRawText());
    }

    private static JsonElement Json(string text)
    {
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }
}
