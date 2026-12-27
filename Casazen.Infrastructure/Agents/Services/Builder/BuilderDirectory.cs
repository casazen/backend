using System.Globalization;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Search;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Agents.Services.Builder;

/// <summary>The houses and the people one person can speak of: only the ones they can see. A guest and a booking are looked for one at a time, because they can be thousands.</summary>
public sealed record BuilderPlaces(
    IReadOnlyList<AgentRequestName> Houses,
    IReadOnlyList<AgentRequestName> Suppliers,
    IReadOnlyList<AgentRequestName> Colleagues,
    IReadOnlyList<AgentRequestName> Owners,
    IReadOnlyList<string> PlaceWords)
{
    /// <summary>Houses nobody lets any more: recognised when they are named, because their past stays are still asked about, and never offered as a choice.</summary>
    public IReadOnlyList<AgentRequestName> Archived { get; init; } = [];

    public IReadOnlyList<AgentRequestName> Of(AgentRequestNameKind kind) => kind switch
    {
        AgentRequestNameKind.House => Houses,
        AgentRequestNameKind.Supplier => Suppliers,
        AgentRequestNameKind.Colleague => Colleagues,
        AgentRequestNameKind.Owner => Owners,
        _ => [],
    };

    public string? HouseName(Guid id) => Houses.Concat(Archived).FirstOrDefault(house => house.Id == id.ToString("D"))?.Label;
}

/// <summary>Finds who or what a word means among the real data, in the server: the AI only says that «Marco» is a supplier, never which one.</summary>
public sealed class BuilderDirectory(AppDbContext db, IAgentAccess access, TimeProvider clock)
{
    public const int MaxFound = 8;

    private const int MaxListed = 500;
    private static readonly HashSet<string> NoWords = [];
    private const int RecentDays = 30;

    public async Task<BuilderPlaces> LoadAsync(Guid orgId, string userId, AgentReach reach, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(reach);

        var houses = await db.Properties.AsNoTracking()
            .Where(property => property.OrgId == orgId && !property.IsDeleted)
            .InScope(reach.Scope)
            .OrderBy(property => property.ArchivedAt != null).ThenBy(property => property.Name)
            .Select(property => new { property.Id, property.Name, property.City, IsArchived = property.ArchivedAt != null })
            .Take(MaxListed)
            .ToListAsync(ct);

        var known = db.TrustedSuppliers.Where(supplier => supplier.OrgId == orgId && supplier.RemovedAt == null).Select(supplier => supplier.SupplierOrgId)
            .Union(db.ServiceRequests.Where(request => request.OrgId == orgId).Select(request => request.SupplierOrgId));
        var suppliers = await db.Orgs.IgnoreQueryFilters().AsNoTracking()
            .Where(org => known.Contains(org.Id))
            .Select(org => new { org.Id, org.DisplayName })
            .Take(MaxListed)
            .ToListAsync(ct);
        var legalNames = await db.SupplierProfiles.IgnoreQueryFilters().AsNoTracking()
            .Where(profile => known.Contains(profile.OrgId))
            .Select(profile => new { profile.OrgId, profile.LegalName })
            .ToListAsync(ct);

        var team = await db.OrgMembers.AsNoTracking()
            .Where(member => member.OrgId == orgId && member.Status == OrgMemberStatus.Active)
            .Join(db.Users, member => member.UserId, user => user.Id, (_, user) => new { user.Id, user.FirstName, user.LastName })
            .Take(MaxListed)
            .ToListAsync(ct);

        var owners = reach.PropertyIds is null && await access.CanAsync(orgId, userId, AgencyPermissions.OwnerView, null, ct)
            ? await db.PropertyOwners.AsNoTracking().Where(owner => owner.OrgId == orgId && owner.AnonymizedAt == null)
                .Select(owner => new { owner.Id, owner.FirstName, owner.LastName }).Take(MaxListed).ToListAsync(ct)
            : [];

        return new BuilderPlaces(
            [.. houses.Where(house => !house.IsArchived).Select(house => NameOf(AgentRequestNameKind.House, house.Id.ToString("D"), house.Name))],
            [.. suppliers
                .Select(supplier => NameOf(
                    AgentRequestNameKind.Supplier, supplier.Id.ToString("D"),
                    string.IsNullOrWhiteSpace(supplier.DisplayName) ? legalNames.FirstOrDefault(profile => profile.OrgId == supplier.Id)?.LegalName : supplier.DisplayName))
                .Where(supplier => supplier.Label.Length > 0)
                .OrderBy(supplier => supplier.Label, StringComparer.CurrentCultureIgnoreCase)],
            [.. team.Select(person => NameOf(AgentRequestNameKind.Colleague, person.Id, AgentPeople.NameToShow($"{person.FirstName} {person.LastName}"))).Where(person => person.Label.Length > 0)],
            [.. owners.Select(owner => NameOf(AgentRequestNameKind.Owner, owner.Id.ToString("D"), $"{owner.FirstName} {owner.LastName}")).Where(owner => owner.Label.Length > 0)],
            [.. houses.SelectMany(house => new[] { house.Name, house.City }).Where(word => !string.IsNullOrWhiteSpace(word)).Distinct(StringComparer.OrdinalIgnoreCase)])
        {
            Archived = [.. houses.Where(house => house.IsArchived).Select(house => NameOf(AgentRequestNameKind.House, house.Id.ToString("D"), house.Name))],
        };
    }

