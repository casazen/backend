using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Agents.Portals;
using Casazen.Core.Authorization;
using Casazen.Core.Features;
using Casazen.Core.Regulatory;
using Casazen.Core.Regulatory.Contracts;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Infrastructure.Agents.Services.Portals;
using Casazen.Infrastructure.Regulatory;

namespace Casazen.Infrastructure.Agents.Tools;

/// <summary>What the tools of the ISTAT month share: how a group of houses is named, sealed and sent, a little at a time.</summary>
public static class IstatMonthDesk
{
    public const string RoutesTool = "istat.month.routes";

    public const string SendTool = "istat.month.send";

    public const string ReceiptTool = "istat.receipt.fetch";

    public const string HandOverTool = "istat.month.handover";

    /// <summary>One question for these houses, and one yes.</summary>
    public const int MostAtOnce = 20;

    public const string MonthPattern = "^20[0-9]{2}-(0[1-9]|1[0-2])$";

    // A house on a site takes a minute at most: the call ends before anybody thinks it is lost, and the next one goes on from there.
    public static readonly TimeSpan Slice = TimeSpan.FromSeconds(90);

    public static DateOnly MonthOf(string month) => DateOnly.ParseExact($"{month}-01", "yyyy-MM-dd", CultureInfo.InvariantCulture);

    public static string SealOf(IEnumerable<IstatMonthPlan> plans) => Convert.ToHexStringLower(SHA256.HashData(
        Encoding.UTF8.GetBytes(string.Join('|', plans.OrderBy(plan => plan.PropertyId).Select(plan => plan.Seal)))))[..32];

    public static AgentEvidence FileOf(DateOnly month) =>
        new(OwnerReportTool.EvidenceKind, string.Create(CultureInfo.InvariantCulture, $"/api/agents/reports/istat-month?from={month:yyyy-MM}&to={month:yyyy-MM}&format=csv"));
}

public sealed record IstatRoutesInput(Guid? PropertyId);

public sealed class IstatMonthRoutesTool(IIstatMonths months, IAgentToolScope scope, ComplianceDesk desk, TimeProvider clock) : AgentTool<IstatRoutesInput>, IAgentToolModule
{
    private const int MostHouses = 100;

    public string Module => ComplianceDesk.Module;

    public override AgentToolDescriptor Descriptor { get; } = new(
        IstatMonthDesk.RoutesTool, 1, AgentToolEffect.Read, "booking.read", null,
        """
        {
          "type": "object",
          "properties": { "propertyId": { "type": "string", "format": "uuid" } },
          "additionalProperties": false
        }
        """,
        AgentConfirmation.Never,
        "How the ISTAT report of the last closed month can leave, house by house. \"direct\" CasaZen sends it to the region, \"site\" on the site of the region, only if CasaZen "
        + "already has an access there and so never to be promised, \"person\" somebody has to, and \"why\" says the reason in simple words. \"none\" needs nothing. It sends nothing and opens no site.");

    protected override async Task<AgentToolResult> ExecuteAsync(IstatRoutesInput input, AgentToolCall call, CancellationToken ct)
    {
        var month = months.LastMonth;
        var plans = await months.PlanAsync(call.OrgId, month, input.PropertyId is { } house ? [house] : scope.PropertyIds, ct);
        var culture = await desk.CultureAsync(call.OrgId, ct);
        var open = plans.Where(plan => plan.Route != IstatRoute.None).ToList();
        var byRoute = plans.CountBy(plan => plan.Route).ToDictionary(pair => pair.Key, pair => pair.Value);
        return Done(new
        {
            month = month.ToString("yyyy-MM", CultureInfo.InvariantCulture),
            nothingToDo = open.Count == 0,
            routes = new
            {
                none = byRoute.GetValueOrDefault(IstatRoute.None),
                direct = byRoute.GetValueOrDefault(IstatRoute.Direct),
                site = byRoute.GetValueOrDefault(IstatRoute.Site),
                person = byRoute.GetValueOrDefault(IstatRoute.Person),
            },
            houses = open.Take(MostHouses).Select(plan => new
            {
                propertyId = plan.PropertyId,
                route = plan.Route,
                code = plan.Code,
                arrivals = plan.Totals.Arrivals,
                departures = plan.Totals.Departures,
                nights = plan.Totals.Nights,
                staysToComplete = plan.StaysToComplete,
                dueAt = plan.DueAt,
                why = plan.Route == IstatRoute.Person ? IstatMonthTexts.Of(new IstatMonthLeft(plan, plan.Code, null), clock.TodayInRomeAsDateOnly(), culture) : null,
            }).ToList(),
        });
    }
}

