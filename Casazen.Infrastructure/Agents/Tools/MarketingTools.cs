using System.Globalization;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Marketing;
using Casazen.Core.Models;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.External;
using Casazen.Infrastructure.Marketing;
using Casazen.Infrastructure.Marketing.Services;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Agents.Tools;

public static class MarketingToolCodes
{
    public const string HouseNeeded = "marketing.house_needed";
    public const string GroupNotFound = "marketing.group_not_found";
    public const string CampaignNotFound = "marketing.campaign_not_found";
    public const string NobodyReachable = "marketing.nobody_reachable";
    public const string OfferNeeded = "marketing.offer_needed";
    public const string OfferNotUsed = "marketing.offer_not_used";
    public const string AlreadyPrepared = "marketing.already_prepared";
    public const string Prepared = "marketing.prepared";
}

public readonly record struct MarketingHouse(Guid? Id, string? Refusal);

/// <summary>
/// The groups and the campaigns read with the rules of their pages, and among them only what the houses of a flow allow. An agent prepares and a person approves: nothing here
/// approves, schedules or sends, and nothing reads who the guests are.
/// </summary>
public sealed class MarketingDesk(AppDbContext db, MarketingAudienceReader audiences, CampaignViewerService viewer)
{
    // The module of the marketing pages (CommercialEndpointModules), which has no constant of its own.
    public const string Module = "crm";

    public const int MostSubject = 80;

    private const int MostName = 40;

    private const string CampaignsPath = "/app/short-rent/crm/campaigns";

    public static AgentEvidence GroupsPage { get; } = new("guestGroups", "/app/short-rent/crm/segments");

    public static AgentEvidence ApprovalsPage { get; } = new("approvals", "/app/short-rent/approval-queue");

    public static AgentEvidence CampaignsPage { get; } = new("campaigns", CampaignsPath);

    public static AgentEvidence CampaignPage(Guid campaignId, bool hasOwnPage) => hasOwnPage ? new("campaign", $"{CampaignsPath}/{campaignId:D}") : CampaignsPage;

    // The numbers of a group count each guest once, so those of two houses cannot be added up: who sees only some houses (a person, or a flow made for them) names one.
    public static MarketingHouse HouseOf(HouseScope houses, Guid? asked)
    {
        ArgumentNullException.ThrowIfNull(houses);

        if (asked is not null)
            return houses.Contains(asked) ? new(asked, null) : new(null, AgentReasons.ToolOutOfScope);

        return houses.PropertyIds switch
        {
            null => new(null, null),
            [var only] => new(only, null),
            _ => new(null, MarketingToolCodes.HouseNeeded),
        };
    }

    public async Task<List<GuestSegment>> GroupsAsync(HouseScope houses, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(houses);
        return (await audiences.GroupsAsync(houses.Host, ct)).Where(group => IsWithin(houses, group)).ToList();
    }

    public async Task<GuestSegment?> GroupAsync(HouseScope houses, Guid segmentId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(houses);
        return await GuestSegmentScope.FindAsync(db, houses.Host, segmentId, ct) is { } group && IsWithin(houses, group) ? group : null;
    }

    /// <summary>The language the templates are written in: who writes other words writes them in the same one.</summary>
    public async Task<string> LanguageAsync(Guid orgId, CancellationToken ct)
    {
        var language = await db.Orgs.AsNoTracking().Where(org => org.Id == orgId).Select(org => org.DefaultLanguage).SingleOrDefaultAsync(ct);
        return MarketingTemplateCatalog.IsLanguage(language) ? language! : MarketingTemplateCatalog.Languages[0];
    }

    public IQueryable<Campaign> Campaigns(HouseScope houses)
    {
        ArgumentNullException.ThrowIfNull(houses);

        var campaigns = viewer.Accessible(houses.Host);
        return houses.PropertyIds is { } allowed ? campaigns.Where(campaign => campaign.PropertyId != null && allowed.Contains(campaign.PropertyId.Value)) : campaigns;
    }

    public static object RowOf(GuestSegment group)
    {
        ArgumentNullException.ThrowIfNull(group);
        return new
        {
            segmentId = group.Id,
            name = NameOf(group),
            kind = group.SystemKey is null ? "own" : "system",
            key = group.SystemKey,
            who = GuestSegmentScope.ConditionOf(group) is { } condition && MarketingSegmentRules.Describe(condition) is { Length: > 0 } words ? Brief(PiiScrubber.Scrub(words), MostName) : null,
        };
    }

