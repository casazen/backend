using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Agents.Services;
using Casazen.Core.Features;
using Casazen.Infrastructure.Agents.Services.Checks;

namespace Casazen.Infrastructure.Agents.Services;

/// <summary>
/// Everything is scripts and controls in code. The agent only explains, when there is a problem, and the evening goes on without it. The yes at the end asks for another look: a report to
/// an authority is confirmed where it is confirmed today, never from here.
/// </summary>
public sealed class ReceiptsAndSubmissions : IAgentFlowTemplateSource
{
    public const string Key = "receipts-and-submissions";

    // The guests of today have arrived, and there is still time to put right what has to be sent today.
    public const string Evening = "21:00";

    public const string ExpectedStep = "elenco";
    public const string DownloadStep = "scarica";
    public const string MatchStep = "abbina";
    public const string CheckStep = "verifica";
    public const string ExplainStep = "spiega";
    public const string ConfirmStep = "conferma";
    public const string AgainStep = "ricontrolla";

    private const string Texts = "AgentTemplateReceiptsAndSubmissions";

    private const string ExpectedScript =
        """
        const list = casazen.compliance.expected({ limit: 1 });
        return {
          today: list.today,
          arrivals: list.arrivals,
          istatMonths: list.istatMonths,
          receiptsToDownload: list.receiptsToDownload,
        };
        """;

    private const string DownloadScript =
        """
        const total = { available: true, downloaded: 0, missing: 0, accountsRefused: 0, accountsSilent: 0 };

        let after = '';
        for (let round = 0; round < 40; round++) {
          let part;
          try {
            part = casazen.alloggiati.receipt.fetch({ after });
          } catch (error) {
            if (error.code !== 'tool.disabled') throw error;
            total.available = false;
            break;
          }
          total.available = part.available;
          total.downloaded += part.downloaded || 0;
          total.missing += part.missing || 0;
          total.accountsRefused = part.accountsRefused || 0;
          total.accountsSilent = Math.max(total.accountsSilent, part.accountsSilent || 0);
          if (!part.next) break;
          after = part.next;
        }

        const istat = casazen.istat.outcome.fetch({});
        return { receipts: total, istat: istat.counts };
        """;

    private const string MatchScript =
        """
        const filed = casazen.compliance.proof.attach({});
        const evening = casazen.compliance.reconcile({});
        return {
          receipts: filed.receipts,
          stays: filed.stays,
          arrivals: evening.arrivals,
          istatMonths: evening.istatMonths,
          problemsTotal: evening.problemsTotal,
          problems: evening.problems,
          summary: evening.summary,
        };
        """;

    private static readonly string[] MatchTools = ["compliance.proof.attach", "compliance.reconcile"];

    public AgentFlowTemplate Template { get; } = new(
        Key, ComplianceAgentTexts.Of(Texts), ComplianceAgentTexts.Of($"{Texts}Description"), [FeatureFlags.AgentEngine, FeatureFlags.AgentScripts, FeatureFlags.HostTaskAutomation]);

    public AgentFlowDefinition DefinitionOf(string language, decimal? maxAmount)
    {
        var specialist = AgentSpecialistCatalog.Find(AgentSpecialistKeys.Compliance)!;
        return new AgentFlowDefinition
        {
            Goal = new AgentFlowGoal
            {
                Text = ComplianceAgentTexts.Get($"{Texts}Goal", language),
                Checks = [ComplianceAccountedCheck.Name, AgentFlowPlanner.StepsCompletedCheck],
            },
            Triggers = [new AgentFlowTrigger { Kind = AgentTriggerKind.Schedule, Time = Evening }],
            Steps =
            [
                Script(ExpectedStep, "StepExpected"),
                Script(DownloadStep, "StepDownload") with { After = [ExpectedStep] },
                Script(MatchStep, "StepMatch") with { After = [DownloadStep] },
                new AgentFlowStep
                {
                    Key = CheckStep,
                    Kind = AgentStepKind.Check,
                    After = [MatchStep],
                    Name = Name("StepCheck"),
                    Input = [ComplianceProvenCheck.Name],
                },
                new AgentFlowStep
                {
                    Key = ExplainStep,
                    Kind = AgentStepKind.Agent,
                    After = [CheckStep],
                    When = $"step.{CheckStep}.rejected",
                    AgentName = AgentCatalogTexts.Get("AgentSpecialistCompliance", language),
                    Name = Name("StepExplain"),
                    Message = ComplianceAgentTexts.Get($"{Texts}TaskExplain", language),
                    Input = [MatchStep],
                    Skills = specialist.Skills,
                    Tools = specialist.Tools,
                },
                new AgentFlowStep
                {
                    Key = ConfirmStep,
                    Kind = AgentStepKind.Confirm,
                    After = [ExplainStep],
                    When = $"step.{CheckStep}.rejected",
                    Name = Name("StepConfirm"),
                    Message = ComplianceAgentTexts.Get($"{Texts}Question", language),
                    Input = [MatchStep, ExplainStep],
                },
                Script(AgainStep, "StepAgain") with { After = [ConfirmStep], When = $"step.{ConfirmStep}.ok" },
            ],
            Loop = new AgentFlowLoop { Kind = "scheduled", MaxAiDecisions = 6, MaxRevisions = 1, OnTransientError = AgentLoopRules.RetryOnce, OnFailure = AgentLoopRules.Continue },
            Limits = new AgentFlowLimits { MaxSteps = 20, MaxTokens = 40_000, MaxAmount = maxAmount },
            Ask = [AgentReasons.ToolAmountOverLimit],
        };
    }

    public IReadOnlyList<AgentScriptDraft> ScriptsOf(string language) =>
    [
        new(ExpectedStep, ExpectedScript, ComplianceAgentTexts.Get($"{Texts}ScriptExpected", language), ["compliance.expected"]),
        new(DownloadStep, DownloadScript, ComplianceAgentTexts.Get($"{Texts}ScriptDownload", language), ["alloggiati.receipt.fetch", "istat.outcome.fetch"]),
        new(MatchStep, MatchScript, ComplianceAgentTexts.Get($"{Texts}ScriptMatch", language), MatchTools),
        new(AgainStep, MatchScript, ComplianceAgentTexts.Get($"{Texts}ScriptMatch", language), MatchTools),
    ];

    private static AgentFlowStep Script(string key, string name) => new() { Key = key, Kind = AgentStepKind.Script, Script = key, Name = Name(name) };

    private static AgentFlowText Name(string name) => ComplianceAgentTexts.Of($"{Texts}{name}");
}
