using System.Globalization;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Models;

namespace Casazen.Infrastructure.Agents.Services;

public sealed class AgentToolReleases(AgentToolIndex index, IEnumerable<AgentTextSource> sources, IServiceProvider services) : IAgentToolReleases
{
    private static readonly CultureInfo Italian = CultureInfo.GetCultureInfo("it");
    private static readonly CultureInfo English = CultureInfo.GetCultureInfo("en");

    public IReadOnlyList<AgentToolRelease> All => field ??= index.Tools(services).Select(tool => ReleaseOf(tool.Descriptor)).ToList();

    public AgentToolRelease? Latest(string name) => All.LastOrDefault(release => string.Equals(release.Name, name, StringComparison.Ordinal));

    public IReadOnlyList<AgentToolRelease> After(string name, int version) =>
        All.Where(release => string.Equals(release.Name, name, StringComparison.Ordinal) && release.Version > version).ToList();

    private AgentToolRelease ReleaseOf(AgentToolDescriptor tool)
    {
        var name = AgentTextKeys.Pascal(tool.Name);
        return new AgentToolRelease(
            tool.Name,
            tool.Version,
            AgentToolContract.FingerprintOf(tool),
            tool.Effect,
            tool.Confirmation,
            tool.FeatureFlag,
            Of($"AgentTool{name}", tool.Name),
            Of($"AgentTool{name}Detail", string.Empty),
            Of(string.Create(CultureInfo.InvariantCulture, $"AgentToolNews{name}V{tool.Version}"), string.Empty));
    }

    // A tool of a module that forgot its words is still usable: its code is better than a page that does not open. The tests refuse it.
    private AgentFlowText Of(string key, string otherwise) => new(Find(key, Italian) ?? otherwise, Find(key, English) ?? otherwise);

    private string? Find(string key, CultureInfo culture) => sources.Select(source => source.Find(key, culture)).FirstOrDefault(text => text is not null);
}
