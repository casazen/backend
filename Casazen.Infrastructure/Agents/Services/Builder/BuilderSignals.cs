using System.Text.RegularExpressions;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Features;
using Casazen.Core.Search;
using Casazen.Infrastructure.Agents.Services.Observability;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Agents.Services.Builder;

/// <summary>
/// Writes what a request teaches without becoming a flow, with no AI: the answers to the questions and the drafts nobody wanted. It never stops the conversation: what cannot be kept
/// is only not learned.
/// </summary>
public sealed partial class BuilderSignals(AppDbContext db, IFeatureFlags featureFlags, TimeProvider clock, ILogger<BuilderSignals> logger)
{
    private const int MostAnswers = 200;

    private const int ShortestName = 3;

    // One word is enough to say who: people rarely write the whole name. These are in the names of many houses and suppliers, and say what they are.
    private static readonly HashSet<string> OfManyNames = new(
        [
            "casa", "case", "villa", "appartamento", "appartamenti", "monolocale", "bilocale", "trilocale", "camera", "camere", "stanza", "attico", "loft", "studio", "suite", "home", "house", "apartment", "flat", "room",
            "pulizia", "pulizie", "lavanderia", "biancheria", "manutenzione", "manutenzioni", "servizi", "servizio", "idraulico", "elettricista", "giardiniere", "cleaning", "laundry", "maintenance", "services",
            "del", "della", "dei", "delle", "degli", "per", "con", "the", "and", "test", "demo",
        ],
        StringComparer.Ordinal);

    private static readonly AgentRequestStatus[] WithADraft = [AgentRequestStatus.Proposal, AgentRequestStatus.Match, AgentRequestStatus.Conflict, AgentRequestStatus.Testing, AgentRequestStatus.Ready];

    private bool IsOn => featureFlags.IsOn(FeatureFlags.AgentBuilderSkill);

    /// <summary>What was read in a file, or answered by a function, can be the words of a guest or of a supplier: a question born there teaches nothing.</summary>
    internal static bool CanTeach(AgentRequestState state, AgentRequestQuestion question, string answer) =>
        BuilderAnswered.TopicOf(question) is not null && state.Files.Count == 0 && state.Turns.Count == 0 && answer.Trim().Length is > 0 and <= BuilderAnswered.MaxAnswerLength;

    /// <param name="context">Already with the answer among the messages.</param>
    /// <param name="subject">The house or the supplier that was chosen.</param>
    internal async Task AnsweredAsync(BuilderContext context, AgentRequestQuestion question, string answer, Guid? subject, CancellationToken ct)
    {
        if (!context.Abilities.HasSkill || BuilderAnswered.TopicOf(question) is not { } topic || BuilderDelegation.IsGivenBy(context.State)
            || (question.About is not null && subject is null) || SaysWho(context, subject is null ? $"{question.Text}\n{answer}" : question.Text))
        {
            return;
        }

        var known = await db.AgentBuilderSignals.Where(row => row.OrgId == context.OrgId && row.Kind == AgentBuilderSignalKind.Answer).OrderByDescending(row => row.CreatedAt).Take(MostAnswers).ToListAsync(ct);
        var row = known.Find(item => BuilderAnswered.Of(item).IsFor(topic, question.Text, question.Topics!));
        if (row is null)
            db.AgentBuilderSignals.Add(row = new AgentBuilderSignal { OrgId = context.OrgId, Kind = AgentBuilderSignalKind.Answer, Topic = topic });

        row.UserId = context.UserId;
        row.Functions = BuilderExperience.Join(question.Topics!);
        row.Question = question.Text;
        row.Answer = subject is null ? answer.Trim() : null;
        row.SubjectId = subject;
        row.CreatedAt = clock.GetUtcNow().UtcDateTime;
        if (await SavedAsync(row, ct))
            logger.LogInformation("The Builder learned an answer about {Topic} for org {OrgId}", topic, context.OrgId);
    }

    /// <summary>The person closed the request with a draft in front of them.</summary>
    internal async Task RefusedAsync(AgentRequest request, AgentRequestState state, CancellationToken ct)
    {
        if (!IsOn || state.Learning is null || state.Proposal is null)
            return;

        AgentMetrics.RequestEnded(BuilderOutcomes.Refused);
        if (RefusalOf(request, state) is not { } row || await db.AgentBuilderSignals.AnyAsync(item => item.OrgId == request.OrgId && item.Id == row.Id, ct))
            return;

        db.AgentBuilderSignals.Add(row);
        if (await SavedAsync(row, ct))
            logger.LogInformation("The Builder learned that request {RequestId} of org {OrgId} did not want its draft", request.Id, request.OrgId);
    }

