using System.Globalization;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Authorization;
using Casazen.Core.Search;
using Casazen.Infrastructure.Agents.Services.Memory;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Agents.Services.Builder;

public sealed class BuilderMemory(
    AppDbContext db, IAgentFlowService flows, IAgentReachReader reaches, IAgentAccess access, AgentMemorySubjects subjects, IEnumerable<AgentTextSource> texts) : IAgentBuilderMemory
{
    private const int MostRead = 300;
    private const int MostNamed = 3;

    private static readonly CultureInfo Italian = CultureInfo.GetCultureInfo("it");
    private static readonly CultureInfo English = CultureInfo.GetCultureInfo("en");

    public async Task<IReadOnlyList<AgentMemoryView>> ListAsync(Guid orgId, string userId, AgentMemoryFilter filter, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(filter);
        if (await reaches.ReachAsync(orgId, userId, ct) is not { } reach || !await access.CanAsync(orgId, userId, HostPermissions.AgentsRead, null, ct))
            throw AgentErrors.NoAccess();
        if (filter.Status is not (null or AgentMemoryStatus.Active) || filter.Scope is not (null or AgentMemoryScope.Solutions))
            return [];

        var seen = await SeenAsync(orgId, userId, ct);
        var ids = seen.Keys.ToList();
        var accepted = await db.AgentBuilderExperiences.AsNoTracking().Where(row => row.OrgId == orgId && ids.Contains(row.FlowId)).OrderByDescending(row => row.CreatedAt).Take(MostRead).ToListAsync(ct);
        var signals = await SignalsOf(orgId, userId, reach).AsNoTracking().OrderByDescending(row => row.CreatedAt).Take(MostRead).ToListAsync(ct);

        var labels = await subjects.LabelsAsync(orgId, [.. signals.Where(row => row.SubjectId is not null).Select(row => (TypeOf(row), row.SubjectId!.Value))], ct);
        IEnumerable<AgentMemoryView> views =
        [
            .. accepted.Where(row => row.PlanJson is not null || row.Corrections.Length > 0).Select(row => ViewOf(
                row.Id, row.UserId == userId, row.CreatedAt, new AgentMemorySubjectView(AgentMemorySubjectTypes.Flow, row.FlowId, seen[row.FlowId]),
                row.Corrections.Length > 0
                    ? AgentMemoryValue.Noticed(AgentMemoryCodes.BuilderCorrected, new Dictionary<string, string>(StringComparer.Ordinal) { [AgentLearningTexts.CorrectionsFact] = row.Corrections })
                    : AgentMemoryValue.Noticed(AgentMemoryCodes.BuilderAccepted, new Dictionary<string, string>(StringComparer.Ordinal)))),
            .. signals.Where(row => row.Kind == AgentBuilderSignalKind.Answer).Select(row => AnswerOf(row, userId, labels)).OfType<AgentMemoryView>(),
            .. signals.Where(row => row.Kind != AgentBuilderSignalKind.Answer).GroupBy(row => (row.Kind, row.Solution)).Select(same => UnwantedOf([.. same], userId)),
        ];
        return [.. views.Where(view => Says(view, filter.Text)).OrderByDescending(view => view.CreatedAt).ThenBy(view => view.Id)];
    }

    public async Task<bool> DeleteAsync(Guid orgId, string userId, Guid id, CancellationToken ct)
    {
        if (await reaches.ReachAsync(orgId, userId, ct) is not { } reach || !await access.CanAsync(orgId, userId, HostPermissions.AgentsWrite, null, ct))
            throw AgentErrors.NoAccess();

        var signal = await SignalsOf(orgId, userId, reach).AsNoTracking().FirstOrDefaultAsync(row => row.Id == id, ct);
        if (signal is not null)
        {
            // One line stands for all the times the same solution was refused.
            return await db.AgentBuilderSignals.Where(row => row.OrgId == orgId && (row.Id == id || (signal.Kind != AgentBuilderSignalKind.Answer && row.Kind == signal.Kind && row.Solution == signal.Solution)))
                .ExecuteDeleteAsync(ct) > 0;
        }

        var ids = (await SeenAsync(orgId, userId, ct)).Keys.ToList();
        return await db.AgentBuilderExperiences.Where(row => row.OrgId == orgId && row.Id == id && ids.Contains(row.FlowId)).ExecuteDeleteAsync(ct) > 0;
    }

    private async Task<Dictionary<Guid, string>> SeenAsync(Guid orgId, string userId, CancellationToken ct) =>
        (await flows.ListAsync(orgId, userId, new AgentFlowFilter(), ct)).ToDictionary(flow => flow.Flow.Id, flow => flow.Flow.Name);

    // Who follows some houses only reads what they said themselves, and never about a house that is no longer theirs.
    private IQueryable<AgentBuilderSignal> SignalsOf(Guid orgId, string userId, AgentReach reach)
    {
        var houses = reach.PropertyIds?.ToList();
        var organization = AgentMemoryRules.ReachesOrganization(reach);
        return db.AgentBuilderSignals.Where(row => row.OrgId == orgId && (organization || row.UserId == userId))
            .Where(row => row.Topic != nameof(AgentRequestNameKind.House) || houses == null || houses.Contains(row.SubjectId!.Value));
    }

    private static AgentMemoryView? AnswerOf(AgentBuilderSignal row, string userId, IReadOnlyDictionary<(string Type, Guid Id), string> labels)
    {
        var facts = new Dictionary<string, string>(StringComparer.Ordinal) { ["question"] = row.Question ?? string.Empty };
        if (row.SubjectId is not { } subject)
        {
            facts["answer"] = row.Answer ?? string.Empty;
            return ViewOf(row.Id, row.UserId == userId, row.CreatedAt, null, AgentMemoryValue.Noticed(AgentMemoryCodes.BuilderAnswer, facts));
        }

        return labels.TryGetValue((TypeOf(row), subject), out var label)
            ? ViewOf(row.Id, row.UserId == userId, row.CreatedAt, new AgentMemorySubjectView(TypeOf(row), subject, label), AgentMemoryValue.Noticed(AgentMemoryCodes.BuilderChoice, facts))
            : null;
    }

    private AgentMemoryView UnwantedOf(List<AgentBuilderSignal> same, string userId)
    {
        var last = same[0];
        var functions = BuilderSolution.FromKey(last.Solution).FunctionList;
        return ViewOf(last.Id, last.UserId == userId, last.CreatedAt, null, AgentMemoryValue.Noticed(
            last.Kind == AgentBuilderSignalKind.Stopped ? AgentMemoryCodes.BuilderStopped : AgentMemoryCodes.BuilderRefused,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["cases"] = same.Count.ToString(CultureInfo.InvariantCulture),
                [AgentLearningTexts.ItalianWhatFact] = WorkOf(functions, Italian),
                [AgentLearningTexts.EnglishWhatFact] = WorkOf(functions, English),
            }));
    }

    private string WorkOf(IReadOnlyList<string> functions, CultureInfo culture)
    {
        var titles = functions.Select(name => texts.Select(source => source.Find($"AgentTool{AgentTextKeys.Pascal(name)}", culture)).FirstOrDefault(title => title is not null)).OfType<string>().Take(MostNamed).ToList();
        return titles.Count > 0 ? string.Join(", ", titles) : AgentLearningTexts.Resources.GetString("BuilderWork_none", culture)!;
    }

    private static string TypeOf(AgentBuilderSignal row) => row.Topic == nameof(AgentRequestNameKind.House) ? AgentMemorySubjectTypes.Property : AgentMemorySubjectTypes.Supplier;

    private static bool Says(AgentMemoryView view, string? wanted)
    {
        if (string.IsNullOrWhiteSpace(wanted))
            return true;

        var text = $" {SearchText.Fold($"{AgentLearningTexts.Memory(view.Value, view.Subject?.Label, CultureInfo.CurrentUICulture)} {view.Subject?.Label}")}";
        return SearchText.Fold(wanted).Split(' ', StringSplitOptions.RemoveEmptyEntries).All(word => text.Contains($" {word}", StringComparison.Ordinal));
    }

    private static AgentMemoryView ViewOf(Guid id, bool byReader, DateTime createdAt, AgentMemorySubjectView? subject, AgentMemoryValue value) => new(
        id, AgentMemoryScope.Solutions, subject, value, AgentMemorySource.Observed, AgentMemoryTrust.Inferred, AgentMemoryStatus.Active, Cases: 1, AuthorName: null, byReader, createdAt, DecidedAt: null,
        LastUsedAt: null, ExpiresAt: null, HasChosenExpiry: false, IsRecheck: false, ConflictsWith: [], Setting: null);
}
