using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Agents.Options;
using Casazen.Core.Options;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Infrastructure.Agents.Services.Builder;
using Casazen.Infrastructure.Agents.Services.Evaluations;
using Casazen.Infrastructure.Agents.Services.Scripts;
using Casazen.Infrastructure.Agents.Tools;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;
using Xunit.Abstractions;
using static Casazen.Tests.Integration.Agents.Builder.Simulated;

namespace Casazen.Tests.Unit.Agents.Builder;

/// <summary>What the commonest requests cost with every function of CasaZen switched on: how many times the model is asked, and how much it is given to read.</summary>
public class BuilderBudgetTests(ITestOutputHelper output)
{
    private const string OneMoreNightText = "Se dopo la partenza la casa resta libera, offri all'ospite una notte in più a 70 euro";
    private const string OfferNight = """
        const { booking } = casazen.bookings.get({ bookingId: input.case.bookingId });
        const dopo = new Date(new Date(booking.checkOut).getTime() + 86400000).toISOString().slice(0, 10);
        const { properties } = casazen.calendar.availability({ from: booking.checkOut, to: dopo, propertyIds: [booking.propertyId] });
        if (properties[0].free.length === 0) return { nothingToDo: true };
        return casazen.stays.offerChange({ bookingId: input.case.bookingId, addNights: 1 });
        """;

    private static readonly IOptions<AgentBuilderOptions> Settings = Options.Create(new AgentBuilderOptions());

    private sealed record Played(ScriptedAgentModel Model, AgentFlowComposition? Result);

    [Theory]
    [InlineData("raccontata-05", "bookings")]
    [InlineData("raccontata-06", "house_new")]
    [InlineData("raccontata-08", "house_prices")]
    [InlineData("raccontata-04", "owner_month")]
    [InlineData("mai-vista-07", "suppliers")]
    public async Task Page_IsOneSmallCall(string id, string page)
    {
        var played = await PlayAsync(AgentRequestExamples.Find(id).Text, Understood("page", "Vedere una pagina", page: Page(page)));

        await CostsAsync(played, calls: 1, most: BuilderBill.MostToUnderstand + 300);
    }

    [Theory]
    [InlineData("Dopo ogni partenza trova qualcuno che pulisca", "cleanings-between-stays")]
    [InlineData("Ogni sera scarica le ricevute di ISTAT e Alloggiati Web, caricale sulla prenotazione corretta e verifica che gli invii siano a posto", "receipts-and-submissions")]
    [InlineData("Se un ospite chiede di restare una notte in più controlla e fagli la proposta", "one-more-night")]
    [InlineData("Paga il fornitore quando conferma che ha finito, ma prima controlla", PaySupplierAfterCheckFlow.Key)]
    public async Task ReadyFlow_AsItIs_IsWrittenByTheCode(string text, string ready)
    {
        var played = await PlayAsync(text, Understood("automation", text, ready: ready, exact: true));

        await CostsAsync(played, calls: 1, BuilderBill.MostForAReadyFlow);
        var known = BuilderWholeCatalog.Abilities.Ready.Single(flow => flow.Key == ready);
        Assert.Equal(AgentFlowCompositionOutcome.Written, played.Result!.Outcome);
        Assert.Equal(known.Name, played.Result.Proposal!.Name);
        Assert.Equal(known.Definition.Steps.Select(step => (step.Key, step.Kind)), played.Result.Proposal.Definition.Steps.Select(step => (step.Key, step.Kind)));
        Assert.Equal(known.Scripts.Select(script => script.Code), played.Result.Proposal.Scripts.Select(script => script.Code));
        Assert.All(played.Result.Proposal.Definition.Steps.Where(step => step.Kind == AgentStepKind.Agent), step => Assert.False(string.IsNullOrWhiteSpace(played.Result.Proposal.Why.GetValueOrDefault(step.Key))));
    }

