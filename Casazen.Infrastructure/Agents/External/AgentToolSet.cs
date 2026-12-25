using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Models;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Agents.External;

/// <summary>The tools of one request with the names a provider accepts: letters, digits, «_» and «-», at most 64, so the dot of «cleaning.find_window» is written «__».</summary>
internal sealed class AgentToolSet
{
    private const int MaxNameLength = 64;

    private readonly List<Tool> _tools = [];

    private AgentToolSet() { }

    public IReadOnlyList<Tool> Tools => _tools;

    public static AgentToolSet From(IReadOnlyList<AgentToolDescriptor> descriptors, ILogger logger)
    {
        var set = new AgentToolSet();
        foreach (var descriptor in descriptors)
        {
            var wireName = WireName(descriptor.Name);
            if (set.Find(wireName) is not null)
            {
                logger.LogError("The agent tool {Tool} is offered twice in one request: only the first is sent", descriptor.Name);
                continue;
            }

            try
            {
                set._tools.Add(new Tool(wireName, descriptor, AgentJsonSchema.Parse(descriptor.InputSchema)));
            }
            catch (JsonException ex)
            {
                logger.LogError("The agent tool {Tool} is left out: its input schema cannot be enforced ({Reason})", descriptor.Name, ex.Message);
            }
        }

        return set;
    }

    /// <summary>Declarations and never functions: a library that finds nothing to run cannot run a tool by itself.</summary>
    public IList<AITool> Declarations() =>
        [.. _tools.Select(tool => AIFunctionFactory.CreateDeclaration(tool.WireName, tool.Descriptor.Description, tool.Schema.Root))];

    public Tool? Find(string? name) =>
        _tools.Find(tool => string.Equals(tool.WireName, name, StringComparison.Ordinal) || string.Equals(tool.Descriptor.Name, name, StringComparison.Ordinal));

    public static string WireName(string name)
    {
        var wire = new StringBuilder(name.Length + 4);
        foreach (var character in name)
            wire.Append(character == '.' ? "__" : char.IsAsciiLetterOrDigit(character) || character is '_' or '-' ? character.ToString() : "_");
        if (wire.Length <= MaxNameLength)
            return wire.ToString();

        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(name)))[..8];
        return $"{wire.ToString(0, MaxNameLength - hash.Length - 1)}_{hash}";
    }

    internal sealed record Tool(string WireName, AgentToolDescriptor Descriptor, AgentJsonSchema Schema);
}
