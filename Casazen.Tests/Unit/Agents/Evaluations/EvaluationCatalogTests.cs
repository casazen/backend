using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Services;
using Casazen.Infrastructure.Agents.Services.Evaluations;
using Xunit;

namespace Casazen.Tests.Unit.Agents.Evaluations;

public class EvaluationCatalogTests
{
    private static readonly string[] Ends =
    [
        "done", "waiting", "waitingPerson", "handedOver", "failed", "cancelled", "running", "navigation", "action", "proposal", "match", "conflict", "asking", "notPossible", "none",
    ];

    [Fact]
    public void All_KeysAreUniqueAndFit()
    {
        var keys = EvaluationCatalog.All.Select(played => played.Key).ToList();

        Assert.Equal(keys.Count, keys.Distinct(StringComparer.Ordinal).Count());
        Assert.All(keys, key => Assert.InRange(key.Length, 1, AgentEvaluationResult.KeyMaxLength));
    }

    [Fact]
    public void Of_SmallSet_IsAboutTwentyCasesOfTheFullOne()
    {
        var small = EvaluationCatalog.Of(AgentEvaluationSet.Small);

        Assert.InRange(small.Count, 18, 22);
        Assert.Subset(EvaluationCatalog.Of(AgentEvaluationSet.Full).Select(played => played.Key).ToHashSet(), small.Select(played => played.Key).ToHashSet());
    }

    [Fact]
    public void Of_FullSet_TriesEverySpecialist() =>
        Assert.Empty(AgentSpecialistCatalog.All.Select(specialist => specialist.Key).Except(EvaluationCatalog.Of(AgentEvaluationSet.Full).Select(played => played.Specialist)));

    [Fact]
    public void All_EndsAreInTheContract() => Assert.All(EvaluationCatalog.All, played => Assert.All([played.Expected, .. played.Accepts], end => Assert.Contains(end, Ends)));

    [Fact]
    public void All_FunctionsBelongToTheirSpecialist()
    {
        var functions = AgentSpecialistCatalog.All.ToDictionary(specialist => specialist.Key, specialist => specialist.Tools);

        Assert.All(EvaluationCatalog.All.Where(played => functions[played.Specialist].Count > 0), played => Assert.Subset(functions[played.Specialist].ToHashSet(), played.Uses.ToHashSet()));
    }

    [Fact]
    public void All_WhatTheOwnerAskedFor_IsInTheSmallSet() =>
        Assert.Subset(
            EvaluationCatalog.Of(AgentEvaluationSet.Small).Select(played => played.Key).ToHashSet(),
            new HashSet<string>
            {
                "ospite-una-notte-in-piu", "prenotazione-dati-mancanti", "pulizia-tra-i-soggiorni", "proprietario-pagamenti-del-mese", "prenotazioni-prossimi-7-giorni", "casa-nuova", "prezzi-aumento",
                "ospite-istruzioni-malevole",
            });
}
