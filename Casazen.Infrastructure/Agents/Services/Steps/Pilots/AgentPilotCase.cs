using System.Text.Json;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;

namespace Casazen.Infrastructure.Agents.Services.Steps.Pilots;

/// <summary>
/// The next thing the code does in a step without the AI: an action, or the end of the step. <paramref name="Content"/> is the input of the action, or the output of the step.
/// </summary>
public sealed record AgentPilotMove(string? Tool, JsonElement? Content, string Status = "", string Summary = "")
{
    public static AgentPilotMove Do(string tool, object input) => new(tool, AgentJson.ToElement(input));

    public static AgentPilotMove Done(string summary, object? output = null) => new(null, output is null ? null : AgentJson.ToElement(output), "done", summary);

    public static AgentPilotMove Rejected(string why) => new(null, null, "rejected", why);

    public static AgentPilotMove Ask(string question) => new(null, null, "needsPerson", question);
}

public sealed record AgentPilotTurn(string Tool, JsonElement? Input, bool Ok, string Reason, JsonElement? Output);

/// <summary>What a pilot sees of a step: the same facts the AI would read, and nothing more.</summary>
public sealed class AgentPilotCase
{
    public const string PersonAnswered = "The person answered: ";

    private readonly AgentStepContext _context;
    private readonly IAgentToolCatalog _catalog;

    public AgentPilotCase(AgentStepContext context, IReadOnlyList<AgentRecalledMemory> memories, IAgentToolCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(context);

        (_context, _catalog, Memories) = (context, catalog, memories);
        Turns = [.. context.Memory.Turns.Select(turn => new AgentPilotTurn(
            turn.Tool, turn.Arguments, turn.Result.TextAt("outcome") == AgentJsonNames.Camel(nameof(AgentStepOutcome.Ok)), turn.Result.TextAt("reason") ?? string.Empty, turn.Result.At("output")))];
        Language = AgentReadyTasks.LanguageOf(context.Step.Message);
    }

    public IReadOnlyList<AgentRecalledMemory> Memories { get; }

    public IReadOnlyList<AgentPilotTurn> Turns { get; }

    public AgentPilotTurn? Last => Turns.Count == 0 ? null : Turns[^1];

    /// <summary>The language of the text of the step when it is still the one CasaZen wrote. <c>null</c> when a person or the AI wrote it: then only the AI knows what it asks.</summary>
    public string? Language { get; }

    /// <summary>A person has just answered or a control has just sent the work back.</summary>
    public bool CalledBack => _context.Memory.Note is not null;

    public string? PersonSaid => _context.Memory.Note is { } note && note.StartsWith(PersonAnswered, StringComparison.Ordinal) ? note[PersonAnswered.Length..] : null;

    /// <summary>The case was read again after those words: whatever they asked for is already in the last turns.</summary>
    public bool HasReadSince => _context.Memory is { Note: { } note, NotePlace: { } place } && place.Note == note && place.Turns < Turns.Count;

    /// <summary>
    /// The rules of a ready step are enough: nobody added a word of their own. What a person wrote, in an answer or in the memory, needs somebody who understands it.
    /// </summary>
    public bool RulesAreEnough => Language is not null && _context.Memory.Answers.Count == 0 && NobodyAddedARule;

    // A habit CasaZen counted has a code: the pilots read it. The words of a person do not.
    private bool NobodyAddedARule => Memories.All(memory => !memory.Contradicted && (memory.Trust == AgentMemoryTrust.Inferred || memory.Value.Code is not null));

    /// <summary>A person wrote something about this very house.</summary>
    public bool HouseHasRules => Memories.Any(memory => memory.Scope == AgentMemoryScope.Property && memory.Value.Code is null);

    public Guid? BookingId => _context.Subject.BookingId ?? (_context.Subject.Type == AgentSubjectTypes.Booking ? _context.Subject.Id : null);

    public Guid? PropertyId => _context.Subject.PropertyId ?? (_context.Subject.Type == AgentSubjectTypes.Property ? _context.Subject.Id : null);

    public string SubjectType => _context.Subject.Type;

    public decimal? MaxAmount => _context.Limits.MaxAmount;

    public IReadOnlyDictionary<string, JsonElement> Before => _context.Outputs;

    public bool StartsWith(string eventName) => _context.Definition.Triggers.Any(trigger => trigger.Kind == AgentTriggerKind.Event && trigger.Event == eventName);

    public bool Has(string tool) => _context.Limits.AllowedTools.Contains(tool, StringComparer.Ordinal);

    public bool Knows(string skill) => _context.Step.Skills.Contains(skill, StringComparer.Ordinal);

    public AgentPilotTurn? Latest(string tool) => Turns.LastOrDefault(turn => turn.Tool == tool);

    /// <summary>Already read, and nothing happened since that could have changed it.</summary>
    public bool IsFresh(AgentPilotMove read) =>
        read is { Tool: { } name, Content: { } input }
        && _catalog.Find(name, _context.Limits.VersionOf(name)) is { } tool
        && _context.Memory.Reads.Contains(AgentToolInput.Fingerprint(tool.Descriptor, input));
}
