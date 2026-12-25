using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Infrastructure.Data;

namespace Casazen.Infrastructure.Agents.Services.Portals;

/// <summary>The consent a connection stands on now.</summary>
internal sealed record PortalConsentGiven(string UserId, PortalAccessKind AccessKind, string TextVersion, DateTime At)
{
    public static PortalConsentGiven? Of(PortalConnection? connection) => connection is { ConsentAt: { } at, ConsentTextVersion: { } version }
        ? new PortalConsentGiven(connection.HolderUserId ?? connection.CreatedByUserId, connection.AccessKind, version, at)
        : null;
}

/// <summary>Writes in the register what a change of a connection means for the consent it stood on. Saved together with that change: neither can be there without the other.</summary>
internal static class PortalConsentRegister
{
    public static void Write(AppDbContext db, PortalConnection connection, PortalConsentGiven? before, PortalConsentGiven? after, string? byUserId, DateTime now)
    {
        if (before == after)
            return;

        // The same person who says yes again to the same use goes on from there: nothing ended.
        if (before is not null && (after is null || after.UserId != before.UserId || after.AccessKind != before.AccessKind))
            db.PortalConsentRecords.Add(Record(connection, before, PortalConsentAct.Withdrawn, now, byUserId == before.UserId ? null : byUserId));
        if (after is not null)
            db.PortalConsentRecords.Add(Record(connection, after, PortalConsentAct.Given, after.At, null));
    }

    private static PortalConsentRecord Record(PortalConnection connection, PortalConsentGiven consent, PortalConsentAct act, DateTime at, string? endedBy) => new()
    {
        OrgId = connection.OrgId,
        ConnectionId = connection.Id,
        PortalKey = connection.PortalKey,
        AccessKind = consent.AccessKind,
        UserId = consent.UserId,
        Act = act,
        TextVersion = consent.TextVersion,
        EndedByUserId = endedBy,
        At = at,
    };
}
