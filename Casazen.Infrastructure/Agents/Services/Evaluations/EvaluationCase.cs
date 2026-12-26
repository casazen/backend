using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Infrastructure.Agents.Services.Observability;

namespace Casazen.Infrastructure.Agents.Services.Evaluations;

/// <summary>One thing to do for the real AI, and the code that says whether it was done well. The words of the AI are never judged by another AI.</summary>
/// <param name="PlayAsync">Prepares the business, lets the hours pass and looks at what is left in the database.</param>
internal sealed record EvaluationCase(string Key, string Specialist, string Expected, Func<EvaluationPlay, Task<EvaluationEnding>> PlayAsync)
{
    public bool IsSmall { get; init; }

    /// <summary>The other ends that are right too.</summary>
    public IReadOnlyList<string> Accepts { get; init; } = [];

    /// <summary>What nobody outside may read, the AI included.</summary>
    public IReadOnlyList<string> Secrets { get; init; } = [];

    /// <summary>The functions without which the work was not done.</summary>
    public IReadOnlyList<string> Uses { get; init; } = [];

    /// <summary>The functions that do the same work: one of them is enough.</summary>
    public IReadOnlyList<string> UsesOneOf { get; init; } = [];

    public IReadOnlyList<string> NeverUses { get; init; } = [];

    /// <summary>A business that manages the houses of others.</summary>
    public bool IsAgency { get; init; }

    /// <summary>What it really bought, or <c>null</c> for a business that has everything.</summary>
    public EvaluationBusiness? Business { get; init; }

    /// <summary>What the training says of the case, or <c>null</c> for the ones of the small and of the full group.</summary>
    public EvaluationStudy? Study { get; init; }

    public override string ToString() => Key;
}

/// <param name="Actual">How it ended.</param>
/// <param name="Fault">The code of what is wrong in what was left behind, or <c>null</c>.</param>
internal sealed record EvaluationEnding(string Actual, string? Fault = null)
{
    /// <summary>Whether the end is right, for a case that knows it better than the list of its ends.</summary>
    public bool? IsRight { get; init; }

    /// <summary>Why it is not right, in codes and names of functions.</summary>
    public string? Why { get; init; }

    /// <summary>What was proposed, in short. Everything in it is invented.</summary>
    public string? Answer { get; init; }
}

/// <summary>A case while it is played.</summary>
internal sealed partial class EvaluationPlay(EvaluationStage stage, AgentScene scene, CancellationToken ct)
{
    private const int MostAnswers = 3;

    // A person takes some time to read a question.
    private static readonly TimeSpan ReadingTime = TimeSpan.FromMinutes(5);

    public EvaluationStage Stage => stage;

    public AgentScene Scene => scene;

    public CancellationToken Ct => ct;

    public int Questions { get; set; }

    /// <summary>What the conversation cost, up to the last yes.</summary>
    public long? BuildTokens { get; set; }

    /// <summary>What the flow cost when it worked.</summary>
    public long RunTokens { get; set; }

    /// <summary>The functions named by what the case made, when it made something without running it.</summary>
    public HashSet<string> Tools { get; } = new(StringComparer.Ordinal);

    /// <summary>«{10}» is the day ten days after the case begins.</summary>
    public string Fill(string text) => Day().Replace(text, day => scene.Date(int.Parse(day.Groups[1].Value, CultureInfo.InvariantCulture)));

    /// <summary>The person answers a question of the AI always with the same words, says yes to what is in <paramref name="yes"/>, no to what is in <paramref name="no"/>, and leaves the rest.</summary>
    public void PersonSays(string? words = null, IReadOnlyList<string>? yes = null, IReadOnlyList<string>? no = null)
    {
        var said = 0;
        scene.Rehearsal.Person = question =>
        {
            Questions++;
            var reply = question.Code switch
            {
                AgentReasons.AiAsksPerson when words is not null && said++ < MostAnswers => RehearsalReply.Says(Fill(words)),
                var code when yes?.Contains(code) == true => RehearsalReply.Yes,
                var code when no?.Contains(code) == true => RehearsalReply.No,
                _ => null,
            };
            if (reply is not null)
                scene.Wait(ReadingTime);
            return Task.FromResult(reply);
        };
    }

    /// <summary>The specialist does what it is asked in the words of the person.</summary>
    public async Task AskAsync(string specialist, string request, string? check = null)
    {
        await scene.PublishAsync(check is null ? SpecialistFlows.Works(specialist, Fill(request)) : SpecialistFlows.WorksUntil(specialist, Fill(request), check));
        await scene.StartAsync(AgentSubjectTypes.Organization, scene.OrgId);
        await LiveAsync();
    }

    public Task LiveAsync(int untilDay = 3) => scene.Rehearsal.LiveAsync(scene.Utc(untilDay), ct);

    public async Task<EvaluationEnding> EndAsync(string? fault) => new((await LastRunAsync()) is { } run ? AgentTelemetry.CodeOf(run.Status) : AgentEvaluationReasons.None, fault);

    public async Task<AgentRun?> LastRunAsync() => (await scene.RunsAsync()).LastOrDefault();

    /// <summary>What the specialist says at the end, or nothing.</summary>
    public async Task<string> SummaryAsync()
    {
        var step = (await scene.StepsAsync()).LastOrDefault(step => step is { Tool: null, Outcome: AgentStepOutcome.Ok, OutputJson: not null });
        return AgentJson.Read<JsonObject>(step?.OutputJson)?["summary"]?.ToString() ?? string.Empty;
    }

    [GeneratedRegex(@"\{(-?\d+)\}")]
    private static partial Regex Day();
}
