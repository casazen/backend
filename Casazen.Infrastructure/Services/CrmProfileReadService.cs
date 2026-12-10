using Casazen.Core.Authorization;
using Casazen.Core.Bookings;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Models;
using Casazen.Core.Options;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Services;

/// <inheritdoc cref="ICrmProfileReadService"/>
/// <remarks>
/// <list type="bullet">
/// <item><b>Scope is in the statement.</b> The profiles of a caller who reaches some properties are narrowed by <c>InScope</c> (one <c>EXISTS</c>
/// on the bookings it reaches) and by the properties linked without a booking (<c>LinkedPropertyIdsJson</c>); the list sorts, filters and counts the stays with sub-queries over those same bookings, so a page costs the same
/// queries whatever the number of profiles, and the figures of a limited caller never come from the totals stored on the profile. The merge of two
/// profiles is decided on the ones the caller reaches <b>in full</b> (<see cref="ProfilesWhollyInScope"/>): it moves every guest and every contact.</item>
/// <item><b>Few queries for a page.</b> The profiles of the page are found first (ids only); then one query each for their data, the guests that
/// give the name, the bookings, the contacts and the merge proposals, all by the ids of the page.</item>
/// <item><b>Keyed search.</b> The names are searched in clear (they are not encrypted); an e-mail address or a phone number is found only by its
/// keyed hash (<see cref="ICrmContactIndex"/>), because the contacts are encrypted. Nothing of the search text is logged.</item>
/// <item><b>Privacy.</b> The guest columns read are the id, the name and the dates of creation and erasure: no document, birth date, place of birth,
/// <see cref="StayGuest"/> or Alloggiati field. A guest that is erased gives no name, and the contacts it gave are not shown.</item>
/// </list>
/// </remarks>
public sealed class CrmProfileReadService(
    AppDbContext db,
    ICrmContactIndex contactIndex,
    IOptions<CrmOptions> options,
    TimeProvider timeProvider,
    ILogger<CrmProfileReadService> logger,
    IFeatureFlags? featureFlags = null) : ICrmProfileReadService
{
    private readonly CrmReachability _reachability = CrmReachability.For(featureFlags);

    private const int MaxSearchLength = 100;

    private const int MaxSearchWords = 5;

    private const int MaxFilterLength = 100;

    public IQueryable<GuestCrmProfile> ProfilesInScope(HostScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);

        var orgId = scope.OrgId;
        var live = db.GuestCrmProfiles.Where(profile => profile.OrgId == orgId && profile.MergedIntoProfileId == null);
        if (scope.IsOrgWide) return live;
        var reachable = db.Properties.Where(p => p.OrgId == orgId).InScope(scope).Select(p => p.Id.ToString());
        var linked = live.Where(profile => reachable.Any(propertyId => profile.LinkedPropertyIdsJson.Contains(propertyId)));
        return live.InScope(scope, db.Bookings).Union(linked);
    }

    public IQueryable<GuestCrmProfile> ProfilesWhollyInScope(HostScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);

        var reached = ProfilesInScope(scope);
        if (scope.IsOrgWide)
            return reached;

        var orgId = scope.OrgId;
        var stays = BookingsInScope(scope);
        var guests = db.Guests.Where(guest => guest.OrgId == orgId && guest.GuestCrmProfileId != null);
        var contacts = db.GuestContacts.Where(contact => contact.OrgId == orgId && contact.GuestCrmProfileId != null);
        var visible = CrmProfileContactReader.VisibleTo(db, scope);
        var inScope = db.Properties.Where(p => p.OrgId == orgId).InScope(scope).Select(p => p.Id);
        var outside = db.Properties.Where(p => p.OrgId == orgId && !inScope.Contains(p.Id)).Select(p => p.Id.ToString());
        return reached.Where(profile => !guests.Any(guest => guest.GuestCrmProfileId == profile.Id && !stays.Any(stay => stay.GuestId == guest.Id))
            && !contacts.Any(contact => contact.GuestCrmProfileId == profile.Id && !visible.Any(shown => shown.Id == contact.Id))
            && !outside.Any(id => profile.LinkedPropertyIdsJson.Contains(id))
            && (guests.Any(guest => guest.GuestCrmProfileId == profile.Id) || !outside.Any(id => profile.PropertyIdsJson.Contains(id))));
    }

    public IQueryable<GuestContact> ContactsInScope(HostScope scope) => CrmProfileContactReader.VisibleTo(db, scope);

    public IQueryable<Booking> BookingsInScope(HostScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);

        var orgId = scope.OrgId;
        return db.Bookings.Where(booking => booking.OrgId == orgId).InScope(scope);
    }

    public async Task<CrmProfilePage> ListAsync(
        HostScope scope,
        CrmProfileFilter filter,
        int page,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(filter);

        page = Math.Max(page, 1);
        pageSize = Math.Clamp(pageSize, 1, CrmProfileRules.MaxPageSize);

        var query = await FilteredAsync(scope, filter, cancellationToken);
        var members = filter.SegmentId is { } segmentId ? await MembersAsync(scope, segmentId, filter.AudienceReason, cancellationToken) : null;
        if (members is not null)
            query = members.Narrow(query);
        var total = await query.CountAsync(cancellationToken);
        var skip = (long)(page - 1) * pageSize;
        if (total == 0 || skip >= total)
            return new CrmProfilePage([], total, page, pageSize);

        var ids = await Ordered(query, scope, filter.Sort)
            .Skip((int)skip)
            .Take(pageSize)
            .Select(profile => profile.Id)
            .ToListAsync(cancellationToken);
        var items = await BuildItemsAsync(scope, ids, cancellationToken);
        if (members is not null)
        {
            var reasons = members.Reasons ?? await members.Audience.ReasonsAsync(members.Condition, scope, null, ids, cancellationToken);
            items = items.Select(item => item with { AudienceReason = reasons.GetValueOrDefault(item.Id) }).ToList();
        }

        return new CrmProfilePage(items, total, page, pageSize);
    }

    private sealed record SegmentMembers(MarketingAudienceQuery Audience, Condition Condition, IQueryable<GuestCrmProfile>? Matching, Dictionary<Guid, string>? Reasons)
    {
        public IQueryable<GuestCrmProfile> Narrow(IQueryable<GuestCrmProfile> query)
        {
            if (Reasons is { } reasons)
            {
                var ids = reasons.Keys.ToList();
                return query.Where(profile => ids.Contains(profile.Id));
            }

            var matching = Matching;
            return matching is null ? query.Where(profile => false) : query.Where(profile => matching.Any(member => member.Id == profile.Id));
        }
    }

    // A group the caller does not see, or whose rules do not read, has no members: the list is empty, as for an unknown id.
    private async Task<SegmentMembers> MembersAsync(HostScope scope, Guid segmentId, string? reason, CancellationToken cancellationToken)
    {
        var audience = new MarketingAudienceQuery(db, timeProvider, _reachability);
        var segment = await GuestSegmentScope.FindAsync(db, scope, segmentId, cancellationToken);
        var condition = segment is null ? null : GuestSegmentScope.ConditionOf(segment);
        if (condition is null || !MarketingSegmentRules.IsValid(condition, new ConditionEvaluator(NullLogger<ConditionEvaluator>.Instance)))
            return new SegmentMembers(audience, new Condition(), null, null);

        if (string.IsNullOrWhiteSpace(reason))
            return new SegmentMembers(audience, condition, await audience.MatchingAsync(condition, scope, null, cancellationToken), null);

        var reasons = await audience.ReasonsAsync(condition, scope, null, null, cancellationToken);
        return new SegmentMembers(audience, condition, null, reasons.Where(pair => pair.Value == reason).ToDictionary(pair => pair.Key, pair => pair.Value));
    }

    public async Task<IReadOnlyList<CrmProfileListItem>> GetItemsAsync(
        HostScope scope,
        IReadOnlyCollection<Guid> profileIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(profileIds);

        return await BuildItemsAsync(scope, profileIds.Distinct().ToList(), cancellationToken);
    }

    public async Task<CrmProfileDetail> GetAsync(HostScope scope, Guid profileId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);

        var orgId = scope.OrgId;
        var today = timeProvider.TodayInRome();

        var profile = await ProfilesInScope(scope)
            .AsNoTracking()
            .Where(candidate => candidate.Id == profileId)
            .Select(candidate => new ProfileRow(
                candidate.Id,
                candidate.Country,
                candidate.Language,
                candidate.TotalStays,
                candidate.TotalSpend,
                candidate.FirstStayAt,
                candidate.LastStayAt,
                candidate.TagsJson,
                candidate.PrimaryGuestId,
                candidate.ImportedStays,
                candidate.ImportedFirstStayAt,
                candidate.ImportedLastStayAt,
                candidate.LinkedPropertyIdsJson))
            .FirstOrDefaultAsync(cancellationToken)
            ?? throw ProfileNotFound();

        var profileIds = new List<Guid> { profileId };
        var guests = await GuestNamesAsync(scope, profileIds, cancellationToken);
        var contacts = await CrmProfileContactReader.LoadAsync(db, scope, profileIds, cancellationToken);
        var (guestId, name) = ChooseName(guests.Where(guest => guest.ProfileId == profileId), profile.PrimaryGuestId);
        if (name.Length == 0 && (scope.IsOrgWide || contacts.All(CrmContactRules.IsLead)))
            name = LeadName(contacts);

        var stayRows = await BookingsInScope(scope)
            .AsNoTracking()
            .Where(booking => booking.Guest.GuestCrmProfileId == profileId)
            .OrderByDescending(booking => booking.CheckInDate)
            .ThenByDescending(booking => booking.Id)
            .Select(booking => new StayRow(
                booking.Id,
                booking.PropertyId,
                booking.Property.Name,
                booking.CheckInDate,
                booking.CheckOutDate,
                booking.Source,
                booking.AttributionSource,
                booking.ChannelLabel,
                booking.Status,
                booking.NoShowAt,
                booking.TotalPrice,
                booking.NumberOfAdults,
                booking.NumberOfChildren,
                booking.NumberOfGuests,
                booking.CreatedAt))
            .ToListAsync(cancellationToken);

        var happened = stayRows.Where(row => GuestMatchRules.IsStay(row.Status, row.CheckOutDate, row.NoShowAt, today)).ToList();
        var reviews = await ReviewsOfAsync(orgId, stayRows.Select(row => row.BookingId).ToList(), cancellationToken);
        var proposals = await ProposalCountsAsync(scope, profileIds, cancellationToken);

        var shown = stayRows
            .Take(CrmProfileRules.MaxStaysShown)
            .Select(row =>
            {
                var party = CrmProfileRules.PartyOf(row.NumberOfAdults, row.NumberOfChildren, row.NumberOfGuests);
                return new CrmProfileStay(
                    row.BookingId,
                    row.PropertyId,
                    row.PropertyName,
                    row.CheckInDate,
                    row.CheckOutDate,
                    CrmProfileRules.Nights(row.CheckInDate, row.CheckOutDate),
                    row.Source,
                    row.ChannelLabel,
                    row.Status,
                    row.TotalPrice,
                    party.Adults,
                    party.Children,
                    CrmProfileRules.AdvanceDays(row.CreatedAt, row.CheckInDate),
                    BookingOrigins.Of(row.Source, row.AttributionSource).ToString());
            })
            .ToList();

        var imported = await VisibleImportAsync(scope, profile, cancellationToken);
        var totals = TotalsOf(happened);
        if (imported is { } history) totals = totals with { Stays = totals.Stays + history.Stays };
        return new CrmProfileDetail(
            profile.Id,
            name,
            guestId,
            profile.Country,
            profile.Language,
            Earliest(happened.Count > 0 ? happened.Min(row => row.CheckInDate) : null, imported?.First),
            Latest(happened.Count > 0 ? happened.Max(row => row.CheckInDate) : null, imported?.Last),
            CrmProfileRules.ParseTags(profile.TagsJson),
            shown,
            stayRows.Count > shown.Count,
            totals,
            reviews,
            ViewsOf(contacts),
            proposals.GetValueOrDefault(profileId));
    }

    public async Task SetTagsAsync(
        HostScope scope,
        Guid profileId,
        IReadOnlyCollection<string?>? tags,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);

        var orgId = scope.OrgId;
        await using var transaction = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(
            db, cancellationToken, (PostgresAdvisoryLocks.Scope.CrmProfileMerge, orgId.ToString("N")));

        if (!await ProfilesInScope(scope).AnyAsync(candidate => candidate.Id == profileId, cancellationToken))
            throw ProfileNotFound();

        if (!CrmProfileRules.TryNormalizeTags(tags, out var normalized))
            throw new DomainRuleException("crm_tags_invalid", "CrmTagsInvalid");

        var profile = await db.GuestCrmProfiles.FirstAsync(candidate => candidate.OrgId == orgId && candidate.Id == profileId, cancellationToken);
        var json = CrmProfileRules.SerializeTags(normalized);
        if (!string.Equals(profile.TagsJson, json, StringComparison.Ordinal))
        {
            profile.TagsJson = json;
            profile.UpdatedAt = timeProvider.GetUtcNow().UtcDateTime;
            await db.SaveChangesAsync(cancellationToken);
        }

        if (transaction is not null)
            await transaction.CommitAsync(cancellationToken);

        logger.LogInformation("Tags of CRM profile {ProfileId} of org {OrgId} replaced: {Count} tags", profileId, orgId, normalized.Count);
    }

    private async Task<IQueryable<GuestCrmProfile>> FilteredAsync(HostScope scope, CrmProfileFilter filter, CancellationToken cancellationToken)
    {
        var query = ProfilesInScope(scope);

        if (Clean(filter.Country, MaxFilterLength) is { } country)
        {
            var lowered = country.ToLowerInvariant();
            query = query.Where(profile => profile.Country.ToLower() == lowered);
        }

        if (Clean(filter.Language, MaxFilterLength) is { } language)
        {
            var lowered = language.ToLowerInvariant();
            query = query.Where(profile => profile.Language.ToLower() == lowered);
        }

        if (Clean(filter.Tag, MaxFilterLength) is { } tag)
        {
            var needle = CrmProfileRules.TagNeedle(tag);
            query = query.Where(profile => profile.TagsJson.ToLower().Contains(needle));
        }

        if (Clean(filter.Channel, MaxFilterLength) is { } channel)
        {
            if (!CrmProfileRules.TryParseChannel(channel, out var source))
                return query.Where(profile => false);

            var booked = BookingsInScope(scope).Where(booking => booking.Status != BookingStatus.Cancelled && booking.Source == source);
            query = query.Where(profile => booked.Any(booking => booking.Guest.GuestCrmProfileId == profile.Id));
        }

        if (filter.MinStays is { } minStays && minStays > 0)
        {
            if (scope.IsOrgWide)
            {
                query = query.Where(profile => profile.TotalStays >= minStays);
            }
            else
            {
                var stays = StaysInScope(scope);
                query = query.Where(profile => stays.Count(stay => stay.Guest.GuestCrmProfileId == profile.Id) >= minStays);
            }
        }

        if (filter.ReachableByEmail is { } reachable)
        {
            var marketable = CrmProfileContactReader.VisibleTo(db, scope).Where(_reachability.MarketableEmail);
            query = reachable
                ? query.Where(profile => marketable.Any(contact => contact.GuestCrmProfileId == profile.Id))
                : query.Where(profile => !marketable.Any(contact => contact.GuestCrmProfileId == profile.Id));
        }

        if (Clean(filter.Search, MaxSearchLength) is { } search)
            query = await SearchedAsync(query, scope, search, cancellationToken);

        return query;
    }

    private async Task<IQueryable<GuestCrmProfile>> SearchedAsync(
        IQueryable<GuestCrmProfile> query,
        HostScope scope,
        string search,
        CancellationToken cancellationToken)
    {
        var matched = await ProfilesOfExactContactAsync(scope, search, cancellationToken);

        var guests = NamedGuests(scope);
        var words = search.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var word in words.Take(MaxSearchWords))
        {
            var part = word;
            guests = guests.Where(guest => guest.FirstName.ToLower().Contains(part) || guest.LastName.ToLower().Contains(part));
        }

        return query.Where(profile => matched.Contains(profile.Id) || guests.Any(guest => guest.GuestCrmProfileId == profile.Id));
    }

    private async Task<List<Guid>> ProfilesOfExactContactAsync(HostScope scope, string search, CancellationToken cancellationToken)
    {
        var orgId = scope.OrgId;
        var ids = new List<Guid>();
        if (!contactIndex.IsConfigured)
            return ids;

        var emailKey = CrmNormalizer.TryNormalizeEmail(search, out var email) ? contactIndex.Hash(email) : null;
        var phone = CrmNormalizer.NormalizePhone(search, options.Value.DefaultCallingCode);
        var phoneKey = phone is null ? null : contactIndex.Hash(phone);

        if (emailKey is not null)
        {
            var byEmail = await CrmProfileContactReader.VisibleTo(db, scope)
                .AsNoTracking()
                .Where(contact => contact.Channel == GuestContactChannel.Email && contact.ValueHash == emailKey && contact.GuestCrmProfileId != null)
                .Select(contact => contact.GuestCrmProfileId)
                .ToListAsync(cancellationToken);
            ids.AddRange(byEmail.OfType<Guid>());
        }

        if (phoneKey is not null)
        {
            var byPhone = await CrmProfileContactReader.VisibleTo(db, scope)
                .AsNoTracking()
                .Where(contact => (contact.Channel == GuestContactChannel.Phone || contact.Channel == GuestContactChannel.WhatsApp)
                    && contact.ValueHash == phoneKey
                    && contact.GuestCrmProfileId != null)
                .Select(contact => contact.GuestCrmProfileId)
                .ToListAsync(cancellationToken);
            ids.AddRange(byPhone.OfType<Guid>());

            // The phone key of a profile is the person's, wherever the number was given: only a caller who sees every contact may search by it.
            if (scope.IsOrgWide)
            {
                ids.AddRange(await db.GuestCrmProfiles
                    .AsNoTracking()
                    .Where(profile => profile.OrgId == orgId && profile.PhoneKeyHash == phoneKey)
                    .Select(profile => profile.Id)
                    .ToListAsync(cancellationToken));
            }
        }

        return ids.Distinct().ToList();
    }

    private IQueryable<GuestCrmProfile> Ordered(IQueryable<GuestCrmProfile> query, HostScope scope, CrmProfileSort sort)
    {
        if (sort == CrmProfileSort.Name)
        {
            var guests = NamedGuests(scope);
            return query
                .OrderBy(profile => guests
                    .Where(guest => guest.GuestCrmProfileId == profile.Id)
                    .OrderBy(guest => guest.Id == profile.PrimaryGuestId ? 0 : 1)
                    .ThenBy(guest => guest.CreatedAt)
                    .ThenBy(guest => guest.Id)
                    .Select(guest => guest.LastName + " " + guest.FirstName)
                    .FirstOrDefault())
                .ThenBy(profile => profile.Id);
        }

        if (scope.IsOrgWide)
        {
            return sort switch
            {
                CrmProfileSort.Spend => query
                    .OrderByDescending(profile => profile.TotalSpend)
                    .ThenByDescending(profile => profile.LastStayAt)
                    .ThenBy(profile => profile.Id),
                CrmProfileSort.Stays => query
                    .OrderByDescending(profile => profile.TotalStays)
                    .ThenByDescending(profile => profile.LastStayAt)
                    .ThenBy(profile => profile.Id),
                _ => query
                    .OrderByDescending(profile => profile.TotalStays > 0)
                    .ThenByDescending(profile => profile.LastStayAt)
                    .ThenBy(profile => profile.Id),
            };
        }

        var stays = StaysInScope(scope);
        return sort switch
        {
            CrmProfileSort.Spend => query
                .OrderByDescending(profile => stays.Where(stay => stay.Guest.GuestCrmProfileId == profile.Id).Sum(stay => stay.TotalPrice))
                .ThenBy(profile => profile.Id),
            CrmProfileSort.Stays => query
                .OrderByDescending(profile => stays.Count(stay => stay.Guest.GuestCrmProfileId == profile.Id))
                .ThenBy(profile => profile.Id),
            _ => query
                .OrderByDescending(profile => stays.Any(stay => stay.Guest.GuestCrmProfileId == profile.Id))
                .ThenByDescending(profile => stays.Where(stay => stay.Guest.GuestCrmProfileId == profile.Id).Max(stay => (DateTime?)stay.CheckInDate))
                .ThenBy(profile => profile.Id),
        };
    }

    private IQueryable<Booking> StaysInScope(HostScope scope) =>
        BookingsInScope(scope).Where(GuestMatchRules.StayOf(timeProvider.TodayInRome()));

    private IQueryable<Guest> NamedGuests(HostScope scope)
    {
        var orgId = scope.OrgId;
        return db.Guests
            .Where(guest => guest.OrgId == orgId
                && guest.GuestCrmProfileId != null
                && !guest.IsDeleted
                && !guest.ErasureRequested
                && guest.DataAnonymizedDate == null)
            .InScope(scope, db.Bookings);
    }

    private async Task<List<CrmProfileListItem>> BuildItemsAsync(HostScope scope, List<Guid> ids, CancellationToken cancellationToken)
    {
        if (ids.Count == 0)
            return [];

        var today = timeProvider.TodayInRome();
        var profileRows = await ProfilesInScope(scope)
            .AsNoTracking()
            .Where(profile => ids.Contains(profile.Id))
            .Select(profile => new ProfileRow(
                profile.Id,
                profile.Country,
                profile.Language,
                profile.TotalStays,
                profile.TotalSpend,
                profile.FirstStayAt,
                profile.LastStayAt,
                profile.TagsJson,
                profile.PrimaryGuestId,
                profile.ImportedStays,
                profile.ImportedFirstStayAt,
                profile.ImportedLastStayAt,
                profile.LinkedPropertyIdsJson))
            .ToListAsync(cancellationToken);
        if (profileRows.Count == 0)
            return [];

        var found = profileRows.Select(row => row.Id).ToList();
        var guests = (await GuestNamesAsync(scope, found, cancellationToken)).ToLookup(guest => guest.ProfileId);
        var bookings = (await BookingRowsAsync(scope, found, cancellationToken)).ToLookup(booking => booking.ProfileId);
        var contacts = (await CrmProfileContactReader.LoadAsync(db, scope, found, cancellationToken))
            .ToLookup(contact => contact.GuestCrmProfileId);
        var proposals = await ProposalCountsAsync(scope, found, cancellationToken);
        var byId = profileRows.ToDictionary(row => row.Id);
        var reachableProperties = !scope.IsOrgWide && profileRows.Any(row => row.ImportedStays > 0)
            ? await ReachablePropertiesAsync(scope, cancellationToken)
            : [];

        var items = new List<CrmProfileListItem>(ids.Count);
        foreach (var id in ids)
        {
            if (!byId.TryGetValue(id, out var row))
                continue;

            var contactsOfProfile = contacts[id].ToList();
            var (_, name) = ChooseName(guests[id], row.PrimaryGuestId);
            if (name.Length == 0 && (scope.IsOrgWide || contactsOfProfile.All(CrmContactRules.IsLead)))
                name = LeadName(contactsOfProfile);

            var bookingsOfProfile = bookings[id].ToList();
            var email = BestContact(contactsOfProfile, GuestContactChannel.Email);
            var whatsapp = BestContact(contactsOfProfile, GuestContactChannel.WhatsApp);
            // A person who already receives the campaigns is not asked again. The rules leave out the OTA forwards, the suppressed addresses and
            // those with no basis: a consent request without one would itself be a promotion.
            var confirmable = contactsOfProfile.Any(contact => contact.Channel == GuestContactChannel.Email && _reachability.CanReceiveMarketing(contact))
                ? null
                : BestContact(contactsOfProfile.Where(_reachability.CanRequestConfirmation), GuestContactChannel.Email);

            int stays;
            decimal spend;
            DateTime? first;
            DateTime? last;
            if (scope.IsOrgWide)
            {
                stays = row.TotalStays;
                spend = row.TotalSpend;
                first = stays > 0 ? row.FirstStayAt : null;
                last = stays > 0 ? row.LastStayAt : null;
            }
            else
            {
                var happened = bookingsOfProfile.Where(booking => GuestMatchRules.IsStay(booking.Status, booking.CheckOutDate, booking.NoShowAt, today)).ToList();
                var imported = ImportOf(row, reachableProperties);
                stays = happened.Count + (imported?.Stays ?? 0);
                spend = happened.Sum(booking => booking.TotalPrice);
                first = Earliest(happened.Count > 0 ? happened.Min(booking => booking.CheckInDate) : null, imported?.First);
                last = Latest(happened.Count > 0 ? happened.Max(booking => booking.CheckInDate) : null, imported?.Last);
            }

            items.Add(new CrmProfileListItem(
                row.Id,
                name,
                row.Country,
                row.Language,
                stays,
                spend,
                first,
                last,
                bookingsOfProfile
                    .GroupBy(booking => booking.Source)
                    .OrderByDescending(group => group.Count())
                    .ThenBy(group => group.Key.ToString(), StringComparer.Ordinal)
                    .Select(group => group.Key.ToString())
                    .ToList(),
                CrmProfileRules.ParseTags(row.TagsJson),
                PersonalDataMasking.MaskEmail(email?.Value),
                email?.LegalBasis ?? GuestContactLegalBasis.None,
                contactsOfProfile.Any(contact => contact.Channel == GuestContactChannel.Email && _reachability.CanReceiveMarketing(contact)),
                whatsapp?.LegalBasis ?? GuestContactLegalBasis.None,
                proposals.GetValueOrDefault(id) > 0,
                email is null ? null : _reachability.ReachabilityReason(email),
                BestEmailContactId: (confirmable ?? email)?.Id,
                CanRequestConfirmation: confirmable is not null,
                DirectOrigins: DirectOrigins(bookingsOfProfile.Where(b => b.Source == BookingSource.Direct).Select(b => b.AttributionSource))));
        }

        return items;
    }

    private async Task<List<GuestNameRow>> GuestNamesAsync(HostScope scope, List<Guid> profileIds, CancellationToken cancellationToken)
    {
        return await NamedGuests(scope)
            .AsNoTracking()
            .Where(guest => profileIds.Contains(guest.GuestCrmProfileId!.Value))
            .Select(guest => new GuestNameRow(guest.Id, guest.GuestCrmProfileId!.Value, guest.FirstName, guest.LastName, guest.CreatedAt))
            .ToListAsync(cancellationToken);
    }

    private async Task<List<BookingRow>> BookingRowsAsync(HostScope scope, List<Guid> profileIds, CancellationToken cancellationToken)
    {
        return await BookingsInScope(scope)
            .AsNoTracking()
            .Where(booking => booking.Status != BookingStatus.Cancelled
                && booking.Guest.GuestCrmProfileId != null
                && profileIds.Contains(booking.Guest.GuestCrmProfileId.Value))
            .Select(booking => new BookingRow(
                booking.Guest.GuestCrmProfileId!.Value,
                booking.Source,
                booking.AttributionSource,
                booking.Status,
                booking.CheckInDate,
                booking.CheckOutDate,
                booking.NoShowAt,
                booking.TotalPrice))
            .ToListAsync(cancellationToken);
    }

    /// <summary>
    /// The stays imported from a list, as the caller may see them: a caller limited to some properties sees them only when it reaches a property
    /// the list was imported for. <c>null</c> when there is none to show.
    /// </summary>
    private async Task<ImportedHistory?> VisibleImportAsync(HostScope scope, ProfileRow profile, CancellationToken cancellationToken)
    {
        if (profile.ImportedStays <= 0)
            return null;

        return ImportOf(profile, scope.IsOrgWide ? null : await ReachablePropertiesAsync(scope, cancellationToken));
    }

    private static ImportedHistory? ImportOf(ProfileRow profile, IReadOnlySet<Guid>? reachable)
    {
        if (profile.ImportedStays <= 0)
            return null;

        if (reachable is not null && !CrmProfileAggregates.ParseIds(profile.LinkedPropertyIdsJson).Any(reachable.Contains))
            return null;

        return new ImportedHistory(
            profile.ImportedStays,
            profile.ImportedFirstStayAt ?? profile.ImportedLastStayAt,
            profile.ImportedLastStayAt ?? profile.ImportedFirstStayAt);
    }

    private async Task<HashSet<Guid>> ReachablePropertiesAsync(HostScope scope, CancellationToken cancellationToken)
    {
        var orgId = scope.OrgId;
        return (await db.Properties
                .AsNoTracking()
                .Where(property => property.OrgId == orgId)
                .InScope(scope)
                .Select(property => property.Id)
                .ToListAsync(cancellationToken))
            .ToHashSet();
    }

    private static DateTime? Earliest(DateTime? first, DateTime? second) =>
        first is null ? second : second is null ? first : first < second ? first : second;

    private static DateTime? Latest(DateTime? first, DateTime? second) =>
        first is null ? second : second is null ? first : first > second ? first : second;

    private async Task<CrmReviewSummary> ReviewsOfAsync(Guid orgId, List<Guid> bookingIds, CancellationToken cancellationToken)
    {
        if (bookingIds.Count == 0)
            return new CrmReviewSummary(0, null, []);

        var reviews = await db.Reviews
            .AsNoTracking()
            .Where(review => review.OrgId == orgId && review.Status != ReviewStatus.Removed && bookingIds.Contains(review.BookingId))
            .Select(review => new CrmReviewEntry(review.Rating, review.PublishedAt))
            .ToListAsync(cancellationToken);
        if (reviews.Count == 0)
            return new CrmReviewSummary(0, null, []);

        return new CrmReviewSummary(
            reviews.Count,
            Math.Round(reviews.Average(review => (double)review.Rating), 2),
            reviews
                .OrderByDescending(review => review.PublishedAt)
                .Take(CrmProfileRules.LatestReviewsShown)
                .ToList());
    }

    private async Task<Dictionary<Guid, int>> ProposalCountsAsync(HostScope scope, List<Guid> profileIds, CancellationToken cancellationToken)
    {
        var orgId = scope.OrgId;
        var pairs = await db.GuestMergeCandidates
            .AsNoTracking()
            .Where(candidate => candidate.OrgId == orgId
                && candidate.Status == GuestMergeStatus.Proposed
                && (profileIds.Contains(candidate.ProfileAId) || profileIds.Contains(candidate.ProfileBId)))
            .Select(candidate => new { candidate.ProfileAId, candidate.ProfileBId })
            .ToListAsync(cancellationToken);

        var counts = new Dictionary<Guid, int>();
        if (pairs.Count == 0)
            return counts;

        var involved = pairs.SelectMany(pair => new[] { pair.ProfileAId, pair.ProfileBId }).Distinct().ToList();
        var reachable = (await ProfilesWhollyInScope(scope)
                .Where(profile => involved.Contains(profile.Id))
                .Select(profile => profile.Id)
                .ToListAsync(cancellationToken))
            .ToHashSet();

        foreach (var pair in pairs.Where(pair => reachable.Contains(pair.ProfileAId) && reachable.Contains(pair.ProfileBId)))
        {
            foreach (var id in new[] { pair.ProfileAId, pair.ProfileBId })
            {
                if (profileIds.Contains(id))
                    counts[id] = counts.GetValueOrDefault(id) + 1;
            }
        }

        return counts;
    }

    private static (Guid? GuestId, string Name) ChooseName(IEnumerable<GuestNameRow> guests, Guid? primaryGuestId)
    {
        var chosen = guests
            .OrderBy(guest => guest.GuestId == primaryGuestId ? 0 : 1)
            .ThenBy(guest => guest.CreatedAt)
            .ThenBy(guest => guest.GuestId)
            .FirstOrDefault();
        if (chosen is null)
            return (null, string.Empty);

        var parts = new[] { chosen.FirstName, chosen.LastName }.Where(part => !string.IsNullOrWhiteSpace(part)).Select(part => part.Trim());
        return (chosen.GuestId, string.Join(' ', parts));
    }

    private static string LeadName(IEnumerable<GuestContact> contacts) =>
        contacts
            .Where(contact => !string.IsNullOrWhiteSpace(contact.DisplayName))
            .OrderBy(contact => contact.CreatedAt)
            .ThenBy(contact => contact.Id)
            .Select(contact => contact.DisplayName!.Trim())
            .FirstOrDefault() ?? string.Empty;

    private GuestContact? BestContact(IEnumerable<GuestContact> contacts, GuestContactChannel channel) =>
        contacts
            .Where(contact => contact.Channel == channel)
            .OrderByDescending(contact => _reachability.CanReceiveMarketing(contact))
            .ThenBy(contact => contact.IsSuppressed)
            .ThenBy(contact => contact.Origin == GuestContactOrigin.OtaForward)
            .ThenByDescending(contact => contact.LegalBasis)
            .ThenBy(contact => contact.CreatedAt)
            .ThenBy(contact => contact.Id)
            .FirstOrDefault();

    private List<CrmContactView> ViewsOf(IEnumerable<GuestContact> contacts) =>
        contacts
            .OrderBy(contact => contact.Channel)
            .ThenBy(contact => contact.CreatedAt)
            .ThenBy(contact => contact.Id)
            .Select(contact => new CrmContactView(
                contact.Id,
                contact.Channel,
                contact.Origin,
                contact.Confirmation,
                contact.LegalBasis,
                contact.BasisVersion,
                contact.BasisRecordedAt,
                contact.IsSuppressed,
                contact.Origin == GuestContactOrigin.OtaForward,
                contact.Value,
                _reachability.CanReceiveMarketing(contact),
                _reachability.ReachabilityReason(contact),
                _reachability.CanRequestConfirmation(contact)))
            .ToList();

    private static List<string> DirectOrigins(IEnumerable<string?> attributions) =>
        attributions.Select(value => BookingOrigins.Of(BookingSource.Direct, value).ToString()).Distinct().Order().ToList();

    private static CrmProfileTotals TotalsOf(List<StayRow> stays)
    {
        if (stays.Count == 0)
            return new CrmProfileTotals(0, 0m, 0m, null, [], [], 0d, 0d, null);

        var spend = stays.Sum(stay => stay.TotalPrice);
        var parties = stays.Select(stay => (Stay: stay, Party: CrmProfileRules.PartyOf(stay.NumberOfAdults, stay.NumberOfChildren, stay.NumberOfGuests))).ToList();
        var advances = stays
            .Select(stay => CrmProfileRules.AdvanceDays(stay.CreatedAt, stay.CheckInDate))
            .OfType<int>()
            .ToList();

        return new CrmProfileTotals(
            stays.Count,
            spend,
            Math.Round(spend / stays.Count, 2, MidpointRounding.AwayFromZero),
            advances.Count > 0 ? Math.Round(advances.Average(), 1) : null,
            stays
                .GroupBy(stay => stay.Source)
                .Select(group => new CrmChannelTotal(group.Key, group.Count(), group.Sum(stay => stay.TotalPrice),
                    group.Key == BookingSource.Direct ? DirectOrigins(group.Select(stay => stay.AttributionSource)) : null))
                .OrderByDescending(total => total.Stays)
                .ThenBy(total => total.Channel.ToString(), StringComparer.Ordinal)
                .ToList(),
            stays
                .GroupBy(stay => stay.PropertyId)
                .Select(group => new CrmPropertyTotal(group.Key, group.First().PropertyName, group.Count()))
                .OrderByDescending(total => total.Stays)
                .ThenBy(total => total.PropertyName, StringComparer.Ordinal)
                .ToList(),
            Math.Round(parties.Average(party => (double)party.Party.Adults), 1),
            Math.Round(parties.Average(party => (double)party.Party.Children), 1),
            CrmProfileRules.TypicalGroup(parties.Select(party =>
                (CrmProfileRules.GroupOf(party.Party.Adults, party.Party.Children), party.Stay.CheckInDate))));
    }

    private static string? Clean(string? value, int maxLength)
    {
        var text = value?.Trim();
        if (string.IsNullOrEmpty(text))
            return null;

        return text.Length <= maxLength ? text : text[..maxLength];
    }

    private static NotFoundException ProfileNotFound() =>
        new("CRM profile not found.") { Code = "crm_profile_not_found", MessageKey = "CrmProfileNotFound" };

    private sealed record ProfileRow(
        Guid Id,
        string Country,
        string Language,
        int TotalStays,
        decimal TotalSpend,
        DateTime FirstStayAt,
        DateTime LastStayAt,
        string TagsJson,
        Guid? PrimaryGuestId,
        int ImportedStays,
        DateTime? ImportedFirstStayAt,
        DateTime? ImportedLastStayAt,
        string LinkedPropertyIdsJson);

    private sealed record ImportedHistory(int Stays, DateTime? First, DateTime? Last);

    private sealed record GuestNameRow(Guid GuestId, Guid ProfileId, string FirstName, string LastName, DateTime CreatedAt);

    private sealed record BookingRow(
        Guid ProfileId,
        BookingSource Source,
        string? AttributionSource,
        BookingStatus Status,
        DateTime CheckInDate,
        DateTime CheckOutDate,
        DateTime? NoShowAt,
        decimal TotalPrice);

    private sealed record StayRow(
        Guid BookingId,
        Guid PropertyId,
        string PropertyName,
        DateTime CheckInDate,
        DateTime CheckOutDate,
        BookingSource Source,
        string? AttributionSource,
        string? ChannelLabel,
        BookingStatus Status,
        DateTime? NoShowAt,
        decimal TotalPrice,
        int NumberOfAdults,
        int NumberOfChildren,
        int NumberOfGuests,
        DateTime CreatedAt);
}
