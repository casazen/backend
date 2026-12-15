using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using Casazen.Core.Entities.Enums;
using Casazen.Infrastructure.Data;
using Casazen.Web.Controllers;
using Casazen.Web.Infrastructure;
using Casazen.Core.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Middleware;

/// <summary>
/// S022 (PLG-BE-CONNECT), review fix 1: the commercial module gates only a new connection of a site. An agency of a commercial sign-up without the add-on
/// <c>direct-booking</c> gets 403 <c>commercial_module_required</c> on <c>authorize</c>, but always lists and revokes its connected sites, and the plugin's own
/// disconnection (<c>DELETE api/site/v1/connection</c>) is never gated; with the add-on every console action passes.
/// </summary>
public sealed class CommercialAccessSiteConnectionsTests : IDisposable
{
    private const string Module = "direct-booking";

    private readonly AppDbContext _db = new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task InvokeAsync_AuthorizeWithoutTheModule_Returns403CommercialModuleRequiredAndDoesNotCallNext()
    {
        var orgId = SeedCommercialOrg(paidAddons: []);

        var (context, nextCalled) = await InvokeAsync(typeof(SiteConnectionsController), nameof(SiteConnectionsController.Authorize), orgId);

        Assert.False(nextCalled);
        Assert.Equal(StatusCodes.Status403Forbidden, context.Response.StatusCode);
        var body = await ReadAsync(context);
        Assert.Equal("commercial_module_required", body.GetProperty("code").GetString());
        Assert.Equal(Module, body.GetProperty("module").GetString());
    }

    [Theory]
    [InlineData(typeof(SiteConnectionsController), nameof(SiteConnectionsController.List))]
    [InlineData(typeof(SiteConnectionsController), nameof(SiteConnectionsController.Revoke))]
    [InlineData(typeof(SiteApiController), nameof(SiteApiController.Disconnect))]
    public async Task InvokeAsync_ListRevokeAndThePluginsDisconnectionWithoutTheModule_AreNotBlocked(Type controller, string action)
    {
        var orgId = SeedCommercialOrg(paidAddons: []);

        var (context, nextCalled) = await InvokeAsync(controller, action, orgId);

        Assert.True(nextCalled);
        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
    }

    [Theory]
    [InlineData(nameof(SiteConnectionsController.Authorize))]
    [InlineData(nameof(SiteConnectionsController.List))]
    [InlineData(nameof(SiteConnectionsController.Revoke))]
    public async Task InvokeAsync_WithTheModule_EveryConsoleActionCallsNext(string action)
    {
        var orgId = SeedCommercialOrg(paidAddons: [Module]);

        var (context, nextCalled) = await InvokeAsync(typeof(SiteConnectionsController), action, orgId);

        Assert.True(nextCalled);
        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
    }

    [Theory]
    [InlineData(typeof(AskNavigationController), nameof(AskNavigationController.Resolve))]
    [InlineData(typeof(AskPropertyDraftsController), nameof(AskPropertyDraftsController.Draft))]
    [InlineData(typeof(AskGuideDraftsController), nameof(AskGuideDraftsController.Draft))]
    [InlineData(typeof(AskExtrasDraftsController), nameof(AskExtrasDraftsController.Draft))]
    [InlineData(typeof(PropertyListingTextController), nameof(PropertyListingTextController.Suggest))]
    [InlineData(typeof(RoutinesController), nameof(RoutinesController.List))]
    [InlineData(typeof(AssistantDraftsController), nameof(AssistantDraftsController.Draft))]
    [InlineData(typeof(AssistantRulesController), nameof(AssistantRulesController.Get))]
    public async Task AiFeatures_RequireTheUnifiedAddon(Type controller, string action)
    {
        var orgId = SeedCommercialOrg(paidAddons: []);
        var (context, nextCalled) = await InvokeAsync(controller, action, orgId);

        Assert.False(nextCalled);
        Assert.Equal(StatusCodes.Status403Forbidden, context.Response.StatusCode);
        Assert.Equal("ai", (await ReadAsync(context)).GetProperty("module").GetString());
    }

