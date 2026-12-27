using System.Text.Json;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Improvement;
using Casazen.Core.Agents.Models;
using Casazen.Core.Entities.Enums;
using Casazen.Infrastructure.Agents.Events;
using Casazen.Infrastructure.Agents.Services.Routines;
using Xunit;

namespace Casazen.Tests.Unit.Agents;

public class AgentCaseMembersTests
{
    private static readonly Guid Job = Guid.Parse("0c1f6f3e-6a56-4d4a-9a53-5a1b7c3e9f01");
    private static readonly Guid Stay = Guid.Parse("7b0a2c9d-1e44-4f0b-8f6e-2d9c4a6b8e02");
    private static readonly Guid House = Guid.Parse("3e5d8a1b-9c27-4b6f-a1d4-6f8e0c2a4b03");

    [Fact]
    public void TheEndOfAJobForAStay_OpensTheCaseOfTheStay_AndKeepsWhichJobItWas()
    {
        var facts = AgentEventFacts.Of(DomainEventType.ServiceRequestCompleted, Job, AgentJson.Serialize(new { serviceRequestId = Job, bookingId = Stay, propertyId = House }));

        Assert.Equal(new AgentSubject(AgentSubjectTypes.Booking, Stay) { ServiceRequestId = Job }, facts.Subject());
    }

    [Fact]
    public void TheEndOfAJobForNoStay_OpensTheCaseOfTheJob()
    {
        var facts = AgentEventFacts.Of(DomainEventType.ServiceRequestCompleted, Job, AgentJson.Serialize(new { serviceRequestId = Job, propertyId = House }));

        Assert.Equal(new AgentSubject(AgentSubjectTypes.ServiceRequest, Job), facts.Subject());
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void AFlowThatStartsWithItsRoutine_IsToldTheSameCaseAsOneThatStartsByItself(bool stay, bool job)
    {
        var payload = new Dictionary<string, object?> { ["propertyId"] = House };
        if (stay)
            payload["bookingId"] = Stay;
        if (job)
            payload["serviceRequestId"] = Job;

        var alone = AgentEventFacts.Of(DomainEventType.ServiceRequestCompleted, Job, AgentJson.Serialize(payload)).Subject();

        Assert.NotNull(alone);
        Assert.Equal(alone, AgentRoutineGate.SubjectOf(payload));
        Assert.Equal(job ? Job : (Guid?)null, alone.Job());
    }

    [Fact]
    public void WhoLearnsAWayFromACase_ReadsTheJobWhereItsStepsDid()
    {
        var work = new AgentWorkCase(
            new AgentSubject(AgentSubjectTypes.Booking, Stay, House, Stay) { ServiceRequestId = Job }, DateTime.UnixEpoch, DateTime.UnixEpoch, string.Empty, string.Empty, new Dictionary<string, JsonElement>(), []);

        Assert.Equal(AgentJson.ToElement(AgentCaseMembers.Of(work.Subject)).GetRawText(), work.Given.GetProperty("case").GetRawText());
        Assert.Equal(Job, work.Given.GetProperty("case").GetProperty("serviceRequestId").GetGuid());
    }

    [Fact]
    public void ATrialOnAJob_LooksAtTheCaseItsEventOpens()
    {
        var alone = new AgentSubject(AgentSubjectTypes.ServiceRequest, Job, House);
        var stay = new AgentSubject(AgentSubjectTypes.Booking, Stay, House, Stay);

        Assert.Equal(stay with { ServiceRequestId = Job }, new AgentSubject(AgentSubjectTypes.ServiceRequest, Job, House, Stay).AsItsEventOpens());
        Assert.Same(alone, alone.AsItsEventOpens());
        Assert.Same(stay, stay.AsItsEventOpens());
    }

    [Fact]
    public void TheJobOfTheSupplier_IsToldInTheSameMember_WhicheverCaseTheRunIsAbout()
    {
        Assert.Equal(Job, JobOf(new AgentSubject(AgentSubjectTypes.Booking, Stay, House, Stay) { ServiceRequestId = Job }));
        Assert.Equal(Job, JobOf(new AgentSubject(AgentSubjectTypes.ServiceRequest, Job, House, Stay)));
        Assert.Null(JobOf(new AgentSubject(AgentSubjectTypes.Booking, Stay, House, Stay)));
    }

    [Fact]
    public void WhoLooksAtARunAgain_SeesTheCaseItsStepsWereTold()
    {
        var run = new AgentRun { SubjectType = AgentSubjectTypes.Booking, SubjectId = Stay, PropertyId = House, BookingId = Stay, StateJson = AgentJson.Serialize(new AgentRunState { ServiceRequestId = Job }) };
        var told = new AgentSubject(AgentSubjectTypes.Booking, Stay, House, Stay) { ServiceRequestId = Job };

        Assert.Equal(told, AgentRunState.CaseOf(run));
        Assert.Equal(told, AgentRunState.CaseOf(run, new AgentRunState { ServiceRequestId = Job }));
        Assert.Equal(told with { ServiceRequestId = null }, AgentRunState.CaseOf(new AgentRun { SubjectType = AgentSubjectTypes.Booking, SubjectId = Stay, PropertyId = House, BookingId = Stay }));
    }

    private static Guid? JobOf(AgentSubject subject) =>
        AgentJson.ToElement(AgentCaseMembers.Of(subject)).TryGetProperty("serviceRequestId", out var job) ? job.GetGuid() : null;
}