public sealed record IstatSendInput(string Month, IstatRoute Route, IReadOnlyList<Guid> PropertyIds, string Seal);

/// <summary>
/// The only place of the flows from where an ISTAT month leaves. The yes is for these houses, this way and these numbers: one stay that changes asks again.
/// </summary>
public sealed class IstatMonthSendTool(IIstatMonths months, TimeProvider clock) : AgentTool<IstatSendInput>, IAgentToolModule
{
    private const int NamesInQuestion = 3;

    public string Module => ComplianceDesk.Module;

    public override AgentToolDescriptor Descriptor { get; } = new(
        IstatMonthDesk.SendTool, 1, AgentToolEffect.ExternalSend, HostPermissions.AlloggiatiSubmit, null,
        $$"""
        {
          "type": "object",
          "properties": {
            "month": { "type": "string", "pattern": "{{IstatMonthDesk.MonthPattern}}" },
            "route": { "type": "string", "enum": ["direct", "site"], "description": "The way the plan of the month gave to all these houses." },
            "propertyIds": { "type": "array", "items": { "type": "string", "format": "uuid" }, "minItems": 1, "maxItems": 20 },
            "seal": { "type": "string", "pattern": "^[0-9a-f]{32}$", "description": "The fingerprint of the numbers to send." }
          },
          "required": ["month", "route", "propertyIds", "seal"],
          "additionalProperties": false
        }
        """,
        AgentConfirmation.Always,
        "Sends the ISTAT report of the last closed month for some houses, straight to the region or on its site. A person confirms it every time. A month that already left, or that stopped "
        + "half way, is never sent again, and it stops when the site refuses or changed.");

    protected override async Task<AgentToolResult> ExecuteAsync(IstatSendInput input, AgentToolCall call, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(input);

        var month = IstatMonthDesk.MonthOf(input.Month);
        if (month < months.LastMonth)
            return Refused(IstatMonthCodes.MonthOver);

        var houses = input.PropertyIds.Distinct().ToList();
        var plans = await months.PlanAsync(call.OrgId, month, houses, ct);
        var todo = plans.Where(plan => plan.Route == input.Route).ToList();
        if (plans.Count != houses.Count || IstatMonthDesk.SealOf(plans) != input.Seal || (call.DryRun && todo.Count == 0))
            return Refused(IstatMonthCodes.Changed);
        if (call.DryRun)
            return Done(new { month = input.Month, route = input.Route, houses = todo.Count }) with { Confirmation = QuestionOf(input.Route, todo) };

        var results = new List<IstatMonthOutcome>();
        var started = clock.GetTimestamp();
        IstatMonthOutcome? stopped = null;
        foreach (var plan in todo)
        {
            if (results.Count > 0 && clock.GetElapsedTime(started) >= IstatMonthDesk.Slice)
                break;

            var outcome = await months.SendAsync(new IstatMonthWork(call.OrgId, call.UserId, call.RunId, plan), ct);
            results.Add(outcome);
            // The next house would meet the same page: nobody insists on a site that said no, changed or did not answer.
            if (input.Route == IstatRoute.Site && outcome.Code is IstatMonthCodes.SiteStopped or IstatMonthCodes.Refused or IstatMonthCodes.NoAnswer)
            {
                stopped = outcome;
                break;
            }
        }

        var output = new
        {
            month = input.Month,
            route = input.Route,
            results = results.Select(outcome => new { propertyId = outcome.PropertyId, code = outcome.Code }).ToList(),
            remaining = todo.Count - results.Count,
            stopped = stopped is not null,
            siteReason = stopped?.SiteReason,
            connectionId = stopped?.ConnectionId,
        };
        var evidence = results.Select(outcome => outcome.Receipt).OfType<string>().Distinct().Select(url => new AgentEvidence(PortalTool.ReceiptEvidence, url)).ToList();
        // Left open: after a person let it in, or the site answers again, the same work goes on with the same yes.
        if (stopped is { Code: IstatMonthCodes.SiteStopped, SiteReason: { } reason } && (PortalAccessWait.IsNeededFor(reason) || PortalReasons.IsTransient(reason)))
        {
            return new AgentToolResult(
                AgentStepOutcome.Failed, reason, AgentJson.ToElement(output), new AgentConfirmationRequest(Descriptor.Name, null, null, stopped.Facts, null), evidence);
        }

        // Nothing left to send, like after a restart in the middle: what is said is how the months stand, not that they were sent now.
        var codes = results.Count > 0 ? results.Select(outcome => outcome.Code).ToList() : plans.Select(plan => plan.Code).ToList();
        return Done(output, codes.FirstOrDefault(code => code is not (IstatMonthCodes.Sent or IstatMonthCodes.Proven)) ?? codes[0]) with { Evidence = evidence };
    }

