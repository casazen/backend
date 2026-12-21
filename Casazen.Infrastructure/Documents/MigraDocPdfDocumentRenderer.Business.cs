using Casazen.Core.Documents;
using MigraDoc.DocumentObjectModel;
using MigraDoc.DocumentObjectModel.Tables;

namespace Casazen.Infrastructure.Documents;

public sealed partial class MigraDocPdfDocumentRenderer
{
    private static class BusinessBlocks
    {
        public static readonly Color LinesHeaderShading = new(200, 200, 200);

        private static readonly Color BoxBorder = new(60, 60, 60);

        private const double LabelSize = 6.5;
        private const double SmallSize = 8;
        private const int GridUnits = 6;

        public static void AddLetterhead(Section section, PdfLetterhead letterhead, double bodyWidth)
        {
            var table = BorderlessTable(section);
            var logoWidth = letterhead.Logo is { Length: > 0 } ? Unit.FromCentimeter(4).Point : 0;
            var titleWidth = bodyWidth * (string.IsNullOrWhiteSpace(letterhead.Title) ? 0.42 : 0.55);
            table.AddColumn(Unit.FromPoint(Math.Max(1, logoWidth)));
            table.AddColumn(Unit.FromPoint(bodyWidth - titleWidth - Math.Max(1, logoWidth)));
            table.AddColumn(Unit.FromPoint(titleWidth));

            var row = table.AddRow();
            if (letterhead.Logo is { Length: > 0 } logo)
            {
                var image = row.Cells[0].AddParagraph().AddImage("base64:" + Convert.ToBase64String(logo));
                image.Width = Unit.FromCentimeter(3.6);
                image.LockAspectRatio = true;
            }

            for (var i = 0; i < letterhead.IssuerLines.Count; i++)
            {
                var line = row.Cells[1].AddParagraph();
                line.Format.Font.Size = SmallSize;
                line.Format.SpaceAfter = 0;
                if (i == 0)
                    line.Format.Font.Bold = true;
                AddText(line, CleanText(letterhead.IssuerLines[i]));
            }

            if (!string.IsNullOrWhiteSpace(letterhead.Title))
            {
                var title = row.Cells[2].AddParagraph();
                title.Format.Alignment = ParagraphAlignment.Right;
                title.Format.Font.Bold = true;
                title.Format.Font.Size = 11;
                AddText(title, CleanText(letterhead.Title));
            }

            Spacer(section, 18);
            if (letterhead.RecipientLines is not { Count: > 0 } recipient)
                return;

            var to = BorderlessTable(section);
            to.AddColumn(Unit.FromPoint(bodyWidth * 0.6));
            to.AddColumn(Unit.FromPoint(bodyWidth * 0.4));
            var toRow = to.AddRow();
            for (var i = 0; i < recipient.Count; i++)
            {
                var line = toRow.Cells[1].AddParagraph();
                line.Format.SpaceAfter = 0;
                line.Format.LineSpacingRule = LineSpacingRule.Multiple;
                line.Format.LineSpacing = 1.4;
                if (i == 0)
                    line.Format.Font.Bold = true;
                AddText(line, CleanText(recipient[i]));
            }

            Spacer(section, 18);
        }

        public static void AddBoxGrid(Section section, PdfBoxGrid grid, double bodyWidth)
        {
            var side = grid.SideLines is { Count: > 0 };
            var boxesWidth = side ? bodyWidth * 0.5 : bodyWidth;
            var table = section.AddTable();
            table.Borders.Visible = false;
            table.LeftPadding = Unit.FromPoint(3);
            table.RightPadding = Unit.FromPoint(3);
            table.TopPadding = Unit.FromPoint(1);
            table.BottomPadding = Unit.FromPoint(2);
            for (var i = 0; i < GridUnits; i++)
                table.AddColumn(Unit.FromPoint(boxesWidth / GridUnits));
            if (side)
                table.AddColumn(Unit.FromPoint(bodyWidth - boxesWidth));

            for (var r = 0; r < grid.Rows.Count; r++)
            {
                var row = table.AddRow();
                var unit = 0;
                foreach (var box in grid.Rows[r])
                {
                    var span = Math.Clamp(box.Span, 1, GridUnits - unit);
                    var cell = row.Cells[unit];
                    Boxed(cell);
                    if (span > 1)
                        cell.MergeRight = span - 1;
                    Label(cell, box.Label);
                    var value = cell.AddParagraph();
                    value.Format.SpaceAfter = 0;
                    AddText(value, CleanText(string.IsNullOrWhiteSpace(box.Value) ? " " : box.Value));
                    unit += span;
                    if (unit >= GridUnits)
                        break;
                }

                if (side && r == 0)
                {
                    var cell = row.Cells[GridUnits];
                    cell.MergeDown = grid.Rows.Count - 1;
                    for (var i = 0; i < grid.SideLines!.Count; i++)
                    {
                        var line = cell.AddParagraph();
                        line.Format.SpaceAfter = 0;
                        line.Format.LeftIndent = Unit.FromPoint(24);
                        if (i == 0)
                        {
                            line.Format.Font.Bold = true;
                            if (!string.IsNullOrWhiteSpace(grid.SidePrefix))
                                line.AddText(CleanText(grid.SidePrefix) + " ");
                        }
                        else
                        {
                            line.Format.LeftIndent = Unit.FromPoint(54);
                        }

                        AddText(line, CleanText(grid.SideLines[i]));
                    }
                }

                Spacing(row);
            }

            Spacer(section, 2);
        }

