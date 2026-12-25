using Casazen.Core.Agents.Contracts;
using Casazen.Infrastructure.Agents;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Infrastructure.Agents.Services.Checks;
using Casazen.Infrastructure.Agents.Tools;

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
        return services;
    }
}
