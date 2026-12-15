using Casazen.Core.Services;

namespace Casazen.Web.DTOs.Admin;

/// <summary>The files sent to the SDI intermediary in a month, for each organization (<c>GET api/admin/sdi-usage</c>).</summary>
/// <param name="Year">The year of the month.</param>
/// <param name="Month">The month, 1 to 12 (Europe/Rome).</param>
/// <param name="Attempts">Every file sent in the month, each billed by the intermediary.</param>
/// <param name="Accepted">The files it accepted.</param>
/// <param name="Organizations">Each organization that sent a file or chose CasaZen's channel.</param>
public sealed record SdiUsageDto(int Year, int Month, int Attempts, int Accepted, IReadOnlyList<SdiOrgUsageDto> Organizations)
{
    public static SdiUsageDto From(int year, int month, IReadOnlyList<SdiOrgUsage> rows) =>
        new(year, month, rows.Sum(r => r.Attempts), rows.Sum(r => r.Accepted), rows.Select(SdiOrgUsageDto.From).ToList());
}

/// <param name="OrgId">The organization.</param>
/// <param name="OrgName">Its name.</param>
/// <param name="Channel"><c>CasaZen</c> or <c>Own</c>, as it is now.</param>
/// <param name="Attempts">The files sent in the month.</param>
/// <param name="Accepted">The files accepted.</param>
/// <param name="Refused">The files refused, billed all the same.</param>
/// <param name="Quota">Shared VAT balance, including incoming documents and top-ups.</param>
public sealed record SdiOrgUsageDto(Guid OrgId, string OrgName, string Channel, int Attempts, int Accepted, int Refused, Casazen.Infrastructure.Services.SdiQuota? Quota = null)
{
    public static SdiOrgUsageDto From(SdiOrgUsage row) => new(row.OrgId, row.OrgName, row.Channel.ToString(), row.Attempts, row.Accepted, row.Refused);
}