    [Fact]
    public async Task ReadyFlow_WithADifference_IsWrittenOverIt()
    {
        const string Text = "Dopo ogni partenza trova qualcuno che pulisca e chiedimi se le foto vanno bene";
        var known = BuilderWholeCatalog.Abilities.Ready.Single(flow => flow.Key == "cleanings-between-stays");

        var played = await PlayAsync(
            Text, Understood("automation", Text, ready: known.Key, exact: false),
            Flow("Pulizie e foto", "Trova chi pulisce e ti chiede se le foto vanno bene.", [.. known.Definition.Steps.Select(step => Keep(step.Key)), Confirm("foto", "Le foto vanno bene?", [known.Definition.Steps[^1].Key])], ready: known.Key));

        await CostsAsync(played, calls: 2, BuilderBill.MostForAProposal);
        Assert.Equal([.. known.Definition.Steps.Select(step => step.Key), "foto"], played.Result!.Proposal!.Definition.Steps.Select(step => step.Key));
    }

    [Theory]
    [InlineData("Se un fornitore non risponde sollecitalo ogni sera", "silent-suppliers")]
    [InlineData("Il giorno prima dell'arrivo manda all'ospite l'indirizzo e come entrare", "arrival-directions")]
    [InlineData("Ogni venerdì prepara i pagamenti dei fornitori per i lavori conclusi", "weekly-supplier-payments")]
    public async Task Recipe_AsItIs_IsWrittenByTheCode(string text, string recipe)
    {
        var played = await PlayAsync(BuilderWholeCatalog.Skilled, text, Understood("automation", text, ready: recipe, exact: true));

        await CostsAsync(played, calls: 1, BuilderBill.MostToUnderstand + 300);
        Assert.Equal(AgentFlowCompositionOutcome.Written, played.Result!.Outcome);
        Assert.Equal(BuilderWholeCatalog.Skilled.Ready.Single(flow => flow.Key == recipe).Name, played.Result.Proposal!.Name);
    }

    /// <summary>The price of a night is not for the flow to say: what is left is one script, with nothing for an agent to judge.</summary>
    [Fact]
    public async Task Recipe_WithADifference_IsWrittenOverItWithFewerTokensThanWithoutIt()
    {
        const string Recipe = "free-night-offer";
        object Written(params object[] steps) => Flow("Notte in più", "Se la casa resta libera offre una notte in più, al prezzo di CasaZen.", steps, [On("beforeCheckin", 48)], ready: Recipe);

        var without = await PlayAsync(
            OneMoreNightText,
            Understood("automation", OneMoreNightText, starts: ["beforeCheckout"], functions: ["calendar.availability", StayOfferChangeTool.Name]),
            Flow("Notte in più", "Offre una notte.", [Script("offerta", "La offre.", OfferNight, ["bookings.get", "calendar.availability", StayOfferChangeTool.Name])], [On("beforeCheckout", 48)]));
        var with = await PlayAsync(
            BuilderWholeCatalog.Skilled, OneMoreNightText,
            Understood("automation", OneMoreNightText, ready: Recipe, exact: true), Written(Keep("lavoro")));

        await CostsAsync(with, calls: 2, BuilderBill.MostForAProposal);
        Assert.Equal(AgentFlowCompositionOutcome.Written, with.Result!.Outcome);
        Assert.Equal([AgentStepKind.Script], with.Result.Proposal!.Definition.Steps.Select(step => step.Kind));
        var (before, after) = (await BuilderBill.InputAsync(without.Model.Requests), await BuilderBill.InputAsync(with.Model.Requests));
        output.WriteLine($"{before} -> {after}");
        Assert.True(after < before * 0.95, $"{before} -> {after}");
    }

    [Fact]
    public async Task Proposal_WithAScript_StaysUnderItsCeiling()
    {
        var played = await PlayAsync(
            OneMoreNightText,
            Understood("automation", OneMoreNightText, starts: ["beforeCheckout"], functions: ["bookings.get", "calendar.availability", StayOfferChangeTool.Name]),
            Flow("Notte in più", "Due giorni prima della partenza guarda se la casa resta libera e offre una notte a 70 €.",
                [Script("offerta", "Se la notte dopo è libera la offre.", OfferNight, ["bookings.get", "calendar.availability", StayOfferChangeTool.Name])], [On("beforeCheckout", 48)], maxAmount: 70));

        await CostsAsync(played, calls: 2, BuilderBill.MostForAProposal);
        Assert.Equal(AgentFlowCompositionOutcome.Written, played.Result!.Outcome);
    }

