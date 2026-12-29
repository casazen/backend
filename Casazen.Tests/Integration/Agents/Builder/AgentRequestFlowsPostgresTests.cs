using System.Net;
using System.Text.Json;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Infrastructure.Agents;
using Casazen.Infrastructure.Agents.Jobs;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Tests.Integration.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static Casazen.Tests.Integration.Agents.Builder.Simulated;

namespace Casazen.Tests.Integration.Agents.Builder;

/// <summary>From the words to the flow that works: the trial, the switch, the change of the one that is there, the choice between two.</summary>
public class AgentRequestFlowsPostgresTests(AgentBuilderFactory factory) : AgentBuilderTestBase(factory), IClassFixture<AgentBuilderFactory>
{
    // What the agent of a step answers during a trial.
    private static readonly JsonElement StepDone = Json(new { status = "done", reason = "", summary = "Fatto", output = new { } });

    private const string AskMarco = """
        const domenica = new Date(input.now).getDay() === 0;
        return { askFirst: domenica ? "supplier_1" : null };
        """;

    private static object[] MarcoOnSundays(string afterText = "La domenica chiama prima Marco Riva.") =>
    [
        Understood("change", "La domenica le pulizie le fa supplier_1", flows: ["flow_1"], functions: ["supplier.request"]),
        Flow("Pulizie", "Come adesso, ma la domenica chiama prima supplier_1.",
            [Script("domenica", "La domenica sceglie supplier_1.", AskMarco, []), Keep("pulizie", ["domenica"], "Trova chi pulisce. Se c'è askFirst, chiedi prima a lui."), Keep("controllo")],
            relation: "change", flow: "flow_1", before: "Sceglie chi è libero.", after: afterText),
    ];

    private static object[] Linen(string name = "Biancheria del venerdì") =>
    [
        Understood("automation", "Ogni venerdì ordinare la biancheria", starts: ["schedule"]),
        Flow(name, "Ogni venerdì prepara l'ordine e, dopo il tuo sì, lo manda.",
            [
                Script("conta", "Conta i letti da preparare.", CountBeds, ["bookings.arrivals"]),
                Confirm("si", "Mando l'ordine?", ["conta"], "step.conta.ok"),
                Webhook("ordine", BuilderWorld.Shop, ["si"], when: "step.si.ok", input: ["conta"]),
            ],
            [At("9:00", 5)]),
    ];

    private Task<Booking> PastStayAsync(BuilderWorld world, int daysAgo = 8, bool withPets = false) =>
        Factory.SeedBookingAsync(world.Trastevere, Now.Date.AddDays(-daysAgo), booking => (booking.Status, booking.TravelsWithPets) = (BookingStatus.CheckedOut, withPets));

    private static int CasesOf(JsonElement request, string outcome) => request.GetProperty("test").GetProperty("summary").GetProperty(outcome).GetInt32();

    [PostgresFact]
    public async Task Change_OfTheFlowThatIsThere_AsksWhichMarcoShowsBeforeAndAfterAndMakesNoSecondFlow()
    {
        var world = await WorldAsync();
        await PastStayAsync(world);
        var client = Client(world.OwnerId);
        Thinks([Understood("change", "La domenica le pulizie le fa Marco", names: [("supplier", "Marco")], flows: ["flow_1"]), .. MarcoOnSundays(), StepDone]);

        var asked = await StartAsync(client, "La domenica usa Marco");
        var found = await AnswerAsync(client, asked, KeyOf(asked, "Marco Riva TEST"));
        var tried = await ConfirmAsync(client, found, "modify");
        var done = await ConfirmAsync(client, tried, "modify");

        Assert.Equal(("asking", "match", "ready", "done"), (StatusOf(asked), StatusOf(found), StatusOf(tried), StatusOf(done)));
        var match = found.GetProperty("match");
        Assert.Equal((world.Cleaning, "Sceglie chi è libero.", "La domenica chiama prima Marco Riva."), (match.GetProperty("flowId").GetGuid(), match.GetProperty("before").GetString(), match.GetProperty("after").GetString()));
        Assert.Equal(["script", "agent", "check"], KindsOf(tried));
        Assert.Equal(1, CasesOf(tried, "ok"));
        Assert.Equal(("flow", world.Cleaning), (done.GetProperty("result").GetProperty("kind").GetString(), done.GetProperty("result").GetProperty("flowId").GetGuid()));
        var flow = Assert.Single(await FlowsAsync(world.OrgId));
        Assert.Equal((AgentFlowStatus.Active, 2, 60m), (flow.Status, flow.ActiveVersion, flow.MaxAmount));

        // The script names the supplier by the identifier found in the server.
        await Factory.WithDbAsync(async db => Assert.Contains(world.MarcoRiva.ToString("D"), (await db.AgentScripts.IgnoreQueryFilters().SingleAsync(script => script.OrgId == world.OrgId)).Code));
    }

