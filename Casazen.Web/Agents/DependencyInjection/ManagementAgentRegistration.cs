using Casazen.Core.Calendar.Contracts;
using Casazen.Core.Owners.Contracts;
using Casazen.Core.Pricing.Contracts;
using Casazen.Infrastructure.Agents;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Infrastructure.Agents.Tools;
using Casazen.Infrastructure.Calendar.Services;
using Casazen.Infrastructure.Owners.Services;
using Casazen.Infrastructure.Pricing.Services;

namespace Casazen.Web.Agents.DependencyInjection;

/// <summary>Prices, accounts of the owners, new houses and e-mail campaigns.</summary>
public static class ManagementAgentRegistration
{
    public static IServiceCollection AddManagementAgent(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddAgentTexts(ManagementAgentTexts.Resources);

        services.AddScoped<IPriceProposalService, PriceProposalService>();
        services.AddAgentTool<PricingProposeTool>();
        services.AddAgentTool<PricingApplyTool>();
        services.AddScoped<ICalendarRuleProposalService, CalendarRuleProposalService>();
        services.AddAgentTool<CalendarOutlookTool>();
        services.AddAgentTool<RevenueStrategyTool>();
        services.AddAgentTool<CalendarProposeRulesTool>();
        services.AddAgentTool<CalendarApplyRulesTool>();
        services.AddAgentTool<PricingStayDiscountsTool>();
        services.AddAgentTool<PricingSetStayDiscountsTool>();

        services.AddScoped<IOwnerPaymentsReportService, OwnerPaymentsReportService>();
        services.AddScoped<AccountingDesk>();
        services.AddAgentTool<OwnersListTool>();
        services.AddAgentTool<OwnerPaymentsTool>();
        services.AddAgentTool<OwnerStatementTool>();
        services.AddAgentTool<OwnerReportTool>();

        services.AddScoped<NewHouseDesk>();
        services.AddAgentTool<PropertiesMissingTool>();
        services.AddAgentTool<PropertiesCreateTool>();
        services.AddAgentTool<PropertiesUpdateTool>();
        services.AddAgentTool<PropertiesSetCinTool>();
        services.AddAgentTool<PropertiesReadDocumentTool>();
        services.AddAgentTool<PropertiesPublishTool>();

        services.AddScoped<MarketingDesk>();
        services.AddAgentTool<MarketingAudiencesTool>();
        services.AddAgentTool<MarketingCampaignsTool>();
        services.AddAgentTool<MarketingPrepareCampaignTool>();
        return services;
    }
}
