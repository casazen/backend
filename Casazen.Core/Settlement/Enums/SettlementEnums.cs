namespace Casazen.Core.Entities.Enums;

public enum SettlementChannel
{
    Pms = 1,
    Airbnb = 2,
    BookingCom = 3,
    BookingEngine = 4,
    Expedia = 5,
    HomeToGo = 6,
    MarriottHv = 7,
    Offline = 8,
    PriceLabs = 9,
    Vrbo = 10,
    Other = 11,
}

public enum SettlementDateReference
{
    Arrival = 1,
    Departure = 2,
    Booking = 3,
}

public enum ManagerPercentBase
{
    StayOnly = 1,
    StayAndFinalCleaning = 2,
}

public enum SettlementParty
{
    PropertyManager = 1,
    Owner = 2,
}

public enum SettlementDocumentTarget
{
    PropertyManager = 1,
    Owner = 2,
    None = 3,
}

public enum SettlementTaxTreatment
{
    Include = 1,
    Exclude = 2,
}

public enum RevenueItemFrequency
{
    PerStay = 1,
    PerNight = 2,
}

public enum RevenueItemGuestBasis
{
    PerUnit = 1,
    PerGuest = 2,
}

public enum PercentChargeBasis
{
    PreviousTaxable = 0,
    Independent = 1,
    PreviousTotal = 2,
}

[Flags]
public enum AgencyGuestServices
{
    None = 0,
    Cleaning = 1,
    Extras = 2,
    TouristTax = 4,
}

public enum InvoiceSeriesPlacement
{
    Prefix = 0,
    Suffix = 1,
    Hidden = 2,
}
