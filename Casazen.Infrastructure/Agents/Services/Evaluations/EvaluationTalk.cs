using System.Text.Json;
using System.Text.RegularExpressions;
using Casazen.Core.Agents.Models;
using Casazen.Infrastructure.Agents.Services.Builder;
using Casazen.Infrastructure.Agents.Services.Knowledge;

namespace Casazen.Infrastructure.Agents.Services.Evaluations;

/// <summary>What a person says when CasaZen asks: only what they had in mind when they wrote. A question they have no answer for is one that should not have been asked.</summary>
internal sealed partial class EvaluationTalk(AgentRequestExample example)
{
    private readonly List<KnowledgeAnswer> _left = [.. example.Answers];
    private bool _triedAgain;

    /// <summary>The key of an option or some words, as the app sends them; <c>null</c> when the person does not know what to say.</summary>
    /// <param name="shown">The question as it is on the screen.</param>
    public string? AnswerTo(AgentRequestQuestion question, JsonElement shown)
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

        var topics = TopicsOf(question);
        var answer = _left.FirstOrDefault(known => topics.Contains(known.About)) ?? _left.FirstOrDefault(known => known.About == KnowledgeAnswer.Other);
        if (answer is null)
            return null;

        var chosen = options.FirstOrDefault(option => IsThe(option.Label, answer.Says)).Key;
        if (chosen is null && !shown.GetProperty("allowText").GetBoolean())
            return null;

        _left.Remove(answer);
        return chosen ?? answer.Says;
    }

    internal static IReadOnlySet<string> TopicsOf(AgentRequestQuestion question)
    {
        var topics = new HashSet<string>(StringComparer.Ordinal);
        void Add(string? topic)
        {
            if (topic is not null)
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

        foreach (var (topic, words) in new[] { (KnowledgeAnswer.House, Houses()), (KnowledgeAnswer.When, Times()), (KnowledgeAnswer.Who, People()), (KnowledgeAnswer.Amount, Amounts()) })
        {
            if (words.IsMatch(question.Text))
                topics.Add(topic);
        }

        return topics;
    }

    private static bool IsThe(string label, string says) =>
        label.Contains(says, StringComparison.OrdinalIgnoreCase) || says.Contains(label, StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"\b(cas[ae]|appartament\w*|alloggi\w*|immobil\w*|houses?|apartments?|propert(y|ies)|homes?)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Houses();

    [GeneratedRegex(@"\b(quand\w*|giorn\w*|or[ae]|orari\w*|dat[ae]|nott[ei]|when|days?|times?|hours?|dates?|nights?)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Times();

    [GeneratedRegex(@"\b(chi|fornitor\w*|ospit\w*|proprietar\w*|person\w*|colleg\w*|who|whom|suppliers?|guests?|owners?|colleagues?)\b", RegexOptions.IgnoreCase)]
    private static partial Regex People();

    [GeneratedRegex(@"\b(quant\w*|import\w*|prezz\w*|cifr\w*|spes\w*|euro|how much|amounts?|prices?)\b|€", RegexOptions.IgnoreCase)]
    private static partial Regex Amounts();
}
