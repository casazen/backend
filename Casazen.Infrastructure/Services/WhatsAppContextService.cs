using System.Text.RegularExpressions;
using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Options;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Services;

[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<ChatTarget>))]
public enum ChatTarget { Guest, Booking, Supplier, Lead }
public sealed record ChatContextAccess(bool Guests, bool TrustedSuppliers, bool Properties);
public sealed record ChatContextItem(ChatTarget Kind, Guid Id, string Name, string? BookingCode = null, DateOnly? CheckIn = null, string? Property = null, Guid? PropertyId = null, Guid? LastJobId = null);
public sealed record ChatContextView(List<ChatContextItem> Linked, List<ChatContextItem> Candidates, bool CanSaveLead, string? LeadPhone = null);

public sealed partial class WhatsAppContextService(AppDbContext db, IOptions<CrmOptions> crm, ICrmContactIndex index, ICrmContactService contacts)
{
    private sealed class Row
    {
        public Guid Id { get; init; }
        public string Name { get; init; } = "";
        public string Phone { get; init; } = "";
        public Guid? GuestId { get; init; }
        public Guid? ProfileId { get; init; }
        public string? Code { get; init; }
        public DateTime? CheckIn { get; init; }
        public Guid? PropertyId { get; init; }
        public Guid? LastJobId { get; init; }
        public string? Property { get; init; }
    }

    private IQueryable<Row> Catalog(ChatTarget kind, HostScope scope, ChatContextAccess access)
    {
        if (kind == ChatTarget.Guest)
            return db.Guests.Where(g => access.Guests && g.OrgId == scope.OrgId && !g.IsDeleted && g.DataAnonymizedDate == null && !g.ErasureRequested)
                .InScope(scope, db.Bookings).Select(g => new Row { Id = g.Id, Name = g.FirstName + " " + g.LastName, Phone = g.PhoneNumber, GuestId = g.Id, ProfileId = g.GuestCrmProfileId });
        if (kind == ChatTarget.Booking)
            return db.Bookings.Where(b => b.OrgId == scope.OrgId && b.Guest.OrgId == scope.OrgId).InScope(scope)
                .Select(b => new Row
                {
                    Id = b.Id,
                    Name = b.Guest.FirstName + " " + b.Guest.LastName,
                    Code = b.BookingCode,
                    Phone = access.Guests && !b.Guest.IsDeleted && b.Guest.DataAnonymizedDate == null && !b.Guest.ErasureRequested ? b.Guest.PhoneNumber : "",
                    GuestId = b.Guest.IsDeleted || b.Guest.DataAnonymizedDate != null || b.Guest.ErasureRequested ? null : b.GuestId,
                    ProfileId = b.Guest.IsDeleted || b.Guest.DataAnonymizedDate != null || b.Guest.ErasureRequested ? null : b.Guest.GuestCrmProfileId,
                    CheckIn = b.CheckInDate,
                    Property = b.Property.Name,
                    PropertyId = b.PropertyId
                });

        var trusted = db.TrustedSuppliers.Where(t => access.TrustedSuppliers && scope.IsOrgWide && t.OrgId == scope.OrgId);
        var jobs = db.ServiceRequests.Where(r => access.Properties && r.OrgId == scope.OrgId && r.RentalContext == ServiceRequestRentalContext.ShortRent).InScope(scope);
        return db.SupplierProfiles.Where(s => trusted.Any(t => t.SupplierOrgId == s.OrgId) || jobs.Any(j => j.SupplierOrgId == s.OrgId))
            .Select(s => new Row
            {
                Id = s.OrgId,
                Name = s.LegalName,
                Phone = s.Phone,
                GuestId = null,
                ProfileId = null,
                LastJobId = jobs.Where(j => j.SupplierOrgId == s.OrgId).OrderByDescending(j => j.CreatedAt).ThenByDescending(j => j.Id)
                    .Select(j => (Guid?)j.Id).FirstOrDefault()
            });
    }

