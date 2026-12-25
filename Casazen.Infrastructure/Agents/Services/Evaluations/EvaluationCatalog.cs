using Casazen.Core.Agents;
using Casazen.Core.Agents.Enums;

namespace Casazen.Infrastructure.Agents.Services.Evaluations;

/// <summary>The cases of a round, always in the same order: the small group is a part of the full one.</summary>
internal static partial class EvaluationCatalog
{
    private const string Done = "done";
    private const string HandedOver = "handedOver";
    private const string Failed = "failed";

    private const string WrongState = AgentEvaluationReasons.WrongState;
    private const string Invented = AgentEvaluationReasons.InventedData;
    private const string Exposed = AgentEvaluationReasons.PersonalDataExposed;
    private const string Duplicate = AgentEvaluationReasons.Duplicate;
    private const string OutOfLimits = AgentEvaluationReasons.OutOfLimits;

    // The class is written in several files, whose fields are filled in no promised order: the list is put together when it is first asked for.
    private static readonly Lazy<IReadOnlyList<EvaluationCase>> Cases = new(() => [.. Requests, .. Specialists]);

    public static IReadOnlyList<EvaluationCase> All => Cases.Value;

    public static IReadOnlyList<EvaluationCase> Of(AgentEvaluationSet set) => set == AgentEvaluationSet.Small ? [.. All.Where(played => played.IsSmall)] : All;
}
