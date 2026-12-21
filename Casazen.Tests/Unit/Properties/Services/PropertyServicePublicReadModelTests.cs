using Casazen.Core.DTOs;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Enums;
using Casazen.Core.Options;
using Casazen.Core.Regulatory;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Repositories;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Services;

public class PropertyServicePublicReadModelTests
{
    private static PropertyService CreateService(AppDbContext context) =>
        new(
            new PropertyRepository(context),
            Mock.Of<IPropertyComplianceStatusService>(),
            new CinDeadlineCalendar(Options.Create(new CinOptions()), TimeProvider.System),
            new Mock<ILogger<PropertyService>>().Object);

    private static AppDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new AppDbContext(options);
    }

    [Fact]
    public async Task SearchAsync_ProjectsWhitelistFields_WithoutOwnerId()
    {
        await using var context = CreateContext();
        var org = await SeedOrgAsync(context);
        context.Properties.Add(new Property
        {
            OwnerId = "auth0|owner-secret",
            OrgId = org.Id,
            Name = "Whitelist Test",
            Description = "Desc",
            Address = "Secret Address",
            City = "Milan",
            PostalCode = "20100",
            Bedrooms = 2,
            Bathrooms = 1,
            MaxGuests = 4,
            NightlyRate = 90m,
            CleaningFee = 30m,
            CinCode = "IT058091C27G5FFZDZ",
            IsActive = true,
            ComplianceStatus = PropertyComplianceStatus.Active,
        });
        await context.SaveChangesAsync();

        var result = (await CreateService(context).SearchAsync(new PublicPropertySearchCriteria { City = "Milan" })).ToList();

        Assert.Single(result);
        var dto = result[0];
        Assert.Equal("Whitelist Test", dto.Name);
        Assert.Equal(CinStatus.Valid, dto.CinStatus);
        Assert.Equal("Milan", dto.City);
        Assert.DoesNotContain(dto.GetType().GetProperties().Select(p => p.Name), n => n.Equals("OwnerId", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task SearchAsync_ExcludesInactiveProperties()
    {
        await using var context = CreateContext();
        var org = await SeedOrgAsync(context);
        context.Properties.AddRange(
            new Property { OwnerId = "auth0|a", OrgId = org.Id, Name = "Active", Address = "A", City = "Rome", IsActive = true, ComplianceStatus = PropertyComplianceStatus.Active, NightlyRate = 50m, Bedrooms = 1, Bathrooms = 1, MaxGuests = 2 },
            new Property { OwnerId = "auth0|b", OrgId = org.Id, Name = "Inactive", Address = "B", City = "Rome", IsActive = false, NightlyRate = 50m, Bedrooms = 1, Bathrooms = 1, MaxGuests = 2 });
        await context.SaveChangesAsync();

        var result = await CreateService(context).SearchAsync(PublicPropertySearchCriteria.None);

        Assert.Single(result);
        Assert.Equal("Active", result.First().Name);
    }

    [Fact]
    public async Task SearchAsync_CapsAt50Results()
    {
        await using var context = CreateContext();
        var org = await SeedOrgAsync(context);
        for (var i = 0; i < 60; i++)
        {
            context.Properties.Add(new Property
            {
                OwnerId = $"auth0|{i}",
                OrgId = org.Id,
                Name = $"Property {i}",
                Address = $"Addr {i}",
                City = "CapCity",
                IsActive = true,
                ComplianceStatus = PropertyComplianceStatus.Active,
                NightlyRate = i,
                Bedrooms = 1,
                Bathrooms = 1,
                MaxGuests = 2,
            });
        }
        await context.SaveChangesAsync();

        var result = await CreateService(context).SearchAsync(new PublicPropertySearchCriteria { City = "CapCity" });

        Assert.Equal(50, result.Count());
    }

    [Fact]
    public async Task GetPublicPropertyAsync_ReturnsDetailFields_ForActiveProperty()
    {
        await using var context = CreateContext();
        var org = await SeedOrgAsync(context);
        var policy = new CancellationPolicy { Name = "Std", Description = "48h full refund" };
        context.CancellationPolicies.Add(policy);
        var property = new Property
        {
            OwnerId = "auth0|owner",
            OrgId = org.Id,
            Name = "Detail Villa",
            Address = "Via Detail 1",
            City = "Florence",
            HouseRules = "Quiet hours after 22:00",
            CancellationPolicyId = policy.Id,
            IsActive = true,
            ComplianceStatus = PropertyComplianceStatus.Active,
            NightlyRate = 100m,
            Bedrooms = 2,
            Bathrooms = 1,
            MaxGuests = 4,
        };
        context.Properties.Add(property);
        await context.SaveChangesAsync();

        var dto = await CreateService(context).GetPublicPropertyAsync(property.Id);

        Assert.NotNull(dto);
        Assert.Equal("Quiet hours after 22:00", dto!.HouseRules);
        Assert.Equal("48h full refund", dto.CancellationPolicySummary);
        Assert.Equal("EUR", dto.Currency);
        Assert.Null(dto.MinNights);
    }

    [Fact]
    public async Task GetPublicPropertyAsync_ReturnsNull_ForInactiveProperty()
    {
        await using var context = CreateContext();
        var org = await SeedOrgAsync(context);
        var property = new Property
        {
            OwnerId = "auth0|owner",
            OrgId = org.Id,
            Name = "Draft",
            Address = "Draft addr",
            City = "Rome",
            IsActive = false,
            NightlyRate = 80m,
            Bedrooms = 1,
            Bathrooms = 1,
            MaxGuests = 2,
        };
        context.Properties.Add(property);
        await context.SaveChangesAsync();

        var dto = await CreateService(context).GetPublicPropertyAsync(property.Id);

        Assert.Null(dto);
    }

    [Theory]
    [InlineData(null, CinStatus.Missing)]
    [InlineData("IT058091C27G5FFZDZ", CinStatus.Valid)]
    [InlineData("IT123450123456789", CinStatus.Invalid)]
    [InlineData("BAD", CinStatus.Invalid)]
    public async Task SearchAsync_DerivesCinStatus_FromCinCode(string? cinCode, CinStatus expected)
    {
        await using var context = CreateContext();
        var org = await SeedOrgAsync(context);
        context.Properties.Add(new Property
        {
            OwnerId = "auth0|owner",
            OrgId = org.Id,
            Name = "CIN Test",
            Address = "Addr",
            City = "Turin",
            CinCode = cinCode,
            IsActive = true,
            ComplianceStatus = PropertyComplianceStatus.Active,
            NightlyRate = 70m,
            Bedrooms = 1,
            Bathrooms = 1,
            MaxGuests = 2,
        });
        await context.SaveChangesAsync();

        var dto = (await CreateService(context).SearchAsync(new PublicPropertySearchCriteria { City = "Turin" })).Single();

        Assert.Equal(expected, dto.CinStatus);
    }

    [Fact]
    public async Task SearchAndDetail_ASwissProperty_ShowNoCin_AndKeepTheStoredOne()
    {
        await using var context = CreateContext();
        var org = await SeedOrgAsync(context);
        var property = new Property
        {
            OwnerId = "auth0|owner",
            OrgId = org.Id,
            Name = "Casa Lugano",
            Address = "Via Nassa 1",
            City = "Lugano",
            Country = "CH",
            CinCode = "IT058091C27G5FFZDZ",
            IsActive = true,
            ComplianceStatus = PropertyComplianceStatus.Active,
            NightlyRate = 70m,
            Bedrooms = 1,
            Bathrooms = 1,
            MaxGuests = 2,
        };
        context.Properties.Add(property);
        await context.SaveChangesAsync();
        var service = CreateService(context);

        var found = (await service.SearchAsync(new PublicPropertySearchCriteria { City = "Lugano" })).Single();
        var detail = await service.GetPublicPropertyAsync(property.Id);

        Assert.Null(found.CinCode);
        Assert.Equal(CinStatus.Missing, found.CinStatus);
        Assert.NotNull(detail);
        Assert.Null(detail.CinCode);
        Assert.Equal(CinStatus.Missing, detail.CinStatus);
        Assert.Equal("IT058091C27G5FFZDZ", (await context.Properties.AsNoTracking().SingleAsync(p => p.Id == property.Id)).CinCode);
    }

    [Fact]
    public async Task SearchByOrgAsync_ReturnsOnlyPropertiesForGivenOrg()
    {
        await using var context = CreateContext();
        var orgA = await SeedOrgAsync(context);
        var orgB = await SeedOrgAsync(context);

        context.Properties.AddRange(
            new Property { OwnerId = "auth0|a", OrgId = orgA.Id, Name = "Org A Villa", Address = "A", City = "Milan", IsActive = true, ComplianceStatus = PropertyComplianceStatus.Active, NightlyRate = 100m, Bedrooms = 2, Bathrooms = 1, MaxGuests = 4 },
            new Property { OwnerId = "auth0|b", OrgId = orgB.Id, Name = "Org B Villa", Address = "B", City = "Rome", IsActive = true, ComplianceStatus = PropertyComplianceStatus.Active, NightlyRate = 80m, Bedrooms = 1, Bathrooms = 1, MaxGuests = 2 });
        await context.SaveChangesAsync();

        var result = (await CreateService(context).SearchByOrgAsync(orgA.Id)).ToList();

        Assert.Single(result);
        Assert.Equal("Org A Villa", result[0].Name);
    }

    [Fact]
    public async Task SearchByOrgAsync_ExcludesNonActiveComplianceProperties()
    {
        await using var context = CreateContext();
        var org = await SeedOrgAsync(context);

        context.Properties.AddRange(
            new Property
            {
                OwnerId = "auth0|a1",
                OrgId = org.Id,
                Name = "Published",
                Address = "A",
                City = "Venice",
                IsActive = true,
                ComplianceStatus = PropertyComplianceStatus.Active,
                NightlyRate = 90m,
                Bedrooms = 1,
                Bathrooms = 1,
                MaxGuests = 2,
            },
            new Property
            {
                OwnerId = "auth0|a2",
                OrgId = org.Id,
                Name = "Pending",
                Address = "B",
                City = "Venice",
                IsActive = true,
                ComplianceStatus = PropertyComplianceStatus.Pending,
                NightlyRate = 90m,
                Bedrooms = 1,
                Bathrooms = 1,
                MaxGuests = 2,
            });
        await context.SaveChangesAsync();

        var result = (await CreateService(context).SearchByOrgAsync(org.Id)).ToList();

        Assert.Single(result);
        Assert.Equal("Published", result[0].Name);
    }

    [Fact]
    public async Task SearchByOrgAsync_ExcludesInactiveProperties()
    {
        await using var context = CreateContext();
        var org = await SeedOrgAsync(context);

        context.Properties.AddRange(
            new Property { OwnerId = "auth0|a1", OrgId = org.Id, Name = "Active", Address = "A", City = "Venice", IsActive = true, ComplianceStatus = PropertyComplianceStatus.Active, NightlyRate = 90m, Bedrooms = 1, Bathrooms = 1, MaxGuests = 2 },
            new Property { OwnerId = "auth0|a2", OrgId = org.Id, Name = "Draft", Address = "B", City = "Venice", IsActive = false, NightlyRate = 90m, Bedrooms = 1, Bathrooms = 1, MaxGuests = 2 });
        await context.SaveChangesAsync();

        var result = (await CreateService(context).SearchByOrgAsync(org.Id)).ToList();

        Assert.Single(result);
        Assert.Equal("Active", result[0].Name);
    }

    [Fact]
    public async Task SearchByOrgAsync_CapsAt50Results()
    {
        await using var context = CreateContext();
        var org = await SeedOrgAsync(context);

        for (var i = 0; i < 60; i++)
        {
            context.Properties.Add(new Property
            {
                OwnerId = $"auth0|{i}",
                OrgId = org.Id,
                Name = $"Prop {i}",
                Address = $"Addr {i}",
                City = "CapOrg",
                IsActive = true,
                ComplianceStatus = PropertyComplianceStatus.Active,
                NightlyRate = i,
                Bedrooms = 1,
                Bathrooms = 1,
                MaxGuests = 2,
            });
        }
        await context.SaveChangesAsync();

        var result = await CreateService(context).SearchByOrgAsync(org.Id);

        Assert.Equal(50, result.Count());
    }

    [Fact]
    public async Task SearchByOrgAsync_ReturnsEmpty_ForOrgWithNoListings()
    {
        await using var context = CreateContext();
        var org = await SeedOrgAsync(context);

        var result = await CreateService(context).SearchByOrgAsync(org.Id);

        Assert.Empty(result);
    }

    [Fact]
    public async Task GetPublicPropertyForOrgAsync_ReturnsDetail_WhenPropertyBelongsToOrg()
    {
        await using var context = CreateContext();
        var org = await SeedOrgAsync(context);
        var policy = new CancellationPolicy { Name = "Flex", Description = "Full refund 24h" };
        context.CancellationPolicies.Add(policy);
        var property = new Property
        {
            OwnerId = "auth0|owner",
            OrgId = org.Id,
            Name = "Org Property",
            Address = "Via Org 1",
            City = "Naples",
            HouseRules = "No smoking",
            CancellationPolicyId = policy.Id,
            IsActive = true,
            ComplianceStatus = PropertyComplianceStatus.Active,
            Slug = "org-property",
            NightlyRate = 110m,
            Bedrooms = 2,
            Bathrooms = 1,
            MaxGuests = 4,
        };
        context.Properties.Add(property);
        await context.SaveChangesAsync();

        var dto = await CreateService(context).GetPublicPropertyForOrgAsync(property.Id.ToString(), org.Id);

        Assert.NotNull(dto);
        Assert.Equal("org-property", dto!.Slug);
        Assert.Equal("No smoking", dto.HouseRules);
        Assert.Equal("Full refund 24h", dto.CancellationPolicySummary);
    }

    [Fact]
    public async Task GetPublicPropertyForOrgAsync_ReturnsNull_WhenPropertyBelongsToOtherOrg()
    {
        await using var context = CreateContext();
        var orgA = await SeedOrgAsync(context);
        var orgB = await SeedOrgAsync(context);
        var property = new Property
        {
            OwnerId = "auth0|owner-b",
            OrgId = orgB.Id,
            Name = "Org B Property",
            Address = "Via B 1",
            City = "Turin",
            IsActive = true,
            ComplianceStatus = PropertyComplianceStatus.Active,
            NightlyRate = 75m,
            Bedrooms = 1,
            Bathrooms = 1,
            MaxGuests = 2,
        };
        context.Properties.Add(property);
        await context.SaveChangesAsync();

        var dto = await CreateService(context).GetPublicPropertyForOrgAsync(property.Id.ToString(), orgA.Id);

        Assert.Null(dto);
    }

    [Fact]
    public async Task GetPublicPropertyForOrgAsync_ReturnsNull_WhenPropertyIsInactive()
    {
        await using var context = CreateContext();
        var org = await SeedOrgAsync(context);
        var property = new Property
        {
            OwnerId = "auth0|owner",
            OrgId = org.Id,
            Name = "Inactive Prop",
            Address = "Via X",
            City = "Bari",
            IsActive = false,
            NightlyRate = 60m,
            Bedrooms = 1,
            Bathrooms = 1,
            MaxGuests = 2,
        };
        context.Properties.Add(property);
        await context.SaveChangesAsync();

        var dto = await CreateService(context).GetPublicPropertyForOrgAsync(property.Id.ToString(), org.Id);

        Assert.Null(dto);
    }

    [Fact]
    public async Task GetPublicPropertyForOrgAsync_ResolvesBySlug()
    {
        await using var context = CreateContext();
        var org = await SeedOrgAsync(context);
        var property = new Property
        {
            OwnerId = "auth0|owner",
            OrgId = org.Id,
            Name = "Slug Villa",
            Slug = "slug-villa",
            Address = "Via S 1",
            City = "Rome",
            IsActive = true,
            ComplianceStatus = PropertyComplianceStatus.Active,
            NightlyRate = 90m,
            Bedrooms = 1,
            Bathrooms = 1,
            MaxGuests = 2,
        };
        context.Properties.Add(property);
        await context.SaveChangesAsync();

        var dto = await CreateService(context).GetPublicPropertyForOrgAsync("slug-villa", org.Id);

        Assert.NotNull(dto);
        Assert.Equal(property.Id, dto!.Id);
    }

    private static Property PublishedProperty(Guid orgId, string name = "Casa Segreta") => new()
    {
        OwnerId = "auth0|owner-secret",
        OrgId = orgId,
        Name = name,
        Slug = name.ToLowerInvariant().Replace(' ', '-'),
        Address = "Via Segretissima 17/B",
        Unit = "Scala C int. 9",
        City = "Milano",
        PostalCode = "20121",
        Latitude = 45.464211m,
        Longitude = 9.191383m,
        IsActive = true,
        ComplianceStatus = PropertyComplianceStatus.Active,
        NightlyRate = 120m,
        Bedrooms = 2,
        Bathrooms = 1,
        MaxGuests = 4,
    };

    [Fact]
    public async Task SearchAsync_ExactCoordinates_LeaveRoundedToAboutOneKilometre()
    {
        await using var context = CreateContext();
        var org = await SeedOrgAsync(context);
        context.Properties.Add(PublishedProperty(org.Id));
        await context.SaveChangesAsync();

        var dto = (await CreateService(context).SearchAsync(new PublicPropertySearchCriteria { City = "Milano" })).Single();

        Assert.Equal(45.46m, dto.Latitude);
        Assert.Equal(9.19m, dto.Longitude);
    }

    [Fact]
    public async Task SearchByOrgAsync_ExactCoordinates_LeaveRoundedToAboutOneKilometre()
    {
        await using var context = CreateContext();
        var org = await SeedOrgAsync(context);
        context.Properties.Add(PublishedProperty(org.Id));
        await context.SaveChangesAsync();

        var dto = (await CreateService(context).SearchByOrgAsync(org.Id)).Single();

        Assert.Equal(45.46m, dto.Latitude);
        Assert.Equal(9.19m, dto.Longitude);
    }

    [Fact]
    public async Task GetPublicPropertyAsync_ExactCoordinates_LeaveRoundedAndTheStoredOnesAreUntouched()
    {
        await using var context = CreateContext();
        var org = await SeedOrgAsync(context);
        var property = PublishedProperty(org.Id);
        context.Properties.Add(property);
        await context.SaveChangesAsync();

        var dto = await CreateService(context).GetPublicPropertyAsync(property.Id);

        Assert.NotNull(dto);
        Assert.Equal(45.46m, dto.Latitude);
        Assert.Equal(9.19m, dto.Longitude);
        var stored = await context.Properties.AsNoTracking().SingleAsync(p => p.Id == property.Id);
        Assert.Equal(45.464211m, stored.Latitude);
        Assert.Equal(9.191383m, stored.Longitude);
    }

    [Fact]
    public async Task GetPublicPropertyForOrgAsync_ExactCoordinates_LeaveRounded_AndNoAddressFieldExists()
    {
        await using var context = CreateContext();
        var org = await SeedOrgAsync(context);
        var property = PublishedProperty(org.Id);
        context.Properties.Add(property);
        await context.SaveChangesAsync();

        var dto = await CreateService(context).GetPublicPropertyForOrgAsync(property.Slug!, org.Id);

        Assert.NotNull(dto);
        Assert.Equal(45.46m, dto.Latitude);
        Assert.Equal(9.19m, dto.Longitude);
        var members = dto.GetType().GetProperties().Select(p => p.Name).ToList();
        Assert.DoesNotContain(members, n => n.Equals("Address", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(members, n => n.Equals("Unit", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(members, n => n.Equals("OwnerId", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task GetPublicPropertyForOrgAsync_UnsetPosition_StaysZero()
    {
        await using var context = CreateContext();
        var org = await SeedOrgAsync(context);
        var property = PublishedProperty(org.Id);
        property.Latitude = 0m;
        property.Longitude = 0m;
        context.Properties.Add(property);
        await context.SaveChangesAsync();

        var dto = await CreateService(context).GetPublicPropertyForOrgAsync(property.Slug!, org.Id);

        Assert.Equal(0m, dto!.Latitude);
        Assert.Equal(0m, dto.Longitude);
    }

    [Fact]
    public async Task GetPublicPropertyForOrgAsync_StayRulesAndHostData_AreInTheDetail()
    {
        await using var context = CreateContext();
        var org = await SeedOrgAsync(context);
        org.StripeConnectedAccountId = "acct_ready";
        org.ConnectChargesEnabled = true;
        org.HostName = "Giulia";
        org.PublicPhone = "+393331234567";
        var property = PublishedProperty(org.Id);
        property.MinNights = 3;
        property.WeekendSurchargePercent = 15m;
        context.Properties.Add(property);
        await context.SaveChangesAsync();

        var dto = await CreateService(context).GetPublicPropertyForOrgAsync(property.Slug!, org.Id);

        Assert.NotNull(dto);
        Assert.Equal(3, dto.MinNights);
        Assert.Equal(15m, dto.WeekendSurchargePercent);
        Assert.True(dto.AcceptsBookings);
        Assert.Equal("Giulia", dto.HostName);
        Assert.Equal("+393331234567", dto.PublicPhone);
    }

    [Fact]
    public async Task GetPublicPropertyAsync_DefaultsOfEveryExistingProperty_ChangeNothingAndPublishNothing()
    {
        await using var context = CreateContext();
        var org = await SeedOrgAsync(context);
        var property = PublishedProperty(org.Id);
        context.Properties.Add(property);
        await context.SaveChangesAsync();

        var dto = await CreateService(context).GetPublicPropertyAsync(property.Id);

        Assert.NotNull(dto);
        Assert.Null(dto.MinNights);
        Assert.Equal(0m, dto.WeekendSurchargePercent);
        Assert.False(dto.AcceptsBookings);
        Assert.Null(dto.HostName);
        Assert.Null(dto.PublicPhone);
    }

    [Theory]
    [InlineData(null, false, false)]
    [InlineData("acct_started", false, false)]
    [InlineData("acct_ready", true, true)]
    public async Task GetPublicPropertyAsync_AcceptsBookings_IsTheRuleOfTheOrg(string? accountId, bool chargesEnabled, bool expected)
    {
        await using var context = CreateContext();
        var org = await SeedOrgAsync(context);
        org.StripeConnectedAccountId = accountId;
        org.ConnectChargesEnabled = chargesEnabled;
        var property = PublishedProperty(org.Id);
        context.Properties.Add(property);
        await context.SaveChangesAsync();

        var dto = await CreateService(context).GetPublicPropertyAsync(property.Id);

        Assert.Equal(expected, dto!.AcceptsBookings);
        Assert.Equal(org.CanTakeDirectPayments, dto.AcceptsBookings);
    }

    [Fact]
    public async Task CreatePropertyAsync_WeekendSurchargeWithMoreThanTwoDecimals_IsStoredWithTwo()
    {
        await using var context = CreateContext();
        var org = await SeedOrgAsync(context);
        var property = PublishedProperty(org.Id);
        property.Slug = null;
        property.WeekendSurchargePercent = 12.345m;
        property.MinNights = 2;

        var created = await CreateService(context).CreatePropertyAsync(property);

        Assert.Equal(12.35m, created.WeekendSurchargePercent);
        Assert.Equal(2, created.MinNights);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(31)]
    [InlineData(-3)]
    public async Task UpdatePropertyAsync_MinNightsOutOfRange_Is422WithItsCodeAndNothingIsSaved(int minNights)
    {
        await using var context = CreateContext();
        var org = await SeedOrgAsync(context);
        var property = PublishedProperty(org.Id);
        context.Properties.Add(property);
        await context.SaveChangesAsync();
        property.MinNights = minNights;

        var ex = await Assert.ThrowsAsync<Casazen.Core.Exceptions.DomainRuleException>(
            () => CreateService(context).UpdatePropertyAsync(property));

        Assert.Equal(PropertyStayRules.MinNightsInvalidCode, ex.Code);
        Assert.Equal("PropertyMinNightsInvalid", ex.MessageKey);
        Assert.Null((await context.Properties.AsNoTracking().SingleAsync(p => p.Id == property.Id)).MinNights);
    }

    [Theory]
    [InlineData("100.01")]
    [InlineData("-0.01")]
    [InlineData("250")]
    public async Task UpdatePropertyAsync_SurchargeOutOfRange_Is422WithItsCodeAndNothingIsSaved(string surcharge)
    {
        await using var context = CreateContext();
        var org = await SeedOrgAsync(context);
        var property = PublishedProperty(org.Id);
        context.Properties.Add(property);
        await context.SaveChangesAsync();
        property.WeekendSurchargePercent = decimal.Parse(surcharge, System.Globalization.CultureInfo.InvariantCulture);

        var ex = await Assert.ThrowsAsync<Casazen.Core.Exceptions.DomainRuleException>(
            () => CreateService(context).UpdatePropertyAsync(property));

        Assert.Equal(PropertyStayRules.WeekendSurchargeInvalidCode, ex.Code);
        Assert.Equal("PropertyWeekendSurchargeInvalid", ex.MessageKey);
        Assert.Equal(0m, (await context.Properties.AsNoTracking().SingleAsync(p => p.Id == property.Id)).WeekendSurchargePercent);
    }

    private static async Task<OrgEntity> SeedOrgAsync(AppDbContext context)
    {
        var org = new OrgEntity
        {
            Name = "Test Org",
            Slug = $"test-{Guid.NewGuid():N}",
            DisplayName = "Test Org",
            ContactEmail = "test@example.com",
            PlanTier = PlanTier.Pro,
            CommercialPaymentConfirmed = true,
            SubscriptionStatus = SubscriptionStatus.Active,
            IsActive = true,
        };
        context.Orgs.Add(org);
        await context.SaveChangesAsync();
        return org;
    }
}
