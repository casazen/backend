using System.Globalization;
using System.Text.Json;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Agents.Portals;
using Casazen.Core.Regulatory;
using Casazen.Core.Regulatory.Contracts;
using Casazen.Infrastructure.Agents.Services.Portals;
using Casazen.Infrastructure.Agents.Tools;

namespace Casazen.Infrastructure.Agents.Services;

/// <summary>
/// The ISTAT report of the last month from the first house to the last: each one leaves by the way it has, one question for each way, then the receipts the sites already have, and what is
/// left goes to a person with its reason. No model decides anything here.
/// </summary>
public sealed class IstatMonthJob(IIstatMonths months, IAgentToolRunner runner, IAgentToolCatalog catalog, IAgentReachReader reaches, PortalAccessWait access) : IAgentBuiltinWork
{
    public const string Name = AgentBuiltinKeys.IstatMonth;

    private const int MostHandedOver = 100;

    private sealed record Ending(string Code, string? SiteReason);

    /// <summary>One call to a tool: the same one until it is finished, also after an answer, an access or a restart.</summary>
    private sealed record Work(string Tool, JsonElement Input, IReadOnlyList<Guid> Houses, string? Portal);

    private sealed record Notes
    {
        public DateOnly Month { get; init; }

        public Work? Current { get; set; }

        /// <summary>The houses whose month was not proven yet at the last look.</summary>
        public HashSet<Guid>? Open { get; set; }

        public PortalAsked? Asked { get; set; }

        /// <summary>The site did not answer once already.</summary>
        public bool Retried { get; set; }

        /// <summary>House and way: nobody goes twice the same way.</summary>
        public HashSet<string> Tried { get; init; } = new(StringComparer.Ordinal);

        /// <summary>Asked again because its stays changed after the question.</summary>
        public HashSet<Guid> Renewed { get; init; } = [];

        public HashSet<Guid> Looked { get; init; } = [];

        public HashSet<Guid> Left { get; init; } = [];

        public HashSet<Guid> Sent { get; init; } = [];

        public Dictionary<Guid, Ending> Ended { get; init; } = [];
    }

    public string Target => Name;

    public string Meaning =>
        "sends the ISTAT report of the last closed month, house by house: straight to the region where it can, else on the site of the region the client connected, else it leaves the numbers and "
        + "what to do to a person. It asks before each sending, reads the receipts and never sends a month twice";

    public IReadOnlyList<string> Tools { get; } = [IstatMonthDesk.SendTool, IstatMonthDesk.ReceiptTool, IstatMonthDesk.HandOverTool];

    public async Task<AgentStepResult> ExecuteAsync(AgentStepContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (await reaches.ReachAsync(context.OrgId, context.UserId, ct) is not { } reach)
            return AgentStepResult.ToPerson(AgentReasons.OwnerNoAccess);

        var houses = AgentHouses.Among(AgentHouses.Among(context.Limits.PropertyIds, reach.PropertyIds), context.Subject.PropertyId is { } one ? [one] : null);
        var notes = AgentJson.Read<Notes>(context.Memory.Note) ?? new Notes { Month = months.LastMonth };
        if (context.DryRun)
            return await TryAsync(context, notes, houses, ct);

        var result = await GoOnAsync(context, notes, houses, ct);
        context.Memory.Note = AgentJson.Serialize(notes);
        return result;
    }

