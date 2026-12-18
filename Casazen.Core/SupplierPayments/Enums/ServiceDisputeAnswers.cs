namespace Casazen.Core.SupplierPayments.Enums;

public enum ServiceDisputeAsk
{
    Redo = 0,

    PartialRefund = 1,

    FullRefund = 2,
}

public enum ServiceDisputeSupplierOffer
{
    None = 0,

    Redo = 1,
}

public enum ServiceDisputeRedoAnswer
{
    None = 0,

    Accepted = 1,

    Declined = 2,
}

public enum ServiceDisputeParty
{
    Payer = 0,

    Supplier = 1,
}

public enum ServiceDisputeAiHold
{
    None = 0,

    AutoOff = 1,

    BelowThreshold = 2,

    RefundAboveMax = 3,

    ReasonOther = 4,

    NoSupplierReply = 5,

    NoShow = 6,

    NoTimeToReview = 7,

    Unavailable = 8,

    Invalid = 9,

    Changed = 10,
}
