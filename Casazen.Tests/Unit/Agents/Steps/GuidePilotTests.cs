using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Infrastructure.Agents;
using Casazen.Infrastructure.Agents.Tools;
using Xunit;

namespace Casazen.Tests.Unit.Agents.Steps;

/// <summary>The guide of a house by questions: the AI writes what the person tells, and nothing else of the work needs it.</summary>
public class GuidePilotTests
{
    [Fact]
    public async Task WhatCasaZenKnows_IsWrittenAndTheRestIsAsked_WithoutTheAi()
    {
        var desk = Guide()
            .Answers(GuideStatusTool.Name, Status("checkInHours", known: "Check-in from 15:00 to 20:00."))
            .Answers(GuideSaveSectionTool.Name, new { next = "house" });

        var result = await desk.RunAsync();

        Assert.Equal("Gli ospiti entrano dalle 15:00 alle 20:00.", desk.Done[^1].Input.GetProperty("text").GetString());
        Assert.Equal((AgentStepProgress.Suspended, AgentPilotTexts.Get("GuideAskHouse", "it")), (result.Progress, result.Wait!.Question!.Detail));
        Assert.Empty(desk.Asked);
    }

    [Fact]
    public async Task ThePersonDoesNotKnow_TheSectionIsLeftOut()
    {
        var desk = Guide()
            .Answers(GuideStatusTool.Name, Status("localTips"))
            .Answers(GuideStatusTool.Name, new { propertyId = StepDesk.PropertyId, sections = Array.Empty<object>() }, GuideToolCodes.Complete);
        await desk.RunAsync();

        var result = await desk.PersonSaysAsync("Non lo so.");

        Assert.Equal(AgentStepProgress.Completed, result.Progress);
        Assert.Equal("localTips", Assert.Single(desk.Done[^1].Input.GetProperty("skip").EnumerateArray()).GetString());
        Assert.Empty(desk.Asked);
    }

    [Fact]
    public async Task TheSameWordsTwice_LeaveOutOneSectionEach()
    {
        var desk = Guide()
            .Answers(GuideStatusTool.Name, Status("parking"))
            .Answers(GuideStatusTool.Name, Status("house"))
            .Answers(GuideStatusTool.Name, Status("localTips"));
        await desk.RunAsync();

        var first = await desk.PersonSaysAsync("Non lo so.");
        var second = await desk.PersonSaysAsync("Non lo so.");

        Assert.Equal(AgentPilotTexts.Get("GuideAskHouse", "it"), first.Wait!.Question!.Detail);
        Assert.Equal(AgentPilotTexts.Get("GuideAskLocalTips", "it"), second.Wait!.Question!.Detail);
        Assert.Equal(["parking", "house"], desk.Done[^1].Input.GetProperty("skip").EnumerateArray().Select(section => section.GetString()));
        Assert.Empty(desk.Asked);
    }

    [Fact]
    public async Task OneAnswerOfThePerson_CostsOneCall()
    {
        var desk = Guide()
            .Answers(GuideStatusTool.Name, Status("arrival"))
            .Answers(GuideSaveSectionTool.Name, new { next = "departure" })
            .AiCalls(GuideSaveSectionTool.Name, new { propertyId = StepDesk.PropertyId, section = "arrival", text = "Terzo piano, citofono Rossi." });
        await desk.RunAsync();

        var result = await desk.PersonSaysAsync("terzo piano citofono rossi");

        Assert.Equal((AgentStepProgress.Suspended, AgentPilotTexts.Get("GuideAskDeparture", "it")), (result.Progress, result.Wait!.Question!.Detail));
        Assert.Single(desk.Asked);
    }

    private static StepDesk Guide()
    {
        var ready = StepDesk.Of("house-guide", "guida");
        return new StepDesk { Flow = ready.Flow, Step = ready.Step, Subject = new AgentSubject(AgentSubjectTypes.Property, StepDesk.PropertyId, StepDesk.PropertyId) };
    }

    private static object Status(string next, string? known = null) => new { propertyId = StepDesk.PropertyId, sections = new[] { new { key = next, filled = false, known } }, next };
}
