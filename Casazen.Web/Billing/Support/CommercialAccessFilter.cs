using Casazen.Core.Authorization;
using Casazen.Core.Services;
using Casazen.Core.Entities.Enums;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Casazen.Web.Authorization;
using Casazen.Web.Controllers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Web.Infrastructure;

/// <summary>Checks the requesting workspace after authorization, using the same bound arguments the action will receive.</summary>
public sealed class CommercialAccessFilter(
    IRequestTenantContext tenant, AppDbContext db, IConfiguration config, IHostScopeResolver scopes,
    WorkspaceSdiBillingService? workspaceSdi = null) : IAsyncActionFilter
{
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var http = context.HttpContext;
        var endpoint = http.GetEndpoint();
        if (http.User.Identity?.IsAuthenticated != true || endpoint?.Metadata.GetMetadata<IAllowAnonymous>() is not null ||
            context.ActionDescriptor is not ControllerActionDescriptor action)
        {
            await next();
            return;
        }

        var policies = endpoint?.Metadata.GetOrderedMetadata<IAuthorizeData>().Select(a => a.Policy).ToArray() ?? [];
        var controller = action.ControllerName;
        var name = action.ActionName;
        if (policies.Contains(CasazenPolicies.Supplier) || IsBillingOrAccount(controller, name) ||
            controller == "FiscalDelegation" && name == "Put" &&
            context.ActionArguments.TryGetValue("request", out var delegation) && delegation is SetFiscalDelegationRequest { Delegated: false })
        {
            await next();
            return;
        }

        var modules = CommercialEndpointModules.Required(controller, name, context.ActionArguments).ToArray();
        var hostOperation = modules.Length != 0 || policies.Any(IsHostPolicy) ||
            controller is "OrgMembers" or "OrgInvitations" or "Search" or "Activities" or "Alerts" or "WizardDrafts" or "OrgRoles" ||
            controller == "AskNavigation" && tenant.OrgId.HasValue;
        if (!hostOperation)
        {
            await next();
            return;
        }

        var orgId = tenant.OrgId;
        var access = orgId is { } workspaceId
            ? await CommercialModuleAccess.ResolveAsync(db, workspaceId, config, http.RequestAborted)
            : CommercialEntitlements.Resolve(null, config);
        if (modules.Contains(CommercialAddon.Sdi) && CommercialPricing.SeparateSdi(config))
        {
            // Users may switch back to their own provider even when their contract has ended.
            if (controller == "SdiChannel" && name == "Put") modules = [CommercialAddon.Fiscal];
            else if (orgId != null && workspaceSdi != null)
                access = await workspaceSdi.WithSdiAsync(access, orgId.Value, http.RequestAborted);
        }
        http.Features.Set(access);

        if (policies.Contains(CasazenPolicies.Marketing))
        {
            var directPublishing = controller == "MarketingSocial" || controller == "MarketingStudio" &&
                name is ("CreateSocialPost" or "Assets" or "Asset" or "Approve" or "Dismiss" or "Media" or
                    "UpdateContent" or "Revisions" or "Restore");
            modules = [.. modules, directPublishing && access.Modules.Contains("social") ? "social" : "crm"];
        }

        // The same URL also serves suppliers. Each action checks its linked supplier before falling back to its host scope.
        if (controller == "Search" || controller == "ServiceRequests" && name is ("GetById" or "GetPhoto" or "Cancel"))
        {
            await next();
            return;
        }

        if (access.Active && (controller is "ApprovalQueue" or "OnboardingPanelSteps" || controller == "PropertyActivationAccounts" && name == "Run") &&
            context.ActionArguments.TryGetValue("id", out var value) && value is Guid itemId && orgId.HasValue &&
            await scopes.ResolveHostScopeAsync(http.User, orgId.Value, http.RequestAborted) is { } scope)
            modules = await ModulesForItemAsync(controller, scope, itemId, http, http.RequestAborted);

        // Listing translations and descriptions are shared by the booking site and channel publication.
        if (controller == "PropertySiteProfile" && name is ("Get" or "Put") && access.Modules.Contains("channels"))
            modules = [];
        if (Denied(http, modules) is { } denial)
        {
            context.Result = denial;
            return;
        }

        using var credit = modules.Contains(CommercialAddon.Ai) && orgId is Guid aiOrg ? AiCreditScope.Enter(aiOrg) : null;
        await next();
    }

    // Only read module information inside the same property scope as the target controller.
    private async Task<string[]> ModulesForItemAsync(string controller, HostScope scope, Guid itemId, HttpContext http, CancellationToken ct)
    {
        if (controller == "ApprovalQueue")
        {
            var item = await db.ApprovalQueueItems.AsNoTracking().Where(i => i.OrgId == scope.OrgId && i.Id == itemId)
                .InScope(scope, db.Properties).Select(i => new { i.ItemType, i.ThreadKey }).FirstOrDefaultAsync(ct);
            return item is null ? [] : CommercialEndpointModules.ApprovalModules(item.ItemType, item.ThreadKey).ToArray();
        }

        if (controller == "PropertyActivationAccounts")
        {
            var service = await http.RequestServices.GetRequiredService<PropertyActivationAccounts>().ServiceAsync(scope, itemId, ct);
            return [CommercialEndpointModules.ActivationModule(service)];
        }

        var properties = db.Properties.Where(p => p.OrgId == scope.OrgId).InScope(scope).Select(p => p.Id);
        var kind = await db.OnboardingPanelSteps.AsNoTracking().Where(s => s.OrgId == scope.OrgId && s.Id == itemId)
            .Where(s => s.PropertyId == null ? scope.IsOrgWide : properties.Contains(s.PropertyId.Value))
            .Select(s => (PanelStepKind?)s.Kind).SingleOrDefaultAsync(ct);
        return kind.HasValue ? [CommercialEndpointModules.PanelModule(kind.Value)] : [];
    }

    internal static ObjectResult? Denied(HttpContext context, params string[] modules)
    {
        var access = context.Features.Get<CommercialEntitlements>();
        var missing = modules.FirstOrDefault(m => access?.Modules.Contains(m) != true);
        if (access?.Active == true && missing is null)
            return null;
        var problem = access?.Active != true
            ? ApiProblemDetails.Create(context, 403, PlanProblemCodes.SubscriptionRequired, "WorkspaceSubscriptionRequired")
            : ApiProblemDetails.Create(context, 403, "commercial_module_required", "WorkspaceModuleRequired");
        if (access?.Active == true)
            problem.Extensions["module"] = missing;
        return new ObjectResult(problem) { StatusCode = 403 };
    }

    private static bool IsHostPolicy(string? policy) => policy is not null &&
        (policy is CasazenPolicies.OrgBillingAdmin or CasazenPolicies.ApprovalQueueAccess || policy.StartsWith(CasazenPolicies.ContextPolicyPrefix, StringComparison.Ordinal) ||
         CasazenPolicies.AgencyPolicies.Contains(policy));

    // Signup, plan purchase/recovery and the organization's statutory data export must remain reachable.
    private static bool IsBillingOrAccount(string controller, string action) =>
        controller == "SiteConnections" && action is ("Revoke" or "List") ||
        controller == "OrgAddons" && action == "List" ||
        controller == "FiscalDelegation" && action == "Get" ||
        controller is "Billing" or "FiscalAddon" or "WorkspaceSdiModule" or "CommercialCatalog" or "Users" or "Gdpr" ||
        controller == "Orgs" && action is "GetMyEntitlement" or "UpdateMyPlan";
}
