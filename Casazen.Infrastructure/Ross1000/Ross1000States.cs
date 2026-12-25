namespace Casazen.Infrastructure.Ross1000;

/// <summary>What a month sent on the site of the region leaves on its days, next to what the direct link writes there: whichever way it went, a day leaves once.</summary>
public static class Ross1000States
{
    public const string ReceiptDiffers = "receipt_differs";

    public const string ReceiptMissing = "receipt_missing";

    /// <summary>In place of the keys of the records: the site takes the numbers of the month, not the single records.</summary>
    public const string SentOnSite = "site";

    /// <summary>The same day for who only knows the outcomes of the direct link: taken in part, or without a sure answer.</summary>
    public static string OfDay(string state) => state switch
    {
        ReceiptDiffers => "partial",
        ReceiptMissing => "unknown",
        _ => state,
    };
}
