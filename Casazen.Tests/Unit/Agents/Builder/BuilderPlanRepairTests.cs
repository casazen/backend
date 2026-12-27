using System.Text.Json;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Entities.Enums;
using Casazen.Infrastructure.Agents.Services.Builder;
using Casazen.Infrastructure.Routines.Services;
using Xunit;

namespace Casazen.Tests.Unit.Agents.Builder;

/// <summary>What is put right without asking the model again, and what is not.</summary>
public class BuilderPlanRepairTests
{
    private const string Availability = "calendar.availability";

    private static readonly BuilderAbilities Abilities = BuilderWholeCatalog.Abilities;

    private static PlanStep Repaired(PlanStep step) => Assert.Single(BuilderPlanRepair.Of(new PlanAnswer { Steps = [step] }, Abilities, null).Steps!);

    [Theory]
    [InlineData("calendar.Availability")]
    [InlineData("casazen.calendar.availability")]
    [InlineData(" calendar_availability ")]
    public void Function_WrittenInAnotherWay_IsTheOneOfCasaZen(string written) =>
        Assert.Equal([Availability], Repaired(new PlanStep { Key = "guarda", Kind = "agent", Tools = [written] }).Tools);

    [Fact]
    public void Function_ThatDoesNotExist_StaysAsItWasWritten() =>
        Assert.Equal(["calendar.delete_all"], Repaired(new PlanStep { Key = "guarda", Kind = "agent", Tools = ["calendar.delete_all"] }).Tools);

    [Fact]
    public void Step_WithOnlyAMessage_AsksThePerson() => Assert.Equal("confirm", Repaired(new PlanStep { Key = "chiedi", Message = "Mando il messaggio?" }).Kind);

    [Fact]
    public void Script_CallsWhatItsCodeCalls()
    {
        var step = Repaired(new PlanStep { Key = "conta", Title = "Conta gli arrivi", Code = "return casazen.bookings.arrivals({ days: 7 });", Tools = [Availability] });

        Assert.Equal(("script", "Conta gli arrivi"), (step.Kind, step.Explanation));
        Assert.Equal(["bookings.arrivals"], step.Tools);
    }

    [Theory]
    [InlineData("ordini.example.com", "webhook")]
    [InlineData("ross1000.lombardia:send", "browser")]
    [InlineData("altro.example.com", null)]
    public void Kind_LeftOut_IsTheOnlyOneItCanBe(string target, string? kind) => Assert.Equal(kind, Repaired(new PlanStep { Key = "manda", Target = target }).Kind);

    [Fact]
    public void Step_ThatWaitsForOneThatIsNotThere_WaitsForTheOneBefore()
    {
        PlanStep[] steps =
        [
            new() { Key = "guarda", Kind = "check", OnReject = new AgentFlowReject("scrivi", 1) },
            new() { Key = "offri", Kind = "script", Code = "return {};", After = ["avvio"] },
        ];

        var connected = BuilderPlanRepair.Of(new PlanAnswer { Steps = steps }, Abilities, null).Steps!;

        Assert.Null(connected[0].OnReject);
        Assert.Equal(["guarda"], connected[1].After);
    }

    [Fact]
    public void Work_SentBackToAStepThatComesAfter_IsThatStepRunWhenThisOneSaysNo()
    {
        PlanStep[] steps =
        [
            new() { Key = "controlla", Kind = "check", Checks = ["cleaning.photosPresent"], OnReject = new AgentFlowReject("chiedi", 1) },
            new() { Key = "chiedi", Kind = "script", Code = "return {};", After = ["controlla"] },
        ];

        var repaired = BuilderPlanRepair.Of(new PlanAnswer { Steps = steps }, Abilities, null).Steps!;

        Assert.Null(repaired[0].OnReject);
        Assert.Equal("step.controlla.rejected", repaired[1].When);
    }