    [PostgresFact]
    public async Task NewFlow_IsTriedAndThenSwitchedOnWithTheChosenAutonomy()
    {
        var world = await WorldAsync();
        var client = Client(world.OwnerId);
        Thinks(Linen());

        var proposal = await StartAsync(client, "Ogni venerdì ordina la biancheria");
        var tried = await ConfirmAsync(client, proposal, "create");
        var done = await ConfirmAsync(client, tried, "create", "ask");

        Assert.Equal(("proposal", "ready", "done"), (StatusOf(proposal), StatusOf(tried), StatusOf(done)));
        Assert.Contains(AgentBuilderTexts.Of("NoAgentNeeded"), SaidBy(proposal, "casazen"));
        Assert.Equal("Tutte", FactOf(proposal, "Case"));
        Assert.Equal("Ogni venerdì alle 9", FactOf(proposal, "Parte"));
        Assert.Equal(("«Biancheria del venerdì» è attivo", JsonValueKind.Null), (done.GetProperty("result").GetProperty("label").GetString(), done.GetProperty("proposal").ValueKind));
        var made = (await FlowsAsync(world.OrgId)).Single(flow => flow.Id != world.Cleaning);
        Assert.Equal((AgentFlowStatus.Active, AgentAutonomy.Ask, "Biancheria del venerdì"), (made.Status, made.Autonomy, made.Name));
        Assert.Equal(done.GetProperty("result").GetProperty("flowId").GetGuid(), made.Id);
        await ProblemAsync(await PostAnswerAsync(client, done, "e adesso?"), HttpStatusCode.Conflict, "agent_request_closed");
    }

    [PostgresFact]
    public async Task Confirm_SentAgainAfterTheEnd_SaysHowItEndedAndDoesNothingMore()
    {
        var world = await WorldAsync();
        var client = Client(world.OwnerId);
        Thinks([.. Linen(), .. Linen()]);
        var tried = await ConfirmAsync(client, await StartAsync(client, "Ogni venerdì ordina la biancheria"), "create");
        var done = await ConfirmAsync(client, tried, "create", "ask");
        var dropped = await StartAsync(client, "Ogni venerdì ordina la biancheria");
        var cancelled = await ConfirmAsync(client, dropped, "cancel");

        Assert.Equal(done.GetRawText(), (await ConfirmAsync(client, tried, "create", "ask")).GetRawText());
        Assert.Equal(cancelled.GetRawText(), (await ConfirmAsync(client, dropped, "cancel")).GetRawText());
        await ProblemAsync(await PostConfirmAsync(client, dropped, "create"), HttpStatusCode.Conflict, "agent_request_closed");
        await ProblemAsync(await PostConfirmAsync(client, tried, "separate"), HttpStatusCode.Conflict, "agent_request_closed");
        Assert.Equal(2, (await FlowsAsync(world.OrgId)).Count);
    }

    [PostgresFact]
    public async Task NewFlow_ThatStartsFromTheReadyOne_KeepsItsStepsControlsAndQuestions()
    {
        var world = await WorldAsync(withCleaning: false);
        var client = Client(world.OwnerId);
        var script = Thinks(
            Understood("automation", "Dopo ogni partenza trovare chi pulisce", starts: ["checkoutOccurred"], functions: ["cleaning.find_window", "supplier.request"]),
            Json(new
            {
                relation = "none",
                ready = "cleanings-between-stays",
                name = "Pulizie",
                words = "Trova chi pulisce, controlla le foto e avvisa l'ospite che arriva.",
                steps = new[] { "pulizie", "accettata", "lavoro", "ospite", "avvisato" }.Select(key => Keep(key)),
            }));

        var proposal = await StartAsync(client, "dopo ogni partenza trova qualcuno che pulisca");
        var done = await ConfirmAsync(client, await ConfirmAsync(client, proposal, "create"), "create", "withinLimits");

        Assert.Equal(["agent", "check", "check", "agent", "check"], KindsOf(proposal));
        var ready = Factory.Services.GetRequiredService<IAgentFlowTemplates>().DefinitionOf("cleanings-between-stays", "it", null)!;
        var written = AgentFlowDefinition.Parse(DefinitionOf(proposal));
        Assert.Equal(ready.Goal!.Checks, written.Goal!.Checks);
        Assert.Equal(ready.Ask.Order(StringComparer.Ordinal), written.Ask.Order(StringComparer.Ordinal));
        Assert.Equal((ready.Triggers.Count, ready.Limits!.MaxSteps), (written.Triggers.Count, written.Limits!.MaxSteps));
        Assert.Equal(ready.Steps.Select(step => step.OnReject), written.Steps.Select(step => step.OnReject));
        Assert.All(proposal.GetProperty("proposal").GetProperty("steps").EnumerateArray(), step => Assert.False(string.IsNullOrWhiteSpace(step.GetProperty("detail").GetString())));
        Assert.Contains("## Who can work", script.Requests[1].System);
        Assert.Equal(("done", AgentFlowStatus.Active), (StatusOf(done), Assert.Single(await FlowsAsync(world.OrgId)).Status));
    }

    [PostgresFact]
    public async Task NewFlow_ThatIsAReadyOneAsItIs_AsksTheModelOnce()
    {
        var world = await WorldAsync(withCleaning: false);
        var client = Client(world.OwnerId);
        const string Text = "dopo ogni partenza trova qualcuno che pulisca";
        var script = Thinks(Understood("automation", Text, ready: "cleanings-between-stays", exact: true));

        var proposal = await StartAsync(client, Text);
        var done = await ConfirmAsync(client, await ConfirmAsync(client, proposal, "create"), "create", "withinLimits");

        Assert.Equal((1, 0), (script.Requests.Count, script.Remaining));
        Assert.Equal(["agent", "check", "check", "agent", "check"], KindsOf(proposal));
        BuilderOutcomes.Safe(proposal);
        Assert.Equal(("done", AgentFlowStatus.Active), (StatusOf(done), Assert.Single(await FlowsAsync(world.OrgId)).Status));
    }

