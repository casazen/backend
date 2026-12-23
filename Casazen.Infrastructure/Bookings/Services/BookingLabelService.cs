using Casazen.Core.Authorization;
using Casazen.Core.Bookings.Contracts;
using Casazen.Core.Bookings.Entities;
using Casazen.Core.Exceptions;
using Casazen.Core.Properties.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Casazen.Infrastructure.Bookings.Services;

public sealed class BookingLabelService(AppDbContext db, TimeProvider timeProvider) : IBookingLabelService
{
    public async Task<IReadOnlyList<BookingLabelUsage>> ListAsync(HostScope scope, CancellationToken ct = default)
    {
        var labels = await db.BookingLabels.AsNoTracking()
            .Where(l => l.OrgId == scope.OrgId)
            .OrderBy(l => l.SortOrder).ThenBy(l => l.Name)
            .ToListAsync(ct);
        var counts = await UsageIn(scope)
            .GroupBy(link => link.LabelId)
            .Select(group => new { group.Key, Count = group.Count() })
            .ToDictionaryAsync(group => group.Key, group => group.Count, ct);
        return [.. labels.Select(l => new BookingLabelUsage(l.Id, l.Name, l.Color, counts.GetValueOrDefault(l.Id)))];
    }

    public async Task<BookingLabelUsage> CreateAsync(HostScope scope, string? name, string? color, CancellationToken ct = default)
    {
        var (cleanName, cleanColor) = Validate(name, color);
        await using var transaction = await LockNamesAsync(scope.OrgId, ct);
        await EnsureNameFreeAsync(scope.OrgId, cleanName, null, ct);
        var last = await db.BookingLabels.Where(l => l.OrgId == scope.OrgId).MaxAsync(l => (int?)l.SortOrder, ct) ?? -1;
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var label = new BookingLabel { OrgId = scope.OrgId, Name = cleanName, Color = cleanColor, SortOrder = last + 1, CreatedAt = now, UpdatedAt = now };
        db.BookingLabels.Add(label);
        await SaveAsync(ct);
        if (transaction is not null)
            await transaction.CommitAsync(ct);
        return new BookingLabelUsage(label.Id, label.Name, label.Color, 0);
    }

    public async Task<BookingLabelUsage> UpdateAsync(HostScope scope, Guid labelId, string? name, string? color, CancellationToken ct = default)
    {
        var (cleanName, cleanColor) = Validate(name, color);
        await using var transaction = await LockNamesAsync(scope.OrgId, ct);
        var label = await FindAsync(scope.OrgId, labelId, ct);
        await EnsureNameFreeAsync(scope.OrgId, cleanName, labelId, ct);
        label.Name = cleanName;
        label.Color = cleanColor;
        label.UpdatedAt = timeProvider.GetUtcNow().UtcDateTime;
        await SaveAsync(ct);
        if (transaction is not null)
            await transaction.CommitAsync(ct);
        return new BookingLabelUsage(label.Id, label.Name, label.Color, await UsageIn(scope).CountAsync(link => link.LabelId == labelId, ct));
    }

    public async Task DeleteAsync(Guid orgId, Guid labelId, CancellationToken ct = default)
    {
        db.BookingLabels.Remove(await FindAsync(orgId, labelId, ct));
        await db.SaveChangesAsync(ct);
    }

    public async Task<IReadOnlyList<BookingLabelView>> GetForBookingAsync(Guid orgId, Guid bookingId, CancellationToken ct = default) =>
        (await GetForBookingsAsync(orgId, [bookingId], ct)).GetValueOrDefault(bookingId) ?? [];

    public async Task<IReadOnlyDictionary<Guid, IReadOnlyList<BookingLabelView>>> GetForBookingsAsync(
        Guid orgId, IReadOnlyCollection<Guid> bookingIds, CancellationToken ct = default)
    {
        if (bookingIds.Count == 0)
            return new Dictionary<Guid, IReadOnlyList<BookingLabelView>>();

        var rows = await db.BookingLabelLinks.AsNoTracking()
            .Where(link => link.OrgId == orgId && bookingIds.Contains(link.BookingId))
            .OrderBy(link => link.Label.SortOrder).ThenBy(link => link.Label.Name)
            .Select(link => new { link.BookingId, link.LabelId, link.Label.Name, link.Label.Color })
            .ToListAsync(ct);
        return rows.GroupBy(row => row.BookingId).ToDictionary(
            group => group.Key,
            group => (IReadOnlyList<BookingLabelView>)[.. group.Select(row => new BookingLabelView(row.LabelId, row.Name, row.Color))]);
    }

