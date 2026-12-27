using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Improvement;
using Casazen.Core.Agents.Models;
using Xunit;

namespace Casazen.Tests.Unit.Agents.Improvement;

public class AgentCaseReviewTests
{
    private const string Request = "supplier.request";

    private static readonly DateOnly Sunday = new(2026, 12, 20);

    private readonly Guid _anna = Guid.NewGuid();

    [Fact]
    public void SignalsOf_CaseThatWentWell_TeachesNothing() => Assert.Empty(AgentCaseReview.SignalsOf(Closed(AgentRunStatus.Done, AgentReasons.GoalReached)));

    [Theory]
    [InlineData(AgentReasons.AiOutOfCredit)]
    [InlineData(AgentReasons.ToolModuleMissing)]
    [InlineData(AgentReasons.SubjectGone)]
    [InlineData(AgentReasons.OwnerNoAccess)]
    public void SignalsOf_EndThatIsNotOfTheFlow_TeachesNothing(string code) => Assert.Empty(AgentCaseReview.SignalsOf(Closed(AgentRunStatus.HandedOver, code)));

    [Fact]
    public void SignalsOf_SupplierDeclined_KeepsWhoAndTheDayOfTheWork()
    {
        var closed = Closed(AgentRunStatus.Done, AgentReasons.GoalReached) with { Requests = [new(_anna, Sunday, AgentRequestEnd.Declined, Request, "a1")] };

        var signal = Assert.Single(AgentCaseReview.SignalsOf(closed));

        Assert.Equal((AgentErrorKind.ExternalEvent, AgentLessonCodes.SupplierDeclined, Request), (signal.Kind, signal.Code, signal.Tool));
        Assert.Equal((7, _anna, "a1"), (signal.Facts.Weekday, signal.Facts.SupplierId, signal.Facts.ActionHash));
        Assert.Equal(AgentLessonFix.AnotherSupplier, signal.Fix.Code);
    }

    [Fact]
    public void SignalsOf_CaseOpenedByTheJobOfASupplier_KeepsWhichJobItWas()
    {
        var job = Guid.NewGuid();
        var closed = Closed(AgentRunStatus.Done, AgentReasons.GoalReached) with { Requests = [new(_anna, Sunday, AgentRequestEnd.Declined, Request, "a1")] };
        closed.Run.StateJson = AgentJson.Serialize(new AgentRunState { ServiceRequestId = job });

        Assert.Equal(job, Assert.Single(AgentCaseReview.SignalsOf(closed)).Facts.ServiceRequestId);
    }

    [Fact]
    public void SignalsOf_PersonSaidNoWithWords_IsACorrection()
    {
        var wait = Refused("user-1");
        var closed = Closed(AgentRunStatus.Cancelled, AgentReasons.ConfirmRejected) with { Waits = [wait], Corrections = new Dictionary<Guid, string> { [wait.Id] = "  La domenica chiama Marco " } };

        var signal = Assert.Single(AgentCaseReview.SignalsOf(closed));

        Assert.True(signal.IsCorrection);
        Assert.Equal((AgentLessonFix.PersonSaid, "La domenica chiama Marco"), (signal.Fix.Code, signal.Fix.Correction));
        Assert.Equal(("lavoro", "h1"), (signal.Facts.StepKey, signal.Facts.ActionHash));
    }

    [Fact]
    public void SignalsOf_RefusalNobodyGave_IsNotOne() =>
        Assert.DoesNotContain(AgentCaseReview.SignalsOf(Closed(AgentRunStatus.Done, AgentReasons.GoalReached) with { Waits = [Refused(null)] }), signal => signal.Code == AgentReasons.ConfirmRejected);

    [Fact]
    public void SignalsOf_ErrorTheFlowGotOver_TeachesNothing()
    {
        var closed = Closed(AgentRunStatus.HandedOver, AgentReasons.DeadlinePassed) with
        {
            Steps = [Step(1, AgentStepOutcome.Failed, AgentReasons.ToolUnavailable), Step(2, AgentStepOutcome.Ok, AgentReasons.StepsDone)],
        };

        Assert.Equal(AgentReasons.DeadlinePassed, Assert.Single(AgentCaseReview.SignalsOf(closed)).Code);
    }

