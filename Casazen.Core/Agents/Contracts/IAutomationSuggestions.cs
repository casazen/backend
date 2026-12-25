using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;

namespace Casazen.Core.Agents.Contracts;

/// <summary>
/// What a person does again and again and CasaZen could do. A suggestion belongs to the person who repeats the action and turns nothing on: a yes opens a request, that goes on
/// with the questions, the trial and the confirmation of every other flow.
/// </summary>
public interface IAutomationSuggestions
{
    /// <summary>The suggestions of the reader, the ones that save more time first, with the ones put off and refused at the end.</summary>
    Task<IReadOnlyList<AutomationSuggestionView>> ListAsync(Guid orgId, string userId, CancellationToken ct);

    /// <summary>Opens the request the suggestion starts from.</summary>
    Task<AgentRequest> AcceptAsync(Guid orgId, string userId, Guid id, CancellationToken ct);

    Task SnoozeAsync(Guid orgId, string userId, Guid id, CancellationToken ct);

    /// <summary>«Non propormelo più»; with <paramref name="forever"/> false the suggestion comes back.</summary>
    Task DismissAsync(Guid orgId, string userId, Guid id, bool forever, CancellationToken ct);

    /// <summary>Looks for habits in the actions of a person. Right after an action <paramref name="justDone"/> is its code, and the person can be told at once.</summary>
    Task RecognizeAsync(Guid orgId, string userId, string? justDone, CancellationToken ct);
}

public sealed record AutomationSuggestionView(
    Guid Id,
    string Signature,
    AutomationPattern Pattern,
    AutomationSuggestionKind Kind,
    AutomationSuggestionStatus Status,
    AutomationSuggestionNames Names);

/// <summary>The names the texts need, read when the suggestion is read: the suggestion itself keeps only identifiers.</summary>
public sealed record AutomationSuggestionNames(string? Property = null, string? Choice = null);

public enum AutomationSuggestionKind
{
    Toaster,
    Popup,
    Inline,
}

/// <summary>Tells the open sessions of one person that there is a suggestion for them. It never throws.</summary>
public interface IAgentSuggestionPublisher
{
    Task SuggestedAsync(Guid orgId, string userId, Guid suggestionId, CancellationToken ct);
}

/// <summary>Writes an action that saves nothing by itself, such as an export. The others are written by the database context, together with what the person changed.</summary>
public interface IOperatorActionLog
{
    Task RecordAsync(string actionCode, string subjectType, Guid? propertyId, IReadOnlyList<string> conditions, CancellationToken ct);
}
