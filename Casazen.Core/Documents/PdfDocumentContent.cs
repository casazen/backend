namespace Casazen.Core.Documents;

public sealed record PdfDocumentContent(string Title, IReadOnlyList<PdfBlock> Blocks)
{
    public string? Watermark { get; init; }

    public string Language { get; init; } = "it-IT";

    public PdfSwissQrBill? QrBill { get; init; }

    /// <summary>Whether the title opens the first page as a heading; a document with a <see cref="PdfLetterhead"/> carries its title there.</summary>
    public bool ShowTitle { get; init; } = true;

    public static PdfDocumentContent FromPlainText(string title, string body) => new(title, PdfBlocks.FromPlainText(body));
}

public abstract record PdfBlock;

public sealed record PdfHeading(string Text, int Level = 2, bool NewPage = false) : PdfBlock;

public sealed record PdfParagraph(string Text, bool Bold = false) : PdfBlock;

public sealed record PdfTable(IReadOnlyList<PdfTableColumn> Columns, IReadOnlyList<IReadOnlyList<string>> Rows) : PdfBlock
{
    public PdfTableStyle Style { get; init; } = PdfTableStyle.Grid;

    /// <summary>Rows drawn as a section header (grey, bold), like «Addebiti al proprietario».</summary>
    public IReadOnlySet<int>? HeaderRows { get; init; }

    /// <summary>Rows whose first cell spans every column but the last (a description and an amount).</summary>
    public IReadOnlySet<int>? SpanningRows { get; init; }
}

public enum PdfTableStyle
{
    Grid,
    Lines,
    InvoiceItems,
}

/// <summary>
/// The head of a business document: the logo and the issuer on the left, the title on the right, and below on the right the recipient (its first line bold).
/// </summary>
public sealed record PdfLetterhead(byte[]? Logo, IReadOnlyList<string> IssuerLines, string? Title, IReadOnlyList<string>? RecipientLines) : PdfBlock;

public sealed record PdfBox(string Label, string Value, int Span = 1);

/// <summary>
/// Boxed fields with a small label over their value, in rows of six units (<see cref="PdfBox.Span"/>). With <see cref="SideLines"/> the boxes take the left half and
/// the lines are written beside them (the recipient of an invoice, after <see cref="SidePrefix"/>).
/// </summary>
public sealed record PdfBoxGrid(IReadOnlyList<IReadOnlyList<PdfBox>> Rows) : PdfBlock
{
    public IReadOnlyList<string>? SideLines { get; init; }

    public string? SidePrefix { get; init; }
}

public sealed record PdfTotalLine(string Label, string Value, bool Emphasis = false);

/// <summary>Totals aligned on the right: a bold label and its amount on each line.</summary>
public sealed record PdfTotals(IReadOnlyList<PdfTotalLine> Lines) : PdfBlock;

/// <summary>
/// The foot of an invoice in three boxes: the notes, the VAT summary (<see cref="TaxHeader"/> and <see cref="TaxRows"/>) and the totals, each its label over its amount.
/// </summary>
public sealed record PdfInvoiceFooter(
    string NotesLabel,
    string Notes,
    string TaxLabel,
    IReadOnlyList<string> TaxHeader,
    IReadOnlyList<IReadOnlyList<string>> TaxRows,
    IReadOnlyList<PdfTotalLine> Totals,
    string PageLabel) : PdfBlock;

public sealed record PdfTableColumn(string Header, double RelativeWidth = 1, PdfCellAlignment Alignment = PdfCellAlignment.Left);

public sealed record PdfSwissQrBill(
    string Payload,
    string Account,
    IReadOnlyList<string> Creditor,
    string? Reference,
    string? AdditionalInformation,
    IReadOnlyList<string>? Debtor,
    string Currency,
    string? Amount,
    PdfSwissQrBillLabels Labels);

public sealed record PdfSwissQrBillLabels(
    string Receipt,
    string PaymentPart,
    string AccountPayableTo,
    string Reference,
    string AdditionalInformation,
    string PayableBy,
    string PayableByNameAddress,
    string Currency,
    string Amount,
    string AcceptancePoint,
    string SeparateBeforePayingIn);

public enum PdfCellAlignment
{
    Left,
    Center,
    Right,
}

public static class PdfBlocks
{
    public static IReadOnlyList<PdfBlock> FromPlainText(string text)
    {
        var blocks = new List<PdfBlock>();
        var current = new List<string>();
        foreach (var line in text.Replace("\r", string.Empty, StringComparison.Ordinal).Split('\n'))
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                Flush();
                continue;
            }

            current.Add(line.TrimEnd());
        }

        Flush();
        return blocks;

        void Flush()
        {
            if (current.Count == 0)
                return;
            blocks.Add(new PdfParagraph(string.Join('\n', current)));
            current.Clear();
        }
    }
}