    // The name of a group, the tags in its rules and the subject of a campaign are words of the host: an address or a phone number written there stays out, as when the studio gives them to its own AI.
    public static string NameOf(GuestSegment group)
    {
        ArgumentNullException.ThrowIfNull(group);
        return Brief(PiiScrubber.Scrub(group.Name), MostName);
    }

    public static string SubjectOf(string subject) => Brief(PiiScrubber.Scrub(subject), MostSubject);

    private static string Brief(string text, int most) => text.Length <= most ? text : text[..(most - 1)].TrimEnd() + "…";

    // A group that names a house tells of it, as GuestSegmentScope says for a person: a flow made for some houses sees only the groups that name none of the others.
    private static bool IsWithin(HouseScope houses, GuestSegment group) =>
        houses.PropertyIds is not { } allowed
        || (GuestSegmentScope.ConditionOf(group) is { } condition && MarketingSegmentRules.NamesOnly(condition, allowed.ToHashSet()));
}

public sealed record MarketingAudiencesInput(Guid? SegmentId, Guid? PropertyId);

public sealed class MarketingAudiencesTool(MarketingDesk desk, MarketingAudienceReader audiences, AgentToolReach reach) : AgentTool<MarketingAudiencesInput>, IAgentToolModule
{
    public const string Name = "marketing.audiences";

    // Thirty rows with the longest names and keys stay under the size a result may have: beyond it the engine would cut the list in half.
    private const int Most = 30;

    private static readonly Dictionary<string, int> ReadyOrder =
        MarketingSystemSegments.Fixed.Select((segment, index) => (segment.Key, index)).ToDictionary(item => item.Key, item => item.index, StringComparer.Ordinal);

    public string Module => MarketingDesk.Module;

    public override AgentToolDescriptor Descriptor { get; } = new(
        Name, 1, AgentToolEffect.Read, HostPermissions.Marketing, FeatureFlags.CrmMarketing,
        """
        {
          "type": "object",
          "properties": {
            "segmentId": { "type": "string", "format": "uuid", "description": "One group, to count who can be written to. Missing: the list of the groups." },
            "propertyId": { "type": "string", "format": "uuid", "description": "Count only the guests of this house." }
          },
          "additionalProperties": false
        }
        """,
        AgentConfirmation.Never,
        "The groups of guests an e-mail campaign can be sent to: the ready ones, with a stable key such as returning, loyal, lost or recent60, the host's own, and one per house (key "
        + "property- and its id without dashes). With segmentId, how many guests it selects (matching), accept e-mails (eligible) and can be written to today (reachable), and why not the "
        + "others (capped: already got this month's e-mails; suppressed: unsubscribed). Never a name or an address.")
    {
        Gives = "{total, groups: [{segmentId, name, kind: system|own, key?, who?}], more?, propertyId?, language?: it|en, matching?, eligible?, reachable?, "
            + "notReached?: {capped?, not_confirmed?, no_basis?, ota_forward?, test_address?, undeliverable?, suppressed?, no_email?}, consentsOff?}",
    };

    protected override async Task<AgentToolResult> ExecuteAsync(MarketingAudiencesInput input, AgentToolCall call, CancellationToken ct)
    {
        var houses = await reach.OfAsync(call, ct);
        if (input.SegmentId is not { } segmentId)
            return input.PropertyId is { } asked && !houses.Contains(asked) ? Refused(AgentReasons.ToolOutOfScope) : await ListAsync(houses, input.PropertyId, ct);

        var house = MarketingDesk.HouseOf(houses, input.PropertyId);
        if (house.Refusal is { } refusal)
            return Refused(refusal);
        if (await desk.GroupAsync(houses, segmentId, ct) is not { } group)
            return Refused(MarketingToolCodes.GroupNotFound);

        var count = await audiences.CountAsync(houses.Host, segmentId, house.Id, ct);
        var notReached = count.Reasons?.Where(reason => reason.Key != CrmContactRules.ReasonReachable && reason.Value > 0)
            .ToDictionary(reason => reason.Key, reason => reason.Value, StringComparer.Ordinal);
        var output = new
        {
            total = 1,
            groups = new[] { MarketingDesk.RowOf(group) },
            propertyId = house.Id,
            language = await desk.LanguageAsync(call.OrgId, ct),
            matching = count.Matching,
            eligible = count.Eligible,
            reachable = count.Reachable,
            notReached = notReached is { Count: > 0 } ? notReached : null,
            consentsOff = count.ConsentCollectionActive == false ? true : (bool?)null,
        };
        return Done(output) with { Evidence = [MarketingDesk.GroupsPage] };
    }

