using Casazen.Core.Agents.Contracts;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Web.Resources;
using Microsoft.Extensions.Localization;

namespace Casazen.Web.Agents.Mapping;

public sealed class AgentBuiltinTexts(IStringLocalizer<AgentRoutineResources> localizer) : IAgentBuiltinTexts
{
    public string Name(string key) => localizer[ResourceOf(key)].Value;

    public string Goal(string key) => localizer[$"{ResourceOf(key)}Goal"].Value;

    internal static string ResourceOf(string key) => $"AgentBuiltin{AgentTextKeys.Pascal(key)}";
}
