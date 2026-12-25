using Casazen.Core.Agents.Contracts;
using Casazen.Infrastructure.Agents;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Infrastructure.Agents.Services.Checks;
using Casazen.Infrastructure.Agents.Tools;

namespace Casazen.Web.Agents.DependencyInjection;

public static class SupplierPaymentAgentRegistration
{
    public static IServiceCollection AddSupplierPaymentAgent(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddAgentTexts(SupplierPaymentAgentTexts.Resources);
        services.AddScoped<SupplierPaymentJobs>();
        services.AddAgentTool<SupplierPaymentPrepareTool>();
        services.AddAgentGoalCheck<SupplierWorkCheck>();
        services.AddScoped<IAgentBuiltinWork, SupplierPaymentWork>();
        services.AddSingleton<IAgentFlowTemplateSource, PaySupplierAfterCheckFlow>();
        return services;
    }
}