    [Theory]
    [InlineData(typeof(GuestPortalAutoReplySettingsController), nameof(GuestPortalAutoReplySettingsController.Set), "ai")]
    [InlineData(typeof(ReviewDraftsController), nameof(ReviewDraftsController.Draft), "ai")]
    [InlineData(typeof(FiscalDelegationController), nameof(FiscalDelegationController.Put), "sdi")]
    [InlineData(typeof(WorkspaceSdiController), nameof(WorkspaceSdiController.Activate), "sdi")]
    [InlineData(typeof(FiscalDocumentSdiController), nameof(FiscalDocumentSdiController.Declare), "sdi")]
    [InlineData(typeof(FiscalDocumentSdiController), nameof(FiscalDocumentSdiController.Get), "sdi")]
    [InlineData(typeof(FiscalDocumentSdiController), nameof(FiscalDocumentSdiController.Submit), "sdi")]
    [InlineData(typeof(OtaReviewsController), nameof(OtaReviewsController.Reply), "channels")]
    [InlineData(typeof(BookingReviewsController), nameof(BookingReviewsController.Refresh), "channels")]
    [InlineData(typeof(DirectPortalRoutesController), nameof(DirectPortalRoutesController.Activate), "compliance")]
    [InlineData(typeof(Ross1000Controller), nameof(Ross1000Controller.Send), "compliance")]
    [InlineData(typeof(HostGuestSupplierOrdersController), nameof(HostGuestSupplierOrdersController.List), "operations")]
    [InlineData(typeof(PropertyActivationServicesController), nameof(PropertyActivationServicesController.RequestHelp), "compliance")]
    [InlineData(typeof(PropertyActivationServicesController), nameof(PropertyActivationServicesController.Select), "channels")]
    public async Task PaidAction_RequiresItsModule(Type controller, string action, string module)
    {
        var (context, nextCalled) = await InvokeAsync(controller, action, SeedCommercialOrg([]));

        Assert.False(nextCalled);
        Assert.Equal(module, (await ReadAsync(context)).GetProperty("module").GetString());
    }

    [Fact]
    public async Task SuspendedWorkspace_CanDiscoverAddons_ButCannotReadApprovalQueue()
    {
        var id = SeedCommercialOrg(["crm"]);
        var org = await _db.Orgs.SingleAsync(o => o.Id == id);
        org.SubscriptionStatus = SubscriptionStatus.Canceled;
        await _db.SaveChangesAsync();

        var (_, catalogAllowed) = await InvokeAsync(typeof(OrgAddonsController), nameof(OrgAddonsController.List), id);
        var (context, queueAllowed) = await InvokeAsync(typeof(ApprovalQueueController), nameof(ApprovalQueueController.GetPendingItems), id);

        Assert.True(catalogAllowed);
        Assert.False(queueAllowed);
        Assert.Equal(403, context.Response.StatusCode);
    }

    [Theory]
    [InlineData(typeof(BillingSetupController), nameof(BillingSetupController.Get))]
    [InlineData(typeof(SdiChannelController), nameof(SdiChannelController.Get))]
    [InlineData(typeof(FiscalDocumentsController), nameof(FiscalDocumentsController.Xml))]
    [InlineData(typeof(FiscalDocumentSettingsController), nameof(FiscalDocumentSettingsController.GetSettings))]
    [InlineData(typeof(FiscalDocumentExportsController), nameof(FiscalDocumentExportsController.Export))]
    public async Task PaidStarterCanUseManualFiscalDocuments(Type controller, string action)
    {
        var (_, nextCalled) = await InvokeAsync(controller, action, SeedCommercialOrg([]));

        Assert.True(nextCalled);
    }