    [Fact]
    public async Task Proposal_WithARoutine_StaysUnderItsCeiling()
    {
        var text = AgentRequestExamples.Find("raccontata-16").Text;

        var played = await PlayAsync(
            text, Understood("automation", text, starts: ["beforeCheckin"], routine: true),
            Flow("Promemoria", "Ricorda i documenti.", [Routine("promemoria", "Promemoria", "BeforeCheckin", [Message("Ciao {{guest_name}}, porta un documento per ogni ospite.")], days: 2)]));

        await CostsAsync(played, calls: 2, BuilderBill.MostForAProposal);
        Assert.Single(played.Result!.Proposal!.Routines);
    }

    /// <summary>The model reads the shape of a few functions. When it uses another one it guesses, and the correction tells it what that one takes.</summary>
    [Fact]
    public async Task Function_ThatWasOnlyNamed_IsDescribedInTheCorrection()
    {
        const string Text = "Ogni lunedì dimmi quali case sono libere nel fine settimana";
        const string Far = "activities.list";
        Assert.DoesNotContain(Far, new BuilderShortlist(BuilderWholeCatalog.Abilities).Functions(Text));
        object Plan(string input) => Flow("Case libere", "Ogni lunedì guarda le case.", [Script("guarda", "Guarda.", $"return casazen.activities.list({input});", [Far]), Confirm("si", "Va bene?", ["guarda"])], [At("09:00", 1)]);

        var played = await PlayAsync(Text, Understood("automation", Text, starts: ["schedule"], functions: ["calendar.availability"]), Plan("{ inventato: 1 }"), Plan("{}"));

        var (first, second) = (played.Model.Requests[1].System, played.Model.Requests[2].System);
        Assert.DoesNotContain($"- {Far} (", first);
        Assert.Contains($"- {Far} (", second);
        Assert.DoesNotContain("- calendar.availability (", second);
        Assert.True(second.Length < first.Length);
        Assert.Equal(AgentFlowCompositionOutcome.Written, played.Result!.Outcome);
        Assert.Contains("list({})", Assert.Single(played.Result.Proposal!.Scripts).Code);
        Assert.True(await BuilderBill.InputAsync(played.Model.Requests[2]) < BuilderBill.MostToCompose);
    }

    [Fact]
    public async Task Correction_IsAskedOnceAndHasOnlyWhatChanges()
    {
        const string Text = "Ogni venerdì prepara l'ordine della biancheria";
        object Order(string? target) => Webhook("ordine", target ?? "sbagliato.example.com", ["si"], when: "step.si.ok");

        var played = await PlayAsync(
            Text, Understood("automation", Text, starts: ["schedule"], functions: ["bookings.arrivals"]),
            Flow("Biancheria", "Ogni venerdì prepara l'ordine.", [Confirm("si", "Mando l'ordine?"), Order(null)], [At("9:00", 5)]),
            Json(new { steps = new[] { Keep("si"), Order("ordini.example.com") } }));

        Assert.Equal(3, played.Model.Requests.Count);
        Assert.Equal(AgentFlowCompositionOutcome.Written, played.Result!.Outcome);
        Assert.Equal(("Biancheria", "Mando l'ordine?"), (played.Result.Proposal!.Name, played.Result.Proposal.Definition.Find("si")!.Message));
        Assert.Equal(1, played.Model.Requests[2].MaxCalls);
    }

    [Fact]
    public async Task Correction_ThatIsStillWrong_IsAskedOnceMore()
    {
        const string Text = "Ogni venerdì prepara l'ordine della biancheria";
        var wrong = Flow("Biancheria", "Prepara l'ordine.", [Confirm("si", "Mando?"), Webhook("ordine", "sbagliato.example.com", ["si"], when: "step.si.ok")], [At("9:00", 5)]);

        var played = await PlayAsync(Text, Understood("automation", Text), wrong, wrong, wrong);

        Assert.Equal((AgentFlowCompositionOutcome.Invalid, 0), (played.Result!.Outcome, played.Model.Remaining));
        Assert.Contains(played.Result.Problems, problem => problem.Contains("ordini.example.com", StringComparison.Ordinal));
        Assert.Equal([1, 2, 3], played.Model.Requests.Skip(1).Select(request => request.Label!.Round));
    }

