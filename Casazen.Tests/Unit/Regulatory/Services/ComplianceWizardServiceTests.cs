using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Options;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Email;
using Casazen.Infrastructure.Repositories;
using Casazen.Infrastructure.Services;
using Casazen.Tests.Unit.Email;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Services;

public class ComplianceWizardServiceTests
{
    private static AppDbContext CreateDb(string dbName)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(dbName)
            .Options;
        return new AppDbContext(options);
    }

    private static IConfiguration CreateConfig() =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Compliance:CinGuidanceUrl"] = "https://www.bdsr.it/cin",
                ["Compliance:RequiredDocuments:default:0"] = "CinCertificate",
            })
            .Build();

    internal static ComplianceWizardService CreateService(
        AppDbContext db,
        TimeProvider? timeProvider = null,
        IConfiguration? configuration = null,
        bool trafficLights = false,
        Casazen.Core.Platform.OutsideDelivery? delivery = null)
    {
        var alloggiati = new Mock<IAlloggiatiWebService>();
        alloggiati.Setup(a => a.IsStayDataCompleteAsync(It.IsAny<Guid>())).ReturnsAsync(false);
        alloggiati.Setup(a => a.GetStatusAsync(It.IsAny<Guid>())).ReturnsAsync((Guid id) => new AlloggiatiStatusInfo(
            id,
            AlloggiatiWebStatus.DaInviareManualmente,
            null,
            null,
            null,
            new DateTime(2026, 9, 22, 22, 0, 0, DateTimeKind.Utc),
            false,
            0,
            true,
            false));

        var stayLifecycle = new StayLifecycleService(
            db,
            alloggiati.Object,
            Mock.Of<IAlloggiatiReportScheduler>(),
            Mock.Of<IServiceRequestService>(),
            NullLogger<StayLifecycleService>.Instance,
            timeProvider);

        var status = new Mock<IComplianceStatusService>();
        status.Setup(s => s.EvaluateAsync(It.IsAny<HostScope>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ComplianceStatusResult.Empty);
        var flags = new Mock<IFeatureFlags>();
        flags.Setup(f => f.IsEnabled(FeatureFlags.ComplianceTrafficLight)).Returns(trafficLights);

        return new ComplianceWizardService(
            db,
            alloggiati.Object,
            stayLifecycle,
            new TouristTaxQuoteService(new TouristTaxRateRepository(db), NullLogger<TouristTaxQuoteService>.Instance),
            CreateStatusService(db, configuration ?? CreateConfig(), timeProvider),
            Mock.Of<ILogger<ComplianceWizardService>>(),
            timeProvider,
            status.Object,
            featureFlags: flags.Object,
            swissTouristTax: Options.Create(SwissRules),
            delivery: delivery);
    }

    private static readonly SwissTouristTaxOptions SwissRules = new()
    {
        Rules = [new SwissTouristTaxRuleOptions { Canton = "TI", RatePerPersonPerNight = 2.00m, ValidFrom = new DateOnly(2025, 1, 1), SourceUrl = "https://example.test/ti" }],
    };

    private static PropertyComplianceStatusService CreateStatusService(
        AppDbContext db,
        IConfiguration configuration,
        TimeProvider? timeProvider) =>
        new(
            db,
            configuration,
            Mock.Of<IEmailQueue>(),
            EmailTestHelpers.Links(),
            Options.Create(new ComplianceOptions()),
            new ActivityLog(db),
            NullLogger<PropertyComplianceStatusService>.Instance,
            timeProvider);

    private static readonly TimeProvider RomeJustAfterMidnight =
        new FixedTimeProvider(new DateTimeOffset(2026, 9, 23, 22, 30, 0, TimeSpan.Zero));

    [Fact]
    public async Task Activation_NoRateForCity_ReturnsNonBlockingWarningWithLocalizableMessage()
    {
        await using var db = CreateDb(nameof(Activation_NoRateForCity_ReturnsNonBlockingWarningWithLocalizableMessage));
        var property = await SeedPropertyAsync(db, city: "Seveso");

        var (_, steps) = await CreateService(db).GetActivationWizardAsync(property.Id);

        var tax = steps.Single(s => s.Id == "tourist-tax");
        Assert.Equal("warning", tax.Status);
        Assert.False(tax.Blocker);
        Assert.Equal("ActivationTouristTaxNoRate", tax.MessageKey);
        Assert.Equal(new object[] { "Seveso" }, tax.MessageArgs!);
        Assert.NotNull(tax.TouristTax);
        Assert.Null(tax.TouristTax!.Rate);
        Assert.Null(tax.TouristTax.PublicPageSlug);
    }

    [Fact]
    public async Task Activation_SwissPropertyInTicino_ShowsTheRuleOfTheCantonInFrancsAndNeverAComune()
    {
        await using var db = CreateDb(nameof(Activation_SwissPropertyInTicino_ShowsTheRuleOfTheCantonInFrancsAndNeverAComune));
        var property = await SeedSwissPropertyAsync(db, "5091", "TI");
        AddRate(db, "Ascona", 9.50m, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        await db.SaveChangesAsync();

        var (_, steps) = await CreateService(db, RomeJustAfterMidnight).GetActivationWizardAsync(property.Id);

        var tax = steps.Single(s => s.Id == "tourist-tax");
        Assert.Equal("complete", tax.Status);
        Assert.False(tax.Blocker);
        Assert.Null(tax.MessageKey);
        Assert.Null(tax.TouristTax!.Rate);
        Assert.Equal(
            new SwissActivationTouristTax("TI", Core.TouristTax.SwissTouristTaxGap.None, 2.00m, "CHF", 14, new DateOnly(2025, 1, 1), "https://example.test/ti"),
            tax.TouristTax.Switzerland);
    }

    [Fact]
    public async Task Activation_SwissCantonWithoutRule_WarnsWithTheCantonWithoutBlocking()
    {
        await using var db = CreateDb(nameof(Activation_SwissCantonWithoutRule_WarnsWithTheCantonWithoutBlocking));
        var property = await SeedSwissPropertyAsync(db, "3901", "GR");

        var (_, steps) = await CreateService(db, RomeJustAfterMidnight).GetActivationWizardAsync(property.Id);

        var tax = steps.Single(s => s.Id == "tourist-tax");
        Assert.Equal("warning", tax.Status);
        Assert.False(tax.Blocker);
        Assert.Equal("ActivationTouristTaxSwissNoRule", tax.MessageKey);
        Assert.Equal(new object[] { "GR" }, tax.MessageArgs!);
        Assert.Equal(new SwissActivationTouristTax("GR", Core.TouristTax.SwissTouristTaxGap.CantonRateUnknown, null, "CHF", null, null, null), tax.TouristTax!.Switzerland);
    }

    [Fact]
    public async Task Activation_SwissMunicipalityUnknown_SaysSoInsteadOfLookingUpAComuneWithItsName()
    {
        await using var db = CreateDb(nameof(Activation_SwissMunicipalityUnknown_SaysSoInsteadOfLookingUpAComuneWithItsName));
        var property = await SeedSwissPropertyAsync(db, null, null);
        AddRate(db, "Ascona", 9.50m, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        await db.SaveChangesAsync();

        var (_, steps) = await CreateService(db, RomeJustAfterMidnight).GetActivationWizardAsync(property.Id);

        var tax = steps.Single(s => s.Id == "tourist-tax");
        Assert.Equal("warning", tax.Status);
        Assert.Equal("ActivationTouristTaxSwissMunicipalityUnknown", tax.MessageKey);
        Assert.Null(tax.TouristTax!.Rate);
        Assert.Null(tax.TouristTax.PublicPageSlug);
        Assert.Equal(Core.TouristTax.SwissTouristTaxGap.MunicipalityUnknown, tax.TouristTax.Switzerland!.Gap);
    }

    [Fact]
    public async Task Activation_RateInForceTodayInRome_ReturnsCompleteStepWithRate()
    {
        await using var db = CreateDb(nameof(Activation_RateInForceTodayInRome_ReturnsCompleteStepWithRate));
        var property = await SeedPropertyAsync(db, city: "Milano");
        var rate = AddRate(db, "milano", 9.50m, new DateTime(2026, 9, 24, 0, 0, 0, DateTimeKind.Utc));
        AddRate(db, "Milano", 1m, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), isActive: false);
        await db.SaveChangesAsync();

        var (_, steps) = await CreateService(db, RomeJustAfterMidnight).GetActivationWizardAsync(property.Id);

        var tax = steps.Single(s => s.Id == "tourist-tax");
        Assert.Equal("complete", tax.Status);
        Assert.False(tax.Blocker);
        Assert.Null(tax.MessageKey);
        Assert.Equal(rate.Id, tax.TouristTax!.Rate!.Id);
        Assert.Equal(9.50m, tax.TouristTax.Rate.RatePerPersonPerNight);
    }

    [Fact]
    public async Task Activation_RateNotYetInForceOrExpired_ReturnsWarning()
    {
        await using var db = CreateDb(nameof(Activation_RateNotYetInForceOrExpired_ReturnsWarning));
        var property = await SeedPropertyAsync(db, city: "Milano");
        AddRate(db, "Milano", 9.50m, new DateTime(2026, 9, 25, 0, 0, 0, DateTimeKind.Utc));
        AddRate(
            db,
            "Milano",
            6.30m,
            new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            effectiveTo: new DateTime(2026, 9, 23, 0, 0, 0, DateTimeKind.Utc));
        await db.SaveChangesAsync();

        var (_, steps) = await CreateService(db, RomeJustAfterMidnight).GetActivationWizardAsync(property.Id);

        var tax = steps.Single(s => s.Id == "tourist-tax");
        Assert.Equal("warning", tax.Status);
        Assert.Null(tax.TouristTax!.Rate);
    }

    [Fact]
    public async Task Activation_PublishedTouristTaxPage_ReturnsPublicPageSlug()
    {
        await using var db = CreateDb(nameof(Activation_PublishedTouristTaxPage_ReturnsPublicPageSlug));
        await ComuneTestData.ImportSampleAsync(db);
        var property = await SeedPropertyAsync(db, city: "Como");
        db.SeoContentPages.Add(new SeoContentPage
        {
            Slug = "tassa-soggiorno/como",
            ComuneCode = "013075",
            RegionCode = "LOM",
            PageType = SeoPageType.TouristTaxCalc,
            LegalReviewStatus = LegalReviewStatus.Reviewed,
            PublishedRevisionId = Guid.NewGuid(),
        });
        await db.SaveChangesAsync();

        var (_, steps) = await CreateService(db).GetActivationWizardAsync(property.Id);

        Assert.Equal("como", steps.Single(s => s.Id == "tourist-tax").TouristTax!.PublicPageSlug);
    }

    [Fact]
    public async Task Activation_DraftTouristTaxPage_ReturnsNoPublicPageSlug()
    {
        await using var db = CreateDb(nameof(Activation_DraftTouristTaxPage_ReturnsNoPublicPageSlug));
        var property = await SeedPropertyAsync(db, city: "Como");
        db.SeoContentPages.Add(new SeoContentPage
        {
            Slug = "tassa-soggiorno/como",
            ComuneCode = "013075",
            RegionCode = "LOM",
            PageType = SeoPageType.TouristTaxCalc,
            LegalReviewStatus = LegalReviewStatus.Draft,
        });
        await db.SaveChangesAsync();

        var (_, steps) = await CreateService(db).GetActivationWizardAsync(property.Id);

        Assert.Null(steps.Single(s => s.Id == "tourist-tax").TouristTax!.PublicPageSlug);
    }

    [Fact]
    public async Task Activation_CityMissing_ReturnsCityMissingWarning()
    {
        await using var db = CreateDb(nameof(Activation_CityMissing_ReturnsCityMissingWarning));
        var property = await SeedPropertyAsync(db, city: " ");

        var (_, steps) = await CreateService(db).GetActivationWizardAsync(property.Id);

        var tax = steps.Single(s => s.Id == "tourist-tax");
        Assert.Equal("warning", tax.Status);
        Assert.False(tax.Blocker);
        Assert.Equal("ActivationTouristTaxCityMissing", tax.MessageKey);
    }

    [Fact]
    public async Task Activation_CinStep_ExposesConfiguredGuidanceUrl()
    {
        await using var db = CreateDb(nameof(Activation_CinStep_ExposesConfiguredGuidanceUrl));
        var property = await SeedPropertyAsync(db, cinCode: null);

        var (_, steps) = await CreateService(db).GetActivationWizardAsync(property.Id);

        Assert.Equal("https://www.bdsr.it/cin", steps.Single(s => s.Id == "cin").LinkUrl);
    }

    [Fact]
    public async Task CompleteActivation_NoTouristTaxRate_SetsActive()
    {
        await using var db = CreateDb(nameof(CompleteActivation_NoTouristTaxRate_SetsActive));
        var property = await SeedFullyCompliantPropertyAsync(db, withTouristTaxRate: false);

        var (updated, blockers) = await CreateService(db).CompleteActivationAsync(
            property.Id,
            property.OwnerId,
            tosAccepted: true);

        Assert.Empty(blockers);
        Assert.Equal(PropertyComplianceStatus.Active, updated.ComplianceStatus);
    }

    private static TouristTaxRate AddRate(
        AppDbContext db,
        string city,
        decimal amount,
        DateTime effectiveFrom,
        DateTime? effectiveTo = null,
        bool isActive = true)
    {
        var rate = new TouristTaxRate
        {
            City = city,
            RegionCode = "LOM",
            RatePerPersonPerNight = amount,
            MinimumAge = 18,
            IsActive = isActive,
            EffectiveFrom = effectiveFrom,
            EffectiveTo = effectiveTo,
        };
        db.TouristTaxRates.Add(rate);
        return rate;
    }

    [Fact]
    public async Task Activation_CinMissing_ReturnsPendingCinStep()
    {
        await using var db = CreateDb(nameof(Activation_CinMissing_ReturnsPendingCinStep));
        var property = await SeedPropertyAsync(db, cinCode: null);

        var (_, steps) = await CreateService(db).GetActivationWizardAsync(property.Id);

        var cin = steps.Single(s => s.Id == "cin");
        Assert.Equal("pending", cin.Status);
        Assert.True(cin.Blocker);
    }

    [Fact]
    public async Task Activation_CinValid_MarksCinComplete()
    {
        await using var db = CreateDb(nameof(Activation_CinValid_MarksCinComplete));
        var property = await SeedPropertyAsync(db, cinCode: "IT058091C27G5FFZDZ");

        var (_, steps) = await CreateService(db).GetActivationWizardAsync(property.Id);

        var cin = steps.Single(s => s.Id == "cin");
        Assert.Equal("complete", cin.Status);
    }

    [Fact]
    public async Task CompleteActivation_AllBlockersMet_SetsActive()
    {
        await using var db = CreateDb(nameof(CompleteActivation_AllBlockersMet_SetsActive));
        var property = await SeedFullyCompliantPropertyAsync(db);

        var (updated, blockers) = await CreateService(db).CompleteActivationAsync(
            property.Id,
            property.OwnerId,
            tosAccepted: true);

        Assert.Empty(blockers);
        Assert.Equal(PropertyComplianceStatus.Active, updated.ComplianceStatus);
        Assert.NotNull(updated.ComplianceCompletedAt);
    }

    [Fact]
    public async Task CompleteActivation_TosOmitted_DoesNotActivateProperty()
    {
        await using var db = CreateDb(nameof(CompleteActivation_TosOmitted_DoesNotActivateProperty));
        var property = await SeedFullyCompliantPropertyAsync(db);

        var error = await Assert.ThrowsAsync<DomainConflictException>(() => CreateService(db).CompleteActivationAsync(
            property.Id,
            property.OwnerId,
            tosAccepted: null));
        Assert.Equal("activation_tos_required", error.Code);

        var reloaded = await db.Properties.FindAsync(property.Id);
        Assert.Equal(PropertyComplianceStatus.Pending, reloaded!.ComplianceStatus);
        Assert.Null(reloaded.ComplianceCompletedAt);
    }

    [Fact]
    public async Task CompleteActivation_BlockersRemaining_StaysPending()
    {
        await using var db = CreateDb(nameof(CompleteActivation_BlockersRemaining_StaysPending));
        var property = await SeedPropertyAsync(db, cinCode: null);

        var (updated, blockers) = await CreateService(db).CompleteActivationAsync(
            property.Id,
            property.OwnerId,
            tosAccepted: true);

        var cin = Assert.Single(blockers, b => b.Id == "cin");
        Assert.Equal("activation_cin_missing", Assert.Single(cin.Blockers).Code);
        Assert.Equal(PropertyComplianceStatus.Pending, updated.ComplianceStatus);
    }

    [Fact]
    public async Task Activation_NoSafetyChecklist_SafetyStepIsAReminderWithStableCodes()
    {
        await using var db = CreateDb(nameof(Activation_NoSafetyChecklist_SafetyStepIsAReminderWithStableCodes));
        var property = await SeedPropertyAsync(db);

        var (_, steps) = await CreateService(db).GetActivationWizardAsync(property.Id);

        // PO decision 2026-11-01 (option A): the safety checklist and the documents are reminders, only the base data and the CIN block.
        var safety = steps.Single(s => s.Id == "safety");
        Assert.Equal("warning", safety.Status);
        Assert.False(safety.Blocker);
        Assert.Equal("ActivationSafetyIncomplete", safety.MessageKey);
        Assert.Contains(safety.Blockers, b => b.Code == "safety_extinguishers_missing");
        Assert.DoesNotContain(safety.Blockers, b => b.Code.Contains("smoke", StringComparison.Ordinal));
        var documents = steps.Single(s => s.Id == "documents");
        Assert.Equal(("warning", false), (documents.Status, documents.Blocker));
        Assert.True(steps.Single(s => s.Id == "cin").Blocker);
        Assert.True(steps.Single(s => s.Id == "base-data").Blocker);
    }

    [Fact]
    public async Task CompleteActivation_RemindersOpenNotAcknowledged_Is409AndNothingChanges()
    {
        await using var db = CreateDb(nameof(CompleteActivation_RemindersOpenNotAcknowledged_Is409AndNothingChanges));
        var property = await SeedPropertyAsync(db);

        var error = await Assert.ThrowsAsync<DomainConflictException>(() =>
            CreateService(db).CompleteActivationAsync(property.Id, property.OwnerId, tosAccepted: true));

        Assert.Equal("activation_reminders_ack_required", error.Code);
        var reloaded = await db.Properties.FindAsync(property.Id);
        Assert.Equal(PropertyComplianceStatus.Pending, reloaded!.ComplianceStatus);
        Assert.Empty(db.OrgActivityEntries);
    }

    [Fact]
    public async Task CompleteActivation_RemindersOpenAcknowledged_ActivatesAndRecordsWhoAndWhich()
    {
        await using var db = CreateDb(nameof(CompleteActivation_RemindersOpenAcknowledged_ActivatesAndRecordsWhoAndWhich));
        var property = await SeedPropertyAsync(db);

        var (updated, blockers) = await CreateService(db).CompleteActivationAsync(
            property.Id, property.OwnerId, tosAccepted: true, remindersAcknowledged: true);

        Assert.Empty(blockers);
        Assert.Equal(PropertyComplianceStatus.Active, updated.ComplianceStatus);
        var line = Assert.Single(db.OrgActivityEntries);
        Assert.Equal(
            (OrgActivityType.PropertyActivatedWithReminders, OrgActivitySubjectType.Property, property.Id.ToString(), property.OwnerId),
            (line.Type, line.SubjectType, line.SubjectId, line.ActorUserId));
        Assert.Equal(property.OrgId, line.OrgId);
        Assert.Contains("\"reminders\":\"documents.safety\"", line.DetailsJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CompleteActivation_NothingOpen_NeedsNoAcknowledgementAndRecordsNothing()
    {
        await using var db = CreateDb(nameof(CompleteActivation_NothingOpen_NeedsNoAcknowledgementAndRecordsNothing));
        var property = await SeedFullyCompliantPropertyAsync(db);

        var (updated, _) = await CreateService(db).CompleteActivationAsync(property.Id, property.OwnerId, tosAccepted: true);

        Assert.Equal(PropertyComplianceStatus.Active, updated.ComplianceStatus);
        Assert.Empty(db.OrgActivityEntries);
    }

    [Fact]
    public async Task CompleteActivation_AllElectricHomeWithoutSmokeDetector_SetsActive()
    {
        await using var db = CreateDb(nameof(CompleteActivation_AllElectricHomeWithoutSmokeDetector_SetsActive));
        var property = await SeedFullyCompliantPropertyAsync(db);
        var smoke = await db.PropertySafetyChecklistItems.SingleAsync(i => i.Code == SafetyItemCode.SmokeDetector);
        smoke.Answer = SafetyItemAnswer.Missing;
        await db.SaveChangesAsync();

        var (updated, blockers) = await CreateService(db).CompleteActivationAsync(property.Id, property.OwnerId, tosAccepted: true);

        Assert.Empty(blockers);
        Assert.Equal(PropertyComplianceStatus.Active, updated.ComplianceStatus);
    }

    [Fact]
    public async Task CompleteActivation_GasHomeWithoutDetectors_ActivatesOnceAcknowledgedAndTheWizardStillListsThem()
    {
        await using var db = CreateDb(nameof(CompleteActivation_GasHomeWithoutDetectors_ActivatesOnceAcknowledgedAndTheWizardStillListsThem));
        var property = await SeedFullyCompliantPropertyAsync(db);
        var checklist = await db.PropertySafetyChecklists.SingleAsync(c => c.PropertyId == property.Id);
        checklist.HasGasSupply = true;
        checklist.CombustionAppliances = [CombustionAppliance.GasHob];
        await db.SaveChangesAsync();

        var (updated, blockers) = await CreateService(db).CompleteActivationAsync(
            property.Id, property.OwnerId, tosAccepted: true, remindersAcknowledged: true);

        Assert.Empty(blockers);
        Assert.Equal(PropertyComplianceStatus.Active, updated.ComplianceStatus);
        Assert.Contains("\"reminders\":\"safety\"", Assert.Single(db.OrgActivityEntries).DetailsJson, StringComparison.Ordinal);

        var (_, steps) = await CreateService(db).GetActivationWizardAsync(property.Id);
        Assert.Equal(
            ["safety_gas_detector_missing", "safety_co_detector_missing"],
            steps.Single(s => s.Id == "safety").Blockers.Select(b => b.Code));
    }

    [Fact]
    public async Task Activation_NoRequiredDocumentsConfigured_DoesNotAskForASafetyCertificate()
    {
        await using var db = CreateDb(nameof(Activation_NoRequiredDocumentsConfigured_DoesNotAskForASafetyCertificate));
        var property = await SeedFullyCompliantPropertyAsync(db);
        var noDocumentsConfig = new ConfigurationBuilder().AddInMemoryCollection([]).Build();

        var (_, steps) = await CreateService(db, configuration: noDocumentsConfig).GetActivationWizardAsync(property.Id);

        Assert.DoesNotContain(property.PropertyDocuments, d => d.DocumentType == DocumentType.SafetyCompliance);
        Assert.Equal("complete", steps.Single(s => s.Id == "documents").Status);
    }

    [Fact]
    public async Task Summary_ReturnsExpectedCounts()
    {
        await using var db = CreateDb(nameof(Summary_ReturnsExpectedCounts));
        var org = new OrgEntity { Name = "Test Org", Slug = $"org-{Guid.NewGuid():N}" };
        db.Orgs.Add(org);

        var pending = await SeedPropertyAsync(db, org.Id, complianceStatus: PropertyComplianceStatus.Pending);
        var active = await SeedFullyCompliantPropertyAsync(db, org.Id);
        active.ComplianceStatus = PropertyComplianceStatus.Active;
        await db.SaveChangesAsync();

        var guest = new Guest
        {
            FirstName = "Mario",
            LastName = "Rossi",
            Email = $"mario-{Guid.NewGuid():N}@test.com",
        };
        db.Guests.Add(guest);

        db.Bookings.Add(new Booking
        {
            PropertyId = pending.Id,
            OrgId = org.Id,
            GuestId = guest.Id,
            CheckInDate = TimeProvider.System.TodayInRome().AddDays(-2),
            CheckOutDate = TimeProvider.System.TodayInRome(),
            Status = BookingStatus.CheckedIn,
            NumberOfGuests = 2,
            BasePrice = 100,
            TouristTax = 0,
            TotalPrice = 100,
        });

        await db.SaveChangesAsync();

        var summary = await CreateService(db).GetSummaryAsync(new HostScope(org.Id));

        Assert.True(summary.PropertiesPending.Count >= 1);
        Assert.True(summary.CheckoutsDue.Count >= 1);
    }

    [Fact]
    public async Task Summary_AlloggiatiNotTransmitted_CountsAsToSendManuallyNeverAsDone()
    {
        await using var db = CreateDb(nameof(Summary_AlloggiatiNotTransmitted_CountsAsToSendManuallyNeverAsDone));
        var property = await SeedPropertyAsync(db);
        var today = new DateTime(2026, 10, 10, 0, 0, 0, DateTimeKind.Utc);
        var clock = new FixedTimeProvider(new DateTimeOffset(2026, 10, 10, 9, 0, 0, TimeSpan.Zero));

        Booking Stay(string name, DateTime checkIn, BookingStatus status = BookingStatus.Confirmed)
        {
            var guest = new Guest { FirstName = name, LastName = "Test", Email = $"{Guid.NewGuid():N}@test.com", OrgId = property.OrgId };
            db.Guests.Add(guest);
            var booking = BuildBooking(property, guest, checkIn.AddDays(2), status);
            db.Bookings.Add(booking);
            return booking;
        }

        void Report(Booking booking, AlloggiatiWebStatus status) => db.AlloggiatiWebReports.Add(new AlloggiatiWebReport
        {
            BookingId = booking.Id,
            GuestId = booking.GuestId,
            OrgId = booking.OrgId,
            Status = status,
            ReportedAt = status == AlloggiatiWebStatus.InviatoManualmente ? today : null,
        });

        var noReport = Stay("NoReport", today);
        var noShow = Stay("NoShow", today);
        noShow.NoShowAt = clock.GetUtcNow().UtcDateTime;
        var noShowRejected = Stay("NoShowRejected", today);
        noShowRejected.NoShowAt = clock.GetUtcNow().UtcDateTime;
        Report(noShowRejected, AlloggiatiWebStatus.Rifiutato);
        var jobNotRunYet = Stay("JobPending", today);
        Report(jobNotRunYet, AlloggiatiWebStatus.DaInviare);
        var manual = Stay("Manual", today.AddDays(-1), BookingStatus.CheckedIn);
        Report(manual, AlloggiatiWebStatus.DaInviareManualmente);
        var declared = Stay("Declared", today.AddDays(-1), BookingStatus.CheckedIn);
        Report(declared, AlloggiatiWebStatus.InviatoManualmente);
        var rejected = Stay("Rejected", today.AddDays(-1));
        Report(rejected, AlloggiatiWebStatus.Rifiutato);
        var future = Stay("Future", today.AddDays(1));
        Report(future, AlloggiatiWebStatus.DaInviare);
        Stay("Cancelled", today, BookingStatus.Cancelled);
        await db.SaveChangesAsync();

        var summary = await CreateService(db, clock).GetSummaryAsync(new HostScope(property.OrgId));

        Assert.Equal(
            new[] { noReport.Id, jobNotRunYet.Id, manual.Id }.OrderBy(id => id),
            summary.AlloggiatiManualRequired.Items.Select(i => i.Id).OrderBy(id => id));
        Assert.Equal(3, summary.AlloggiatiManualRequired.Count);
        Assert.Equal(rejected.Id, Assert.Single(summary.AlloggiatiFailures.Items).Id);
        var manualItem = summary.AlloggiatiManualRequired.Items.Single(i => i.Id == manual.Id);
        Assert.Equal(ComplianceCockpitAction.SendAlloggiati, manualItem.Action);
        Assert.Equal(manual.Id, manualItem.BookingId);
        Assert.Equal(ComplianceCockpitAction.ResolveAlloggiatiFailure, summary.AlloggiatiFailures.Items.Single().Action);

        var whereNothingIsSent = await CreateService(db, clock, delivery: new Casazen.Core.Platform.OutsideDelivery(false)).GetSummaryAsync(new HostScope(property.OrgId));
        Assert.Equal(0, whereNothingIsSent.AlloggiatiManualRequired.Count);
        Assert.Equal(0, whereNothingIsSent.AlloggiatiFailures.Count);
        Assert.DoesNotContain(whereNothingIsSent.GuestCheckInsIncomplete.Items, i => i.BookingId == manual.Id);
        Assert.Equal(summary.CheckoutsDue.Count, whereNothingIsSent.CheckoutsDue.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Summary_TenSwissStays_DoNotCreateItalianPoliceTasks_AndItalianUnsentAndFailedStaysRemain(bool trafficLights)
    {
        await using var db = CreateDb($"{nameof(Summary_TenSwissStays_DoNotCreateItalianPoliceTasks_AndItalianUnsentAndFailedStaysRemain)}-{trafficLights}");
        var italian = await SeedPropertyAsync(db);
        italian.Country = " it ";
        var lugano = await SeedPropertyAsync(db, italian.OrgId, city: "Lugano");
        var ascona = await SeedPropertyAsync(db, italian.OrgId, city: "Ascona");
        lugano.Country = "CH";
        ascona.Country = " ch ";
        var today = new DateTime(2026, 11, 18, 0, 0, 0, DateTimeKind.Utc);
        var clock = new FixedTimeProvider(new DateTimeOffset(2026, 11, 18, 8, 0, 0, TimeSpan.Zero));

        Booking Stay(Property property, string name)
        {
            var guest = new Guest { FirstName = name, LastName = "Test", OrgId = italian.OrgId };
            db.Guests.Add(guest);
            var stay = BuildBooking(property, guest, today.AddDays(1), BookingStatus.CheckedIn);
            db.Bookings.Add(stay);
            return stay;
        }

        void Report(Booking stay, AlloggiatiWebStatus state) => db.AlloggiatiWebReports.Add(new AlloggiatiWebReport
        {
            OrgId = stay.OrgId,
            BookingId = stay.Id,
            GuestId = stay.GuestId,
            Status = state,
        });

        for (var index = 0; index < 5; index++)
        {
            Stay(lugano, $"Lugano{index}");
            var swiss = Stay(ascona, $"Ascona{index}");
            if (index == 0)
                Report(swiss, AlloggiatiWebStatus.Rifiutato);
        }
        var unsent = Stay(italian, "DaInviare");
        var rejected = Stay(italian, "Rifiutato");
        Report(rejected, AlloggiatiWebStatus.Rifiutato);
        var declared = Stay(italian, "Inviato");
        Report(declared, AlloggiatiWebStatus.InviatoManualmente);
        await db.SaveChangesAsync();

        var summary = await CreateService(db, clock, trafficLights: trafficLights).GetSummaryAsync(new HostScope(italian.OrgId));

        Assert.Equal(1, summary.AlloggiatiManualRequired.Count);
        Assert.Equal(unsent.Id, Assert.Single(summary.AlloggiatiManualRequired.Items).BookingId);
        Assert.Equal(1, summary.AlloggiatiFailures.Count);
        Assert.Equal(rejected.Id, Assert.Single(summary.AlloggiatiFailures.Items).BookingId);
        Assert.Empty(summary.ReceiptsToUpload.Items);
        Assert.Empty(summary.ManualSendsRequired.Items);
    }

    [Fact]
    public async Task Summary_ANoShowStay_IsInNoSectionOfTheCockpit()
    {
        await using var db = CreateDb(nameof(Summary_ANoShowStay_IsInNoSectionOfTheCockpit));
        var property = await SeedPropertyAsync(db, complianceStatus: PropertyComplianceStatus.Active);
        var todayInRome = new DateTime(2026, 9, 24, 0, 0, 0, DateTimeKind.Utc);
        var guest = new Guest { FirstName = "Anna", LastName = "Test", Email = $"{Guid.NewGuid():N}@test.com", OrgId = property.OrgId };
        db.Guests.Add(guest);
        var expected = BuildBooking(property, guest, todayInRome, BookingStatus.Confirmed);
        var noShow = BuildBooking(property, guest, todayInRome, BookingStatus.Confirmed);
        noShow.NoShowAt = todayInRome.AddHours(-30);
        db.Bookings.AddRange(expected, noShow);
        await db.SaveChangesAsync();

        var summary = await CreateService(db, RomeJustAfterMidnight).GetSummaryAsync(new HostScope(property.OrgId));

        Assert.Equal(expected.Id, Assert.Single(summary.GuestCheckInsIncomplete.Items).Id);
        Assert.Equal(expected.Id, Assert.Single(summary.CheckoutsDue.Items).Id);
        Assert.Equal(expected.Id, Assert.Single(summary.AlloggiatiManualRequired.Items).Id);
        Assert.Empty(summary.AlloggiatiFailures.Items);
    }

    [Fact]
    public async Task Summary_AStayWhosePropertyOrGuestIsGone_IsNotListed()
    {
        // The booking page answers 404 when the property was deleted, and the guest sheet and the Alloggiati section
        // have nothing to open when the guest was deleted. Unfinished guest data of a stay that still opens stays listed.
        await using var db = CreateDb(nameof(Summary_AStayWhosePropertyOrGuestIsGone_IsNotListed));
        var property = await SeedPropertyAsync(db, complianceStatus: PropertyComplianceStatus.Active);
        var removedProperty = await SeedPropertyAsync(db, property.OrgId, complianceStatus: PropertyComplianceStatus.Active);
        var todayInRome = new DateTime(2026, 9, 24, 0, 0, 0, DateTimeKind.Utc);

        var openGuest = new Guest { FirstName = "Mario", LastName = "Rossi", Email = $"{Guid.NewGuid():N}@test.com", OrgId = property.OrgId };
        var removedGuest = new Guest { FirstName = "Diego", LastName = "Test", Email = $"{Guid.NewGuid():N}@test.com", OrgId = property.OrgId, IsDeleted = true };
        var guestOfRemovedProperty = new Guest { FirstName = "Luca", LastName = "Test", Email = $"{Guid.NewGuid():N}@test.com", OrgId = property.OrgId };
        db.Guests.AddRange(openGuest, removedGuest, guestOfRemovedProperty);

        var open = BuildBooking(property, openGuest, todayInRome, BookingStatus.Confirmed);
        var guestGone = BuildBooking(property, removedGuest, todayInRome, BookingStatus.Confirmed);
        var propertyGone = BuildBooking(removedProperty, guestOfRemovedProperty, todayInRome, BookingStatus.CheckedIn);
        db.Bookings.AddRange(open, guestGone, propertyGone);
        removedProperty.IsDeleted = true;
        await db.SaveChangesAsync();

        var summary = await CreateService(db, RomeJustAfterMidnight).GetSummaryAsync(new HostScope(property.OrgId));

        Assert.Equal(open.Id, Assert.Single(summary.GuestCheckInsIncomplete.Items).Id);
        Assert.Equal(open.Id, Assert.Single(summary.CheckoutsDue.Items).Id);
        Assert.Equal(open.Id, Assert.Single(summary.AlloggiatiManualRequired.Items).Id);
        Assert.DoesNotContain(summary.AlloggiatiFailures.Items, i => i.Id == guestGone.Id || i.Id == propertyGone.Id);
        Assert.DoesNotContain(summary.TurnoversPending.Items, i => i.Id == guestGone.Id || i.Id == propertyGone.Id);
    }

    [Fact]
    public async Task Summary_AnEndedStayWithRequiredGuestFieldsMissing_IsNotListed_ACurrentOneIs()
    {
        await using var db = CreateDb(nameof(Summary_AnEndedStayWithRequiredGuestFieldsMissing_IsNotListed_ACurrentOneIs));
        var property = await SeedPropertyAsync(db, complianceStatus: PropertyComplianceStatus.Active);
        var todayInRome = new DateTime(2026, 9, 24, 0, 0, 0, DateTimeKind.Utc);
        var currentGuest = new Guest { FirstName = "Mario", LastName = "Rossi", Email = $"{Guid.NewGuid():N}@test.com", OrgId = property.OrgId };
        var endedGuest = new Guest { FirstName = "Luca", LastName = "Test", Email = $"{Guid.NewGuid():N}@test.com", OrgId = property.OrgId };
        var unnamed = new Guest { FirstName = " ", LastName = " ", Email = $"{Guid.NewGuid():N}@test.com", OrgId = property.OrgId };
        db.Guests.AddRange(currentGuest, endedGuest, unnamed);

        // Still in the house, document fields missing: the Alloggiati screen is where the host completes them.
        var current = BuildBooking(property, currentGuest, todayInRome, BookingStatus.CheckedIn);
        var ended = BuildBooking(property, endedGuest, todayInRome.AddDays(-40), BookingStatus.CheckedIn);
        var blank = BuildBooking(property, unnamed, todayInRome, BookingStatus.CheckedIn);
        db.Bookings.AddRange(current, ended, blank);
        await db.SaveChangesAsync();

        var summary = await CreateService(db, RomeJustAfterMidnight).GetSummaryAsync(new HostScope(property.OrgId));

        Assert.Equal(current.Id, Assert.Single(summary.GuestCheckInsIncomplete.Items).Id);
        Assert.Equal(current.Id, Assert.Single(summary.AlloggiatiManualRequired.Items).Id);
        Assert.DoesNotContain(summary.GuestCheckInsIncomplete.Items, i => i.Id == ended.Id || i.Id == blank.Id);
        Assert.DoesNotContain(summary.AlloggiatiManualRequired.Items, i => i.Id == ended.Id || i.Id == blank.Id);
    }

    [Fact]
    public async Task Summary_APropertyMissingItsCinOrItsName_IsNotListed()
    {
        await using var db = CreateDb(nameof(Summary_APropertyMissingItsCinOrItsName_IsNotListed));
        var org = new OrgEntity { Name = "Org", Slug = $"org-{Guid.NewGuid():N}" };
        db.Orgs.Add(org);
        await db.SaveChangesAsync();
        var ready = await SeedPropertyAsync(db, org.Id, complianceStatus: PropertyComplianceStatus.Pending);
        var noCin = await SeedPropertyAsync(db, org.Id, cinCode: null, complianceStatus: PropertyComplianceStatus.Pending);
        var noName = await SeedPropertyAsync(db, org.Id, complianceStatus: PropertyComplianceStatus.Suspended);
        noName.Name = "";
        await db.SaveChangesAsync();

        var summary = await CreateService(db).GetSummaryAsync(new HostScope(org.Id));

        Assert.Equal(ready.Id, Assert.Single(summary.PropertiesPending.Items).Id);
        Assert.DoesNotContain(summary.PropertiesPending.Items, i => i.Id == noCin.Id || i.Id == noName.Id);
    }

    /// <summary>
    /// E29/F02/US01/T02 (NF-129): a Swiss property has no CIN, so its essentials are its name, address and city: with them a pending (or suspended) one is listed in
    /// the section «properties to activate», where its <c>Missing</c> names what its guest registration lacks. An Italian one without a CIN is still not listed; an active
    /// Swiss one is not a property to activate.
    /// </summary>
    [Fact]
    public async Task Summary_ASwissPropertyWithItsBaseData_IsListedWithoutACin_AnItalianOneStillNeedsIt()
    {
        await using var db = CreateDb(nameof(Summary_ASwissPropertyWithItsBaseData_IsListedWithoutACin_AnItalianOneStillNeedsIt));
        var org = new OrgEntity { Name = "Org", Slug = $"org-{Guid.NewGuid():N}" };
        db.Orgs.Add(org);
        await db.SaveChangesAsync();
        var swiss = await SeedPropertyAsync(db, org.Id, cinCode: null, complianceStatus: PropertyComplianceStatus.Pending);
        var swissSuspended = await SeedPropertyAsync(db, org.Id, cinCode: null, complianceStatus: PropertyComplianceStatus.Suspended);
        var swissActive = await SeedPropertyAsync(db, org.Id, cinCode: null, complianceStatus: PropertyComplianceStatus.Active);
        var italianNoCin = await SeedPropertyAsync(db, org.Id, cinCode: null, complianceStatus: PropertyComplianceStatus.Pending);
        var swissNoCity = await SeedPropertyAsync(db, org.Id, cinCode: null, complianceStatus: PropertyComplianceStatus.Pending);
        foreach (var id in new[] { swiss.Id, swissSuspended.Id, swissActive.Id, swissNoCity.Id })
            (await db.Properties.SingleAsync(p => p.Id == id)).Country = id == swissSuspended.Id ? " ch " : "CH";
        (await db.Properties.SingleAsync(p => p.Id == swissNoCity.Id)).City = string.Empty;
        await db.SaveChangesAsync();

        var summary = await CreateService(db).GetSummaryAsync(new HostScope(org.Id));

        Assert.Equal(new[] { swiss.Id, swissSuspended.Id }.Order(), summary.PropertiesPending.Items.Select(i => i.Id).Order());
        Assert.Equal(2, summary.PropertiesPending.Count);
        Assert.DoesNotContain(summary.PropertiesPending.Items, i => i.Id == italianNoCin.Id || i.Id == swissActive.Id || i.Id == swissNoCity.Id);
        Assert.All(summary.PropertiesPending.Items, i => Assert.Equal(ComplianceCockpitAction.ActivateProperty, i.Action));
    }

    [Fact]
    public async Task Summary_EverySection_ReturnsItsActionAndTargetIdNeverAFrontEndPath()
    {
        await using var db = CreateDb(nameof(Summary_EverySection_ReturnsItsActionAndTargetIdNeverAFrontEndPath));
        var org = new OrgEntity { Name = "Cockpit Org", Slug = $"org-{Guid.NewGuid():N}" };
        db.Orgs.Add(org);
        var pending = await SeedPropertyAsync(db, org.Id, complianceStatus: PropertyComplianceStatus.Pending);
        var suspended = await SeedPropertyAsync(db, org.Id, complianceStatus: PropertyComplianceStatus.Suspended);
        var active = await SeedPropertyAsync(db, org.Id, complianceStatus: PropertyComplianceStatus.Active);
        // Rome 24/09: departure today, arrival two days ago, guest data incomplete, no Alloggiati communication.
        var todayInRome = new DateTime(2026, 9, 24, 0, 0, 0, DateTimeKind.Utc);
        var departing = AddStay(active, "Partenza", todayInRome, BookingStatus.CheckedIn);
        var rejected = AddStay(active, "Rifiutata", todayInRome.AddDays(1), BookingStatus.CheckedIn);
        db.AlloggiatiWebReports.Add(new AlloggiatiWebReport
        {
            BookingId = rejected.Id,
            GuestId = rejected.GuestId,
            OrgId = org.Id,
            Status = AlloggiatiWebStatus.Rifiutato,
        });
        // Checked out yesterday, property not declared ready (CO-17); its Alloggiati communication was declared sent.
        var turnover = AddStay(pending, "Turnover", todayInRome.AddDays(-1), BookingStatus.CheckedOut);
        db.StayCheckouts.Add(new StayCheckout
        {
            BookingId = turnover.Id,
            OrgId = org.Id,
            CompletedAt = todayInRome.AddDays(-1).AddHours(9),
        });
        db.AlloggiatiWebReports.Add(new AlloggiatiWebReport
        {
            BookingId = turnover.Id,
            GuestId = turnover.GuestId,
            OrgId = org.Id,
            Status = AlloggiatiWebStatus.InviatoManualmente,
        });
        await db.SaveChangesAsync();

        var summary = await CreateService(db, RomeJustAfterMidnight).GetSummaryAsync(new HostScope(org.Id));

        Assert.Equal(new[] { pending.Id, suspended.Id }.Order(), summary.PropertiesPending.Items.Select(i => i.Id).Order());
        Assert.All(summary.PropertiesPending.Items, i => AssertTarget(i, ComplianceCockpitAction.ActivateProperty, propertyId: i.Id));
        Assert.Contains(summary.GuestCheckInsIncomplete.Items, i => i.Id == departing.Id);
        Assert.All(summary.GuestCheckInsIncomplete.Items, i => AssertTarget(i, ComplianceCockpitAction.CompleteGuestCheckIn, bookingId: i.Id));
        AssertTarget(Assert.Single(summary.CheckoutsDue.Items), ComplianceCockpitAction.CheckOut, bookingId: departing.Id);
        AssertTarget(Assert.Single(summary.AlloggiatiManualRequired.Items), ComplianceCockpitAction.SendAlloggiati, bookingId: departing.Id);
        AssertTarget(Assert.Single(summary.AlloggiatiFailures.Items), ComplianceCockpitAction.ResolveAlloggiatiFailure, bookingId: rejected.Id);
        AssertTarget(Assert.Single(summary.TurnoversPending.Items), ComplianceCockpitAction.ConfirmPropertyReady, bookingId: turnover.Id);
        Assert.Equal(
            new[]
            {
                ComplianceCockpitAction.ActivateProperty, ComplianceCockpitAction.CompleteGuestCheckIn, ComplianceCockpitAction.CheckOut,
                ComplianceCockpitAction.SendAlloggiati, ComplianceCockpitAction.ResolveAlloggiatiFailure, ComplianceCockpitAction.ConfirmPropertyReady,
            }.Order(),
            new[]
            {
                summary.PropertiesPending,
                summary.GuestCheckInsIncomplete,
                summary.CheckoutsDue,
                summary.AlloggiatiManualRequired,
                summary.AlloggiatiFailures,
                summary.TurnoversPending,
            }.SelectMany(section => section.Items).Select(i => i.Action).Distinct().Order());

        Booking AddStay(Property property, string name, DateTime checkout, BookingStatus status)
        {
            var guest = new Guest { FirstName = name, LastName = "Test", Email = $"{Guid.NewGuid():N}@test.com", OrgId = org.Id };
            db.Guests.Add(guest);
            var booking = BuildBooking(property, guest, checkout, status);
            db.Bookings.Add(booking);
            return booking;
        }

        static void AssertTarget(ComplianceSummaryItem item, ComplianceCockpitAction action, Guid? propertyId = null, Guid? bookingId = null)
        {
            Assert.Equal(action, item.Action);
            Assert.Equal(propertyId, item.PropertyId);
            Assert.Equal(bookingId, item.BookingId);
        }
    }

    /// <summary>
    /// The page of the adempimenti dates every row it lists (the Home's "Da fare" dates only the first ones): the legal term of the
    /// Alloggiati communication, which runs from the arrival (24 hours), the day the guest arrives for the data to complete, the
    /// day the guest leaves for the departure to close. A property to activate and a turnover have no date. Rome is UTC+2 on 24/09.
    /// </summary>
    [Fact]
    public async Task Summary_ItemsOfAStay_CarryTheDeadlineTheStayFixes()
    {
        await using var db = CreateDb(nameof(Summary_ItemsOfAStay_CarryTheDeadlineTheStayFixes));
        var org = new OrgEntity { Name = "Cockpit Org", Slug = $"org-{Guid.NewGuid():N}" };
        db.Orgs.Add(org);
        var pending = await SeedPropertyAsync(db, org.Id, complianceStatus: PropertyComplianceStatus.Pending);
        var active = await SeedPropertyAsync(db, org.Id, complianceStatus: PropertyComplianceStatus.Active);
        var todayInRome = new DateTime(2026, 9, 24, 0, 0, 0, DateTimeKind.Utc);
        var departing = AddStay(active, "Partenza", todayInRome, BookingStatus.CheckedIn);
        departing.ArrivedAt = new DateTime(2026, 9, 22, 10, 0, 0, DateTimeKind.Utc);
        var rejected = AddStay(active, "Rifiutata", todayInRome.AddDays(1), BookingStatus.CheckedIn);
        db.AlloggiatiWebReports.Add(new AlloggiatiWebReport
        {
            BookingId = rejected.Id,
            GuestId = rejected.GuestId,
            OrgId = org.Id,
            Status = AlloggiatiWebStatus.Rifiutato,
        });
        var turnover = AddStay(pending, "Turnover", todayInRome.AddDays(-1), BookingStatus.CheckedOut);
        db.StayCheckouts.Add(new StayCheckout { BookingId = turnover.Id, OrgId = org.Id, CompletedAt = todayInRome.AddDays(-1).AddHours(9) });
        db.AlloggiatiWebReports.Add(new AlloggiatiWebReport
        {
            BookingId = turnover.Id,
            GuestId = turnover.GuestId,
            OrgId = org.Id,
            Status = AlloggiatiWebStatus.InviatoManualmente,
        });
        await db.SaveChangesAsync();

        var summary = await CreateService(db, RomeJustAfterMidnight).GetSummaryAsync(new HostScope(org.Id));

        Assert.Equal(new DateTime(2026, 9, 23, 10, 0, 0, DateTimeKind.Utc), Assert.Single(summary.AlloggiatiManualRequired.Items).DueAt);
        Assert.Equal(new DateTime(2026, 9, 23, 22, 0, 0, DateTimeKind.Utc), Assert.Single(summary.AlloggiatiFailures.Items).DueAt);
        Assert.Equal(new DateTime(2026, 9, 21, 22, 0, 0, DateTimeKind.Utc), summary.GuestCheckInsIncomplete.Items.Single(i => i.Id == departing.Id).DueAt);
        Assert.Equal(new DateTime(2026, 9, 23, 22, 0, 0, DateTimeKind.Utc), Assert.Single(summary.CheckoutsDue.Items).DueAt);
        Assert.All(summary.PropertiesPending.Items, i => Assert.Null(i.DueAt));
        Assert.Null(Assert.Single(summary.TurnoversPending.Items).DueAt);

        Booking AddStay(Property property, string name, DateTime checkout, BookingStatus status)
        {
            var guest = new Guest { FirstName = name, LastName = "Test", Email = $"{Guid.NewGuid():N}@test.com", OrgId = org.Id };
            db.Guests.Add(guest);
            var booking = BuildBooking(property, guest, checkout, status);
            db.Bookings.Add(booking);
            return booking;
        }
    }

    /// <summary>
    /// AM-03: the cockpit of a collaborator "Solo alcuni" holds the items of the properties it was given and no others, in every
    /// section (properties to activate, check-ins, departures, Alloggiati, turnovers). The owner org-wide scope holds both.
    /// </summary>
    [Fact]
    public async Task Summary_ACollaboratorSoloAlcuni_SeesTheItemsOfItsPropertiesOnly()
    {
        await using var db = CreateDb(nameof(Summary_ACollaboratorSoloAlcuni_SeesTheItemsOfItsPropertiesOnly));
        var org = new OrgEntity { Name = "Cockpit Org", Slug = $"org-{Guid.NewGuid():N}" };
        db.Orgs.Add(org);
        var granted = await SeedPropertyAsync(db, org.Id, complianceStatus: PropertyComplianceStatus.Active);
        var hidden = await SeedPropertyAsync(db, org.Id, complianceStatus: PropertyComplianceStatus.Active);
        var grantedPending = await SeedPropertyAsync(db, org.Id, complianceStatus: PropertyComplianceStatus.Pending);
        var hiddenPending = await SeedPropertyAsync(db, org.Id, complianceStatus: PropertyComplianceStatus.Suspended);
        db.PropertyMemberAccesses.AddRange(
            new PropertyMemberAccess { OrgId = org.Id, UserId = "auth0|collab", PropertyId = granted.Id },
            new PropertyMemberAccess { OrgId = org.Id, UserId = "auth0|collab", PropertyId = grantedPending.Id });

        // Rome 24/09, on each active property: a stay departing today (departure and Alloggiati to do) and one with a refused
        // communication. On each pending property: a stay checked out yesterday, the property not declared ready.
        var todayInRome = new DateTime(2026, 9, 24, 0, 0, 0, DateTimeKind.Utc);
        var departing = new Dictionary<Guid, Booking>();
        var rejected = new Dictionary<Guid, Booking>();
        var turnover = new Dictionary<Guid, Booking>();
        foreach (var property in new[] { granted, hidden })
        {
            departing[property.Id] = AddStay(property, "Partenza", todayInRome, BookingStatus.CheckedIn);
            rejected[property.Id] = AddStay(property, "Rifiutata", todayInRome.AddDays(1), BookingStatus.CheckedIn);
            db.AlloggiatiWebReports.Add(new AlloggiatiWebReport
            {
                BookingId = rejected[property.Id].Id,
                GuestId = rejected[property.Id].GuestId,
                OrgId = org.Id,
                Status = AlloggiatiWebStatus.Rifiutato,
            });
        }

        foreach (var property in new[] { grantedPending, hiddenPending })
        {
            turnover[property.Id] = AddStay(property, "Turnover", todayInRome.AddDays(-1), BookingStatus.CheckedOut);
            db.StayCheckouts.Add(new StayCheckout
            {
                BookingId = turnover[property.Id].Id,
                OrgId = org.Id,
                CompletedAt = todayInRome.AddDays(-1).AddHours(9),
            });
            db.AlloggiatiWebReports.Add(new AlloggiatiWebReport
            {
                BookingId = turnover[property.Id].Id,
                GuestId = turnover[property.Id].GuestId,
                OrgId = org.Id,
                Status = AlloggiatiWebStatus.InviatoManualmente,
            });
        }

        await db.SaveChangesAsync();
        var service = CreateService(db, RomeJustAfterMidnight);

        var restricted = await service.GetSummaryAsync(new HostScope(org.Id, GrantedToUserId: "auth0|collab"));
        var orgWide = await service.GetSummaryAsync(new HostScope(org.Id));

        Assert.Equal([grantedPending.Id], restricted.PropertiesPending.Items.Select(i => i.Id));
        Assert.Equal(1, restricted.PropertiesPending.Count);
        Assert.Equal([departing[granted.Id].Id], restricted.CheckoutsDue.Items.Select(i => i.Id));
        Assert.Equal([rejected[granted.Id].Id], restricted.AlloggiatiFailures.Items.Select(i => i.Id));
        Assert.Equal([turnover[grantedPending.Id].Id], restricted.TurnoversPending.Items.Select(i => i.Id));
        Assert.DoesNotContain(departing[hidden.Id].Id, restricted.AlloggiatiManualRequired.Items.Select(i => i.Id));
        Assert.DoesNotContain(departing[hidden.Id].Id, restricted.GuestCheckInsIncomplete.Items.Select(i => i.Id));
        Assert.Contains(departing[granted.Id].Id, restricted.AlloggiatiManualRequired.Items.Select(i => i.Id));

        Assert.Equal(new[] { grantedPending.Id, hiddenPending.Id }.Order(), orgWide.PropertiesPending.Items.Select(i => i.Id).Order());
        Assert.Equal(2, orgWide.CheckoutsDue.Count);
        Assert.Equal(2, orgWide.AlloggiatiFailures.Count);
        Assert.Equal(2, orgWide.TurnoversPending.Count);

        Booking AddStay(Property property, string name, DateTime checkout, BookingStatus status)
        {
            var guest = new Guest { FirstName = name, LastName = "Test", Email = $"{Guid.NewGuid():N}@test.com", OrgId = org.Id };
            db.Guests.Add(guest);
            var booking = BuildBooking(property, guest, checkout, status);
            db.Bookings.Add(booking);
            return booking;
        }
    }

    [Theory]
    [MemberData(nameof(CockpitActions))]
    public void ComplianceSummaryItem_EveryAction_HasExactlyOneTarget(ComplianceCockpitAction action)
    {
        var id = Guid.NewGuid();

        var item = ComplianceSummaryItem.TargetsProperty(action)
            ? ComplianceSummaryItem.ForProperty(action, id, "Villa")
            : ComplianceSummaryItem.ForBooking(action, id, "Mario Rossi");

        Assert.Equal(id, item.Id);
        Assert.Equal(id, item.PropertyId ?? item.BookingId);
        Assert.True(item.PropertyId is null ^ item.BookingId is null);
        Assert.Throws<ArgumentException>(() => ComplianceSummaryItem.TargetsProperty(action)
            ? ComplianceSummaryItem.ForBooking(action, id, "x")
            : ComplianceSummaryItem.ForProperty(action, id, "x"));
    }

    public static TheoryData<ComplianceCockpitAction> CockpitActions() => new(Enum.GetValues<ComplianceCockpitAction>());

    [Fact]
    public async Task StartCheckoutWizard_ConfirmedBookingWithoutArrival_Returns409UntilTheHostRegistersTheArrival()
    {
        await using var db = CreateDb(nameof(StartCheckoutWizard_ConfirmedBookingWithoutArrival_Returns409UntilTheHostRegistersTheArrival));
        var property = await SeedFullyCompliantPropertyAsync(db);
        property.ComplianceStatus = PropertyComplianceStatus.Active;
        var checkout = new DateTime(2026, 9, 24, 0, 0, 0, DateTimeKind.Utc);
        var guest = new Guest
        {
            FirstName = "Luigi",
            LastName = "Verdi",
            Email = $"luigi-{Guid.NewGuid():N}@test.com",
        };
        db.Guests.Add(guest);
        var booking = BuildBooking(property, guest, checkout, BookingStatus.Confirmed);
        db.Bookings.Add(booking);
        await db.SaveChangesAsync();
        var service = CreateService(db, RomeJustAfterMidnight);

        var deadEnd = await Assert.ThrowsAsync<DomainConflictException>(() => service.StartCheckoutWizardAsync(booking.Id));
        var started = await service.StartCheckoutWizardAsync(booking.Id, registerArrival: true);
        var completed = await service.CompleteCheckoutWizardAsync(
            booking.Id,
            property.OwnerId,
            new CompleteCheckoutWizardInput(
                ConfirmDeparture: true,
                SupplierOrgId: null,
                ServiceNotes: null,
                ServiceCategory: null));

        Assert.Equal(BookingErrorCodes.ArrivalNotRegistered, deadEnd.Code);
        Assert.Equal(BookingStatus.CheckedIn, started.Booking.Status);
        Assert.NotNull(started.Booking.CheckoutWizardStartedAt);
        Assert.Equal(
            new[] { "stay-summary", "alloggiati", "cleaning", "tourist-tax", "property-ready" },
            started.Steps.Select(s => s.Id));
        Assert.Equal(CheckoutWizardStep.StaySummary, started.CurrentStep);
        Assert.False(completed.PropertyReady);
        Assert.Equal(BookingStatus.CheckedOut, completed.Booking.Status);
    }

    [Fact]
    public async Task CompleteCheckoutWizard_WithoutStart_Throws409AndKeepsTheStayOpen()
    {
        await using var db = CreateDb(nameof(CompleteCheckoutWizard_WithoutStart_Throws409AndKeepsTheStayOpen));
        var property = await SeedPropertyAsync(db);
        var guest = new Guest { FirstName = "Anna", LastName = "Neri", Email = $"anna-{Guid.NewGuid():N}@test.com" };
        db.Guests.Add(guest);
        var booking = BuildBooking(property, guest, new DateTime(2026, 9, 24, 0, 0, 0, DateTimeKind.Utc), BookingStatus.CheckedIn);
        db.Bookings.Add(booking);
        await db.SaveChangesAsync();

        var error = await Assert.ThrowsAsync<DomainConflictException>(() => CreateService(db, RomeJustAfterMidnight)
            .CompleteCheckoutWizardAsync(booking.Id, property.OwnerId, new CompleteCheckoutWizardInput(true, null, null, null)));

        Assert.Equal(BookingErrorCodes.CheckoutWizardNotStarted, error.Code);
        Assert.Equal(BookingStatus.CheckedIn, (await db.Bookings.AsNoTracking().SingleAsync(b => b.Id == booking.Id)).Status);
        Assert.False(await db.StayCheckouts.AnyAsync());
    }

    [Theory]
    [InlineData(CheckoutCleaningChoice.Skip, true)]
    [InlineData(CheckoutCleaningChoice.Request, false)]
    public async Task CompleteCheckoutWizard_ContradictoryCleaningChoice_Throws422(CheckoutCleaningChoice choice, bool withSupplier)
    {
        await using var db = CreateDb($"{nameof(CompleteCheckoutWizard_ContradictoryCleaningChoice_Throws422)}-{choice}");
        var property = await SeedPropertyAsync(db);
        var guest = new Guest { FirstName = "Anna", LastName = "Neri", Email = $"anna-{Guid.NewGuid():N}@test.com" };
        db.Guests.Add(guest);
        var booking = BuildBooking(property, guest, new DateTime(2026, 9, 24, 0, 0, 0, DateTimeKind.Utc), BookingStatus.CheckedIn);
        booking.CheckoutWizardStartedAt = new DateTime(2026, 9, 23, 20, 0, 0, DateTimeKind.Utc);
        db.Bookings.Add(booking);
        await db.SaveChangesAsync();

        var error = await Assert.ThrowsAsync<DomainRuleException>(() => CreateService(db, RomeJustAfterMidnight)
            .CompleteCheckoutWizardAsync(
                booking.Id,
                property.OwnerId,
                new CompleteCheckoutWizardInput(true, withSupplier ? Guid.NewGuid() : null, null, null) { CleaningChoice = choice }));

        Assert.Equal(BookingErrorCodes.CleaningChoiceInvalid, error.Code);
        Assert.Equal(BookingStatus.CheckedIn, (await db.Bookings.AsNoTracking().SingleAsync(b => b.Id == booking.Id)).Status);
    }

    [Fact]
    public async Task SaveCheckoutProgress_ThenStartAgain_ResumesOnTheSavedStepWithTheAnswers()
    {
        await using var db = CreateDb(nameof(SaveCheckoutProgress_ThenStartAgain_ResumesOnTheSavedStepWithTheAnswers));
        var property = await SeedPropertyAsync(db);
        var guest = new Guest { FirstName = "Anna", LastName = "Neri", Email = $"anna-{Guid.NewGuid():N}@test.com" };
        db.Guests.Add(guest);
        var booking = BuildBooking(property, guest, new DateTime(2026, 9, 24, 0, 0, 0, DateTimeKind.Utc), BookingStatus.CheckedIn);
        db.Bookings.Add(booking);
        await db.SaveChangesAsync();
        var service = CreateService(db, RomeJustAfterMidnight);

        await service.StartCheckoutWizardAsync(booking.Id);
        await service.SaveCheckoutProgressAsync(booking.Id, new StayCheckoutProgress(
            CheckoutWizardStep.TouristTax,
            DepartureConfirmed: true,
            CheckoutCleaningChoice.Skip,
            CleaningSupplierOrgId: Guid.NewGuid(),
            CleaningCategory: "cleaning",
            CleaningNotes: "ignored when skipped",
            TouristTaxCollection.CollectedAtProperty,
            PropertyReady: null,
            PropertyNotes: "  "));
        var reopened = await service.StartCheckoutWizardAsync(booking.Id);

        Assert.Equal(CheckoutWizardStep.TouristTax, reopened.CurrentStep);
        Assert.NotNull(reopened.Checkout);
        Assert.True(reopened.Checkout!.DepartureConfirmed);
        Assert.Equal(CheckoutCleaningChoice.Skip, reopened.Checkout.CleaningChoice);
        Assert.Null(reopened.Checkout.CleaningSupplierOrgId);
        Assert.Null(reopened.Checkout.CleaningNotes);
        Assert.Null(reopened.Checkout.PropertyNotes);
        Assert.Equal(TouristTaxCollection.CollectedAtProperty, reopened.TouristTax.Collection);
        Assert.Equal(1, await db.StayCheckouts.CountAsync());
        Assert.Contains(reopened.Steps, s => s.Id == "cleaning" && s.Status == "complete");
        Assert.Contains(reopened.Steps, s => s.Id == "property-ready" && s.Status == "pending");
        Assert.Equal(BookingStatus.CheckedIn, reopened.Booking.Status);
        Assert.Null(reopened.Checkout.CompletedAt);
    }

    [Theory]
    [InlineData(TouristTaxCollection.NotDue, TouristTaxNotDueReason.BeyondMaxNights)]
    [InlineData(TouristTaxCollection.CollectedAtProperty, null)]
    public async Task SaveCheckoutProgress_KeepsTheReasonOnlyOfATaxThatIsNotDue(TouristTaxCollection collection, TouristTaxNotDueReason? expected)
    {
        await using var db = CreateDb($"{nameof(SaveCheckoutProgress_KeepsTheReasonOnlyOfATaxThatIsNotDue)}-{collection}");
        var property = await SeedPropertyAsync(db);
        var guest = new Guest { FirstName = "Anna", LastName = "Neri", Email = $"anna-{Guid.NewGuid():N}@test.com" };
        db.Guests.Add(guest);
        var booking = BuildBooking(property, guest, new DateTime(2026, 9, 24, 0, 0, 0, DateTimeKind.Utc), BookingStatus.CheckedIn);
        db.Bookings.Add(booking);
        await db.SaveChangesAsync();
        var service = CreateService(db, RomeJustAfterMidnight);

        await service.StartCheckoutWizardAsync(booking.Id);
        var saved = await service.SaveCheckoutProgressAsync(booking.Id, new StayCheckoutProgress(
            CheckoutWizardStep.TouristTax, true, null, null, null, null, collection, null, null)
        {
            TouristTaxNotDueReason = TouristTaxNotDueReason.BeyondMaxNights,
        });

        Assert.Equal((collection, expected), (saved.TouristTax.Collection, saved.TouristTax.NotDueReason));
    }

    [Fact]
    public async Task SaveCheckoutProgress_TheDeparture_KeepsTheMomentItWasFirstConfirmed()
    {
        await using var db = CreateDb(nameof(SaveCheckoutProgress_TheDeparture_KeepsTheMomentItWasFirstConfirmed));
        var property = await SeedPropertyAsync(db);
        var guest = new Guest { FirstName = "Anna", LastName = "Neri", Email = $"anna-{Guid.NewGuid():N}@test.com" };
        db.Guests.Add(guest);
        var booking = BuildBooking(property, guest, new DateTime(2026, 9, 24, 0, 0, 0, DateTimeKind.Utc), BookingStatus.CheckedIn);
        db.Bookings.Add(booking);
        await db.SaveChangesAsync();
        await CreateService(db, RomeJustAfterMidnight).StartCheckoutWizardAsync(booking.Id);

        async Task<DateTime?> SaveAsync(DateTimeOffset now, bool confirmed) =>
            (await CreateService(db, new FixedTimeProvider(now)).SaveCheckoutProgressAsync(booking.Id, new StayCheckoutProgress(
                CheckoutWizardStep.StaySummary, confirmed, null, null, null, null, null, null, null))).Checkout.DepartureConfirmedAt;

        var opened = RomeJustAfterMidnight.GetUtcNow();
        var first = opened.AddMinutes(5);
        Assert.Null(await SaveAsync(opened, confirmed: false));
        Assert.Equal(first.UtcDateTime, await SaveAsync(first, confirmed: true));
        Assert.Equal(first.UtcDateTime, await SaveAsync(first.AddMinutes(10), confirmed: true));
        Assert.Null(await SaveAsync(first.AddMinutes(20), confirmed: false));
    }

    [Fact]
    public async Task SaveCheckoutProgress_BeforeTheStart_Throws409()
    {
        await using var db = CreateDb(nameof(SaveCheckoutProgress_BeforeTheStart_Throws409));
        var property = await SeedPropertyAsync(db);
        var guest = new Guest { FirstName = "Anna", LastName = "Neri", Email = $"anna-{Guid.NewGuid():N}@test.com" };
        db.Guests.Add(guest);
        var booking = BuildBooking(property, guest, new DateTime(2026, 9, 24, 0, 0, 0, DateTimeKind.Utc), BookingStatus.CheckedIn);
        db.Bookings.Add(booking);
        await db.SaveChangesAsync();

        var error = await Assert.ThrowsAsync<DomainConflictException>(() => CreateService(db, RomeJustAfterMidnight)
            .SaveCheckoutProgressAsync(booking.Id, new StayCheckoutProgress(
                CheckoutWizardStep.Alloggiati, true, null, null, null, null, null, null, null)));

        Assert.Equal(BookingErrorCodes.CheckoutWizardNotStarted, error.Code);
    }

    [Theory]
    [InlineData(BookingSource.Direct, 12.5, 12.5)]
    [InlineData(BookingSource.Manual, 12.5, 12.5)]
    [InlineData(BookingSource.Airbnb, 12.5, null)]
    [InlineData(BookingSource.Manual, 0, null)]
    public async Task StartCheckoutWizard_TouristTax_ShowsOnlyTheAmountCasaZenRecorded(
        BookingSource source,
        double stored,
        double? expected)
    {
        await using var db = CreateDb($"{nameof(StartCheckoutWizard_TouristTax_ShowsOnlyTheAmountCasaZenRecorded)}-{source}-{stored}");
        var property = await SeedPropertyAsync(db);
        var guest = new Guest { FirstName = "Anna", LastName = "Neri", Email = $"anna-{Guid.NewGuid():N}@test.com" };
        db.Guests.Add(guest);
        var booking = BuildBooking(property, guest, new DateTime(2026, 9, 24, 0, 0, 0, DateTimeKind.Utc), BookingStatus.CheckedIn);
        booking.Source = source;
        booking.TouristTax = (decimal)stored;
        db.Bookings.Add(booking);
        await db.SaveChangesAsync();

        var state = await CreateService(db, RomeJustAfterMidnight).StartCheckoutWizardAsync(booking.Id);

        Assert.Equal((decimal?)expected, state.TouristTax.RecordedAmount);
        Assert.False(state.TouristTax.CollectedWithOnlinePayment);
        Assert.Null(state.TouristTax.Collection);
    }

    [Fact]
    public async Task StartCheckoutWizard_DirectBookingPaidOnline_SaysTheTaxWasCollectedWithThePayment()
    {
        await using var db = CreateDb(nameof(StartCheckoutWizard_DirectBookingPaidOnline_SaysTheTaxWasCollectedWithThePayment));
        var property = await SeedPropertyAsync(db);
        var guest = new Guest { FirstName = "Anna", LastName = "Neri", Email = $"anna-{Guid.NewGuid():N}@test.com" };
        db.Guests.Add(guest);
        var booking = BuildBooking(property, guest, new DateTime(2026, 9, 24, 0, 0, 0, DateTimeKind.Utc), BookingStatus.CheckedIn);
        booking.Source = BookingSource.Direct;
        booking.PaymentOption = PaymentOption.Immediate;
        booking.TouristTax = 8m;
        db.Bookings.Add(booking);
        db.Payments.Add(new Payment
        {
            BookingId = booking.Id,
            OrgId = property.OrgId,
            Amount = 108m,
            Status = PaymentStatus.Completed,
            StripePaymentIntentId = "pi_test",
        });
        await db.SaveChangesAsync();

        var state = await CreateService(db, RomeJustAfterMidnight).StartCheckoutWizardAsync(booking.Id);

        Assert.Equal(8m, state.TouristTax.RecordedAmount);
        Assert.True(state.TouristTax.CollectedWithOnlinePayment);
    }

    [Fact]
    public async Task Summary_TurnoversPending_CountsCheckedOutStaysWhosePropertyIsNotReadyUntilDeclaredOrNextArrival()
    {
        await using var db = CreateDb(nameof(Summary_TurnoversPending_CountsCheckedOutStaysWhosePropertyIsNotReadyUntilDeclaredOrNextArrival));
        var property = await SeedPropertyAsync(db);
        var otherProperty = await SeedPropertyAsync(db, property.OrgId);
        var today = new DateTime(2026, 9, 24, 0, 0, 0, DateTimeKind.Utc);

        Booking Stay(Property of, DateTime checkout, BookingStatus status, bool? declaredReady, bool completed = true)
        {
            var guest = new Guest { FirstName = "Ospite", LastName = Guid.NewGuid().ToString("N")[..6], Email = $"{Guid.NewGuid():N}@test.com", OrgId = of.OrgId };
            db.Guests.Add(guest);
            var booking = BuildBooking(of, guest, checkout, status);
            db.Bookings.Add(booking);
            if (declaredReady is { } ready)
            {
                db.StayCheckouts.Add(new StayCheckout
                {
                    BookingId = booking.Id,
                    OrgId = of.OrgId,
                    CompletedAt = completed ? checkout.AddHours(9) : null,
                    PropertyReady = ready,
                    PropertyReadyAt = ready ? checkout.AddHours(10) : null,
                });
            }

            return booking;
        }

        var notReady = Stay(property, today, BookingStatus.CheckedOut, declaredReady: false);
        Stay(property, today.AddDays(-3), BookingStatus.CheckedOut, declaredReady: true);
        Stay(otherProperty, today.AddDays(-5), BookingStatus.CheckedOut, declaredReady: false);
        var laterStay = Stay(otherProperty, today.AddDays(1), BookingStatus.CheckedIn, declaredReady: null);
        laterStay.CheckInDate = today.AddDays(-2);
        Stay(property, today.AddDays(-10), BookingStatus.CheckedOut, declaredReady: null);
        Stay(property, today, BookingStatus.CheckedIn, declaredReady: false, completed: false);
        await db.SaveChangesAsync();

        var summary = await CreateService(db, RomeJustAfterMidnight).GetSummaryAsync(new HostScope(property.OrgId));

        var item = Assert.Single(summary.TurnoversPending.Items);
        Assert.Equal(1, summary.TurnoversPending.Count);
        Assert.Equal(notReady.Id, item.BookingId);
        Assert.Equal(ComplianceCockpitAction.ConfirmPropertyReady, item.Action);
        Assert.StartsWith("Villa Test · Ospite", item.Label);
    }

    [Fact]
    public async Task CompleteCheckoutWizard_DepartureNotConfirmed_Returns422AndKeepsTheStayOpen()
    {
        await using var db = CreateDb(nameof(CompleteCheckoutWizard_DepartureNotConfirmed_Returns422AndKeepsTheStayOpen));
        var property = await SeedPropertyAsync(db);
        var guest = new Guest { FirstName = "Anna", LastName = "Neri", Email = $"anna-{Guid.NewGuid():N}@test.com" };
        db.Guests.Add(guest);
        var booking = BuildBooking(property, guest, new DateTime(2026, 9, 24, 0, 0, 0, DateTimeKind.Utc), BookingStatus.CheckedIn);
        db.Bookings.Add(booking);
        await db.SaveChangesAsync();

        var error = await Assert.ThrowsAsync<DomainRuleException>(() => CreateService(db, RomeJustAfterMidnight)
            .CompleteCheckoutWizardAsync(booking.Id, property.OwnerId, new CompleteCheckoutWizardInput(false, null, null, null)));

        Assert.Equal(BookingErrorCodes.DepartureNotConfirmed, error.Code);
        Assert.Equal(BookingStatus.CheckedIn, (await db.Bookings.AsNoTracking().SingleAsync(b => b.Id == booking.Id)).Status);
    }

    [Fact]
    public async Task Summary_CheckoutsDue_TodaysDeparturesInRomeConfirmedOrCheckedInAndOpenStays()
    {
        await using var db = CreateDb(nameof(Summary_CheckoutsDue_TodaysDeparturesInRomeConfirmedOrCheckedInAndOpenStays));
        var property = await SeedPropertyAsync(db);
        var todayInRome = new DateTime(2026, 9, 24, 0, 0, 0, DateTimeKind.Utc);

        Booking Stay(DateTime checkout, BookingStatus status)
        {
            var guest = new Guest { FirstName = "Ospite", LastName = status.ToString(), Email = $"{Guid.NewGuid():N}@test.com", OrgId = property.OrgId };
            db.Guests.Add(guest);
            var booking = BuildBooking(property, guest, checkout, status);
            db.Bookings.Add(booking);
            return booking;
        }

        var confirmedToday = Stay(todayInRome, BookingStatus.Confirmed);
        var checkedInToday = Stay(todayInRome, BookingStatus.CheckedIn);
        var checkedInOverdue = Stay(todayInRome.AddDays(-1), BookingStatus.CheckedIn);
        Stay(todayInRome.AddDays(-1), BookingStatus.Confirmed);
        Stay(todayInRome.AddDays(1), BookingStatus.CheckedIn);
        Stay(todayInRome.AddDays(1), BookingStatus.Confirmed);
        Stay(todayInRome, BookingStatus.CheckedOut);
        Stay(todayInRome, BookingStatus.Cancelled);
        await db.SaveChangesAsync();

        var summary = await CreateService(db, RomeJustAfterMidnight).GetSummaryAsync(new HostScope(property.OrgId));

        Assert.Equal(3, summary.CheckoutsDue.Count);
        Assert.Equal(
            new[] { confirmedToday.Id, checkedInToday.Id, checkedInOverdue.Id }.Order(),
            summary.CheckoutsDue.Items.Select(i => i.Id).Order());
    }

    private static async Task<Property> SeedPropertyAsync(
        AppDbContext db,
        Guid? orgId = null,
        string? cinCode = "IT058091C27G5FFZDZ",
        PropertyComplianceStatus complianceStatus = PropertyComplianceStatus.Pending,
        string city = "Rome")
    {
        var org = orgId.HasValue
            ? await db.Orgs.FindAsync(orgId.Value)
            : new OrgEntity { Name = "Org", Slug = $"slug-{Guid.NewGuid():N}" };

        if (org is null)
            throw new InvalidOperationException("Org not found");

        if (!orgId.HasValue)
            db.Orgs.Add(org);

        var property = new Property
        {
            OrgId = org.Id,
            OwnerId = "auth0|owner",
            Name = "Villa Test",
            Address = "Via Roma 1",
            City = city,
            PostalCode = "00100",
            Bedrooms = 2,
            Bathrooms = 1,
            MaxGuests = 4,
            NightlyRate = 100,
            CinCode = cinCode,
            ComplianceStatus = complianceStatus,
            IsActive = true,
        };

        db.Properties.Add(property);
        await db.SaveChangesAsync();
        return property;
    }

    private static async Task<Property> SeedSwissPropertyAsync(AppDbContext db, string? municipality, string? canton)
    {
        if (municipality is not null && canton is not null)
            db.SwissMunicipalities.Add(new SwissMunicipality { MunicipalityCode = municipality, CantonCode = canton, OfficialName = "Comune svizzero" });
        var property = await SeedPropertyAsync(db, cinCode: null, city: "Ascona");
        property.Country = "CH";
        property.Currency = "CHF";
        property.PostalCode = "6612";
        property.SwissMunicipalityCode = municipality;
        await db.SaveChangesAsync();
        return property;
    }

    private static Booking BuildBooking(Property property, Guest guest, DateTime checkout, BookingStatus status) => new()
    {
        Id = Guid.NewGuid(),
        PropertyId = property.Id,
        Property = property,
        OrgId = property.OrgId,
        GuestId = guest.Id,
        Guest = guest,
        CheckInDate = checkout.AddDays(-2),
        CheckOutDate = checkout,
        Status = status,
        NumberOfGuests = 2,
        BasePrice = 100,
        TouristTax = 0,
        TotalPrice = 100,
    };

    private static async Task<Property> SeedFullyCompliantPropertyAsync(
        AppDbContext db,
        Guid? orgId = null,
        bool withTouristTaxRate = true)
    {
        var property = await SeedPropertyAsync(db, orgId, cinCode: "IT058091C27G5FFZDZ");

        if (withTouristTaxRate)
        {
            db.TouristTaxRates.Add(new TouristTaxRate
            {
                City = property.City,
                RegionCode = "LAZ",
                RatePerPersonPerNight = 2m,
                IsActive = true,
                EffectiveFrom = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            });
        }

        db.PropertyDocuments.Add(
            new PropertyDocument
            {
                PropertyId = property.Id,
                FileName = "cin.pdf",
                StorageUrl = "/docs/cin.pdf",
                DocumentType = DocumentType.CinCertificate,
                UploadedBy = property.OwnerId,
            });

        db.PropertySafetyChecklists.Add(SafetyChecklistTestData.CompleteAllElectric(property.Id, property.OrgId));

        await db.SaveChangesAsync();
        return property;
    }
}
