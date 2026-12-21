using System.Reflection;
using Casazen.Core.Options;
using Casazen.Web.SupplierPayments.Controllers;
using Casazen.Web.SupplierPayments.DTOs;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace Casazen.Tests.Unit.SupplierPayments.Controllers;

public class PublicServicePaymentTermsControllerTests
{
    [Fact]
    public void Get_GivesTheConfiguredTimes_AndLetsThemBeCachedBriefly()
    {
        var options = new SupplierPaymentsOptions
        {
            AuthorizationValidityHours = 72,
            GuaranteeWindowHours = 36,
            DisputeSupplierReplyHours = 8,
            DisputeAiReviewHours = 3,
            DisputeDecisionTargetHours = 10,
            DisputeCloseHours = 30,
        };
        var controller = new PublicServicePaymentTermsController(Microsoft.Extensions.Options.Options.Create(options))
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };

        var terms = Assert.IsType<ServicePaymentTermsDto>(Assert.IsType<OkObjectResult>(controller.Get().Result).Value);

        Assert.Equal(72, terms.AuthorizationValidityHours);
        Assert.Equal(36, terms.GuaranteeWindowHours);
        Assert.Equal(8, terms.DisputeSupplierReplyHours);
        Assert.Equal(3, terms.DisputeAiReviewHours);
        Assert.Equal(10, terms.DisputeDecisionTargetHours);
        Assert.Equal(30, terms.DisputeCloseHours);
        Assert.Equal("public, max-age=300", controller.Response.Headers.CacheControl.ToString());
    }

    [Fact]
    public void Get_DefaultTimes_AreTheOnesThePagesFallBackTo()
    {
        var options = new SupplierPaymentsOptions();

        Assert.Equal(
            new[] { 48, 24, 6, 4, 12, 24 },
            new[]
            {
                options.AuthorizationValidityHours, options.GuaranteeWindowHours, options.DisputeSupplierReplyHours,
                options.DisputeAiReviewHours, options.DisputeDecisionTargetHours, options.DisputeCloseHours,
            });
    }

    [Fact]
    public void TheTimes_ArePublic()
    {
        Assert.NotNull(typeof(PublicServicePaymentTermsController).GetCustomAttribute<AllowAnonymousAttribute>());
    }
}
