using Casazen.Core.Authorization;
using Casazen.Core.Exceptions;

namespace Casazen.Core.Marketing;

public static class MarketingScope
{
    public const string OrgWideOnly = "marketing_org_wide_only";

    // A content for all the homes reaches every guest of the org at the send: a collaborator who reaches only some homes may not create or edit one.
    public static void RequireOrgWide(HostScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (!scope.IsOrgWide) throw new DomainForbiddenException(OrgWideOnly, OrgWideOnly);
    }
}