    public async Task<IReadOnlyList<BookingLabelView>> ReplaceForBookingAsync(
        Guid orgId, Guid bookingId, IReadOnlyCollection<Guid> labelIds, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(labelIds);
        var wanted = labelIds.Distinct().ToList();

        // Two saves of the same stay at once would both insert the same pair: they are taken one at a time.
        await using var transaction = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(
            db, ct, (PostgresAdvisoryLocks.Scope.BookingLabels, bookingId.ToString("N")));
        if (await db.BookingLabels.CountAsync(l => l.OrgId == orgId && wanted.Contains(l.Id), ct) != wanted.Count)
            throw NotFound();

        var stored = await db.BookingLabelLinks.Where(link => link.OrgId == orgId && link.BookingId == bookingId).ToListAsync(ct);
        db.BookingLabelLinks.RemoveRange(stored.Where(link => !wanted.Contains(link.LabelId)));
        var now = timeProvider.GetUtcNow().UtcDateTime;
        db.BookingLabelLinks.AddRange(wanted
            .Where(id => stored.All(link => link.LabelId != id))
            .Select(id => new BookingLabelLink { OrgId = orgId, BookingId = bookingId, LabelId = id, CreatedAt = now }));
        await db.SaveChangesAsync(ct);
        if (transaction is not null)
            await transaction.CommitAsync(ct);
        return await GetForBookingAsync(orgId, bookingId, ct);
    }

    private IQueryable<BookingLabelLink> UsageIn(HostScope scope)
    {
        var bookings = db.Bookings.AsNoTracking().Where(b => b.OrgId == scope.OrgId).InScope(scope);
        return db.BookingLabelLinks.AsNoTracking().Where(link => link.OrgId == scope.OrgId && bookings.Any(b => b.Id == link.BookingId));
    }

    private static (string Name, string Color) Validate(string? name, string? color)
    {
        var cleanName = name?.Trim();
        var cleanColor = PropertyPlannerIdentity.NormalizeColor(color);
        return !string.IsNullOrEmpty(cleanName) && cleanName.Length <= BookingLabel.NameMaxLength
            && cleanColor is not null && PropertyPlannerIdentity.IsValidColor(cleanColor)
            ? (cleanName, cleanColor)
            : throw new DomainRuleException(BookingLabelErrors.Invalid, "BookingLabelInvalid", BookingLabel.NameMaxLength);
    }

    // The unique index of the table tells «Famiglia» from «famiglia»: two labels saved at once are compared one after the other.
    private Task<Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction?> LockNamesAsync(Guid orgId, CancellationToken ct) =>
        PostgresAdvisoryLocks.BeginLockedTransactionAsync(db, ct, (PostgresAdvisoryLocks.Scope.BookingLabels, orgId.ToString("N")));

    private async Task EnsureNameFreeAsync(Guid orgId, string name, Guid? exceptId, CancellationToken ct)
    {
        var lowered = name.ToLower();
        if (await db.BookingLabels.AnyAsync(l => l.OrgId == orgId && l.Id != exceptId && l.Name.ToLower() == lowered, ct))
            throw NameTaken();
    }

    private async Task<BookingLabel> FindAsync(Guid orgId, Guid labelId, CancellationToken ct) =>
        await db.BookingLabels.FirstOrDefaultAsync(l => l.Id == labelId && l.OrgId == orgId, ct) ?? throw NotFound();

    private async Task SaveAsync(CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: BookingLabel.NameIndexName })
        {
            throw NameTaken();
        }
    }

    private static DomainConflictException NameTaken() => new(BookingLabelErrors.NameTaken, "BookingLabelNameTaken");

    private static NotFoundException NotFound() => new("Booking label not found") { Code = BookingLabelErrors.NotFound, MessageKey = "BookingLabelNotFound" };
}
