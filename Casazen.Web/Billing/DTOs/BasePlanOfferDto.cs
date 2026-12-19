namespace Casazen.Web.Billing.DTOs;

public sealed record BasePlanOfferDto(
    string Audience,
    bool Legacy,
    decimal? FirstPropertyPriceMonthly,
    decimal? ExtraPropertyPriceMonthly,
    decimal? ActiveApartmentPriceMonthly,
    string Currency,
    bool PricesIncludeVat);
