using Casazen.Core.Regulatory;
using Casazen.Core.Regulatory.Contracts;

namespace Casazen.Core.Demo;

public static partial class DemoShowcaseCatalog
{
    // CasaZen works with the official links and on no site of a region: a house goes straight to the region or to a person.
    public static IReadOnlyList<DemoIstatMonthTemplate> IstatMonthExamples { get; } =
    [
        new("villa-lago", IstatRoute.Direct, null, null, new IstatMonthTotals(12, 10, 41), Receipt: null, ReceiptIsRight: false, Scenario.IstatMonthRoutes),
        new("appartamento-brera", IstatRoute.Person, IstatBlockCodes.DirectToVerify, IstatBlockCodes.SiteOff, new IstatMonthTotals(8, 9, 23),
            Receipt: new IstatReceiptReading(8, 9, 23), ReceiptIsRight: true, Scenario.IstatMonthRoutes),
        new("casa-trastevere", IstatRoute.Person, IstatBlockCodes.DirectToVerify, IstatBlockCodes.SiteOff, new IstatMonthTotals(6, 6, 18),
            Receipt: new IstatReceiptReading(6, 6, 16), ReceiptIsRight: false, Scenario.IstatMonthRoutes),
        new("appartamento-napoli", IstatRoute.Person, IstatBlockCodes.DirectNone, IstatBlockCodes.SiteOff, new IstatMonthTotals(0, 0, 0), Receipt: null, ReceiptIsRight: false,
            Scenario.IstatMonthRoutes),
    ];
}

public sealed record DemoIstatMonthTemplate(
    string PropertyKey, IstatRoute Route, string? DirectBlock, string? SiteBlock, IstatMonthTotals Totals, IstatReceiptReading? Receipt, bool ReceiptIsRight, string Scenario);
