using Casazen.Core.Options;

namespace Casazen.Infrastructure.External;

internal static class ReasoningOff
{
    public const string ReasoningEffort = "reasoning_effort";

    public const string ChatTemplateKwargs = "chat_template_kwargs";

    public const string EnableThinking = "enable_thinking";

    public const string Thinking = "thinking";

    // Servers disagree on the name of the switch. One that does not know a member ignores it (the AI Hub says so in x-aihub-dropped-params) and a strict one refuses the
    // request, so the levels go from the richest body to none and the first one a server accepts is remembered.
    private static readonly string[][] CompatibleLevels =
    [
        [ReasoningEffort, ChatTemplateKwargs, EnableThinking, Thinking],
        [ChatTemplateKwargs, EnableThinking, Thinking],
        [ChatTemplateKwargs],
        [],
    ];

    private static readonly string[][] ThinkingToggleLevels = [[Thinking]];

    private static readonly string[][] NoLevels = [[]];

    public static string[][] LevelsFor(AiOptions config)
    {
        if (string.Equals(config.Provider, AiOptions.CompatibleProvider, StringComparison.OrdinalIgnoreCase))
            return CompatibleLevels;

        return string.Equals(config.Provider, AiOptions.DeepSeekProvider, StringComparison.OrdinalIgnoreCase) && TogglesThinking(config.Model)
            ? ThinkingToggleLevels
            : NoLevels;
    }

    public static string EndpointKey(AiOptions config) => $"{config.OpenAiBaseUrl.TrimEnd('/')}|{config.Model}";

    public static void Apply(IDictionary<string, object?> payload, IEnumerable<string> members)
    {
        foreach (var member in members)
            payload[member] = ValueOf(member);
    }

    public static string Describe(IReadOnlyCollection<string> members) => members.Count == 0 ? "none" : string.Join(", ", members);

    private static bool TogglesThinking(string model) =>
        model.StartsWith("deepseek-v4-", StringComparison.OrdinalIgnoreCase)
        || string.Equals(model, "deepseek-flash", StringComparison.OrdinalIgnoreCase)
        || string.Equals(model, "deepseek-pro", StringComparison.OrdinalIgnoreCase);

    private static object ValueOf(string member) => member switch
    {
        ReasoningEffort => "none",
        ChatTemplateKwargs => new { enable_thinking = false },
        EnableThinking => false,
        Thinking => new { type = "disabled" },
        _ => throw new ArgumentOutOfRangeException(nameof(member), member, null),
    };
}
