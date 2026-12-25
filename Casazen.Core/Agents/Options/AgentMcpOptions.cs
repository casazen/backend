namespace Casazen.Core.Agents.Options;

/// <summary>The door for the assistants of others (Model Context Protocol). Nothing here is secret: the keys of the tokens come from the sign-in service.</summary>
public sealed class AgentMcpOptions
{
    public const string SectionName = "AgentMcp";

    /// <summary>The public address of the server, for example <c>https://api.example.com/mcp</c>: it is also the audience of its tokens. Empty: the address of the API with <c>/mcp</c>.</summary>
    public string? ResourceUrl { get; set; }

    /// <summary>A call that carries an origin has to carry one of these. Empty: the known assistants. Calls that come from a server have none and are not affected.</summary>
    public IReadOnlyList<string> AllowedOrigins { get; set; } = [];

    /// <summary>When it is off the assistants only read.</summary>
    public bool AllowActions { get; set; } = true;

    /// <summary>How many requests of one person may wait for an answer at the same time.</summary>
    public int MaxWaiting { get; set; } = 20;

    /// <summary>How long a request and its result can be read.</summary>
    public int RequestDays { get; set; } = 30;
}
