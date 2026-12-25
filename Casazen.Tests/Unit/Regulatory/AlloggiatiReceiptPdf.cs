using System.Globalization;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

namespace Casazen.Tests.Unit.Regulatory;

/// <summary>DOCUMENTO DI TEST laid out as the sample of the official guide «La ricevuta digitale del Servizio Alloggiati»: fixed text first, values on top of it, a little higher.</summary>
internal static class AlloggiatiReceiptPdf
{
    public static byte[] Of(DateOnly day, int count) => Of(day.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture), count.ToString(CultureInfo.InvariantCulture));

    public static byte[] Of(string day, string count) => Lines(
        (60, 700, "DOCUMENTO DI TEST"),
        (60, 640, "La Struttura Ricettiva"),
        (60, 620, "ha correttamente trasmesso in data"),
        (300, 620, "numero"),
        (400, 620, "Schedine Alloggiati"),
        (60, 600, "alla Questura di"),
        (60, 560, "La presente ricevuta è contraddistinta dal numero di protocollo:"),
        (180, 642, "Casa TEST"),
        (232, 622, day),
        (355, 622, count),
        (150, 602, "COMO"),
        (400, 562, "00112615/2026/CO"));

    public static byte[] Lines(params (double Left, double Bottom, string Text)[] texts)
    {
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page = builder.AddPage(PageSize.A4);
        foreach (var (left, bottom, text) in texts)
            page.AddText(text, 10, new PdfPoint(left, bottom), font);
        return builder.Build();
    }
}
