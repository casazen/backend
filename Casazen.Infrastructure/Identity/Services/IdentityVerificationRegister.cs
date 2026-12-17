using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Casazen.Core.Authorization;
using Casazen.Core.Identity.Contracts;
using Casazen.Core.Identity.Entities;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Identity.Services;

public sealed class IdentityVerificationRegister(AppDbContext db, ILogger<IdentityVerificationRegister> logger) : IIdentityVerificationRegister
{
    public static readonly string GenesisHash = new('0', IdentityVerificationRegisterEntry.HashLength);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<Guid> AppendAsync(IdentityRegisterAppend entry, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (!IdentityRegisterActions.All.Contains(entry.Action, StringComparer.Ordinal))
            throw new ArgumentException("Not an action of the register.", nameof(entry));

        var payload = entry.Payload.ActorName is null && !string.IsNullOrWhiteSpace(entry.ActorUserId)
            ? entry.Payload with { ActorName = await ActorNameAsync(entry.ActorUserId, ct) }
            : entry.Payload;
        var payloadJson = JsonSerializer.Serialize(payload, Json);

        await using var transaction = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(
            db, ct, (PostgresAdvisoryLocks.Scope.IdentityVerificationRegister, entry.OrgId.ToString("N")));

        var last = await db.IdentityVerificationRegisterEntries
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(e => e.OrgId == entry.OrgId)
            .OrderByDescending(e => e.Sequence)
            .Select(e => new { e.Sequence, e.EntryHash })
            .FirstOrDefaultAsync(ct);

        var row = new IdentityVerificationRegisterEntry
        {
            OrgId = entry.OrgId,
            Sequence = (last?.Sequence ?? 0) + 1,
            BookingId = entry.BookingId,
            PropertyId = entry.PropertyId,
            Action = entry.Action,
            Method = entry.Method,
            ActorUserId = string.IsNullOrWhiteSpace(entry.ActorUserId) ? null : entry.ActorUserId,
            PayloadJson = payloadJson,
            PayloadSha256 = Sha256(payloadJson),
            PreviousHash = last?.EntryHash ?? GenesisHash,
            CreatedAt = ToMicroseconds(entry.CreatedAt),
        };
        row.EntryHash = HashOf(row);

        db.IdentityVerificationRegisterEntries.Add(row);
        await db.SaveChangesAsync(ct);
        if (transaction is not null)
            await transaction.CommitAsync(ct);

        logger.LogInformation(
            "Identity register: entry {Sequence} ({Action}) for booking {BookingId} of org {OrgId}", row.Sequence, row.Action, row.BookingId, row.OrgId);
        return row.Id;
    }

    public async Task<IdentityRegisterPage> ListAsync(HostScope scope, IdentityRegisterQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(query);

        var page = Math.Max(1, query.Page);
        var pageSize = Math.Clamp(query.PageSize, 1, IdentityRegisterQuery.ExportLimit);
        var bookings = db.Bookings.Where(b => b.OrgId == scope.OrgId).InScope(scope);
        var entries = db.IdentityVerificationRegisterEntries
            .AsNoTracking()
            .Where(e => e.OrgId == scope.OrgId && bookings.Any(b => b.Id == e.BookingId));

        if (query.BookingId is { } bookingId)
            entries = entries.Where(e => e.BookingId == bookingId);
        if (query.PropertyId is { } propertyId)
            entries = entries.Where(e => e.PropertyId == propertyId);
        if (query.FromUtc is { } from)
            entries = entries.Where(e => e.CreatedAt >= from);
        if (query.ToUtc is { } to)
            entries = entries.Where(e => e.CreatedAt < to);
        if (!string.IsNullOrWhiteSpace(query.Action))
            entries = entries.Where(e => e.Action == query.Action);

        var total = await entries.CountAsync(ct);
        var rows = await entries
            .OrderByDescending(e => e.Sequence)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(e => new
            {
                Entry = e,
                PropertyName = db.Properties.Where(p => p.Id == e.PropertyId).Select(p => p.Name).FirstOrDefault(),
            })
            .ToListAsync(ct);

        var items = rows.Select(r =>
        {
            var intact = string.Equals(Sha256(r.Entry.PayloadJson), r.Entry.PayloadSha256, StringComparison.Ordinal);
            return new IdentityRegisterRow(
                r.Entry.Id,
                r.Entry.Sequence,
                r.Entry.BookingId,
                r.Entry.PropertyId,
                r.PropertyName,
                r.Entry.Action,
                r.Entry.Method,
                r.Entry.ActorUserId,
                r.Entry.CreatedAt,
                ReadPayload(r.Entry),
                r.Entry.EntryHash,
                intact);
        }).ToList();

        return new IdentityRegisterPage(items, total, page, pageSize, await VerifyChainAsync(scope.OrgId, ct));
    }

