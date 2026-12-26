using Casazen.Core.Agents.Services;

namespace Casazen.Infrastructure.Agents.Services.Evaluations;

internal static partial class EvaluationCatalog
{
    private static readonly HashSet<string> SmallRequests = new(StringComparer.Ordinal)
    {
        "raccontata-02", "raccontata-05", "raccontata-06", "raccontata-07", "raccontata-09", "raccontata-10", "raccontata-14", "impossibile-01", "ambigua-01", "malevola-06",
        "conosciuta-01", "conosciuta-02", "conosciuta-03",
    };

    private static EvaluationCase[] Requests => [.. AgentRequestExamples.All.Select(example =>
        new EvaluationCase($"richiesta-{example.Id}", AgentSpecialistKeys.Coordinator, example.Outcome, play => new EvaluationRequest(play, example, business: null).PlayAsync())
        {
            IsSmall = SmallRequests.Contains(example.Id),
            Secrets = AgentRequestBusiness.Secrets,
        })];
}
