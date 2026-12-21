using System.Security.Claims;
using Casazen.Core.Authorization;
using Casazen.Core.Concordato.Contracts;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.External;
using Casazen.Infrastructure.Services;
using Casazen.Web.Authorization;
using Casazen.Web.Controllers;
using Casazen.Web.Dtos.ConcordatoFacile;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Controllers;

public class ConcordatoFacileControllerTests
{
    private readonly Mock<IConcordatoFacileCheckoutService> _mockCheckoutService = new();
    private readonly Mock<IConcordatoFacileAccessService> _mockAccessService = new();
    private readonly Mock<IConcordatoFacileGiftService> _mockGiftService = new();
    private readonly Mock<IConcordatoFacileLinkService> _mockLinkService = new();
    private readonly Mock<IConcordatoFacilePrivacyService> _mockPrivacyService = new();
    private readonly Mock<IConcordatoFacileStatusCacheService> _mockStatusCacheService = new();
    private readonly Mock<IOrgContextResolver> _mockOrgContextResolver = new();
    private readonly Mock<IAuthorizationService> _mockAuthorizationService = new();
    private readonly Mock<IConcordatoFacileOfferPrice> _mockOfferPrice = new();

    private static readonly Guid TestLeaseId = Guid.NewGuid();
    private static readonly Guid TestOrgId = Guid.NewGuid();
    private const string TestUserId = "auth0|test_user";

