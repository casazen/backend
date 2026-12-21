namespace Casazen.Core.Entities.Enums;

public enum ServiceDisputeOpener
{
    Customer = 0,

    Host = 1,

    System = 2,
}

public enum ServiceDisputeReason
{
    NotDone = 0,

    Incomplete = 1,

    PoorQuality = 2,

    NotAsDescribed = 3,

    Other = 4,
}

public enum ServiceDisputeStatus
{
    AwaitingSupplier = 0,

    AwaitingDecision = 1,

    ResolvedForSupplier = 2,

    ResolvedForCustomer = 3,

    Withdrawn = 4,
}
