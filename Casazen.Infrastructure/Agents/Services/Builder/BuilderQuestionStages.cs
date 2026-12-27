using Casazen.Infrastructure.Agents.Services.Observability;

namespace Casazen.Infrastructure.Agents.Services.Builder;

/// <summary>Where a question for the person is born: what makes it rare is different in each place.</summary>
internal static class BuilderQuestionStages
{
    public const string Understand = "understand";

    /// <summary>A name that is of nobody, or of more than one.</summary>
    public const string Name = "name";

    public const string Act = "act";

    /// <summary>The function said which value it needs, and the code asks for it.</summary>
    public const string Function = "function";

    public const string Compose = "compose";

    public const string Page = "page";

    public static IReadOnlyList<string> All { get; } = [Understand, Name, Act, Function, Compose, Page];

    public static void Asked(string stage)
    {
        BuilderTrace.Current?.Asked(stage);
        AgentMetrics.QuestionAsked(stage);
    }
}