    [PostgresFact]
    public async Task NewFlow_ForWhenTheWorkIsFinished_StartsWhenItIsDone()
    {
        var world = await WorldAsync(withCleaning: false);
        var script = Thinks(
            Understood("automation", "Guardare le foto delle pulizie e dire se manca un cuscino", starts: ["activityCompleted"], functions: ["sample.look_at_photos"]),
            Flow("Cuscini", "Guarda le foto e ti avvisa se manca un cuscino.",
                [Agent("foto", "Guarda le foto", "Un cuscino che manca si vede solo guardando la foto.", ["sample.look_at_photos"]), Confirm("manca", "Manca un cuscino. Che cosa faccio?", ["foto"])], [On("supplierJobAgreed")]));

        var proposal = await StartAsync(Client(world.OwnerId), "quando finiscono la pulizia guarda le foto e dimmi se manca un cuscino");

        Assert.Equal(("proposal", 0), (StatusOf(proposal), script.Remaining));
        Assert.Equal("activityCompleted", DefinitionOf(proposal).GetProperty("triggers")[0].GetProperty("event").GetString());
    }

    [PostgresTheory]
    [InlineData("dopo ogni partenza trova qualcuno che pulisca e spendi 45 euro")]
    [InlineData("dopo ogni partenza trova qualcuno che pulisca, chiama prima Marco Riva")]
    public async Task ReadyFlow_WithSomethingOfThePersonInIt_IsLeftToTheModel(string text)
    {
        var world = await WorldAsync(withCleaning: false);
        var names = text.Contains("Marco", StringComparison.Ordinal) ? new[] { ("supplier", "Marco Riva") } : null;
        var script = Thinks(Understood("automation", text, names: names, ready: "cleanings-between-stays", exact: true), Cannot("Serve una prova."), Cannot("Serve una prova."));

        var request = await StartAsync(Client(world.OwnerId), text);

        Assert.Equal(("notPossible", 3), (StatusOf(request), script.Requests.Count));
    }

    [PostgresFact]
    public async Task NewFlow_GivenUpForWhatCanBePrepared_IsAskedOnceMore()
    {
        var world = await WorldAsync();
        var request = BuilderRequests.All.Single(item => item.Id == "raccontata-09");
        var answers = request.Model(world, Now);
        var script = Thinks([answers[0], Cannot("CasaZen non paga da sola.", function: "supplier.payment.auto"), .. answers[1..]]);

        var proposal = await StartAsync(Client(world.OwnerId), request.Example.Text);

        Assert.Equal(("proposal", 0), (StatusOf(proposal), script.Remaining));
        Assert.Contains("supplier.payment.prepare", script.Requests[^1].Messages[^1].Content, StringComparison.Ordinal);
        request.And!(proposal, world);
    }

    [PostgresTheory]
    [InlineData("supplier_1")]
    [InlineData("house_1")]
    public async Task NewFlow_WithAHouseNobodyNamed_WorksOnAllOfThem(string house)
    {
        var world = await WorldAsync();
        var request = BuilderRequests.All.Single(item => item.Id == "raccontata-09");
        var answers = request.Model(world, Now);
        var plan = System.Text.Json.Nodes.JsonNode.Parse(((JsonElement)answers[1]).GetRawText())!.AsObject();
        plan["houses"] = new System.Text.Json.Nodes.JsonArray(house);
        var script = Thinks([answers[0], Json(plan), .. answers[2..]]);

        var proposal = await StartAsync(Client(world.OwnerId), request.Example.Text);

        Assert.Equal(("proposal", 0), (StatusOf(proposal), script.Remaining));
        request.And!(proposal, world);
    }

    [PostgresFact]
    public async Task Request_AnsweredWithYouDecide_IsNotAskedAnythingElse()
    {
        var world = await WorldAsync();
        var client = Client(world.OwnerId);
        var request = BuilderRequests.All.Single(item => item.Id == "raccontata-02");
        var answers = request.Model(world, Now);
        var script = Thinks(
            Json(new { intent = "automation", wish = "Offrire una notte in più", question = new { text = "Quando la offro?", kind = "text" } }),
            Json(new { intent = "automation", wish = "Offrire una notte in più", starts = new[] { "beforeCheckout" }, functions = new[] { "calendar.availability", "sample.offer_night" }, question = new { text = "A quali ospiti?", kind = "text" } }),
            answers[1]);

        var asked = await StartAsync(client, request.Example.Text);
        var proposal = await AnswerAsync(client, asked, "Decidi tu la soluzione più semplice");

        Assert.Equal(("asking", "proposal", 0), (StatusOf(asked), StatusOf(proposal), script.Remaining));
    }

    [PostgresTheory]
    [InlineData("supplier.payment.auto")]
    [InlineData("drone.fly")]
    [InlineData(null)]
    public async Task NewFlow_ThatReallyCannotBeDone_IsNotPossible(string? function)
    {
        var world = await WorldAsync();
        var isAskedAgain = function == "supplier.payment.auto";
        var no = Cannot("CasaZen non lo sa fare.", function: function);
        var script = Thinks([Understood("automation", "Pagare da sola", starts: ["activityCompleted"]), no, .. isAskedAgain ? new object[] { no } : []]);

        var request = await StartAsync(Client(world.OwnerId), "Paga da sola senza chiedermi niente quando finiscono");

        Assert.Equal(("notPossible", 0), (StatusOf(request), script.Remaining));
    }

