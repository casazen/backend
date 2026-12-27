using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Routines.Models;
using Casazen.Infrastructure.Agents.Services.Builder;
using Xunit;

namespace Casazen.Tests.Unit.Agents.Builder;

public class BuilderArchitectTests
{
    private const string Kept = "tieni";

    private static readonly BuilderAbilities Skilled = BuilderWholeCatalog.Skilled;
    private static readonly BuilderContext Context = BuilderWholeCatalog.Context(AgentRequestState.StartingFrom("Una prova"), Skilled);

    public static TheoryData<string> KnownFlows => [.. Skilled.Ready.Select(flow => flow.Key)];

    private static AgentFlowTrigger On(string name, int? hours = null) => new() { Kind = AgentTriggerKind.Event, Event = name, OffsetHours = hours };

    private static AgentFlowTrigger At(params int[] days) => new() { Kind = AgentTriggerKind.Schedule, Time = "09:00", Days = days };

    private static AgentFlowStep Agent(string key, string[] tools, string[]? after = null, string? when = null, string[]? skills = null, string[]? input = null) =>
        new() { Key = key, Kind = AgentStepKind.Agent, Tools = tools, After = after ?? [], When = when, Skills = skills ?? [], Input = input ?? [], Message = "Fai il lavoro.", AgentName = "Aiuto" };

    private static AgentFlowStep Check(string key, string check, string[]? after = null, AgentFlowReject? back = null, string? when = null) =>
        new() { Key = key, Kind = AgentStepKind.Check, Input = [check], After = after ?? [], OnReject = back, When = when };

    private static AgentFlowStep Script(string key, string[] tools, string[]? after = null) => new() { Key = key, Kind = AgentStepKind.Script, Script = key, Tools = tools, After = after ?? [] };

    private static AgentFlowStep Payment(string[]? after = null, string? when = null) => new() { Key = "paga", Kind = AgentStepKind.Builtin, Target = AgentBuiltinKeys.SupplierPayment, After = after ?? [], When = when };

    private static AgentFlowDefinition Flow(AgentFlowTrigger start, params AgentFlowStep[] steps) => new()
    {
        Goal = new AgentFlowGoal { Text = "Una prova", Checks = [AgentFlowPlanner.StepsCompletedCheck] },
        Triggers = [start],
        Steps = steps,
        Loop = steps.Any(step => step.Kind == AgentStepKind.Agent) ? new AgentFlowLoop { Kind = "delegated", MaxAiDecisions = 12, MaxRevisions = 3, OnTransientError = "retryOnce", OnFailure = "handOver" } : null,
        Limits = new AgentFlowLimits { MaxAmount = 80 },
        Ask = [AgentReasons.ToolAmountOverLimit],
    };

    private static BuilderReview Review(AgentFlowDefinition definition, AgentFlowDefinition? before = null, params AgentRoutineDraft[] routines) => BuilderArchitect.Review(
        new AgentRequestProposal("Prova", definition) { Routines = routines, Why = definition.Steps.Where(step => step.Kind == AgentStepKind.Agent).ToDictionary(step => step.Key, _ => "Un motivo.") }, before, [], Context);

    private static void IsLeftAlone(BuilderReview review, AgentFlowDefinition definition)
    {
        Assert.Empty(review.Changed);
        Assert.Empty(review.Doubts);
        Assert.Equal(definition.ToJson(), review.Proposal.Definition.ToJson());
    }

    private static string Doubt(BuilderReview review) => Assert.Single(review.Doubts).Code;

    [Theory]
    [MemberData(nameof(KnownFlows))]
    public void KnownFlow_WrittenAgainByTheModel_IsLeftAlone(string key)
    {
        var flow = Skilled.Ready.Single(ready => ready.Key == key);

        IsLeftAlone(Review(flow.Definition, null, [.. flow.Routines]), flow.Definition);
    }

