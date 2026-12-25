using Casazen.Core.Agents;
using Casazen.Core.Agents.Options;
using Casazen.Core.Features;
using Casazen.Web.Configuration;
using Microsoft.Extensions.Options;

namespace Casazen.Web.Agents.Mcp;

/// <summary>The public identity of the server: its address is also the audience of its tokens, so a token given for the app is worth nothing here and the other way round.</summary>
public sealed class AgentMcpResource
{
    public const string Path = "/mcp";
    public const string MetadataPath = "/.well-known/oauth-protected-resource";

    // The assistants that connect today. From their servers they send no origin; a page of theirs does.
    private static readonly string[] KnownOrigins = ["https://claude.ai", "https://claude.com", "https://chatgpt.com"];

    private readonly Uri _address;
    private readonly HashSet<string> _origins;

    private AgentMcpResource(Uri address, string signInDomain, AgentMcpOptions options)
    {
        _address = address;
        _origins = new HashSet<string>(options.AllowedOrigins.Count > 0 ? options.AllowedOrigins.Select(origin => origin.TrimEnd('/')) : KnownOrigins, StringComparer.OrdinalIgnoreCase);
        Url = address.GetLeftPart(UriPartial.Path);
        SignInUrl = $"https://{signInDomain}/";
        MetadataUrl = address.GetLeftPart(UriPartial.Authority) + MetadataPath + Path;
        Scopes = options.AllowActions ? [AgentMcpScopes.Read, AgentMcpScopes.Write] : [AgentMcpScopes.Read];
    }

    public string Url { get; }

    /// <summary>The issuer of the tokens, written exactly as the sign-in service writes it: with the slash at the end.</summary>
    public string SignInUrl { get; }

    public string MetadataUrl { get; }

    public IReadOnlyList<string> Scopes { get; }

    public static AgentMcpResource? From(AgentMcpOptions options, string? apiBaseUrl, string? signInDomain)
    {
        ArgumentNullException.ThrowIfNull(options);

        var address = !string.IsNullOrWhiteSpace(options.ResourceUrl) ? options.ResourceUrl.Trim()
            : RequiredConfiguration.IsMissing(apiBaseUrl) ? null
            : apiBaseUrl!.Trim().TrimEnd('/') + Path;
        return !RequiredConfiguration.IsMissing(signInDomain)
               && Uri.TryCreate(address, UriKind.Absolute, out var uri)
               && (uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback))
               && uri is { AbsolutePath: Path, Query: "", Fragment: "", UserInfo: "" }
            ? new AgentMcpResource(uri, signInDomain!.Trim(), options)
            : null;
    }

    public bool IsHost(HostString host) =>
        host.HasValue && string.Equals(host.Host, _address.Host, StringComparison.OrdinalIgnoreCase) && (host.Port ?? (_address.Scheme == Uri.UriSchemeHttps ? 443 : 80)) == _address.Port;

    public bool IsAllowedOrigin(string origin) => _origins.Contains(origin);

    /// <summary>What a client reads to know where to sign in and what to ask for.</summary>
    public string Challenge(string? error = null) =>
        $"Bearer {(error is null ? string.Empty : $"error=\"{error}\", ")}resource_metadata=\"{MetadataUrl}\", scope=\"{string.Join(' ', Scopes)}\"";
}

/// <summary>The resource as it is configured here, or nothing: without its public address the server stays closed, because a token could not be told from one made for others.</summary>
public sealed class AgentMcpSetup
{
    public AgentMcpSetup(IConfiguration configuration, IOptions<AgentMcpOptions> options, IFeatureFlags featureFlags, ILogger<AgentMcpSetup> logger)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(options);

        Resource = AgentMcpResource.From(options.Value, configuration["App:ApiBaseUrl"], configuration["Auth0:Domain"]);
        if (Resource is null && featureFlags.IsOn(FeatureFlags.AgentMcp))
        {
            logger.LogWarning(
                "The door for connected assistants stays closed: AgentMcp__ResourceUrl (or App__ApiBaseUrl) has to be a public https address ending with {Path}, and Auth0__Domain has to be set",
                AgentMcpResource.Path);
        }
    }

    public AgentMcpResource? Resource { get; }
}
