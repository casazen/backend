namespace Casazen.Core.Services;

public sealed record SocialProfile(string ProfileKey, string? ProviderRef);

public sealed record SocialAccount(string Platform, string? DisplayName, string? Username, string? ProfileUrl);

public sealed record SocialPublishRequest(string Caption, IReadOnlyList<string> Platforms, IReadOnlyList<string> MediaUrls, string IdempotencyKey);

// Error is a short code, never the provider's message: it can quote the post.
public sealed record SocialPlatformResult(string Platform, bool Success, string? PostUrl, string? Error);

// Transient: nothing is known to be published, so the call is repeated with the same idempotency key and never posts twice.
public sealed record SocialPublishResult(string? ProviderPostId, IReadOnlyList<SocialPlatformResult> Platforms, bool Transient = false);

// Each organization has its own profile at the provider, linked on the provider's page: CasaZen never sees the networks' passwords.
public interface ISocialPublisher
{
    string Name { get; }

    bool IsConfigured { get; }

    Task<SocialProfile> CreateProfileAsync(string title, CancellationToken cancellationToken = default);

    Task<Uri> LinkUrlAsync(string profileKey, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SocialAccount>> AccountsAsync(string profileKey, CancellationToken cancellationToken = default);

    Task<SocialPublishResult> PublishAsync(string profileKey, SocialPublishRequest request, CancellationToken cancellationToken = default);
}