    [Fact]
    public void Agent_ThatOnlyReadsWhatTheNextCheckVerifies_IsTakenAway()
    {
        var review = Review(Flow(On("checkoutOccurred"), Agent("guarda", ["cleaning.status"]), Check("pulita", "cleaning.completed", ["guarda"]), Script("scrivi", ["activities.list"], ["pulita"])));

        Assert.Equal([BuilderArchitect.CheckTwice], review.Changed);
        Assert.Equal(["pulita", "scrivi"], review.Proposal.Definition.Steps.Select(step => step.Key));
        Assert.Empty(review.Proposal.Definition.Find("pulita")!.After);
        Assert.Empty(review.Proposal.Why);
        Assert.Equal((0L, "none"), (review.Cost.PerCase, review.Cost.Basis));
        Assert.Empty(AgentFlowDefinitionValidator.Validate(review.Proposal.Definition, Skilled.Vocabulary));
    }

    [Fact]
    public void Agent_WhoseWordsAreUsedOrThatGetsTheWorkBack_IsNotTakenAway()
    {
        var read = Flow(On("checkoutOccurred"), Agent("guarda", ["cleaning.status"]), Check("pulita", "cleaning.completed", ["guarda"]), Script("scrivi", ["activities.list"], ["pulita"]) with { Input = ["guarda"] });
        var revised = Flow(On("checkoutOccurred"), Agent("guarda", ["cleaning.status"]), Check("pulita", "cleaning.completed", ["guarda"], new AgentFlowReject("guarda", 2)));
        var explains = Flow(At(), Agent("guarda", ["compliance.expected"]), Check("prova", "compliance.proven", ["guarda"]));

        Assert.All([read, revised, explains], flow =>
        {
            var review = Review(flow);
            Assert.Empty(review.Changed);
            Assert.Equal(BuilderArchitect.CheckByAi, Doubt(review));
        });
    }

    [Fact]
    public void Function_TheNextStepDoesInAnyCase_IsTakenFromTheAgent()
    {
        var steps = new[] { Agent("leggi", ["guests.read_message", "supplier.payment.prepare"]), Check("lavoro", "supplier.work_checked", ["leggi"]), Payment(["lavoro"]) };

        var review = Review(Flow(On("activityCompleted"), steps));
        var conditional = Review(Flow(On("activityCompleted"), steps[0], steps[1], Payment(["lavoro"], "step.lavoro.ok")));

        Assert.Equal([BuilderArchitect.FunctionTwice], review.Changed);
        Assert.Equal(["guests.read_message"], review.Proposal.Definition.Find("leggi")!.Tools);
        Assert.Empty(conditional.Changed);
    }

    [Fact]
    public void Skill_OfAnotherJob_IsTakenFromTheAgent()
    {
        var definition = Flow(On("guestMessageReceived"), Agent("rispondi", ["guests.read_message", "guests.reply"], skills: ["guests.converse", "prices.assist"]));

        var review = Review(definition);

        Assert.Equal([BuilderArchitect.SkillNotUsed], review.Changed);
        Assert.Equal(["guests.converse"], review.Proposal.Definition.Steps[0].Skills);
        Assert.Empty(review.Doubts);
        Assert.True(review.Cost.PerCase < BuilderCosts.Of(definition, Context, null).PerCase);
    }

    [Fact]
    public void Lightening_LeavesLimitsConfirmationsAndStartsAsTheyWere()
    {
        var definition = Flow(On("checkoutOccurred"), Agent("guarda", ["cleaning.status"]), Check("pulita", "cleaning.completed", ["guarda"]), new AgentFlowStep { Key = "si", Kind = AgentStepKind.Confirm, After = ["pulita"], Message = "Va bene?" });

        var lighter = Review(definition).Proposal.Definition;

        Assert.Equal((definition.Limits, definition.Goal, definition.Ask, definition.Triggers), (lighter.Limits, lighter.Goal, lighter.Ask, lighter.Triggers));
        Assert.Equal(AgentStepKind.Confirm, lighter.Find("si")!.Kind);
    }

