using Casazen.Core.Agents.Contracts;
using Casazen.Core.Regulatory.Contracts;
using Casazen.Infrastructure.Agents;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Infrastructure.Agents.Services.Checks;
using Casazen.Infrastructure.Agents.Services.Portals;
using Casazen.Infrastructure.Agents.Services.Steps;
using Casazen.Infrastructure.Agents.Tools;
using Casazen.Infrastructure.Regulatory.Services;

namespace Casazen.Web.Agents.DependencyInjection;

public static class ComplianceAgentRegistration
{
    public static IServiceCollection AddComplianceAgent(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddAgentTexts(ComplianceAgentTexts.Resources);
        services.AddScoped<ComplianceDesk>();
        services.AddAgentTool<ComplianceExpectedTool>();
        services.AddAgentTool<AlloggiatiReceiptFetchTool>();
        services.AddAgentTool<IstatOutcomeFetchTool>();
        services.AddAgentTool<ComplianceProofAttachTool>();
        services.AddAgentTool<ComplianceReconcileTool>();
        services.AddAgentGoalCheck<ComplianceProvenCheck>();
        services.AddAgentGoalCheck<ComplianceAccountedCheck>();
        services.AddSingleton<IAgentFlowTemplateSource, ReceiptsAndSubmissions>();

        services.AddScoped<IIstatSite, IstatPortalSite>();
        services.AddScoped<IIstatMonths, IstatMonthService>();
        services.AddScoped<IIstatMonthReport, IstatMonthReport>();
        services.AddAgentTool<IstatMonthRoutesTool>();
        services.AddAgentTool<IstatMonthSendTool>();
        services.AddAgentTool<IstatReceiptFetchTool>();
        services.AddAgentTool<IstatMonthHandOverTool>();
        services.AddAgentGoalCheck<IstatMonthAccountedCheck>();
        services.AddScoped<IAgentStepTargets, BuiltinStepTargets>();
        services.AddScoped<IAgentBuiltinWork, IstatMonthJob>();
        services.AddSingleton<IAgentFlowTemplateSource, IstatMonthFlow>();
        return services;
    }
}