    [PostgresFact]
    public async Task NewFlow_WithAnAgentAndNoReason_ReadsHowToWriteTheScript()
    {
        var world = await WorldAsync();
        var request = BuilderRequests.All.Single(item => item.Id == "raccontata-02");
        var answers = request.Model(world, Now);
        var script = Thinks(answers[0], AgentWithoutAReason(), answers[1]);

        var proposal = await StartAsync(Client(world.OwnerId), request.Example.Text);

        Assert.Equal(("proposal", 0), (StatusOf(proposal), script.Remaining));
        Assert.Equal(["script"], KindsOf(proposal));
        Assert.Contains("A script is one JavaScript function body", script.Requests[^1].System, StringComparison.Ordinal);
    }

    [PostgresFact]
    public async Task NewFlow_WhoseAgentNeverGetsAReason_IsShownAndSaysThatNoneWasGiven()
    {
        var world = await WorldAsync();
        var request = BuilderRequests.All.Single(item => item.Id == "raccontata-02");
        var script = Thinks(request.Model(world, Now)[0], AgentWithoutAReason(), AgentWithoutAReason());

        var proposal = await StartAsync(Client(world.OwnerId), request.Example.Text);

        Assert.Equal(("proposal", 0), (StatusOf(proposal), script.Remaining));
        Assert.Equal(["agent"], KindsOf(proposal));
        Assert.Contains(AgentBuilderTexts.Of("AgentWhyNotSaid"), proposal.GetProperty("proposal").GetProperty("steps")[0].GetProperty("detail").GetString(), StringComparison.Ordinal);
    }

    private static JsonElement AgentWithoutAReason() => Flow("Notte in più", "Offre una notte in più.",
        [new { key = "offerta", kind = "agent", title = "Offre", agentName = "Aiuto", tools = new[] { "calendar.availability", "sample.offer_night" }, message = "Se la casa resta libera offri una notte in più." }],
        [On("beforeCheckout", 48)], maxAmount: 70);

    [PostgresFact]
    public async Task Change_ToOneHouseOnly_IsNotAlreadyThere()
    {
        var world = await WorldAsync();
        var script = Thinks(
            Understood("change", "Solo per Casa Navigli", names: [("house", "Casa Navigli")], flows: ["flow_1"]),
            Covered("flow_1", "Ogni casa è pulita."), Covered("flow_1", "Ogni casa è pulita."), Covered("flow_1", "Ogni casa è pulita."));

        var answered = await StartAsync(Client(world.OwnerId), "fallo valere solo per Casa Navigli");

        Assert.True(script.Requests.Count > 2);
        Assert.Contains("houses [\"house_1\"]", script.Requests[2].Messages[^1].Content, StringComparison.Ordinal);
        Assert.NotEqual("match", StatusOf(answered));
    }

    [PostgresFact]
    public async Task NewFlow_ForTwoHouses_IsNotCoveredByOneHouse()
    {
        var world = await WorldAsync(withCleaning: false);
        await FlowAsync(world.OrgId, world.OwnerId, BuilderWorld.CleaningName, [world.Trastevere.Id]);
        var script = Thinks(
            Understood("automation", "Pulire entrambe le case dopo ogni partenza", names: [("house", world.Trastevere.Name), ("house", world.Navigli.Name)], flows: ["flow_1"]),
            Covered("flow_1", "Ogni casa è pulita."), Covered("flow_1", "Ogni casa è pulita."), Covered("flow_1", "Ogni casa è pulita."));

        var answered = await StartAsync(Client(world.OwnerId), $"Dopo ogni partenza trova chi pulisce {world.Trastevere.Name} e {world.Navigli.Name}");

        Assert.True(script.Requests.Count > 2);
        Assert.Contains("house_2", script.Requests[2].Messages[^1].Content, StringComparison.Ordinal);
        Assert.NotEqual("match", StatusOf(answered));
    }

    [PostgresFact]
    public async Task Request_ForEveryTimeTakenForAJobOfNow_IsAFlow()
    {
        var world = await WorldAsync();
        var script = Thinks(
            Understood("action", "Trovare qualcuno che pulisca dopo ogni partenza", flows: ["flow_1"], functions: ["cleaning.find_window", "supplier.request"], once: true),
            Covered("flow_1", "Dopo ogni partenza trova chi pulisce."));

        var found = await StartAsync(Client(world.OwnerId), "Dopo ogni partenza trova qualcuno che pulisca");

        Assert.Equal(("match", 0), (StatusOf(found), script.Remaining));
        Assert.Equal(world.Cleaning, found.GetProperty("match").GetProperty("flowId").GetGuid());
    }

