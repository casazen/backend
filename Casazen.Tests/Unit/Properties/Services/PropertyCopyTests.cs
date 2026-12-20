using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Enums;
using Casazen.Core.Properties.Services;
using Xunit;

namespace Casazen.Tests.Unit.Properties.Services;

public class PropertyCopyTests
{
    [Fact]
    public void For_CopiesTheSheetSettings_AndNothingThatIdentifiesTheUnit()
    {
        var source = new Property
        {
            OrgId = Guid.NewGuid(),
            OwnerId = "auth0|original",
            Name = "Villa TEST",
            Address = "Via delle Prove 8",
            Unit = "1",
            City = "Bellagio",
            PostalCode = "22021",
            ComuneIstatCode = "013250",
            MaxGuests = 5,
            NightlyRate = 180m,
            CheckInFrom = new TimeOnly(15, 0),
            CheckInTo = new TimeOnly(20, 0),
            StandardOccupancy = 4,
            MinimumOccupancy = 2,
            LateArrivalUntil = new TimeOnly(22, 0),
            LateArrivalExtraId = Guid.NewGuid(),
            RegionalCode = "013250-CNI-00001",
            CinCode = "IT013250C2TEST0001",
            Slug = "villa-test",
            ShortCode = "VUL",
            DoorToken = "token",
            PhotoUrls = ["https://example.com/1.jpg"],
            CadastralSheet = "12",
            TaxpayerFiscalCode = "RSSMRA80A01H501U",
            GuestHouseGuideJson = "{}",
            ArchivedAt = DateTime.UtcNow,
            IsPaused = true,
            ComplianceStatus = PropertyComplianceStatus.Active,
            Amenities = [PropertyAmenity.WiFi],
        };

        var copy = PropertyCopy.For(source, "auth0|caller", "Villa TEST (copia)", " 2 ");

        Assert.NotEqual(source.Id, copy.Id);
        Assert.Equal("auth0|caller", copy.OwnerId);
        Assert.Equal(source.OrgId, copy.OrgId);
        Assert.Equal("Villa TEST (copia)", copy.Name);
        Assert.Equal("2", copy.Unit);
        Assert.Equal(source.Address, copy.Address);
        Assert.Equal(source.ComuneIstatCode, copy.ComuneIstatCode);
        Assert.Equal(5, copy.MaxGuests);
        Assert.Equal(4, copy.StandardOccupancy);
        Assert.Equal(new TimeOnly(22, 0), copy.LateArrivalUntil);
        Assert.Equal([PropertyAmenity.WiFi], copy.Amenities);
        Assert.NotSame(source.Amenities, copy.Amenities);
        Assert.Null(copy.CinCode);
        Assert.Null(copy.RegionalCode);
        Assert.Null(copy.LateArrivalExtraId);
        Assert.Null(copy.Slug);
        Assert.Null(copy.ShortCode);
        Assert.Null(copy.DoorToken);
        Assert.Empty(copy.PhotoUrls);
        Assert.Null(copy.CadastralSheet);
        Assert.Null(copy.TaxpayerFiscalCode);
        Assert.Null(copy.GuestHouseGuideJson);
        Assert.Null(copy.ArchivedAt);
        Assert.False(copy.IsPaused);
        Assert.Equal(PropertyComplianceStatus.Pending, copy.ComplianceStatus);
    }

    [Fact]
    public void NameOf_LongName_StaysWithinTheLimit()
    {
        var name = PropertyCopy.NameOf(new string('a', 100), "copia");

        Assert.Equal(PropertyCopy.NameMaxLength, name.Length);
        Assert.EndsWith(" (copia)", name);
        Assert.Equal("Casa (copia)", PropertyCopy.NameOf(" Casa ", "copia"));
    }
}