    private static AgentConfirmationRequest QuestionOf(IstatRoute route, List<IstatMonthPlan> plans)
    {
        var (italian, english) = (CultureInfo.GetCultureInfo("it-IT"), CultureInfo.GetCultureInfo("en-GB"));
        var names = string.Join(", ", plans.Take(NamesInQuestion).Select(plan => plan.House));
        var facts = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["period"] = plans[0].Month.ToString("MMMM yyyy", italian),
            ["periodEn"] = plans[0].Month.ToString("MMMM yyyy", english),
            ["houses"] = plans.Count > NamesInQuestion ? $"{names} (+{plans.Count - NamesInQuestion})" : names,
            ["arrivals"] = plans.Sum(plan => plan.Totals.Arrivals).ToString(CultureInfo.InvariantCulture),
            ["departures"] = plans.Sum(plan => plan.Totals.Departures).ToString(CultureInfo.InvariantCulture),
            ["nights"] = plans.Sum(plan => plan.Totals.Nights).ToString(CultureInfo.InvariantCulture),
        };
        if (plans[0].Site is { Name: { } site } && route == IstatRoute.Site)
        {
            facts["portal"] = site;
            facts["portalEn"] = plans[0].Site!.NameEn ?? site;
        }

        if (plans.Sum(plan => plan.DaysWithUsualRooms) is > 0 and var days)
            facts["usualDays"] = days.ToString(CultureInfo.InvariantCulture);
        return new AgentConfirmationRequest(route == IstatRoute.Direct ? IstatMonthCodes.AskDirect : IstatMonthCodes.AskSite, null, null, facts, null);
    }
}

public sealed record IstatReceiptInput(string Month, IReadOnlyList<Guid> PropertyIds);

public sealed class IstatReceiptFetchTool(IIstatMonths months, TimeProvider clock) : AgentTool<IstatReceiptInput>, IAgentToolModule
{
    public string Module => ComplianceDesk.Module;

    public override AgentToolDescriptor Descriptor { get; } = new(
        IstatMonthDesk.ReceiptTool, 1, AgentToolEffect.ReversibleWrite, HostPermissions.AlloggiatiSubmit, FeatureFlags.AgentBrowser,
        $$"""
        {
          "type": "object",
          "properties": {
            "month": { "type": "string", "pattern": "{{IstatMonthDesk.MonthPattern}}" },
            "propertyIds": { "type": "array", "items": { "type": "string", "format": "uuid" }, "minItems": 1, "maxItems": 20 }
          },
          "required": ["month", "propertyIds"],
          "additionalProperties": false
        }
        """,
        AgentConfirmation.Never,
        "Looks on the site of the region for the receipt of the last closed month, compares its numbers with the stays and files it on that house and month only when they are the same. "
        + "Otherwise the month stays to be checked. It sends nothing.");

    protected override async Task<AgentToolResult> ExecuteAsync(IstatReceiptInput input, AgentToolCall call, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(input);

        var month = IstatMonthDesk.MonthOf(input.Month);
        var todo = (await months.PlanAsync(call.OrgId, month, [.. input.PropertyIds.Distinct()], ct)).Where(plan => plan.CanReadReceipt).ToList();
        if (call.DryRun)
            return Done(new { month = input.Month, toRead = todo.Count });

        var results = new List<IstatMonthOutcome>();
        var started = clock.GetTimestamp();
        IstatMonthOutcome? stopped = null;
        foreach (var plan in todo)
        {
            if (results.Count > 0 && clock.GetElapsedTime(started) >= IstatMonthDesk.Slice)
                break;

            var outcome = await months.FetchReceiptAsync(new IstatMonthWork(call.OrgId, call.UserId, call.RunId, plan), ct);
            if (outcome is { Code: IstatMonthCodes.ReceiptNotFound, SiteReason: { } reason } && (PortalAccessWait.IsNeededFor(reason) || PortalReasons.IsTransient(reason)))
            {
                stopped = outcome;
                break;
            }

            results.Add(outcome);
        }

        var output = new
        {
            month = input.Month,
            results = results.Select(outcome => new { propertyId = outcome.PropertyId, code = outcome.Code }).ToList(),
            remaining = todo.Count - results.Count,
            connectionId = stopped?.ConnectionId,
        };
        var evidence = results.Select(outcome => outcome.Receipt).OfType<string>().Distinct().Select(url => new AgentEvidence(PortalTool.ReceiptEvidence, url)).ToList();
        return stopped is null
            ? Done(output) with { Evidence = evidence }
            : new AgentToolResult(AgentStepOutcome.Failed, stopped.SiteReason!, AgentJson.ToElement(output), new AgentConfirmationRequest(Descriptor.Name, null, null, stopped.Facts, null), evidence);
    }
}

