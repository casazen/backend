using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Casazen.Core.Search;
using Casazen.Core.Services;

namespace Casazen.Core.Agents;

/// <param name="Topics">What the fact is about, in the words of <see cref="GuestRequestTopics"/>, besides what its text says.</param>
public sealed record GuestReplyFact(string Key, string Text, IReadOnlyCollection<string>? Topics = null);

/// <summary>
/// Reads an answer an AI wrote before a guest does. A price, a percentage, an hour, a date or any other number goes through only when it is among the facts CasaZen gave for that
/// answer, and so does a word that promises: free nights, a discount, a refund, a confirmation. It does not judge whether the answer is a good one: it stops what was made up.
/// </summary>
public static partial class GuestReplyGuard
{
    public const int MaxLength = 1_000;

    public const string Invalid = "guests.reply_invalid";
    public const string Contacts = "guests.reply_contacts";
    public const string Secret = "guests.reply_secret";
    public const string Amount = "guests.reply_amount";
    public const string Hour = "guests.reply_hour";
    public const string Date = "guests.reply_date";
    public const string Number = "guests.reply_number";
    public const string Promise = "guests.reply_promise";
    public const string Unsupported = "guests.reply_unsupported";

    // The start of a word is enough, in the languages of the check-in. One word of a family among the facts allows the others: the guest's language is not that of the house.
    private static readonly string[][] Promises =
    [
        ["disponibil", "libera", "libere", "liberi", "libero", "availab", "vacant", "verfugbar", "disponib", "libre"],
        ["gratis", "gratuit", "omaggio", "kostenlos", "kostenfrei", "umsonst", "for free", "free of charge", "free parking", "free wifi", "free wi fi", "free cancellation", "is free", "are free", "senza costi", "no charge"],
        ["sconto", "sconti", "scontat", "discount", "rabatt", "ermassigung", "remise", "reduction", "rebaja", "descuento"],
        ["rimbors", "refund", "ruckerstatt", "erstatt", "rembours", "reembols"],
        ["conferm", "confirm", "bestatig", "garanti", "guarante", "prenotat", "riservat", "booked", "reserved", "gebucht", "reserviert", "reservad", "reserve"],
    ];

    private static readonly string[] Months =
    [
        "gennaio|january|januar|janvier|enero", "febbraio|february|februar|fevrier|febrero", "marzo|march|marz|mars", "aprile|april|avril|abril", "maggio|may|mai|mayo", "giugno|june|juni|juin|junio",
        "luglio|july|juli|juillet|julio", "agosto|august|aout", "settembre|september|septembre|septiembre", "ottobre|october|oktober|octobre|octubre", "novembre|november|noviembre",
        "dicembre|december|dezember|decembre|diciembre",
    ];

    private static readonly string AnyMonth = string.Join('|', Months);

