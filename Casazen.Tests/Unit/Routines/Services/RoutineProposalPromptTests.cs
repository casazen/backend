using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Routines.Models;
using Casazen.Core.Services;
using Casazen.Infrastructure.Routines.Services;
using Xunit;

namespace Casazen.Tests.Unit.Routines.Services;

public class RoutineProposalPromptTests
{
    private static readonly RoutineProposalAbilities Everything = new(
        Enum.GetValues<RoutineActionType>().ToHashSet(), MessageTemplateRenderer.Variables.ToHashSet(), Cases: true);

    private static string Proposal(string routine) =>
        "{\"outcome\":\"proposal\",\"routine\":{\"name\":\"Prova\",\"summary\":\"Prova TEST\"," + routine + "}}";

    [Fact]
    public void Parse_AProposal_KeepsEveryStepAndEveryLimit()
    {
        var read = RoutineProposalPrompt.Parse("```json\n" + Proposal(
            """
            "event":"BeforeCheckin","days":3,"hours":null,"property":"Casa TEST","channels":["Airbnb","Direct","Airbnb"],"minNights":7,"maxNights":null,"minGuests":3,"notCovered":"Non telefono all'ospite",
            "actions":[{"type":"MessageToGuest","language":"it","body":"Ciao {{guest_name}}"},{"type":"Wait","days":1},{"type":"CreateActivity","text":"Prepara la culla","dueInDays":0},{"type":"AddTag","tag":"Famiglia"},{"type":"NotifyTeam"}]
            """) + "\n```", Everything);

        Assert.Equal(RoutineProposalOutcome.Proposal, read.Outcome);
        var routine = read.Routine!;
        Assert.Equal((RoutineEventType.BeforeCheckin, 3, null, "Non telefono all'ospite"), (routine.Event, routine.Days, routine.Hours, routine.NotCovered));
        Assert.Equal(("Casa TEST", 7, null, 3), (routine.Conditions.PropertyName, routine.Conditions.MinNights, routine.Conditions.MaxNights, routine.Conditions.MinGuests));
        Assert.Equal([BookingSource.Airbnb, BookingSource.Direct], routine.Conditions.Channels!);
        Assert.Equal(
            [RoutineActionType.MessageToGuest, RoutineActionType.Wait, RoutineActionType.CreateActivity, RoutineActionType.AddTag, RoutineActionType.NotifyTeam],
            routine.Actions.Select(a => a.Type));
        Assert.Equal(new ProposedMessage("Ciao {{guest_name}}", "it"), routine.Actions[0].Message);
    }

    [Fact]
    public void Parse_NamesWrittenInAnotherCase_AreTheSameNames()
    {
        var read = RoutineProposalPrompt.Parse(Proposal(
            """
            "event":"bookingNew","channels":["airbnb"],"actions":[{"type":"notifyTeam"}]
            """), Everything);

        Assert.Equal(RoutineProposalOutcome.Proposal, read.Outcome);
        Assert.Equal((RoutineEventType.BookingNew, RoutineActionType.NotifyTeam), (read.Routine!.Event, read.Routine.Actions[0].Type));
        Assert.Equal([BookingSource.Airbnb], read.Routine.Conditions.Channels!);
    }

    [Theory]
    [InlineData("""
        "event":"AlloggiatiReceiptArrived","actions":[{"type":"NotifyTeam"}]
        """)]
    [InlineData("""
        "event":"WeeklyRecurrence","actions":[{"type":"NotifyTeam"}]
        """)]
    [InlineData("""
        "event":"BeforeCheckin","actions":[{"type":"NotifyTeam"}]
        """)]
    [InlineData("""
        "event":"BookingNew","actions":[]
        """)]
    [InlineData("""
        "event":"BookingNew","actions":[{"type":"NotifyTeam"},{"type":"PaySupplier"}]
        """)]
    [InlineData("""
        "event":"BookingNew","actions":[{"type":"NotifyTeam"},{"type":"Wait","days":1}]
        """)]
    [InlineData("""
        "event":"BookingNew","minNights":"sette","actions":[{"type":"NotifyTeam"}]
        """)]
    [InlineData("""
        "event":"BookingNew","minNights":7,"maxNights":3,"actions":[{"type":"NotifyTeam"}]
        """)]
    [InlineData("""
        "event":"BookingNew","channels":["Subito"],"actions":[{"type":"NotifyTeam"}]
        """)]
    [InlineData("""
        "event":"BookingNew","property":["Casa TEST"],"actions":[{"type":"NotifyTeam"}]
        """)]
    [InlineData("""
        "event":"BookingNew","actions":[{"type":"MessageToGuest","language":"it","body":"Il wifi è {{wifi_password}}"}]
        """)]
    [InlineData("""
        "event":"BookingNew","actions":[{"type":"MessageToGuest","body":"Ciao"}]
        """)]
    [InlineData("""
        "event":"StayChangeRequested","actions":[{"type":"ApplyStayChange"}]
        """)]
    [InlineData("""
        "event":"BookingModified","actions":[{"type":"ApplyStayChange","kinds":["Extend"]}]
        """)]
    public void Parse_AStepOrALimitCasaZenCannotRun_RefusesTheWholeProposal(string routine) =>
        Assert.Same(RoutineProposal.Unclear, RoutineProposalPrompt.Parse(Proposal(routine), Everything));

