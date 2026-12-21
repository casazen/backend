namespace Casazen.Core.ServiceRequests.Enums;

// Who bears the cost of an intervention. Stored as an integer in ServiceRequests.Payer: never reorder or renumber, only append.
// Agency is the value of every request that existed before the field. In short rents an intervention is never charged to the guest:
// the cost is the owner's or the agency's, as the mandate says. 2 was Guest, converted to Agency: never reuse it.
public enum ServiceRequestPayer
{
    Agency = 0,

    Owner = 1,
}
