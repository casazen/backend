using Casazen.Core.Agents.Contracts;
using Casazen.Infrastructure.Agents.Tools;
using Casazen.Tests.Unit.Cleaning;
using Xunit;

namespace Casazen.Tests.Unit.Agents.Tools;

public class CleaningLookTests
{
    private static readonly DateTime LateAt = CleaningCaseRulesTests.At(15, 0);

    [Theory]
    [InlineData(false, false, false, CleaningView.BeforeTheDeparture)]
    [InlineData(false, true, false, CleaningView.TheDayBefore)]
    [InlineData(true, false, false, CleaningView.AsTheJobWasLeft)]
    [InlineData(true, true, false, CleaningView.AsTheJobWasLeft)]
    [InlineData(true, false, true, CleaningView.WhenItWasLate)]
    [InlineData(true, true, true, CleaningView.WhenItWasLate)]
    public void OfATrial_WhatTheFlowDoesNotDoItself_IsThere(bool ofAJob, bool onlyObserved, bool late, CleaningView expected) =>
        Assert.Equal(new CleaningLook(expected, late ? LateAt : null), CleaningLook.OfATrial(ofAJob, onlyObserved, late ? LateAt : null));

    [Fact]
    public void MomentOf_OnlyACaseThatIsOver_GoesBack()
    {
        var cleaning = CleaningCaseRulesTests.Case(null);
        var departure = cleaning.Window.DepartureUtc;

        Assert.Equal(departure.AddDays(-1), CleaningLook.OfATrial(false, true, null).MomentOf(cleaning, departure));
        Assert.Equal(departure.AddDays(-1), CleaningLook.OfATrial(false, false, null).MomentOf(cleaning, departure));
        Assert.Null(CleaningLook.OfATrial(false, true, null).MomentOf(cleaning, departure.AddMinutes(-1)));
        Assert.Null(CleaningLook.OfATrial(true, false, null).MomentOf(cleaning, departure.AddDays(9)));
        Assert.Null(CleaningLook.AsItIs.MomentOf(cleaning, departure.AddDays(9)));
        Assert.Equal(LateAt, CleaningLook.OfATrial(true, false, LateAt).MomentOf(cleaning, departure.AddDays(9)));
    }

    [Fact]
    public void AsItsEventOpens_AJobThatWasLate_KeepsTheMoment()
    {
        var stay = Guid.NewGuid();
        var job = new AgentSubject(AgentSubjectTypes.ServiceRequest, Guid.NewGuid(), Guid.NewGuid(), stay) { LateAt = LateAt };

        var opened = job.AsItsEventOpens();

        Assert.Equal((AgentSubjectTypes.Booking, stay, (Guid?)job.Id, (DateTime?)LateAt), (opened.Type, opened.Id, opened.Job(), opened.LateAt));
    }
}
