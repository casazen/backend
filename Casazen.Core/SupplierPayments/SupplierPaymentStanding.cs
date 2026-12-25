using Casazen.Core.Entities.Enums;

namespace Casazen.Core.SupplierPayments;

/// <summary>Where the money of a job stands for the host, before anybody is told to pay.</summary>
public enum SupplierPaymentStanding
{
    /// <summary>The host pays it, by card or outside CasaZen.</summary>
    ToPay,

    NotFinished,

    AmountToConfirm,

    Disputed,

    /// <summary>The card was charged when the supplier took the job: the money leaves by itself after the time to complain.</summary>
    StartsByItself,

    UnderWay,

    Paid,

    GivenBack,
}

public static class SupplierPaymentStandings
{
    /// <param name="payment">The payment inside CasaZen that is still good, if there is one.</param>
    public static SupplierPaymentStanding Of(ServiceRequestStatus request, bool amountToConfirm, ServicePaymentStatus? payment, bool hasOpenDispute)
    {
        if (request is not (ServiceRequestStatus.Completato or ServiceRequestStatus.Pagato))
            return SupplierPaymentStanding.NotFinished;
        if (hasOpenDispute || payment == ServicePaymentStatus.Disputed)
            return SupplierPaymentStanding.Disputed;
        if (payment is ServicePaymentStatus.Refunded or ServicePaymentStatus.PartiallyRefunded)
            return SupplierPaymentStanding.GivenBack;
        if (request == ServiceRequestStatus.Pagato || payment is ServicePaymentStatus.Paid or ServicePaymentStatus.Released)
            return SupplierPaymentStanding.Paid;
        if (amountToConfirm)
            return SupplierPaymentStanding.AmountToConfirm;

        return payment switch
        {
            ServicePaymentStatus.Authorized or ServicePaymentStatus.Held or ServicePaymentStatus.TransferFailed => SupplierPaymentStanding.StartsByItself,
            ServicePaymentStatus.Processing or ServicePaymentStatus.NeedsReview => SupplierPaymentStanding.UnderWay,
            _ => SupplierPaymentStanding.ToPay,
        };
    }
}
