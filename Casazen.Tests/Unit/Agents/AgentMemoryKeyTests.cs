using Casazen.Core.Agents;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Xunit;

namespace Casazen.Tests.Unit.Agents;

public class AgentMemoryKeyTests
{
    private static readonly Guid Org = Guid.Parse("11111111-1111-1111-1111-111111111111");

    private static AgentMemoryKey Key(string text, string? subject = null) => AgentMemoryKey.Of(text, Org, subject);

    [Theory]
    [InlineData("Il check-out è alle 11:00", "Il check out è alle 11")]
    [InlineData("La domenica contatta prima Marco", "Contattare prima Marco la domenica")]
    [InlineData("Biancheria doppia per ogni soggiorno", "Per ogni soggiorno, biancheria doppia")]
    [InlineData("Check-in from 3 pm", "Il check-in è dalle 15:00")]
    public void Of_TheSameThingSaidInAnotherWay_IsTheSameKey(string one, string two) => Assert.Equal(Key(one).ToString(), Key(two).ToString());

    [Theory]
    [InlineData("Il check-out è alle 11:00", "Il check-out è alle 10:00")]
    [InlineData("Le pulizie costano 60 €", "Le pulizie costano 75 euro")]
    [InlineData("Gli animali sono ammessi", "Gli animali non sono ammessi")]
    [InlineData("La domenica contatta prima Marco", "La domenica contatta prima Lucia")]
    [InlineData("Dogs are allowed", "I cani non sono ammessi")]
    public void Contradicts_TwoThingsThatCannotBothBeTrue_IsTrue(string one, string two)
    {
        Assert.True(Key(one).Contradicts(Key(two)));
        Assert.True(Key(two).Contradicts(Key(one)));
    }

    [Theory]
    [InlineData("Il check-out è alle 11:00", "Il check-in è alle 15:00")]
    [InlineData("La domenica contatta prima Marco", "Il sabato contatta prima Lucia")]
    [InlineData("Biancheria doppia per ogni soggiorno", "Le pulizie costano 60 €")]
    [InlineData("Il tavolo rosso sta in cantina", "Il quadro blu sta in soffitta")]
    public void Contradicts_TwoDifferentThings_IsFalse(string one, string two) => Assert.False(Key(one).Contradicts(Key(two)));

    [Fact]
    public void Of_AName_IsNotReadableInTheKey()
    {
        var key = Key("La domenica contatta prima Marco Bianchi").ToString();

        Assert.DoesNotContain("marco", key, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("bianchi", key, StringComparison.OrdinalIgnoreCase);
        Assert.NotEqual(key, AgentMemoryKey.Of("La domenica contatta prima Marco Bianchi", Guid.NewGuid()).ToString());
    }

    [Fact]
    public void Of_TheLongestText_FitsTheColumn()
    {
        var text = string.Join(' ', "check-in check-out pulizie biancheria lavanderia chiavi parcheggio wifi prezzo sconto alle 10:00 alle 11:00 alle 12:00 alle 13:00 alle 14:00 alle 15:00 1234567 7654321 non prima sempre");

        Assert.True(Key(text).ToString().Length <= Casazen.Core.Agents.Entities.AgentMemory.KeyMaxLength);
    }

    [Fact]
    public void Parse_AStoredKey_IsTheSameKey()
    {
        var key = Key("La domenica il check-out non è alle 11:30");
        var read = AgentMemoryKey.Parse(key.ToString());

        Assert.Equal(key.Topics, read.Topics);
        Assert.Equal(key.Values, read.Values);
        Assert.Equal(key.Rest, read.Rest);
    }

    [Theory]
    [InlineData("Anna non lavora il lunedì", "Anna", DayOfWeek.Monday)]
    [InlineData("Marco does not work on Sundays", "Marco", DayOfWeek.Sunday)]
    public void Noticed_ADayOff_IsTheKeyOfWhoWritesIt(string text, string subject, DayOfWeek day) =>
        Assert.Equal(AgentMemoryKey.Noticed([AgentMemoryVocabulary.DayTopic(day), AgentMemoryVocabulary.Work], AgentMemoryKey.No).ToString(), Key(text, subject).ToString());

    [Fact]
    public void Noticed_ACheckOutTime_IsTheKeyOfWhoWritesIt() =>
        Assert.Equal(AgentMemoryKey.Noticed([AgentMemoryVocabulary.CheckOut], "11:00").ToString(), Key("A Casa Trastevere il check-out è alle 11:00", "Casa Trastevere").ToString());

    [Fact]
    public void Precedence_FromTheCloserToTheWider_AndAHabitLast()
    {
        int[] order =
        [
            AgentMemoryRules.Precedence(AgentMemoryScope.Flow, AgentMemoryTrust.Explicit),
            AgentMemoryRules.Precedence(AgentMemoryScope.Supplier, AgentMemoryTrust.Explicit),
            AgentMemoryRules.Precedence(AgentMemoryScope.Property, AgentMemoryTrust.Explicit),
            AgentMemoryRules.Precedence(AgentMemoryScope.Property, AgentMemoryTrust.Confirmed),
            AgentMemoryRules.Precedence(AgentMemoryScope.Organization, AgentMemoryTrust.Explicit),
            AgentMemoryRules.Precedence(AgentMemoryScope.Flow, AgentMemoryTrust.Inferred),
            AgentMemoryRules.Precedence(AgentMemoryScope.Organization, AgentMemoryTrust.Inferred),
        ];

        Assert.Equal(order.Order(), order);
        Assert.Equal(order.Length, order.Distinct().Count());
    }

    [Theory]
    [InlineData(AgentMemoryScope.Organization, null, true)]
    [InlineData(AgentMemoryScope.Organization, AgentMemorySubjectTypes.Property, false)]
    [InlineData(AgentMemoryScope.Property, AgentMemorySubjectTypes.Property, true)]
    [InlineData(AgentMemoryScope.Property, null, false)]
    [InlineData(AgentMemoryScope.Supplier, AgentMemorySubjectTypes.Supplier, true)]
    [InlineData(AgentMemoryScope.Person, AgentMemorySubjectTypes.Guest, true)]
    [InlineData(AgentMemoryScope.Person, AgentMemorySubjectTypes.Supplier, false)]
    [InlineData(AgentMemoryScope.GuestRequests, null, false)]
    public void Accepts_TheSubjectOfItsScopeOnly(AgentMemoryScope scope, string? type, bool expected) => Assert.Equal(expected, AgentMemoryRules.Accepts(scope, type));
}
