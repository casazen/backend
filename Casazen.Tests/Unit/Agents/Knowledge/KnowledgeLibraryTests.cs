using Casazen.Infrastructure.Agents.Services.Knowledge;
using Xunit;

namespace Casazen.Tests.Unit.Agents.Knowledge;

public class KnowledgeLibraryTests
{
    private static readonly KnowledgeCard Card = KnowledgeLibrary.Cards.Single(card => card.Key == "fornitori.silenzio");

    private static readonly KnowledgeCase Case = KnowledgeLibrary.Cases.Single(known => known.Id == "fornitori-esempio-01");

    [Fact]
    public void Everything_ThatIsWritten_RespectsTheRules()
    {
        var problems = KnowledgeRules.Problems(KnowledgeLibrary.Cards, KnowledgeLibrary.Cases);

        Assert.True(problems.Count == 0, string.Join('\n', problems));
    }

    [Theory]
    [InlineData("""{"id":"a","family":"a.b","split":"train","text":"x","outcome":"asking","functions":[]}""")]
    [InlineData("""{"id":"a"}""")]
    [InlineData("null")]
    [InlineData("{")]
    public void Read_ALineWrittenWrong_SaysWhichOne(string line)
    {
        var failure = Assert.Throws<InvalidOperationException>(() => KnowledgeLibrary.Read<KnowledgeCase>("prova.jsonl", new StringReader($"\n{line}")));

        Assert.StartsWith("prova.jsonl, line 2:", failure.Message, StringComparison.Ordinal);
    }

    public static TheoryData<string, string> BadCards => new()
    {
        { "function", "the function supplier.sing does not exist" },
        { "recipe", "the recipe never-written does not exist" },
        { "long", "one of its sentences is too long" },
        { "tokens", "they have to be less than 120" },
        { "says", "1 ways to say it" },
        { "outcome", "the outcome perhaps does not exist" },
        { "personal", "it has personal data" },
        { "key", "more than one has this key" },
    };

    [Theory]
    [MemberData(nameof(BadCards))]
    public void Card_AgainstARule_IsFound(string which, string problem)
    {
        var bad = which switch
        {
            "function" => Card with { Uses = ["supplier.sing"] },
            "recipe" => Card with { Recipe = "never-written" },
            "long" => Card with { When = string.Join(' ', Enumerable.Repeat("word", 21)) },
            "tokens" => Card with { Do = string.Join(' ', Enumerable.Repeat("characteristically", 44)) },
            "says" => Card with { Says = ["una sola"] },
            "outcome" => Card with { Outcome = "perhaps" },
            "personal" => Card with { Never = "Do not write to anna@example.com" },
            _ => Card,
        };

        var problems = KnowledgeRules.Problems(which == "key" ? [Card, bad] : [bad], []);

        Assert.Contains(problems, found => found.StartsWith("card fornitori.silenzio:", StringComparison.Ordinal) && found.Contains(problem, StringComparison.Ordinal));
    }

    public static TheoryData<string, string> BadCases => new()
    {
        { "function", "the function supplier.sing does not exist" },
        { "event", "the event moonrise does not exist" },
        { "card", "the card nothing.there does not exist" },
        { "skill", "it has no skill" },
        { "pilot", "only a case of train can be of the pilot" },
        { "same words", "it says the same as case fornitori-esempio-01" },
        { "same words as a card", "it says the same as card fornitori.silenzio" },
        { "known family", "its family is among the ones of train and control" },
        { "new family", "its family is not among the ones of train and control" },
        { "answer", "an answer is empty or about nothing that is asked" },
        { "then", "what happens after can be said only for a proposal that is confirmed" },
        { "personal", "it has personal data" },
        { "plan recipe", "plan: the ready flow never-written does not exist" },
        { "plan kind", "plan: the kind of step dance does not exist" },
        { "plan function", "plan: " },
        { "plan spends", "plan: " },
        { "plan empty", "plan: it has no recipe, no ready flow and no steps" },
    };

    [Theory]
    [MemberData(nameof(BadCases))]
    public void Case_AgainstARule_IsFound(string which, string problem)
    {
        var tried = Case with { Id = "prova", Pilot = false };
        var exam = tried with { Split = KnowledgeCase.Exam, Text = "Un testo che non somiglia a nessuno degli altri scritti" };
        var bad = which switch
        {
            "function" => tried with { Uses = ["supplier.sing"] },
            "event" => tried with { Start = "moonrise" },
            "card" => tried with { Card = "nothing.there" },
            "skill" => tried with { Skills = [] },
            "pilot" => exam with { Pilot = true },
            "same words" => exam with { Text = Case.Text + " presto" },
            "same words as a card" => exam with { Text = "sollecita la sera chi non ha accettato" },
            "known family" => exam with { Unseen = true, Card = null },
            "new family" => exam with { Family = "fornitori.mai-visto" },
            "answer" => tried with { Answers = [new KnowledgeAnswer("colore", "blu")] },
            "then" => tried with { Confirm = "no" },
            "personal" => tried with { Text = "Scrivi a anna@example.com" },
            "plan recipe" => tried with { Plan = new KnowledgePlan { Recipe = "never-written" } },
            "plan kind" => tried with { Plan = Steps(new KnowledgeStep { Kind = "dance" }) },
            "plan function" => tried with { Plan = Steps(new KnowledgeStep { Kind = "script", Uses = ["supplier.sing"] }) },
            "plan spends" => tried with { Plan = Steps(new KnowledgeStep { Kind = "check", Uses = ["never.checked"] }) },
            _ => tried with { Plan = new KnowledgePlan() },
        };

        var problems = KnowledgeRules.Problems([Card], [Case, bad]);

        Assert.True(problems.Any(found => found.StartsWith("case prova:", StringComparison.Ordinal) && found.Contains(problem, StringComparison.Ordinal)), string.Join('\n', problems));
    }

    [Fact]
    public void Plan_OfAFewSteps_IsReadLikeOneOfTheModel()
    {
        var plan = Steps(new KnowledgeStep { Kind = "script", Uses = ["supplier.requests"] }, new KnowledgeStep { Kind = "confirm" }, new KnowledgeStep { Kind = "webhook" });

        Assert.Empty(KnowledgeRules.Problems([Card], [Case with { Plan = plan }]));
    }

    private static KnowledgePlan Steps(params KnowledgeStep[] steps) => new() { Start = "schedule", Steps = steps };
}