    [Fact]
    public async Task Flow_WithoutSteps_StartsFromTheReadyOneAfterACorrection()
    {
        const string Text = "quando partono chiedi una recensione, con parole gentili";
        const string Recipe = "review-invitation";
        var empty = Json(new { name = "Recensione", words = "Chiede una recensione." });

        var played = await PlayAsync(BuilderWholeCatalog.Skilled, Text, Understood("automation", Text, ready: Recipe), empty, empty);

        Assert.Equal((AgentFlowCompositionOutcome.Written, 0), (played.Result!.Outcome, played.Model.Remaining));
        Assert.Equal(BuilderWholeCatalog.Skilled.Ready.Single(flow => flow.Key == Recipe).Definition.Steps.Count, played.Result.Proposal!.Definition.Steps.Count);
    }

    [Fact]
    public async Task Findings_ThatNobodyWouldSee_AreShownToThePerson()
    {
        const string Count = "const next = casazen.bookings.arrivals({ days: 7 }); return { summary: 'Arrivi: ' + next.arrivals.length };";

        var played = await PlayAsync(
            BuilderWholeCatalog.Skilled, DailyBedsText, Understood("automation", DailyBedsText, starts: ["schedule"], functions: ["bookings.arrivals"]),
            Flow("Letti", "Conta i letti.", [Script("conta", "Conta.", Beds, ["bookings.arrivals"])], [At("08:00")]),
            Json(new { steps = new object[] { Script("conta", "Conta.", Count, ["bookings.arrivals"]), new { key = "mostra", kind = "confirm", title = "Mostra", message = "Ecco i letti: va bene?", after = new[] { "conta" }, when = "step.conta.ok" } } }));

        Assert.Equal([BuilderProblem.TellsNobody], played.Result!.Refused);
        Assert.Equal(["conta"], played.Result.Proposal!.Definition.Find("mostra")!.Input);
        Assert.Contains("gives {from, to, arrivals: [", played.Model.Requests[1].System);
    }

    [Fact]
    public async Task Refusal_SaysWhatIsThere()
    {
        const string Text = "Ogni sera ricorda ai fornitori di rispondere";
        object Remind(string code) => Json(new { name = "Solleciti", goal = "Sollecitare.", words = "Sollecita.", starts = new[] { At("19:00") }, steps = new[] { Script("sollecita", "Sollecita.", code, ["supplier.requests"]) } });

        var played = await PlayAsync(
            Text, Understood("automation", Text, starts: ["schedule"], functions: ["supplier.requests"]),
            Remind("return casazen.supplier.listAll({});"), Remind("return casazen.supplier.request({ supplierId: 'supplier_1_2' });"),
            Flow("Solleciti", "Sollecita.", [new { key = "x", kind = "builtin", title = "Sollecita", target = "supplier.requests" }], [At("19:00")]));

        Assert.Equal(AgentFlowCompositionOutcome.Invalid, played.Result!.Outcome);
        Assert.Contains("casazen.supplier.requests", played.Model.Requests[2].Messages[^1].Content);
        Assert.Contains("The person named nobody", played.Model.Requests[3].Messages[^1].Content);
        Assert.Contains(played.Result.Problems, problem => problem.Contains("is a function and not a target", StringComparison.Ordinal));
    }

    private const string DailyBedsText = "Ogni giorno conta i letti da preparare per i prossimi arrivi";
    private const string Beds = "const next = casazen.bookings.arrivals({ days: 7 }); return { beds: next.arrivals.length };";

    private static object BedsByAnAgent(params int[] days) => Flow(
        "Letti", "Conta i letti.", [Agent("conta", "Conta", "Deve decidere quali letti servono.", ["bookings.arrivals"], message: "Conta i letti da preparare.")], [At("08:00", days)]);