public sealed record IstatHandOverInput(string Month, IReadOnlyList<Guid> PropertyIds, string? Reason, string? SiteReason);

public sealed class IstatMonthHandOverTool(IIstatMonths months, ComplianceDesk desk) : AgentTool<IstatHandOverInput>, IAgentToolModule
{
    public string Module => ComplianceDesk.Module;

    public override AgentToolDescriptor Descriptor { get; } = new(
        IstatMonthDesk.HandOverTool, 1, AgentToolEffect.ReversibleWrite, HostPermissions.AlloggiatiSubmit, null,
        $$"""
        {
          "type": "object",
          "properties": {
            "month": { "type": "string", "pattern": "{{IstatMonthDesk.MonthPattern}}" },
            "propertyIds": { "type": "array", "items": { "type": "string", "format": "uuid" }, "minItems": 1, "maxItems": 100 },
            "reason": { "type": "string", "enum": ["istat.declined", "istat.site_stopped", "istat.changed", "istat.left_to_person"], "description": "How the attempt ended, when there was one." },
            "siteReason": { "type": "string", "maxLength": 80, "pattern": "^[a-z]+\\.[a-z_]+$", "description": "The code of why the site stopped." }
          },
          "required": ["month", "propertyIds"],
          "additionalProperties": false
        }
        """,
        AgentConfirmation.Never,
        "Leaves the ISTAT report of the last closed month to a person: one open activity for each house, with why CasaZen does not send it, the numbers of the month and what to do. It sends "
        + "nothing.");

    protected override async Task<AgentToolResult> ExecuteAsync(IstatHandOverInput input, AgentToolCall call, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(input);

        var month = IstatMonthDesk.MonthOf(input.Month);
        var words = input.SiteReason is { } code ? WordsOf(code, await desk.CultureAsync(call.OrgId, ct)) : null;
        var left = (await months.PlanAsync(call.OrgId, month, [.. input.PropertyIds.Distinct()], ct))
            .Where(plan => plan.Route != IstatRoute.None)
            // What already left, or misses a stay, says more than how this attempt ended.
            .Select(plan => new IstatMonthLeft(plan, plan.Code is IstatMonthCodes.SentToCheck or IstatMonthCodes.DataIncomplete ? plan.Code : input.Reason ?? CodeOf(plan), words))
            .ToList();
        var count = call.DryRun ? left.Count : await months.HandOverAsync(call.OrgId, call.UserId, left, ct);
        return Done(new { month = input.Month, left = count }, count > 0 ? IstatMonthCodes.Left : AgentReasons.Done) with { Evidence = count > 0 && !call.DryRun ? [IstatMonthDesk.FileOf(month)] : [] };
    }

    // The activity already says which site: of the texts of a reason, the first one that stands by itself.
    private static string? WordsOf(string code, CultureInfo culture)
    {
        // These two are about the house that was tried: of the ones after it nothing left.
        if (code is PortalReasons.SubmitRejected or PortalReasons.SubmitUncertain)
            return IstatMonthTexts.Get("AfterOther", culture);

        return new[] { string.Empty, "Short", "Bare" }.Select(variant => PortalTexts.Resources.GetString($"AgentReason{AgentTextKeys.Pascal(code)}{variant}", culture))
            .FirstOrDefault(text => text is not null && !text.Contains('{', StringComparison.Ordinal)) is { } words ? $"{words}." : null;
    }

    private static string CodeOf(IstatMonthPlan plan) => plan.Route == IstatRoute.Person ? plan.Code : IstatMonthCodes.Left;
}