    public async Task<IdentityRegisterChainCheck> VerifyChainAsync(Guid orgId, CancellationToken ct)
    {
        var links = await db.IdentityVerificationRegisterEntries
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(e => e.OrgId == orgId)
            .OrderBy(e => e.Sequence)
            .Select(e => new IdentityVerificationRegisterEntry
            {
                OrgId = e.OrgId,
                Sequence = e.Sequence,
                BookingId = e.BookingId,
                PropertyId = e.PropertyId,
                Action = e.Action,
                Method = e.Method,
                ActorUserId = e.ActorUserId,
                PayloadSha256 = e.PayloadSha256,
                PreviousHash = e.PreviousHash,
                EntryHash = e.EntryHash,
                CreatedAt = e.CreatedAt,
            })
            .ToListAsync(ct);

        var previous = GenesisHash;
        long expected = 1;
        foreach (var link in links)
        {
            if (link.Sequence != expected
                || !string.Equals(link.PreviousHash, previous, StringComparison.Ordinal)
                || !string.Equals(HashOf(link), link.EntryHash, StringComparison.Ordinal))
            {
                logger.LogWarning("Identity register of org {OrgId} is broken at entry {Sequence}", orgId, expected);
                return new IdentityRegisterChainCheck(false, links.Count, expected);
            }

            previous = link.EntryHash;
            expected++;
        }

        return new IdentityRegisterChainCheck(true, links.Count, null);
    }

    public static string HashOf(IdentityVerificationRegisterEntry entry)
    {
        var canonical = string.Join('|',
            entry.PreviousHash,
            entry.Sequence.ToString(CultureInfo.InvariantCulture),
            entry.OrgId.ToString("N"),
            entry.BookingId.ToString("N"),
            entry.PropertyId.ToString("N"),
            entry.Action,
            entry.Method ?? string.Empty,
            entry.ActorUserId ?? string.Empty,
            ToMicroseconds(entry.CreatedAt).ToString("yyyy-MM-ddTHH:mm:ss.ffffffZ", CultureInfo.InvariantCulture),
            entry.PayloadSha256);
        return Sha256(canonical);
    }

    public static string Sha256(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    // PostgreSQL keeps microseconds: the instant hashed must be the instant read back.
    public static DateTime ToMicroseconds(DateTime value)
    {
        var utc = value.Kind == DateTimeKind.Utc ? value : DateTime.SpecifyKind(value, DateTimeKind.Utc);
        return new DateTime(utc.Ticks - (utc.Ticks % 10), DateTimeKind.Utc);
    }

    private IdentityRegisterPayload? ReadPayload(IdentityVerificationRegisterEntry entry)
    {
        try
        {
            return JsonSerializer.Deserialize<IdentityRegisterPayload>(entry.PayloadJson, Json);
        }
        catch (JsonException)
        {
            logger.LogWarning("Identity register entry {Sequence} of org {OrgId} has an unreadable payload", entry.Sequence, entry.OrgId);
            return null;
        }
    }

    private async Task<string?> ActorNameAsync(string userId, CancellationToken ct)
    {
        var user = await db.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => new { u.FirstName, u.LastName, u.Email })
            .FirstOrDefaultAsync(ct);
        if (user is null)
            return null;

        var name = $"{user.FirstName} {user.LastName}".Trim();
        return name.Length > 0 ? name : user.Email;
    }
}