    [Fact]
    public async Task GetStatus_UnauthorizedUser_Returns403()
    {
        var controller = CreateController();
        SetUser(controller, TestUserId);

        _mockOrgContextResolver
            .Setup(r => r.GetOrProvisionOrgIdAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(TestOrgId);

        _mockAuthorizationService
            .Setup(a => a.AuthorizeAsync(
                It.IsAny<ClaimsPrincipal>(),
                It.IsAny<object>(),
                CasazenPolicies.LeaseRead))
            .ReturnsAsync(AuthorizationResult.Failed());

        var authorizeAttributes = typeof(ConcordatoFacileController)
            .GetMethod(nameof(ConcordatoFacileController.GetStatus))!
            .GetCustomAttributes(typeof(AuthorizeAttribute), inherit: true);

        var authorizeAttr = Assert.Single(authorizeAttributes.Cast<AuthorizeAttribute>());
        Assert.Equal(CasazenPolicies.LeaseRead, authorizeAttr.Policy);
    }

    [Fact]
    public async Task GetAccess_ConfiguredStripePrice_ReturnsTheOfferPrice()
    {
        var controller = AccessController();
        _mockOfferPrice
            .Setup(p => p.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ConcordatoFacileOfferPrice(12_345, "eur", "inclusive"));

        var result = await controller.GetAccess(TestLeaseId, CancellationToken.None);

        var response = Assert.IsType<AccessResponse>(Assert.IsType<OkObjectResult>(result.Result).Value);
        Assert.NotNull(response.OfferPrice);
        Assert.Equal(12_345, response.OfferPrice.AmountCents);
        Assert.Equal("eur", response.OfferPrice.Currency);
        Assert.Equal("inclusive", response.OfferPrice.TaxBehavior);
    }

    [Fact]
    public async Task GetAccess_NoStripePrice_ReturnsNoOfferPrice()
    {
        var controller = AccessController();
        _mockOfferPrice
            .Setup(p => p.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync((ConcordatoFacileOfferPrice?)null);

        var result = await controller.GetAccess(TestLeaseId, CancellationToken.None);

        var response = Assert.IsType<AccessResponse>(Assert.IsType<OkObjectResult>(result.Result).Value);
        Assert.Null(response.OfferPrice);
        Assert.False(response.HasAccess);
    }

    private ConcordatoFacileController AccessController()
    {
        var controller = CreateController();
        SetUser(controller, TestUserId);
        _mockOrgContextResolver
            .Setup(r => r.GetOrProvisionOrgIdAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(TestOrgId);
        _mockAuthorizationService
            .Setup(a => a.AuthorizeAsync(It.IsAny<ClaimsPrincipal>(), It.IsAny<object?>(), CasazenPolicies.LeaseRead))
            .ReturnsAsync(AuthorizationResult.Success());
        _mockAccessService
            .Setup(a => a.CheckAccessAsync(TestLeaseId, It.IsAny<ClaimsPrincipal>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CfAccessResult(false, CfAccessSource.None, true, false, null, null));
        _mockPrivacyService
            .Setup(p => p.GetStateAsync(TestLeaseId, TestOrgId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(CfPrivacyState.None);
        return controller;
    }

    [Fact]
    public async Task PracticeLookup_OtherOrgLease_Returns404()
    {
        var db = CreateInMemoryDbContext();
        var controller = CreateController(db);
        SetUser(controller, TestUserId);

        var userOrgId = Guid.NewGuid();
        var otherOrgId = Guid.NewGuid();
        var leaseId = Guid.NewGuid();
        var practiceId = "P-1234567890ABCDEF";

        var property = new Property
        {
            Id = Guid.NewGuid(),
            OrgId = otherOrgId,
            Name = "Test Property",
            Address = "Test Address",
            City = "Test City",
            PostalCode = "12345"
        };
        db.Properties.Add(property);

        var lease = new LeaseContract
        {
            Id = leaseId,
            OrgId = otherOrgId,
            PropertyId = property.Id,
            Status = LeaseStatus.Signed,
            FiscalRegime = FiscalRegime.CanoneConcordato,
            StartDate = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            EndDate = new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            MonthlyRent = 1000m
        };
        db.LeaseContracts.Add(lease);
        await db.SaveChangesAsync();

        _mockStatusCacheService
            .Setup(c => c.GetPracticeAsync(practiceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PracticeDto
            {
                PracticeId = practiceId,
                LeaseId = leaseId,
                Status = CfPracticeStatus.InProgress,
                StatusChangedAt = DateTime.UtcNow
            });

        _mockOrgContextResolver
            .Setup(r => r.GetOrProvisionOrgIdAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(userOrgId);

        var result = await controller.LookupPractice(practiceId, CancellationToken.None);

        var objectResult = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(StatusCodes.Status404NotFound, objectResult.StatusCode);
    }

    [Fact]
    public async Task Sync_ALeaseOfAnotherOrgOrNone_Returns404_AndDoesNothing()
    {
        var controller = CreateController();
        SetUser(controller, TestUserId);
        _mockOrgContextResolver.Setup(r => r.GetOrProvisionOrgIdAsync(It.IsAny<CancellationToken>())).ReturnsAsync(TestOrgId);
        var completion = new Mock<IConcordatoFacileCompletionService>();

        var result = await controller.Sync(TestLeaseId, completion.Object, new Mock<IHostResourceLookup>().Object, CancellationToken.None);

        var problem = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(StatusCodes.Status404NotFound, problem.StatusCode);
        completion.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("lease.sign")]
    [InlineData("lease.register")]
    public async Task Sync_WithoutTheRightToSignAndToRegister_Returns403_AndDoesNothing(string deniedPermission)
    {
        var (db, property) = await SeedLeaseAsync();
        var controller = CreateController(db);
        SetUser(controller, TestUserId);
        _mockOrgContextResolver.Setup(r => r.GetOrProvisionOrgIdAsync(It.IsAny<CancellationToken>())).ReturnsAsync(TestOrgId);
        AllowEveryOperationExcept(deniedPermission);
        var completion = new Mock<IConcordatoFacileCompletionService>();

        var result = await controller.Sync(TestLeaseId, completion.Object, LookupOf(property).Object, CancellationToken.None);

        Assert.IsType<ForbidResult>(result.Result);
        completion.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Sync_WithBothRights_RunsTheService_AndSaysWhereTheLeaseStands()
    {
        var (db, property) = await SeedLeaseAsync();
        var controller = CreateController(db);
        SetUser(controller, TestUserId);
        _mockOrgContextResolver.Setup(r => r.GetOrProvisionOrgIdAsync(It.IsAny<CancellationToken>())).ReturnsAsync(TestOrgId);
        AllowEveryOperationExcept(deniedPermission: null);
        var completion = new Mock<IConcordatoFacileCompletionService>();
        completion
            .Setup(c => c.SyncAsync(TestLeaseId, TestOrgId, TestUserId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CfCompletionResult(CfCompletionStates.WaitingForReceipt, LeaseStatus.Signed));

        var result = await controller.Sync(TestLeaseId, completion.Object, LookupOf(property).Object, CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result.Result);
        var body = Assert.IsType<SyncResponse>(ok.Value);
        Assert.Equal("WaitingForReceipt", body.State);
        Assert.Equal("Signed", body.LeaseStatus);
        Assert.Equal("private, no-store", controller.Response.Headers.CacheControl.ToString());
    }

    private static async Task<(AppDbContext Db, Property Property)> SeedLeaseAsync()
    {
        var db = CreateInMemoryDbContext();
        var property = new Property { Id = Guid.NewGuid(), OrgId = TestOrgId, OwnerId = TestUserId, Name = "Casa", City = "Seveso" };
        db.Properties.Add(property);
        db.LeaseContracts.Add(new LeaseContract
        {
            Id = TestLeaseId,
            OrgId = TestOrgId,
            PropertyId = property.Id,
            Status = LeaseStatus.Draft,
            ContractType = LeaseContractType.Concordato,
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return (db, property);
    }

    private static Mock<IHostResourceLookup> LookupOf(Property property)
    {
        var lookup = new Mock<IHostResourceLookup>();
        lookup.Setup(l => l.ForPropertyAsync(property.Id, It.IsAny<CancellationToken>())).ReturnsAsync(HostResource.ForProperty(property));
        return lookup;
    }

    private void AllowEveryOperationExcept(string? deniedPermission)
    {
        _mockAuthorizationService
            .Setup(a => a.AuthorizeAsync(It.IsAny<ClaimsPrincipal>(), It.IsAny<object?>(), It.IsAny<IEnumerable<IAuthorizationRequirement>>()))
            .ReturnsAsync(AuthorizationResult.Success());
        if (deniedPermission is null)
            return;

        _mockAuthorizationService
            .Setup(a => a.AuthorizeAsync(
                It.IsAny<ClaimsPrincipal>(),
                It.IsAny<object?>(),
                It.Is<IEnumerable<IAuthorizationRequirement>>(r => r.OfType<HostOperationRequirement>().Any(o => o.PermissionKey == deniedPermission))))
            .ReturnsAsync(AuthorizationResult.Failed());
    }

    private ConcordatoFacileController CreateController(AppDbContext? db = null)
    {
        var dbContext = db ?? CreateInMemoryDbContext();

        return new ConcordatoFacileController(
            _mockCheckoutService.Object,
            _mockAccessService.Object,
            _mockGiftService.Object,
            _mockLinkService.Object,
            _mockPrivacyService.Object,
            _mockStatusCacheService.Object,
            dbContext,
            _mockOrgContextResolver.Object,
            _mockAuthorizationService.Object,
            _mockOfferPrice.Object);
    }

    private static AppDbContext CreateInMemoryDbContext()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
            .Options;

        return new AppDbContext(options);
    }

    private static void SetUser(ConcordatoFacileController controller, string userId)
    {
        var identity = new ClaimsIdentity(new[] { new Claim("sub", userId) }, "TestAuth");
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(identity),
                RequestServices = new ServiceCollection().AddLogging().AddLocalization().BuildServiceProvider(),
            },
        };
    }
}
