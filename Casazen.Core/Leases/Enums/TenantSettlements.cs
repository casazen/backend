namespace Casazen.Core.Entities.Enums;

public enum TenantSettlementDirection
{
    Debit = 0,
    Credit = 1,
    Balanced = 2,
}

public enum TenantSettlementDisposition
{
    NextInstallment = 0,

    SeparateInstallment = 1,

    Refund = 2,

    CarryForward = 3,
}

public enum TenantSettlementStatus
{
    Draft = 0,
    Confirmed = 1,
    Posted = 2,
    Settled = 3,
    Superseded = 4,
}