    [Fact]
    public async Task Agent_WithNothingToUnderstand_BecomesAScriptInOneCorrection()
    {
        var played = await PlayAsync(
            BuilderWholeCatalog.Skilled, DailyBedsText, Understood("automation", DailyBedsText, starts: ["schedule"], functions: ["bookings.arrivals"]),
            BedsByAnAgent(), Json(new { steps = new[] { Script("conta", "Conta i letti.", Beds, ["bookings.arrivals"]) } }));

        await CostsAsync(played, calls: 3, BuilderBill.MostForAProposal + BuilderBill.MostToCompose);
        Assert.False(played.Result!.Proposal!.Definition.UsesAi());
        Assert.Equal([BuilderArchitect.AgentNotNeeded], played.Result.Refused);
        Assert.Contains("write it as a script", played.Model.Requests[2].Messages[^1].Content);
        Assert.True(await BuilderBill.InputAsync(played.Model.Requests[2]) < BuilderBill.MostToCompose);
        var agent = BuilderCosts.OfStep(new AgentFlowStep { Key = "conta", Kind = AgentStepKind.Agent, Tools = ["bookings.arrivals"], Message = "Conta i letti da preparare." }, BuilderWholeCatalog.Skilled);
        output.WriteLine($"a case: {agent} -> 0, a month: {agent * 30} -> 0");
    }

    [Theory]
    [InlineData(new[] { 1 }, 2)]
    [InlineData(new int[0], 3)]
    public async Task Doubt_ThatSavesLessThanItsQuestion_IsNotAsked(int[] days, int calls)
    {
        const int Expensive = 9_000;
        object[] answers = calls == 2 ? [BedsByAnAgent(days)] : [BedsByAnAgent(days), Json(new { steps = new[] { Script("conta", "Conta i letti.", Beds, ["bookings.arrivals"]) } })];

        var played = await PlayAsync(
            new ScriptedAgentModel { TokensPerCall = Expensive }, BuilderWholeCatalog.Skilled, DailyBedsText,
            [Understood("automation", DailyBedsText, starts: ["schedule"], functions: ["bookings.arrivals"]), .. answers]);

        Assert.Equal((calls, 0), (played.Model.Requests.Count, played.Model.Remaining));
        Assert.Equal(calls == 2, played.Result!.Proposal!.Definition.UsesAi());
    }

    [Theory]
    [InlineData("cannot")]
    [InlineData("again")]
    [InlineData("nonsense")]
    public async Task Doubt_TheModelDoesNotSolve_LeavesTheFirstPlan(string correction)
    {
        var second = correction switch
        {
            "cannot" => Cannot("Non si può."),
            "again" => Json(new { steps = new[] { Agent("conta", "Conta", "Deve capire le note di chi arriva.", ["bookings.arrivals"], message: "Conta i letti da preparare.") } }),
            _ => Json(new { steps = new[] { Script("conta", "Conta.", "return casazen.inventato.niente({});", ["inventato.niente"]) } }),
        };

        var played = await PlayAsync(BuilderWholeCatalog.Skilled, DailyBedsText, Understood("automation", DailyBedsText, starts: ["schedule"], functions: ["bookings.arrivals"]), BedsByAnAgent(), second);

        Assert.Equal((AgentFlowCompositionOutcome.Written, 3, 0), (played.Result!.Outcome, played.Model.Requests.Count, played.Model.Remaining));
        Assert.Equal(AgentStepKind.Agent, Assert.Single(played.Result.Proposal!.Definition.Steps).Kind);
    }

    [Fact]
    public async Task WithoutTheSkill_PlansAreNotLookedAt()
    {
        var agent = await PlayAsync(DailyBedsText, Understood("automation", DailyBedsText, starts: ["schedule"], functions: ["bookings.arrivals"]), BedsByAnAgent());
        var payment = await PlayAsync("Alla partenza prepara il pagamento", Understood("automation", "Pagare", functions: ["supplier.payment.prepare"]), PaymentAtTheDeparture);

        Assert.Equal((2, 2), (agent.Model.Requests.Count, payment.Model.Requests.Count));
        Assert.Equal([AgentStepKind.Agent], agent.Result!.Proposal!.Definition.Steps.Select(step => step.Kind));
        Assert.Equal([AgentStepKind.Builtin], payment.Result!.Proposal!.Definition.Steps.Select(step => step.Kind));
        Assert.All(agent.Model.Requests.Concat(payment.Model.Requests), request => Assert.DoesNotContain("A supplier is paid only", request.System));
    }

