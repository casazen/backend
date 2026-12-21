using System.Reflection;
using System.Security.Claims;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Owners.Contracts;
using Casazen.Core.Owners.Services;
using Casazen.Core.Services;
using Casazen.Web.Authorization;
using Casazen.Web.Configuration;
using Casazen.Web.Infrastructure;
using Casazen.Web.Owners.Controllers;
using Casazen.Web.Owners.DTOs;
using Casazen.Web.Resources;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Owners.Controllers;

public class OwnerMonthlyStatementControllersTests
{
    private static readonly Guid OwnerUserId = Guid.NewGuid();
    private static readonly OwnerPortalAccess Access = new(OwnerUserId, []);

    [Fact]
    public void Endpoints_AreBehindTheFlag_TheAgencyOnesNeedTheStatementPermission()
    {
        Assert.Equal([FeatureFlags.OwnerMonthlyStatement], Gates(typeof(OwnerMonthlyStatementsController)));
        Assert.Equal(
            [FeatureFlags.AgencyTier, FeatureFlags.OwnerMonthlyStatement],
            Gates(typeof(OwnerPortalMonthlyStatementsController)).Order(StringComparer.Ordinal));
        Assert.Equal(CasazenPolicies.AgencyStatementView, typeof(OwnerMonthlyStatementsController).GetCustomAttribute<AuthorizeAttribute>()!.Policy);
        Assert.Equal(CasazenPolicies.OwnerPortal, typeof(OwnerPortalMonthlyStatementsController).GetCustomAttribute<AuthorizeAttribute>()!.Policy);
    }

    [Fact]
    public async Task Portal_WithoutAnOwnerClaim_Is401_AndReadsNothing()
    {
        var resolver = new Mock<IOwnerPortalAccessResolver>();
        var statements = new Mock<IOwnerPortalMonthlyStatementService>();
        var controller = WithUser(Portal(resolver.Object, statements.Object), owner: false);

        Assert.IsType<UnauthorizedResult>(await controller.Get("2026-10", CancellationToken.None));
        statements.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Portal_MalformedPeriod_IsRefusedBeforeAnyRead()
    {
        var resolver = new Mock<IOwnerPortalAccessResolver>();
        var statements = new Mock<IOwnerPortalMonthlyStatementService>();
        var controller = WithUser(Portal(resolver.Object, statements.Object));

        await Assert.ThrowsAsync<DomainRuleException>(() => controller.Get("2026-13", CancellationToken.None));
        statements.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Portal_LabelsTheLinesInTheCallersLanguage()
    {
        var resolver = new Mock<IOwnerPortalAccessResolver>();
        resolver.Setup(r => r.ResolveAsync(OwnerUserId, It.IsAny<CancellationToken>())).ReturnsAsync(Access);
        var statement = new OwnerMonthlyStatement(
            Guid.NewGuid(), "TEST Proprietario", 2026, 10, OwnerNetStatus.Estimate, new OwnerMonthlyNights(0, 0, 0, 0m), [], [],
            [new OwnerMonthlyLine(new DateOnly(2026, 10, 28), OwnerMonthlyLineKind.Correction, "EUR", -25m, null, null)], [], [], []);
        var statements = new Mock<IOwnerPortalMonthlyStatementService>();
        statements.Setup(s => s.GetAsync(Access, 2026, 10, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OwnerPortalMonthlyStatements(2026, 10, [new OwnerPortalMonthlyStatement(Guid.NewGuid(), "TEST Agenzia", statement)]));
        var controller = WithUser(Portal(resolver.Object, statements.Object));

        var ok = Assert.IsType<OkObjectResult>(await controller.Get("2026-10", CancellationToken.None));

        var page = Assert.IsType<OwnerPortalMonthlyStatementsDto>(ok.Value);
        Assert.Equal("OwnerMonthlyLineCorrection", Assert.Single(Assert.Single(page.Statements).Statement.OwnerLines).Label);
    }

    private static OwnerPortalMonthlyStatementsController Portal(IOwnerPortalAccessResolver resolver, IOwnerPortalMonthlyStatementService statements)
    {
        var t = new Mock<IStringLocalizer<SharedResources>>();
        t.Setup(l => l[It.IsAny<string>()]).Returns((string key) => new LocalizedString(key, key));
        return new OwnerPortalMonthlyStatementsController(resolver, statements, t.Object, Options.Create(new Auth0Options()));
    }

    private static IEnumerable<string> Gates(MemberInfo member) => member.GetCustomAttributes<FeatureGateAttribute>(inherit: false).Select(g => g.Flag);

    private static T WithUser<T>(T controller, bool owner = true) where T : ControllerBase
    {
        var claims = owner ? new[] { new Claim(OwnerPortalClaims.OwnerId, OwnerUserId.ToString()) } : [];
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuthType")) },
        };
        return controller;
    }
}
