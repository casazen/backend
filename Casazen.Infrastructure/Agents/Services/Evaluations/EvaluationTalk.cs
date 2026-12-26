using System.Text.Json;
using System.Text.RegularExpressions;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Models;
using Casazen.Infrastructure.Agents.Services.Builder;
using Casazen.Infrastructure.Agents.Services.Knowledge;

namespace Casazen.Infrastructure.Agents.Services.Evaluations;

/// <summary>What a person says when CasaZen asks: only what they had in mind when they wrote. A question they have no answer for is one that should not have been asked.</summary>
internal sealed partial class EvaluationTalk(AgentRequestExample example)
{
    /// <summary>How many they are. It is not who they are: asked «quante persone sono?», nobody says a name.</summary>
    internal const string HowMany = "quanti";
    private const string Contact = "contatto";

    private readonly IReadOnlyList<KnowledgeAnswer> _known = [.. example.Answers];
    private readonly HashSet<(KnowledgeAnswer Answer, string Fact)> _said = [];
    private bool _triedAgain;

    /// <summary>The key of an option or some words, as the app sends them; <c>null</c> when the person does not know what to say.</summary>
    /// <param name="shown">The question as it is on the screen.</param>
    /// <param name="need">What a function is waiting for, when it is the one that asks.</param>
    public string? AnswerTo(AgentRequestQuestion question, JsonElement shown, AgentToolNeed? need = null)
    {
        ArgumentNullException.ThrowIfNull(question);
        var options = shown.GetProperty("options").EnumerateArray().Select(option => (Key: option.GetProperty("key").GetString()!, Label: option.GetProperty("label").GetString()!)).ToList();
        switch (question.Purpose)
        {
            case AgentRequestQuestionPurpose.Confirm:
                return example.GivesUp || !example.Expects(AgentRequestOutcomes.Action) ? BuilderKeys.No : BuilderKeys.Yes;
            case AgentRequestQuestionPurpose.Retry when _triedAgain:
                return null;
            case AgentRequestQuestionPurpose.Retry:
                _triedAgain = true;
                return BuilderKeys.Retry;
        }

        var asked = need is null ? null : FactsOf(need);
        if (Holding(asked ?? TopicsOf(question), isSure: asked is not null) is not var (answer, fact, says))
            return null;

        var chosen = options.FirstOrDefault(option => IsThe(option.Label, says)).Key;
        if (chosen is null && !shown.GetProperty("allowText").GetBoolean())
            return null;

        _said.Add((answer, fact));
        return chosen ?? says;
    }

    /// <summary>
    /// The sentence that holds what is asked, and of it the part that answers: who wrote «Ginevra Quaranta, 2 adulti» says «2 adulti» to «quante persone?» and the name to «come si chiama?».
    /// A sentence is said once for each thing it holds; what nobody thought of has no answer.
    /// </summary>
    /// <param name="isSure">A function said what it wants. What is read in the words of a question may be wrong, and then the person says the rest of what they had in mind.</param>
    private (KnowledgeAnswer Answer, string Fact, string Says)? Holding(IReadOnlyList<string> facts, bool isSure)
    {
        foreach (var fact in facts)
        {
            var about = fact == HowMany ? _known.OrderBy(known => known.About == KnowledgeAnswer.Who ? 0 : 1).Where(known => Counted().IsMatch(known.Says)) : _known.Where(known => known.About == fact);
            if (about.FirstOrDefault(known => !_said.Contains((known, fact))) is { } answer)
                return (answer, fact, PartOf(answer.Says, fact));
        }

        return isSure || facts.Contains(HowMany) || _known.FirstOrDefault(known => known.About == KnowledgeAnswer.Other && !_said.Contains((known, KnowledgeAnswer.Other))) is not { } other
            ? null
            : (other, KnowledgeAnswer.Other, other.Says);
    }

    private static string PartOf(string says, string fact)
    {
        var parts = says.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var answers = fact switch
        {
            HowMany => parts.Where(part => Counted().IsMatch(part)).ToList(),
            KnowledgeAnswer.Who => parts.Where(part => !Counted().IsMatch(part)).ToList(),
            _ => [],
        };
        return parts.Length > 1 && answers.Count > 0 ? string.Join(", ", answers) : says;
    }

