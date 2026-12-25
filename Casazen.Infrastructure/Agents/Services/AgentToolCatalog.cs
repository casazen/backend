using Casazen.Core.Agents.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace Casazen.Infrastructure.Agents.Services;

public sealed record AgentToolRegistration(Type ToolType);

public static class AgentToolRegistrationExtensions
{
    public static IServiceCollection AddAgentTool<TTool>(this IServiceCollection services)
        where TTool : class, IAgentTool
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddScoped<TTool>();
        services.AddSingleton(new AgentToolRegistration(typeof(TTool)));
        return services;
    }

    public static IServiceCollection AddAgentGoalCheck<TCheck>(this IServiceCollection services)
        where TCheck : class, IAgentGoalCheck
    {
        ArgumentNullException.ThrowIfNull(services);
        return services.AddScoped<IAgentGoalCheck, TCheck>();
    }

    public static IServiceCollection AddAgentStepExecutor<TExecutor>(this IServiceCollection services)
        where TExecutor : class, IAgentStepExecutor
    {
        ArgumentNullException.ThrowIfNull(services);
        return services.AddScoped<IAgentStepExecutor, TExecutor>();
    }

    public static IServiceCollection AddAgentSkill(this IServiceCollection services, AgentSkill skill)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(skill);
        return services.AddSingleton(skill);
    }
}

/// <summary>What the tools declare never changes while the application runs: read once, so listing them does not build every tool at each step.</summary>
public sealed class AgentToolIndex(IEnumerable<AgentToolRegistration> registrations)
{
    private readonly Lock _gate = new();
    private IReadOnlyList<(AgentToolDescriptor Descriptor, Type Type)>? _tools;

    public IReadOnlyList<(AgentToolDescriptor Descriptor, Type Type)> Tools(IServiceProvider services)
    {
        if (_tools is { } known)
            return known;

        lock (_gate)
            return _tools ??= Read(services);
    }

    private IReadOnlyList<(AgentToolDescriptor Descriptor, Type Type)> Read(IServiceProvider services)
    {
        var tools = registrations
            .Select(registration => (((IAgentTool)services.GetRequiredService(registration.ToolType)).Descriptor, registration.ToolType))
            .OrderBy(tool => tool.Descriptor.Name, StringComparer.Ordinal)
            .ThenBy(tool => tool.Descriptor.Version)
            .ToList();
        if (tools.GroupBy(tool => (tool.Descriptor.Name, tool.Descriptor.Version)).FirstOrDefault(group => group.Count() > 1) is { } twice)
            throw new InvalidOperationException($"Two agent tools are called {twice.Key.Name} version {twice.Key.Version}.");
        return tools;
    }
}

public sealed class AgentToolCatalog(AgentToolIndex index, IServiceProvider services) : IAgentToolCatalog
{
    // The last version of each tool: the older ones stay reachable by number for the flows not adapted yet.
    public IReadOnlyList<AgentToolDescriptor> All =>
        index.Tools(services).Select(tool => tool.Descriptor).GroupBy(tool => tool.Name, StringComparer.Ordinal).Select(versions => versions.Last()).ToList();

    public IAgentTool? Find(string name, int? version = null)
    {
        var type = index.Tools(services)
            .LastOrDefault(tool => string.Equals(tool.Descriptor.Name, name, StringComparison.Ordinal) && (version is null || tool.Descriptor.Version == version)).Type;
        return type is null ? null : (IAgentTool)services.GetRequiredService(type);
    }
}

public sealed class AgentGoalCheckCatalog(IEnumerable<IAgentGoalCheck> checks) : IAgentGoalCheckCatalog
{
    private readonly Dictionary<string, IAgentGoalCheck> _checks = checks.ToDictionary(check => check.Code, StringComparer.Ordinal);

    public IReadOnlyCollection<string> Codes => _checks.Keys;

    public IAgentGoalCheck? Find(string code) => _checks.GetValueOrDefault(code);
}

public sealed class AgentSkillCatalog(IEnumerable<AgentSkill> skills) : IAgentSkillCatalog
{
    private readonly Dictionary<string, AgentSkill> _skills = skills.ToDictionary(skill => skill.Name, StringComparer.Ordinal);

    public IReadOnlyCollection<string> Names => _skills.Keys;

    public AgentSkill? Find(string name) => _skills.GetValueOrDefault(name);
}
