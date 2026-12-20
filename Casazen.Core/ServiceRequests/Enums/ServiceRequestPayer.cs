namespace Casazen.Core.ServiceRequests.Enums;

// Who bears the cost of an intervention. Stored as an integer in ServiceRequests.Payer: never reorder or renumber, only append.
// Agency is the value of every request that existed before the field.
public enum ServiceRequestPayer
{
    Agency = 0,

    Owner = 1,

    Guest = 2,
}
