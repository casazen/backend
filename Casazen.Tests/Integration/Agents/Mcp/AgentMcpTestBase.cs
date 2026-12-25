using System.Text;

namespace Casazen.Tests.Integration.Agents.Mcp;

public abstract class AgentMcpTestBase(AgentMcpFactory factory) : AgentEngineTestBase(factory)
{
    protected const string ListTools = """{"jsonrpc":"2.0","id":1,"method":"tools/list","params":{}}""";

    protected AgentMcpFactory World { get; } = factory;

    /// <summary>A workspace whose administrator let the assistants in.</summary>
    protected async Task<Workspace> SeedAllowedAsync()
    {
        var workspace = await SeedAsync();
        await World.AllowAsync(workspace.OwnerId);
        return workspace;
    }

    protected static Task<HttpResponseMessage> PostAsync(HttpClient http, string body, string path = "/mcp", string? origin = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.TryAddWithoutValidation("Accept", "application/json, text/event-stream");
        request.Headers.TryAddWithoutValidation("MCP-Protocol-Version", "2025-11-25");
        if (origin is not null)
            request.Headers.TryAddWithoutValidation("Origin", origin);
        return http.SendAsync(request);
    }
}