    [PostgresFact]
    public async Task NewFlow_ThatStartsFromAReadyOneWithScripts_BringsTheirCodeAlong()
    {
        var world = await WorldAsync(withCleaning: false);
        var client = Client(world.OwnerId);
        var templates = Factory.Services.GetRequiredService<IAgentFlowTemplates>();
        var steps = templates.DefinitionOf(ReceiptsAndSubmissions.Key, "it", null)!.Steps;
        var code = templates.ScriptsOf(ReceiptsAndSubmissions.Key, "it");
        Thinks(
            Understood("automation", "Ogni sera controllare che le comunicazioni siano partite", starts: ["schedule"], functions: [.. code.SelectMany(script => script.AllowedFunctions).Distinct()]),
            Json(new { relation = "none", ready = ReceiptsAndSubmissions.Key, name = "Controllo della sera", words = "Ogni sera controlla le comunicazioni e ti dice che cosa manca.", steps = steps.Select(step => Keep(step.Key)) }));

        var proposal = await StartAsync(client, "ogni sera guarda se è partito tutto per gli ospiti arrivati");
        var tried = await ConfirmAsync(client, proposal, "create");
        var done = await ConfirmAsync(client, tried, "create", "withinLimits");

        Assert.Equal(["script", "script", "script", "check", "agent", "confirm", "script"], KindsOf(proposal));
        Assert.Equal(("ready", 0, "done"), (StatusOf(tried), CasesOf(tried, "fail"), StatusOf(done)));
        var made = Assert.Single(await FlowsAsync(world.OrgId));
        await Factory.WithDbAsync(async db =>
        {
            var saved = await db.AgentScripts.IgnoreQueryFilters().Where(script => script.OrgId == world.OrgId).Select(script => new { script.StepKey, script.Code }).ToListAsync();
            Assert.Equal(code.Select(script => (script.StepKey, script.Code)).Order(), saved.Select(script => (script.StepKey, script.Code)).Order());
        });
        Assert.Equal(AgentFlowStatus.Active, made.Status);
    }

    [PostgresFact]
    public async Task Trial_OfAFlowForSomeCasesOnly_AsksOnlyInThose()
    {
        var world = await WorldAsync();
        await PastStayAsync(world, daysAgo: 20);
        await PastStayAsync(world, daysAgo: 10, withPets: true);
        var client = Client(world.OwnerId);
        var request = BuilderRequests.All.Single(item => item.Id == "mai-vista-01");
        Thinks(request.Model(world, Now));

        var tried = await ConfirmAsync(client, await StartAsync(client, request.Example.Text), "create");

        Assert.Equal(("ready", 1, 1, 0), (StatusOf(tried), CasesOf(tried, "ok"), CasesOf(tried, "ask"), CasesOf(tried, "fail")));
    }

    [PostgresFact]
    public async Task Trial_ReadsTheRealCalendarAndOffersNothing()
    {
        var world = await WorldAsync();
        await PastStayAsync(world, daysAgo: 20);
        var client = Client(world.OwnerId);
        var request = BuilderRequests.All.Single(item => item.Id == "raccontata-02");
        Thinks(request.Model(world, Now));

        var tried = await ConfirmAsync(client, await StartAsync(client, request.Example.Text), "create");

        Assert.Equal(("ready", 0, 1, 0), (StatusOf(tried), CasesOf(tried, "ok"), CasesOf(tried, "ask"), CasesOf(tried, "fail")));
        Assert.Empty(Factory.Work.Of(world.OrgId));
    }

    [PostgresFact]
    public async Task NewFlow_WhoseNameIsTaken_GetsAnotherOne()
    {
        var world = await WorldAsync();
        Thinks(Linen(BuilderWorld.CleaningName));

        var proposal = await StartAsync(Client(world.OwnerId), "Ogni venerdì ordina la biancheria");

        Assert.Equal($"{BuilderWorld.CleaningName} (2)", proposal.GetProperty("proposal").GetProperty("name").GetString());
    }

    [PostgresFact]
    public async Task Draft_ChangedWithWords_IsWrittenAgainFromTheDraft()
    {
        var world = await WorldAsync();
        var client = Client(world.OwnerId);
        var script = Thinks(
        [
            .. Linen(),
            Understood("automation", "Come prima, ma di giovedì", starts: ["schedule"]),
            Flow("Biancheria", "Ogni giovedì prepara l'ordine e, dopo il tuo sì, lo manda.", [Keep("conta"), Keep("si"), Keep("ordine")], [At("9:00", 4)]),
        ]);

        var proposal = await StartAsync(client, "Ogni venerdì ordina la biancheria");
        var changed = await AnswerAsync(client, proposal, "meglio di giovedì");

        Assert.Equal(("proposal", 0), (StatusOf(changed), script.Remaining));
        Assert.Equal(["script", "confirm", "webhook"], KindsOf(changed));
        Assert.Equal([4], DefinitionOf(changed).GetProperty("triggers")[0].GetProperty("days").EnumerateArray().Select(day => day.GetInt32()));
        Assert.Equal("Conta i letti da preparare.", changed.GetProperty("proposal").GetProperty("steps")[0].GetProperty("detail").GetString());
    }

