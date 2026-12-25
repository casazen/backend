using System.Globalization;
using System.Text.RegularExpressions;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Improvement;
using Casazen.Core.Agents.Models;

namespace Casazen.Core.Agents;

/// <summary>The names a definition may use today: a flow that names anything else is not saved, so nobody can make a tool up.</summary>
public sealed record AgentFlowVocabulary(
    IReadOnlyCollection<string> Tools,
    IReadOnlyCollection<string> Checks,
    IReadOnlyCollection<string> Skills,
    IReadOnlyCollection<string> Events,
    IReadOnlyCollection<string> EventsWithOffset);

public sealed record AgentFlowProblem(string Code, string Path);

public static partial class AgentFlowDefinitionValidator
{
    public const int MaxSteps = 20;
    public const int MaxAgents = 3;
    public const int MaxToolsPerAgent = 12;
    public const int MaxGoalLength = 300;
    public const int MaxMessageLength = 500;
    public const int MaxNameLength = 80;
    public const int MaxTriggers = 5;
    public const int MaxChecks = 12;
    public const int MaxDeadlineMinutes = 60 * 24 * 60;
    public const int MaxOffsetHours = 24 * 365;
    public const int HighestStepLimit = 50;
    public const int HighestTokenLimit = 500_000;
    public const int HighestDecisionLimit = 20;
    public const int HighestRevisionLimit = 3;
    public const decimal HighestAmount = 100_000m;

    public static IReadOnlyList<AgentFlowProblem> Validate(AgentFlowDefinition definition, AgentFlowVocabulary vocabulary)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(vocabulary);

        var problems = new List<AgentFlowProblem>();
        void Add(string code, string path) => problems.Add(new AgentFlowProblem(code, path));

        if (definition.Schema != AgentFlowDefinition.CurrentSchema)
        {
            Add("definition.schema_unsupported", "schema");
            return problems;
        }

