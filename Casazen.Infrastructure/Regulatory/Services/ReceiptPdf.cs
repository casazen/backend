using Casazen.Core.Regulatory;
using UglyToad.PdfPig;

namespace Casazen.Infrastructure.Regulatory.Services;

internal static class ReceiptPdf
{
    private const int MaxPages = 10;

    /// <summary>The words of a file that comes from outside: anything can be wrong with it, and then it throws.</summary>
    public static IReadOnlyList<ReceiptWord> WordsOf(byte[] pdf)
    {
        using var document = PdfDocument.Open(pdf);
        return document.GetPages().Take(MaxPages)
            .SelectMany(page => page.GetWords().Select(word =>
                new ReceiptWord(word.Text, page.Number, word.BoundingBox.Left, word.BoundingBox.Bottom, word.BoundingBox.Height)))
            .ToList();
    }
}
