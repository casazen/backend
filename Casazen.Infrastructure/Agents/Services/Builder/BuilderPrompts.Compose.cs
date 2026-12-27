using System.Text;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Services;
using Casazen.Infrastructure.Routines.Services;

namespace Casazen.Infrastructure.Agents.Services.Builder;

internal static partial class BuilderPrompts
{
    private const string ComposeRules =
        """


        Write the simplest flow that does what the person wants, or say why it is not needed. Leave out every member that has nothing to say.
        name: two to five words. goal: the result the person wants, in one sentence. words: what the flow does, in one or two sentences, with everything you decided by yourself.
        houses: the references of the houses it works on, left out for all of them. maxAmount: only if the person said how much it may spend.
        starts: kind "event" with one of the starts below, kind "schedule" with time HH:mm and days from 1 (Monday) to 7, none for every day, or kind "request" when a person starts it.
        checks: what must be true when the work is over, from the checks below. deadline: only when the work must be over some minutes before the next arrival, the check-in or the check-out.
        ask: the functions the person wants to be asked about every time, only if they said so.
        steps: key in small letters and dashes; title, what the step does in a few words; after, the keys of the steps before it; when, only to run it in one case: a check, "deadline.at_risk", or "step.KEY.OUTCOME" with the outcome of another step (ok, rejected, failed, skipped), with "not:" in front for the opposite.
        message of a confirm step: the question for the person, in one sentence.
        input: for an agent, a script, a webhook or a browser step, the keys of the steps whose result it uses.
        spends: true for a webhook or browser step that orders, buys, pays or sends something that cannot be taken back.
        Use only the names written here. If something the person wants cannot be done with them, do not pretend: put it in cannot, with the nearest complete request that can be done, in the words of the person, and in function the name the missing function would have, like "area.verb". If only a detail is left out, make the flow and say it in words.
        Paying, refunding, cancelling, deleting, sending guests to the police, approving identities and sending invoices always wait for the yes of a person: put a confirm step before them, and never promise that they happen by themselves.
        """;

    private const string AgentRules =
        """

        An agent needs in "why" the decision that only somebody who understands a text, a photo or a new situation can take. "It is safer" or "it is smarter" is not a reason. When the steps are always the same there is no agent. No more than three agents, each with one clear job and only the functions it needs.
        message of an agent: its task, in one to three sentences, with every detail and exception the person gave. An agent never sees names: if it has to prefer or avoid somebody, a script before it returns the reference and message says how to use it.
        """;

    private const string FlowsRules =
        """

        First compare the request with "flows":
        - relation "covers": one of them already does all of it. Give flow, and in before what it does today. Nothing else.
        - relation "change": one of them does the same job and must work in another way, or do more. Give flow; before: what it does today; after: what it will do, both in one short sentence. Then the whole flow as it will be, with only key and keep true for a step that stays as it is and without starts, checks, deadline, houses and ask when they stay as they are.
        - relation "conflict": the new flow and one of them would do two opposite or double things on the same case, at the same time, and it is not a change of it. Give flow, the new flow and in question.text who should do it.
        - relation "none": everything else. Another purpose or another moment is another flow.
        """;

    private const string ScriptRules =
        """
        A script is one JavaScript function body: no network, files, timers or imports, only the functions of CasaZen, called like casazen.group.functionName(input). They give their output at once, an object with only the members after «gives»; one with ? may be missing. async, await and promises do not exist here.
        It receives input: { case: { type, id, propertyId, bookingId, serviceRequestId }, now, deadline, steps: { KEY: output } } and returns an object with what the next steps need.
        The hour is input.now: new Date() and Date.now() always give that one, and Math.random() always the same numbers, because after a yes the script starts again.
        When this time there is nothing to do, for example because the case is not one the person spoke of, return { nothingToDo: true } and give when "step.KEY.ok" to the next step, and to every step after it that must not run either. A condition on data never needs an agent.
        Write short, clear code. explanation: what it does in one simple sentence for the person.
        For a real house, supplier or colleague write its reference in quotes ("supplier_1"). Never write names, contacts, web addresses or passwords.
        """;

    private const string ReadyRules =
        """
        CasaZen tried them on many cases. When one does what the person wants, or almost, start from it: its key in ready. A step that stays as it is there: only its key and keep true. A kept step can have a new message. Leave out what stays as it is.
        """;