    private async Task<AgentStepResult> GoOnAsync(AgentStepContext context, Notes notes, IReadOnlyList<Guid>? houses, CancellationToken ct)
    {
        if (notes.Current is { } asked && context.Answer is { Option: AgentAnswerOptions.Reject or AgentAnswerOptions.Expired } no)
        {
            // Nobody opened the site, or nobody said yes: nothing left, and somebody has to know.
            var ending = no.Kind == AgentWaitKind.Confirmation ? new Ending(IstatMonthCodes.Declined, null) : new Ending(IstatMonthCodes.SiteStopped, no.Code);
            GiveUp(notes, asked, ending);
            return Again(ending.Code, asked);
        }

        if (IsOver(notes) && notes.Current is { } late && late.Tool != IstatMonthDesk.HandOverTool)
        {
            notes.Open ??= [.. late.Houses];
            (notes.Current, notes.Asked, notes.Retried) = (null, null, false);
            return Again(IstatMonthCodes.MonthOver, late);
        }

        if (notes is { Current: { } waited, Asked: { } site })
        {
            if (await access.AfterAsync(context, site, ct) is { } waiting)
                return About(waiting, waited);
            notes.Asked = null;
        }

        var plans = await PlansAsync(context.OrgId, notes, houses, ct);
        if ((notes.Current ??= Next(notes, plans)) is not { } work)
            return Finished(notes, plans);

        var result = await RunAsync(context, work, ct);
        switch (result.Outcome)
        {
            case AgentStepOutcome.NeedsConfirmation:
                return About(AgentStepResult.Suspend(AgentToolInput.ConfirmationWait(catalog.Find(work.Tool)!.Descriptor, work.Input, result), AgentStepOutcome.NeedsConfirmation), work) with
                {
                    Facts = FactsOf(result),
                };

            case AgentStepOutcome.Ok:
                var remaining = Learn(notes, work, plans, result.Output);
                notes.Retried = false;
                if (!remaining)
                    notes.Current = null;
                return Again(result.ReasonCode, work) with { Evidence = result.Evidence ?? [] };

            // The same action started twice with other numbers in between: with its own key it asks for what is there now.
            case AgentStepOutcome.Rejected when result.ReasonCode is IstatMonthCodes.Changed or AgentReasons.ToolKeyReused:
                foreach (var house in work.Houses.Where(house => !notes.Renewed.Add(house)))
                    notes.Ended[house] = new Ending(IstatMonthCodes.Changed, null);
                notes.Current = null;
                return Again(IstatMonthCodes.Changed, work);

            case AgentStepOutcome.Rejected:
                return About(AgentStepResult.ToPerson(result.ReasonCode), work);

            default:
                return await StoppedAsync(context, notes, work, plans, result, ct);
        }
    }

    private async Task<AgentStepResult> StoppedAsync(AgentStepContext context, Notes notes, Work work, IReadOnlyList<IstatMonthPlan> plans, AgentToolResult result, CancellationToken ct)
    {
        // The houses done before the stop are done.
        Learn(notes, work, plans, result.Output, stoppedByAccess: true);
        if (PortalAccessWait.IsNeededFor(result.ReasonCode) && ConnectionOf(result.Output) is { } connection)
        {
            notes.Asked = new PortalAsked(connection, FactsOf(result));
            return About(await access.OpenAsync(context, notes.Asked, result.ReasonCode, ct), work);
        }

        if (!notes.Retried)
        {
            notes.Retried = true;
            return About(AgentStepResult.Fail(result.ReasonCode, transient: true), work);
        }

        if (work.Tool == IstatMonthDesk.HandOverTool)
            return About(AgentStepResult.ToPerson(result.ReasonCode), work);

        GiveUp(notes, work, new Ending(IstatMonthCodes.SiteStopped, result.ReasonCode));
        return Again(IstatMonthCodes.SiteStopped, work);
    }

    // A person may answer when another month is already over: CasaZen sends only the last one.
    private bool IsOver(Notes notes) => notes.Month < months.LastMonth;

    private async Task<IReadOnlyList<IstatMonthPlan>> PlansAsync(Guid orgId, Notes notes, IReadOnlyList<Guid>? houses, CancellationToken ct)
    {
        if (IsOver(notes))
            return await months.PlanAsync(orgId, notes.Month, AgentHouses.Among(houses, notes.Open ?? []), ct);

        var plans = await months.PlanAsync(orgId, notes.Month, houses, ct);
        notes.Open = [.. plans.Where(plan => plan.Route != IstatRoute.None || plan.Code == IstatMonthCodes.Sending).Select(plan => plan.PropertyId)];
        return plans;
    }