    private async Task<AgentToolResult> ListAsync(HouseScope houses, Guid? house, CancellationToken ct)
    {
        var groups = Ordered(await desk.GroupsAsync(houses, ct), house);
        var output = new { total = groups.Count, groups = groups.Take(Most).Select(MarketingDesk.RowOf).ToList(), more = groups.Count > Most ? groups.Count - Most : (int?)null };
        return Done(output) with { Evidence = [MarketingDesk.GroupsPage] };
    }

    // The ready groups come first and whole, so that whoever looks for one by its key finds it whatever the host added. With a house, the groups of the other houses say nothing.
    private static List<GuestSegment> Ordered(List<GuestSegment> groups, Guid? house)
    {
        var ready = groups.Where(group => group.SystemKey is { } key && ReadyOrder.ContainsKey(key)).OrderBy(group => ReadyOrder[group.SystemKey!]);
        var ofHouses = groups.Where(group => group.SystemKey is { } key && !ReadyOrder.ContainsKey(key));
        var own = groups.Where(group => group.SystemKey is null);
        return house is { } id
            ? [.. ready, .. ofHouses.Where(group => group.SystemKey == MarketingSystemSegments.PropertyKey(id)), .. own]
            : [.. ready, .. own, .. ofHouses.OrderBy(group => group.Name, StringComparer.OrdinalIgnoreCase)];
    }
}

public sealed record MarketingCampaignsInput(Guid? CampaignId, CampaignStatus? Status);

