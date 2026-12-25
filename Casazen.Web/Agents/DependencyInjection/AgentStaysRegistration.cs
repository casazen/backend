using Casazen.Core.Agents.Services;
using Casazen.Core.Messages.Contracts;
using Casazen.Infrastructure.Agents;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Infrastructure.Agents.Services.Checks;
using Casazen.Infrastructure.Agents.Tools;
using Casazen.Infrastructure.Messages.Services;

namespace Casazen.Web.Agents.DependencyInjection;

/// <summary>What the agents can do with bookings, changes of stay, guests and the guide of a house.</summary>
public static class AgentStaysRegistration
{
    public static IServiceCollection AddAgentStays(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddAgentTexts(AgentStayTexts.Resources);
        foreach (var skill in AgentStaySkills.All)
            services.AddAgentSkill(skill);

        services.AddScoped<IGuestConversationDesk, GuestConversationDesk>();
        services.AddScoped<GuestHouseFacts>();
        services.AddScoped<NewStayDesk>();
        services.AddScoped<StayChangeDesk>();

        services.AddAgentTool<BookingsListTool>();
        services.AddAgentTool<BookingsQuoteTool>();
        services.AddAgentTool<BookingsCreateTool>();
        services.AddAgentTool<StayCheckChangeTool>();
        services.AddAgentTool<StayOfferChangeTool>();
        services.AddAgentTool<StaySayNotPossibleTool>();
        services.AddAgentTool<GuestReadMessageTool>();
        services.AddAgentTool<GuestHouseInfoTool>();
        services.AddAgentTool<GuestReplyTool>();
        services.AddAgentTool<GuideStatusTool>();
        services.AddAgentTool<GuideSaveSectionTool>();

        services.AddAgentGoalCheck<BookingCreatedCheck>();
        services.AddAgentGoalCheck<GuestAnsweredCheck>();
        services.AddAgentGoalCheck<GuideFinishedCheck>();
        services.AddAgentGoalCheck<StayOfferAnsweredCheck>();
        services.AddAgentGoalCheck<StayUpdatedCheck>();
        return services;
    }
}