    private static Work? Next(Notes notes, IReadOnlyList<IstatMonthPlan> plans)
    {
        var month = notes.Month.ToString("yyyy-MM", CultureInfo.InvariantCulture);
        var open = plans.Where(plan => plan.Route != IstatRoute.None && !notes.Left.Contains(plan.PropertyId)).ToList();

        var toSend = open.Where(plan => plan.Route is IstatRoute.Direct or IstatRoute.Site && !notes.Ended.ContainsKey(plan.PropertyId) && !notes.Tried.Contains(WayOf(plan.PropertyId, plan.Route)))
            .GroupBy(plan => (plan.Route, Portal: PortalOf(plan, plan.Route))).OrderBy(group => group.Key.Route).ThenBy(group => group.Key.Portal, StringComparer.Ordinal).FirstOrDefault();
        if (toSend is not null)
        {
            var group = toSend.Take(IstatMonthDesk.MostAtOnce).ToList();
            var ids = group.Select(plan => plan.PropertyId).Order().ToList();
            return new Work(
                IstatMonthDesk.SendTool, AgentJson.ToElement(new { month, route = toSend.Key.Route, propertyIds = ids, seal = IstatMonthDesk.SealOf(group) }), ids, toSend.Key.Portal);
        }

        var toRead = open.Where(plan => plan.CanReadReceipt && !notes.Looked.Contains(plan.PropertyId))
            .GroupBy(plan => plan.Site?.PortalKey).OrderBy(group => group.Key, StringComparer.Ordinal).FirstOrDefault();
        if (toRead is not null)
        {
            var ids = toRead.Take(IstatMonthDesk.MostAtOnce).Select(plan => plan.PropertyId).Order().ToList();
            return new Work(IstatMonthDesk.ReceiptTool, AgentJson.ToElement(new { month, propertyIds = ids }), ids, toRead.Key);
        }

        var toLeave = open.GroupBy(plan => notes.Ended.GetValueOrDefault(plan.PropertyId)).FirstOrDefault();
        if (toLeave is null)
            return null;

        var left = toLeave.Take(MostHandedOver).Select(plan => plan.PropertyId).Order().ToList();
        return new Work(IstatMonthDesk.HandOverTool, AgentJson.ToElement(new { month, propertyIds = left, reason = toLeave.Key?.Code, siteReason = toLeave.Key?.SiteReason }), left, null);
    }

    /// <summary>What the call says of each house. True when some are still to do with the same yes.</summary>
    private static bool Learn(Notes notes, Work work, IReadOnlyList<IstatMonthPlan> plans, JsonElement? output, bool stoppedByAccess = false)
    {
        if (work.Tool == IstatMonthDesk.HandOverTool)
        {
            if (!stoppedByAccess)
                notes.Left.UnionWith(work.Houses);
            return false;
        }

        var answer = output is { ValueKind: JsonValueKind.Object } value ? value.Deserialize<ToolAnswer>(AgentJson.Options) : null;
        foreach (var result in answer?.Results ?? [])
        {
            if (result.Code is IstatMonthCodes.Sent or IstatMonthCodes.Proven)
                notes.Sent.Add(result.PropertyId);
            if (work.Tool == IstatMonthDesk.ReceiptTool)
            {
                notes.Looked.Add(result.PropertyId);
                continue;
            }

            if (stoppedByAccess && result.Code == IstatMonthCodes.SiteStopped)
                continue;
            if (result.Code == IstatMonthCodes.Changed && notes.Renewed.Add(result.PropertyId))
                continue;
            notes.Tried.Add(WayOf(result.PropertyId, answer!.Route));
            if (result.Code == IstatMonthCodes.Changed)
                notes.Ended[result.PropertyId] = new Ending(IstatMonthCodes.Changed, null);
        }

        if (stoppedByAccess)
            return true;
        if (answer is { Stopped: true })
        {
            // The site said no or is no longer the one CasaZen knows: no other house goes there today.
            foreach (var plan in plans.Where(plan => plan.Route == IstatRoute.Site && PortalOf(plan, plan.Route) == work.Portal && !notes.Sent.Contains(plan.PropertyId)))
                notes.Ended.TryAdd(plan.PropertyId, new Ending(IstatMonthCodes.SiteStopped, answer.SiteReason));
            return false;
        }

        if (answer is { Remaining: > 0 })
            return true;
        if (work.Tool == IstatMonthDesk.ReceiptTool)
            notes.Looked.UnionWith(work.Houses);
        return false;
    }