public sealed class MarketingCampaignsTool(AppDbContext db, MarketingDesk desk, CampaignViewerService viewer, MarketingStudio studio, AgentToolReach reach)
    : AgentTool<MarketingCampaignsInput>, IAgentToolModule
{
    public const string Name = "marketing.campaigns";

    private const int Most = 20;

    public string Module => MarketingDesk.Module;

    public override AgentToolDescriptor Descriptor { get; } = new(
        Name, 1, AgentToolEffect.Read, HostPermissions.Marketing, FeatureFlags.CrmMarketing,
        """
        {
          "type": "object",
          "properties": {
            "campaignId": { "type": "string", "format": "uuid", "description": "One campaign, to read how it went. Missing: the list." },
            "status": { "type": "string", "enum": ["draft", "pendingApproval", "approved", "scheduled", "sending", "sent", "failed"], "description": "In the list: only the campaigns in this state." }
          },
          "additionalProperties": false
        }
        """,
        AgentConfirmation.Never,
        "The e-mail campaigns, newest first, with their state, their group and the day they were sent. With campaignId, how it went: sent, errors, bounced, unsubscribed, visits to "
        + "the site, and the bookings and the revenue that came from its link. " + AgentCitations.ByReference + " Never the recipients. It only reads: it does not approve, schedule "
        + "or send.")
    {
        Gives = "{total, campaigns: [{campaignId, subject, status: draft|pendingApproval|approved|scheduled|sending|sent|failed, audience?, segmentId, propertyId?, "
            + "scheduledAt?: yyyy-MM-dd, sentAt?: yyyy-MM-dd}], more?, sent?, errors?, bounced?, unsubscribed?, visits?, bookings?, revenue?, externalLink?, cite?}",
    };

    protected override async Task<AgentToolResult> ExecuteAsync(MarketingCampaignsInput input, AgentToolCall call, CancellationToken ct)
    {
        var houses = await reach.OfAsync(call, ct);
        var campaigns = desk.Campaigns(houses).AsNoTracking().Include(campaign => campaign.Segment);
        if (input.CampaignId is not { } campaignId)
        {
            var wanted = campaigns.Where(campaign => input.Status == null || campaign.Status == input.Status);
            var total = await wanted.CountAsync(ct);
            var newest = await wanted.OrderByDescending(campaign => campaign.CreatedAt).Take(Most).ToListAsync(ct);
            return Done(new { total, campaigns = newest.Select(RowOf).ToList(), more = total > Most ? total - Most : (int?)null }) with { Evidence = [MarketingDesk.CampaignsPage] };
        }

        if (await campaigns.SingleOrDefaultAsync(campaign => campaign.Id == campaignId, ct) is not { } one)
            return Refused(MarketingToolCodes.CampaignNotFound);

        var numbers = await CampaignDeliveryNumbers.OfAsync(db, one, ct);
        // The bookings and the revenue are on the campaign page only with its own flag: here too.
        var results = studio.CampaignViewerEnabled ? await viewer.ResultsAsync(houses.Host, campaignId, ct) : null;
        var prefix = LetterCode.Of(campaignId.ToString("N"), 6);
        var cite = results?.RevenueByCurrency.ToDictionary(revenue => $"{prefix}.revenue.{revenue.Currency}", revenue => AgentAmounts.Format(revenue.Revenue, revenue.Currency), StringComparer.Ordinal);
        var output = new
        {
            total = 1,
            campaigns = new[] { RowOf(one) },
            sent = numbers.Sent,
            errors = numbers.Errors,
            bounced = numbers.Bounced,
            unsubscribed = numbers.Unsubscribed,
            visits = numbers.Visits,
            bookings = results?.Bookings,
            revenue = cite is { Count: > 0 } ? cite.Keys.ToList() : null,
            // The button of the e-mail leads to a site outside CasaZen: the bookings made there are not counted.
            externalLink = results is { ExternalDestination: true } ? true : (bool?)null,
            cite = cite is { Count: > 0 } ? cite : null,
        };
        return Done(output) with { Evidence = [MarketingDesk.CampaignPage(campaignId, studio.CampaignViewerEnabled)] };
    }

    private static object RowOf(Campaign campaign) => new
    {
        campaignId = campaign.Id,
        subject = MarketingDesk.SubjectOf(campaign.Subject),
        status = campaign.Status,
        audience = campaign.Segment is { } group ? MarketingDesk.NameOf(group) : null,
        segmentId = campaign.SegmentId,
        propertyId = campaign.PropertyId,
        scheduledAt = DayOf(campaign.ScheduledAt),
        sentAt = DayOf(campaign.SentAt),
    };

    private static DateOnly? DayOf(DateTime? moment) => moment is { } at ? RomeCalendar.DateInRome(at) : null;
}

public sealed record MarketingOfferInput(string? Discount, string? Period, int? MinNights, string? EventName, string? EventDate);

public sealed record MarketingPrepareCampaignInput(Guid SegmentId, string Template, Guid? PropertyId, string? Subject, string? Text, MarketingOfferInput? Offer);