    [Fact]
    public void Agent_WithNothingToUnderstand_IsAskedAbout()
    {
        Assert.Equal(BuilderArchitect.AgentNotNeeded, Doubt(Review(Flow(At(1), Agent("conta", ["bookings.arrivals"])))));
        Assert.Equal(BuilderArchitect.AgentNotNeeded, Doubt(Review(Flow(At(1), Agent("sollecita", ["supplier.requests", "supplier.remind"])))));
        Assert.Equal(BuilderArchitect.ActionByAi, Doubt(Review(Flow(At(5), Agent("prepara", ["supplier.requests", "supplier.payment.prepare"])))));
        Assert.Equal(BuilderArchitect.CheckByAi, Doubt(Review(Flow(On("checkoutOccurred"), Agent("guarda", ["cleaning.status", "cleaning.proof"])))));
    }

    [Fact]
    public void Agent_AfterOneWithTheSameFunctions_IsAskedAbout()
    {
        string[] work = ["cleaning.status", "cleaning.find_window", "supplier.request"];

        Assert.Equal(BuilderArchitect.AgentTwice, Doubt(Review(Flow(On("checkoutOccurred"), Agent("cerca", work), Agent("chiedi", ["cleaning.find_window", "supplier.request"], ["cerca"])))));
    }

    public static TheoryData<string, AgentFlowDefinition> RightAgents => new()
    {
        { "reads what a guest wrote", Flow(On("guestMessageReceived"), Agent("leggi", ["guests.read_message"]), Agent("offri", ["stays.check_change", "stays.offer_change"], ["leggi"], "not:step.leggi.rejected")) },
        { "chooses by what it finds", Flow(On("checkoutOccurred"), Agent("trova", ["cleaning.status", "cleaning.find_window", "supplier.request", "supplier.replace"])) },
        { "explains a refusal", Flow(At(), Check("prova", "compliance.proven"), Agent("spiega", ["compliance.expected"], ["prova"], "step.prova.rejected")) },
        { "reads what another service wrote", Flow(new AgentFlowTrigger { Kind = AgentTriggerKind.Webhook, Fields = ["note"] }, Agent("leggi", ["bookings.get"], input: ["@webhook"])) },
        { "works with a person", Flow(new AgentFlowTrigger { Kind = AgentTriggerKind.Request }, Agent("aiuta", ["bookings.quote"])) },
        { "reads a document", Flow(At(1), Agent("leggi", ["properties.read_document"])) },
    };

    [Theory]
    [MemberData(nameof(RightAgents))]
    public void Agent_ThatIsNeeded_IsLeftAlone(string why, AgentFlowDefinition definition)
    {
        Assert.NotEmpty(why);
        IsLeftAlone(Review(definition), definition);
    }

    [Fact]
    public void Step_ThePersonAlreadyHas_IsNotJudged()
    {
        var before = Flow(At(1), Agent(Kept, ["bookings.arrivals"], skills: ["prices.assist"]));

        IsLeftAlone(Review(before, before), before);
        Assert.Empty(Review(before with { Steps = [.. before.Steps, Agent("altro", ["bookings.arrivals"], when: "step.tieni.failed", after: [Kept])] }, before).Doubts);
    }

    [Fact]
    public void Payment_BeforeTheWorkIsChecked_WaitsForTheCheck()
    {
        var review = Review(Flow(On("checkoutOccurred"), Payment()));

        Assert.Equal([BuilderTrade.PaidBeforeCheck], review.Changed);
        Assert.Empty(review.Doubts);
        var steps = review.Proposal.Definition.Steps;
        Assert.Equal((AgentStepKind.Check, "supplier.work_checked"), (steps[0].Kind, Assert.Single(steps[0].Input)));
        Assert.Equal(($"step.{steps[0].Key}.ok", steps[0].Key), (steps[1].When, Assert.Single(steps[1].After)));
        Assert.Empty(AgentFlowDefinitionValidator.Validate(review.Proposal.Definition, Skilled.Vocabulary));
    }

    [Fact]
    public void Payment_WithACondition_KeepsItOnTheCheck()
    {
        var review = Review(Flow(On("checkoutOccurred"), Check("uscito", "booking.checked_out"), Payment(["uscito"], "step.uscito.ok")));

        Assert.Equal(("step.uscito.ok", "uscito"), (review.Proposal.Definition.Steps[1].When, Assert.Single(review.Proposal.Definition.Steps[1].After)));
    }

