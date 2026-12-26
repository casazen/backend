using System.Text.Json;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Models;
using Casazen.Infrastructure.Agents.Services.Evaluations;
using Casazen.Infrastructure.Agents.Services.Knowledge;
using Xunit;

namespace Casazen.Tests.Unit.Agents.Evaluations;

public sealed class EvaluationTalkTests
{
    [Theory]
    [InlineData("Quante persone sono? Se ci sono bambini, scrivi quanti.", EvaluationTalk.HowMany)]
    [InlineData("How many people are coming?", EvaluationTalk.HowMany)]
    [InlineData("Chi è l'ospite?", KnowledgeAnswer.Who)]
    [InlineData("Quanti giorni prima dell'arrivo?", KnowledgeAnswer.When)]
    [InlineData("Dal 12/04/2027 al 15/04/2027 il totale calcolato è 300 €. Va bene o avete deciso un altro prezzo?", KnowledgeAnswer.Amount)]
    [InlineData("Quanto vuoi spendere al massimo?", KnowledgeAnswer.Amount)]
    public void TopicsOf_AQuestionInWords_IsWhatItAsksFor(string text, string topic) =>
        Assert.Equal([topic], EvaluationTalk.TopicsOf(Asked(text)));

    [Fact]
    public void TopicsOf_AQuestionThatNamesTwoThings_PutsFirstTheOneItNamesFirst() =>
        Assert.Equal([KnowledgeAnswer.When, KnowledgeAnswer.Who], EvaluationTalk.TopicsOf(Asked("Quando arriva l'ospite?")));

    [Fact]
    public void TopicsOf_AQuestionAboutNoneOfThose_IsEmpty() =>
        Assert.Empty(EvaluationTalk.TopicsOf(Asked("Da dove arriva la prenotazione?")));

    [Fact]
    public void AnswerTo_HowManyTheyAre_SaysTheNumberAndNotTheName()
    {
        var talk = TalkOf(("chi", "Ginevra Quaranta, 2 adults"), ("altro", "Direct booking, 2 adults"));

        Assert.Equal("2 adults", talk.AnswerTo(Asked("How many people?"), Free, Need(AgentToolNeedKind.People)));
        Assert.Equal("Ginevra Quaranta", talk.AnswerTo(Asked("What is the guest called?"), Free, Need(AgentToolNeedKind.PersonName)));
        Assert.Equal("Direct booking, 2 adults", talk.AnswerTo(Asked("Where does the booking come from?"), Free, Need(AgentToolNeedKind.Choice)));
    }

    [Fact]
    public void AnswerTo_HowManyTheyAre_FindsTheNumberInTheRestToo()
    {
        var talk = TalkOf(("chi", "Ginevra Quaranta"), ("altro", "Diretta, due adulti"));

        Assert.Equal("due adulti", talk.AnswerTo(Asked("Quante persone sono?"), Free));
        Assert.Equal("Ginevra Quaranta", talk.AnswerTo(Asked("Come si chiama l'ospite?"), Free, Need(AgentToolNeedKind.PersonName)));
    }

    [Fact]
    public void AnswerTo_WhatNobodyThoughtOf_HasNoAnswer()
    {
        var talk = TalkOf(("chi", "Ginevra Quaranta"), ("altro", "Diretta"));

        Assert.Null(talk.AnswerTo(Asked("Quante persone sono?"), Free, Need(AgentToolNeedKind.People)));
        Assert.Null(talk.AnswerTo(Asked("Qual è l'email dell'ospite?"), Free, Need(AgentToolNeedKind.Email)));
        Assert.Equal("Ginevra Quaranta", talk.AnswerTo(Asked("Chi è l'ospite?"), Free));
        Assert.Null(talk.AnswerTo(Asked("Chi è l'ospite?"), Free, Need(AgentToolNeedKind.PersonName)));
    }

    private static readonly JsonElement Free = JsonSerializer.SerializeToElement(new { options = Array.Empty<object>(), allowText = true });

    private static EvaluationTalk TalkOf(params (string About, string Says)[] answers) =>
        new(new AgentRequestExample("prova", "Add a booking", AgentRequestOutcomes.Asking) { Answers = [.. answers.Select(answer => new KnowledgeAnswer(answer.About, answer.Says))] });

    private static AgentToolNeed Need(AgentToolNeedKind kind) => new(kind, "value", "E poi?");

    private static AgentRequestQuestion Asked(string text) => new(text, AgentRequestQuestionKind.Text, AgentRequestQuestionPurpose.Data);
}
