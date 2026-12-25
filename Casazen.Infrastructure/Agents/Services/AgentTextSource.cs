using System.Globalization;
using System.Resources;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;

namespace Casazen.Infrastructure.Agents.Services;

/// <summary>A file of words of the agents. Each part brings its own, so nobody has to write in the file of somebody else.</summary>
public sealed class AgentTextSource(ResourceManager resources)
{
    public string? Find(string key, CultureInfo culture) => resources.GetString(key, culture);
}

public static class AgentTextSourceExtensions
{
    /// <summary>The keys are those of <see cref="AgentTextKeys"/>: <c>AgentTool…</c>, <c>AgentCheck…</c>, <c>AgentReason…</c>, <c>AgentQuestion…</c>.</summary>
    public static IServiceCollection AddAgentTexts(this IServiceCollection services, ResourceManager resources)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(resources);
        return services.AddSingleton(new AgentTextSource(resources));
    }
}

public static partial class AgentTextKeys
{
    /// <summary><c>supplier.accept_offer</c> becomes <c>SupplierAcceptOffer</c>.</summary>
    public static string Pascal(string code)
    {
        ArgumentNullException.ThrowIfNull(code);
        return string.Concat(Separator().Split(code).Where(part => part.Length > 0).Select(part => char.ToUpperInvariant(part[0]) + part[1..]));
    }

    [GeneratedRegex("[._:-]")]
    private static partial Regex Separator();
}
