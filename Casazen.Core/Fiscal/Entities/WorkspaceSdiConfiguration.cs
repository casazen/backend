using System.ComponentModel.DataAnnotations;
using Casazen.Core.Multitenancy;

namespace Casazen.Core.Entities;

// One independent service account per environment. No document or customer identity is stored here.
public sealed class WorkspaceSdiConfiguration
{
    public Guid Id { get; set; }
    [ConcurrencyCheck] public Guid Version { get; set; }
    public bool Sandbox { get; set; }
    public bool Enabled { get; set; }
    public bool PreservationExternal { get; set; }
    public string? Token { get; set; }
    public DateTime? TokenSetAt { get; set; }
    public Guid CredentialVersion { get; set; }
    public DateTime? VerifiedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    [MaxLength(255)] public string UpdatedBy { get; set; } = "";
    public int MonthlyDocuments { get; set; } = 50;
    public int TopUpDocuments { get; set; } = 50;
    public decimal MonthlyPrice { get; set; } = 16.90m;
    public decimal TopUpPrice { get; set; } = 12.90m;
    [MaxLength(255)] public string MonthlyPriceId { get; set; } = "";
    [MaxLength(255)] public string TopUpPriceId { get; set; } = "";
    public int SupplierBusinessDocuments { get; set; } = 20;
    public int SupplierProDocuments { get; set; } = 50;
    public decimal SupplierBusinessPrice { get; set; } = 12.90m;
    public decimal SupplierProPrice { get; set; } = 18.90m;
    [MaxLength(255)] public string SupplierBusinessPriceId { get; set; } = "";
    [MaxLength(255)] public string SupplierProPriceId { get; set; } = "";
    public decimal OperationCost { get; set; } = 0.125m;
    public decimal AnnualCost { get; set; } = 30m;
}

public sealed class WorkspaceSdiIssuer : ITenantOwned
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public Guid IssuerProfileId { get; set; }
    public bool Sandbox { get; set; }
    [MaxLength(64)] public required string VatHash { get; set; }
    public Guid CredentialVersion { get; set; }
    public DateTime GrantedAt { get; set; }
    public DateTime ActivatedAt { get; set; }
    [MaxLength(255)] public required string ActivatedBy { get; set; }
    public DateTime? RevokedAt { get; set; }
    [MaxLength(255)] public string? RevokedBy { get; set; }
}