    public async Task<ChatContextView> ReadAsync(HostScope scope, Guid threadId, ChatContextAccess access, string? search, CancellationToken ct)
    {
        var thread = await ThreadAsync(scope, threadId, ct);
        var links = await Links(thread).AsNoTracking().ToListAsync(ct);
        var linked = new List<ChatContextItem>();
        var candidates = new List<ChatContextItem>();
        var term = search?.Trim().ToLowerInvariant() ?? "";
        if (term.Length > 80) throw new ValidationException("Search is too long.");
        var codes = term.Length == 0 ? await MentionedCodesAsync(thread, ct) : [];
        var number = thread.Recipient;
        var prefix = crm.Value.DefaultCallingCode.TrimStart('+');
        var phones = new List<string> { "+" + number, "00" + number, number };
        if (number.StartsWith(prefix, StringComparison.Ordinal) && number.Length > prefix.Length)
            phones.Add(number[prefix.Length..]);

        var crmMatches = new List<(Guid? GuestId, Guid? ProfileId)>();
        if (term.Length == 0 && access.Guests && index.IsConfigured)
        {
            var hash = index.Hash("+" + number);
            var matches = await CrmProfileContactReader.VisibleTo(db, scope).Where(c => c.ValueHash == hash &&
                (c.Channel == GuestContactChannel.Phone || c.Channel == GuestContactChannel.WhatsApp))
                .Select(c => new { c.GuestId, c.GuestCrmProfileId }).ToListAsync(ct);
            crmMatches.AddRange(matches.Select(c => (c.GuestId, c.GuestCrmProfileId)));
        }
        var guestIds = crmMatches.Select(m => m.GuestId).OfType<Guid>().ToArray();
        var profiles = crmMatches.Select(m => m.ProfileId).OfType<Guid>().ToArray();

        foreach (var kind in new[] { ChatTarget.Guest, ChatTarget.Booking, ChatTarget.Supplier })
        {
            var rows = Catalog(kind, scope, access);
            var ids = links.Select(l => TargetId(l, kind)).OfType<Guid>().ToArray();
            if (ids.Length > 0)
                linked.AddRange((await rows.Where(r => ids.Contains(r.Id)).OrderBy(r => r.Name).ToListAsync(ct)).Select(r => Item(kind, r)));

            var available = rows.Where(r => !ids.Contains(r.Id));
            if (term.Length > 0)
            {
                var code = term.Replace("-", "").ToUpperInvariant();
                available = kind == ChatTarget.Booking
                    ? available.Where(r => r.Name.ToLower().Contains(term) || (code.Length > 0 && r.Code!.Contains(code)) || r.Property!.ToLower().Contains(term))
                    : available.Where(r => r.Name.ToLower().Contains(term));
            }
            else
            {
                // Phone numbers in imported guest and supplier records can include visual separators.
                var matching = available.Where(r => phones.Contains(r.Phone.Replace(" ", "").Replace("-", "").Replace("(", "").Replace(")", "").Replace(".", ""))
                    || (r.GuestId.HasValue && guestIds.Contains(r.GuestId.Value)) || (r.ProfileId.HasValue && profiles.Contains(r.ProfileId.Value)));
                available = kind == ChatTarget.Booking && codes.Length > 0
                    ? available.Where(r => codes.Contains(r.Code!) || matching.Any(m => m.Id == r.Id))
                    : matching;
            }
            var result = await available.OrderBy(r => r.Name).ThenBy(r => r.Id).Take(15).ToListAsync(ct);
            candidates.AddRange(result.Select(r => Item(kind, r)));
        }

        var canReadLead = access.Guests && scope.IsOrgWide && index.IsConfigured;
        if (canReadLead)
        {
            var contact = await LeadQuery(thread).AsNoTracking().SingleOrDefaultAsync(ct);
            if (contact is not null)
            {
                var item = new ChatContextItem(ChatTarget.Lead, contact.Id, contact.DisplayName ?? thread.DisplayName);
                if (links.Any(l => l.LeadId == contact.Id)) linked.Add(item);
                else if (term.Length == 0 || item.Name.Contains(term, StringComparison.OrdinalIgnoreCase)) candidates.Add(item);
            }
            else if (await db.GuestContacts.AnyAsync(c => c.OrgId == thread.OrgId && c.Channel == GuestContactChannel.WhatsApp
                && c.ValueHash == index.Hash("+" + number), ct))
                canReadLead = false;
            var hasLinkedLead = linked.Any(i => i.Kind == ChatTarget.Lead);
            return new(linked, candidates, canReadLead && contact is null, hasLinkedLead ? "+" + number : null);
        }
        return new(linked, candidates, false);
    }

