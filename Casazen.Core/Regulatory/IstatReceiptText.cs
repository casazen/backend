using System.Globalization;
using Casazen.Core.Regulatory.Contracts;

namespace Casazen.Core.Regulatory;

public sealed record IstatReceiptHouse(string Name, string? Cin, string? RegionalCode);

/// <param name="Departures">Null when the receipt does not speak of them.</param>
public sealed record IstatReceiptReading(int Arrivals, int? Departures, int Nights)
{
    public bool IsOf(IstatMonthTotals totals)
    {
        ArgumentNullException.ThrowIfNull(totals);
        return Arrivals == totals.Arrivals && Nights == totals.Nights && (Departures ?? totals.Departures) == totals.Departures;
    }
}

/// <summary>
/// The numbers of a month in the receipt of a region. Every region writes its own: only what can be read in one way counts, and a receipt that could be of another month or of another
/// house says nothing.
/// </summary>
public static class IstatReceiptText
{
    private const int ShortestCode = 5;
    private const int ShortestName = 6;
    private static readonly string[] Between = ["di", "of", "del"];
    private static readonly string[] BeforeNumber = ["totale", "totali", "total", "n", "n°", "nr", "numero", "="];
    private static readonly string[] TotalRow = ["totale", "totali", "total", "totals"];
    private static readonly string[] ArrivalWords = ["arrivi", "arrivals"];
    private static readonly string[] DepartureWords = ["partenze", "departures"];
    private static readonly string[] NightWords = ["presenze", "pernottamenti", "nights"];

    private static readonly IReadOnlyList<string[]> MonthNames =
        [.. new[] { "it", "en" }.Select(language => CultureInfo.GetCultureInfo(language).DateTimeFormat.MonthNames.Take(12).Select(name => name.ToLowerInvariant()).ToArray())];

    /// <summary>Null when the month, the house or one of the numbers is not certain.</summary>
    public static IstatReceiptReading? Read(IReadOnlyList<ReceiptWord> words, DateOnly month, IstatReceiptHouse house)
    {
        ArgumentNullException.ThrowIfNull(words);
        ArgumentNullException.ThrowIfNull(house);

        var lines = ReceiptLayout.LinesOf(words);
        var text = lines.SelectMany(line => line).Select(word => word.Text).ToList();
        if (!IsOfMonth(text, new DateOnly(month.Year, month.Month, 1)) || !IsOfHouse(words, text, house))
            return null;

        var (arrivals, departures, nights) = (new HashSet<int>(), new HashSet<int>(), new HashSet<int>());
        (string[] Words, HashSet<int> Values)[] labels = [(ArrivalWords, arrivals), (DepartureWords, departures), (NightWords, nights)];
        foreach (var line in lines)
            ReadLabels(line, labels);
        for (var at = 0; at < lines.Count; at++)
        {
            if (IsHeader(lines[at], labels))
                ReadTable(lines[at], lines.Skip(at + 1).TakeWhile(line => !IsHeader(line, labels)).ToList(), labels);
        }

        return arrivals.Count == 1 && nights.Count == 1 && departures.Count <= 1
            ? new IstatReceiptReading(arrivals.Single(), departures.Count == 0 ? null : departures.Single(), nights.Single())
            : null;
    }

    // «Arrivi: 12»: only the word right after, or a year in a title would be taken for a number of guests.
    private static void ReadLabels(IReadOnlyList<ReceiptWord> line, (string[] Words, HashSet<int> Values)[] labels)
    {
        for (var i = 0; i < line.Count; i++)
        {
            var next = i + 1;
            while (next < line.Count && BeforeNumber.Contains(line[next].Text))
                next++;
            if (next < line.Count && NumberOf(line[next].Text) is { } number)
            {
                foreach (var (words, values) in labels.Where(label => label.Words.Contains(line[i].Text)))
                    values.Add(number);
            }
        }
    }

    private static bool IsHeader(IReadOnlyList<ReceiptWord> line, (string[] Words, HashSet<int> Values)[] labels) =>
        line.All(word => NumberOf(word.Text) is null) && labels.Count(label => line.Any(word => label.Words.Contains(word.Text))) >= 2;

