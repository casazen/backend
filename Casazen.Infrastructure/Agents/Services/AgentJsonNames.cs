using System.Text.Json;

namespace Casazen.Infrastructure.Agents.Services;

internal static class AgentJsonNames
{
    public static string Camel(string name) => JsonNamingPolicy.CamelCase.ConvertName(name);
}