    [Fact]
    public void SignalsOf_ActionThatFailed_ExplainsTheEndByItself()
    {
        var closed = Closed(AgentRunStatus.HandedOver, AgentReasons.NoProgress) with { Steps = [Step(1, AgentStepOutcome.Failed, AgentReasons.ToolUnavailable)] };

        Assert.Equal(AgentReasons.ToolUnavailable, Assert.Single(AgentCaseReview.SignalsOf(closed)).Code);
    }

    [Theory]
    [InlineData(AgentReasons.ToolForbidden)]
    [InlineData(AgentReasons.ToolOutOfScope)]
    [InlineData(AgentReasons.ToolNotAllowed)]
    [InlineData(AgentReasons.ToolAmountOverLimit)]
    public void CanBeImproved_WhatOnlyAPersonMayWiden_IsNever(string code) => Assert.False(AgentErrorKinds.CanBeImproved(code));

    [Fact]
    public void Of_TheSameMistakeInTwoFlows_HasTwoSignaturesAndOneProblem()
    {
        var (one, other) = (Guid.NewGuid(), Guid.NewGuid());

        Assert.NotEqual(
            AgentLessonSignature.Of(one, AgentErrorKind.Tool, Request, AgentReasons.ToolError), AgentLessonSignature.Of(other, AgentErrorKind.Tool, Request, AgentReasons.ToolError));
        Assert.Equal(AgentLesson.SignatureLength, AgentLessonSignature.Of(one, AgentErrorKind.Tool, Request, AgentReasons.ToolError).Length);
    }

    [Fact]
    public void Find_FiveSundaysOutOfSix_NamesTheSupplierAndTheDay()
    {
        var marco = Guid.NewGuid();
        List<AgentCircumstance> hits = [.. Enumerable.Repeat(new AgentCircumstance(7, _anna), 5)];
        List<AgentCircumstance> all = [.. hits, new(7, _anna), .. Enumerable.Repeat(new AgentCircumstance(2, _anna), 8), .. Enumerable.Repeat(new AgentCircumstance(7, marco), 4)];

        Assert.Equal(new AgentLessonPattern(5, 6, 7, _anna), AgentLessonPattern.Find(hits, all));
    }

    [Fact]
    public void Find_SameMistakeEveryDay_DoesNotBlameTheDay()
    {
        List<AgentCircumstance> all = [.. Enumerable.Range(1, 6).Select(day => new AgentCircumstance(day, null))];

        Assert.Equal(new AgentLessonPattern(6, 6, null, null), AgentLessonPattern.Find(all, all));
    }

    private static AgentClosedCase Closed(AgentRunStatus status, string code)
    {
        var ended = new DateTime(2026, 12, 21, 9, 0, 0, DateTimeKind.Utc);
        var run = new AgentRun { Status = status, StatusCode = code, SubjectType = AgentSubjectTypes.Booking, SubjectId = Guid.NewGuid(), StartedAt = ended.AddDays(-1), EndedAt = ended };
        return new AgentClosedCase(run, new DateOnly(2026, 12, 21), [], [], new Dictionary<Guid, string>(), []);
    }

    private static AgentWait Refused(string? userId) => new()
    {
        StepKey = "lavoro",
        Kind = AgentWaitKind.Confirmation,
        Tool = Request,
        InputHash = "h1",
        Option = AgentAnswerOptions.Reject,
        ResolvedByUserId = userId,
        ResolutionCode = AgentReasons.ConfirmRejected,
    };

    private static AgentStep Step(int number, AgentStepOutcome outcome, string code) =>
        new() { Number = number, StepKey = "lavoro", Tool = Request, InputHash = $"s{number}", Outcome = outcome, ReasonCode = code };
}
