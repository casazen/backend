using Casazen.Core.Features;
using Casazen.Core.Authorization;
using Casazen.Core.ServiceRequests;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Casazen.Web.Controllers;
using Casazen.Web.DTOs.ServiceRequests;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.ServiceRequests.Controllers;

public class ServiceRequestWorkProofTemplateTests
{
    private static ServiceRequestsController Controller() => new(
        Mock.Of<IServiceRequestService>(),
        Mock.Of<ISupplierMatchService>(),
        Mock.Of<IHostResourceLookup>(),
        Mock.Of<IAuthorizationService>(),
        Mock.Of<IOrgContextResolver>(),
        Mock.Of<IHostScopeResolver>(),
        Mock.Of<ISupplierOrgContextResolver>(),
        Mock.Of<ISupplierPaymentService>(),
        Mock.Of<IHostServiceRequestReader>(),
        Mock.Of<IServiceDisputeService>(),
        Mock.Of<IFeatureFlags>());

    [Fact]
    public void WorkProofTemplate_KnownCategory_GivesTheDefaultListAndTheLimitsForTheHostPoints()
    {
        var result = Assert.IsType<OkObjectResult>(Controller().WorkProofTemplate(ServiceCategories.Rental).Result);

        var template = Assert.IsType<WorkProofTemplateDto>(result.Value);
        Assert.Equal(WorkProofProfile.Handover, template.ProofKind);
        Assert.Equal(WorkChecklist.TemplateFor(ServiceCategories.Rental), template.Items);
        Assert.Equal(0, template.RequiredBeforePhotos);
        Assert.Equal(2, template.RequiredAfterPhotos);
        Assert.Equal(WorkChecklist.MaxExtras, template.MaxExtras);
        Assert.Equal(WorkChecklist.MaxExtraLength, template.MaxExtraLength);
    }

    [Fact]
    public void WorkProofTemplate_UnknownCategory_IsNotFound() =>
        Assert.IsType<NotFoundResult>(Controller().WorkProofTemplate("unknown").Result);

    [Fact]
    public void WorkProofTemplate_LongRent_GivesTheSameTemplateAsShortStays()
    {
        var longRent = new LongRentServiceRequestsController(null!, null!, null!, null!, null!, null!, null!, null!, null!);

        var template = Assert.IsType<WorkProofTemplateDto>(Assert.IsType<OkObjectResult>(longRent.WorkProofTemplate(ServiceCategories.Breakfast).Result).Value);

        Assert.Equal(WorkProofProfile.Delivery, template.ProofKind);
        Assert.Equal(WorkChecklist.TemplateFor(ServiceCategories.Breakfast), template.Items);
        Assert.Equal(1, template.RequiredAfterPhotos);
        Assert.IsType<NotFoundResult>(longRent.WorkProofTemplate("unknown").Result);
    }
}
