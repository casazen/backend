using Casazen.Core.Agents.Models;
using Casazen.Infrastructure.Agents.Services.Builder;
using Xunit;

namespace Casazen.Tests.Unit.Agents.Builder;

public class BuilderAnsweredTests
{
    private const string Words = BuilderAnswered.Words;

    private static readonly string[] Arrivals = ["bookings.arrivals"];
    private static readonly BuilderAnswered Hour = new(Arrivals, Words, "A che ora preparo l'elenco degli arrivi?", "Alle 8:30", null);

    private static readonly BuilderPlaces Nobody = new([], [], [], [], []);

    private static AgentRequestQuestion Question(string text, params string[] options) =>
        new(text, options.Length == 0 ? AgentRequestQuestionKind.Text : AgentRequestQuestionKind.Choice, AgentRequestQuestionPurpose.Detail)
        {
            Options = [.. options.Select((label, at) => new AgentRequestOption($"{at + 1}", label))],
            AllowText = true,
            Topics = Arrivals,
        };

    [Theory]
    [InlineData("A che ora preparo l'elenco degli arrivi?", "bookings.arrivals", true)]
    [InlineData("A che ora vuoi l'elenco degli arrivi?", "bookings.departures", true)]
    [InlineData("Quanto vuoi spendere al massimo per la biancheria?", "bookings.arrivals", false)]
    [InlineData("A che ora vuoi l'elenco degli arrivi?", "pricing.apply", false)]
    public void IsFor_TheSameQuestionInTheSameWork(string question, string function, bool expected) => Assert.Equal(expected, Hour.IsFor(Words, question, [function]));

    [Fact]
    public void Propose_AnswerInWords_IsTheFirstChoiceAndThePersonCanStillWrite()
    {
        var asked = BuilderAnswered.Propose(Question(Hour.Question), [Hour], Nobody);

        var option = Assert.Single(asked.Options);
        Assert.Equal((BuilderAnswered.LastKey, "Alle 8:30", AgentRequestQuestionKind.Choice, true), (option.Key, option.Label, asked.Kind, asked.AllowText));
        Assert.NotNull(option.Detail);
    }

    [Fact]
    public void Propose_AnswerAmongTheOptions_IsMovedAndNotRepeated()
    {
        var asked = BuilderAnswered.Propose(Question(Hour.Question, "Alle 7", "Alle 8:30"), [Hour], Nobody);

        Assert.Equal(["Alle 8:30", "Alle 7"], asked.Options.Select(option => option.Label));
        Assert.Equal(["2", "1"], asked.Options.Select(option => option.Key));
    }

    [Fact]
    public void Propose_AHouseThePersonDoesNotSee_IsNotProposed()
    {
        var question = Question("Per quale casa?") with { Kind = AgentRequestQuestionKind.Property, About = new AgentRequestName(AgentRequestNameKind.House, string.Empty, null, string.Empty) };

        Assert.Same(question, BuilderAnswered.Propose(question, [new(Arrivals, nameof(AgentRequestNameKind.House), "Per quale casa?", null, Guid.NewGuid())], Nobody));
    }

    [Theory]
    [InlineData(AgentRequestQuestionKind.Date)]
    [InlineData(AgentRequestQuestionKind.File)]
    public void TopicOf_WhatIsWorthOnce_IsNothing(AgentRequestQuestionKind kind) => Assert.Null(BuilderAnswered.TopicOf(Question("Quando?") with { Kind = kind }));

    [Theory]
    [InlineData(AgentRequestNameKind.Guest)]
    [InlineData(AgentRequestNameKind.Colleague)]
    [InlineData(AgentRequestNameKind.Owner)]
    [InlineData(AgentRequestNameKind.Booking)]
    public void TopicOf_APerson_IsNothing(AgentRequestNameKind kind) => Assert.Null(BuilderAnswered.TopicOf(Question("Chi?") with { About = new AgentRequestName(kind, string.Empty, null, string.Empty) }));

    [Fact]
    public void CanTeach_WithFilesOrResultsOfAFunction_IsNo()
    {
        var question = Question(Hour.Question);
        var state = new AgentRequestState();

        Assert.True(BuilderSignals.CanTeach(state, question, "Alle 8"));
        Assert.False(BuilderSignals.CanTeach(state with { Files = [null!] }, question, "Alle 8"));
        Assert.False(BuilderSignals.CanTeach(state with { Turns = [null!] }, question, "Alle 8"));
        Assert.False(BuilderSignals.CanTeach(state, question, new string('a', BuilderAnswered.MaxAnswerLength + 1)));
        Assert.False(BuilderSignals.CanTeach(state, question with { Topics = null }, "Alle 8"));
    }
}
