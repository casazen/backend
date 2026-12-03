using Casazen.Core.Entities;
using Casazen.Core.Exceptions;
using Casazen.Core.Options;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.External;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Services;

public sealed record WhatsAppNumberInfo(string Id, string DisplayNumber, string BusinessAccountId, string OpeningTemplate,
    string LanguageCode, bool Connected, DateTime? VerifiedAt, Guid? Revision);
public sealed record WhatsAppNumberInput(string BusinessAccountId, string OpeningTemplate, string LanguageCode, string? AccessToken, Guid? Revision);

public sealed class WhatsAppNumberDirectory(AppDbContext db, IOptions<WhatsAppHubOptions> options, IDataProtectionProvider protection,
    WhatsAppManagementClient graph, TimeProvider clock)
{
    private readonly IDataProtector secrets = protection.CreateProtector("Casazen.WhatsApp.NumberToken.v1");
    public bool SetupReady => options.Value.Enabled && ValidId(options.Value.AppId);
    private static bool ValidId(string? id) => id is { Length: > 0 and <= 32 } && id.All(char.IsAsciiDigit);
    // Webhook traffic has no authenticated tenant. PhoneNumberId is globally unique.
    private IQueryable<WhatsAppNumberConnection> Rows => db.WhatsAppNumberConnections.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]);
    private WhatsAppHubNumber? Legacy(string id) => options.Value.Numbers.GetValueOrDefault(id);

    private WhatsAppHubNumber? Runtime(WhatsAppNumberConnection row) => row.ProtectedAccessToken is null ? null :
        new()
        {
            OrgId = row.OrgId,
            DisplayNumber = row.DisplayNumber,
            OpeningTemplate = row.OpeningTemplate,
            LanguageCode = row.LanguageCode,
            OpeningText = row.OpeningText,
            AccessToken = secrets.Unprotect(row.ProtectedAccessToken)
        };

    public async Task<WhatsAppHubNumber?> ResolveAsync(string id, CancellationToken ct)
    {
        if (!options.Value.Enabled || !ValidId(id)) return null;
        var row = await Rows.AsNoTracking().SingleOrDefaultAsync(x => x.PhoneNumberId == id, ct);
        return row is null ? Legacy(id) : Runtime(row);
    }

    public async Task<IReadOnlyList<WhatsAppNumberInfo>> ListAsync(Guid org, CancellationToken ct)
    {
        var legacy = options.Value.Numbers.Where(n => n.Value.OrgId == org).ToDictionary();
        var keys = legacy.Keys.ToArray();
        var saved = await Rows.AsNoTracking().Where(n => n.OrgId == org || keys.Contains(n.PhoneNumberId)).ToListAsync(ct);
        foreach (var n in saved) legacy.Remove(n.PhoneNumberId);
        return saved.Where(n => n.OrgId == org).Select(n => new WhatsAppNumberInfo(n.PhoneNumberId, n.DisplayNumber, n.BusinessAccountId,
            n.OpeningTemplate, n.LanguageCode, n.ProtectedAccessToken != null, n.VerifiedAt, n.Revision))
            .Concat(legacy.Select(n => new WhatsAppNumberInfo(n.Key, n.Value.DisplayNumber, "", n.Value.OpeningTemplate, n.Value.LanguageCode, true, null, null)))
            .OrderBy(n => n.DisplayNumber).ToList();
    }

    public async Task<IReadOnlyList<(string Id, string DisplayNumber, string OpeningText)>> SendersAsync(Guid org, CancellationToken ct)
    {
        if (!options.Value.Enabled) return [];
        var legacy = options.Value.Numbers.Where(n => n.Value.OrgId == org).ToDictionary();
        var keys = legacy.Keys.ToArray();
        var rows = await Rows.AsNoTracking().Where(n => n.OrgId == org || keys.Contains(n.PhoneNumberId))
            .Select(n => new { n.OrgId, n.PhoneNumberId, n.DisplayNumber, n.OpeningText, Active = n.ProtectedAccessToken != null }).ToListAsync(ct);
        foreach (var row in rows) legacy.Remove(row.PhoneNumberId);
        return rows.Where(n => n.OrgId == org && n.Active).Select(n => (n.PhoneNumberId, n.DisplayNumber, n.OpeningText))
            .Concat(legacy.Where(n => !string.IsNullOrWhiteSpace(n.Value.OpeningTemplate) && !string.IsNullOrWhiteSpace(n.Value.OpeningText))
                .Select(n => (n.Key, n.Value.DisplayNumber, n.Value.OpeningText))).OrderBy(n => n.DisplayNumber).ToList();
    }

    private async Task<WhatsAppNumberConnection?> OwnedAsync(Guid org, string id, CancellationToken ct)
    {
        if (!ValidId(id)) throw WhatsAppManagementClient.Failure("number");
        var row = await Rows.AsNoTracking().SingleOrDefaultAsync(x => x.PhoneNumberId == id, ct);
        if ((row != null && row.OrgId != org) || (Legacy(id) is { } existing && existing.OrgId != org))
            throw new DomainConflictException("whatsapp_setup_reserved", "WhatsAppSetupFailed");
        return row;
    }

    public async Task VerifyAsync(Guid org, string id, CancellationToken ct)
    {
        var row = await OwnedAsync(org, id, ct);
        if (row?.ProtectedAccessToken is null) throw WhatsAppManagementClient.Failure("edit");
        await SaveAsync(org, id, new(row.BusinessAccountId, row.OpeningTemplate, row.LanguageCode, null, row.Revision), ct, subscribe: false);
    }

    public async Task SaveAsync(Guid org, string id, WhatsAppNumberInput input, CancellationToken ct, bool subscribe = true)
    {
        if (!SetupReady) throw WhatsAppManagementClient.Failure("platform");
        var previous = await OwnedAsync(org, id, ct);
        CheckRevision(previous, input.Revision);
        var token = input.AccessToken;
        if (string.IsNullOrWhiteSpace(token))
            token = previous == null ? Legacy(id)?.AccessToken : previous.ProtectedAccessToken != null ? secrets.Unprotect(previous.ProtectedAccessToken) : null;
        if (!ValidId(input.BusinessAccountId) || input.OpeningTemplate is not { Length: > 0 and <= 512 } ||
            !input.OpeningTemplate.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '_') ||
            input.LanguageCode is not { Length: >= 2 and <= 12 } || !input.LanguageCode.All(c => char.IsAsciiLetter(c) || c == '_') ||
            token is not { Length: > 0 and <= 4096 } || token.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.' or '|')))
            throw WhatsAppManagementClient.Failure("input");

        var verified = await graph.CheckAsync(input.BusinessAccountId, id, token, input.OpeningTemplate, input.LanguageCode, subscribe, ct);
        await using var tx = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(db, ct, (PostgresAdvisoryLocks.Scope.WhatsAppNumber, id));
        var current = await OwnedAsync(org, id, ct);
        CheckRevision(current, input.Revision);
        var record = current ?? new WhatsAppNumberConnection { PhoneNumberId = id, OrgId = org };
        if (current == null) db.Add(record); else db.Attach(record);
        record.DisplayNumber = verified.DisplayNumber;
        record.OpeningText = verified.OpeningText;
        record.BusinessAccountId = input.BusinessAccountId;
        record.OpeningTemplate = input.OpeningTemplate;
        record.LanguageCode = input.LanguageCode;
        record.ProtectedAccessToken = secrets.Protect(token);
        record.VerifiedAt = clock.GetUtcNow().UtcDateTime;
        record.Revision = Guid.NewGuid();
        await db.SaveChangesAsync(ct);
        if (tx != null) await tx.CommitAsync(ct);
        db.Entry(record).State = EntityState.Detached;
    }

    public async Task DisconnectAsync(Guid org, string id, Guid? revision, CancellationToken ct)
    {
        await using var tx = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(db, ct, (PostgresAdvisoryLocks.Scope.WhatsAppNumber, id));
        var row = await OwnedAsync(org, id, ct);
        if (row == null && Legacy(id) == null) throw new NotFoundException("Number not found.");
        CheckRevision(row, revision);
        if (row == null)
        {
            var legacy = Legacy(id)!;
            row = new() { PhoneNumberId = id, OrgId = org, DisplayNumber = legacy.DisplayNumber, OpeningTemplate = legacy.OpeningTemplate, LanguageCode = legacy.LanguageCode };
            db.Add(row);
        }
        else db.Attach(row);
        row.ProtectedAccessToken = null;
        row.VerifiedAt = null;
        row.Revision = Guid.NewGuid();
        await db.SaveChangesAsync(ct);
        if (tx != null) await tx.CommitAsync(ct);
        db.Entry(row).State = EntityState.Detached;
    }

    private static void CheckRevision(WhatsAppNumberConnection? saved, Guid? expected)
    {
        if (saved?.Revision != expected) throw new DomainConflictException("whatsapp_setup_changed", "WhatsAppSetupFailed");
    }
}
