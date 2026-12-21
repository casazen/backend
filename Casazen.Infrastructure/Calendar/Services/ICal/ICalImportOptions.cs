namespace Casazen.Infrastructure.Services.ICal;

/// <summary>
/// Window in which recurring feed events (<c>RRULE</c>/<c>RDATE</c>) are expanded, and how many import feeds a
/// property may have, bound from the optional <c>ICalImport</c> configuration section (Railway:
/// <c>ICalImport__RecurrenceMonthsAhead</c>, ...). Single events are imported whatever their dates. See
/// <c>docs/documentazione-tecnica.md#3-immobili-pms-e-calendario</c>.
/// </summary>
public sealed class ICalImportOptions
{
    public const string SectionName = "ICalImport";

    public int RecurrenceMonthsAhead { get; set; } = 18;

    public int RecurrenceMonthsBack { get; set; } = 1;

    public int MaxFeedsPerProperty { get; set; } = 10;

    /// <summary>
    /// Supplier calendars: a free-looking event (<c>TRANSP:TRANSPARENT</c>, e.g. every all-day event of Google Calendar) the
    /// supplier has not answered about keeps its days or hours occupied. Default true. Setting it to false (Railway:
    /// <c>ICalImport__BlockUndecidedFreeEvents=false</c>) restores the old behavior for events not answered yet, without a
    /// deploy; answers already given ("Busy") still apply.
    /// </summary>
    public bool BlockUndecidedFreeEvents { get; set; } = true;

    internal int EffectiveMonthsAhead => Math.Clamp(RecurrenceMonthsAhead, 1, 60);

    internal int EffectiveMonthsBack => Math.Clamp(RecurrenceMonthsBack, 0, 12);

    internal int EffectiveMaxFeedsPerProperty => Math.Clamp(MaxFeedsPerProperty, 1, 50);
}
