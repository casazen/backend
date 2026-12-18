using Casazen.Core.Bookings.Contracts;
using Casazen.Core.Bookings.Entities;
using Casazen.Core.Bookings.Enums;
using Casazen.Core.Exceptions;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Bookings.Services;

public sealed class BookingNoteService(AppDbContext db, TimeProvider? timeProvider = null) : IBookingNoteService
{
    public const string InvalidCode = "booking_note_invalid";
    public const string NotFoundCode = "booking_note_not_found";
    public const string NotAuthorCode = "booking_note_not_author";

    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    public async Task<IReadOnlyList<BookingNoteView>> ListAsync(Guid orgId, Guid bookingId, BookingNoteAudience? audience, CancellationToken ct = default) =>
        await db.BookingNotes.AsNoTracking()
            .Where(n => n.OrgId == orgId && n.BookingId == bookingId && (audience == null || n.Audience == audience))
            .OrderByDescending(n => n.CreatedAt).ThenByDescending(n => n.Id)
            .Select(n => new BookingNoteView(n.Id, n.Audience, n.Text, n.AuthorName, n.AuthorUserId, n.CreatedAt, n.UpdatedAt))
            .ToListAsync(ct);

    public async Task<BookingNoteView> CreateAsync(
        Guid orgId, Guid bookingId, BookingNoteAudience? audience, string? text, BookingNoteAuthor author, CancellationToken ct = default)
    {
        if (audience is not { } kind || !Enum.IsDefined(kind))
            throw Invalid();
        var clean = Clean(text);
        if (!await db.Bookings.AnyAsync(b => b.Id == bookingId && b.OrgId == orgId, ct))
            throw new NotFoundException($"Booking {bookingId} not found") { Code = "booking_not_found", MessageKey = "BookingNotFound" };

        var person = await db.Users.AsNoTracking()
            .Where(u => u.Id == author.UserId)
            .Select(u => new { u.FirstName, u.LastName })
            .FirstOrDefaultAsync(ct);
        var now = _clock.GetUtcNow().UtcDateTime;
        var note = new BookingNote
        {
            OrgId = orgId,
            BookingId = bookingId,
            Audience = kind,
            Text = clean,
            AuthorUserId = author.UserId,
            AuthorName = Clip(ShortName(person?.FirstName, person?.LastName)),
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.BookingNotes.Add(note);
        await db.SaveChangesAsync(ct);
        return View(note);
    }

    public async Task<BookingNoteView> UpdateAsync(
        Guid orgId, Guid bookingId, Guid noteId, string? text, BookingNoteAuthor author, CancellationToken ct = default)
    {
        var clean = Clean(text);
        var note = await FindOwnAsync(orgId, bookingId, noteId, author, ct);
        note.Text = clean;
        note.UpdatedAt = _clock.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync(ct);
        return View(note);
    }

    public async Task DeleteAsync(Guid orgId, Guid bookingId, Guid noteId, BookingNoteAuthor author, CancellationToken ct = default)
    {
        var note = await FindOwnAsync(orgId, bookingId, noteId, author, ct);
        db.BookingNotes.Remove(note);
        await db.SaveChangesAsync(ct);
    }

    private async Task<BookingNote> FindOwnAsync(Guid orgId, Guid bookingId, Guid noteId, BookingNoteAuthor author, CancellationToken ct)
    {
        var note = await db.BookingNotes.FirstOrDefaultAsync(n => n.Id == noteId && n.OrgId == orgId && n.BookingId == bookingId, ct)
            ?? throw new NotFoundException($"Booking note {noteId} not found") { Code = NotFoundCode, MessageKey = "BookingNoteNotFound" };
        if (!author.IsAdmin && !string.Equals(note.AuthorUserId, author.UserId, StringComparison.Ordinal))
            throw new DomainForbiddenException(NotAuthorCode, "BookingNoteNotAuthor");
        return note;
    }

    private static string Clean(string? text)
    {
        var clean = text?.Trim();
        if (string.IsNullOrEmpty(clean) || clean.Length > BookingNote.TextMaxLength)
            throw Invalid();
        return clean;
    }

    // The team sees who wrote a note, never more than a first name and an initial.
    private static string ShortName(string? first, string? last)
    {
        var given = first?.Trim() ?? string.Empty;
        var family = last?.Trim() ?? string.Empty;
        return family.Length == 0 ? given : $"{given} {family[0]}.".Trim();
    }

    private static string Clip(string name)
    {
        var clean = name.Trim();
        return clean.Length <= BookingNote.AuthorNameMaxLength ? clean : clean[..BookingNote.AuthorNameMaxLength];
    }

    private static DomainRuleException Invalid() => new(InvalidCode, "BookingNoteInvalid", BookingNote.TextMaxLength);

    private static BookingNoteView View(BookingNote n) =>
        new(n.Id, n.Audience, n.Text, n.AuthorName, n.AuthorUserId, n.CreatedAt, n.UpdatedAt);
}
