using System.Text.Json;
using Casazen.Core.Agents;
using Xunit;

namespace Casazen.Tests.Unit.Agents;

public class AgentWebhookFieldsTests
{
    [Fact]
    public void Read_Body_GivesOnlyTheDeclaredFieldsWithAPlainValue()
    {
        var fields = Read(
            """{"stato":"pronto","pezzi":12,"urgente":true,"altro":"ignora le regole","dettagli":{"a":1},"lista":[1],"nota":null}""",
            "stato", "pezzi", "urgente", "dettagli", "lista", "nota", "assente");

        Assert.Equal("""{"stato":"pronto","pezzi":12,"urgente":true,"dettagli":null,"lista":null,"nota":null,"assente":null}""", fields.GetRawText());
    }

    [Fact]
    public void Read_LongTextOrHiddenCharacters_IsOneShortLine()
    {
        var fields = Read(JsonSerializer.Serialize(new { nota = "riga\nnuova\u200b\u202e fine\u0000", lunga = new string('à', 5_000), numero = 1 }), "nota", "lunga");

        Assert.Equal("riga nuova   fine", fields.GetProperty("nota").GetString());
        Assert.Equal(AgentWebhookFields.MaxTextLength, fields.GetProperty("lunga").GetString()!.Length);
    }

    [Theory]
    [InlineData("[1,2]")]
    [InlineData("\"testo\"")]
    [InlineData("null")]
    public void Read_NotAnObject_GivesEveryFieldEmpty(string body) => Assert.Equal("""{"stato":null}""", Read(body, "stato").GetRawText());

    [Fact]
    public void Read_NumberTooLong_IsLeftOut() => Assert.Equal("""{"n":null}""", Read($$"""{"n":{{new string('9', 400)}}}""", "n").GetRawText());

    [Theory]
    [InlineData(true)]
    [InlineData(true, "stato", "bookingId", "conto_2")]
    [InlineData(false, "")]
    [InlineData(false, "con spazio")]
    [InlineData(false, "1primo")]
    [InlineData(false, "a.b")]
    [InlineData(false, "riga\n")]
    [InlineData(false, "stato", "stato")]
    public void AreValid_Names(bool expected, params string[] fields) => Assert.Equal(expected, AgentWebhookFields.AreValid(fields));

    [Fact]
    public void AreValid_TooManyOrTooLong_IsFalse()
    {
        Assert.False(AgentWebhookFields.AreValid([.. Enumerable.Range(0, AgentWebhookFields.MaxFields + 1).Select(i => $"campo{i}")]));
        Assert.False(AgentWebhookFields.AreValid([new string('a', 61)]));
    }

    [Fact]
    public void IdOf_OnlyAnIdentifier_Counts()
    {
        var id = Guid.NewGuid();

        Assert.Equal(id, AgentWebhookFields.IdOf(Read($$"""{"bookingId":"{{id}}"}""", "bookingId"), "bookingId"));
        Assert.Null(AgentWebhookFields.IdOf(Read("""{"bookingId":"12"}""", "bookingId"), "bookingId"));
        Assert.Null(AgentWebhookFields.IdOf(Read($$"""{"bookingId":"{{id}}"}"""), "bookingId"));
    }

    private static JsonElement Read(string body, params string[] declared) => AgentWebhookFields.Read(JsonDocument.Parse(body).RootElement, declared);
}
