using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Services;

namespace Casazen.Infrastructure.Agents.Services.Steps;

/// <summary>Which memories go with a step: those that speak of its work, up to a size. A memory about something else costs tokens at every turn and invites a mistake.</summary>
internal static class AgentStepRecall
{
    public const int MaxTokens = 700;

    public static string AboutOf(AgentStepContext context) =>
        string.Join(' ', [context.Step.Message, context.Step.Name?.It, context.Definition.Goal?.Text, .. context.Step.Skills, .. context.Step.Tools.Select(tool => tool.Replace('_', ' ').Replace('.', ' '))]);

    public static IReadOnlyList<AgentRecalledMemory> For(AgentStepContext context, IReadOnlyList<AgentRecalledMemory> recalled)
    {
        var topics = AgentMemoryVocabulary.TopicsOf(AboutOf(context));
        var (kept, tokens) = (new List<AgentRecalledMemory>(recalled.Count), 0L);
        foreach (var memory in recalled.Where(memory => IsAbout(memory, topics)))
        {
            tokens += AiTokenEstimator.Estimate(AgentJson.Serialize(Told(memory)));
            // They come in order of weight: the first one is always told, however long.
            if (kept.Count > 0 && tokens > MaxTokens)
                break;
            kept.Add(memory);
        }

        return kept;
    }

    public static object Told(AgentRecalledMemory memory) => new
    {
        about = memory.Scope,
        subject = memory.SubjectId is { } id ? new { type = memory.SubjectType, id } : null,
        text = memory.Value.Text,
        code = memory.Value.Code,
        facts = memory.Value.Facts,
        certain = memory.Trust == AgentMemoryTrust.Inferred ? false : (bool?)null,
        contradicted = memory.Contradicted ? true : (bool?)null,
    };

    // What a person wrote for this very flow, or that no topic describes, is never left out by a guess.
    private static bool IsAbout(AgentRecalledMemory memory, IReadOnlyList<string> topics) =>
        memory.Scope == AgentMemoryScope.Flow || topics.Count == 0 || memory.Topics is not { Count: > 0 } known || known.Intersect(topics, StringComparer.Ordinal).Any();
}
