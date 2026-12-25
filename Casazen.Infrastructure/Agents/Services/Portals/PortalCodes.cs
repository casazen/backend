using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Portals;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Agents.Services.Portals;

/// <summary>The codes that reach the page that waits for them: typed by the person, or arrived in a message at an address or a number of CasaZen.</summary>
public sealed class PortalCodes(
    PortalStore store, IPortalCatalog catalog, PortalSignIn signIn, PortalVault vault, PortalFollowUp followUp, ILogger<PortalCodes> logger)
{
    // A message that left before the code was asked for belongs to somebody else's access.
    private static readonly TimeSpan ClockTolerance = TimeSpan.FromSeconds(30);

    // The message can be faster than the page: the access that asked for the code may still be typing the password.
    private static readonly TimeSpan ArrivedPatience = TimeSpan.FromMinutes(1);

    /// <summary>Types a code on the page that waits. The answer is what the site said.</summary>
    internal async Task<string> TypeAsync(Guid orgId, Guid id, string code, string? userId, CancellationToken ct, TimeSpan? patience = null)
    {
        string reason;
        await using (var turn = await store.TakeTurnAsync(orgId, id, ct, patience))
        {
            if (turn is null)
                return PortalReasons.Busy;
            if (await store.FindAsync(orgId, id, ct) is not { } connection || catalog.Find(connection.PortalKey) is not { } card)
                return PortalReasons.NotConnected;
            if (connection.Status is PortalConnectionStatus.Revoked or PortalConnectionStatus.Blocked)
                return connection.LastErrorCode ?? PortalReasons.Revoked;

            reason = await signIn.EnterCodeAsync(connection, card, code, userId, ct);
        }

        if (reason == PortalReasons.SignedIn)
            await followUp.EnteredAsync(orgId, id, ct);
        else if (await store.FindAsync(orgId, id, ct) is { Status: PortalConnectionStatus.Blocked })
            await followUp.ClosedAsync(orgId, id, ct);
        return reason;
    }

    /// <summary>Types the code that arrived in a message, if one did.</summary>
    internal async Task TypeArrivedAsync(Guid orgId, Guid id, CancellationToken ct)
    {
        if (await store.FindAsync(orgId, id, ct) is not { } connection || vault.Work(connection).Pending?.Code is not { } code)
            return;

        var reason = await TypeAsync(orgId, id, code, null, ct, ArrivedPatience);
        logger.LogInformation("A code arrived for portal connection {ConnectionId} of org {OrgId}: {Reason}", id, orgId, reason);
    }

    /// <summary>A message for one connection, from who the card says and after the code was asked for. True when it holds a code to type.</summary>
    internal async Task<bool> ReceiveAsync(PortalConnection connection, PortalAccessKind channel, string? sender, DateTime sentAt, string text, CancellationToken ct)
    {
        if (PageFor(connection, channel) is not { } page || !PortalCodeChannels.IsFrom(sender, page.Senders) || PortalCodeText.Find(text, page.Digits) is not { } code)
            return false;

        var kept = false;
        await store.ChangeAsync(
            connection.OrgId, connection.Id,
            row =>
            {
                var work = vault.Work(row);
                kept = work.Pending is { } pending && pending.ExpiresAt > store.Now && sentAt >= pending.AskedAt - ClockTolerance;
                if (kept)
                    vault.Put(row, work with { Pending = work.Pending! with { Code = code } });
            },
            ct);
        return kept;
    }

    /// <summary>The connections of an organization whose page waits for a code of this sender.</summary>
    internal async Task<IReadOnlyList<PortalConnection>> WaitingAsync(Guid orgId, PortalAccessKind channel, string? sender, CancellationToken ct) =>
        [.. (await store.ListAsync(orgId, ct)).Where(row =>
            PageFor(row, channel) is { } page && PortalCodeChannels.IsFrom(sender, page.Senders) && vault.Work(row).Pending is { } pending && pending.ExpiresAt > store.Now)];

    private PortalCodePage? PageFor(PortalConnection connection, PortalAccessKind channel)
    {
        if (connection.Status is PortalConnectionStatus.Revoked or PortalConnectionStatus.Blocked)
            return null;
        if (connection.AccessKind == channel)
            return catalog.Find(connection.PortalKey)?.Login.Code;
        return connection.AccessKind == PortalAccessKind.SpidAutomatic
            ? catalog.SpidProviders.FirstOrDefault(provider => provider.Key == vault.Secrets(connection).SpidProvider)?.Automatic?.Code
            : null;
    }
}