    [Fact]
    public void Payment_AmongOtherWork_IsAskedAbout() =>
        Assert.Contains(BuilderTrade.PaidBeforeCheck, Review(Flow(On("checkoutOccurred"), Script("lavoro", ["bookings.get", "supplier.payment.prepare"]))).Doubts.Select(doubt => doubt.Code));

    public static TheoryData<AgentFlowDefinition> RightPayments =>
    [
        Flow(On("activityCompleted"), Payment()),
        Flow(On("checkoutOccurred"), Check("pulita", "cleaning.completed"), Payment(["pulita"], "step.pulita.ok")),
        Flow(At(5), Script("prepara", ["supplier.requests", "supplier.payment.prepare"])),
    ];

    [Theory]
    [MemberData(nameof(RightPayments))]
    public void Payment_OfCheckedWork_IsLeftAlone(AgentFlowDefinition definition) => IsLeftAlone(Review(definition), definition);

    [Fact]
    public void Notice_BeforeTheHouseIsClean_WaitsForTheCheck()
    {
        var review = Review(Flow(On("checkoutOccurred"), Script("avvisa", ["guests.send_house_notice"])));

        Assert.Equal([BuilderTrade.ReadyBeforeClean], review.Changed);
        Assert.Equal("cleaning.completed", Assert.Single(review.Proposal.Definition.Steps[0].Input));
        var late = Flow(On("cleaningOverdue"), Script("avvisa", ["guests.send_house_notice"]));
        IsLeftAlone(Review(late), late);
    }

    [Fact]
    public void Price_AcceptedRightAfterTheRequest_IsNotThereYet()
    {
        var tooSoon = Flow(On("checkoutOccurred"), Script("chiedi", ["supplier.request"]), Script("accetta", ["supplier.accept_offer"]));
        Assert.Contains(BuilderTrade.PriceNotThere, Review(tooSoon).Doubts.Select(doubt => doubt.Code));
        var whenItArrives = Flow(On("supplierQuoteReceived"), Script("accetta", ["supplier.accept_offer"]));
        Assert.DoesNotContain(BuilderTrade.PriceNotThere, Review(whenItArrives).Doubts.Select(doubt => doubt.Code));
    }

    [Fact]
    public void Cleaning_FromTheArrival_IsTheOneOfTheWrongStay()
    {
        Assert.Equal(BuilderTrade.WrongStay, Doubt(Review(Flow(On("beforeCheckin", 24), Script("chiedi", ["supplier.request"])))));
        Assert.Equal(BuilderTrade.WrongStay, Doubt(Review(Flow(On("beforeCheckin", 24), Check("pulita", "cleaning.completed")))));
        var looksForIt = Flow(On("beforeCheckin", 24), Script("chiedi", ["bookings.search", "cleaning.status"]));
        IsLeftAlone(Review(looksForIt), looksForIt);
    }

    [Theory]
    [InlineData("afterCheckout", 6, true)]
    [InlineData("afterCheckout", 1, false)]
    [InlineData("beforeCheckout", 24, false)]
    [InlineData("checkoutOccurred", null, false)]
    public void Cleaning_AskedAfterTheNextArrival_IsTooLate(string start, int? hours, bool isLate)
    {
        var review = Review(Flow(On(start, hours), Script("chiedi", ["supplier.request"])));

        Assert.Equal(isLate ? [BuilderTrade.StartTooLate] : [], review.Doubts.Select(doubt => doubt.Code));
    }

    [Theory]
    [InlineData("activityCompleted", true)]
    [InlineData("cleaningOverdue", false)]
    public void Photos_AskedOnceTheJobIsClosed_AreTooLate(string start, bool isLate)
    {
        var review = Review(Flow(On(start), Script("chiedi", ["cleaning.proof", "cleaning.ask_proof"])));

        Assert.Equal(isLate ? [BuilderTrade.StartTooLate] : [], review.Doubts.Select(doubt => doubt.Code));
    }