    private static void GiveUp(Notes notes, Work work, Ending ending)
    {
        switch (work.Tool)
        {
            case IstatMonthDesk.SendTool:
                foreach (var house in work.Houses.Where(house => !notes.Sent.Contains(house)))
                    notes.Ended.TryAdd(house, ending);
                break;
            case IstatMonthDesk.ReceiptTool:
                notes.Looked.UnionWith(work.Houses);
                break;
            default:
                notes.Left.UnionWith(work.Houses);
                break;
        }

        (notes.Current, notes.Asked, notes.Retried) = (null, null, false);
    }

    private AgentStepResult Finished(Notes notes, IReadOnlyList<IstatMonthPlan> plans)
    {
        var (open, sending) = (plans.Count(plan => plan.Route != IstatRoute.None), plans.Count(plan => plan.Code == IstatMonthCodes.Sending));
        var code = open > 0 ? IstatMonthCodes.Left
            : sending > 0 ? IstatMonthCodes.Sending
            : plans.Count == 0 && IsOver(notes) ? IstatMonthCodes.MonthOver
            : IstatMonthCodes.Proven;
        return AgentStepResult.Done(code, AgentJson.ToElement(new
        {
            month = notes.Month.ToString("yyyy-MM", CultureInfo.InvariantCulture),
            sent = notes.Sent.Count,
            left = open,
            sending,
            proven = plans.Count - open - sending,
        })) with
        { Evidence = open > 0 ? [IstatMonthDesk.FileOf(notes.Month)] : [] };
    }

    // A trial asks nobody and finds no receipt: it goes through every way as if each yes were given.
    private async Task<AgentStepResult> TryAsync(AgentStepContext context, Notes notes, IReadOnlyList<Guid>? houses, CancellationToken ct)
    {
        var plans = await PlansAsync(context.OrgId, notes, houses, ct);
        AgentToolResult? question = null;
        while (Next(notes, plans) is { } work)
        {
            var result = await RunAsync(context, work, ct);
            if (result.Outcome is not (AgentStepOutcome.Ok or AgentStepOutcome.NeedsConfirmation))
                return About(AgentStepResult.ToPerson(result.ReasonCode), work);

            context.Recorder?.Add(new AgentTrialWrite(context.Subject.Id, context.Step.Key, work.Tool, work.Input, result.Confirmation));
            if (result.Outcome == AgentStepOutcome.NeedsConfirmation)
                question ??= result;
            (work.Tool == IstatMonthDesk.ReceiptTool ? notes.Looked : notes.Left).UnionWith(work.Houses);
        }

        var done = Finished(notes, plans) with { Evidence = [] };
        return question is null ? done : done with { Outcome = AgentStepOutcome.NeedsConfirmation, ReasonCode = question.ReasonCode, Facts = FactsOf(question) };
    }

    private Task<AgentToolResult> RunAsync(AgentStepContext context, Work work, CancellationToken ct) => runner.RunAsync(
        work.Tool, new AgentToolCall(context.OrgId, context.UserId, context.RunId, context.IdempotencyKey, work.Input, context.DryRun), context.Limits with { AllowedTools = [work.Tool] }, ct);

    private AgentStepResult Again(string code, Work work) => About(new AgentStepResult(AgentStepProgress.Again, AgentStepOutcome.Ok, code), work);

    private AgentStepResult About(AgentStepResult result, Work work) =>
        result with { Tool = work.Tool, ToolVersion = catalog.Find(work.Tool)?.Descriptor.Version, Input = work.Input };

    private static IReadOnlyDictionary<string, string> FactsOf(AgentToolResult result) => result.Confirmation?.Facts ?? new Dictionary<string, string>();

    private static Guid? ConnectionOf(JsonElement? output) => output is { ValueKind: JsonValueKind.Object } value ? value.Deserialize<ToolAnswer>(AgentJson.Options)?.ConnectionId : null;

    private static string? PortalOf(IstatMonthPlan plan, IstatRoute route) => route == IstatRoute.Site ? plan.Site?.PortalKey : null;

    private static string WayOf(Guid house, IstatRoute route) => $"{house:N}:{route}";

    private sealed record ToolAnswer
    {
        public IstatRoute Route { get; init; }

        public IReadOnlyList<HouseAnswer> Results { get; init; } = [];

        public int Remaining { get; init; }

        public bool Stopped { get; init; }

        public string? SiteReason { get; init; }

        public Guid? ConnectionId { get; init; }
    }

    private sealed record HouseAnswer(Guid PropertyId, string Code);
}