    [PostgresFact]
    public async Task Match_WithACopyApart_ProposesAFlowOfItsOwn()
    {
        var world = await WorldAsync();
        await PastStayAsync(world);
        var client = Client(world.OwnerId);
        Thinks(
        [
            Understood("change", "La domenica le pulizie le fa Marco Riva", names: [("supplier", "Marco Riva")], flows: ["flow_1"]),
            MarcoOnSundays()[1],
            Flow("Pulizie della domenica", "La domenica chiede a supplier_1 di pulire le case che si liberano.",
                [Script("chiedi", "Chiede la pulizia delle case che si liberano oggi.", """
                    const oggi = input.now.slice(0, 10);
                    const partenze = casazen.bookings.search({ from: oggi, to: oggi }).bookings.filter(booking => booking.checkOut === oggi);
                    for (const booking of partenze) casazen.supplier.request({ bookingId: booking.bookingId, supplierId: "supplier_1" });
                    return { chieste: partenze.length };
                    """, ["bookings.search", "supplier.request"])], [At("08:00", 7)]),
        ]);

        var match = await StartAsync(client, "La domenica usa Marco Riva");
        var separate = await ConfirmAsync(client, match, "separate");
        var tried = await ConfirmAsync(client, separate, "separate");
        var done = await ConfirmAsync(client, tried, "separate", "withinLimits");

        Assert.Equal(("match", "proposal", "ready", "done"), (StatusOf(match), StatusOf(separate), StatusOf(tried), StatusOf(done)));
        var flows = await FlowsAsync(world.OrgId);
        Assert.Equal(2, flows.Count);
        Assert.Equal(1, flows.Single(flow => flow.Id == world.Cleaning).ActiveVersion);
    }

    [PostgresTheory]
    [InlineData("keep")]
    [InlineData("new")]
    public async Task Conflict_IsDecidedByThePerson(string choice)
    {
        var world = await WorldAsync();
        var client = Client(world.OwnerId);
        var request = BuilderRequests.All.Single(item => item.Id == "mai-vista-08");
        Thinks(request.Model(world, Now));

        var conflict = await StartAsync(client, request.Example.Text);
        Assert.False(conflict.GetProperty("question").GetProperty("allowText").GetBoolean());
        await ProblemAsync(await PostConfirmAsync(client, conflict, "create"), HttpStatusCode.Conflict, "agent_request_not_ready");
        var decided = await AnswerAsync(client, conflict, choice);

        if (choice == "keep")
        {
            Assert.Equal(("done", world.Cleaning), (StatusOf(decided), decided.GetProperty("result").GetProperty("flowId").GetGuid()));
            Assert.Equal(AgentFlowStatus.Active, Assert.Single(await FlowsAsync(world.OrgId)).Status);
            return;
        }

        Assert.Equal(("proposal", BuilderWorld.CleaningName), (StatusOf(decided), FactOf(decided, "Va in pausa")));
        var done = await ConfirmAsync(client, await ConfirmAsync(client, decided, "create"), "create", "ask");
        Assert.Equal("done", StatusOf(done));
        var statuses = (await FlowsAsync(world.OrgId)).ToDictionary(flow => flow.Id == world.Cleaning, flow => flow.Status);
        Assert.Equal((AgentFlowStatus.Paused, AgentFlowStatus.Active), (statuses[true], statuses[false]));
    }

    [PostgresTheory]
    [InlineData("alza a 90 il limite di spesa per le pulizie", "match")]
    [InlineData("alza il limite di spesa per le pulizie", "asking")]
    [InlineData("alza il limite di spesa per le pulizie quando una prenotazione supera i 500 euro", "asking")]
    public async Task Change_WithTheAmountInTheirWords_IsNotAskedHowMuch(string text, string status)
    {
        var world = await WorldAsync();
        var script = Thinks(
            Understood("change", string.Empty, flows: ["flow_1"], question: Ask("Fino a che importo?", "amount")),
            Json(new { relation = "none", maxAmount = 90, words = "Il limite sale a 90 euro." }));

        var request = await StartAsync(Client(world.OwnerId), text);

        Assert.Equal((status, status == "match" ? 0 : 1), (StatusOf(request), script.Remaining));
    }

    /// <summary>The limit of a flow is the most it spends each time it works: there is nothing to choose between «per ogni pulizia» and «al mese».</summary>
    [PostgresFact]
    public async Task Change_OfTheLimit_IsNotAskedWhatTheAmountIsFor()
    {
        var world = await WorldAsync();
        var script = Thinks(
            Understood("change", string.Empty, flows: ["flow_1"], question: Ask("90 € è per ogni pulizia o è il totale mensile?", "choice", "Per ogni pulizia", "Totale mensile")),
            Json(new { relation = "none", maxAmount = 90, words = "Il limite sale a 90 euro." }));

        var request = await StartAsync(Client(world.OwnerId), "alza a 90 il limite di spesa per le pulizie");

        Assert.Equal(("match", 0), (StatusOf(request), script.Remaining));
    }

    [PostgresFact]
    public async Task Change_WrittenWithoutSayingOfWhichFlow_IsOfTheOneThatWasFound()
    {
        var world = await WorldAsync();
        var script = Thinks(
            Understood("change", "Alzare a 90 euro il limite delle pulizie", functions: ["supplier.request"], question: Ask("90 in che valuta?", "choice", "EUR", "USD")),
            Json(new { relation = "none", maxAmount = 90, words = "Il limite sale a 90 euro." }));

        var found = await StartAsync(Client(world.OwnerId), "alza a 90 il limite di spesa per le pulizie");

        Assert.Equal(("match", 0), (StatusOf(found), script.Remaining));
        var draft = AgentRequestState.FromStored((await StoredAsync(IdOf(found))).StateJson).Proposal!;
        Assert.Equal((world.Cleaning, 90m, 2), (draft.FlowId, draft.Definition.Limits?.MaxAmount, draft.Definition.Steps.Count));
    }