    public static string Compose(BuilderContext context, BuilderFocus focus, bool mayAsk, bool hasFlows)
    {
        var abilities = context.Abilities;
        var text = new StringBuilder(Who).Append(ComposeRules);
        if (abilities.Kinds.Contains(AgentStepKind.Agent))
            text.Append(AgentRules);
        text.Append("\nChoose for every step the first kind of this list that can do it:\n").AppendJoin('\n', KindLines(abilities, focus));
        if (hasFlows)
            text.Append(FlowsRules);
        text.Append(PlaceText(context.State.Place));
        text.Append(mayAsk
            ? "\nquestion: only if two flows really different would come out of two answers, one single thing. Otherwise decide, and say it in words. With a question, leave out everything else."
            : hasFlows
                ? "\nDo not use question, except with a conflict: decide by yourself and say it in words."
                : "\nDo not use question: decide by yourself and say it in words.");

        text.Starts(abilities, withOffset: true);
        if (abilities.TakesCalls)
            text.Append("\nwebhook: another service of the person calls CasaZen. Only if they want this, with the names of the plain values it sends in fields, like \"bookingId\". Steps read them with \"@webhook\" in input. Say in words that the address and the key are in the page of the flow.");
        text.Section("Checks").AppendJoin(", ", abilities.Vocabulary.Checks.Append(AgentFlowPlanner.StepsCompletedCheck).Order(StringComparer.Ordinal));
        return text.Workers(abilities, focus).Cards(focus).ReadyFlows(abilities, focus).Functions(abilities, focus).OtherKinds(context, focus).Trade(abilities, focus).Habits(abilities, focus).ToString();
    }

    private static string PlaceText(AgentRequestPlace place) => place switch
    {
        { Separate: true } => "\nThe person already chose a flow of its own: use only the relation \"none\".",
        { Intent: AgentRequestIntents.Edit } => OpenedFlow,
        { Intent: AgentRequestIntents.AddStep } => OpenedFlow + " They want one more step.",
        { Intent: AgentRequestIntents.AddAgent } => OpenedFlow + " They want an agent to work after what is there. If a check or a simpler step is enough, use that and say so in words.",
        _ => string.Empty,
    };

    private const string OpenedFlow = "\nThe person opened the flow of \"place\" and is changing that one: the relation is \"change\" and the flow is that one, unless it already does it.";

    private static StringBuilder Workers(this StringBuilder text, BuilderAbilities abilities, BuilderFocus focus)
    {
        if (focus.Specialists.Count == 0)
            return abilities.Skills.Count == 0 || abilities.Specialists.Count > 0 ? text : text.Section("Skills of the agents").AppendJoin('\n', abilities.Skills.Select(skill => $"- {skill.Name}: {FirstLine(skill.Instructions)}"));

        text.Section("Who can work").Append("When an agent is needed take one of these: its name as agentName, its skills and, of its functions, only the ones of the job.\n")
            .AppendJoin('\n', focus.Specialists.Select(specialist =>
                $"- {specialist.Name.It}: {specialist.Mission.En} skills: {string.Join(", ", specialist.Skills)}; functions: {string.Join(", ", specialist.Tools.Where(focus.Describes))}"));
        var others = abilities.Specialists.Except(focus.Specialists).ToList();
        return others.Count == 0 ? text : text.Append("\nOthers: ").AppendJoin("; ", others.Select(specialist => $"{specialist.Name.It} ({string.Join(", ", specialist.Skills)})"));
    }

    private static StringBuilder Cards(this StringBuilder text, BuilderFocus focus) =>
        focus.Cards.Count == 0 ? text : text.Section(CardsTitle).Append(CardsRule).AppendJoin('\n', focus.Cards.Select(card => card.ForTheModel(withQuestion: false)));

    private static StringBuilder ReadyFlows(this StringBuilder text, BuilderAbilities abilities, BuilderFocus focus)
    {
        if (focus.Ready.Count == 0)
            return text;

        return text.Section("Ready flows").Append(ReadyRules).Append('\n')
            .AppendJoin('\n', focus.Ready.Select(flow => BuilderFlowText.Compact(new
            {
                ready = flow.Key,
                flow.Name,
                flow.Description,
                goal = flow.Definition.Goal,
                starts = flow.Definition.Triggers,
                steps = BuilderFlowText.Steps(flow.Definition, null),

                // A ready flow of the list is written over as it is. The others are there to be adapted, which nobody can do without reading them.
                scripts = flow.Scripts.Select(script => new { key = script.StepKey, script.Explanation, code = flow.IsForPeople || BuilderExperience.IdsIn(flow).Count > 0 ? null : script.Code }),
                routines = flow.Routines.Count == 0 ? null : flow.Routines.Select(draft => new { key = draft.StepKey, routine = RoutineProposalPrompt.AsWritten(draft.Routine) }),
                flow.Definition.Ask,
            })));
    }

    private static StringBuilder Functions(this StringBuilder text, BuilderAbilities abilities, BuilderFocus focus)
    {
        text.Section("Functions").AppendJoin('\n', focus.Functions.Select(tool => FunctionLine(tool, focus.Scripts)));
        if (abilities.Tools.Count == 0)
            return text.Append("none");

        var others = abilities.Tools.Select(tool => tool.Name).Where(name => !focus.Describes(name)).ToList();
        return others.Count == 0
            ? text
            : text.Append(focus.Functions.Count > 0 ? "\n" : string.Empty).Append("Others, by area, only if the job needs them: CasaZen describes the ones you use, and you can correct the flow. ").Append(ByArea(others));
    }