        public static void AddTotals(Section section, PdfTotals totals, double bodyWidth)
        {
            var table = BorderlessTable(section);
            table.AddColumn(Unit.FromPoint(bodyWidth * 0.55));
            table.AddColumn(Unit.FromPoint(bodyWidth * 0.3));
            table.AddColumn(Unit.FromPoint(bodyWidth * 0.15));
            foreach (var line in totals.Lines)
            {
                var row = table.AddRow();
                row.TopPadding = Unit.FromPoint(4);
                row.BottomPadding = Unit.FromPoint(4);
                row.Format.Font.Bold = true;
                row.Format.Font.Size = line.Emphasis ? 11 : 10;
                var label = row.Cells[1].AddParagraph();
                label.Format.Alignment = ParagraphAlignment.Right;
                AddText(label, CleanText(line.Label));
                var value = row.Cells[2].AddParagraph();
                value.Format.Alignment = ParagraphAlignment.Right;
                AddText(value, CleanText(line.Value));
            }
        }

        public static void AddInvoiceFooter(Section section, PdfInvoiceFooter footer, double bodyWidth)
        {
            var table = section.AddTable();
            table.Borders.Visible = false;
            table.LeftPadding = Unit.FromPoint(3);
            table.RightPadding = Unit.FromPoint(3);
            var notesWidth = bodyWidth * 0.36;
            var taxWidth = bodyWidth * 0.33;
            var totalsWidth = bodyWidth - notesWidth - taxWidth;
            table.AddColumn(Unit.FromPoint(notesWidth));
            table.AddColumn(Unit.FromPoint(taxWidth));
            table.AddColumn(Unit.FromPoint(totalsWidth));

            var row = table.AddRow();
            row.KeepWith = 1;
            foreach (var cell in new[] { row.Cells[0], row.Cells[1], row.Cells[2] })
                Boxed(cell);

            Label(row.Cells[0], footer.NotesLabel);
            var notes = row.Cells[0].AddParagraph();
            notes.Format.Font.Size = SmallSize;
            AddText(notes, CleanText(footer.Notes));

            Label(row.Cells[1], footer.TaxLabel);
            var stops = new[] { 0.22, 0.48, 0.72, 0.98 }.Select(f => Unit.FromPoint((taxWidth - 8) * f)).ToArray();
            TaxLine(row.Cells[1], footer.TaxHeader, stops, underline: true);
            foreach (var tax in footer.TaxRows)
                TaxLine(row.Cells[1], tax, stops, underline: false);

            var cellTotals = row.Cells[2];
            for (var i = 0; i < footer.Totals.Count; i++)
            {
                var line = footer.Totals[i];
                if (i > 0)
                {
                    var rule = cellTotals.AddParagraph();
                    rule.Format.SpaceAfter = 0;
                    rule.Format.Font.Size = 1;
                    rule.Format.Borders.Top.Width = line.Emphasis ? 1.2 : 0.5;
                    rule.Format.Borders.Top.Color = BoxBorder;
                }

                var label = cellTotals.AddParagraph();
                label.Format.SpaceAfter = 0;
                label.Format.SpaceBefore = Unit.FromPoint(2);
                label.Format.Font.Size = line.Emphasis ? 9 : LabelSize;
                label.Format.Font.Bold = line.Emphasis;
                AddText(label, CleanText(line.Label));
                var value = cellTotals.AddParagraph();
                value.Format.Alignment = ParagraphAlignment.Right;
                value.Format.SpaceAfter = Unit.FromPoint(2);
                value.Format.Font.Size = line.Emphasis ? 11 : 9;
                value.Format.Font.Bold = line.Emphasis;
                AddText(value, CleanText(line.Value));
            }

            var pageRow = table.AddRow();
            pageRow.Cells[0].MergeRight = 1;
            Boxed(pageRow.Cells[0]);
            Boxed(pageRow.Cells[2]);
            pageRow.Height = Unit.FromCentimeter(1.6);
            Label(pageRow.Cells[2], footer.PageLabel);
            var page = pageRow.Cells[2].AddParagraph();
            page.Format.Font.Size = SmallSize;
            page.AddPageField();
            page.AddText("/");
            page.AddNumPagesField();
        }

        private static void TaxLine(Cell cell, IReadOnlyList<string> values, Unit[] stops, bool underline)
        {
            var line = cell.AddParagraph();
            line.Format.Font.Size = LabelSize;
            line.Format.SpaceAfter = Unit.FromPoint(underline ? 2 : 1);
            if (underline)
                line.Format.Borders.Bottom.Width = 0.5;
            line.Format.TabStops.ClearAll();
            for (var i = 1; i < stops.Length; i++)
                line.Format.TabStops.AddTabStop(stops[i], TabAlignment.Right);
            for (var i = 0; i < values.Count; i++)
            {
                if (i > 0)
                    line.AddTab();
                line.AddText(CleanText(values[i]));
            }
        }

        private static Table BorderlessTable(Section section)
        {
            var table = section.AddTable();
            table.Borders.Visible = false;
            table.LeftPadding = 0;
            table.RightPadding = Unit.FromPoint(4);
            return table;
        }

        private static void Boxed(Cell cell)
        {
            cell.Borders.Visible = true;
            cell.Borders.Width = 0.6;
            cell.Borders.Color = BoxBorder;
        }

        private static void Label(Cell cell, string text)
        {
            var label = cell.AddParagraph();
            label.Format.Font.Size = LabelSize;
            label.Format.SpaceAfter = Unit.FromPoint(1);
            AddText(label, CleanText(text));
        }

        private static void Spacing(Row row) => row.BottomPadding = Unit.FromPoint(2);

        private static void Spacer(Section section, double points)
        {
            var spacer = section.AddParagraph();
            spacer.Format.SpaceAfter = Unit.FromPoint(points);
            spacer.Format.Font.Size = 1;
        }
    }
}
