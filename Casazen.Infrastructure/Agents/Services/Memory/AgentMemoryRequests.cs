using System.Text.RegularExpressions;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;

namespace Casazen.Infrastructure.Agents.Services.Memory;

public sealed partial class AgentMemoryRequests(
    IAgentMemory memory, AgentMemorySubjects subjects, IAgentReachReader reaches, IAgentSettingsService settings, IFeatureFlags featureFlags) : IAgentMemoryRequests
{
    public async Task<AgentMemoryRequestResult> HandleAsync(Guid orgId, string userId, string message, AgentMemoryPlace place, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(place);
        if (!AgentMemoryRequestText.TryRead(message, out var text))
            return new AgentMemoryRequestResult(AgentMemoryRequestOutcome.NotARequest);
        if (!featureFlags.IsOn(FeatureFlags.AgentMemory) || !(await settings.GetAsync(orgId, ct)).MemoryEnabled)
            return new AgentMemoryRequestResult(AgentMemoryRequestOutcome.Off) { Code = "agent_memory_off", MessageKey = "AgentMemoryOff" };
        if (await reaches.ReachAsync(orgId, userId, ct) is not { } reach)
            return Refused(AgentErrors.NoAccess());

        var subject = place.Chosen;
        if (subject is null)
        {
            var named = await subjects.NamedInAsync(orgId, text, reach, ct);
            if (named.Count > 1)
                return new AgentMemoryRequestResult(AgentMemoryRequestOutcome.AskWhich) { Choices = named };
            subject = named.Count == 1
                ? named[0]
                : place.PropertyId is { } house && !EveryHouse().IsMatch(text) ? new AgentMemorySubjectView(AgentMemorySubjectTypes.Property, house, null) : null;
        }

        try
        {
            var view = await memory.RememberAsync(orgId, userId, new AgentMemoryDraft(ScopeOf(subject), subject?.Type, subject?.Id, text), ct);
            return new AgentMemoryRequestResult(
                view switch
                {
                    { Status: AgentMemoryStatus.Active } => AgentMemoryRequestOutcome.Saved,
                    { Setting: not null } => AgentMemoryRequestOutcome.InSettings,
                    _ => AgentMemoryRequestOutcome.Conflict,
                },
                view);
        }
        catch (DomainException ex)
        {
            return Refused(ex);
        }
        catch (NotFoundException ex)
        {
            return new AgentMemoryRequestResult(AgentMemoryRequestOutcome.Refused) { Code = ex.Code, MessageKey = ex.MessageKey };
        }
    }

    private static AgentMemoryRequestResult Refused(DomainException ex) => new(AgentMemoryRequestOutcome.Refused) { Code = ex.Code, MessageKey = ex.MessageKey, MessageArgs = ex.MessageArgs };

    private static AgentMemoryScope ScopeOf(AgentMemorySubjectView? subject) => subject?.Type switch
    {
        null => AgentMemoryScope.Organization,
        AgentMemorySubjectTypes.Property => AgentMemoryScope.Property,
        AgentMemorySubjectTypes.Supplier => AgentMemoryScope.Supplier,
        AgentMemorySubjectTypes.Flow => AgentMemoryScope.Flow,
        _ => AgentMemoryScope.Person,
    };

    [GeneratedRegex(@"\b(?:(?:in\s+)?(?:tutte|ogni)\s+(?:le\s+)?(?:mie\s+|nostre\s+)?(?:cas[ae]|immobil[ei]|appartament[oi])|(?:all|every)\s+(?:the\s+|my\s+|our\s+)?(?:houses?|homes?|propert(?:y|ies)|apartments?))\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EveryHouse();
}
