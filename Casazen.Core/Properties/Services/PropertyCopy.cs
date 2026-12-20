using Casazen.Core.Entities;

namespace Casazen.Core.Properties.Services;

public static class PropertyCopy
{
    public const int NameMaxLength = 100;

    // A copy takes the settings of the sheet and nothing that identifies the unit or links it to the outside world: no CIN, regional
    // code, cadastral data, taxpayer, slug, short code, door token, photos, channel or iCal links, bookings, owners, access fields,
    // house guide or site profile. It starts pending, like a new property, and goes through the activation again.
    public static Property For(Property source, string ownerId, string name, string? unit)
    {
        ArgumentNullException.ThrowIfNull(source);

        return new Property
        {
            OwnerId = ownerId,
            OrgId = source.OrgId,
            Name = name,
            Description = source.Description,
            Address = source.Address,
            Unit = PropertyAddress.NormalizeUnit(unit),
            City = source.City,
            PostalCode = source.PostalCode,
            ComuneIstatCode = source.ComuneIstatCode,
            RegionCode = source.RegionCode,
            SwissMunicipalityCode = source.SwissMunicipalityCode,
            Country = source.Country,
            Currency = source.Currency,
            Timezone = source.Timezone,
            Latitude = source.Latitude,
            Longitude = source.Longitude,
            Bedrooms = source.Bedrooms,
            Bathrooms = source.Bathrooms,
            MaxGuests = source.MaxGuests,
            NightlyRate = source.NightlyRate,
            MinNights = source.MinNights,
            WeekendSurchargePercent = source.WeekendSurchargePercent,
            RentalMode = source.RentalMode,
            CleaningFee = source.CleaningFee,
            DamageDeposit = source.DamageDeposit,
            Amenities = [.. source.Amenities],
            HouseRules = source.HouseRules,
            AccommodationType = source.AccommodationType,
            Beds = source.Beds,
            AreaSqm = source.AreaSqm,
            ListingTitle = source.ListingTitle,
            PublishedOnSite = source.PublishedOnSite,
            CheckInFrom = source.CheckInFrom,
            CheckInTo = source.CheckInTo,
            CheckOutBy = source.CheckOutBy,
            SmokingPolicy = source.SmokingPolicy,
            PetsPolicy = source.PetsPolicy,
            PartiesPolicy = source.PartiesPolicy,
            ChildrenPolicy = source.ChildrenPolicy,
            QuietHoursFrom = source.QuietHoursFrom,
            QuietHoursTo = source.QuietHoursTo,
            ExtraGuestFeePerNight = source.ExtraGuestFeePerNight,
            ChildRateBandsJson = source.ChildRateBandsJson,
            PetFee = source.PetFee,
            PetFeeUnit = source.PetFeeUnit,
            CancellationPolicyId = source.CancellationPolicyId,
            CancellationFullRefundHours = source.CancellationFullRefundHours,
            CancellationPartialRefundHours = source.CancellationPartialRefundHours,
            CancellationPartialRefundPercent = source.CancellationPartialRefundPercent,
            CancellationRefundType = source.CancellationRefundType,
            PropertyGroupId = source.PropertyGroupId,
            StandardOccupancy = source.StandardOccupancy,
            MinimumOccupancy = source.MinimumOccupancy,
            LateArrivalUntil = source.LateArrivalUntil,
            IsTestData = source.IsTestData,
        };
    }

    public static string NameOf(string sourceName, string suffix)
    {
        var tail = $" ({suffix})";
        var head = sourceName.Trim();
        if (head.Length + tail.Length > NameMaxLength)
            head = head[..Math.Max(0, NameMaxLength - tail.Length)].TrimEnd();

        return head + tail;
    }
}