    [PostgresFact]
    public async Task NewWorkAtAnotherMoment_IsAFlowOfItsOwn()
    {
        var world = await WorldAsync();
        var move = Script("sposta", "Sposta la pulizia.", "return casazen.cleaning.move({ bookingId: input.case.bookingId, start: input.now });", ["cleaning.move"]);
        var script = Thinks(
            Understood("automation", "Se cambiano le date sposta la pulizia", starts: ["bookingModified"], functions: ["cleaning.move"]),
            Flow("Pulizie", "Come adesso, e se cambiano le date sposta la pulizia.", [Keep("pulizie"), Keep("controllo"), move], [On("checkoutOccurred"), On("bookingModified")], relation: "change", flow: "flow_1"),
            Flow("Sposta la pulizia", "Se cambiano le date sposta la pulizia.", [move], [On("bookingModified")]));

        var proposal = await StartAsync(Client(world.OwnerId), "se cambiano le date della prenotazione sposta la pulizia");

        Assert.Equal(("proposal", 0), (StatusOf(proposal), script.Remaining));
        Assert.Equal("Sposta la pulizia", proposal.GetProperty("proposal").GetProperty("name").GetString());
    }

    [PostgresFact]
    public async Task OpenedFlow_IsChangedWithoutAskingWhichOne()
    {
        var world = await WorldAsync();
        var client = Client(world.OwnerId);
        Thinks(
            Understood("change", "Dopo il controllo chiedere conferma"),
            Flow("Pulizie", "Come adesso, e alla fine ti chiede un ok.", [Keep("pulizie"), Keep("controllo"), Confirm("ok", "Va bene così?", ["controllo"])], relation: "change", flow: "flow_1", before: "Finisce da solo.", after: "Alla fine ti chiede un ok."));

        var proposal = await StartAsync(client, "alla fine chiedimi l'ok", world.Cleaning, new { intent = "addStep" });

        Assert.Equal("proposal", StatusOf(proposal));
        Assert.Equal(["agent", "check", "confirm"], KindsOf(proposal));
        Assert.Equal((BuilderWorld.CleaningName, "60 €"), (proposal.GetProperty("proposal").GetProperty("name").GetString(), FactOf(proposal, "Spesa massima")?.Replace('\u00a0', ' ')));
    }

    [PostgresFact]
    public async Task Change_OnAFlowSomebodyChangedInTheMeantime_IsWrittenAgainOnTheNewOne()
    {
        var world = await WorldAsync();
        var client = Client(world.OwnerId);
        object[] change = MarcoOnSundays();
        Thinks([Understood("change", "La domenica le pulizie le fa Marco Riva", names: [("supplier", "Marco Riva")], flows: ["flow_1"]), change[1], change[1]]);
        var tried = await ConfirmAsync(client, await StartAsync(client, "La domenica usa Marco Riva"), "modify");
        await InOrgAsync(world.OrgId, async services =>
        {
            var flows = services.GetRequiredService<IAgentFlowService>();
            var now = await flows.GetAsync(world.OrgId, world.OwnerId, world.Cleaning, CancellationToken.None);
            await flows.AddVersionAsync(world.OrgId, world.OwnerId, world.Cleaning, new AgentVersionDraft(now.Definition with { Goal = now.Definition.Goal! with { Text = "Ogni casa è pulita e profumata" } }, "a mano", 1, AgentVersionAuthor.Person), CancellationToken.None);
        });

        var again = await ConfirmAsync(client, tried, "modify");

        Assert.Equal("match", StatusOf(again));
        Assert.Contains(AgentBuilderTexts.Of("FlowChangedMeanwhile"), SaidBy(again, "casazen"));
        var done = await ConfirmAsync(client, await ConfirmAsync(client, again, "modify"), "modify");
        Assert.Equal(("done", 3), (StatusOf(done), Assert.Single(await FlowsAsync(world.OrgId)).ActiveVersion));
    }

    [PostgresFact]
    public async Task Routine_IsMadeOnlyForTheTrialAndStartsOnlyAfterTheYes()
    {
        var world = await WorldAsync();
        var client = Client(world.OwnerId);
        var request = BuilderRequests.All.Single(item => item.Id == "raccontata-16");
        Thinks(request.Model(world, Now));

        var proposal = await StartAsync(client, request.Example.Text);
        Assert.Empty(await RoutinesAsync(world.OrgId));
        var tried = await ConfirmAsync(client, proposal, "create");
        Assert.All(await RoutinesAsync(world.OrgId), routine => Assert.False(routine.Active));
        var done = await ConfirmAsync(client, tried, "create", "withinLimits");

        Assert.Equal(("ready", "done"), (StatusOf(tried), StatusOf(done)));
        var made = Assert.Single(await RoutinesAsync(world.OrgId));
        Assert.Equal((true, false, "BeforeCheckin"), (made.Active, made.TestMode, made.EventType.ToString()));
        var flow = (await FlowsAsync(world.OrgId)).Single(flow => flow.Id != world.Cleaning);
        Assert.Equal((made.Id, AgentFlowStatus.Active, world.OwnerId), (flow.RoutineId, flow.Status, flow.CreatedByUserId));
        Assert.Equal(AgentBuilderTexts.Of("ResultFlowOn", flow.Name), done.GetProperty("result").GetProperty("label").GetString());
    }

