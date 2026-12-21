using Casazen.Core.Entities.Enums;

namespace Casazen.Core.Services;

/// <summary>
/// The channel of each organization's electronic invoices to the SDI and the count of the files CasaZen sent for it (decision of the product owner, 2026-12-04): CasaZen
/// pays its intermediary for every file and sends only for the organizations that chose its channel, whose cost is in their monthly subscription; the others use their
/// own service. Behind <c>Features:SdiChannelChoice</c> (the web layer gates the endpoints); whether a document is really sent is
/// <see cref="IFiscalDocumentSdiService.ChannelIsOpenAsync"/>'s to say.
/// </summary>
public interface ISdiChannelService
{
    /// <summary>The channel of the organization; 404 <c>org_not_found</c> for one that does not exist.</summary>
    Task<SdiChannelSetting> GetAsync(Guid orgId, CancellationToken ct = default);

    /// <summary>
    /// Sets the channel of the organization. A change is recorded in its activity log (the fact, never a value); the same channel again changes nothing.
    /// The documents already sent keep their state; the documents still to send follow the new channel.
    /// </summary>
    Task<SdiChannelSetting> SetAsync(Guid orgId, SdiChannel channel, string? changedByUserId, CancellationToken ct = default);

    /// <summary>
    /// For the staff, across the organizations: the files sent to the intermediary in a calendar month (Europe/Rome) for each organization, accepted or refused, and the
    /// organizations that chose CasaZen's channel even with no file in the month. Ordered by the files sent, most first.
    /// </summary>
    Task<IReadOnlyList<SdiOrgUsage>> UsageAsync(int year, int month, CancellationToken ct = default);
}

/// <param name="Channel">The channel the organization chose; <see cref="SdiChannel.Own"/> until it chooses.</param>
/// <param name="ChangedAt">When it was last changed; <c>null</c> while it was never chosen.</param>
public sealed record SdiChannelSetting(SdiChannel Channel, DateTime? ChangedAt);

/// <param name="OrgId">The organization.</param>
/// <param name="OrgName">Its name, for the staff.</param>
/// <param name="Channel">The channel it has now.</param>
/// <param name="Attempts">The files sent to the intermediary in the month, each billed by it.</param>
/// <param name="Accepted">The files the intermediary accepted.</param>
public sealed record SdiOrgUsage(Guid OrgId, string OrgName, SdiChannel Channel, int Attempts, int Accepted)
{
    public int Refused => Attempts - Accepted;
}
