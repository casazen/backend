namespace Casazen.Core.SupplierPayments;

/// <summary>What an agent answers when it is asked to get the payment of a supplier ready. None of them means that money moved.</summary>
public static class SupplierPaymentCodes
{
    public const string Ready = "supplier.payment.ready";

    public const string ReadyToLook = "supplier.payment.ready_to_look";

    public const string StartsByItself = "supplier.payment.starts_by_itself";

    /// <summary>The money leaves by itself and something of the work is not right: the host still has time to complain.</summary>
    public const string StartsByItselfToLook = "supplier.payment.starts_by_itself_to_look";

    public const string UnderWay = "supplier.payment.under_way";

    public const string Paid = "supplier.payment.already_paid";

    public const string GivenBack = "supplier.payment.given_back";

    public const string Disputed = "supplier.payment.disputed";

    public const string AmountToConfirm = "supplier.payment.amount_to_confirm";

    public const string NoAmount = "supplier.payment.no_amount";

    public const string NotFinished = "supplier.payment.not_finished";

    public const string NotFound = "supplier.payment.not_found";

    public const string WorkInOrder = "supplier.work.in_order";

    public const string WorkToLook = "supplier.work.to_look";
}