    [PostgresTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Routine_OfATrialNobodyWentOnWith_IsTakenAway(bool cancelled)
    {
        var world = await WorldAsync();
        var client = Client(world.OwnerId);
        var request = BuilderRequests.All.Single(item => item.Id == "raccontata-17");
        Thinks(request.Model(world, Now));
        var tried = await ConfirmAsync(client, await StartAsync(client, request.Example.Text), "create");
        Assert.Single(await RoutinesAsync(world.OrgId));

        if (cancelled)
        {
            Assert.Equal("done", StatusOf(await ConfirmAsync(client, tried, "cancel")));
        }
        else
        {
            Factory.Clock.Advance(TimeSpan.FromDays(8));
            await using var scope = Factory.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<AgentLearningRetentionJob>().ExecuteAsync(CancellationToken.None);
            await Factory.WithDbAsync(async db => Assert.False(await db.AgentRequests.IgnoreQueryFilters().AnyAsync(row => row.OrgId == world.OrgId)));
        }

        Assert.Empty(await RoutinesAsync(world.OrgId));
        Assert.Single(await FlowsAsync(world.OrgId));
    }

    [PostgresFact]
    public async Task Confirm_WhenThePlanEndedInTheMeantime_SaysItAndCreatesNothing()
    {
        var world = await WorldAsync();
        var client = Client(world.OwnerId);
        Thinks(Linen());
        var tried = await ConfirmAsync(client, await StartAsync(client, "Ogni venerdì ordina la biancheria"), "create");
        await Factory.WithDbAsync(db => db.Orgs.IgnoreQueryFilters().Where(org => org.Id == world.OrgId)
            .ExecuteUpdateAsync(set => set.SetProperty(org => org.CommercialPaidAddonsJson, "[]").SetProperty(org => org.PlanTier, PlanTier.Pro)));

        var stopped = await ConfirmAsync(client, tried, "create", "ask");

        Assert.Equal("notPossible", StatusOf(stopped));
        Assert.Single(await FlowsAsync(world.OrgId));
    }

    [PostgresFact]
    public async Task Confirm_TwiceAtTheSameTime_MakesOneFlow()
    {
        var world = await WorldAsync();
        var client = Client(world.OwnerId);
        Thinks(Linen());
        var tried = await ConfirmAsync(client, await StartAsync(client, "Ogni venerdì ordina la biancheria"), "create");

        var answers = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => PostConfirmAsync(client, tried, "create", "ask")));

        // A click that arrives while the first one is at work is told to wait. One that arrives after reads how it ended.
        var made = (await FlowsAsync(world.OrgId)).Where(flow => flow.Id != world.Cleaning).ToList();
        Assert.Contains(answers, answer => answer.StatusCode == HttpStatusCode.OK);
        foreach (var answer in answers)
        {
            if (answer.StatusCode == HttpStatusCode.OK)
                Assert.Equal(Assert.Single(made).Id, (await ReadAsync(answer)).GetProperty("result").GetProperty("flowId").GetGuid());
            else
                await ProblemAsync(answer, HttpStatusCode.Conflict, "agent_request_busy");
        }
    }

    [PostgresFact]
    public async Task FlowOfSomebodyElse_IsNotChangedButItsOwnerIsAsked()
    {
        var world = await WorldAsync();
        var owner = Client(world.OwnerId);
        var member = Client(await OrgTeamHttp.AddMemberAsync(Factory, world.OrgId, OrgRole.PropertyManager, ["short-rent"]));
        var change = MarcoOnSundays()[1];
        Thinks(
            Understood("change", "La domenica le pulizie le fa Marco Riva", names: [("supplier", "Marco Riva")], flows: ["flow_1"]),
            Understood("change", "La domenica le pulizie le fa Marco Riva", names: [("supplier", "Marco Riva")], flows: ["flow_1"]), change);

        var refused = await StartAsync(member, "La domenica usa Marco Riva");
        var sent = await AnswerAsync(member, refused, refused.GetProperty("gap").GetProperty("alternative").GetString()!);

        Assert.Equal(("notPossible", "done"), (StatusOf(refused), StatusOf(sent)));
        Assert.Equal(1, Assert.Single(await FlowsAsync(world.OrgId)).ActiveVersion);
        var asked = await TheirsAsync(world);
        Assert.Contains("La domenica usa Marco Riva", Assert.Single(SaidBy(asked, "casazen")));
        await Factory.WithDbAsync(async db => Assert.True(await db.InAppNotifications.IgnoreQueryFilters().AnyAsync(notice => notice.UserId == world.OwnerId && notice.Type == AgentNotificationTypes.ChangeRequested && notice.EntityId == IdOf(asked))));

        var proposal = await AnswerAsync(owner, asked, "yes");
        Assert.Equal(("proposal", BuilderWorld.CleaningName), (StatusOf(proposal), proposal.GetProperty("proposal").GetProperty("name").GetString()));
    }

    private async Task<JsonElement> TheirsAsync(BuilderWorld world)
    {
        var id = Guid.Empty;
        await Factory.WithDbAsync(async db => id = await db.AgentRequests.IgnoreQueryFilters().Where(request => request.UserId == world.OwnerId).Select(request => request.Id).SingleAsync());
        return Shown(await ReadAsync(await Client(world.OwnerId).GetAsync($"{Url}/{id}")));
    }

    private async Task<List<Routine>> RoutinesAsync(Guid orgId)
    {
        List<Routine> rows = [];
        await Factory.WithDbAsync(async db => rows = await db.Routines.IgnoreQueryFilters().AsNoTracking().Where(routine => routine.OrgId == orgId).ToListAsync());
        return rows;
    }
}
