using System.ComponentModel.DataAnnotations;

namespace Casazen.Web.DTOs.Auth;

public record ContextBootstrapDto(
    string ContextKey,
    string DisplayName,
    string RoleKey,
    IReadOnlyList<string> Permissions,
    string DefaultRoute
);

public sealed class SetLastContextRequest
{
    [Required(ErrorMessage = "ContextKeyRequired")]
    [MaxLength(64, ErrorMessage = "ContextKeyRequired")]
    public string? ContextKey { get; set; }
}

public sealed record LastContextResponse(string LastUsedContextKey);

public record UserContextsResponse(
    string UserId,
    IReadOnlyList<ContextBootstrapDto> Contexts,
    string? LastUsedContextKey
);