        CheckGoal(definition, vocabulary, Add);
        CheckTriggers(definition, vocabulary, Add);
        CheckSteps(definition, vocabulary, Add);
        CheckLoop(definition, Add);
        CheckLimits(definition.Limits, Add);
        CheckAsk(definition, vocabulary, Add);
        return problems;
    }

    private static void CheckGoal(AgentFlowDefinition definition, AgentFlowVocabulary vocabulary, Action<string, string> add)
    {
        if (definition.Goal is not { } goal || string.IsNullOrWhiteSpace(goal.Text))
        {
            add("goal.missing", "goal.text");
            return;
        }

        if (goal.Text.Length > MaxGoalLength)
            add("goal.text_too_long", "goal.text");
        if (goal.Checks.Count > MaxChecks)
            add("goal.checks_too_many", "goal.checks");
        if (definition.UsesAi() && goal.Checks.Count == 0)
            add("goal.checks_missing", "goal.checks");
        for (var i = 0; i < goal.Checks.Count; i++)
        {
            if (goal.Checks[i] != AgentFlowPlanner.StepsCompletedCheck && !vocabulary.Checks.Contains(goal.Checks[i]))
                add("goal.check_unknown", At("goal.checks", i));
        }

        if (goal.Deadline is { } deadline
            && (!AgentDeadlineAnchors.All.Contains(deadline.Before) || deadline.Minutes is < 0 or > MaxDeadlineMinutes))
            add("goal.deadline_invalid", "goal.deadline");
    }

    private static void CheckTriggers(AgentFlowDefinition definition, AgentFlowVocabulary vocabulary, Action<string, string> add)
    {
        if (definition.Triggers.Count > MaxTriggers)
            add("triggers.too_many", "triggers");
        if (definition.Triggers.Distinct(TriggerComparer.Instance).Count() != definition.Triggers.Count)
            add("trigger.duplicate", "triggers");

        for (var i = 0; i < definition.Triggers.Count; i++)
        {
            var trigger = definition.Triggers[i];
            var path = At("triggers", i);
            switch (trigger.Kind)
            {
                case AgentTriggerKind.Event when trigger.Event is null || !vocabulary.Events.Contains(trigger.Event):
                    add("trigger.event_unknown", $"{path}.event");
                    break;
                case AgentTriggerKind.Event when vocabulary.EventsWithOffset.Contains(trigger.Event!) != trigger.OffsetHours.HasValue
                                                 || trigger.OffsetHours is < 0 or > MaxOffsetHours:
                    add("trigger.offset_invalid", $"{path}.offsetHours");
                    break;
                case AgentTriggerKind.Schedule when !TryParseTime(trigger.Time, out _):
                    add("trigger.time_invalid", $"{path}.time");
                    break;
                case AgentTriggerKind.Schedule when trigger.Days.Any(day => day is < 1 or > 7) || trigger.Days.Distinct().Count() != trigger.Days.Count:
                    add("trigger.days_invalid", $"{path}.days");
                    break;
                case AgentTriggerKind.Webhook when !AgentWebhookFields.AreValid(trigger.Fields):
                case not AgentTriggerKind.Webhook when trigger.Fields.Count > 0:
                    add("trigger.fields_invalid", $"{path}.fields");
                    break;
            }
        }
    }

    public static bool TryParseTime(string? text, out TimeOnly time) =>
        TimeOnly.TryParseExact(text, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out time);

    private static void CheckSteps(AgentFlowDefinition definition, AgentFlowVocabulary vocabulary, Action<string, string> add)
    {
        var steps = definition.Steps;
        if (steps.Count == 0)
        {
            add("steps.missing", "steps");
            return;
        }

        if (steps.Count > MaxSteps)
            add("steps.too_many", "steps");
        if (steps.Count(step => step.Kind == AgentStepKind.Agent) > MaxAgents)
            add("agents.too_many", "steps");

        var keys = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < steps.Count; i++)
        {
            var step = steps[i];
            var path = At("steps", i);
            if (!StepKey().IsMatch(step.Key))
                add("step.key_invalid", $"{path}.key");
            else if (!keys.Add(step.Key))
                add("step.key_duplicate", $"{path}.key");
        }

        for (var i = 0; i < steps.Count; i++)
            CheckStep(definition, steps[i], At("steps", i), vocabulary, add);

        if (HasCycle(steps))
            add("steps.cycle", "steps");
    }

    private static void CheckStep(AgentFlowDefinition definition, AgentFlowStep step, string path, AgentFlowVocabulary vocabulary, Action<string, string> add)
    {
        for (var i = 0; i < step.After.Count; i++)
        {
            if (step.After[i] == step.Key || definition.Find(step.After[i]) is null)
                add("step.after_unknown", At($"{path}.after", i));
        }

        if (step.When is { } when && !IsCondition(definition, when, vocabulary))
            add("step.when_unknown", $"{path}.when");
        if (step.Name is { } name && (Blank(name.It) || Blank(name.En) || name.It.Length > MaxNameLength || name.En.Length > MaxNameLength))
            add("step.name_invalid", $"{path}.name");
        if (step.AgentName is { Length: > MaxNameLength })
            add("step.agent_name_invalid", $"{path}.agentName");
        if (step.Message is { Length: > MaxMessageLength })
            add("step.message_too_long", $"{path}.message");
        if (step.OnReject is { } reject
            && (reject.Max is < 1 or > HighestRevisionLimit || reject.To == step.Key || definition.Find(reject.To) is null || !DependsOn(definition, step, reject.To)))
            add("step.on_reject_invalid", $"{path}.onReject");

        Unknown(step.Tools, vocabulary.Tools, "step.tool_unknown", $"{path}.tools", add);
        if (step.Tools.Count > MaxToolsPerAgent)
            add("step.tools_too_many", $"{path}.tools");

        if (step.Way is { } way && (step.Kind != AgentStepKind.Agent || !AgentWayGuard.IsWithin(way, step.Tools)))
            add("step.way_invalid", $"{path}.way");

        switch (step.Kind)
        {
            case AgentStepKind.Agent:
                if (step.Tools.Count == 0)
                    add("step.tools_missing", $"{path}.tools");
                Unknown(step.Skills, vocabulary.Skills, "step.skill_unknown", $"{path}.skills", add);
                break;
            case AgentStepKind.Check:
                if (step.Input.Count + step.Skills.Count == 0)
                    add("step.checks_missing", $"{path}.input");
                Unknown(step.Input, vocabulary.Checks, "step.check_unknown", $"{path}.input", add);
                Unknown(step.Skills, vocabulary.Checks, "step.check_unknown", $"{path}.skills", add);
                break;
            case AgentStepKind.Confirm when Blank(step.Message):
                add("step.message_missing", $"{path}.message");
                break;
            case AgentStepKind.Routine when Blank(step.Routine):
                add("step.routine_missing", $"{path}.routine");
                break;
            case AgentStepKind.Script when Blank(step.Script):
                add("step.script_missing", $"{path}.script");
                break;
            case AgentStepKind.Webhook or AgentStepKind.Browser or AgentStepKind.Builtin when Blank(step.Target):
                add("step.target_missing", $"{path}.target");
                break;
        }
    }

    private static void CheckLoop(AgentFlowDefinition definition, Action<string, string> add)
    {
        var loop = definition.Loop;
        if (loop is null)
        {
            if (definition.UsesAi())
                add("loop.missing", "loop");
            return;
        }

        var required = definition.UsesAi();
        Require(loop.Kind, AgentLoopRules.Kinds, "loop.kind_invalid", "loop.kind");
        Require(loop.OnTransientError, AgentLoopRules.OnTransientError, "loop.on_transient_error_invalid", "loop.onTransientError");
        Require(loop.OnFailure, AgentLoopRules.OnFailure, "loop.on_failure_invalid", "loop.onFailure");
        if ((required && loop.MaxAiDecisions is null) || loop.MaxAiDecisions is < 1 or > HighestDecisionLimit)
            add("loop.max_ai_decisions_invalid", "loop.maxAiDecisions");
        if ((required && loop.MaxRevisions is null) || loop.MaxRevisions is < 0 or > HighestRevisionLimit)
            add("loop.max_revisions_invalid", "loop.maxRevisions");

        void Require(string? value, IReadOnlyList<string> known, string code, string path)
        {
            if (value is null ? required : !known.Contains(value))
                add(code, path);
        }
    }

    private static void CheckLimits(AgentFlowLimits? limits, Action<string, string> add)
    {
        if (limits is null)
        {
            add("limits.missing", "limits");
            return;
        }

        if (limits.MaxSteps is < 1 or > HighestStepLimit)
            add("limits.max_steps_invalid", "limits.maxSteps");
        if (limits.MaxTokens is < 0 or > HighestTokenLimit)
            add("limits.max_tokens_invalid", "limits.maxTokens");
        if (limits.MaxAmount is < 0 or > HighestAmount)
            add("limits.max_amount_invalid", "limits.maxAmount");
        if (limits.Currency.Length != 3 || !limits.Currency.All(char.IsAsciiLetterUpper))
            add("limits.currency_invalid", "limits.currency");
    }

    private static void CheckAsk(AgentFlowDefinition definition, AgentFlowVocabulary vocabulary, Action<string, string> add)
    {
        if (definition.UsesAi() && definition.Ask.Count == 0)
            add("ask.missing", "ask");
        for (var i = 0; i < definition.Ask.Count; i++)
        {
            var code = definition.Ask[i];
            if (code is not (AgentReasons.ToolAmountOverLimit or AgentReasons.DeadlineAtRisk) && !vocabulary.Tools.Contains(code) && !vocabulary.Checks.Contains(code))
                add("ask.unknown", At("ask", i));
        }
    }

    private static bool IsCondition(AgentFlowDefinition definition, string when, AgentFlowVocabulary vocabulary)
    {
        var condition = AgentFlowCondition.Parse(when);
        return condition.StepKey is { } key
            ? definition.Find(key) is not null && condition.StepOutcome is not null
            : condition.Code == AgentReasons.DeadlineAtRisk || vocabulary.Checks.Contains(condition.Code);
    }

    private static bool DependsOn(AgentFlowDefinition definition, AgentFlowStep step, string key)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>(step.After);
        while (queue.TryDequeue(out var current))
        {
            if (current == key)
                return true;
            if (seen.Add(current) && definition.Find(current) is { } parent)
            {
                foreach (var next in parent.After)
                    queue.Enqueue(next);
            }
        }

        return false;
    }

    private static bool HasCycle(IReadOnlyList<AgentFlowStep> steps)
    {
        var done = new HashSet<string>(StringComparer.Ordinal);
        var left = steps.ToList();
        var known = steps.Select(step => step.Key).ToHashSet(StringComparer.Ordinal);
        while (left.Count > 0)
        {
            var ready = left.Where(step => step.After.All(key => done.Contains(key) || !known.Contains(key))).ToList();
            if (ready.Count == 0)
                return true;

            done.UnionWith(ready.Select(step => step.Key));
            left.RemoveAll(ready.Contains);
        }

        return false;
    }

    private static void Unknown(IReadOnlyList<string> names, IReadOnlyCollection<string> known, string code, string path, Action<string, string> add)
    {
        for (var i = 0; i < names.Count; i++)
        {
            if (!known.Contains(names[i]))
                add(code, At(path, i));
        }
    }

    private static bool Blank(string? text) => string.IsNullOrWhiteSpace(text);

    private static string At(string path, int index) => string.Create(CultureInfo.InvariantCulture, $"{path}[{index}]");

    [GeneratedRegex("^[a-z0-9][a-z0-9_-]{0,59}$", RegexOptions.CultureInvariant)]
    private static partial Regex StepKey();

    private sealed class TriggerComparer : IEqualityComparer<AgentFlowTrigger>
    {
        public static readonly TriggerComparer Instance = new();

        public bool Equals(AgentFlowTrigger? x, AgentFlowTrigger? y) => Key(x) == Key(y);

        public int GetHashCode(AgentFlowTrigger obj) => Key(obj).GetHashCode(StringComparison.Ordinal);

        private static string Key(AgentFlowTrigger? trigger) =>
            trigger is null ? string.Empty : $"{trigger.Kind}|{trigger.Event}|{trigger.OffsetHours}|{trigger.Time}|{string.Join(',', trigger.Days.Order())}";
    }
}