    /// <summary>To be called before the expired requests and the experience of the deleted flows go: what they taught stays, in codes.</summary>
    internal async Task<int> KeepFromWhatExpiresAsync(DateTime now, CancellationToken ct)
    {
        if (!IsOn)
            return 0;

        var rows = new List<AgentBuilderSignal>();
        var expired = db.AgentRequests.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).AsNoTracking().Where(request => request.ExpiresAt < now && WithADraft.Contains(request.Status)).AsAsyncEnumerable();
        await foreach (var request in expired.WithCancellation(ct))
        {
            var state = AgentRequestState.FromStored(request.StateJson);
            if (state.Learning is null || state.Proposal is null)
                continue;

            AgentMetrics.RequestEnded(BuilderOutcomes.Abandoned);
            if (RefusalOf(request, state) is { } refusal)
                rows.Add(refusal);
        }

        var flows = db.AgentFlows.IgnoreQueryFilters();
        var gone = await db.AgentBuilderExperiences.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).AsNoTracking()
            .Where(row => row.PlanJson != null && flows.Any(flow => flow.Id == row.FlowId && flow.OrgId == row.OrgId && flow.DeletedAt != null)).ToListAsync(ct);
        rows.AddRange(gone.Select(row => (Row: row, Solution: BuilderExperience.SolutionOf(row))).Where(item => item.Solution is not null).Select(item => new AgentBuilderSignal
        {
            Id = item.Row.Id,
            OrgId = item.Row.OrgId,
            Kind = AgentBuilderSignalKind.Stopped,
            UserId = item.Row.UserId,
            Functions = item.Row.Functions,
            Solution = item.Solution!.Key,
            CreatedAt = now,
        }));

        var ids = rows.Select(row => row.Id).ToList();
        var there = (await db.AgentBuilderSignals.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).Where(row => ids.Contains(row.Id)).Select(row => row.Id).ToListAsync(ct)).ToHashSet();
        db.AgentBuilderSignals.AddRange(rows.Where(row => !there.Contains(row.Id)));
        return await db.SaveChangesAsync(ct);
    }

    /// <summary>Who switches a solution on wants it again: the times it was refused before do not count any more.</summary>
    internal async Task WantedAsync(Guid orgId, BuilderSolution solution, CancellationToken ct) =>
        await db.AgentBuilderSignals.Where(row => row.OrgId == orgId && row.Kind != AgentBuilderSignalKind.Answer && row.Solution == solution.Key).ExecuteDeleteAsync(ct);

    // The draft of a change says how one flow should not become, and nothing of how the next ones should be made.
    private AgentBuilderSignal? RefusalOf(AgentRequest request, AgentRequestState state)
    {
        if (state.Proposal is not { FlowId: null } draft)
            return null;

        var solution = BuilderSolution.Of(draft.Definition, draft.Routines);
        return new AgentBuilderSignal
        {
            Id = request.Id,
            OrgId = request.OrgId,
            Kind = AgentBuilderSignalKind.Refused,
            UserId = request.UserId,
            Functions = BuilderExperience.Join(solution.FunctionList),
            Solution = solution.Key,
            CreatedAt = clock.GetUtcNow().UtcDateTime,
        };
    }

    private static bool SaysWho(BuilderContext context, string text)
    {
        var said = WordsOf(text).ToHashSet(StringComparer.Ordinal);
        var names = context.Places.Houses.Concat(context.Places.Archived).Concat(context.Places.Suppliers).Concat(context.Places.Colleagues).Concat(context.Places.Owners).Select(name => name.Label)
            .Concat(context.State.Names.SelectMany(name => new[] { name.Words, name.Label }));
        return AgentMemoryGuard.Refuse(text) is not null
            || BuilderShield.For(context.Places, context.State, context.Abilities).Protect(text) != text
            || names.SelectMany(WordsOf).Any(word => word.Length >= ShortestName && !OfManyNames.Contains(word) && said.Contains(word));
    }

    private static string[] WordsOf(string text) => [.. NotALetter().Split(SearchText.Fold(text)).Where(word => word.Length > 0)];

    [GeneratedRegex(@"[^\p{L}\p{N}]+", RegexOptions.CultureInvariant)]
    private static partial Regex NotALetter();

    private async Task<bool> SavedAsync(AgentBuilderSignal row, CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException ex)
        {
            db.Entry(row).State = EntityState.Detached;
            logger.LogWarning(ex, "The Builder could not keep what it learned for org {OrgId}", row.OrgId);
            return false;
        }
    }
}