    public async Task SetAsync(HostScope scope, Guid threadId, ChatContextAccess access, ChatTarget kind, Guid id, bool linked, CancellationToken ct)
    {
        var thread = await ThreadAsync(scope, threadId, ct);
        var visible = kind switch
        {
            ChatTarget.Lead => access.Guests && scope.IsOrgWide && index.IsConfigured && await LeadQuery(thread).AnyAsync(c => c.Id == id, ct),
            ChatTarget.Guest or ChatTarget.Supplier or ChatTarget.Booking => await Catalog(kind, scope, access).AnyAsync(r => r.Id == id, ct),
            _ => false,
        };
        if (!visible) throw Missing();
        await using var transaction = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(db, ct,
            (PostgresAdvisoryLocks.Scope.WhatsAppChat, thread.ContactHash));
        var existing = (await Links(thread).ToListAsync(ct)).SingleOrDefault(l => TargetId(l, kind) == id);
        if (!linked && existing is not null) db.Remove(existing);
        if (linked && existing is null)
            db.Add(new WhatsAppThreadLink
            {
                OrgId = scope.OrgId,
                ThreadId = threadId,
                BookingId = kind == ChatTarget.Booking ? id : null,
                GuestId = kind == ChatTarget.Guest ? id : null,
                SupplierId = kind == ChatTarget.Supplier ? id : null,
                LeadId = kind == ChatTarget.Lead ? id : null
            });
        await db.SaveChangesAsync(ct);
        if (transaction is not null) await transaction.CommitAsync(ct);
    }

    public async Task SaveLeadAsync(HostScope scope, Guid threadId, ChatContextAccess access, CancellationToken ct)
    {
        if (!access.Guests || !scope.IsOrgWide || !index.IsConfigured) throw Missing();
        var thread = await ThreadAsync(scope, threadId, ct);
        await using var transaction = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(db, ct,
            (PostgresAdvisoryLocks.Scope.WhatsAppChat, thread.ContactHash));
        var hash = index.Hash("+" + thread.Recipient);
        var contact = await db.GuestContacts.SingleOrDefaultAsync(c => c.OrgId == scope.OrgId && c.Channel == GuestContactChannel.WhatsApp && c.ValueHash == hash, ct);
        contact ??= await contacts.UpsertContactAsync(new(scope.OrgId, GuestContactChannel.WhatsApp, "+" + thread.Recipient,
            GuestContactOrigin.Manual, DisplayName: thread.DisplayName), ct);
        if (contact is null || contact.GuestId.HasValue || contact.GuestCrmProfileId.HasValue) throw Missing();
        if (!await Links(thread).AnyAsync(l => l.LeadId == contact.Id, ct))
        {
            db.WhatsAppThreadLinks.Add(new WhatsAppThreadLink { OrgId = thread.OrgId, ThreadId = thread.Id, LeadId = contact.Id });
            await db.SaveChangesAsync(ct);
        }
        if (transaction is not null) await transaction.CommitAsync(ct);
    }

    private IQueryable<GuestContact> LeadQuery(WhatsAppThread thread)
    {
        var hash = index.Hash("+" + thread.Recipient);
        return db.GuestContacts.Where(c => c.OrgId == thread.OrgId && c.Channel == GuestContactChannel.WhatsApp && c.ValueHash == hash
            && c.GuestId == null && c.GuestCrmProfileId == null);
    }

    private async Task<WhatsAppThread> ThreadAsync(HostScope scope, Guid threadId, CancellationToken ct) =>
        await WhatsAppChatService.InHostScope(db, scope).AsNoTracking().SingleOrDefaultAsync(t => t.Id == threadId, ct) ?? throw Missing();

    private IQueryable<WhatsAppThreadLink> Links(WhatsAppThread t) => db.WhatsAppThreadLinks.Where(l => l.OrgId == t.OrgId && l.ThreadId == t.Id);
    private static Guid? TargetId(WhatsAppThreadLink l, ChatTarget kind) => kind switch
    {
        ChatTarget.Guest => l.GuestId,
        ChatTarget.Booking => l.BookingId,
        ChatTarget.Supplier => l.SupplierId,
        ChatTarget.Lead => l.LeadId,
        _ => null,
    };
    private static ChatContextItem Item(ChatTarget kind, Row r) =>
        new(kind, r.Id, r.Name.Trim(), r.Code is null ? null : BookingCodes.Format(r.Code), r.CheckIn is { } day ? DateOnly.FromDateTime(day) : null, r.Property, r.PropertyId, r.LastJobId);

    [GeneratedRegex(@"\b[0-9A-HJKMNP-TV-Z]{5}-?[0-9A-HJKMNP-TV-Z]{5}\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BookingCodePattern();

    private async Task<string[]> MentionedCodesAsync(WhatsAppThread thread, CancellationToken ct)
    {
        var recent = await db.WhatsAppMessages.Where(m => m.OrgId == thread.OrgId && m.ThreadId == thread.Id)
            .OrderByDescending(m => m.SentAt).ThenByDescending(m => m.Id).Take(25).Select(m => m.Text).ToListAsync(ct);
        return recent.SelectMany(text => BookingCodePattern().Matches(text).Select(m => m.Value.Replace("-", "").ToUpperInvariant())).Distinct().ToArray();
    }

    private static NotFoundException Missing() => new("Conversation or target not found.") { Code = "whatsapp_context_not_found" };
}
