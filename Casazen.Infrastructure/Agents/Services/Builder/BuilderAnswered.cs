using Casazen.Core.Agents;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Knowledge;
using Casazen.Core.Agents.Models;
using Casazen.Core.Search;

namespace Casazen.Infrastructure.Agents.Services.Builder;

/// <summary>What the organization answered to a question before. It is only proposed, as the first choice of the same question: the person still says it.</summary>
internal sealed record BuilderAnswered(IReadOnlyList<string> Functions, string Topic, string Question, string? Answer, Guid? SubjectId)
{
    public const string LastKey = "last";
    public const int MaxAnswerLength = 80;

    public const string Words = "Words";
    private const double Alike = 0.5;

    public static BuilderAnswered Of(AgentBuilderSignal row) => new(BuilderExperience.CodesOf(row.Functions), row.Topic, row.Question ?? string.Empty, row.Answer, row.SubjectId);

    /// <summary>What the question is about, or <c>null</c> when its answer is worth only once, like a day, or speaks of a person.</summary>
    public static string? TopicOf(AgentRequestQuestion question) => question switch
    {
        { Purpose: not AgentRequestQuestionPurpose.Detail } or { Topics: null } => null,
        { About: { Kind: AgentRequestNameKind.House or AgentRequestNameKind.Supplier } about } => about.Kind.ToString(),
        { About: not null } => null,
        { Kind: AgentRequestQuestionKind.Amount } => nameof(AgentRequestQuestionKind.Amount),
        { Kind: AgentRequestQuestionKind.Choice or AgentRequestQuestionKind.Text } => Words,
        _ => null,
    };

    public static AgentRequestQuestion Propose(AgentRequestQuestion question, IReadOnlyList<BuilderAnswered> answered, BuilderPlaces places)
    {
        if (TopicOf(question) is not { } topic || answered.FirstOrDefault(item => item.IsFor(topic, question.Text, question.Topics!)) is not { } last)
            return question;

        var label = last.SubjectId is { } subject ? places.Of(question.About!.Kind).FirstOrDefault(name => string.Equals(name.Id, subject.ToString("D"), StringComparison.OrdinalIgnoreCase))?.Label : last.Answer;
        if (string.IsNullOrWhiteSpace(label))
            return question;

        var same = question.Options.FirstOrDefault(option => last.SubjectId is { } id ? option.Key == id.ToString("D") : SearchText.Fold(option.Label) == SearchText.Fold(label));
        var note = AgentBuilderTexts.Of("AnsweredBefore");
        var first = same is null
            ? new AgentRequestOption(last.SubjectId?.ToString("D") ?? LastKey, label, note)
            : same with { Detail = string.IsNullOrWhiteSpace(same.Detail) ? note : $"{same.Detail} · {note}" };

        // Many houses are listed by the app, which does not once there is one option: the others have to be here too.
        var others = question.Options.Count > 0 || question.About is not { } about ? question.Options : [.. places.Of(about.Kind).Select(name => new AgentRequestOption(name.Id!, name.Label))];
        return question with
        {
            Kind = question.Kind == AgentRequestQuestionKind.Text ? AgentRequestQuestionKind.Choice : question.Kind,
            Options = [first, .. others.Where(option => option != same && option.Key != first.Key)],
        };
    }

    /// <summary>A model never asks twice with the same words: the question is the same when it is about the same thing, in the same work, and half of what it says is the same.</summary>
    public bool IsFor(string topic, string question, IReadOnlyList<string> functions)
    {
        if (topic != Topic)
            return false;
        if (SearchText.Fold(question) == SearchText.Fold(Question))
            return true;
        if (Functions.Count == 0 ? functions.Count > 0 : !functions.Select(AreaOf).Intersect(Functions.Select(AreaOf), StringComparer.Ordinal).Any())
            return false;
        if (SubjectId is not null && functions.Intersect(Functions, StringComparer.Ordinal).Any())
            return true;

        var (mine, theirs) = (WordsOf(Question), WordsOf(question));
        return mine.Count > 0 && theirs.Count > 0 && mine.Intersect(theirs).Count() >= Math.Min(mine.Count, theirs.Count) * Alike;
    }

    private static HashSet<string> WordsOf(string text) => [.. ProductWords.Of(BuilderWords.Plain(text))];

    private static string AreaOf(string function) => function.Split('.')[0];
}
