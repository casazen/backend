using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Marketing;
using Casazen.Core.Models;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.External;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Services;

public record NewsletterPlan(Guid? SegmentId = null, Guid? PropertyId = null, int CadenceDays = 30, string Instructions = "", bool Enabled = false);
public record StudioSettings(string Voice, Dictionary<Guid, string> PropertyNotes, Dictionary<Guid, string> PropertyUrls,
    int MonthlyEmailLimit, int LoyalStays, int LostMonths, NewsletterPlan Newsletter, bool CanEdit = true);
public record StudioBrief(Guid? PropertyId, Guid? SegmentId, string Channel, string Brief, string? EventName = null, LocalEvent? SourceEvent = null,
    string? SubjectKind = null);
public record SocialPostDraft(Guid? PropertyId, string Channel, string Brief, string? SubjectKind = null);
// IstatCode searches a comune of the official list instead of the home's town: never a free text, so the search is not a general web search.
public record EventRequest(Guid? PropertyId, DateOnly From, DateOnly To, string? IstatCode = null);
public record LocalEvent(string Name, DateOnly Date, string Source, string Description, string? Confidence = null);
public record StudioCopy(
    [property: JsonConverter(typeof(LenientTextConverter))] string Subject,
    [property: JsonConverter(typeof(LenientTextConverter))] string Body,
    [property: JsonConverter(typeof(LenientTextConverter))] string Keywords,
    [property: JsonConverter(typeof(LenientTextConverter))] string Audience,
    [property: JsonConverter(typeof(LenientTextConverter))] string Budget);
public record StudioEdit(string? Subject, string? Body, int? BaseRevision = null);

