using System.Reflection;
using Casazen.Web.Authorization;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace Casazen.Tests.Unit.Architecture;

public class SupplierDelegableRoutesArchitectureTests
{
    // The routes an agency admin may call for its trusted supplier: services, agenda, and the agency's own requests. Anything added
    // here widens what an agency sees of another company, so it is a decision, not a refactoring.
    private static readonly string[] Expected =
    [
        "ServiceRequestsController.Take",
        "ServiceRequestsController.Start",
        "ServiceRequestsController.MarkChecklistItem",
        "ServiceRequestsController.UploadPhotos",
        "ServiceRequestsController.Complete",
        "SupplierAgendaController.*",
        "SupplierProfileController.GetAvailability",
        "SupplierProfileController.GetInbox",
        "SupplierProfileController.GetInboxItem",
        "SupplierProfileController.UpdateAvailability",
        "SupplierRequestsController.AcceptMany",
        "SupplierServicesController.*",
    ];

    [Theory]
    [InlineData("Start")]
    [InlineData("UploadPhotos")]
    [InlineData("MarkChecklistItem")]
    [InlineData("Complete")]
    public void WorkProofRoutes_RequireAgencyOwnership(string action)
    {
        var route = typeof(Casazen.Web.Controllers.ServiceRequestsController).GetMethod(action);
        Assert.True(route?.GetCustomAttribute<SupplierDelegableAttribute>()?.AgencyRequest);
    }

    [Fact]
    public void DelegableRoutes_AreExactlyTheAllowlist()
    {
        var controllers = typeof(SupplierDelegableAttribute).Assembly.GetTypes()
            .Where(type => typeof(ControllerBase).IsAssignableFrom(type) && !type.IsAbstract);

        var delegable = new List<string>();
        foreach (var controller in controllers)
        {
            if (controller.GetCustomAttribute<SupplierDelegableAttribute>() is not null)
                delegable.Add($"{controller.Name}.*");
            delegable.AddRange(controller.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)
                .Where(method => method.GetCustomAttribute<SupplierDelegableAttribute>() is not null)
                .Select(method => $"{controller.Name}.{method.Name}"));
        }

        Assert.Equal(Expected.Order(StringComparer.Ordinal), delegable.Order(StringComparer.Ordinal));
    }
}