    [Theory]
    [InlineData("beforeCheckout", 48, true)]
    [InlineData("checkinOccurred", null, true)]
    [InlineData("beforeCheckin", 48, false)]
    [InlineData("guestMessageReceived", null, false)]
    public void OtherDates_OnceTheStayHasBegun_AreTooLate(string start, int? hours, bool isLate)
    {
        var review = Review(Flow(On(start, hours), Script("offri", ["stays.offer_change"])));

        Assert.Equal(isLate ? [BuilderTrade.StartTooLate] : [], review.Doubts.Select(doubt => doubt.Code));
    }

    [Theory]
    [InlineData("beforeCheckin", 2, "checkIn", 120, true)]
    [InlineData("beforeCheckin", 24, "checkIn", 120, false)]
    [InlineData("checkoutOccurred", null, "checkOut", 30, true)]
    [InlineData("checkoutOccurred", null, "nextArrival", 60, false)]
    public void Deadline_AlreadyOverAtTheStart_IsTooLate(string start, int? hours, string anchor, int minutes, bool isLate)
    {
        var flow = Flow(On(start, hours), Script("conta", ["bookings.get"]));

        var review = Review(flow with { Goal = flow.Goal! with { Deadline = new AgentFlowDeadline(anchor, minutes) } });

        Assert.Equal(isLate ? [BuilderTrade.StartTooLate] : [], review.Doubts.Select(doubt => doubt.Code));
    }

    [Fact]
    public void Receipt_BeforeTheArrival_IsNotThereYet()
    {
        Assert.Equal(BuilderTrade.ReportBeforeArrival, Doubt(Review(Flow(On("beforeCheckin", 24), Check("prova", "compliance.proven")))));
        Assert.Empty(Review(Flow(On("afterCheckin", 24), Check("prova", "compliance.proven"))).Doubts);
    }

    [Fact]
    public void Start_ThatIsWrongOnlySometimes_IsLeftAlone()
    {
        var flow = Flow(On("beforeCheckin", 24), Script("chiedi", ["supplier.request"]));

        Assert.Empty(Review(flow with { Triggers = [.. flow.Triggers, On("checkoutOccurred")] }).Doubts);
    }

    private static BuilderReview Routine(RoutineEventType start, int? days, params ProposedAction[] actions)
    {
        var definition = new AgentFlowDefinition { Goal = new AgentFlowGoal { Text = "Una prova" }, Steps = [new AgentFlowStep { Key = "r", Kind = AgentStepKind.Routine, Routine = Guid.Empty.ToString("D") }] };
        return Review(definition, null, new AgentRoutineDraft("r", new ProposedRoutine("Prova", "Prova", start, days, null, new ProposedConditions(), actions)));
    }

    private static ProposedAction Says(string body) => new(RoutineActionType.MessageToGuest, Message: new ProposedMessage(body, "it"));

    [Fact]
    public void Routine_ThatLetsGuestsInWhenTheyAreThere_IsAskedAbout()
    {
        var code = Says("Il codice è {{access_code}}");

        Assert.Equal(BuilderTrade.MessageAfterArrival, Doubt(Routine(RoutineEventType.CheckinOccurred, null, code)));
        Assert.Equal(BuilderTrade.MessageAfterArrival, Doubt(Routine(RoutineEventType.BeforeCheckin, 1, new ProposedAction(RoutineActionType.Wait, Days: 2), code)));
        Assert.Equal(BuilderTrade.MessageAfterArrival, Doubt(Routine(RoutineEventType.AfterCheckin, 1, new ProposedAction(RoutineActionType.SendAccessCode))));
        Assert.Equal("steps[0].routine", Assert.Single(Routine(RoutineEventType.CheckinOccurred, null, code).Doubts).Path);
        Assert.Empty(Routine(RoutineEventType.BeforeCheckin, 1, code).Doubts);
        Assert.Empty(Routine(RoutineEventType.AfterCheckin, 1, Says("Tutto bene in {{property_name}}?")).Doubts);
        Assert.Empty(Routine(RoutineEventType.IdVerificationCompleted, null, new ProposedAction(RoutineActionType.SendAccessCode)).Doubts);
    }

