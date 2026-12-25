namespace Casazen.Core.Agents;

/// <summary>The jobs CasaZen does by itself, with no AI. A flow names one of them in the <c>target</c> of a <c>builtin</c> step.</summary>
public static class AgentBuiltinKeys
{
    public const string AlloggiatiReceipts = "alloggiati.receipts";
    public const string UsualCleaning = "cleaning.usual";
    public const string ScheduledMessages = "messages.scheduled";
    public const string Balances = "host.balances";
    public const string GuestDocuments = "host.guestDocuments";
    public const string OwnerDocuments = "host.ownerDocuments";
    public const string BookingRequests = "host.bookingRequests";
    public const string IstatMonth = "istat.month";
    public const string SupplierPayment = "supplier.payment";

    public static IReadOnlyList<string> All { get; } =
        [AlloggiatiReceipts, UsualCleaning, ScheduledMessages, Balances, GuestDocuments, OwnerDocuments, BookingRequests];

    /// <summary>The ones a flow can name. The documents of the owners belong to no case of a flow, and the ISTAT month runs only in one: it asks before each sending. The payment of a supplier starts from the end of a job.</summary>
    public static IReadOnlyList<string> Steps { get; } = [AlloggiatiReceipts, UsualCleaning, ScheduledMessages, Balances, GuestDocuments, BookingRequests, IstatMonth, SupplierPayment];
}