    /// <summary>Everybody the words can mean. One answer is the answer; more than one, or none, is a question for the person.</summary>
    public async Task<IReadOnlyList<AgentRequestName>> FindAsync(Guid orgId, BuilderPlaces places, AgentReach reach, AgentRequestNameKind kind, string words, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(places);
        ArgumentNullException.ThrowIfNull(reach);

        return kind switch
        {
            AgentRequestNameKind.Guest => await GuestsAsync(orgId, reach, words, ct),
            AgentRequestNameKind.Booking => await BookingsAsync(orgId, reach, words, ct),
            AgentRequestNameKind.House when Match(places.Houses, words) is { Count: 0 } => Match(places.Archived, words),
            _ => Match(places.Of(kind), words),
        };
    }

    /// <summary>
    /// The stay of a guest, when among those that are not long over they have only one: «proponi a Ginevra una notte in più» is about that one, and so is «manda la ricevuta a
    /// Ginevra» the week after. The same days a name finds a booking by.
    /// </summary>
    public async Task<AgentRequestName?> OnlyStayOfAsync(Guid orgId, AgentReach reach, Guid guestId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(reach);
        var since = clock.GetUtcNow().UtcDateTime.AddDays(-RecentDays);
        return await LabelledAsync(InReach(orgId, reach).Where(booking => booking.GuestId == guestId && booking.CheckOutDate >= since), string.Empty, ct) is [var only] ? only : null;
    }

    /// <summary>The name of a booking for a person: who, where and when.</summary>
    public async Task<AgentRequestName?> BookingAsync(Guid orgId, AgentReach reach, Guid bookingId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(reach);
        return (await LabelledAsync(InReach(orgId, reach).Where(booking => booking.Id == bookingId), string.Empty, ct)).FirstOrDefault();
    }

    /// <summary>The suppliers, colleagues and owners a text calls by name and surname, or by the name of their firm. A name that can be of two of them is left to be asked.</summary>
    internal static IReadOnlyList<AgentRequestName> WrittenIn(string text, BuilderPlaces places)
    {
        var people = places.Suppliers.Concat(places.Colleagues).Concat(places.Owners).Where(name => name.Id is not null).Select(name => (Name: name, Words: SearchText.Fold(name.Label).Split(' ').ToHashSet(StringComparer.Ordinal))).ToList();
        return [.. BuilderShield.FullNames(text, NoWords)
            .Select(words => (Words: words, Found: people.Where(person => SearchText.Fold(words).Split(' ').All(person.Words.Contains)).ToList()))
            .Where(item => item.Found.Count == 1)
            .Select(item => item.Found[0].Name with { Words = item.Words })
            .DistinctBy(name => (name.Kind, name.Id))];
    }

