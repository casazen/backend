using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;

namespace Casazen.Core.Agents.Contracts;

/// <summary>
/// What the agents remember of an organization. A memory is a fact, never an instruction: it cannot go over a rule, a permission or a limit. With the memory off nothing is
/// written and nothing is recalled; who opens the page can still read and delete what is there.
/// </summary>
public interface IAgentMemory
{
    /// <summary>What a person says explicitly: active at once, unless it says the opposite of another memory or of a setting. Then it waits for the person's choice.</summary>
    Task<AgentMemoryView> RememberAsync(Guid orgId, string userId, AgentMemoryDraft draft, CancellationToken ct);

    /// <summary>The memories worth for one step, the most pertinent first, at most <see cref="AgentMemoryRules.MaxPerStep"/>.</summary>
    Task<IReadOnlyList<AgentRecalledMemory>> RecallAsync(Guid orgId, AgentMemoryQuery query, CancellationToken ct);

    /// <summary>What CasaZen noticed by itself: always a proposal. <c>null</c> when there is nothing to propose, for example because the person already said no.</summary>
    Task<Guid?> ProposeAsync(Guid orgId, AgentMemoryObservation observation, CancellationToken ct);

    /// <summary>The proposal becomes active, and the memory that says the opposite ends.</summary>
    Task<AgentMemoryView> ConfirmAsync(Guid orgId, string userId, Guid id, CancellationToken ct);

    Task RejectAsync(Guid orgId, string userId, Guid id, CancellationToken ct);

    Task<IReadOnlyList<AgentMemoryView>> ListAsync(Guid orgId, string userId, AgentMemoryFilter filter, CancellationToken ct);

    Task<AgentMemoryView> ChangeAsync(Guid orgId, string userId, Guid id, AgentMemoryChange change, CancellationToken ct);

    Task DeleteAsync(Guid orgId, string userId, Guid id, CancellationToken ct);
}

/// <summary>«Ricordati che…», said to the Builder or in «Chiedi a CasaZen»: finds what the sentence is about and remembers it.</summary>
public interface IAgentMemoryRequests
{
    Task<AgentMemoryRequestResult> HandleAsync(Guid orgId, string userId, string message, AgentMemoryPlace place, CancellationToken ct);
}

public sealed record AgentMemoryDraft(AgentMemoryScope Scope, string? SubjectType, Guid? SubjectId, string Text, DateTime? ExpiresAt = null);

/// <summary>A member that is <c>null</c> stays as it is.</summary>
public sealed record AgentMemoryChange(string? Text, DateTime? ExpiresAt, bool ClearsExpiry = false);

public sealed record AgentMemoryFilter(AgentMemoryStatus? Status = null, AgentMemoryScope? Scope = null, string? Text = null);

/// <summary><paramref name="Cases"/>: how many cases agree. Below <see cref="AgentMemoryRules.CasesToPropose"/> the person does not see it yet.</summary>
public sealed record AgentMemoryObservation(
    AgentMemoryScope Scope, string? SubjectType, Guid? SubjectId, AgentMemoryKey Key, AgentMemoryValue Value, int Cases, AgentMemorySource Source = AgentMemorySource.Observed);

/// <param name="Subject">The case the step works on.</param>
/// <param name="FlowId">The flow that asks: its own memories come first.</param>
/// <param name="About">What the step has to do: the memories on the same topics come first.</param>
/// <param name="DryRun">In a trial the memories are read but not counted as used.</param>
public sealed record AgentMemoryQuery(AgentSubject Subject, Guid? FlowId, string? About, bool DryRun = false);

/// <param name="Contradicted">Somebody said the opposite and nobody chose yet: the agent has to ask.</param>
/// <param name="Topics">What it speaks of, in the words of <see cref="AgentMemoryVocabulary"/>. None when nobody can tell.</param>
public sealed record AgentRecalledMemory(
    Guid Id, AgentMemoryScope Scope, string? SubjectType, Guid? SubjectId, AgentMemoryValue Value, AgentMemoryTrust Trust, bool Contradicted, IReadOnlyList<string>? Topics = null);

public sealed record AgentMemoryView(
    Guid Id,
    AgentMemoryScope Scope,
    AgentMemorySubjectView? Subject,
    AgentMemoryValue Value,
    AgentMemorySource Source,
    AgentMemoryTrust Trust,
    AgentMemoryStatus Status,
    int Cases,
    string? AuthorName,
    bool ByReader,
    DateTime CreatedAt,
    DateTime? DecidedAt,
    DateTime? LastUsedAt,
    DateTime? ExpiresAt,
    bool HasChosenExpiry,
    bool IsRecheck,
    IReadOnlyList<Guid> ConflictsWith,
    AgentMemorySetting? Setting);

public sealed record AgentMemorySubjectView(string Type, Guid Id, string? Label);

/// <summary>The information already has its place in the settings: it is changed at <paramref name="Url"/>, not remembered twice.</summary>
public sealed record AgentMemorySetting(string Code, string? Current, string Url);

/// <summary>Where the person is while speaking: the house of the open page is the one meant when the sentence names none.</summary>
public sealed record AgentMemoryPlace(Guid? PropertyId = null, AgentMemorySubjectView? Chosen = null);

public enum AgentMemoryRequestOutcome
{
    NotARequest,
    Off,
    Saved,

    /// <summary>It says the opposite of another memory: the person chooses which one stays.</summary>
    Conflict,

    /// <summary>It is changed in the settings.</summary>
    InSettings,

    /// <summary>The sentence can be about more than one thing: <see cref="AgentMemoryRequestResult.Choices"/>.</summary>
    AskWhich,
    Refused,
}

public sealed record AgentMemoryRequestResult(AgentMemoryRequestOutcome Outcome, AgentMemoryView? Memory = null)
{
    public IReadOnlyList<AgentMemorySubjectView> Choices { get; init; } = [];

    /// <summary>The code of the refusal, the same of the errors of the API.</summary>
    public string? Code { get; init; }

    public string? MessageKey { get; init; }

    public IReadOnlyList<object> MessageArgs { get; init; } = [];
}

/// <summary>What the memory, the register of the actions and the suggestions hold about a member who leaves the organization. Staged on the context of the caller.</summary>
public interface IAgentMemberDataEraser
{
    Task<int> EraseAsync(Guid orgId, Guid memberId, string userId, CancellationToken ct);
}
