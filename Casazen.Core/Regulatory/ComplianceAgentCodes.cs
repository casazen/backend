namespace Casazen.Core.Regulatory;

/// <summary>What the tools and the controls of the evening check answer. Each has its words in both languages.</summary>
public static class ComplianceAgentCodes
{
    public const string Proven = "compliance.all_proven";

    /// <summary>Nothing is wrong, and something still has to come: it is never said to be in order.</summary>
    public const string OnlyWaiting = "compliance.only_waiting";

    public const string ToCheck = "compliance.to_check";

    public const string Assigned = "compliance.assigned";

    public const string Unassigned = "compliance.unassigned";

    public const string DownloadOff = "receipts.download_off";

    public const string CredentialsRefused = "receipts.credentials_refused";

    public const string PortalSilent = "receipts.portal_silent";

    public const string RegionToVerify = "istat.region_to_verify";
}