    private static IEnumerable<(AgentStepKind Kind, List<AgentStepTarget> Targets)> TargetsOf(BuilderAbilities abilities, BuilderFocus focus) =>
        abilities.Targets
            .Select(list => (list.Key, Targets: list.Value.Where(target => focus.Pays || list.Key != AgentStepKind.Builtin || target.Target != AgentBuiltinKeys.SupplierPayment).ToList()))
            .Where(list => list.Targets.Count > 0);

    private static StringBuilder OtherKinds(this StringBuilder text, BuilderContext context, BuilderFocus focus)
    {
        foreach (var (kind, targets) in TargetsOf(context.Abilities, focus))
            text.Section($"Targets of a {NameOf(kind)} step").AppendJoin('\n', targets.Select(target => $"- {target.Target}: {target.Meaning}"));
        if (focus.Scripts)
            text.Section("Scripts").Append(ScriptRules);
        if (focus.Routines && context.Abilities.Routine is { } routine)
        {
            text.Section("Routines").Append(RoutineProposalPrompt.Describe(routine));
            if (context.Refs.Routines.Count > 0)
                text.Append("\nRoutines that are there already (existingRoutine):\n").AppendJoin('\n', context.Refs.Routines.Select(item => $"- {item.Key}: {item.Value.Name} ({item.Value.Event})"));
        }

        return text;
    }

    // A ready flow already has its steps in the right order.
    private static StringBuilder Trade(this StringBuilder text, BuilderAbilities abilities, BuilderFocus focus) =>
        abilities.HasSkill && focus.Ready.Count == 0 && BuilderTrade.LineFor(focus.Functions.Select(tool => tool.Name)) is { } line ? text.Append("\n\n").Append(line) : text;

    private static StringBuilder Habits(this StringBuilder text, BuilderAbilities abilities, BuilderFocus focus)
    {
        var hints = abilities.Learned.Count == 0 && abilities.Lowered.Count == 0
            ? []
            : BuilderHints.For(abilities.Learned, focus.Functions.Select(tool => tool.Name), abilities.Lowered, name => abilities.Find(name) is not null, abilities.Rules.DefaultMaxAmount);
        return hints.Count == 0 ? text : text.Section("How the last flows of this organization were corrected").Append("Their words of now come first.\n- ").AppendJoin("\n- ", hints);
    }

    private static IEnumerable<string> KindLines(BuilderAbilities abilities, BuilderFocus focus)
    {
        const string RoutineText = "routine: a message, a task, an alert, a request of cleaning or of review around a stay. ";
        var number = 1;
        foreach (var (kind, meaning) in new (AgentStepKind Kind, string Meaning)[]
                 {
                     (AgentStepKind.Routine, RoutineText + (focus.Routines
                         ? (abilities.RoutineAmongSteps ? "A routine that is enough by itself is the only step of the flow" : "It is always the only step of the flow") + ", with no starts and no checks. Fill routine, or existingRoutine."
                         : "When it is enough write only that step, with key and kind: CasaZen then tells you how to fill it.")),
                     (AgentStepKind.Check, "check: looks at one or more of the checks below and stops, or sends the work back with onReject. Put them in checks."),
                     (AgentStepKind.Script, "script: steps that are always the same, with rules that can be written: choosing the first free supplier, counting, comparing dates, preparing an order. Fill code and explanation."),
                     (AgentStepKind.Webhook, "webhook: calls another service of the person. target: one of the list below."),
                     (AgentStepKind.Browser, "browser: works on a web site the person has access to. target: one of the list below."),
                     (AgentStepKind.Builtin, "builtin: a job CasaZen already does by itself. target: one of the list below."),
                     (AgentStepKind.Confirm, "confirm: asks the person before going on. It is also how a flow tells them something: a script returns it in summary, as a text in their language, and the confirm has its key in input and when \"step.KEY.ok\"."),
                     (AgentStepKind.Agent, "agent: somebody has to understand a text or a photo, or decide in a situation that is never the same. Fill tools, skills, agentName, message and why."),
                 })
        {
            if (abilities.Kinds.Contains(kind) && (kind != AgentStepKind.Builtin || TargetsOf(abilities, focus).Any(list => list.Kind == kind)))
                yield return $"{number++}. {meaning}";
        }
    }

    public static long TokensOf(AgentToolDescriptor tool) => AiTokenEstimator.Estimate(FunctionLine(tool, withScripts: true));

    private static string FunctionLine(AgentToolDescriptor tool, bool withScripts)
    {
        var effect = tool.Effect switch
        {
            AgentToolEffect.Read => "reads",
            AgentToolEffect.ExternalSend => "sends outside",
            AgentToolEffect.SensitiveWrite => "always asks the person",
            _ => tool.Confirmation == AgentConfirmation.Always ? "always asks the person" : "writes",
        };
        return withScripts
            ? $"- {tool.Name} ({effect}): {tool.Description} casazen.{AgentScriptFunctions.ToJavaScript(tool.Name)}({OutlineOf(tool)}){(tool.Gives is { } gives ? $" gives {gives}" : string.Empty)}"
            : $"- {tool.Name} ({effect}): {tool.Description}";
    }

    private static string OutlineOf(AgentToolDescriptor tool) => AgentJsonSchema.Parse(tool.InputSchema).Outline();
}
