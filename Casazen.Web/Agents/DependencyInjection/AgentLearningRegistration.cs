using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Options;
using Casazen.Infrastructure.Agents.Jobs;
using Casazen.Infrastructure.Agents.Services.Memory;
using Casazen.Infrastructure.Agents.Services.Suggestions;
using Casazen.Web.Agents.Hubs;
using Hangfire;

namespace Casazen.Web.Agents.DependencyInjection;

/// <summary>The memory of the agents, the register of the repeated actions and the suggestions that come from it.</summary>
public static class AgentLearningRegistration
{
    public static IServiceCollection AddAgentLearning(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddOptions<AgentMemoryOptions>().BindConfiguration(AgentMemoryOptions.SectionName);
        services.AddOptions<AutomationSuggestionOptions>().BindConfiguration(AutomationSuggestionOptions.SectionName);

        services.AddScoped<AgentMemorySubjects>();
        services.AddScoped<AgentMemorySettings>();
        services.AddScoped<IAgentMemory, AgentMemoryService>();
        services.AddScoped<IAgentMemoryRequests, AgentMemoryRequests>();
        services.AddScoped<IAgentMemberDataEraser, AgentMemberDataEraser>();
        services.AddScoped<GuestRequestCounter>();
        services.AddScoped<AgentHabitObserver>();

        // Asked for only when there is something to schedule: every database context would otherwise bring the client of the jobs with it.
        services.AddScoped<Func<IBackgroundJobClient?>>(provider => provider.GetService<IBackgroundJobClient>);
        services.AddScoped<OperatorActionWriter>();
        services.AddScoped<OperatorActionInterceptor>();
        services.AddScoped<IOperatorActionLog, OperatorActionLog>();
        services.AddScoped<AutomationCoverage>();
        services.AddScoped<IAutomationSuggestions, AutomationSuggestionService>();
        services.AddSingleton<IAgentSuggestionPublisher, SignalRAgentSuggestionPublisher>();

        services.AddScoped<AutomationSuggestionJob>();
        services.AddScoped<AgentLearningJob>();
        services.AddScoped<AgentLearningRetentionJob>();
        return services;
    }
}
