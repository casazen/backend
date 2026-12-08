using Casazen.Infrastructure.Data;
using Casazen.Web.Infrastructure;
using Casazen.Web.Authorization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Web.Middleware;

public sealed class CommercialAccessMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context, IRequestTenantContext tenant, AppDbContext db)
    {
        var policies = context.GetEndpoint()?.Metadata.GetOrderedMetadata<IAuthorizeData>();
        if (policies?.Any(a => a.Policy == "RequireSupplier") == true)
        {
            await next(context);
            return;
        }
        var hostOperation = policies?.Any(a => a.Policy?.StartsWith("RequireContext:short-rent", StringComparison.Ordinal) == true ||
                      a.Policy?.StartsWith("RequireContext:long-rent", StringComparison.Ordinal) == true) == true;
        var controller = context.GetEndpoint()?.Metadata.GetMetadata<ControllerActionDescriptor>()?.ControllerName;
        var module = policies?.Any(a => a.Policy == CasazenPolicies.Marketing) == true ? "crm" : ModuleForController(controller);
        var action = context.GetEndpoint()?.Metadata.GetMetadata<ControllerActionDescriptor>()?.ActionName;
        if (controller == "Compliance" && action == "GetSummary") module = null;
        if (controller == "ServiceRequests" && (action == "GetById" ||
            string.Equals(context.Request.Query["view"], "supplier", StringComparison.OrdinalIgnoreCase))) module = null;
        if (controller == "SiteConnections" && (action is "List" or "Revoke")) module = null;
        if ((controller == "FiscalDocumentSdi" && action == "Submit") || (controller == "SdiChannel" && action == "Put")) module = Casazen.Core.Services.CommercialAddon.Sdi;
        hostOperation |= controller is "OrgInvitations" or "OrgMembers";
        IDisposable? aiCredit = null;
        try
        {
            if ((hostOperation || module is not null) && context.User.Identity?.IsAuthenticated == true && tenant.OrgId is Guid orgId)
            {
                var org = await db.Orgs.AsNoTracking().FirstOrDefaultAsync(o => o.Id == orgId, context.RequestAborted);
                switch (CommercialAccessRules.Evaluate(org, module))
                {
                    case CommercialAccessDecision.OnboardingRequired:
                        var problem = ApiProblemDetails.Create(
                            context,
                            403,
                            CommercialAccessRules.OnboardingRequiredCode,
                            CommercialAccessRules.OnboardingRequiredMessageKey);
                        context.Response.StatusCode = 403;
                        await context.Response.WriteAsJsonAsync(problem, cancellationToken: context.RequestAborted);
                        return;
                    case CommercialAccessDecision.ModuleRequired:
                        context.Response.StatusCode = 403;
                        await context.Response.WriteAsJsonAsync(new { code = CommercialAccessRules.ModuleRequiredCode, module }, context.RequestAborted);
                        return;
                }
                if (module == Casazen.Core.Services.CommercialAddon.Ai)
                    aiCredit = Casazen.Core.Services.AiCreditScope.Enter(orgId);
            }
            await next(context);
        }
        finally
        {
            aiCredit?.Dispose();
        }
    }
    public static string? ModuleForController(string? controller) => controller switch
    {
        "Ota" or "OtaIntegrations" or "Octorate" or "OctorateMapping" or "OctorateExistingInventory" or "BookingOctorateSync" => "channels",
        "Routines" => Casazen.Core.Services.CommercialAddon.Ai,
        "Verification" => "identification",
        "Compliance" or "ComplianceAutopilot" or "ComplianceArchive" or "ComplianceConnectionHealth" or "OrgComplianceSender" or "PropertyIstatCredentials" or "Alloggiati" or "Istat" or "OctorateComplianceHandoff" => "compliance",
        "Connect" or "OrgDomain" or "OrgSiteDocuments" or "OrgBranding" or "SiteConnections" => "direct-booking",
        "AssistantRules" or "AssistantDrafts" or "AssistantKnowledge" or "AssistantSituations" => Casazen.Core.Services.CommercialAddon.Ai,
        "ServiceRequests" or "ServiceRequestSuppliers" or "ServiceRequestAssist" or "LongRentServiceRequests" => "operations",
        "FiscalDocuments" or "FiscalDocumentSettings" or "FiscalDocumentSdi" or "SdiChannel" or "FiscalDocumentExports" or "OctorateDocuments" or "LongRentFiscal" => "fiscal",
        "PricingAdapter" => "revenue",
        "Crm" or "CrmContacts" or "Campaigns" or "MarketingImport" => "crm",
        _ => null,
    };
}
