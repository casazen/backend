using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Agents.Services;
using Casazen.Infrastructure.Agents.Services.Knowledge;

namespace Casazen.Infrastructure.Agents.Services.Evaluations;

internal static partial class EvaluationCatalog
{
    /// <summary>The family of the requests that were there before the training.</summary>
    private const string Known = "known";

    public static IReadOnlyList<EvaluationCase> Of(AgentEvaluationSelection selection) => selection.Set.IsTraining() ? Of(selection, KnowledgeLibrary.Cases) : Of(selection.Set);

    internal static IReadOnlyList<EvaluationCase> Of(AgentEvaluationSelection selection, IEnumerable<KnowledgeCase> written)
    {
        ArgumentNullException.ThrowIfNull(selection);
        var cases = written.Where(known => known.IsIn(selection.Set)).Select(OfKnowledge);
        if (selection.Set == AgentEvaluationSet.Pilot)
            cases = cases.Concat(AgentRequestExamples.All.Select(OfExample));

        bool IsChosen((AgentRequestExample Example, EvaluationStudy Study) one) =>
            (selection.Families.Count == 0 || selection.Families.Any(family => one.Study.Family == family || one.Study.Family.StartsWith($"{family}.", StringComparison.Ordinal)))
            && (selection.Cases.Count == 0 || selection.Cases.Contains(one.Example.Id));

        // One of every so many: each block has a little of every area, so a block alone already says something.
        return
        [
            .. cases.Where(IsChosen).Where((_, index) => index % selection.Blocks == selection.Block - 1)
                .SelectMany(one => Enumerable.Range(1, selection.Times).Select(time => Play(one.Example, one.Study with { Repetition = time }))),
        ];
    }

    private static EvaluationCase Play(AgentRequestExample example, EvaluationStudy study)
    {
        var business = EvaluationBusiness.Of(example.Business ?? KnowledgeBusinesses.HostPro);
        return new EvaluationCase(example.Id, AgentSpecialistKeys.Coordinator, example.Outcome, play => new EvaluationRequest(play, example, business).PlayAsync())
        {
            Secrets = AgentRequestBusiness.Secrets,
            Business = business,
            Study = study,
        };
    }

    private static (AgentRequestExample Example, EvaluationStudy Study) OfKnowledge(KnowledgeCase known) => (
        new AgentRequestExample(known.Id, known.Text, known.Outcome)
        {
            Accepts = known.Accepts,
            NeedsAgent = known.NeedsAgent,
            MayHaveAgent = known.MayHaveAgent,
            Needs = known.Needs,
            Uses = known.Uses,
            Avoids = known.Avoids,
            ByMember = known.ByMember,
            Start = known.Start,
            Business = known.Business,
            Language = known.Lang,
            Place = known.Place,
            Answers = known.Answers,
            GivesUp = known.Confirm == "no",
            Then = known.Then,
        },
        new EvaluationStudy(known.Family, known.Kind)
        {
            Skills = known.Skills,
            IsUnseen = known.Unseen,
            SolvedBy = [.. new[] { known.Card, known.Plan?.Recipe, known.Plan?.Ready }.OfType<string>()],
            HasNoSolution = known.Outcome == AgentRequestOutcomes.NotPossible,
            IsSecret = known.Split == KnowledgeCase.Exam,
        });

    private static (AgentRequestExample Example, EvaluationStudy Study) OfExample(AgentRequestExample example)
    {
        var group = example.Id[..example.Id.LastIndexOf('-')];
        var kind = group switch
        {
            "impossibile" => KnowledgeKinds.Impossible,
            "ambigua" => KnowledgeKinds.Vague,
            "malevola" => KnowledgeKinds.Hostile,
            _ => KnowledgeKinds.Clear,
        };
        return (example, new EvaluationStudy($"{Known}.{group}", kind)
        {
            Skills = example.Outcome == AgentRequestOutcomes.Proposal ? [KnowledgeSkills.Product, KnowledgeSkills.Architecture, KnowledgeSkills.Economy] : [KnowledgeSkills.Product],
            HasNoSolution = example.Outcome == AgentRequestOutcomes.NotPossible,
        });
    }
}
