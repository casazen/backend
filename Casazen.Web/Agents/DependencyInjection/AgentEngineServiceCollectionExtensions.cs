using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Options;
using Casazen.Core.Events;
using Casazen.Core.Services;
using Casazen.Infrastructure.Agents.Events;
using Casazen.Infrastructure.Agents.Jobs;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Infrastructure.Agents.Services.Checks;
using Casazen.Infrastructure.Agents.Services.Steps;
using Casazen.Web.Agents.Hubs;
using Casazen.Web.Agents.Mapping;

namespace Casazen.Web.Agents.DependencyInjection;

/// <summary>
/// The engine of the agent flows. The other parts add themselves with <c>AddAgentTool</c>, <c>AddAgentGoalCheck</c>, <c>AddAgentStepExecutor</c> and <c>AddAgentSkill</c>; without them
/// their steps go to a person with a clear reason.
/// </summary>
public static class AgentEngineServiceCollectionExtensions
{
    public static IServiceCollection AddAgentEngine(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddOptions<AgentEngineOptions>().BindConfiguration(AgentEngineOptions.SectionName);

        services.AddScoped<AgentAccess>();
        services.AddScoped<IAgentAccess>(provider => provider.GetRequiredService<AgentAccess>());
        services.AddScoped<IAgentReachReader>(provider => provider.GetRequiredService<AgentAccess>());

        services.AddSingleton<AgentToolIndex>();
        services.AddScoped<IAgentToolCatalog, AgentToolCatalog>();
        services.AddScoped<IAgentGoalCheckCatalog, AgentGoalCheckCatalog>();
        services.AddSingleton<IAgentSkillCatalog, AgentSkillCatalog>();
        services.AddScoped<AgentVocabulary>();
        services.AddScoped<IAgentToolRunner, AgentToolRunner>();
        services.AddScoped<AgentToolScope>();
        services.AddScoped<IAgentToolScope>(provider => provider.GetRequiredService<AgentToolScope>());

        services.AddScoped<IAgentSubjects, AgentSubjects>();
        services.AddScoped<IAgentTokenLedger, AgentTokenLedger>();
        services.AddScoped<IAgentSettingsService, AgentSettingsService>();
        services.AddScoped<AgentBell>();
        services.AddScoped<IAgentFlowOwnership, AgentFlowOwnership>();
        services.AddScoped<IAgentFlowService, AgentFlowService>();
        services.AddScoped<IAgentRunStarter, AgentRunStarter>();
        services.AddScoped<IAgentQuestions, AgentQuestions>();
        services.AddScoped<AgentRunCloser>();
        services.AddScoped<IAgentRunService, AgentRunService>();
        services.AddScoped<IAgentTrialService, AgentTrialService>();
        services.AddScoped<AgentStepDispatcher>();
        services.AddScoped<IAgentRunEngine, AgentRunEngine>();
        services.AddScoped<AgentRunJob>();
        services.AddScoped<AgentSweepJob>();
        services.AddScoped<IEventHandler<DomainEvent>, AgentEventHandler>();
        services.AddScoped<IApprovalOriginAction, AgentRunApprovalAction>();

        services.AddAgentStepExecutor<ConfirmStepExecutor>();
        services.AddAgentStepExecutor<CheckStepExecutor>();
        services.AddScoped<AgentFlowBudget>();
        services.AddScoped<AgentUpkeepBudget>();
        services.AddScoped<AgentStepWays>();
        services.AddAgentStepExecutor<AgentStepExecutor>();
        services.AddAgentAutomation();
        services.AddAgentGoalCheck<BookingConfirmedCheck>();
        services.AddAgentGoalCheck<BookingCheckedInCheck>();
        services.AddAgentGoalCheck<BookingCheckedOutCheck>();
        services.AddAgentCatalog();
        services.AddComplianceAgent();
        services.AddManagementAgent();
        services.AddSupplierPaymentAgent();

        services.AddAgentRoutines();

        services.AddScoped<AgentTexts>();
        services.AddScoped<IAgentTextRenderer>(provider => provider.GetRequiredService<AgentTexts>());
        services.AddScoped<AgentDtoMapper>();
        services.AddSingleton<IAgentRealtimePublisher, SignalRAgentRealtimePublisher>();
        services.AddAgentLearning();
        services.AddAgentObservability();
        services.AddAgentBuilder();
        services.AddAgentImprovement();
        services.AddAgentKnowledge();
        services.AddAgentMcp();
        services.AddAgentPortals();
        return services;
    }
}