    private static object PaymentAtTheDeparture => Flow("Pagamento", "Prepara il pagamento.", [new { key = "paga", kind = "builtin", title = "Prepara", target = "supplier.payment" }], [On("checkoutOccurred")]);

    [Fact]
    public async Task Payment_BeforeTheCheck_IsPutRightByTheCode()
    {
        var played = await PlayAsync(BuilderWholeCatalog.Skilled, "Alla partenza prepara il pagamento", Understood("automation", "Pagare", functions: ["supplier.payment.prepare"]), PaymentAtTheDeparture);

        await CostsAsync(played, calls: 2, BuilderBill.MostForAProposal);
        Assert.Equal([AgentStepKind.Check, AgentStepKind.Builtin], played.Result!.Proposal!.Definition.Steps.Select(step => step.Kind));
        Assert.Empty(played.Result.Refused);
    }

    [Fact]
    public async Task Cleaning_OfTheWrongStay_IsAskedOnce()
    {
        const string Text = "Il giorno prima dell'arrivo chiedi la pulizia della casa";
        object[] steps = [Script("chiedi", "Chiede la pulizia.", "return casazen.supplier.request({ bookingId: input.case.bookingId, supplierId: input.case.propertyId });", ["supplier.request"])];

        var played = await PlayAsync(
            BuilderWholeCatalog.Skilled, Text, Understood("automation", Text, starts: ["beforeCheckin"], functions: ["supplier.request"]),
            Flow("Pulizia", "Chiede la pulizia.", steps, [On("beforeCheckin", 24)]), Json(new { starts = new[] { On("beforeCheckout", 24) } }));

        await CostsAsync(played, calls: 3, BuilderBill.MostForAProposal + BuilderBill.MostToCompose);
        Assert.Equal([BuilderTrade.WrongStay], played.Result!.Refused);
        Assert.Equal("beforeCheckout", Assert.Single(played.Result.Proposal!.Definition.Triggers).Event);
    }

    private async Task CostsAsync(Played played, int calls, int most)
    {
        var requests = played.Model.Requests;
        Assert.Equal((calls, 0), (requests.Count, played.Model.Remaining));
        foreach (var request in requests)
            output.WriteLine($"{request.Label!.Stage}: {await BuilderBill.InputAsync(request)}");

        var total = await BuilderBill.InputAsync(requests);
        output.WriteLine($"total: {total}");
        Assert.True(total < most, $"{total} tokens, and not {most}");
    }

    private static Task<Played> PlayAsync(string text, params object[] answers) => PlayAsync(BuilderWholeCatalog.Abilities, text, answers);

    private static Task<Played> PlayAsync(BuilderAbilities abilities, string text, params object[] answers) => PlayAsync(new ScriptedAgentModel(), abilities, text, answers);

    private static async Task<Played> PlayAsync(ScriptedAgentModel thinking, BuilderAbilities abilities, string text, params object[] answers)
    {
        var script = answers.Aggregate(thinking, (model, answer) => model.Answers(answer));
        var builder = new BuilderModel([script], Settings);
        var context = BuilderWholeCatalog.Context(AgentRequestState.StartingFrom(text), abilities);
        var said = await builder.AskAsync<Understanding>(
            new BuilderCall(context, BuilderSchemas.Understanding, BuilderPrompts.Understand(context, mayAsk: true), [new AgentModelMessage(AgentModelRole.User, BuilderPrompts.RequestOf(context))]), CancellationToken.None);
        if (said.Value!.Intent != Understanding.Automation)
            return new Played(script, null);

        var composer = new AgentFlowComposer(
            null!, null!, null!, null!, builder, [new AgentScriptAnalyzer(Options.Create(new AgentScriptOptions()))], Settings, Options.Create(new GuestCheckInOptions()), TimeProvider.System, NullLogger<AgentFlowComposer>.Instance);
        return new Played(script, (await composer.ComposeAsync(context, said.Value, null, CancellationToken.None)).Result);
    }
}