    private static readonly Regex DayMonth = new($@"\b(\d{{1,2}})(?:st|nd|rd|th|er|\.|°)?\s+(?:of\s+|de\s+)?({AnyMonth})\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex MonthDay = new($@"\b({AnyMonth})\s+(\d{{1,2}})(?:st|nd|rd|th)?\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    /// <summary>Why the answer cannot be sent, or <c>null</c>.</summary>
    public static string? Violation(string? text, IReadOnlyCollection<GuestReplyFact> facts)
    {
        ArgumentNullException.ThrowIfNull(facts);

        if (string.IsNullOrWhiteSpace(text) || text.Length > MaxLength)
            return Invalid;
        if (MessageChannelRules.ContainsContactDetails(text))
            return Contacts;

        var plain = Plain(text);
        if (SecretNearCode().IsMatch(plain))
            return Secret;

        var said = Figures.Of(plain);
        var known = Figures.Of(Plain(string.Join('\n', facts.Select(fact => fact.Text))));
        if (said.HasWordAmount || said.Amounts.Any(amount => !known.Amounts.Contains(amount)) || said.Percentages.Any(percentage => !known.Percentages.Contains(percentage)))
            return Amount;
        if (said.Dates.Any(date => !known.Dates.Contains(date)))
            return Date;
        if (said.Hours.Any(hour => !known.Hours.Contains(hour)))
            return Hour;
        if (said.Numbers.Any(number => !known.Numbers.Contains(number)))
            return Number;

        var ground = $" {SearchText.Fold(string.Join(' ', facts.Select(fact => fact.Text)))} ";
        var words = $" {SearchText.Fold(text)} ";
        if (Promises.Any(family => family.Any(word => words.Contains($" {word}", StringComparison.Ordinal)) && !family.Any(word => ground.Contains($" {word}", StringComparison.Ordinal))))
            return Promise;

        var covered = facts.SelectMany(fact => GuestRequestTopics.Of(fact.Text).Concat(fact.Topics ?? [])).ToHashSet(StringComparer.Ordinal);
        return GuestRequestTopics.Of(text).All(covered.Contains) ? null : Unsupported;
    }

    // Small letters without accents, with the signs that tell a price from an hour still in their place.
    private static string Plain(string text) =>
        new([.. text.Normalize(NormalizationForm.FormD).Where(letter => CharUnicodeInfo.GetUnicodeCategory(letter) != UnicodeCategory.NonSpacingMark).Select(char.ToLowerInvariant)]);

    // «password: abc123», «il codice è 4589», «PIN 0000».
    [GeneratedRegex(@"\b(password|passwort|kennwort|mot de passe|contrasena|codice|code|pin|combinazione|clave)\b[^\n.]{0,20}?\s?[""«:]?\s?\b(?=\w*\d)\w{3,}", RegexOptions.CultureInvariant, 1_000)]
    private static partial Regex SecretNearCode();

    [GeneratedRegex(@"(?:€|£|\$|\b(?:eur|euros?|chf|gbp|usd|franchi|franken)\b)\s*(\d[\d.,']*\d|\d)|(\d[\d.,']*\d|\d)\s*(?:€|£|\$|\b(?:eur|euros?|chf|gbp|usd|franchi|franken|francs|pounds|dollars?)\b)", RegexOptions.CultureInvariant, 1_000)]
    private static partial Regex Money();

    [GeneratedRegex(@"€|£|\$|\b(?:euros?|chf|franchi|franken|pounds|dollars?)\b", RegexOptions.CultureInvariant, 1_000)]
    private static partial Regex Currency();

    [GeneratedRegex(@"(\d+(?:[.,]\d+)?)\s*(?:%|per cento|percent|prozent|pour cent|por ciento)|(?:%|\bper cento\b|\bpercent\b|\bprozent\b|\bpour cent\b|\bpor ciento\b)", RegexOptions.CultureInvariant, 1_000)]
    private static partial Regex Percentage();

    [GeneratedRegex(@"\b(\d{4})-(\d{1,2})-(\d{1,2})\b", RegexOptions.CultureInvariant, 1_000)]
    private static partial Regex IsoDate();

    [GeneratedRegex(@"\b(\d{1,2})[/.-](\d{1,2})(?:[/.-](?:\d{4}|\d{2}))?\b(?!\s*(?:uhr|am|pm)\b)", RegexOptions.CultureInvariant, 1_000)]
    private static partial Regex SlashDate();

    [GeneratedRegex(@"\b(\d{1,2})(?:[:.h](\d{2}))?\s*(am|pm|a\.m\.|p\.m\.)(?!\w)", RegexOptions.CultureInvariant, 1_000)]
    private static partial Regex TwelveHours();

    [GeneratedRegex(@"\b([01]?\d|2[0-3])[:.h]([0-5]\d)\b", RegexOptions.CultureInvariant, 1_000)]
    private static partial Regex ClockTime();

    [GeneratedRegex(@"\b(?:ore|alle|dalle|entro le|dopo le|prima delle|at|by|from|until|after|before|um|ab|bis|a las|a partir de las|vers|des)\s+([01]?\d|2[0-3])\b(?![\d.,:/-]*\d)|\b([01]?\d|2[0-3])\s*(?:h|uhr|o clock|heures)\b", RegexOptions.CultureInvariant, 1_000)]
    private static partial Regex WholeHour();

    [GeneratedRegex(@"\d+", RegexOptions.CultureInvariant, 1_000)]
    private static partial Regex Digits();

    private sealed record Figures(HashSet<decimal> Amounts, HashSet<string> Percentages, HashSet<(int Day, int Month)> Dates, HashSet<TimeOnly> Hours, HashSet<string> Numbers, bool HasWordAmount)
    {
        // Each reading takes its own figures away, so that the cents of a price are not read again as minutes. The numbers left are those that are nothing else.
        public static Figures Of(string text)
        {
            var amounts = new HashSet<decimal>();
            var percentages = new HashSet<string>(StringComparer.Ordinal);
            var dates = new HashSet<(int, int)>();
            var hours = new HashSet<TimeOnly>();

            var left = Money().Replace(text, match => Take(() => amounts.Add(Value(match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value))));
            var hasWordAmount = Currency().IsMatch(left) && amounts.Count == 0;
            left = Percentage().Replace(left, match => Take(() => percentages.Add(match.Groups[1].Value.Replace(',', '.'))));
            left = IsoDate().Replace(left, match => Take(() => dates.Add((Whole(match, 3), Whole(match, 2)))));
            left = DayMonth.Replace(left, match => Take(() => dates.Add((Whole(match, 1), MonthOf(match.Groups[2].Value)))));
            left = MonthDay.Replace(left, match => Take(() => dates.Add((Whole(match, 2), MonthOf(match.Groups[1].Value)))));
            left = TwelveHours().Replace(left, match => Take(() => hours.Add(new TimeOnly(Whole(match, 1) % 12 + (match.Groups[3].Value[0] == 'p' ? 12 : 0), match.Groups[2].Success ? Whole(match, 2) % 60 : 0))));
            left = ClockTime().Replace(left, match => match.Value.Contains('.', StringComparison.Ordinal) && Whole(match, 2) is > 0 and <= 12 && Whole(match, 1) > 0 && !IsAfterHourWord(left, match.Index)
                ? match.Value
                : Take(() => hours.Add(new TimeOnly(Whole(match, 1), Whole(match, 2)))));
            left = SlashDate().Replace(left, match => Take(() => dates.Add((Whole(match, 1), Whole(match, 2)))));
            left = WholeHour().Replace(left, match => Take(() => hours.Add(new TimeOnly(int.Parse(match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value, CultureInfo.InvariantCulture), 0))));
            var numbers = Digits().Matches(left).Select(match => match.Value.TrimStart('0') is { Length: > 0 } number ? number : "0").ToHashSet(StringComparer.Ordinal);
            return new Figures(amounts, percentages, dates, hours, numbers, hasWordAmount);
        }

        private static string Take(Action read)
        {
            read();
            return " ";
        }

        // «12.05» is a day in one house and an hour in another: it is an hour when a word says so.
        private static bool IsAfterHourWord(string text, int index) => HourWord().IsMatch(text[Math.Max(0, index - 14)..index]);

        private static int Whole(Match match, int group) => int.Parse(match.Groups[group].Value, CultureInfo.InvariantCulture);

        private static int MonthOf(string name) => Array.FindIndex(Months, names => names.Split('|').Contains(name, StringComparer.OrdinalIgnoreCase)) + 1;

        private static decimal Value(string written)
        {
            var digits = written.Replace("'", string.Empty, StringComparison.Ordinal);
            var last = digits.LastIndexOfAny(['.', ',']);
            var isDecimal = last >= 0 && digits.Length - last - 1 is 1 or 2;
            var whole = new string([.. (isDecimal ? digits[..last] : digits).Where(char.IsAsciiDigit)]);
            return decimal.TryParse(isDecimal ? $"{whole}.{digits[(last + 1)..]}" : whole, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value) ? value : decimal.MinusOne;
        }
    }

    [GeneratedRegex(@"\b(?:ore|alle|dalle|le|delle|at|by|from|until|after|before|um|ab|bis|las)\s+$", RegexOptions.CultureInvariant, 1_000)]
    private static partial Regex HourWord();
}