    /// <summary>The same words, then every word of the question as a whole word of the name, then as its beginning: the first rule that finds somebody decides.</summary>
    public static IReadOnlyList<AgentRequestName> Match(IReadOnlyList<AgentRequestName> among, string words)
    {
        ArgumentNullException.ThrowIfNull(among);

        var wanted = SearchText.Fold(words);
        if (wanted.Length == 0)
            return [];

        var parts = wanted.Split(' ');
        var folded = among.Select(name => (Name: name, Key: SearchText.Fold(name.Label))).ToList();
        foreach (var rule in new Func<string, bool>[]
                 {
                     key => key == wanted,
                     key => parts.All(key.Split(' ').Contains),
                     key => parts.All(part => part.Length > 2 && key.Split(' ').Any(word => word.StartsWith(part, StringComparison.Ordinal))),
                     key => key.Length > 3 && $" {wanted} ".Contains($" {key} ", StringComparison.Ordinal),
                 })
        {
            if (folded.Where(item => rule(item.Key)).Select(item => item.Name with { Words = words }).ToList() is { Count: > 0 } found)
                return found;
        }

        return [];
    }

    private async Task<IReadOnlyList<AgentRequestName>> GuestsAsync(Guid orgId, AgentReach reach, string words, CancellationToken ct)
    {
        var runs = RunsOf(words);
        if (runs.Count == 0)
            return [];

        var guests = InReach(orgId, reach).Select(booking => booking.Guest)
            .Where(guest => runs.Contains(guest.LastName.ToLower()) || runs.Contains(guest.FirstName.ToLower()));
        var rows = await guests.Select(guest => new { guest.Id, guest.FirstName, guest.LastName }).Distinct().Take(MaxListed).ToListAsync(ct);
        return Match([.. rows.Select(row => NameOf(AgentRequestNameKind.Guest, row.Id.ToString("D"), $"{row.FirstName} {row.LastName}"))], words);
    }

    private async Task<IReadOnlyList<AgentRequestName>> BookingsAsync(Guid orgId, AgentReach reach, string words, CancellationToken ct)
    {
        var bookings = InReach(orgId, reach);
        if (Guid.TryParse(words, out var id))
            return await LabelledAsync(bookings.Where(booking => booking.Id == id), words, ct);
        if (BookingCodes.TryNormalize(words, out var code) && await LabelledAsync(bookings.Where(booking => booking.BookingCode == code), words, ct) is { Count: > 0 } byCode)
            return byCode;

        var guests = (await GuestsAsync(orgId, reach, words, ct)).Select(guest => Guid.Parse(guest.Id!)).ToList();
        if (guests.Count == 0)
            return [];

        var since = clock.GetUtcNow().UtcDateTime.AddDays(-RecentDays);
        var recent = await LabelledAsync(bookings.Where(booking => guests.Contains(booking.GuestId) && booking.CheckOutDate >= since), words, ct);
        return recent.Count > 0 ? recent : await LabelledAsync(bookings.Where(booking => guests.Contains(booking.GuestId)), words, ct);
    }

    private IQueryable<Booking> InReach(Guid orgId, AgentReach reach) =>
        db.Bookings.AsNoTracking().Where(booking => booking.OrgId == orgId && booking.Status != BookingStatus.Cancelled).InScope(reach.Scope);

    private static async Task<IReadOnlyList<AgentRequestName>> LabelledAsync(IQueryable<Booking> bookings, string words, CancellationToken ct)
    {
        var rows = await bookings
            .OrderBy(booking => booking.CheckInDate)
            .Take(MaxFound)
            .Select(booking => new { booking.Id, booking.Guest.FirstName, booking.Guest.LastName, House = booking.Property.Name, booking.CheckInDate, booking.CheckOutDate })
            .ToListAsync(ct);
        return
        [
            .. rows.Select(row => NameOf(
                AgentRequestNameKind.Booking, row.Id.ToString("D"),
                string.Create(CultureInfo.CurrentUICulture, $"{row.FirstName} {row.LastName} · {row.House} · {row.CheckInDate:d MMM} – {row.CheckOutDate:d MMM yyyy}")) with { Words = words }),
        ];
    }

    private static AgentRequestName NameOf(AgentRequestNameKind kind, string id, string? label) => new(kind, string.Empty, id, label?.Trim() ?? string.Empty);

    // «La Rocca» is one last name of two words: the database is asked for every run of words, and the rule above decides.
    private static List<string> RunsOf(string words)
    {
        var parts = words.ToLowerInvariant().Split([' ', ',', '.', ';', ':', '«', '»', '"'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Take(6).ToArray();
        var runs = new List<string>();
        for (var from = 0; from < parts.Length; from++)
        {
            for (var length = 1; from + length <= parts.Length; length++)
                runs.Add(string.Join(' ', parts[from..(from + length)]));
        }

        return runs;
    }
}
