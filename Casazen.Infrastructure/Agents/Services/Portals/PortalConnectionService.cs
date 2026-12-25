using System.Globalization;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Agents.Portals;
using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Exceptions;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Agents.Services.Portals;

public sealed class PortalConnectionService(
    AppDbContext db,
    PortalStore store,
    IPortalCatalog catalog,
    IPortalBrowser browser,
    PortalVault vault,
    PortalCodeChannels channels,
    PortalCodes codes,
    PortalFollowUp followUp,
    PortalWaits waits,
    PortalReceipts receipts,
    PortalCredentialLetter letter,
    IAgentReachReader reaches,
    IAgentAccess access) : IPortalConnectionService
{
    private const int HistoryLength = 200;

    private const int MaxUserNameLength = 200;

    private const int MaxPasswordLength = 200;

    private static readonly TimeSpan LongestCheck = TimeSpan.FromMinutes(15);

    public async Task<IReadOnlyList<PortalConnectionView>> ListAsync(Guid orgId, string userId, CancellationToken ct)
    {
        var reach = await ReachAsync(orgId, userId, ct);
        return await ViewsAsync(orgId, [.. (await store.ListAsync(orgId, ct)).Where(row => reach.ReachesAll(row.PropertyIds))], ct);
    }

    public async Task<PortalConnectionView> GetAsync(Guid orgId, string userId, Guid id, CancellationToken ct) => await ViewAsync(await FindAsync(orgId, userId, id, ct), ct);

    public async Task<IReadOnlyList<PortalAccessEntry>> HistoryAsync(Guid orgId, string userId, Guid id, CancellationToken ct)
    {
        await FindAsync(orgId, userId, id, ct);
        var logs = await db.PortalAccessLogs.AsNoTracking().Where(log => log.OrgId == orgId && log.ConnectionId == id).OrderByDescending(log => log.At).Take(HistoryLength).ToListAsync(ct);
        var names = await NamesAsync(logs.Select(log => log.UserId), ct);
        return [.. logs.Select(log => new PortalAccessEntry(log, NameOf(names, log.UserId)))];
    }

    public async Task<PortalConnectionView> CreateAsync(Guid orgId, string userId, PortalConnectionDraft draft, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(draft);

        var card = CardOf(draft.PortalKey);
        var kind = draft.AccessKind ?? throw PortalErrors.Invalid("portal_access_invalid", "PortalAccessInvalid");
        CheckKind(card, kind);
        var now = store.Now;
        var connection = new PortalConnection
        {
            OrgId = orgId,
            PortalKey = card.Key,
            Label = LabelOf(draft.Label) ?? card.Name.It,
            PropertyIds = await HousesAsync(orgId, userId, draft.PropertyIds, ct),
            AccessKind = kind,
            HolderUserId = userId,
            // What sends something to an office is turned on by a person, one operation at a time.
            AllowedOperations = OperationsOf(card, draft.AllowedOperations) ?? [.. card.Operations.Where(operation => operation.Kind == PortalOperationKind.Read).Select(operation => operation.Key)],
            CreatedByUserId = userId,
            CreatedAt = now,
            UpdatedAt = now,
        };
        Consent(connection, kind, draft.ConsentTextVersion);
        var secrets = Merge(new PortalSecrets { DelegateUserId = await DelegateAsync(orgId, draft.DelegateUserId, ct) }, kind, draft);
        if (secrets != new PortalSecrets())
            vault.Put(connection, secrets);
        await store.AddAsync(connection, ct);
        if (connection.ConsentAt is not null)
            await store.LogAsync(connection, PortalAccessLogKind.Consent, PortalAccessOutcome.Ok, PortalReasons.Consented, null, userId, ct);
        return await ViewAsync(secrets.HasPassword ? await followUp.CheckAsync(connection, ct) ?? connection : connection, ct);
    }

    public async Task<PortalConnectionView> UpdateAsync(Guid orgId, string userId, Guid id, PortalConnectionDraft draft, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(draft);

        var before = await OpenAsync(orgId, userId, id, ct);
        var card = CardOf(before.PortalKey);
        var kind = draft.AccessKind ?? before.AccessKind;
        // The yes of a person covers what they saw: only they can make it wider.
        if (PortalConsent.IsPersonal(before.AccessKind) && before.HolderUserId != userId)
            throw PortalErrors.NotTheHolder();
        if (kind != before.AccessKind)
            CheckKind(card, kind);
        var givesSecrets = draft.UserName is not null || draft.Password is not null || draft.TotpKey is not null;
        if (givesSecrets && PortalConsent.IsPersonal(kind))
            throw PortalErrors.Invalid("portal_consent_required", "PortalConsentRequired");

        var houses = draft.PropertyIds is null ? before.PropertyIds : await HousesAsync(orgId, userId, draft.PropertyIds, ct);
        var operations = OperationsOf(card, draft.AllowedOperations);
        var delegateUser = draft.DelegateUserId is null ? null : await DelegateAsync(orgId, draft.DelegateUserId, ct);
        var opensAgain = givesSecrets || kind != before.AccessKind;
        var changed = await store.ChangeAsync(
            orgId, id,
            row =>
            {
                row.Label = LabelOf(draft.Label) ?? row.Label;
                row.PropertyIds = houses;
                row.AllowedOperations = operations ?? row.AllowedOperations;
                var known = vault.Secrets(row);
                var secrets = kind == row.AccessKind ? known : known.WithoutCredentials();
                if (draft.DelegateUserId is not null)
                    secrets = secrets with { DelegateUserId = delegateUser };
                if (opensAgain)
                {
                    secrets = Merge(secrets, kind, draft);
                    // A yes is of who said it: whoever takes the place of the holder reads the text and says theirs.
                    Consent(row, kind, draft.ConsentTextVersion ?? (row.HolderUserId == userId ? row.ConsentTextVersion : null));
                    row.AccessKind = kind;
                    row.HolderUserId = userId;
                    row.Status = PortalConnectionStatus.Draft;
                    row.LastErrorCode = null;
                    row.SessionExpiresAt = null;
                    vault.Put(row, new PortalWork());
                }

                if (secrets != known)
                    vault.Put(row, secrets);
            },
            ct, userId) ?? throw PortalErrors.NotFound();
        if (opensAgain)
        {
            if (changed.ConsentAt is not null)
                await store.LogAsync(changed, PortalAccessLogKind.Consent, PortalAccessOutcome.Ok, PortalReasons.Consented, null, userId, ct);
            await CloseBrowsersAsync(before);
            if (vault.Secrets(changed).HasPassword)
                changed = await followUp.CheckAsync(changed, ct) ?? changed;
        }

        return await ViewAsync(changed, ct);
    }

    public async Task DeleteAsync(Guid orgId, string userId, Guid id, CancellationToken ct)
    {
        var connection = await FindAsync(orgId, userId, id, ct);
        await CloseBrowsersAsync(connection);
        await store.RemoveAsync(orgId, id, userId, ct);
        await waits.WakeAsync(orgId, id, ct);
    }

    public async Task<PortalConnectionView> TestAsync(Guid orgId, string userId, Guid id, CancellationToken ct)
    {
        var connection = await OpenAsync(orgId, userId, id, ct);
        if (connection.Status == PortalConnectionStatus.Blocked)
            throw PortalErrors.Stopped(connection.LastErrorCode ?? PortalReasons.PasswordRejected);
        if (!browser.IsConfigured)
            throw PortalErrors.Stopped(PortalReasons.BrowserUnavailable);
        return await ViewAsync(IsUnderWay(connection) ? connection : await followUp.CheckAsync(connection, ct) ?? connection, ct);
    }

    public async Task<PortalConnectionView> EnterCodeAsync(Guid orgId, string userId, Guid id, string? code, CancellationToken ct)
    {
        var connection = await OpenAsync(orgId, userId, id, ct);
        if (connection.Status == PortalConnectionStatus.Blocked)
            throw PortalErrors.Stopped(connection.LastErrorCode ?? PortalReasons.PasswordRejected);
        if (connection.AccessKind is not (PortalAccessKind.OtpApp or PortalAccessKind.OtpEmail or PortalAccessKind.OtpSms or PortalAccessKind.SpidAutomatic))
            throw PortalErrors.Invalid("portal_access_invalid", "PortalAccessInvalid");

        if (string.IsNullOrWhiteSpace(code))
        {
            followUp.AskNewCode(orgId, id);
            return await ViewAsync(connection, ct);
        }

        if (PortalCodeText.Typed(code) is not { } typed)
            throw PortalErrors.Invalid("portal_code_invalid", "PortalCodeInvalid");
        var reason = await codes.TypeAsync(orgId, id, typed, userId, ct);
        if (reason != PortalReasons.SignedIn)
            throw PortalErrors.Stopped(reason);
        return await GetAsync(orgId, userId, id, ct);
    }

    public async Task<PortalConnectionView> ConsentToSpidAsync(Guid orgId, string userId, Guid id, SpidConsentDraft draft, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(draft);

        var before = await OpenAsync(orgId, userId, id, ct);
        var card = CardOf(before.PortalKey);
        var provider = catalog.SpidProviders.FirstOrDefault(known => known.Key == draft.Provider);
        if (!card.Access.Contains(PortalAccessKind.SpidAutomatic) || provider?.Automatic is null || !catalog.IsUsable(provider))
            throw PortalErrors.Invalid("portal_spid_not_automatic", "PortalSpidNotAutomatic");
        if (!draft.IsMine || draft.TextVersion != PortalConsent.SpidVersion)
            throw PortalErrors.Invalid("portal_consent_required", "PortalConsentRequired");
        if (before.AccessKind == PortalAccessKind.SpidAutomatic && before.HolderUserId != userId)
            throw PortalErrors.NotTheHolder();

        var given = new PortalConnectionDraft { UserName = draft.UserName, Password = draft.Password };
        var changed = await store.ChangeAsync(
            orgId, id,
            row =>
            {
                var secrets = Merge(vault.Secrets(row).WithoutCredentials(), PortalAccessKind.SpidAutomatic, given) with { SpidProvider = provider.Key };
                if (!secrets.HasPassword)
                    throw PortalErrors.Invalid("portal_credentials_missing", "PortalCredentialsMissing");
                vault.Put(row, secrets);
                vault.Put(row, new PortalWork { Report = vault.Work(row).Report });
                row.AccessKind = PortalAccessKind.SpidAutomatic;
                row.HolderUserId = userId;
                row.SessionExpiresAt = null;
                Consent(row, PortalAccessKind.SpidAutomatic, draft.TextVersion);
            },
            ct, userId) ?? throw PortalErrors.NotFound();
        await CloseBrowsersAsync(before);
        await store.LogAsync(changed, PortalAccessLogKind.Consent, PortalAccessOutcome.Ok, PortalReasons.Consented, null, userId, ct);
        return await ViewAsync(await followUp.CheckAsync(changed, ct) ?? changed, ct);
    }

    public async Task<PortalConnectionView> StopSpidAsync(Guid orgId, string userId, Guid id, CancellationToken ct)
    {
        var before = await OpenAsync(orgId, userId, id, ct);
        if (before.AccessKind != PortalAccessKind.SpidAutomatic)
            return await ViewAsync(before, ct);

        var changed = await ForgetAsync(before, row =>
        {
            row.AccessKind = PortalAccessKind.Assisted;
            row.Status = row.Status == PortalConnectionStatus.Connected ? PortalConnectionStatus.Connected : PortalConnectionStatus.Draft;
        }, userId, ct);
        await store.LogAsync(changed, PortalAccessLogKind.Revoke, PortalAccessOutcome.Ok, PortalReasons.AutomaticStopped, null, userId, ct);
        return await ViewAsync(changed, ct);
    }

    public async Task<PortalConnectionView> RevokeAsync(Guid orgId, string userId, Guid id, CancellationToken ct)
    {
        var before = await FindAsync(orgId, userId, id, ct);
        if (before.Status == PortalConnectionStatus.Revoked)
            return await ViewAsync(before, ct);

        var changed = await ForgetAsync(before, row =>
        {
            row.Status = PortalConnectionStatus.Revoked;
            row.NextNeededAt = null;
        }, userId, ct);
        await store.LogAsync(changed, PortalAccessLogKind.Revoke, PortalAccessOutcome.Ok, PortalReasons.Revoked, null, userId, ct);
        await waits.WakeAsync(orgId, id, ct);
        return await ViewAsync(changed, ct);
    }

    public async Task<PortalReceiptFile?> OpenReceiptAsync(Guid orgId, string userId, Guid id, string fileName, CancellationToken ct)
    {
        await FindAsync(orgId, userId, id, ct);
        return await receipts.OpenAsync(orgId, id, fileName, ct);
    }

    public async Task<PortalCredentialRequest> RequestCredentialsAsync(
        Guid orgId, string userId, string portalKey, IReadOnlyList<Guid>? propertyIds, bool send, CancellationToken ct)
    {
        var card = CardOf(portalKey);
        var houses = await HousesAsync(orgId, userId, propertyIds, ct);
        var (request, content) = await letter.WriteAsync(orgId, card, houses, ct);
        if (!send)
            return request;

        if (!letter.Send(request, content))
            throw new DomainConflictException("portal_request_not_sent", "PortalRequestNotSent");
        var known = (await store.ListAsync(orgId, ct)).FirstOrDefault(row => row.PortalKey == card.Key && row.Status == PortalConnectionStatus.Draft);
        if (known is not null)
        {
            await store.ChangeAsync(orgId, known.Id, row => row.LastErrorCode = PortalReasons.CredentialsRequested, ct);
        }
        else
        {
            await store.AddAsync(
                new PortalConnection
                {
                    OrgId = orgId,
                    PortalKey = card.Key,
                    Label = card.Name.It,
                    PropertyIds = houses,
                    AccessKind = card.Access[0],
                    HolderUserId = userId,
                    LastErrorCode = PortalReasons.CredentialsRequested,
                    AllowedOperations = [.. card.Operations.Where(operation => operation.Kind == PortalOperationKind.Read).Select(operation => operation.Key)],
                    CreatedByUserId = userId,
                    CreatedAt = store.Now,
                    UpdatedAt = store.Now,
                },
                ct);
        }

        return request with { Sent = true };
    }

    // A check that waited for a code that never came, or that stopped with the server, can start again.
    private bool IsUnderWay(PortalConnection connection) =>
        connection.Status == PortalConnectionStatus.Testing
        && (vault.Work(connection).Pending?.ExpiresAt > store.Now || (connection.LastErrorCode is null && connection.UpdatedAt > store.Now - LongestCheck));

    private async Task<PortalConnection> ForgetAsync(PortalConnection before, Action<PortalConnection> change, string userId, CancellationToken ct)
    {
        var changed = await store.ChangeAsync(
            before.OrgId, before.Id,
            row =>
            {
                row.SecretCipher = null;
                row.SessionCipher = null;
                row.SessionExpiresAt = null;
                row.ConsentAt = null;
                row.ConsentTextVersion = null;
                row.LastErrorCode = null;
                change(row);
            },
            ct, userId) ?? throw PortalErrors.NotFound();
        await CloseBrowsersAsync(before);
        return changed;
    }

    // A browser still open is an access still open.
    private async Task CloseBrowsersAsync(PortalConnection connection)
    {
        var work = vault.Work(connection);
        foreach (var session in new[] { work.Active, work.Pending?.BrowserSession, work.Assisted?.BrowserSession }.OfType<string>())
            await browser.CloseAsync(session);
    }

    private async Task<PortalConnection> FindAsync(Guid orgId, string userId, Guid id, CancellationToken ct)
    {
        var reach = await ReachAsync(orgId, userId, ct);
        return await store.FindAsync(orgId, id, ct) is { } connection && reach.ReachesAll(connection.PropertyIds) ? connection : throw PortalErrors.NotFound();
    }

    private async Task<PortalConnection> OpenAsync(Guid orgId, string userId, Guid id, CancellationToken ct) =>
        await FindAsync(orgId, userId, id, ct) is { Status: not PortalConnectionStatus.Revoked } connection ? connection : throw PortalErrors.Stopped(PortalReasons.Revoked);

    private async Task<AgentReach> ReachAsync(Guid orgId, string userId, CancellationToken ct) => await reaches.ReachAsync(orgId, userId, ct) ?? throw AgentErrors.NoAccess();

    private PortalCard CardOf(string? key)
    {
        if (catalog.Find(key) is not { } card)
            throw PortalErrors.Invalid(PortalReasons.PortalUnknown, "PortalUnknown");
        return catalog.IsUsable(card) ? card : throw PortalErrors.Invalid(PortalReasons.NotVerified, "PortalNotVerified");
    }

    private static void CheckKind(PortalCard card, PortalAccessKind kind)
    {
        if (!card.Access.Contains(kind))
            throw PortalErrors.Invalid("portal_access_invalid", "PortalAccessInvalid");
        // The identity of a person is entrusted only with its own consent, never as one of the fields of a form.
        if (PortalConsent.IsPersonal(kind))
            throw PortalErrors.Invalid("portal_consent_required", "PortalConsentRequired");
    }

    private void Consent(PortalConnection connection, PortalAccessKind kind, string? version)
    {
        var needed = PortalConsent.VersionFor(kind);
        if (needed is not null && version != needed)
            throw PortalErrors.Invalid("portal_consent_required", "PortalConsentRequired");
        connection.ConsentTextVersion = needed;
        connection.ConsentAt = needed is null ? null : store.Now;
    }

    private static PortalSecrets Merge(PortalSecrets known, PortalAccessKind kind, PortalConnectionDraft draft)
    {
        if (kind == PortalAccessKind.Assisted)
            return known;

        var userName = Blank(draft.UserName) ? known.UserName : draft.UserName!.Trim();
        var password = string.IsNullOrEmpty(draft.Password) ? known.Password : draft.Password;
        var totp = Blank(draft.TotpKey) ? known.Totp : draft.TotpKey!.Trim();
        if (userName?.Length > MaxUserNameLength || password?.Length > MaxPasswordLength || (userName + password)!.Any(char.IsControl))
            throw PortalErrors.Invalid("portal_credentials_missing", "PortalCredentialsMissing");
        if (kind == PortalAccessKind.OtpApp)
        {
            if (password is not null && PortalTotp.Parse(totp) is null)
                throw PortalErrors.Invalid("portal_totp_invalid", "PortalTotpInvalid");
        }
        else
        {
            totp = null;
        }

        return known with { UserName = userName, Password = password, Totp = totp };
    }

    private static bool Blank(string? text) => string.IsNullOrWhiteSpace(text);

    private static string? LabelOf(string? label)
    {
        var text = label?.Trim();
        if (string.IsNullOrEmpty(text))
            return null;
        return text.Length <= PortalConnection.LabelMaxLength ? text : text[..PortalConnection.LabelMaxLength];
    }

    private static string[]? OperationsOf(PortalCard card, IReadOnlyList<string>? asked)
    {
        if (asked is null)
            return null;
        return asked.All(key => card.Operation(key) is not null) ? [.. asked.Distinct(StringComparer.Ordinal)] : throw PortalErrors.Invalid(PortalReasons.OperationUnknown, "PortalOperationUnknown");
    }

    private async Task<Guid[]?> HousesAsync(Guid orgId, string userId, IReadOnlyList<Guid>? asked, CancellationToken ct)
    {
        var reach = await ReachAsync(orgId, userId, ct);
        if (asked is null or { Count: 0 })
            return reach.PropertyIds is null ? null : throw PortalErrors.Invalid("portal_houses_invalid", "PortalHousesInvalid");

        var ids = asked.Distinct().ToArray();
        return reach.ReachesAll(ids) && await db.Properties.AsNoTracking().CountAsync(property => property.OrgId == orgId && ids.Contains(property.Id), ct) == ids.Length
            ? ids
            : throw PortalErrors.Invalid("portal_houses_invalid", "PortalHousesInvalid");
    }

    private async Task<string?> DelegateAsync(Guid orgId, string? userId, CancellationToken ct)
    {
        if (Blank(userId))
            return null;
        return await access.CanAsync(orgId, userId!, HostPermissions.AgentsWrite, null, ct) ? userId : throw PortalErrors.Invalid("portal_delegate_invalid", "PortalDelegateInvalid");
    }

    private async Task<PortalConnectionView> ViewAsync(PortalConnection connection, CancellationToken ct) => (await ViewsAsync(connection.OrgId, [connection], ct))[0];

    private async Task<IReadOnlyList<PortalConnectionView>> ViewsAsync(Guid orgId, IReadOnlyList<PortalConnection> connections, CancellationToken ct)
    {
        var secrets = connections.ToDictionary(row => row.Id, vault.Secrets);
        var works = connections.ToDictionary(row => row.Id, vault.Work);
        var names = await NamesAsync(connections.Select(row => row.HolderUserId).Concat(secrets.Values.Select(known => known.DelegateUserId)), ct);
        var ids = connections.SelectMany(row => row.PropertyIds ?? []).Concat(works.Values.SelectMany(work => (work.Report?.Found ?? []).Concat(work.Report?.Missing ?? []))).Distinct().ToList();
        var houses = await db.Properties.AsNoTracking().Where(property => property.OrgId == orgId && ids.Contains(property.Id)).ToDictionaryAsync(property => property.Id, property => property.Name, ct);
        var now = store.Now;
        return [.. connections.Select(row =>
        {
            var (secret, work) = (secrets[row.Id], works[row.Id]);
            return new PortalConnectionView(row, catalog.Find(row.PortalKey))
            {
                HasCredentials = secret.HasPassword,
                HasTotp = secret.Totp is not null,
                SpidProvider = secret.SpidProvider,
                DelegateUserId = secret.DelegateUserId,
                DelegateName = NameOf(names, secret.DelegateUserId),
                HolderName = NameOf(names, row.HolderUserId),
                CodeEmail = row.AccessKind is PortalAccessKind.OtpEmail or PortalAccessKind.SpidAutomatic ? channels.AddressOf(row.Id) : null,
                CodePhone = row.AccessKind is PortalAccessKind.OtpSms or PortalAccessKind.SpidAutomatic ? channels.PhoneOf(orgId) : null,
                CodeExpiresAt = work.Pending is { } pending && pending.ExpiresAt > now ? pending.ExpiresAt : null,
                AssistedExpiresAt = work.Assisted is { } assisted && assisted.ExpiresAt > now ? assisted.ExpiresAt : null,
                Report = work.Report,
                PropertyNames = houses,
            };
        })];
    }

    private async Task<Dictionary<string, string>> NamesAsync(IEnumerable<string?> ids, CancellationToken ct)
    {
        var wanted = ids.OfType<string>().Distinct(StringComparer.Ordinal).ToList();
        return await db.Users.AsNoTracking().Where(user => wanted.Contains(user.Id))
            .ToDictionaryAsync(user => user.Id, user => string.Create(CultureInfo.InvariantCulture, $"{user.FirstName} {user.LastName}").Trim(), ct);
    }

    private static string? NameOf(Dictionary<string, string> names, string? id) => id is not null && names.TryGetValue(id, out var name) && name.Length > 0 ? name : null;
}