    [Fact]
    public async Task PaidStarter_FiscalSetup_DoesNotOpenThePaidDocumentsFlow()
    {
        var orgId = SeedCommercialOrg([]);
        var (_, allowed) = await InvokeAsync(typeof(OnboardingPlanController), nameof(OnboardingPlanController.Resume),
            orgId, new Dictionary<string, object?> { ["key"] = "fiscalDocuments" });
        var (context, documents) = await InvokeAsync(typeof(OnboardingFlowsController), nameof(OnboardingFlowsController.ListProperties),
            orgId, new Dictionary<string, object?> { ["flow"] = "Documents" });
        Assert.True(allowed);
        Assert.False(documents);
        Assert.Equal("fiscal", (await ReadAsync(context)).GetProperty("module").GetString());
    }

    private Guid SeedCommercialOrg(string[] paidAddons)
    {
        var org = new OrgEntity
        {
            PlanTier = paidAddons.Length == 0 ? PlanTier.Starter : PlanTier.Pro,
            Name = "Quokka360",
            DisplayName = "Quokka360",
            Slug = "quokka-" + Guid.NewGuid().ToString("N")[..8],
            ContactEmail = "info@quokka.example",
            CommercialSignupJson = "{}",
            CommercialPaymentConfirmed = true,
            SubscriptionStatus = SubscriptionStatus.Active,
            CommercialPaidAddonsJson = JsonSerializer.Serialize(paidAddons),
        };
        _db.Orgs.Add(org);
        _db.SaveChanges();
        return org.Id;
    }

    private async Task<(DefaultHttpContext Context, bool NextCalled)> InvokeAsync(Type controller, string action, Guid orgId,
        IDictionary<string, object?>? arguments = null)
    {
        var method = controller.GetMethod(action, BindingFlags.Public | BindingFlags.Instance)!;
        var descriptor = new ControllerActionDescriptor
        {
            ControllerName = controller.Name[..^"Controller".Length],
            ActionName = method.Name,
            ControllerTypeInfo = controller.GetTypeInfo(),
            MethodInfo = method,
        };
        var metadata = controller.GetCustomAttributes(inherit: true).Concat(method.GetCustomAttributes(inherit: true)).Append(descriptor);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddLocalization();
        var context = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
        context.SetEndpoint(new Endpoint(_ => Task.CompletedTask, new EndpointMetadataCollection(metadata), method.Name));
        context.Response.Body = new MemoryStream();
        context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "auth0|billing-admin")], "Test"));

        var tenant = new Mock<IRequestTenantContext>();
        tenant.SetupGet(t => t.OrgId).Returns(orgId);

        return await ExerciseAsync(context, descriptor, tenant.Object, _db, arguments);
    }

    internal static async Task<(DefaultHttpContext Context, bool NextCalled)> ExerciseAsync(
        DefaultHttpContext context, ControllerActionDescriptor descriptor, IRequestTenantContext tenant, AppDbContext db,
        IDictionary<string, object?>? arguments = null)
    {
        var nextCalled = false;
        var actionContext = new ActionContext(context, new RouteData(), descriptor, new ModelStateDictionary());
        var filters = new List<IFilterMetadata>();
        var controller = new object();
        var executing = new ActionExecutingContext(actionContext, filters, arguments ?? new Dictionary<string, object?>(), controller);
        var filter = new CommercialAccessFilter(tenant, db, CommercialTestWorkspace.Configuration, Mock.Of<IHostScopeResolver>());
        await filter.OnActionExecutionAsync(executing, () =>
        {
            nextCalled = true;
            return Task.FromResult(new ActionExecutedContext(actionContext, filters, controller));
        });
        if (executing.Result is ObjectResult denied)
        {
            context.Response.StatusCode = denied.StatusCode!.Value;
            await context.Response.WriteAsJsonAsync((ProblemDetails)denied.Value!);
        }
        return (context, nextCalled);
    }

    private static async Task<JsonElement> ReadAsync(HttpContext context)
    {
        context.Response.Body.Position = 0;
        var body = await new StreamReader(context.Response.Body).ReadToEndAsync();
        using var json = JsonDocument.Parse(body);
        return json.RootElement.Clone();
    }
}
