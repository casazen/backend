using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Agents.Services;

/// <summary>What the person wrote in a run, in their own words. The AI has read the same answers with the contacts and the codes hidden.</summary>
internal static class AgentRunAnswers
{
    public static async Task<IReadOnlyList<string>> NewestFirstAsync(AppDbContext db, Guid orgId, Guid runId, CancellationToken ct)
    {
        var written = await db.AgentWaits.AsNoTracking()
            .Where(wait => wait.OrgId == orgId && wait.RunId == runId && wait.Kind == AgentWaitKind.Reply && wait.Option == AgentAnswerOptions.Approve && wait.ValueJson != null)
            .OrderByDescending(wait => wait.ResolvedAt)
            .Select(wait => wait.ValueJson)
            .ToListAsync(ct);
        return [.. written.Select(json => AgentJson.Read<string>(json)).OfType<string>()];
    }
}
