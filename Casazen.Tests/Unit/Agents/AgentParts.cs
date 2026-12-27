using System.Globalization;
using Casazen.Core.Agents.Contracts;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Web.Agents.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;

namespace Casazen.Tests.Unit.Agents;

/// <summary>What the parts of the agents registered, read without starting the application: a tool, a control or a file of words added by any of them is seen here.</summary>
internal static class AgentParts
{
    private static readonly ServiceCollection Services = Register();

    public static IReadOnlyList<Type> ToolTypes { get; } =
        [.. Services.Where(service => service.ServiceType == typeof(AgentToolRegistration)).Select(service => ((AgentToolRegistration)service.ImplementationInstance!).ToolType)];

    public static IReadOnlyList<AgentToolDescriptor> Tools { get; } =
        [.. ToolTypes.Select(DescriptorOf).OrderBy(tool => tool.Name, StringComparer.Ordinal).ThenBy(tool => tool.Version)];

    /// <summary>The commercial module each tool belongs to besides the AI one: <c>null</c> for a tool every plan with the agents can use.</summary>
    public static IReadOnlyList<(string Tool, string? Module)> Modules { get; } = [.. ToolTypes.Select(Bare).Select(tool => (((IAgentTool)tool).Descriptor.Name, (tool as IAgentToolModule)?.Module))];

    public static IReadOnlyList<Type> CheckTypes { get; } =
        [.. Services.Where(service => service.ServiceType == typeof(IAgentGoalCheck)).Select(service => service.ImplementationType!)];

    public static IReadOnlyList<string> Checks { get; } = [.. CheckTypes.Select(type => ((IAgentGoalCheck)Bare(type)).Code)];

    public static IReadOnlyList<AgentSkill> Skills { get; } =
        [.. Services.Where(service => service.ServiceType == typeof(AgentSkill)).Select(service => (AgentSkill)service.ImplementationInstance!)];

    public static IReadOnlyList<IAgentBuiltinWork> BuiltinWorks { get; } =
        [.. Services.Where(service => service.ServiceType == typeof(IAgentBuiltinWork)).Select(service => (IAgentBuiltinWork)Bare(service.ImplementationType!))];

    public static IReadOnlyList<IAgentFlowTemplateSource> FlowTemplates { get; } =
        [.. Services.Where(service => service.ServiceType == typeof(IAgentFlowTemplateSource)).Select(service => (IAgentFlowTemplateSource)Bare(service.ImplementationType!))];

    public static IReadOnlyList<AgentTextSource> TextSources { get; } =
        [.. Services.Where(service => service.ServiceType == typeof(AgentTextSource)).Select(service => (AgentTextSource)service.ImplementationInstance!)];

    public static string? Text(string key, string language) =>
        TextSources.Select(source => source.Find(key, CultureInfo.GetCultureInfo(language))).FirstOrDefault(text => text is not null);

    // What a part declares about itself never depends on the services it will use.
    private static AgentToolDescriptor DescriptorOf(Type type) => ((IAgentTool)Bare(type)).Descriptor;

    private static object Bare(Type type)
    {
        var constructor = type.GetConstructors().Single();
        return constructor.Invoke([.. constructor.GetParameters().Select(parameter => parameter.ParameterType.IsValueType ? Activator.CreateInstance(parameter.ParameterType) : null)]);
    }

    private static ServiceCollection Register()
    {
        var services = new ServiceCollection();
        services.AddAgentEngine();
        return services;
    }
}
