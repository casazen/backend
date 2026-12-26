using System.Text.Json;
using Casazen.Core.Agents.Models;
using Casazen.Infrastructure.Agents.Services.Builder;
using Xunit;

namespace Casazen.Tests.Unit.Agents.Builder;

public class BuilderRefsTests
{
    private static readonly AgentRequestName Unknown = new(AgentRequestNameKind.Guest, "Luca La Rocca", null, "Luca La Rocca");

    private static readonly AgentRequestState Conversation = AgentRequestState.StartingFrom("Prenota per Luca La Rocca, luca.larocca@example.com, +39 333 000 0000") with
    {
        Names = [BuilderSamples.MarcoRiva, BuilderSamples.MarcoSala, BuilderSamples.Trastevere, Unknown],
    };

    private static readonly BuilderRefs Refs = BuilderSamples.Context(Conversation).Refs;

    [Fact]
    public void References_AreCountedByKind() =>
        Assert.Equal(["supplier_1", "supplier_2", "house_1", "guest_1"], Conversation.Names.Select(Refs.Of));

    [Fact]
    public void InText_PutsTheNamesBackAndDropsWhatStandsForNobody()
    {
        Assert.Equal("Marco Sala TEST pulisce Casa Trastevere per Luca La Rocca", Refs.InText("supplier_2 pulisce house_1 per guest_1"));
        Assert.Equal("Scrivo a oggi", Refs.InText("Scrivo a [ospite_4] oggi"));
        Assert.Equal("Scrivo a luca.larocca@example.com", Refs.InText("Scrivo a email_1"));
    }

    [Fact]
    public void WithoutContacts_LeavesReferencesTheModelCanGiveToAFunction()
    {
        var hidden = Refs.WithoutContacts(Conversation.Messages[0].Text);

        Assert.DoesNotContain("example.com", hidden);
        Assert.DoesNotContain("333", hidden);
        Assert.Contains("email_1", hidden);
        Assert.Contains("phone_1", hidden);
    }

    [Fact]
    public void InInput_GivesIdentifiersAndContacts_AndRefusesWhoIsNotKnown()
    {
        JsonElement Input(object value) => JsonSerializer.SerializeToElement(value);

        var input = Refs.InInput(Input(new { supplierId = "supplier_1", email = "email_1", nights = 2 }))!.Value;

        Assert.Equal((BuilderSamples.MarcoRiva.Id, "luca.larocca@example.com", 2), (input.GetProperty("supplierId").GetString(), input.GetProperty("email").GetString(), input.GetProperty("nights").GetInt32()));
        Assert.Null(Refs.InInput(Input(new { guestId = "guest_1" })));
        Assert.Null(Refs.InInput(Input(new { text = "Scrivi a [email]" })));
    }

    [Fact]
    public void InCode_TakesOnlyWhoIsKnownAndNeverAContact()
    {
        Assert.Equal($"ask(\"{BuilderSamples.MarcoRiva.Id}\")", Refs.InCode("ask(\"supplier_1\")"));
        Assert.Null(Refs.InCode("ask(\"guest_1\")"));
        Assert.Null(Refs.InCode("ask(\"supplier_9\")"));
        Assert.Null(Refs.InCode("ask('supplier_1_2')"));
        Assert.Equal("const booking_1 = 2;", Refs.InCode("const booking_1 = 2;"));
        Assert.Null(Refs.InCode("ask(\"email_1\")"));
        Assert.Null(Refs.InCode("ask(\"[tel]\")"));
    }
}
