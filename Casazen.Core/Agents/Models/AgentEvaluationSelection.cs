using System.Globalization;
using System.Text.RegularExpressions;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Options;

namespace Casazen.Core.Agents.Models;

/// <summary>
/// The cases of a round, as somebody writes them in one line: <c>train@2/4,family=cleaning.late+arrivals,case=cleaning-001,times=3,model=other-model,against=round-1</c>. Only the set is
/// needed, and only the sets of the training can be divided.
/// </summary>
public sealed partial record AgentEvaluationSelection(AgentEvaluationSet Set)
{
    public const int MaxLength = 400;

    private const int MostTimes = 5;
    private const int MostBlocks = 50;

    public int Block { get; init; } = 1;

    public int Blocks { get; init; } = 1;

    /// <summary>A whole family, or all the families of an area.</summary>
    public IReadOnlyList<string> Families { get; init; } = [];

    public IReadOnlyList<string> Cases { get; init; } = [];

    /// <summary>How many times each case is played: an error that comes once is not yet an error.</summary>
    public int Times { get; init; } = 1;

    /// <summary>Another model of the same provider, with the same key: the same cases say what it would change.</summary>
    public string? Model { get; init; }

    /// <summary>How the provider is asked to hold the answers, <see cref="AiOptions.SchemaAnswers"/> or <see cref="AiOptions.ObjectAnswers"/>: the same cases say what it would change.</summary>
    public string? Format { get; init; }

    /// <summary>The start codes of the rounds this one is compared with when it ends.</summary>
    public IReadOnlyList<string> Against { get; init; } = [];

    public static AgentEvaluationSelection? Parse(string? written)
    {
        if (string.IsNullOrWhiteSpace(written) || written.Length > MaxLength)
            return null;

        var parts = written.Split(',', StringSplitOptions.TrimEntries);
        if (First().Match(parts[0]) is not { Success: true } first || !Enum.TryParse<AgentEvaluationSet>(first.Groups["set"].Value, ignoreCase: true, out var set) || !Enum.IsDefined(set))
            return null;

        AgentEvaluationSelection? selection = new(set);
        if (first.Groups["block"].Success)
            selection = selection with { Block = Number(first.Groups["block"].Value), Blocks = Number(first.Groups["blocks"].Value) };
        foreach (var part in parts.Skip(1))
        {
            selection = part.Split('=', 2, StringSplitOptions.TrimEntries) switch
            {
                ["family", var names] when Names(names) is { } families => selection with { Families = families },
                ["case", var names] when Names(names) is { } cases => selection with { Cases = cases },
                ["against", var names] when Names(names) is { } codes => selection with { Against = codes },
                ["times", var times] => selection with { Times = Number(times) },
                ["model", var model] when ModelName().IsMatch(model) => selection with { Model = model },
                ["format", (AiOptions.SchemaAnswers or AiOptions.ObjectAnswers) and var format] => selection with { Format = format },
                _ => null,
            };
            if (selection is null)
                return null;
        }

        var isPossible = selection.Times is > 0 and <= MostTimes && selection.Blocks is > 0 and <= MostBlocks && selection.Block > 0 && selection.Block <= selection.Blocks;
        // The exam is played whole: the totals of a part of it, or of one of its cases alone, would say how single cases went.
        var isWhole = selection.Blocks == 1 && selection.Families.Count == 0 && selection.Cases.Count == 0;
        var isAllowed = set == AgentEvaluationSet.Exam ? isWhole : set.IsTraining() || selection.ToString() == new AgentEvaluationSelection(set).ToString();
        return isPossible && isAllowed ? selection : null;
    }

    public override string ToString()
    {
        var text = Set.ToString().ToLowerInvariant();
        if (Blocks > 1)
            text += string.Create(CultureInfo.InvariantCulture, $"@{Block}/{Blocks}");
        if (Families.Count > 0)
            text += $",family={string.Join('+', Families)}";
        if (Cases.Count > 0)
            text += $",case={string.Join('+', Cases)}";
        if (Times > 1)
            text += string.Create(CultureInfo.InvariantCulture, $",times={Times}");
        if (Model is not null)
            text += $",model={Model}";
        if (Format is not null)
            text += $",format={Format}";
        return Against.Count == 0 ? text : $"{text},against={string.Join('+', Against)}";
    }

    private static int Number(string text) => int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : 0;

    private static string[]? Names(string written) => written.Split('+', StringSplitOptions.TrimEntries) is var names && names.All(name => Name().IsMatch(name)) ? names : null;

    [GeneratedRegex(@"^(?<set>[A-Za-z]+)(?:@(?<block>\d{1,2})/(?<blocks>\d{1,2}))?\z", RegexOptions.CultureInvariant)]
    private static partial Regex First();

    [GeneratedRegex(@"^[A-Za-z0-9._-]{1,80}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Name();

    // Providers write a model as a family, a name and a version: «qwen/qwen3-32b:latest».
    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._:/-]{0,79}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ModelName();
}