    // The row of the total, or the only one there is: a sum made here would hide a row that was not read.
    private static void ReadTable(IReadOnlyList<ReceiptWord> header, IReadOnlyList<IReadOnlyList<ReceiptWord>> below, (string[] Words, HashSet<int> Values)[] labels)
    {
        var columns = labels.Select(label => (label.Values, Head: header.Where(word => label.Words.Contains(word.Text)).ToList())).Where(column => column.Head.Count == 1).ToList();
        var rows = below.Where(line => line.Count(word => NumberOf(word.Text) is not null) >= columns.Count).ToList();
        var totals = rows.Where(row => row.Any(word => TotalRow.Contains(word.Text))).ToList();
        if ((totals.Count > 0 ? totals : rows) is not [var row])
            return;

        var cells = row.Where(word => NumberOf(word.Text) is not null).ToList();
        var picked = columns.Select(column => cells.MinBy(cell => Math.Abs(cell.Left - column.Head[0].Left))).ToList();
        if (picked.Distinct().Count() != columns.Count)
            return;
        for (var i = 0; i < columns.Count; i++)
            columns[i].Values.Add(NumberOf(picked[i].Text)!.Value);
    }

    private static int? NumberOf(string word) =>
        word.Length <= 7 && int.TryParse(word, NumberStyles.AllowThousands, Italian, out var number) && (!word.Contains('.', StringComparison.Ordinal) || word.Split('.').Skip(1).All(part => part.Length == 3))
            ? number
            : null;

    private static bool IsOfMonth(IReadOnlyList<string> text, DateOnly month)
    {
        var said = new HashSet<DateOnly>();
        var days = new HashSet<DateOnly>();
        for (var i = 0; i < text.Count; i++)
        {
            if (DateOnly.TryParseExact(text[i], ["dd/MM/yyyy", "d/M/yyyy", "dd-MM-yyyy", "dd.MM.yyyy", "yyyy-MM-dd"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                days.Add(day);
            else if (DateOnly.TryParseExact($"01/{text[i]}", ["dd/MM/yyyy", "dd/M/yyyy", "dd/yyyy-MM", "dd/MM-yyyy", "dd/yyyy/MM"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var written))
                said.Add(written);
            else if (MonthNamed(text, i) is { } named)
                AddNamed(named, i);
        }

        // A day in it, like the one of the sending, is of no month of the report.
        return said.Count > 0 ? said.SetEquals([month]) : days.Contains(month) && days.Contains(month.AddMonths(1).AddDays(-1));

        void AddNamed(DateOnly named, int at)
        {
            if (at > 0 && int.TryParse(text[at - 1], NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number >= 1 && number <= DateTime.DaysInMonth(named.Year, named.Month))
                days.Add(named.AddDays(number - 1));
            else
                said.Add(named);
        }
    }

    private static DateOnly? MonthNamed(IReadOnlyList<string> text, int at)
    {
        var number = MonthNames.Select(names => Array.IndexOf(names, text[at])).Max() + 1;
        if (number == 0)
            return null;

        var next = at + 1 < text.Count && Between.Contains(text[at + 1]) ? at + 2 : at + 1;
        return next < text.Count && text[next].Length == 4 && int.TryParse(text[next], NumberStyles.None, CultureInfo.InvariantCulture, out var year) && year is >= 2000 and < 2100
            ? new DateOnly(year, number, 1)
            : null;
    }

    private static bool IsOfHouse(IReadOnlyList<ReceiptWord> words, IReadOnlyList<string> text, IstatReceiptHouse house)
    {
        var cins = words.Select(word => CinFormat.Normalize(word.Text.Trim(',', '.', ';', ':', '(', ')'))).Where(CinFormat.IsValid).ToHashSet(StringComparer.Ordinal);
        if (cins.Count > 0)
            return CinFormat.Normalize(house.Cin) is { } own && cins.SetEquals([own]);

        var code = Plain(house.RegionalCode);
        if (code.Length >= ShortestCode && words.Any(word => Plain(word.Text) == code))
            return true;

        var name = house.Name.Split([' ', '-', '\'', '’', '.', ','], StringSplitOptions.RemoveEmptyEntries).Select(Plain).Where(part => part.Length > 0).ToList();
        if (name.Sum(part => part.Length) < ShortestName)
            return false;

        var plain = text.SelectMany(word => word.Split(['-', '\'', '’', '.'], StringSplitOptions.RemoveEmptyEntries)).Select(Plain).Where(part => part.Length > 0).ToList();
        return Enumerable.Range(0, Math.Max(0, plain.Count - name.Count + 1)).Any(start => plain.Skip(start).Take(name.Count).SequenceEqual(name));
    }

    private static string Plain(string? text) => string.Concat((text ?? string.Empty).Where(char.IsLetterOrDigit)).ToUpperInvariant();

    private static CultureInfo Italian { get; } = CultureInfo.GetCultureInfo("it-IT");
}
