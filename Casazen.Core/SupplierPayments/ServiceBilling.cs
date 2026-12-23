using System.Text.Json;

namespace Casazen.Core.Suppliers;

/// <summary>Checkpoints for independently issued invoices. No invoice URLs, names or card data.</summary>
public sealed class ServiceBilling
{
    public bool? SellerExcludesGuarantee { get; set; }
    public InvoiceProgress Sale { get; set; } = new();
    // A separately issued correction after an already settled full refund. Never rewrites the original charge.
    public InvoiceProgress? GuaranteeCorrection { get; set; }
    public InvoiceProgress Commission { get; set; } = new();
    public Dictionary<Guid, string> Credits { get; set; } = [];
    public List<SellerDocument> Documents { get; set; } = [];
    public bool RequiresAttention { get; set; }

    public static ServiceBilling? Read(string? value) =>
        value is null ? null : JsonSerializer.Deserialize<ServiceBilling>(value);

    public sealed class InvoiceProgress
    {
        public string? Account { get; set; }
        public string? Customer { get; set; }
        public string? Invoice { get; set; }
        public string? Number { get; set; }
        public DateTime? IssuedAt { get; set; }
        public long? VatCents { get; set; }
        public bool Sent { get; set; }
    }
}

/// <summary>Operational checkpoints on the original Stripe payment. Manual documents never enter the
/// SDI queue and do not have a stored XML. The authorization is fixed when the invoice is issued.</summary>
public sealed class SellerDocument
{
    public Guid Id { get; set; }
    public string Kind { get; set; } = "invoice";
    public string? Number { get; set; }
    public DateTime IssuedAt { get; set; }
    public int AmountCents { get; set; }
    public long? VatCents { get; set; }
    public string Status { get; set; } = "manual";
    public DateTime? GrantedAt { get; set; }
    public string? ErrorCode { get; set; }
    public string? ProtectedSubmission { get; set; }
    public Guid AttemptId { get; set; } = Guid.NewGuid();
    public string? TransmissionId { get; set; }
    public string? PreservationReceipt { get; set; }
    public List<Rejection> Rejections { get; set; } = [];
    public sealed record Rejection(string Transmission, string Code, DateTime At);

    public void Retry()
    {
        if (Status is not ("rejected" or "blocked") || GrantedAt is null)
            throw new InvalidOperationException("Document cannot be resubmitted.");
        if (Status == "rejected")
        {
            AttemptId = Guid.NewGuid();
            TransmissionId = null;
        }
        ProtectedSubmission = null;
        ErrorCode = null;
        Status = "pending";
    }
}
