using System.ComponentModel.DataAnnotations;

namespace Casazen.Core.Entities;

public sealed class PlatformBillingConfiguration
{
    public static readonly Guid SingletonId = new("725a251c-2d12-4a05-924c-fdbe821f7ab7");
    public Guid Id { get; set; } = SingletonId;
    [ConcurrencyCheck] public Guid Version { get; set; }
    public string Data { get; set; } = string.Empty;
    public string? OpenapiToken { get; set; }
    // When the token in force was entered: the staff replaces it before the provider expires it. Null for a token saved before this column.
    public DateTime? TokenSetAt { get; set; }
    public bool Sandbox { get; set; }
    public DateTime UpdatedAt { get; set; }
    [MaxLength(255)] public string UpdatedBy { get; set; } = string.Empty;
    [MaxLength(128)] public string? LastCheck { get; set; }
    [MaxLength(64)] public string? StorageCheck { get; set; }
    public DateOnly? StoragePaidUntil { get; set; }
    public DateTime? CheckedAt { get; set; }
}
