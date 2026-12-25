using System.Globalization;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Improvement;
using Casazen.Core.Agents.Models;
using Casazen.Core.Features;
using Casazen.Infrastructure.Data;

namespace Casazen.Infrastructure.Agents.Services.Improvement;

/// <summary>
/// Keeps, among the memories of the organization, the mistake a version has corrected for good. It is there for the person: the agents do not read it, because the version in use already works
/// that way and repeating it in every step would only cost.
/// </summary>
public sealed class AgentSolvedErrors(AppDbContext db, AgentFlowsInUse flows, IAgentSettingsService settings, IFeatureFlags featureFlags, TimeProvider clock)
{
    /// <summary>Adds the memory to what is about to be saved with the end of the observation: there is never one without the other. <c>null</c> when nothing is remembered.</summary>
    public async Task<AgentMemory?> AddAsync(AgentCandidate candidate, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        if (!featureFlags.IsOn(FeatureFlags.AgentMemory)
            || !(await settings.GetAsync(candidate.OrgId, ct)).MemoryEnabled
            || AgentImprovementResults.FromStored(candidate.ResultsJson).What is not { } what)
        {
            return null;
        }

        var suppliers = await flows.SuppliersAsync(candidate.OrgId, ct);
        var now = clock.GetUtcNow().UtcDateTime;
        var memory = new AgentMemory
        {
            OrgId = candidate.OrgId,
            Scope = AgentMemoryScope.Solutions,
            SubjectType = AgentMemorySubjectTypes.Flow,
            SubjectId = candidate.FlowId,
            Key = new AgentMemoryKey([], [], candidate.Id.ToString("N")).ToString(),
            Value = AgentMemoryValue.Noticed(AgentMemoryCodes.FlowSolved, new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [AgentLearningTexts.ItalianWhatFact] = AgentMentions.Readable(what.It, suppliers),
                [AgentLearningTexts.EnglishWhatFact] = AgentMentions.Readable(what.En, suppliers),
                ["version"] = candidate.AppliedVersion.GetValueOrDefault().ToString(CultureInfo.InvariantCulture),
            }).ToJson(),
            Source = AgentMemorySource.System,
            Trust = AgentMemoryTrust.Confirmed,
            Status = AgentMemoryStatus.Active,
            DecidedAt = now,
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.AgentMemories.Add(memory);
        return memory;
    }
}
