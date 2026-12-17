using Casazen.Core.Assistant;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.GuestPortal;
using Casazen.Core.Services;
using Casazen.Core.SiteProfile;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.GuestPortal;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Services;

/// <inheritdoc cref="IAssistantKnowledgeService"/>
/// <remarks>
/// <para><b>Tenant and reach.</b> Every query names the organization on top of the tenant filter of the context. An entry is looked up together with the property it was
/// asked through (<see cref="FindEntryAsync"/>): an id of another property's entry, of an organization-wide one asked through a property, or of a property's one asked
/// through the organization's routes, is 404 <c>assistant_entry_not_found</c>, the same as an id that does not exist. A property that is not the organization's is 404
/// <c>property_not_found</c>.</para>
/// <para><b>The text is the host's and is never logged.</b> It is encrypted at rest by the converter of the column; the log lines carry ids. Every change grows the
/// version of the instructions in the same save (<see cref="IAssistantRulesService.BumpVersionAsync"/>), and only when something changed.</para>
/// </remarks>
public sealed class AssistantKnowledgeService(
    AppDbContext db,
    IAssistantRulesService rules,
    ILogger<AssistantKnowledgeService> logger,
    TimeProvider? timeProvider = null,
    GuestHouseGuideStorage? guides = null,
    IFeatureFlags? featureFlags = null,
    IPropertyService? properties = null) : IAssistantKnowledgeService
{
    public const string EntryNotFoundCode = "assistant_entry_not_found";

    public const string EntryInvalidCode = "assistant_entry_invalid";

    public const string ConflictNotFoundCode = "assistant_conflict_not_found";

    public const string ConflictNotResolvableCode = "assistant_conflict_not_resolvable";

    private bool GuideKnowledge => guides is not null && featureFlags?.IsEnabled(FeatureFlags.AssistantHouseGuideKnowledge) == true;

    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    public async Task<AssistantKnowledgeView> GetViewAsync(Guid orgId, Guid propertyId, string? language, CancellationToken ct = default)
    {
        var property = await FindPropertyAsync(orgId, propertyId, ct);
        var resolved = ListingKnowledgeBuilder.ResolveLanguage(language);
        var facts = ListingKnowledgeBuilder.Build(property, SitePropertyProfileJson.Parse(property.SiteProfileJson), resolved);

        var entries = await db.PropertyKnowledgeEntries.AsNoTracking()
            .Where(e => e.OrgId == orgId && (e.PropertyId == propertyId || e.PropertyId == null))
            .OrderBy(e => e.Topic)
            .ThenBy(e => e.PropertyId == null ? 1 : 0)
            .ThenBy(e => e.CreatedAt)
            .ThenBy(e => e.Id)
            .ToListAsync(ct);

        var guide = GuideOf(property);
        var guideFacts = HouseGuideKnowledgeBuilder.Build(guide, resolved);
        var topicsWithData = facts.Select(fact => fact.Topic)
            .Concat(guideFacts.Select(fact => fact.Topic))
            .Concat(entries.Where(e => e.IsActive).Select(e => e.Topic));
        return new AssistantKnowledgeView(
            propertyId,
            resolved,
            facts,
            [.. entries.Select(entry => ItemOf(entry, inherited: entry.PropertyId is null))],
            ListingKnowledgeBuilder.TopicsWithoutData(topicsWithData),
            guideFacts,
            KnowledgeConflicts.Detect(property, guide));
    }

    public async Task<IReadOnlyList<KnowledgeConflict>> ConflictsAsync(Guid orgId, Guid propertyId, CancellationToken ct = default)
    {
        var property = await FindPropertyAsync(orgId, propertyId, ct);
        return KnowledgeConflicts.Detect(property, GuideOf(property));
    }

    public async Task<IReadOnlyList<KnowledgeConflict>> ResolveConflictAsync(
        Guid orgId,
        Guid propertyId,
        string code,
        KnowledgeSide keep,
        string userId,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        var stored = await FindPropertyAsync(orgId, propertyId, ct);
        var guide = GuideOf(stored);
        var conflict = KnowledgeConflicts.Detect(stored, guide).FirstOrDefault(c => c.Code == code) ?? throw ConflictNotFound();

        if (keep == KnowledgeSide.Listing)
        {
            if (conflict.GuideProposal is not { } text || guide is null)
                throw NotResolvable();

            var next = conflict.Code switch
            {
                KnowledgeConflicts.CheckInTime => guide with { CheckInHours = text },
                KnowledgeConflicts.CheckOutTime => guide with { CheckOutHours = text },
                _ => throw NotResolvable(),
            };
            next = next with { Content = guide.ContentAfterPlainTextEdit(next), EditVersion = null };
            var before = stored.GuestHouseGuideJson;
            var json = guides!.Protect(propertyId, next);
            // The guide editor writes the same column: a save in between wins, and this answer says the conflict is gone or still there.
            await db.Properties.Where(p => p.OrgId == orgId && p.Id == propertyId && p.GuestHouseGuideJson == before)
                .ExecuteUpdateAsync(setters => setters.SetProperty(p => p.GuestHouseGuideJson, json), ct);
        }
        else if (keep == KnowledgeSide.Guide)
        {
            if (conflict.ListingProposal is not { } time || properties is null)
                throw NotResolvable();

            var property = await properties.GetPropertyRecordAsync(propertyId);
            if (property is null || property.OrgId != orgId)
                throw AssistantStore.PropertyNotFound();

            if (conflict.Code == KnowledgeConflicts.CheckInTime)
                property.CheckInFrom = time;
            else if (conflict.Code == KnowledgeConflicts.CheckOutTime)
                property.CheckOutBy = time;
            else
                throw NotResolvable();

            await properties.UpdatePropertyAsync(property);
        }
        else
        {
            throw NotResolvable();
        }

        await rules.BumpVersionAsync(orgId, ct);
        await AssistantStore.SaveAsync(db, ct);
        logger.LogInformation("Knowledge conflict {Code} of property {PropertyId} (org {OrgId}) resolved keeping the {Side} by {UserId}", code, propertyId, orgId, keep, userId);
        return await ConflictsAsync(orgId, propertyId, ct);
    }

    public async Task<IReadOnlyList<KnowledgeEntryItem>> ListOrganizationEntriesAsync(Guid orgId, CancellationToken ct = default)
    {
        var entries = await db.PropertyKnowledgeEntries.AsNoTracking()
            .Where(e => e.OrgId == orgId && e.PropertyId == null)
            .OrderBy(e => e.Topic)
            .ThenBy(e => e.CreatedAt)
            .ThenBy(e => e.Id)
            .ToListAsync(ct);
        return [.. entries.Select(entry => ItemOf(entry, inherited: false))];
    }

    public async Task<KnowledgeEntryItem> CreateEntryAsync(
        Guid orgId,
        Guid? propertyId,
        KnowledgeEntryInput entry,
        string userId,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        var clean = Validate(entry);
        if (propertyId is { } id)
            await AssistantStore.EnsurePropertyAsync(db, orgId, id, ct);

        var now = Now();
        var created = new PropertyKnowledgeEntry
        {
            OrgId = orgId,
            PropertyId = propertyId,
            Topic = clean.Topic,
            Kind = clean.Kind,
            Source = KnowledgeSource.Custom,
            Title = clean.Title,
            Text = clean.Text,
            Language = clean.Language,
            IsActive = clean.IsActive,
            CreatedByUserId = userId,
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.PropertyKnowledgeEntries.Add(created);
        await rules.BumpVersionAsync(orgId, ct);
        await AssistantStore.SaveAsync(db, ct);

        logger.LogInformation("Assistant knowledge entry {EntryId} of org {OrgId} created", created.Id, orgId);
        return ItemOf(created, inherited: false);
    }

    public async Task<KnowledgeEntryItem> UpdateEntryAsync(
        Guid orgId,
        Guid? propertyId,
        Guid entryId,
        KnowledgeEntryInput entry,
        string userId,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        var clean = Validate(entry);
        var stored = await FindEntryAsync(orgId, propertyId, entryId, ct) ?? throw EntryNotFound();

        var changed = stored.Topic != clean.Topic
                      || stored.Kind != clean.Kind
                      || stored.Title != clean.Title
                      || stored.Text != clean.Text
                      || stored.Language != clean.Language
                      || stored.IsActive != clean.IsActive;
        if (changed)
        {
            stored.Topic = clean.Topic;
            stored.Kind = clean.Kind;
            stored.Title = clean.Title;
            stored.Text = clean.Text;
            stored.Language = clean.Language;
            stored.IsActive = clean.IsActive;
            stored.UpdatedAt = Now();
            await rules.BumpVersionAsync(orgId, ct);
            await AssistantStore.SaveAsync(db, ct);
            logger.LogInformation("Assistant knowledge entry {EntryId} of org {OrgId} changed", stored.Id, orgId);
        }

        return ItemOf(stored, inherited: false);
    }

    public async Task DeleteEntryAsync(Guid orgId, Guid? propertyId, Guid entryId, CancellationToken ct = default)
    {
        var stored = await FindEntryAsync(orgId, propertyId, entryId, ct) ?? throw EntryNotFound();

        db.PropertyKnowledgeEntries.Remove(stored);
        await rules.BumpVersionAsync(orgId, ct);
        await AssistantStore.SaveAsync(db, ct);

        logger.LogInformation("Assistant knowledge entry {EntryId} of org {OrgId} deleted", entryId, orgId);
    }

    public async Task<IReadOnlyList<RetrievedFact>> RetrieveAsync(
        Guid orgId,
        Guid propertyId,
        IReadOnlyCollection<KnowledgeTopic> topics,
        string? language,
        CancellationToken ct = default)
    {
        if (topics is null || topics.Count == 0)
            return [];

        var wanted = topics.Distinct().ToList();
        var property = await FindPropertyAsync(orgId, propertyId, ct);
        var resolved = ListingKnowledgeBuilder.ResolveLanguage(language);

        var facts = new List<(int Rank, RetrievedFact Fact)>();
        foreach (var fact in ListingKnowledgeBuilder.Build(property, SitePropertyProfileJson.Parse(property.SiteProfileJson), resolved))
        {
            if (wanted.Contains(fact.Topic))
                facts.Add((0, new RetrievedFact(fact.Topic, fact.Text, fact.SourceField, null, false)));
        }

        foreach (var fact in HouseGuideKnowledgeBuilder.Build(GuideOf(property), resolved))
        {
            if (wanted.Contains(fact.Topic))
                facts.Add((0, new RetrievedFact(fact.Topic, fact.Text, fact.SourceField, null, false)));
        }

        var entries = await db.PropertyKnowledgeEntries.AsNoTracking()
            .Where(e => e.OrgId == orgId && e.IsActive && wanted.Contains(e.Topic) && (e.PropertyId == propertyId || e.PropertyId == null))
            .OrderBy(e => e.CreatedAt)
            .ThenBy(e => e.Id)
            .ToListAsync(ct);

        // An organization-wide entry applies unless the property has an entry of its own with the same topic and kind.
        var own = entries.Where(e => e.PropertyId == propertyId).ToList();
        var ownKeys = own.Select(e => (e.Topic, e.Kind)).ToHashSet();
        var inherited = entries.Where(e => e.PropertyId is null && !ownKeys.Contains((e.Topic, e.Kind)));

        foreach (var topic in own.Concat(inherited).GroupBy(e => e.Topic))
        {
            var inLanguage = topic.Where(e => e.Language is null || e.Language.Equals(resolved, StringComparison.OrdinalIgnoreCase)).ToList();
            var chosen = inLanguage.Count > 0 ? inLanguage : topic.ToList();
            foreach (var entry in chosen)
            {
                var isInherited = entry.PropertyId is null;
                facts.Add((isInherited ? 2 : 1, new RetrievedFact(entry.Topic, entry.Text, null, entry.Id, isInherited)));
            }
        }

        return [.. facts.OrderBy(item => (int)item.Fact.Topic).ThenBy(item => item.Rank).Select(item => item.Fact)];
    }

    /// <summary>The property of the organization, whole (the facts are built from it); 404 <c>property_not_found</c> otherwise.</summary>
    private async Task<Property> FindPropertyAsync(Guid orgId, Guid propertyId, CancellationToken ct) =>
        await db.Properties.AsNoTracking().FirstOrDefaultAsync(p => p.OrgId == orgId && p.Id == propertyId, ct)
        ?? throw AssistantStore.PropertyNotFound();

    /// <summary>The house guide of the property, when the assistant reads it; a guide that cannot be decrypted is no guide (logged, never thrown).</summary>
    private GuestHouseGuide? GuideOf(Property property)
    {
        if (!GuideKnowledge || property.GuestHouseGuideJson is null)
            return null;

        try
        {
            return guides!.Read(property.Id, property.GuestHouseGuideJson);
        }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or System.Text.Json.JsonException)
        {
            logger.LogWarning("The house guide of property {PropertyId} could not be read for the assistant ({ErrorType})", property.Id, ex.GetType().Name);
            return null;
        }
    }

    private static NotFoundException ConflictNotFound() =>
        new("The conflict was not found") { Code = ConflictNotFoundCode, MessageKey = "AssistantConflictNotFound" };

    private static DomainRuleException NotResolvable() => new(ConflictNotResolvableCode, "AssistantConflictNotResolvable");

    private Task<PropertyKnowledgeEntry?> FindEntryAsync(Guid orgId, Guid? propertyId, Guid entryId, CancellationToken ct) =>
        propertyId is { } id
            ? db.PropertyKnowledgeEntries.FirstOrDefaultAsync(e => e.OrgId == orgId && e.Id == entryId && e.PropertyId == id, ct)
            : db.PropertyKnowledgeEntries.FirstOrDefaultAsync(e => e.OrgId == orgId && e.Id == entryId && e.PropertyId == null, ct);

    private DateTime Now() => _clock.GetUtcNow().UtcDateTime;

    private static CleanEntry Validate(KnowledgeEntryInput input)
    {
        ArgumentNullException.ThrowIfNull(input);

        if (input.Topic is not { } topic || !Enum.IsDefined(topic) || input.Kind is not { } kind || !Enum.IsDefined(kind))
            throw Invalid();

        var text = GuestMessageRules.NormalizeText(input.Text);
        if (text is null || text.Length > PropertyKnowledgeEntry.TextMaxLength)
            throw Invalid();

        var title = input.Title?.Trim();
        if (string.IsNullOrEmpty(title))
            title = null;
        if (title is not null && (title.Length > PropertyKnowledgeEntry.TitleMaxLength || title.Any(char.IsControl)))
            throw Invalid();

        if (kind == KnowledgeEntryKind.Faq && title is null)
            throw Invalid();

        var language = string.IsNullOrWhiteSpace(input.Language) ? null : input.Language;
        if (language is not null && !(language.Length == 2 && language.All(c => c is >= 'a' and <= 'z')))
            throw Invalid();

        return new CleanEntry(topic, kind, title, text, language, input.IsActive ?? true);
    }

    private static KnowledgeEntryItem ItemOf(PropertyKnowledgeEntry entry, bool inherited) => new(
        entry.Id,
        entry.PropertyId,
        entry.Topic,
        entry.Kind,
        entry.Source,
        entry.Title,
        entry.Text,
        entry.Language,
        entry.LessonId,
        entry.IsActive,
        inherited,
        entry.CreatedAt,
        entry.UpdatedAt);

    private static NotFoundException EntryNotFound() =>
        new("The knowledge entry was not found") { Code = EntryNotFoundCode, MessageKey = "AssistantEntryNotFound" };

    private static DomainRuleException Invalid() => new(EntryInvalidCode, "AssistantEntryInvalid");

    private sealed record CleanEntry(KnowledgeTopic Topic, KnowledgeEntryKind Kind, string? Title, string Text, string? Language, bool IsActive);
}
