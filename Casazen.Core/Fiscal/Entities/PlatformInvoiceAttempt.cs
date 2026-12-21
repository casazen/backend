using System.ComponentModel.DataAnnotations;
using Casazen.Core.Multitenancy;

namespace Casazen.Core.Entities;

public sealed class PlatformInvoiceAttempt : ITenantOwned
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OrgId { get; set; }
    public Guid InvoiceId { get; set; }
    public Guid IssuerProfileId { get; set; }
    public int Revision { get; set; }
    public required string InputJson { get; set; }
    [MaxLength(64)] public string? XmlHash { get; set; }
    public string? TransmittedXml { get; set; }
    public byte[]? OutcomeReport { get; set; }
    public required string Xml { get; set; }
    [MaxLength(255)] public string? TransmissionId { get; set; }
    [MaxLength(32)] public string Status { get; set; } = "ready";
    [MaxLength(64)] public string? ErrorCode { get; set; }
    [MaxLength(128)] public string? SdiFileName { get; set; }
    [MaxLength(64)] public string? SdiId { get; set; }
    [MaxLength(64)] public string? StorageId { get; set; }
    [MaxLength(24)] public string? StorageState { get; set; }
    [MaxLength(64)] public string? StorageError { get; set; }
    [MaxLength(200)] public string? StorageReference { get; set; }
    public DateTime? StorageStartedAt { get; set; }
    public DateTime? StoredAt { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? SubmittedAt { get; set; }
    public DateTime? OutcomeAt { get; set; }
    [MaxLength(255)] public string? CorrectedBy { get; set; }
}