    private static PlanAnswer RoutineWithoutABody(params string[] starts) => new()
    {
        Name = "Conferme",
        Words = "Ti avvisa quando la pulizia è confermata.",
        Checks = ["steps.completed"],
        Starts = [.. starts.Select(name => new AgentFlowTrigger { Kind = AgentTriggerKind.Event, Event = name })],
        Steps = [new PlanStep { Key = "notifica", Kind = "routine", Title = "Avviso" }],
    };

    [Theory]
    [InlineData("vorrei sapere appena qualcuno mi conferma la pulizia")]
    [InlineData("avvisami quando il fornitore accetta")]
    [InlineData("let me know as soon as the cleaner says yes")]
    public void Alert_WrittenWithoutItsBody_IsTheOneItsStartSays(string said)
    {
        var plan = BuilderPlanRepair.AsAlert(RoutineWithoutABody("supplierJobAgreed"), said)!;

        var routine = RoutineProposalPrompt.Read(Assert.Single(plan.Steps!).Routine!.Value, Abilities.Routine!)!;
        Assert.Equal((RoutineEventType.SupplierJobAgreed, "Conferme"), (routine.Event, routine.Name));
        Assert.Equal(RoutineActionType.NotifyTeam, Assert.Single(routine.Actions).Type);
        Assert.Null(plan.Starts);
    }

    [Theory]
    [InlineData("quando confermano la pulizia avvisa l'ospite che arriva e fammi sapere")]
    [InlineData("avvisami quando confermano una pulizia sopra i 100 euro")]
    [InlineData("quando confermano la pulizia metti un'etichetta")]
    public void Alert_ThatIsNotAllTheyAsked_IsNotWrittenForTheModel(string said) =>
        Assert.Null(BuilderPlanRepair.AsAlert(RoutineWithoutABody("supplierJobAgreed"), said));

    [Fact]
    public void Alert_WithTwoStarts_IsNotWrittenForTheModel() =>
        Assert.Null(BuilderPlanRepair.AsAlert(RoutineWithoutABody("supplierJobAgreed", "supplierJobDeclined"), "avvisami quando rispondono"));

    [Fact]
    public void Work_SentBackToAStepBefore_StaysAsItWasWritten()
    {
        PlanStep[] steps =
        [
            new() { Key = "scrivi", Kind = "script", Code = "return {};" },
            new() { Key = "controlla", Kind = "check", Checks = ["cleaning.photosPresent"], After = ["scrivi"], OnReject = new AgentFlowReject("scrivi", 2) },
        ];

        var repaired = BuilderPlanRepair.Of(new PlanAnswer { Steps = steps }, Abilities, null).Steps!;

        Assert.Equal(new AgentFlowReject("scrivi", 2), repaired[1].OnReject);
        Assert.Null(repaired[0].When);
    }

    [Fact]
    public void Work_SentOnToAStepWithItsOwnCase_IsNotPutRightByTheCode()
    {
        PlanStep[] steps =
        [
            new() { Key = "controlla", Kind = "check", Checks = ["cleaning.photosPresent"], OnReject = new AgentFlowReject("chiedi", 1) },
            new() { Key = "chiedi", Kind = "script", Code = "return {};", After = ["controlla"], When = "deadline.at_risk" },
        ];

        var repaired = BuilderPlanRepair.Of(new PlanAnswer { Steps = steps }, Abilities, null).Steps!;

        Assert.Equal(new AgentFlowReject("chiedi", 1), repaired[0].OnReject);
        Assert.Equal("deadline.at_risk", repaired[1].When);
    }

    [Theory]
    [InlineData("steps[1].why", "guarda,offri")]
    [InlineData("steps[0].why", "offri")]
    public void Join_CorrectionWithOnlyTheStepThatChanges_KeepsTheRightOneItWaitsFor(string wrong, string keys)
    {
        var first = new PlanAnswer { Steps = [new PlanStep { Key = "guarda", Kind = "check" }, new PlanStep { Key = "offri", Kind = "agent" }] };
        var corrected = new PlanAnswer { Steps = [new PlanStep { Key = "offri", Kind = "script", Code = "return {};", After = ["guarda"] }] };

        var joined = BuilderPlanRepair.Join(first, corrected, [new BuilderProblem(BuilderProblem.WhyMissing, wrong, "no")]);

        Assert.Equal(keys, string.Join(',', joined.Steps!.Select(step => step.Key)));
    }

