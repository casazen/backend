namespace Casazen.Core.Entities.Enums;

/// <summary>
/// Who moved a service request to a status. Used by the history of a request and, since SP-04, stored as the author of a
/// cancellation (<c>ServiceRequests.CancelledBy</c>): the values are stored, never reorder or renumber, only append.
/// </summary>
public enum ServiceRequestActorParty
{
    Host = 0,

    Supplier = 1,

    System = 2,

    /// <summary>
    /// A private customer of the supplier's public showcase (SP-10): the one who asked for the work, with no account, by checking
    /// its e-mail. It is the party of the first step of the history of a showcase request and, since SP-11, of its cancellation
    /// (<c>CancelledBy = Customer</c>): the customer cancels with the code of its booking and its e-mail address.
    /// </summary>
    Customer = 3,
}

/// <summary>
/// What a service request asks for (SP-10b). Stored as an integer in <c>ServiceRequests.Kind</c>: never reorder or renumber, only
/// append. It is <b>not</b> a status: both kinds share the lifecycle of <see cref="ServiceRequestStatus"/>, which is why the mobile
/// app, the inbox, the counters and the cancellations keep working without a new status value.
/// </summary>
public enum ServiceRequestKind
{
    Standard = 0,

    Custom = 1,
}

public enum ServiceRequestMessageAuthor
{
    Customer = 0,

    Supplier = 1,

    System = 2,
}

/// <summary>
/// How a service request is paid (SP-15a, decision D2 and D5). Decided <b>once, when the supplier takes the request</b>
/// (<c>take</c>, or the host's acceptance of the time the supplier proposed) and kept from then on, so the KYC rule "no
/// payment before the supplier's Stripe account is ready" cannot be bypassed by a change that comes later. Stored as an
/// integer and serialized by name: append only, never renumber. The requests that exist before SP-15a are
/// <see cref="Manual"/>.
/// </summary>
public enum ServiceRequestPaymentMode
{
    Manual = 0,

    /// <summary>
    /// Paid inside CasaZen: direct charge on the supplier's Stripe account with the platform commission
    /// (<see cref="ServiceRequestPayment"/>). The host cannot mark it paid by hand; the only way around is the supplier's
    /// traced exception (<c>payment/offline</c> with a reason).
    /// </summary>
    Online = 1,
}

public enum ServiceRequestRentalContext
{
    ShortRent = 0,

    LongRent = 1,

    Showcase = 2,
}

/// <summary>
/// Where a service request comes from (SP-10). Stored as an integer in <c>ServiceRequests.Source</c>: never reorder or
/// renumber, only append. It always agrees with <see cref="ServiceRequestRentalContext"/> (a database check keeps them
/// together): <see cref="Showcase"/> is the one of <see cref="ServiceRequestRentalContext.Showcase"/>, <see cref="Host"/> the one
/// of the short-rent and long-rent contexts. The supplier console shows it as <c>source</c> (<c>casazen</c> / <c>showcase</c>).
/// </summary>
public enum ServiceRequestSource
{
    Host = 0,

    Showcase = 1,
}

/// <summary>
/// Where a service request is in its life. The values are stored as integers in <c>ServiceRequests.Status</c> and the API
/// serializes the <b>names</b>: never reorder or renumber, only append (SP-04 appended <see cref="Annullato"/>). The
/// transitions are in <see cref="Casazen.Core.Suppliers.ServiceRequestStateMachine"/>.
/// </summary>
public enum ServiceRequestStatus
{
    Richiesto = 0,

    PresoInCarico = 1,

    InCorso = 2,

    Completato = 3,

    Pagato = 4,

    Rifiutato = 5,

    Annullato = 6,
}

public enum ServiceRequestUrgency
{
    Normal,
    High,
    Emergency,
}
