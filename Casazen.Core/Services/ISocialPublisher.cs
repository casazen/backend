using System.Text.Json.Serialization;

namespace Casazen.Core.Services;

public sealed record SocialProfile(string ProfileKey, string? ProviderRef);

// ExternalId: the network's own id of the account (the Instagram user id under Meta), kept on the connection, never shown.
public sealed record SocialAccount(string Platform, string? DisplayName, string? Username, string? ProfileUrl,
    [property: JsonIgnore] string? ExternalId = null);

// Secret: the Ayrshare profile key or the Meta Page token. ProviderRef: the Ayrshare ref id or the Facebook Page id.
public sealed record SocialCredential(string Secret, string? ProviderRef, string? InstagramAccountId);

public sealed record SocialPublishRequest(string Caption, IReadOnlyList<string> Platforms, IReadOnlyList<string> MediaUrls, string IdempotencyKey,
    string? Link = null);

// Error is a short code, never the provider's message: it can quote the post.
public sealed record SocialPlatformResult(string Platform, bool Success, string? PostUrl, string? Error, string? PostId = null);

// Platforms: the final outcomes. Pending: the networks to run again (nothing posted yet, or a check of what was posted is due).
// CountsAsAttempt false (a container still processing, a check window) does not use one of the job's attempts.
public sealed record SocialPublishResult(string? ProviderPostId, IReadOnlyList<SocialPlatformResult> Platforms, IReadOnlyList<string> Pending,
    TimeSpan? RunAgainAfter = null, bool CountsAsAttempt = true, bool ReconnectRequired = false)
{
    public static SocialPublishResult AllPending(IReadOnlyList<string> platforms) => new(null, [], platforms);
}

// The checkpoints of one post, per network. SaveAsync stores them before it returns, so a crash after a call that published is not forgotten.
public interface ISocialPublishProgress
{
    string? Get(string platform);

    Task SaveAsync(string platform, string? stateJson, CancellationToken cancellationToken);
}

// The authorization was revoked or lost (Meta 190, a lost role on the Page): the host must connect again.
public sealed class SocialReconnectRequiredException(string code) : Exception(code)
{
    public string Code { get; } = code;
}

public interface ISocialPublisher
{
    string Name { get; }

    bool IsConfigured { get; }

    IReadOnlyList<string> Platforms { get; }

    Task<IReadOnlyList<SocialAccount>> AccountsAsync(SocialCredential credential, CancellationToken cancellationToken = default);

    Task<SocialPublishResult> PublishAsync(SocialCredential credential, SocialPublishRequest request, ISocialPublishProgress progress,
        CancellationToken cancellationToken = default);
}

// A provider that hosts the linking of the networks on its own page (Ayrshare): CasaZen never sees the networks' passwords.
public interface IHostedSocialLink
{
    Task<SocialProfile> CreateProfileAsync(string title, CancellationToken cancellationToken = default);

    Task<Uri> LinkUrlAsync(string profileKey, CancellationToken cancellationToken = default);
}
