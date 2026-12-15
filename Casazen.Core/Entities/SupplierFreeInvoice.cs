using System.ComponentModel.DataAnnotations;
using Casazen.Core.Multitenancy;

namespace Casazen.Core.Entities;

public sealed class SupplierFreeInvoice : ITenantOwned
{
    [Key] public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public Guid? CreditForId { get; set; }
    [MaxLength(20)] public required string Number { get; set; }
    public int Sequence { get; set; }
    public DateOnly IssueDate { get; set; }
    public DateTime CreatedAt { get; set; }
    [MaxLength(255)] public required string CreatedBy { get; set; }
    [ConcurrencyCheck] public Guid Version { get; set; }
    [MaxLength(24)] public required string Status { get; set; }
    public DateTime? NextAttemptAt { get; set; }
    // Recipient, fiscal IDs and each immutable XML revision are protected as a single tenant-bound record.
    public required string ProtectedData { get; set; }
}