    [Fact]
    public void Step_ThatReadsAnother_ComesAfterIt()
    {
        PlanStep[] steps =
        [
            new() { Key = "conta", Kind = "script", Code = "return {};" },
            new() { Key = "si", Kind = "confirm", When = "step.conta.ok" },
            new() { Key = "ordine", Kind = "webhook", After = ["si"], Input = ["conta"] },
        ];

        var ordered = BuilderPlanRepair.Of(new PlanAnswer { Steps = steps }, Abilities, null).Steps!;

        Assert.Equal(["conta"], ordered[1].After);
        Assert.Equal(["si"], ordered[2].After);
    }

    [Fact]
    public void Steps_LeftOutOfAChange_StayAsTheyAre()
    {
        var before = AgentFlowDefinition.Parse(JsonDocument.Parse(AgentFlowSamples.Cleaning).RootElement);

        var steps = BuilderPlanRepair.Of(new PlanAnswer { Relation = PlanAnswer.Changes, MaxAmount = 80 }, Abilities, before).Steps!;

        Assert.Equal(before.Steps.Select(step => (step.Key, (bool?)true)), steps.Select(step => (step.Key, step.Keep)));
    }

    [Fact]
    public void Spending_WithoutAYes_IsNotPutRightByTheCode()
    {
        var step = Repaired(new PlanStep { Key = "ordine", Kind = "webhook", Target = "ordini.example.com", Spends = true });

        Assert.Null(step.After);
        Assert.True(step.Spends);
    }

    [Fact]
    public void Join_KeepsWhatTheCorrectionLeavesOutAndDropsWhatWasWrong()
    {
        var first = new PlanAnswer
        {
            Relation = "change",
            Flow = "flow_9",
            Name = "Pulizie",
            MaxAmount = 900,
            Houses = ["house_1"],
            Steps = [new PlanStep { Key = "guarda", Kind = "agent", Message = "Guarda." }, new PlanStep { Key = "si", Kind = "confirm" }],
        };
        var corrected = new PlanAnswer { Relation = "none", Steps = [new PlanStep { Key = "guarda", Keep = true }, new PlanStep { Key = "si", Kind = "confirm", Message = "Va bene?" }] };

        var joined = BuilderPlanRepair.Join(first, corrected, [new BuilderProblem("flow.unknown", "flow", "no"), new BuilderProblem("amount.not_said", "maxAmount", "no"), new BuilderProblem("houses.unknown", "houses", "no")]);

        Assert.Equal(("none", null, "Pulizie", null), (joined.Relation, joined.Flow, joined.Name, joined.MaxAmount));
        Assert.Equal(["house_1"], joined.Houses);
        Assert.Equal(["Guarda.", "Va bene?"], joined.Steps!.Select(step => step.Message));
    }

    [Theory]
    [InlineData("return casazen.bookings.arrivals({ days: 7 });", "bookings.arrivals", true)]
    [InlineData("return casazen.bookings.arrivals({ giorni: 7 });", "bookings.arrivals", false)]
    [InlineData("return casazen.bookings.get({});", "bookings.get", false)]
    [InlineData("return casazen.bookings.get({ bookingId });", "bookings.get", true)]
    [InlineData("return casazen.bookings.get({ bookingId: trova({ a: 1, b: [2, 3] }), });", "bookings.get", true)]
    [InlineData("const input = {}; return casazen.bookings.get(input);", "bookings.get", false)]
    [InlineData("return casazen.activities.list();", "activities.list", true)]
    public void Script_ThatPassesWhatTheFunctionTakes_NeedsNoCorrection(string code, string function, bool isRight) =>
        Assert.Equal(isRight, BuilderScriptCalls.PassesWhatIsTaken(code, Abilities.Find(function)!));
}
