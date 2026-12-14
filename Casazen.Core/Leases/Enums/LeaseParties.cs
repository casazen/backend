namespace Casazen.Core.Entities.Enums;

public enum LeaseNoticeParty
{
    Landlord = 0,
    Tenant = 1,
}

public enum LeaseSignatureMethod
{
    Offline,

    Provider,
}

public enum LeaseSignerStatus
{
    Pending,
    Signed,
}

public enum PartyRole { Landlord, Tenant }
