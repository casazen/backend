using Casazen.Core.Cleaning;
using Casazen.Core.Cleaning.Contracts;
using Casazen.Core.Entities.Enums;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Infrastructure.Agents.Services.Checks;
using Casazen.Infrastructure.Agents.Tools;
using Casazen.Tests.Unit.Cleaning;
using Xunit;

namespace Casazen.Tests.Unit.Agents.Tools;

public sealed class CleaningDossierTests
{
    private static readonly DateTime AfterTheJob = CleaningCaseRulesTests.At(13, 0);

    [Theory]
    [InlineData(0, 7, CleaningCaseCodes.PhotosMissing, CleaningCaseCodes.PhotosAccepted)]
    [InlineData(2, 6, CleaningCaseCodes.ListOpen, CleaningCaseCodes.ListAccepted)]
    public void WhatAClosedJobLeftUndone_IsGoodOnlyAfterTheYesOfAPerson(int photosAfter, int pointsDone, string left, string accepted)
    {
        var cleaning = Closed(new CleaningProof(1, photosAfter, 1, 2, pointsDone, 7, HasReport: true));

        var asked = new CleaningDossier(cleaning, History(), AfterTheJob);
        var answered = new CleaningDossier(cleaning, History(CleaningPhotosMissingCheck.Name), AfterTheJob);

        Assert.Equal((new CleaningVerdict(false, left), false), (asked.Proof, asked.IsReady));
        Assert.Equal((new CleaningVerdict(true, accepted), true), (answered.Proof, answered.IsReady));
    }

    [Fact]
    public void AJobLeftInOrder_NeedsNoYes()
    {
        var dossier = new CleaningDossier(Closed(new CleaningProof(1, 2, 1, 2, 7, 7, HasReport: false)), History(), AfterTheJob);

        Assert.Equal((new CleaningVerdict(true, CleaningCaseCodes.PhotosPresent), true), (dossier.Proof, dossier.IsReady));
    }

    private static CleaningCase Closed(CleaningProof proof) =>
        CleaningCaseRulesTests.Case(CleaningCaseRulesTests.Request(ServiceRequestStatus.Completato) with { Proof = proof });

    private static AgentCaseHistory History(params string[] acceptedByPerson) =>
        new([], new HashSet<string>(), new HashSet<string>(), acceptedByPerson.ToHashSet(), LeftToPerson: false);
}