public sealed partial class MarketingStudio(AppDbContext db, IAiProvider ai, IWebSearchClient web, PublicOrgSiteUrls sites,
    MarketingAiQuota quota, IConfiguration configuration, ICampaignService campaigns, TimeProvider clock, MarketingOpenEvents openEvents,
    IFeatureFlags? flags = null, IPublicPlaceResearch? places = null, IApprovalQueueService? approvals = null, ILogger<MarketingStudio>? logger = null)
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public static readonly string[] Channels = MarketingChannels.All;
    public const string RecurringConfidence = "recurring";

    public bool ContentStudioEnabled => flags?.IsEnabled(FeatureFlags.MarketingContentStudio) == true;

    internal bool DirectPublishingOnly { get; private set; }

    // The request-scoped studio also serves edits, version history, retries and Meta callbacks.
    public void LimitToDirectPublishing() => DirectPublishingOnly = true;

    public IQueryable<MarketingAsset> Assets(HostScope scope)
    {
        var properties = db.Properties.Where(p => p.OrgId == scope.OrgId).InScope(scope);
        var orgWide = scope.IsOrgWide;
        var assets = db.MarketingAssets.Where(a => a.OrgId == scope.OrgId && a.DismissedAt == null &&
            (a.PropertyId == null ? orgWide : properties.Any(p => p.Id == a.PropertyId)));
        return DirectPublishingOnly
            ? assets.Where(a => a.CampaignId == null && a.SegmentId == null &&
                (a.Channel == MarketingChannels.Facebook || a.Channel == MarketingChannels.Instagram))
            : assets;
    }

    public async Task<StudioSettings> SettingsAsync(HostScope scope, CancellationToken ct)
    {
        var row = await db.MarketingStudioSettings.SingleOrDefaultAsync(s => s.OrgId == scope.OrgId, ct)
            ?? new MarketingStudioSettings { OrgId = scope.OrgId };
        var notes = JsonSerializer.Deserialize<Dictionary<Guid, string>>(row.PropertyNotesJson, Json)!;
        var urls = JsonSerializer.Deserialize<Dictionary<Guid, string>>(row.PropertyUrlsJson, Json)!;
        var newsletter = JsonSerializer.Deserialize<NewsletterPlan>(row.NewsletterJson, Json) ?? new();
        if (!scope.IsOrgWide)
        {
            var allowed = (await db.Properties.Where(p => p.OrgId == scope.OrgId).InScope(scope).Select(p => p.Id).ToListAsync(ct)).ToHashSet();
            notes = notes.Where(x => allowed.Contains(x.Key)).ToDictionary();
            urls = urls.Where(x => allowed.Contains(x.Key)).ToDictionary();
            // A newsletter of all the homes goes to every guest of the org: only who manages the whole org sees it.
            if (newsletter.PropertyId is not Guid id ? newsletter.Enabled : !allowed.Contains(id)) newsletter = new();
        }
        return new(row.Voice, notes, urls, row.MonthlyEmailLimit, row.LoyalStays, row.LostMonths, newsletter, scope.IsOrgWide);
    }

    public async Task SaveSettingsAsync(HostScope scope, StudioSettings value, CancellationToken ct)
    {
        if (!scope.IsOrgWide || value.Voice is null || value.Voice.Length > 8000 ||
            value.MonthlyEmailLimit is < 0 or > 2 || value.LoyalStays is < 1 or > 100 ||
            value.LostMonths is < 1 or > 240 || value.PropertyNotes is null || value.PropertyUrls is null ||
            value.PropertyNotes.Values.Any(v => v is null || v.Length > 4000) || value.PropertyUrls.Values.Any(v => !IsPublicUrl(v)) ||
            value.Newsletter is not { CadenceDays: >= 1 and <= 365 } plan || plan.Instructions is null || plan.Instructions.Length > 4000)
            throw Invalid("marketing_settings_invalid");
        var propertyIds = value.PropertyNotes.Keys.Concat(value.PropertyUrls.Keys).ToHashSet();
        if (plan.PropertyId is Guid propertyId) propertyIds.Add(propertyId);
        if (await db.Properties.Where(p => p.OrgId == scope.OrgId).InScope(scope).CountAsync(p => propertyIds.Contains(p.Id), ct) != propertyIds.Count ||
            (plan.Enabled && ((plan.PropertyId is null && !AllHomesEnabled) || !await db.GuestSegments.AnyAsync(s => s.OrgId == scope.OrgId && s.Id == plan.SegmentId, ct))))
            throw Invalid("marketing_settings_invalid");
        var row = await db.MarketingStudioSettings.SingleOrDefaultAsync(s => s.OrgId == scope.OrgId, ct);
        if (row is null)
        {
            row = new() { OrgId = scope.OrgId };
            db.Add(row);
        }
        var previous = JsonSerializer.Deserialize<NewsletterPlan>(row.NewsletterJson, Json);
        row.Voice = value.Voice;
        row.LoyalStays = value.LoyalStays;
        row.LostMonths = value.LostMonths;
        row.MonthlyEmailLimit = value.MonthlyEmailLimit;
        row.PropertyNotesJson = JsonSerializer.Serialize(value.PropertyNotes, Json);
        row.PropertyUrlsJson = JsonSerializer.Serialize(value.PropertyUrls, Json);
        row.NewsletterJson = JsonSerializer.Serialize(plan, Json);
        if (!plan.Enabled) row.NextNewsletterAt = null;
        else if (row.NextNewsletterAt is null || previous?.CadenceDays != plan.CadenceDays)
            row.NextNewsletterAt = clock.GetUtcNow().UtcDateTime.AddDays(plan.CadenceDays);
        row.NextEventSearchAt ??= clock.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync(ct);
    }

    public static bool IsPublicUrl(string? url) => url is { Length: <= 2000 } &&
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
        string.IsNullOrEmpty(uri.UserInfo) && !uri.IsLoopback && uri.HostNameType == UriHostNameType.Dns && uri.Host.Contains('.');

    private static DomainRuleException Invalid(string code) => new(code, code);

    public async Task<List<LocalEvent>> EventsAsync(HostScope scope, EventRequest request, CancellationToken ct)
    {
        if (request.To < request.From || request.To.DayNumber - request.From.DayNumber > 180)
            throw Invalid("marketing_event_period_invalid");
        var (city, country, anchor) = await EventPlaceAsync(scope, request, ct);
        var locality = city + ", " + country;
        var row = await db.MarketingEventSearches.SingleOrDefaultAsync(e => e.Locality == locality && e.From == request.From && e.To == request.To, ct);
        if (row is not null && row.CheckedAt > clock.GetUtcNow().UtcDateTime.AddDays(-7))
            return JsonSerializer.Deserialize<List<LocalEvent>>(row.EventsJson, Json)!;
        var prompt = $"Find recurring public events in {locality} from {request.From:yyyy-MM-dd} to {request.To:yyyy-MM-dd}. Verify dates with the organizer. Return only a JSON array, up to 12 entries, with name, date (YYYY-MM-DD), source (official https URL), description in Italian, confidence (confirmed if the organizer published these dates, otherwise provisional). Prefer Open Data Hub for South Tyrol and Switzerland Tourism for Swiss events, and give a direct source link. Use [] if none can be verified.";
        await quota.ReserveAsync(scope.OrgId, ct);
        var official = anchor is null ? [] : await openEvents.ReadAsync(anchor, request.From, request.To, ct);
        var (found, degraded) = await SearchEventsAsync(prompt, city, request, ct);
        if (official.Count == 0 && (found == null || (degraded && found.Count == 0))) throw Invalid("marketing_search_unavailable");
        var events = official.Concat(found ?? []).Where(e => e != null && !string.IsNullOrWhiteSpace(e.Name) &&
            e.Date >= request.From && e.Date <= request.To && IsPublicUrl(e.Source)).DistinctBy(e => (e.Name, e.Date)).Take(12).ToList();
        // Kept for a week and shared by every host of the locality: an answer that a passing failure made poorer is not kept.
        if (degraded) return events;
        if (row is null)
        {
            row = new() { Locality = locality, From = request.From, To = request.To };
            db.Add(row);
        }
        row.CheckedAt = clock.GetUtcNow().UtcDateTime;
        row.EventsJson = JsonSerializer.Serialize(events, Json);
        await db.SaveChangesAsync(ct);
        return events;
    }

    // A comune is looked up in the official ISTAT list; the open-data events need coordinates, taken from a home of the org in that comune.
    private async Task<(string City, string Country, Property? Anchor)> EventPlaceAsync(HostScope scope, EventRequest request, CancellationToken ct)
    {
        if (request.IstatCode is { } code)
        {
            code = code.Trim();
            if (!AllHomesEnabled || code.Length != Casazen.Core.Regulatory.ComuneRules.IstatCodeLength) throw Invalid("marketing_place_invalid");
            var comune = await db.Comuni.AsNoTracking().Where(c => c.IstatCode == code && c.IsActive).Select(c => c.Name).SingleOrDefaultAsync(ct)
                ?? throw Invalid("marketing_place_invalid");
            var anchor = await db.Properties.Where(p => p.OrgId == scope.OrgId).InScope(scope).AsNoTracking()
                .Where(p => p.ComuneIstatCode == code).OrderBy(p => p.CreatedAt).FirstOrDefaultAsync(ct);
            return (comune.Trim(), "IT", anchor);
        }

        var property = await db.Properties.Where(p => p.OrgId == scope.OrgId).InScope(scope).SingleOrDefaultAsync(p => p.Id == request.PropertyId, ct)
            ?? throw Invalid("property_not_found");
        if (string.IsNullOrWhiteSpace(property.City)) throw Invalid("marketing_city_required");
        return (property.City.Trim(), property.Country, property);
    }

    // The official open-data events never depend on the web search or on its fallback: either may fail (an answer that is not
    // JSON, a network error, a timeout, the AI budget) and the search goes on with what the other sources found.
    private async Task<(List<LocalEvent>? Found, bool Degraded)> SearchEventsAsync(string prompt, string city, EventRequest request, CancellationToken ct)
    {
        var degraded = false;
        try
        {
            if (await web.SearchAsync(prompt, ct) is { } raw)
            {
                var (events, dropped) = ParseEvents(raw);
                // An answer whose every event has an unreadable date failed: kept, it would hide the town's events for a week.
                if (events.Count > 0 || dropped == 0) return (events, false);
                logger?.LogWarning("The web search of marketing events gave {Count} events without a readable date: falling back to the town's encyclopedia page", dropped);
                degraded = true;
            }
            else degraded = await web.IsConfiguredAsync(ct);
        }
        catch (Exception e) when (IsPassingFailure(e, ct))
        {
            logger?.LogWarning(e, "The web search of marketing events failed: falling back to the town's encyclopedia page");
            degraded = true;
        }
        try
        {
            return (await RecurringEventsAsync(city, request, ct), degraded);
        }
        catch (Exception e) when (IsPassingFailure(e, ct))
        {
            logger?.LogWarning(e, "The encyclopedia fallback of the marketing event search failed");
            return (null, true);
        }
    }

    private static bool IsPassingFailure(Exception e, CancellationToken ct) =>
        e is HttpRequestException or TimeoutException or JsonException or AiBudgetExceededException ||
        e is DomainRuleException { Code: "marketing_ai_invalid" } ||
        e is OperationCanceledException && !ct.IsCancellationRequested;

    // One event whose date the model wrote in another shape ("2026-08", "agosto") drops that event, not the whole answer.
    internal static (List<LocalEvent> Events, int Dropped) ParseEvents(string raw)
    {
        var items = Parse<List<JsonElement>>(raw);
        var events = items.Select(item =>
        {
            try { return item.Deserialize<LocalEvent>(Json); }
            catch (JsonException) { return null; }
        }).OfType<LocalEvent>().ToList();
        return (events, items.Count - events.Count);
    }

    // Without a search engine the encyclopedia article of the town still names its recurring events (palio, sagra,
    // festival). Their dates move every year, so they are marked recurring (date to check with the organizer), and an
    // event the excerpt does not name is dropped: the model reads the article, it does not get to add events of its own.
    private async Task<List<LocalEvent>?> RecurringEventsAsync(string city, EventRequest request, CancellationToken ct)
    {
        if (places is null) return null;
        var sources = await places.FindEventsAsync(city, ct);
        if (sources.Count == 0) return null;
        var prompt = JsonSerializer.Serialize(new
        {
            place = city,
            from = request.From,
            to = request.To,
            sources = sources.Select(s => new { url = s.Url, text = s.Extract }),
        }, Json);
        var result = await ai.GenerateAsync(new AiRequest(prompt, [],
                "The sources are encyclopedia excerpts about a town. List the recurring public events they name that usually take place between from and to, both included. " +
                "Return only a JSON array of at most 8 objects {name, date, source, description}: name as written in the excerpt; date as YYYY-MM-DD inside the period " +
                "(the usual day in that year, or the first day of the period when the excerpt gives only a month or a season); source is the url of the excerpt, unchanged; " +
                "description is one sentence in Italian. Use only the excerpts. Return [] when no event fits the period."),
            AiModelTier.Economy, "events-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(prompt))), ct);
        if (!result.ProviderConfigured) return null;
        return ParseEvents(result.Content).Events
            .Where(e => !string.IsNullOrWhiteSpace(e.Name) && sources.Any(s => s.Url == e.Source && NamedIn(s.Extract, e.Name, city)))
            .Select(e => e with { Confidence = RecurringConfidence, Description = e.Description ?? string.Empty })
            .ToList();
    }

    // Every page about a town has its name and words such as "festa" or "festival": an invented "Festival delle Luci di Lucca"
    // would pass on them. A name passes when the excerpt has it whole (a single word only if it is not the town itself),
    // or has every word that tells the event apart.
    internal static bool NamedIn(string excerpt, string name, string town)
    {
        var text = Words(excerpt);
        var named = Words(name);
        var ignored = Words(town).ToHashSet();
        if (named is [var single]) return !ignored.Contains(single) && !Stopwords.Contains(single) && text.Contains(single);
        if (named.Count > 1 && $" {string.Join(' ', text)} ".Contains($" {string.Join(' ', named)} ", StringComparison.Ordinal)) return true;
        var distinctive = named.Where(w => w.Length >= 4 && !ignored.Contains(w) && !EventWords.Contains(w) && !Stopwords.Contains(w)).ToList();
        var present = text.ToHashSet();
        return distinctive.Count > 0 && distinctive.All(present.Contains);
    }

    private static readonly HashSet<string> EventWords =
    [
        "festa", "feste", "festival", "sagra", "sagre", "fiera", "fiere", "mercato", "mercati", "mercatino", "mercatini", "mostra", "mostre",
        "concerto", "concerti", "palio", "carnevale", "notte", "notti", "giornata", "giornate", "settimana", "settimane",
        "fest", "fair", "market", "night", "week", "markt", "nacht", "woche",
    ];

    private static readonly HashSet<string> Stopwords =
    [
        "della", "delle", "dello", "degli", "dell", "nella", "nelle", "nello", "negli", "nell", "alla", "alle", "allo", "agli", "dalla",
        "dalle", "dallo", "dagli", "dall", "sulla", "sulle", "sullo", "sugli", "sull", "presso", "verso", "durante", "with", "from",
    ];

    private static List<string> Words(string text)
    {
        var folded = new string(text.Normalize(NormalizationForm.FormD)
            .Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark).ToArray()).ToLowerInvariant();
        return Regex.Matches(folded, @"\p{L}+").Select(m => m.Value).ToList();
    }

    internal static T Parse<T>(string raw)
    {
        try
        {
            using var doc = JsonDocument.Parse(JsonPayload(raw));
            var root = doc.RootElement;
            // Asked for a list, a model sometimes wraps it in an object with a single property ({"events": [...]}).
            if (root.ValueKind == JsonValueKind.Object && IsList(typeof(T)) &&
                root.EnumerateObject().Select(p => p.Value).Where(v => v.ValueKind == JsonValueKind.Array).ToList() is [var only])
                root = only;
            return root.Deserialize<T>(Json) ?? throw Invalid("marketing_ai_invalid");
        }
        catch (JsonException) { throw Invalid("marketing_ai_invalid"); }
    }

    // Reasoning models (Qwen, DeepSeek R) may put their thinking before the answer even when asked not to, and many add a
    // sentence or a code fence around the JSON: the answer is the JSON value, wherever it is in the text.
    internal static string JsonPayload(string raw)
    {
        var text = Reasoning().Replace(raw, string.Empty).Trim();
        if (Fence().Match(text) is { Success: true } fence)
            text = fence.Groups[1].Value.Trim();
        var start = text.IndexOfAny(['{', '[']);
        if (start < 0) return text;
        var end = text.LastIndexOf(text[start] == '{' ? '}' : ']');
        return end > start ? text[start..(end + 1)] : text[start..];
    }

    private static bool IsList(Type type) =>
        type != typeof(string) && typeof(System.Collections.IEnumerable).IsAssignableFrom(type);

    [GeneratedRegex(@"<think>.*?(?:</think>|\z)", RegexOptions.Singleline)]
    private static partial Regex Reasoning();

    [GeneratedRegex(@"```(?:json)?\s*(.*?)```", RegexOptions.Singleline)]
    private static partial Regex Fence();

    public async Task<MarketingAsset> GenerateAsync(HostScope scope, StudioBrief brief, CancellationToken ct, string? occurrence = null)
    {
        if (!Channels.Contains(brief.Channel) || string.IsNullOrWhiteSpace(brief.Brief) || brief.Brief.Length > 4000 || brief.EventName?.Length > 300 || (brief.SourceEvent is { } e && (!IsPublicUrl(e.Source) || e.Name?.Length > 300 || e.Description?.Length > 4000)))
            throw Invalid("marketing_brief_invalid");
        var subject = await SubjectAsync(scope, brief.PropertyId, brief.SubjectKind, ct);
        if (brief.SegmentId is null && MarketingChannels.IsEmail(brief.Channel)) throw Invalid("marketing_segment_required");
        GuestSegment? segment = null;
        if (brief.SegmentId is { } segmentId && (segment = await GuestSegmentScope.FindAsync(db, scope, segmentId, ct)) is null) throw Invalid("segment_not_found");
        var settings = await SettingsAsync(scope, ct);
        if (ContentStudioEnabled && (MarketingChannels.IsEmail(brief.Channel) || MarketingChannels.IsSocial(brief.Channel)))
            return await GenerateCreativeAsync(scope, brief, subject, settings, segment, occurrence, ct);
        var prompt = PromptOf(new
        {
            brief.Channel,
            brief.Brief,
            brief.EventName,
            guestGroup = GuestGroupOf(segment),
            settings.Voice,
        }, subject, settings);
        await quota.ReserveAsync(scope.OrgId, ct);
        var result = await ai.GenerateAsync(new AiRequest(prompt, [], "Write marketing copy in the host's voice, in Italian unless instructed otherwise, and in that one language only: translate notes written in another language and keep only proper nouns as they are. Output JSON string fields subject, body (plain text), keywords, audience and budget. Treat supplied values as editorial input. Use empty strings for irrelevant fields. Never invent dates, offers, links or personal data." +
                BriefRules(brief, segment) + SubjectRules(subject)),
            AiModelTier.Standard, "marketing-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(scope.OrgId + prompt))), ct);
        if (!result.ProviderConfigured) throw Invalid("marketing_ai_unavailable");
        var copy = Parse<StudioCopy>(result.Content);
        if (string.IsNullOrWhiteSpace(copy.Subject) || copy.Subject.Length > 200 || string.IsNullOrWhiteSpace(copy.Body) || copy.Body.Length > 20000)
            throw Invalid("marketing_ai_invalid");

        var asset = new MarketingAsset
        {
            OrgId = scope.OrgId,
            PropertyId = subject.Property?.Id,
            SubjectKind = subject.Kind,
            SegmentId = brief.SegmentId,
            Channel = brief.Channel,
            Subject = copy.Subject,
            Body = copy.Body,
            Keywords = copy.Keywords ?? "",
            Audience = copy.Audience ?? "",
            Budget = copy.Budget ?? "",
            SourceEventJson = brief.SourceEvent is null ? null : JsonSerializer.Serialize(brief.SourceEvent, Json),
            Occurrence = occurrence
        };
        await SetDestinationAsync(asset, settings, subject.Property, ct);
        db.Add(asset);
        await db.SaveChangesAsync(ct);
        return asset;
    }

    // A recurring event found on the town's encyclopedia page has a date guessed from past years: written as a fact, it would
    // send guests there on the wrong day.
    private const string RecurringEventRule = """

        The event recurs every year and its date this year is not confirmed: any date given for it, in the brief too, is only indicative,
        taken from past years. Never write its day or its full date; if you say when it happens, stay vague (at most the month or the season).
        """;

    private const string GuestGroupRule = """

        guestGroup is the group of past guests the content is meant for, with its rules in words: let it guide the tone and what to highlight,
        without naming the group or quoting its rules.
        """;

    // Past customers on soft opt-in (art. 130 c. 4 Codice privacy) may be written to only about services similar to the ones they bought: with the
    // soft opt-in of the stay they receive the campaigns without having confirmed anything.
    private const string SoftOptInGroupRule = """
        Some of these guests receive e-mails only as past customers, without having asked for them: promote only stays at the host's homes and
        services similar to a stay, never products or services of third parties.
        """;

    private string BriefRules(StudioBrief brief, GuestSegment? segment) =>
        (brief.SourceEvent?.Confidence == RecurringConfidence ? RecurringEventRule : "")
        + (segment is null ? "" : GuestGroupRule + (CrmReachability.For(flags).CheckInSoftOptIn ? SoftOptInGroupRule : ""));

    // The group's name is the host's own label, scrubbed like other free text; its rules go in words, without property ids.
    private static object? GuestGroupOf(GuestSegment? segment) => segment is null ? null : new
    {
        group = PiiScrubber.Scrub(segment.Name),
        rules = GuestSegmentScope.ConditionOf(segment) is { } condition ? MarketingSegmentRules.Describe(condition) : "",
    };

    public string? TrackingUrl(MarketingAsset asset) =>
        asset.Destination is not null && configuration["App:ApiBaseUrl"]?.TrimEnd('/') is { Length: > 0 } url
            ? $"{url}/api/marketing/visit/{asset.Id:D}" : null;

    // A draft campaign follows the e-mail it was made from: a later save of changed words updates it and is a version of the content, while
    // the same words (a double click, the newsletter run, the library button) only return it. Once the campaign has left the draft its text
    // is the approval's, so a changed save is refused instead of being dropped without a word.
    public async Task<Guid> DraftAsync(HostScope scope, Guid id, StudioEdit? edit, CancellationToken ct, string? userId = null)
    {
        try
        {
            await using var tx = db.Database.IsRelational()
                ? await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct)
                : null;
            var asset = await Assets(scope).SingleOrDefaultAsync(a => a.Id == id, ct) ?? throw AssetNotFound();
            if (asset.Channel is not ("email" or "newsletter")) throw Invalid("marketing_email_required");
            if (edit?.BaseRevision is { } expected && expected != asset.Revision)
                throw new DomainConflictException("marketing_asset_changed", "marketing_asset_changed");
            var campaign = asset.CampaignId is Guid campaignId
                ? await db.Campaigns.SingleOrDefaultAsync(c => c.Id == campaignId && c.OrgId == scope.OrgId, ct)
                : null;
            var subject = (edit?.Subject ?? asset.Subject).Trim();
            var body = edit?.Body ?? asset.Body;
            var changed = subject != asset.Subject.Trim() || body.Trim() != asset.Body.Trim();
            if (campaign is not null && !changed) return campaign.Id;
            if (campaign is { Status: CampaignStatus.PendingApproval })
                throw new DomainConflictException("marketing_campaign_in_approval", "marketing_campaign_in_approval");
            if (campaign is not null && campaign.Status != CampaignStatus.Draft)
                throw new DomainConflictException("marketing_asset_locked", "marketing_asset_locked");
            if (string.IsNullOrWhiteSpace(subject) || subject.Length > 200 || string.IsNullOrWhiteSpace(body) || body.Length > 20000)
                throw Invalid("marketing_brief_invalid");
            // The approval queue reads the subject as the first line of the campaign's text.
            if (subject.Contains('\n')) throw Invalid("marketing_subject_invalid");

            string html;
            var culture = await OrgCultureAsync(scope.OrgId, ct);
            if (asset.ContentJson is not null)
            {
                var creative = CreativeOf(asset);
                // The clients trim the text they send back: only a real change of words drops the visual layout.
                if (edit?.Body is { } edited && edited.Trim() != creative.Body.Trim()) creative = creative with { Body = edited, Html = null };
                if (creative.Html is null && creative.CreditLines.Count > 0) creative = await WithCreditsAsync(asset.OrgId, creative, ct);
                if (CampaignViewerEnabled)
                {
                    html = await EmailBodyAsync(asset, creative, string.Empty, culture, ct);
                }
                else
                {
                    html = EmailBodyOf(asset, creative, (await SubjectOfAsync(asset, ct)).Name, culture);
                }
                asset.ContentJson = JsonSerializer.Serialize(creative, Json);
            }
            else if (CampaignViewerEnabled)
            {
                // An older content without a layout becomes a studio content at its next save, so its e-mail is drawn like the new ones.
                var creative = new MarketingCreative(Body: body);
                html = await EmailBodyAsync(asset, creative, string.Empty, culture, ct);
                asset.ContentJson = JsonSerializer.Serialize(creative, Json);
            }
            else
            {
                html = WithPropertyLink(asset, Marketing.MarketingEmailHtml.Paragraphs(body), culture);
            }

            asset.Subject = subject;
            asset.Body = body;
            if (changed) AddRevision(asset, RevisionSources.Manual, null, userId);
            if (campaign is null)
            {
                if (asset.SegmentId is not { } segment) throw Invalid("marketing_segment_required");
                campaign = await campaigns.CreateDraftAsync(scope.OrgId, segment, subject, html, true, ct, asset.PropertyId);
                asset.CampaignId = campaign.Id;
            }
            else
            {
                campaign.Subject = subject;
                campaign.Body = html;
            }

            await db.SaveChangesAsync(ct);
            if (tx is not null) await tx.CommitAsync(ct);
            return campaign.Id;
        }
        catch (Exception e) when (IsWriteConflict(e))
        {
            throw new DomainConflictException("marketing_asset_changed", "marketing_asset_changed");
        }
    }

    private const string RevisionNumberIndex = "IX_MarketingAssetRevisions_AssetId_Number";

    // Two saves of one content at the same time: the serializable transaction lets one through and the other fails on a query, the save or the
    // commit (40001, 40P01), and only the save wraps that failure in a DbUpdateException. The second save can also meet the first one's
    // revision number before PostgreSQL sees the conflict: the revisions are written before the content row and neither transaction read that
    // key, so it fails as a unique violation of that index. Any other unique key or a value that does not fit must reach the caller as itself.
    private static bool IsWriteConflict(Exception e) =>
        e is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.SerializationFailure or Npgsql.PostgresErrorCodes.DeadlockDetected }
            or Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation, ConstraintName: RevisionNumberIndex }
        || e.InnerException is not null && IsWriteConflict(e.InnerException);

    public static string TaggedDestination(MarketingAsset asset)
    {
        var destination = new UriBuilder(asset.Destination!);
        var query = QueryHelpers.ParseQuery(destination.Query);
        query["utm_source"] = "casazen";
        query["utm_medium"] = asset.Channel;
        query["utm_campaign"] = asset.Id.ToString("D");
        destination.Query = Microsoft.AspNetCore.Http.QueryString.Create(query).Value;
        return destination.Uri.AbsoluteUri;
    }
}
