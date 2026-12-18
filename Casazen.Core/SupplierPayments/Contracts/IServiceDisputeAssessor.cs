using Casazen.Core.Entities.Enums;
using Casazen.Core.SupplierPayments.Enums;

namespace Casazen.Core.SupplierPayments.Contracts;

public sealed record ServiceDisputeChecklistFact(string Item, DateTime? DoneAt);

public sealed record ServiceDisputeCase(
    string ServiceCategory,
    string? ProofKind,
    ServiceDisputeReason Reason,
    ServiceDisputeAsk? Ask,
    bool NoShow,
    string? CustomerText,
    string? SupplierReply,
    ServiceDisputeSupplierOffer SupplierOffer,
    IReadOnlyList<ServiceDisputeChecklistFact> Checklist,
    IReadOnlyList<DateTime> BeforePhotoTimes,
    IReadOnlyList<DateTime> AfterPhotoTimes,
    string? CompletionNotes,
    DateTime? ScheduledStartUtc,
    DateTime? ScheduledEndUtc,
    DateTime? StartedAt,
    DateTime? CompletedAt,
    DateTime OpenedAt,
    int PayerPhotoCount,
    int SupplierPhotoCount,
    int RefundableCents,
    string Currency,
    ServiceDisputeRedoAnswer RedoAnswer = ServiceDisputeRedoAnswer.None)
{
    public const string ReadCustomerText = "customer_text";
    public const string ReadAsk = "customer_ask";
    public const string ReadSupplierReply = "supplier_reply";
    public const string ReadChecklist = "checklist";
    public const string ReadPhotoTimes = "photo_times";
    public const string ReadCompletionNotes = "completion_notes";
    public const string ReadSchedule = "schedule";

    // What the AI is given, for the staff's "it read / it did not read". The photos themselves and the payment data are never sent: the AI provider
    // may only receive public images, and a home's interior is not.
    public IReadOnlyList<string> Read()
    {
        var read = new List<string>();
        if (!string.IsNullOrWhiteSpace(CustomerText))
            read.Add(ReadCustomerText);
        if (Ask is not null)
            read.Add(ReadAsk);
        if (!string.IsNullOrWhiteSpace(SupplierReply) || SupplierOffer != ServiceDisputeSupplierOffer.None)
            read.Add(ReadSupplierReply);
        if (Checklist.Count > 0)
            read.Add(ReadChecklist);
        if (BeforePhotoTimes.Count + AfterPhotoTimes.Count + PayerPhotoCount + SupplierPhotoCount > 0)
            read.Add(ReadPhotoTimes);
        if (!string.IsNullOrWhiteSpace(CompletionNotes))
            read.Add(ReadCompletionNotes);
        if (ScheduledStartUtc is not null || StartedAt is not null || CompletedAt is not null)
            read.Add(ReadSchedule);
        return read;
    }
}

public interface IServiceDisputeAssessor
{
    Task<ServiceDisputeAiAssessment> AssessAsync(ServiceDisputeCase dispute, CancellationToken cancellationToken = default);
}
