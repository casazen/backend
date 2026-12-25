using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Services;
using Casazen.Core.Cleaning.Contracts;
using Casazen.Infrastructure.Agents;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Infrastructure.Agents.Services.Checks;
using Casazen.Infrastructure.Agents.Tools;
using Casazen.Infrastructure.Cleaning.Services;

namespace Casazen.Web.Agents.DependencyInjection;

/// <summary>
/// What the agents can do with CasaZen. A new tool is a line here (or in the registration of its own part) and its words: the tests ask for the rest, the endpoint it stands for and its
/// published fingerprint.
/// </summary>
public static class AgentCatalogRegistration
{
    public static IServiceCollection AddAgentCatalog(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddAgentTexts(AgentCatalogTexts.Resources);
        services.AddScoped<IAgentToolReleases, AgentToolReleases>();
        services.AddSingleton<IAgentSpecialists, AgentSpecialists>();
        services.AddSingleton<IAgentFlowTemplates, AgentFlowTemplates>();
        foreach (var skill in AgentSkills.All)
            services.AddAgentSkill(skill);

        services.AddScoped<AgentToolReach>();
        services.AddAgentTool<BookingsSearchTool>();
        services.AddAgentTool<BookingsArrivalsTool>();
        services.AddAgentTool<BookingsGetTool>();
        services.AddAgentTool<GuestRequestsTool>();
        services.AddAgentTool<PropertiesListTool>();
        services.AddAgentTool<PropertiesGetTool>();
        services.AddAgentTool<CalendarAvailabilityTool>();
        services.AddAgentTool<SupplierRequestsTool>();
        services.AddAgentTool<ActivitiesListTool>();

        services.AddScoped<ICleaningCaseReader, CleaningCaseReader>();
        services.AddScoped<ICleaningProofReminder, CleaningProofReminder>();
        services.AddScoped<IHouseNoticeSender, HouseNoticeSender>();
        services.AddScoped<AgentCaseLog>();
        services.AddScoped<CleaningDesk>();
        services.AddScoped<AgentSupplierNames>();
        services.AddAgentTool<CleaningFindWindowTool>();
        services.AddAgentTool<CleaningStatusTool>();
        services.AddAgentTool<CleaningProofTool>();
        services.AddAgentTool<CleaningMoveTool>();
        services.AddAgentTool<CleaningAskProofTool>();
        services.AddAgentTool<SupplierRequestTool>();
        services.AddAgentTool<SupplierRemindTool>();
        services.AddAgentTool<SupplierReplaceTool>();
        services.AddAgentTool<SupplierAcceptOfferTool>();
        services.AddAgentTool<SupplierDeclineOfferTool>();
        services.AddAgentTool<GuestHouseNoticeTool>();

        services.AddAgentGoalCheck<CleaningAcceptedCheck>();
        services.AddAgentGoalCheck<CleaningCompletedCheck>();
        services.AddAgentGoalCheck<CleaningPhotosPresentCheck>();
        services.AddAgentGoalCheck<CleaningAtRiskCheck>();
        services.AddAgentGoalCheck<CleaningPhotosMissingCheck>();
        services.AddAgentGoalCheck<GuestsInformedCheck>();

        services.AddAgentStays();
        return services;
    }
}
