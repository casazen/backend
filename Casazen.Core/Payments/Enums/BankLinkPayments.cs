namespace Casazen.Core.Entities.Enums;

public enum BankLinkPayer
{
    Landlord = 0,

    Tenant = 1,
}

public enum BankLinkPaymentStatus
{
    Processing = 0,
    Succeeded = 1,
    Failed = 2,
    Canceled = 3,
}
