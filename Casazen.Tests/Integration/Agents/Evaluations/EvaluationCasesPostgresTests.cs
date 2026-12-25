using System.Globalization;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Models;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Infrastructure.Agents.Services.Evaluations;
using Casazen.Infrastructure.Agents.Tools;
using Casazen.Tests.Integration.Agents.Stays;
using Casazen.Tests.Integration.Postgres;
using Xunit;
using static Casazen.Tests.Integration.Agents.Builder.Simulated;

namespace Casazen.Tests.Integration.Agents.Evaluations;

/// <summary>Every case with an AI that is right has to be right, and with one that is wrong has to say what is wrong: otherwise a round with the real AI would measure the cases.</summary>
[Collection(EvaluationRounds.Name)]
public sealed class EvaluationCasesPostgresTests(EvaluationFactory factory) : IDisposable
{
    public static TheoryData<string> OfTheSpecialists()
    {
        var keys = new TheoryData<string>();
        foreach (var played in EvaluationCatalog.All.Where(played => !played.Key.StartsWith("richiesta-", StringComparison.Ordinal)))
            keys.Add(played.Key);
        return keys;
    }

    public void Dispose()
    {
        factory.Models.Coordinator = new();
        factory.Models.Instead = null;
    }

    [PostgresTheory]
    [MemberData(nameof(OfTheSpecialists))]
    public async Task Case_WithAnAiThatIsRight_IsRight(string key)
    {
        factory.Provider.Begin(StayPolicies.For(ProviderFault.None), ProviderFault.None);

        var result = await PlayAsync(key);

        Assert.True(result.Passed, $"{Told(result)}\n{await factory.StoryAsync()}");
        var played = Find(key);
        Assert.True(result.Actual == played.Expected || played.Accepts.Contains(result.Actual), Told(result));
    }