/// <summary>
/// Leaves a campaign in the approval queue. It never approves, never schedules, never sends and never sends a test: a person approves in the queue and then schedules or sends
/// from the campaign page. The consent of each guest, the suppression list and the monthly limit are applied by the send itself.
/// </summary>
public sealed class MarketingPrepareCampaignTool(
    AppDbContext db,
    MarketingDesk desk,
    MarketingAudienceReader audiences,
    MarketingStudio studio,
    ICampaignService campaigns,
    AgentToolReach reach)
    : AgentTool<MarketingPrepareCampaignInput>, IAgentToolModule
{
    public const string Name = "marketing.prepare_campaign";

    // The mark of a content an agent prepared, followed by the key of its call: the studio keeps one content per mark, so a call repeated after a failure finds its own.
    public const string AgentOccurrence = "agent:";
    private const string OfferSeparator = "/";

    public static readonly IReadOnlyList<(string Field, string Variable)> OfferFields =
    [
        ("discount", MarketingTemplateVariables.Discount),
        ("period", MarketingTemplateVariables.OfferPeriod),
        ("minNights", MarketingTemplateVariables.MinNights),
        ("eventName", MarketingTemplateVariables.EventName),
        ("eventDate", MarketingTemplateVariables.EventDate),
    ];

    private static readonly IReadOnlyList<string> Templates = MarketingTemplateCatalog.All.Where(template => template.Listed).Select(template => template.Key).ToList();

    private static readonly string TemplateKeys = string.Join(", ", Templates.Select(key => $"\"{key}\""));

    private static readonly string Schema = $$"""
        {
          "type": "object",
          "properties": {
            "segmentId": { "type": "string", "format": "uuid", "description": "From marketing.audiences." },
            "template": { "type": "string", "enum": [{{TemplateKeys}}] },
            "propertyId": { "type": "string", "format": "uuid", "description": "Only its guests." },
            "subject": { "type": "string", "maxLength": 120 },
            "text": { "type": "string", "maxLength": 2000, "description": "In place of the template's: no names, no links." },
            "offer": {
              "type": "object",
              "properties": {
                "discount": { "type": "string" },
                "period": { "type": "string" },
                "minNights": { "type": "integer", "minimum": 1, "maximum": {{MarketingTemplateVariables.MinNightsMax}} },
                "eventName": { "type": "string" },
                "eventDate": { "type": "string" }
              },
              "additionalProperties": false
            }
          },
          "required": ["segmentId", "template"],
          "additionalProperties": false
        }
        """;

    public string Module => MarketingDesk.Module;

    public override AgentToolDescriptor Descriptor { get; } = new(
        Name, 1, AgentToolEffect.ReversibleWrite, HostPermissions.Marketing, FeatureFlags.CrmMarketing, Schema, AgentConfirmation.Never,
        "Prepares an e-mail campaign for a group of guests and leaves it in the approval queue: a person approves it, then sends it. A discount is only words: no price changes.")
    {
        Gives = "{campaignId?, status?, already?, group, propertyId?, subject, matching, eligible, reachable, discountOnlyInWords?}",
    };

    protected override async Task<AgentToolResult> ExecuteAsync(MarketingPrepareCampaignInput input, AgentToolCall call, CancellationToken ct)
    {
        // The templates are a part of the studio with its own flags, as on their page.
        if (!studio.EmailTemplatesEnabled)
            return Refused(AgentReasons.ToolDisabled);
        var (subject, text, offer) = (WordsOf(input.Subject), WordsOf(input.Text), OfferOf(input.Offer));
        if (ProblemsOf(subject, text, offer) is { Count: > 0 } problems)
            return Refused(AgentReasons.ToolInputInvalid, new { problems });

        var houses = await reach.OfAsync(call, ct);
        var house = MarketingDesk.HouseOf(houses, input.PropertyId);
        if (house.Refusal is { } refusal)
            return Refused(refusal);
        if (house.Id is null && !studio.AllHomesEnabled)
            return Refused(MarketingToolCodes.HouseNeeded);
        if (await desk.GroupAsync(houses, input.SegmentId, ct) is not { } group)
            return Refused(MarketingToolCodes.GroupNotFound);

        var known = await studio.TemplatesAsync(houses.Host, null, ct);
        if (known.Templates.FirstOrDefault(listed => listed.Key == input.Template) is not { } template)
            return Refused(AgentReasons.ToolInputInvalid);

        if (template.Inputs.Where(variable => !offer.ContainsKey(variable)).Select(FieldOf).ToList() is { Count: > 0 } needs)
            return Refused(MarketingToolCodes.OfferNeeded, new { needs });
        // A value the template does not write would be promised to the person and missing from the e-mail.
        if (offer.Keys.Where(variable => !template.Inputs.Contains(variable)).Select(FieldOf).ToList() is { Count: > 0 } notUsed)
            return Refused(MarketingToolCodes.OfferNotUsed, new { notUsed });

        await using var turn = call.DryRun
            ? null
            : await PostgresAdvisoryLocks.TryAcquireSessionLockAsync(
                db, PostgresAdvisoryLocks.Scope.AgentCampaignPreparation, $"{call.OrgId:N}:{group.Id:N}:{template.Key}:{house.Id?.ToString("N") ?? "all"}", ct);
        if (!call.DryRun && turn is null)
            return Busy();

        var count = await audiences.CountAsync(houses.Host, group.Id, house.Id, ct);
        var plan = new Plan(group, house.Id, template.Key, count, template.Inputs.Contains(MarketingTemplateVariables.Discount));
        var confirmation = new AgentConfirmationRequest(Name, null, null, FactsOf(group, template, count), null);

        var occurrence = AgentOccurrence + LetterCode.Of(call.IdempotencyKey, 32) + OfferMark(offer);
        var mine = await db.MarketingAssets.AsNoTracking().Where(asset => asset.OrgId == call.OrgId && asset.Occurrence == occurrence).Select(asset => new { asset.Id, asset.CampaignId }).SingleOrDefaultAsync(ct);
        if (mine is null && await WaitingAsync(houses, plan, offer, ct) is { } waiting)
        {
            var state = call.DryRun ? waiting.Status : await AskApprovalAsync(waiting, ct);
            return Done(OutputOf(plan, waiting.Subject, waiting.Id, state, already: true), MarketingToolCodes.AlreadyPrepared) with
            {
                Confirmation = confirmation,
                Evidence = Pages(waiting.Id, state),
            };
        }

        if (mine?.CampaignId is null && count.Reachable == 0)
        {
            var nobody = new { matching = count.Matching, eligible = count.Eligible, reachable = count.Reachable, consentsOff = count.ConsentCollectionActive == false ? true : (bool?)null };
            return Refused(MarketingToolCodes.NobodyReachable, nobody) with { Confirmation = confirmation };
        }

        var apply = new TemplateApply(template.Key, null, house.Id, group.Id, offer.Count > 0 ? offer : null);
        if (call.DryRun)
            return Done(OutputOf(plan, subject ?? (await studio.PreviewTemplateAsync(houses.Host, apply, ct)).Subject), MarketingToolCodes.Prepared) with { Confirmation = confirmation };

        // Once the campaign exists its words may be those of a person: a repeated call never writes them again.
        if (mine?.CampaignId is not { } campaignId)
        {
            var assetId = mine?.Id ?? (await studio.ApplyTemplateAsync(houses.Host, apply, call.UserId, ct, occurrence)).AssetId;
            // The words of the AI enter as an edit of the studio does, so they are checked and encoded by the same code.
            try
            {
                campaignId = await studio.DraftAsync(houses.Host, assetId, subject is null && text is null ? null : new StudioEdit(subject, text), ct, call.UserId);
            }
            catch (DomainConflictException ex) when (ex.Code == "marketing_asset_changed")
            {
                // Another save of the studio at the same moment, even of another content: the same call finds its content again and finishes.
                return Busy();
            }
        }

        var campaign = await db.Campaigns.AsNoTracking().SingleAsync(row => row.Id == campaignId && row.OrgId == call.OrgId, ct);
        var status = await AskApprovalAsync(campaign, ct);
        return Done(OutputOf(plan, campaign.Subject, campaignId, status), MarketingToolCodes.Prepared) with { Confirmation = confirmation, Evidence = Pages(campaignId, status) };
    }

    private static AgentToolResult Busy() => new(AgentStepOutcome.Failed, AgentReasons.ToolBusy);

    // Only what was never asked before, which a call that stopped half way can leave too: a campaign sent back to a draft is a decision of a person, and is not asked again.
    private async Task<CampaignStatus> AskApprovalAsync(Campaign campaign, CancellationToken ct)
    {
        if (campaign is not { Status: CampaignStatus.Draft, SubmittedAt: null })
            return campaign.Status;

        await campaigns.SubmitForApprovalAsync(campaign.Id, campaign.OrgId, ct);
        return CampaignStatus.PendingApproval;
    }

    private sealed record Plan(GuestSegment Group, Guid? House, string Template, AudienceCount Count, bool WritesADiscount);

    public static string FieldOf(string variable) => OfferFields.First(field => field.Variable == variable).Field;

    // What the AI writes is sent as it is: a placeholder would reach the guests unfilled, and the reference of an amount is put back only in the answers of the AI.
    private static List<string> ProblemsOf(string? subject, string? text, Dictionary<string, string> offer)
    {
        var problems = offer.Where(value => MarketingTemplateVariables.CheckValue(value.Key, value.Value) is not null).Select(value => $"$.offer.{FieldOf(value.Key)}: value").ToList();
        if (HasPlaceholder(subject) || subject?.Contains('\n', StringComparison.Ordinal) == true)
            problems.Add("$.subject: one line without placeholders");
        if (HasPlaceholder(text))
            problems.Add("$.text: placeholder");
        return problems;
    }

    private static bool HasPlaceholder(string? text) => text is not null && (text.Contains("{{", StringComparison.Ordinal) || text.Contains("}}", StringComparison.Ordinal));

    // Blank words are none: the template keeps its own.
    private static string? WordsOf(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.ReplaceLineEndings("\n").Trim();

    private static Dictionary<string, string> OfferOf(MarketingOfferInput? offer)
    {
        var given = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [MarketingTemplateVariables.Discount] = offer?.Discount,
            [MarketingTemplateVariables.OfferPeriod] = offer?.Period,
            [MarketingTemplateVariables.MinNights] = offer?.MinNights?.ToString(CultureInfo.InvariantCulture),
            [MarketingTemplateVariables.EventName] = offer?.EventName,
            [MarketingTemplateVariables.EventDate] = offer?.EventDate,
        };
        return given.Where(value => WordsOf(value.Value) is not null).ToDictionary(value => value.Key, value => WordsOf(value.Value)!, StringComparer.Ordinal);
    }

    private static Dictionary<string, string> FactsOf(GuestSegment group, MarketingTemplateView template, AudienceCount count) => new(StringComparer.Ordinal)
    {
        ["group"] = MarketingDesk.NameOf(group),
        ["template"] = template.Name,
        ["reachable"] = count.Reachable.ToString(CultureInfo.InvariantCulture),
        ["matching"] = count.Matching.ToString(CultureInfo.InvariantCulture),
    };

    // A campaign an agent prepared for the same group, template and house that has not gone out yet: a draft sent back counts too, or every run of a flow would leave one more. One
    // already approved is out of the way of another offer: who is invited to the festival is not invited to the fair.
    private Task<Campaign?> WaitingAsync(HouseScope houses, Plan plan, Dictionary<string, string> offer, CancellationToken ct)
    {
        var mark = OfferMark(offer);
        return (from asset in studio.Assets(houses.Host)
                join campaign in db.Campaigns on asset.CampaignId equals (Guid?)campaign.Id
                where asset.Occurrence != null && asset.Occurrence.StartsWith(AgentOccurrence)
                      && asset.TemplateKey == plan.Template && asset.SegmentId == plan.Group.Id && asset.PropertyId == plan.House
                      && (campaign.Status == CampaignStatus.Draft || campaign.Status == CampaignStatus.PendingApproval
                          || ((campaign.Status == CampaignStatus.Approved || campaign.Status == CampaignStatus.Scheduled)
                              && (mark.Length == 0 ? !asset.Occurrence.Contains(OfferSeparator) : asset.Occurrence.EndsWith(mark))))
                orderby campaign.CreatedAt descending
                select campaign).AsNoTracking().FirstOrDefaultAsync(ct);
    }

    private static string OfferMark(Dictionary<string, string> offer) => offer.Count == 0
        ? string.Empty
        : OfferSeparator + LetterCode.Of(string.Join('\n', offer.OrderBy(value => value.Key, StringComparer.Ordinal).Select(value => $"{value.Key}={value.Value}")), 16);

    // The queue shows only what waits for a yes: a draft is found on its own page.
    private IReadOnlyList<AgentEvidence> Pages(Guid campaignId, CampaignStatus status)
    {
        var page = MarketingDesk.CampaignPage(campaignId, studio.CampaignViewerEnabled);
        return status == CampaignStatus.PendingApproval ? [MarketingDesk.ApprovalsPage, page] : [page];
    }

    private static object OutputOf(Plan plan, string subject, Guid? campaignId = null, CampaignStatus? status = null, bool already = false) => new
    {
        campaignId,
        status,
        // A script reads only what a tool gives, not its reason: this is how it tells the campaign that was already waiting from one just prepared.
        already = already ? true : (bool?)null,
        group = MarketingDesk.NameOf(plan.Group),
        propertyId = plan.House,
        subject = MarketingDesk.SubjectOf(subject),
        matching = plan.Count.Matching,
        eligible = plan.Count.Eligible,
        reachable = plan.Count.Reachable,
        discountOnlyInWords = plan.WritesADiscount ? true : (bool?)null,
    };
}