    [Fact]
    public void Parse_AnActionOrAVariableSwitchedOff_IsRefused_AndNotOffered()
    {
        var limited = new RoutineProposalAbilities(new HashSet<RoutineActionType> { RoutineActionType.MessageToGuest }, new HashSet<string> { "guest_name" });
        const string link = """
            "event":"BookingConfirmed","actions":[{"type":"MessageToGuest","language":"it","body":"{{guest_portal_link}}"}]
            """;
        const string tag = """
            "event":"BookingConfirmed","actions":[{"type":"AddTag","tag":"vip"}]
            """;

        Assert.Equal(RoutineProposalOutcome.Proposal, RoutineProposalPrompt.Parse(Proposal(link), Everything).Outcome);
        Assert.Same(RoutineProposal.Unclear, RoutineProposalPrompt.Parse(Proposal(link), limited));
        Assert.Same(RoutineProposal.Unclear, RoutineProposalPrompt.Parse(Proposal(tag), limited));

        var prompt = RoutineProposalPrompt.Build([new RoutineConversationTurn(true, "Prova")], limited).SystemPrompt!;
        Assert.DoesNotContain("guest_portal_link", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("AddTag", prompt, StringComparison.Ordinal);
        Assert.Contains("{{guest_name}}", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("AlloggiatiReceiptArrived", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public void Parse_AWholeCaseOfAStayChange_KeepsTheLimits_AndIsOfferedOnlyWhenItCanRun()
    {
        const string more = """
            "event":"StayChangeRequested","actions":[{"type":"ApplyStayChange","kinds":["Extend","Shorten"],"maxExtraNights":3,"maxPriceDrop":null}]
            """;
        var without = Everything with { Actions = Everything.Actions.Where(a => a != RoutineActionType.ApplyStayChange).ToHashSet() };

        var limits = RoutineProposalPrompt.Parse(Proposal(more), Everything).Routine!.Actions.Single().StayChange!;
        Assert.Equal([Casazen.Core.Routines.Services.StayChangeKind.Extend, Casazen.Core.Routines.Services.StayChangeKind.Shorten], limits.Kinds);
        Assert.Equal((3, 0), (limits.MaxExtraNights, limits.MaxPriceDrop));
        Assert.Same(RoutineProposal.Unclear, RoutineProposalPrompt.Parse(Proposal(more), without));

        string PromptOf(RoutineProposalAbilities abilities) => RoutineProposalPrompt.Build([new RoutineConversationTurn(true, "Prova")], abilities).SystemPrompt!;
        Assert.Contains("StayChangeRequested", PromptOf(Everything), StringComparison.Ordinal);
        Assert.DoesNotContain("StayChange", PromptOf(without), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("SupplierJobDeclined")]
    [InlineData("SupplierJobAgreed")]
    [InlineData("SupplierQuoteReceived")]
    [InlineData("CleaningOverdue")]
    [InlineData("ExtraRequested")]
    [InlineData("LateCheckoutConfirmed")]
    public void Parse_ACaseAroundAStay_IsReadAndOfferedOnlyWithTheFlag(string trigger)
    {
        var answer = Proposal($$"""
            "event":"{{trigger}}","actions":[{"type":"NotifyTeam"},{"type":"CreateActivity","text":"Trova un altro fornitore","dueInDays":0}]
            """);
        IReadOnlyList<RoutineConversationTurn> asked = [new(true, "Se un fornitore rifiuta, avvisami")];

        Assert.Equal(Enum.Parse<RoutineEventType>(trigger), RoutineProposalPrompt.Parse(answer, Everything).Routine!.Event);
        Assert.Same(RoutineProposal.Unclear, RoutineProposalPrompt.Parse(answer, Everything with { Cases = false }));
        Assert.Contains($"- {trigger}:", RoutineProposalPrompt.Build(asked, Everything).SystemPrompt, StringComparison.Ordinal);
        Assert.DoesNotContain(trigger, RoutineProposalPrompt.Build(asked, Everything with { Cases = false }).SystemPrompt, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"type":"MessageToGuest","language":"it","body":"La casa non è pronta"}""")]
    [InlineData("""{"type":"SendAccessCode"}""")]
    [InlineData("""{"type":"RequestReview"}""")]
    public void Parse_ALateCleaning_NeverWritesToTheGuestWhoHasLeft(string step) =>
        Assert.Same(RoutineProposal.Unclear, RoutineProposalPrompt.Parse(Proposal($"\"event\":\"CleaningOverdue\",\"actions\":[{step}]"), Everything));

    [Fact]
    public void Parse_QuestionsAndRefusals_KeepTheirWordsAndAtMostThreeOptions()
    {
        var question = RoutineProposalPrompt.Parse("""{"outcome":"question","message":"Quanti giorni prima?","options":["Uno","Uno","Due","Tre","Quattro",5]}""", Everything);
        var refusal = RoutineProposalPrompt.Parse("""{"outcome":"impossible","reason":"supplier_payment","message":"No","options":[]}""", Everything);
        var unknownReason = RoutineProposalPrompt.Parse("""{"outcome":"impossible","reason":"boh"}""", Everything);

        Assert.Equal((RoutineProposalOutcome.Question, "Quanti giorni prima?"), (question.Outcome, question.Message));
        Assert.Equal(["Uno", "Due", "Tre"], question.Options!);
        Assert.Equal(RoutineRefusalReason.SupplierPayment, refusal.Reason);
        Assert.Equal(RoutineRefusalReason.Other, unknownReason.Reason);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Non ho capito")]
    [InlineData("[1]")]
    [InlineData("""{"outcome":"question"}""")]
    [InlineData("""{"outcome":"proposal"}""")]
    public void Parse_AnUnusableAnswer_IsUnclear(string? answer) => Assert.Same(RoutineProposal.Unclear, RoutineProposalPrompt.Parse(answer, Everything));
}