    [Fact]
    public void Routine_ThatAsksForAReviewOrACleaningAtTheWrongTime_IsAskedAbout()
    {
        var review = new ProposedAction(RoutineActionType.RequestReview);
        var cleaning = new ProposedAction(RoutineActionType.CreateCleaningRequest);

        Assert.Equal(BuilderTrade.ReviewBeforeDeparture, Doubt(Routine(RoutineEventType.BeforeCheckout, 1, review)));
        Assert.Empty(Routine(RoutineEventType.CheckoutOccurred, null, review).Doubts);
        Assert.Equal(BuilderTrade.StartTooLate, Doubt(Routine(RoutineEventType.AfterCheckout, 1, cleaning)));
        Assert.Empty(Routine(RoutineEventType.BeforeCheckout, 1, cleaning).Doubts);
    }

    [Theory]
    [InlineData("supplier.payment.prepare", "supplier.work_checked")]
    [InlineData("guests.send_house_notice", "cleaning.completed")]
    [InlineData("cleaning.status", "60 minutes")]
    [InlineData("stays.offer_change", "before the arrival")]
    [InlineData("compliance.reconcile", "24 hours")]
    [InlineData("istat.month.routes", null)]
    [InlineData("bookings.get", null)]
    public void Line_IsOneAndShort(string function, string? says)
    {
        var line = BuilderTrade.LineFor([function]);

        Assert.Equal(says is null, line is null);
        if (says is not null)
        {
            Assert.Contains(says, line);
            Assert.True(line!.Length <= 220, line);
        }
    }

    [Fact]
    public void Lines_NameOnlyWhatIsThere() => Assert.All(
        [BuilderTrade.WorkChecked, BuilderTrade.CleaningCompleted], check => Assert.Contains(check, Skilled.Vocabulary.Checks));

    [Fact]
    public void Terms_AreTheOnesOfTheRestOfCasaZen() => Assert.Equal((2, 19), (BuilderTrade.LatestCleaningHours, BuilderTrade.ShortestStayHours));

    [Fact]
    public void Cost_GrowsWithFunctionsAndCases()
    {
        var one = Flow(At(1), Agent("a", ["bookings.get"]));
        var more = Flow(At(), Agent("a", ["bookings.get", "properties.get", "bookings.search"]));

        var (small, large) = (BuilderCosts.Of(one, Context, null), BuilderCosts.Of(more, Context, null));

        Assert.Equal((4, 30, "estimated"), (small.CasesPerMonth, large.CasesPerMonth, small.Basis));
        Assert.True(small.PerCase > 0 && small.PerCase < large.PerCase);
        Assert.Equal(0, BuilderCosts.Of(Flow(At(1), Script("s", ["bookings.get"])), Context, null).PerMonth);
        Assert.Equal(8, BuilderCosts.Of(Flow(On("checkoutOccurred"), Agent("a", ["bookings.get"])), Context, [Guid.NewGuid(), Guid.NewGuid()]).CasesPerMonth);
        Assert.Equal(500, BuilderCosts.Of(one with { Limits = new AgentFlowLimits { MaxTokens = 500 } }, Context, null).PerCase);
    }

    [Fact]
    public void Cost_OfTheSameWorkAlreadyDone_IsTheRealOne()
    {
        var definition = Flow(On("checkoutOccurred"), Agent("a", ["bookings.get"]));
        var flow = new AgentFlow { Id = Guid.NewGuid(), Name = "Altro" };
        var there = new AgentFlowView(flow, new AgentFlowVersion(), definition, true, new AgentFlowStats(9, 11, 0, 0) { TokensPerCase = 1_234 }, new Dictionary<string, string?>());

        var cost = BuilderCosts.Of(definition, Context with { Flows = [there] }, null);

        Assert.Equal((1_234L, 11, "measured"), (cost.PerCase, cost.CasesPerMonth, cost.Basis));
    }
}