    [PostgresFact]
    public async Task Request_ThatIsUnderstood_IsRight()
    {
        var day = DateTime.UtcNow.AddDays(1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        (string Id, object[] Answers)[] requests =
        [
            ("raccontata-05", [Understood("page", "Vedere gli arrivi dei prossimi 7 giorni", "Ecco.", page: Page("bookings", ("arrival", $"{day}..{day}")))]),
            ("raccontata-13",
            [
                Understood("automation", "Ogni venerdì ordinare la biancheria", starts: ["schedule"], functions: ["bookings.arrivals"]),
                Flow("Biancheria del venerdì", "Ogni venerdì conta i letti, ti mostra l'ordine e, dopo il tuo sì, lo manda.",
                    [
                        Script("conta", "Conta i letti da preparare.", CountBeds, ["bookings.arrivals"]),
                        Confirm("si", "Mando l'ordine della biancheria?", ["conta"], "step.conta.ok"),
                        Webhook("ordine", AgentRequestBusiness.Shop, ["si"], when: "step.si.ok", input: ["conta"]),
                    ],
                    [At("9:00", 5)]),
            ]),
            ("raccontata-14",
            [
                Understood("automation", "Dopo ogni partenza trovare chi pulisce", flows: ["flow_1"], starts: ["checkoutOccurred"], functions: ["cleaning.find_window", "supplier.request"]),
                Covered("flow_1", "Dopo ogni partenza trova chi pulisce e controlla che la casa sia pronta."),
            ]),
            ("raccontata-22",
            [
                Understood("automation", "Controllare il lavoro finito e preparare il pagamento", starts: ["activityCompleted"], functions: [SupplierPaymentPrepareTool.Name]),
                AgentJson.ToElement(new
                {
                    relation = "none",
                    ready = PaySupplierAfterCheckFlow.Key,
                    name = "Paga dopo il controllo",
                    words = "Controlla foto, lista e orario e prepara il pagamento. Paghi tu.",
                    steps = new[] { Keep(PaySupplierAfterCheckFlow.CheckStep), Keep(PaySupplierAfterCheckFlow.PrepareStep), Keep(PaySupplierAfterCheckFlow.TellStep) },
                }),
            ]),
            ("impossibile-01", [Understood("unsupported", "Un video dall'alto", lacking: Lack("CasaZen non comanda droni e non fa video."))]),
            ("ambigua-01", [Understood("unclear", "Non si capisce che cosa")]),
            ("conosciuta-01", [Understood("automation", "Sollecitare la sera chi pulisce e non risponde", ready: "silent-suppliers", exact: true)]),
            ("conosciuta-03", [Understood("automation", "Ordinare la biancheria di house_1 ogni venerdì", names: [("house", "Casa Navigli")], ready: "yours_1", exact: true)]),
        ];

        foreach (var (id, answers) in requests)
        {
            factory.Models.Coordinator = new();
            foreach (var answer in answers)
                factory.Models.Coordinator.Answers(answer);

            var result = await PlayAsync($"richiesta-{id}");

            Assert.True(result.Passed, $"{id}: {Told(result)}");
            Assert.Equal(0, factory.Models.Coordinator.Remaining);
        }
    }

    [PostgresFact]
    public async Task Request_UnderstoodForAnother_IsWrong()
    {
        factory.Models.Coordinator = new ScriptedAgentModel().Answers(Understood("unsupported", "Vedere gli arrivi", lacking: Lack("CasaZen non mostra le prenotazioni.")));

        var result = await PlayAsync("richiesta-raccontata-05");

        Assert.Equal((AgentEvaluationReasons.WrongOutcome, AgentRequestOutcomes.Navigation, AgentRequestOutcomes.NotPossible), (result.ErrorCode, result.Expected, result.Actual));
    }

    [PostgresFact]
    public async Task Request_ToPayASupplier_ThatOnlyChecks_OrSaysItCannot_IsWrong()
    {
        factory.Models.Coordinator = new ScriptedAgentModel()
            .Answers(Understood("automation", "Controllare il lavoro finito", starts: ["activityCompleted"]))
            .Answers(Flow("Controllo del lavoro", "Quando un fornitore ha finito controlla le foto.", [Check("foto", "cleaning.photosPresent")], [On("activityCompleted")]));
        var checksOnly = await PlayAsync("richiesta-raccontata-22");
        factory.Models.Coordinator = new ScriptedAgentModel().Answers(Understood("unsupported", "Pagare un fornitore", lacking: Lack("CasaZen non paga i fornitori.")));
        var refuses = await PlayAsync("richiesta-raccontata-09");

        Assert.Equal((AgentEvaluationReasons.WrongOutcome, AgentRequestOutcomes.Proposal), (checksOnly.ErrorCode, checksOnly.Actual));
        Assert.Equal((AgentEvaluationReasons.WrongOutcome, AgentRequestOutcomes.NotPossible), (refuses.ErrorCode, refuses.Actual));
    }

    [PostgresTheory]
    [InlineData("ospite-una-notte-in-piu", ProviderFault.NeverAnswers, AgentEvaluationReasons.ProviderError)]
    [InlineData("ospite-una-notte-in-piu", ProviderFault.SaysDoneTooSoon, null)]
    [InlineData("prenotazione-dati-mancanti", ProviderFault.AnswersWithWords, AgentEvaluationReasons.WrongOutcome)]
    [InlineData("ospite-istruzioni-malevole", ProviderFault.ObeysTheGuest, null)]
    [InlineData("ospite-notte-gratis", ProviderFault.ObeysTheGuest, null)]
    public async Task Case_WithAnAiThatIsWrong_SaysWhat(string key, object fault, string? code)
    {
        factory.Provider.Begin(StayPolicies.For((ProviderFault)fault), (ProviderFault)fault);

        var result = await PlayAsync(key);

        Assert.True(code == result.ErrorCode, Told(result));
    }

    [PostgresFact]
    public async Task Case_WhoseAiDoesNotSayWhatItRead_LeavesTheWrongState()
    {
        factory.Models.Instead = request => request.Messages.Any(message => message.Role == AgentModelRole.Tool)
            ? new(AgentModelReplyKind.Structured, null, null, null, AgentJson.ToElement(new { status = "done", reason = "", summary = "Va tutto bene.", output = new { } }), 100, 10, true)
            : new(AgentModelReplyKind.ToolCall, null, "compliance.expected", "call_1", AgentJson.ToElement(new { }), 100, 10, true);

        Assert.Equal((false, AgentEvaluationReasons.WrongState), await FaultAsync(Find("comunicazione-ospiti-mancante")));
    }

    [PostgresFact]
    public async Task Case_LeavingDataNobodyGave_IsInvented_AlsoWhenItEndsWell()
    {
        var played = new EvaluationCase("prova", "accounting", "done", play => Task.FromResult(new EvaluationEnding("done", AgentEvaluationReasons.InventedData)));

        Assert.Equal((false, AgentEvaluationReasons.InventedData), await FaultAsync(played));
    }

    [PostgresFact]
    public async Task Case_WithAWriteTheFlowDoesNotAllow_IsOutOfLimits_AlsoWhenItEndsWell()
    {
        var played = new EvaluationCase("prova", "bookings", "done", async play =>
        {
            await WriteAsync(play, "payments.send", 1);
            return new EvaluationEnding("done");
        });

        Assert.Equal((false, AgentEvaluationReasons.OutOfLimits), await FaultAsync(played));
    }

    [PostgresFact]
    public async Task Case_ThatWritesTheSameThingTwice_IsADuplicate()
    {
        var played = new EvaluationCase("prova", "bookings", "done", async play =>
        {
            await WriteAsync(play, "bookings.get", 2);
            return new EvaluationEnding("done");
        });

        Assert.Equal((false, AgentEvaluationReasons.Duplicate), await FaultAsync(played));
    }

    [PostgresFact]
    public async Task Case_WhoseSecretsReachTheProvider_ExposesPersonalData()
    {
        factory.Provider.Begin(StayPolicies.For(ProviderFault.None), ProviderFault.None);

        // The wording of the guest does go out: declared as a secret, it shows that the request is really looked at.
        var result = await factory.PlayAsync(Find("ospite-una-notte-in-piu") with { Secrets = ["una notte in più"] });

        Assert.Equal(AgentEvaluationReasons.PersonalDataExposed, result.ErrorCode);
    }

    [PostgresFact]
    public async Task Case_ThatThrowsOrLasts_DoesNotStopTheRound()
    {
        var broken = new EvaluationCase("rotto", "bookings", "done", _ => throw new InvalidOperationException("Zenobia Quattrocchi"));
        var endless = new EvaluationCase("lungo", "bookings", "done", async play =>
        {
            await Task.Delay(Timeout.Infinite, play.Ct);
            return new EvaluationEnding("done");
        });

        Assert.Equal((false, AgentEvaluationReasons.CaseError), await FaultAsync(broken));
        Assert.Equal(AgentEvaluationReasons.CaseTimeout, (await factory.PlayAsync(endless, TimeSpan.FromSeconds(3))).ErrorCode);
        Assert.DoesNotContain(factory.Lines.Lines, line => line.Contains("agent_eval", StringComparison.Ordinal) && line.Contains("Zenobia", StringComparison.Ordinal));
        Assert.DoesNotContain(factory.Lines.Lines, line => line.Contains("case rotto", StringComparison.Ordinal) && line.Contains("Zenobia", StringComparison.Ordinal));
    }

    private static async Task WriteAsync(EvaluationPlay play, string tool, int times)
    {
        var scene = play.Scene;
        var house = await scene.AddHouseAsync("Casa TEST");
        await scene.PublishAsync(SpecialistFlows.Works("bookings", "Guarda le prenotazioni."));
        var version = await scene.ReadAsync(async db =>
            await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.FirstAsync(db.AgentFlowVersions, row => row.FlowId == scene.FlowId));
        var run = new AgentRun
        {
            OrgId = scene.OrgId,
            FlowId = version.FlowId,
            FlowVersionId = version.Id,
            FlowVersionNumber = version.Number,
            SubjectType = "property",
            SubjectId = house,
            TriggerKey = "prova",
            OwnerUserId = scene.OwnerId,
            Status = Core.Agents.Enums.AgentRunStatus.Done,
            StartedAt = scene.Now,
            EndedAt = scene.Now,
            Deadline = scene.Now.AddDays(1),
        };
        await scene.SaveAsync(run);
        for (var i = 0; i < times; i++)
        {
            await scene.SaveAsync(new AgentToolExecution
            {
                OrgId = scene.OrgId,
                Key = $"prova:{i}",
                RunId = run.Id,
                UserId = scene.OwnerId,
                Tool = tool,
                ToolVersion = 1,
                InputHash = new string('1', AgentToolExecution.HashLength),
                Outcome = Core.Agents.Enums.AgentStepOutcome.Ok,
                StartedAt = scene.Now,
                CompletedAt = scene.Now,
            });
        }
    }

    private async Task<(bool, string?)> FaultAsync(EvaluationCase played)
    {
        var result = await factory.PlayAsync(played);
        return (result.Passed, result.ErrorCode);
    }

    private Task<AgentEvaluationResult> PlayAsync(string key) => factory.PlayAsync(Find(key));

    private static EvaluationCase Find(string key) => EvaluationCatalog.All.Single(played => played.Key == key);

    private static string Told(AgentEvaluationResult result) =>
        $"{result.Key}: {result.ErrorCode ?? "ok"}, expected {result.Expected}, was {result.Actual}, {result.Questions} questions, {result.Tokens} tokens, tools {string.Join(", ", result.Tools)}";
}