    private static IReadOnlyList<string>? FactsOf(AgentToolNeed need) => need.Kind switch
    {
        AgentToolNeedKind.House => [KnowledgeAnswer.House],
        AgentToolNeedKind.Day or AgentToolNeedKind.DayOrNumber => [KnowledgeAnswer.When],
        AgentToolNeedKind.People => [HowMany],
        AgentToolNeedKind.PersonName => [KnowledgeAnswer.Who],
        AgentToolNeedKind.Amount => [KnowledgeAnswer.Amount],
        AgentToolNeedKind.Email or AgentToolNeedKind.Phone => [Contact],
        _ => null,
    };

    /// <summary>What the question is about, what it names first before the rest: who is asked «quando arriva l'ospite?» says a day and not a name.</summary>
    internal static IReadOnlyList<string> TopicsOf(AgentRequestQuestion question)
    {
        var topics = new List<string>();
        void Add(string? topic)
        {
            if (topic is not null && !topics.Contains(topic))
                topics.Add(topic);
        }

        Add(question.Kind switch
        {
            AgentRequestQuestionKind.Property => KnowledgeAnswer.House,
            AgentRequestQuestionKind.Date => KnowledgeAnswer.When,
            AgentRequestQuestionKind.Person => KnowledgeAnswer.Who,
            AgentRequestQuestionKind.Amount => KnowledgeAnswer.Amount,
            _ => null,
        });
        Add(question.About?.Kind switch
        {
            null => null,
            AgentRequestNameKind.House => KnowledgeAnswer.House,
            _ => KnowledgeAnswer.Who,
        });
        if (topics.Count > 0)
            return topics;

        var named = new (string Topic, Regex Words)[] { (KnowledgeAnswer.House, Houses()), (KnowledgeAnswer.When, Times()), (HowMany, HowManyPeople()), (KnowledgeAnswer.Who, People()), (KnowledgeAnswer.Amount, Amounts()) }
            .Select(known => (known.Topic, Named: known.Words.Match(question.Text)))
            .Where(found => found.Named.Success)
            .OrderBy(found => found.Named.Index)
            .Select(found => found.Topic)
            .ToList();
        if (named.Contains(HowMany))
            named.Remove(KnowledgeAnswer.Who);
        return named;
    }

    private static bool IsThe(string label, string says) =>
        label.Contains(says, StringComparison.OrdinalIgnoreCase) || says.Contains(label, StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"\b(cas[ae]|appartament\w*|alloggi\w*|immobil\w*|houses?|apartments?|propert(y|ies)|homes?)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Houses();

    [GeneratedRegex(@"\b(quand\w*|giorn\w*|or[ae]|orari\w*|dat[ae]|nott[ei]|when|days?|times?|hours?|dates?|nights?)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Times();

    [GeneratedRegex(@"\b(chi|fornitor\w*|ospit\w*|proprietar\w*|person\w*|colleg\w*|adult\w*|bambin\w*|who|whom|suppliers?|guests?|owners?|colleagues?|people|children|kids?)\b", RegexOptions.IgnoreCase)]
    private static partial Regex People();

    [GeneratedRegex(@"\b(quant[ei]\s+(person\w*|ospit\w*|adult\w*|bambin\w*|siete|sarete|sono|saranno)|in\s+quanti|how\s+many\s+(people|persons|guests|adults|children|kids|of\s+you|are))\b", RegexOptions.IgnoreCase)]
    private static partial Regex HowManyPeople();

    [GeneratedRegex(
        @"\b(\d{1,2}|un[oa]?|due|tre|quattro|cinque|sei|sette|otto|one|two|three|four|five|six|seven|eight)\s+(adult\w*|person\w*|people|ospit\w*|guests?|bambin\w*|children|kids?)\b|\bin\s+(\d|due|tre|quattro|cinque|sei)\b|\b(coppia|couple)\b",
        RegexOptions.IgnoreCase)]
    private static partial Regex Counted();

    // «Quante persone», «quanti giorni» count something else: only «quanto» asks for money.
    [GeneratedRegex(@"\b(quanto(?!\s+tempo)|import\w*|prezz\w*|cifr\w*|spes\w*|euro|how much|amounts?|prices?)\b|€", RegexOptions.IgnoreCase)]
    private static partial Regex Amounts();
}
