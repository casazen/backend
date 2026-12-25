namespace Casazen.Core.Agents.Enums;

public enum PortalAccessKind
{
    Password,
    OtpApp,
    OtpEmail,
    OtpSms,
    Assisted,
    SpidAutomatic,
}

public enum PortalConnectionStatus
{
    Draft,
    Testing,
    Connected,
    Blocked,
    Revoked,
}

public enum PortalAccessLogKind
{
    Login,
    Code,
    Read,
    Download,
    Submit,
    Consent,
    Revoke,
}

public enum PortalConsentAct
{
    Given,
    Withdrawn,
}

public enum PortalAccessOutcome
{
    Ok,
    Rejected,
    Failed,
    NeedsPerson,
}
