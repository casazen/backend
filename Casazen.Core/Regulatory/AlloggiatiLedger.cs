namespace Casazen.Core.Regulatory;

public enum LedgerSend
{
    /// <summary>The guests were communicated: they must be in a receipt.</summary>
    Sent = 0,

    /// <summary>Nobody said they were, or they were refused: a receipt may still prove it.</summary>
    NotDeclared = 1,

    /// <summary>Partly accepted, or without an answer: they may be in the receipt, all, some or none.</summary>
    Uncertain = 2,
}

/// <param name="SentOn">The day CasaZen sent them; null when the host or the channel manager did, who may do it on the day of the arrival or on the day after.</param>
public sealed record LedgerStay(Guid Id, DateOnly Arrival, int Guests, LedgerSend Send, DateOnly? SentOn = null);

public static class LedgerCodes
{
    public const string CountDiffers = "count_differs";

    public const string ReceiptUnreadable = "receipt_unreadable";

    public const string ReceiptMissing = "receipt_missing";

    /// <summary>The numbers of some days in a row can be explained in more than one way, and no later receipt settled it.</summary>
    public const string CountOpen = "count_open";
}

/// <summary>Something a person has to look at, said once for all the stays it touches.</summary>
/// <param name="Found">The records the receipt declares; null without a receipt, or when it cannot be read.</param>
public sealed record LedgerIssue(string Code, DateOnly Day, int Expected, int? Found, IReadOnlyList<Guid> StayIds);

/// <param name="Matched">The stays the numbers prove, with the day of the receipt they are in; null when it is one of two and the number does not say which.</param>
/// <param name="Waiting">The stays whose receipt comes out tomorrow, or that the next receipts will settle.</param>
public sealed record LedgerResult(IReadOnlyDictionary<Guid, DateOnly?> Matched, IReadOnlySet<Guid> Waiting, IReadOnlyList<LedgerIssue> Issues);

/// <summary>
/// The stays of one police account against its receipts. A receipt is one for the account and the day and carries only a number, so a stay is proven when every other reading of the
/// numbers is impossible, never because a receipt of its day exists.
/// </summary>
public sealed class AlloggiatiLedger
{
    /// <summary>After these days numbers that still have two readings go to a person.</summary>
    public const int SettleDays = 3;

    private readonly Dictionary<Guid, DateOnly?> _matched = [];
    private readonly List<LedgerIssue> _issues = [];
    private readonly HashSet<Guid> _waiting = [];
    private readonly HashSet<DateOnly> _daysWithout = [];
    private readonly ILookup<DateOnly, LedgerStay> _undatedByArrival;
    private readonly ILookup<DateOnly, LedgerStay> _bySentDay;
    private readonly ILookup<DateOnly, LedgerStay> _othersByArrival;

    private List<Pending> _open = [];
    private List<LedgerStay> _turnedAway = [];
    private int _owed;

    private AlloggiatiLedger(IReadOnlyCollection<LedgerStay> stays)
    {
        _bySentDay = stays.Where(s => s is { Send: LedgerSend.Sent, SentOn: not null }).ToLookup(s => s.SentOn!.Value);
        _undatedByArrival = stays.Where(s => s is { Send: LedgerSend.Sent, SentOn: null }).ToLookup(s => s.Arrival);
        _othersByArrival = stays.Where(s => s.Send != LedgerSend.Sent).ToLookup(s => s.Arrival);
    }

    /// <summary>A stay not yet proven. <c>SurelyLate</c>: the receipt of its arrival day does not have it, for certain.</summary>
    private sealed record Pending(LedgerStay Stay, bool SurelyLate);

    public static LedgerResult Settle(IReadOnlyCollection<LedgerStay> stays, Func<DateOnly, AlloggiatiReceiptReading> receiptOf, DateOnly today)
    {
        ArgumentNullException.ThrowIfNull(stays);
        ArgumentNullException.ThrowIfNull(receiptOf);

        var ledger = new AlloggiatiLedger(stays);
        if (stays.Count > 0)
        {
            for (var day = stays.Min(s => s.SentOn is { } sent && sent < s.Arrival ? sent : s.Arrival); day < today; day = day.AddDays(1))
                ledger.Close(day, receiptOf(day));
            ledger.LeaveOpen(stays, today);
        }

        return new LedgerResult(ledger._matched, ledger._waiting, ledger._issues);
    }

    private void Close(DateOnly day, AlloggiatiReceiptReading receipt)
    {
        var dated = _bySentDay[day].ToList();
        var arriving = _undatedByArrival[day].ToList();
        var before = _turnedAway;
        _turnedAway = [];
        if (dated.Count + arriving.Count + _open.Count == 0)
        {
            if (receipt.State == AlloggiatiReceiptState.Read && receipt.Count > 0)
                Explain(day, receipt.Count, before);
            return;
        }

        if (receipt.State == AlloggiatiReceiptState.Unreadable)
        {
            TurnAway(LedgerCodes.ReceiptUnreadable, day, null, dated, arriving);
            return;
        }

        // No receipt means no communication on that day, unless CasaZen itself made one.
        if (receipt.State == AlloggiatiReceiptState.Missing && dated.Count > 0)
        {
            _issues.Add(new LedgerIssue(LedgerCodes.ReceiptMissing, day, Total(dated), null, Ids(dated)));
            dated = [];
        }

        if (receipt.State == AlloggiatiReceiptState.Missing)
            _daysWithout.Add(day);
        var code = receipt.State == AlloggiatiReceiptState.Missing ? LedgerCodes.ReceiptMissing : LedgerCodes.CountDiffers;
        int? found = receipt.State == AlloggiatiReceiptState.Missing ? null : receipt.Count;
        var expected = Total(dated) + _open.Sum(p => p.Stay.Guests) + Total(arriving);
        _owed += Total(dated) + Total(arriving) - receipt.Count;
        if (_owed < 0)
        {
            if (!Explain(day, -_owed, before))
            {
                TurnAway(code, day, found, dated, arriving, expected);
                return;
            }

            _owed = 0;
        }

        var older = _open;
        var all = older.Select(p => p.Stay).Concat(arriving).ToList();
        if (receipt.Count > Total(dated) && MayHoldOthersInstead(day, all, receipt.Count - Total(dated)))
        {
            Match(dated, day);
            TurnAway(LedgerCodes.CountOpen, day, found, [], arriving, expected);
            return;
        }

        var ways = SubsetsOf(Sizes(all), _owed);
        if (ways.Count == 0)
        {
            TurnAway(code, day, found, dated, arriving, expected);
            return;
        }

        Match(dated, day);
        var stillOut = ways.Only is { } only ? only.Select(i => all[i].Id).ToHashSet() : null;
        if (SubsetsOf(Sizes(arriving), _owed).Count == 0)
        {
            // Whatever the reading, somebody whose last receipt was this one is in none.
            if (stillOut is null)
            {
                TurnAway(code, day, found, [], arriving, expected);
                return;
            }

            var lost = older.Where(p => stillOut.Contains(p.Stay.Id)).Select(p => p.Stay).ToList();
            _issues.Add(lost.All(s => _daysWithout.Contains(s.Arrival))
                ? new LedgerIssue(LedgerCodes.ReceiptMissing, lost.Max(s => s.Arrival), Total(lost), null, Ids(lost))
                : new LedgerIssue(code, day, expected, found, Ids(lost)));
            older = older.Where(p => !stillOut.Contains(p.Stay.Id)).ToList();
            _owed -= Total(lost);
        }
        else if (OlderMayBeOut(older, arriving))
        {
            // Left alone, one stay nobody ever sent would make every later day of the same size doubtful.
            if (older.Any(p => p.Stay.Arrival <= day.AddDays(-SettleDays)))
            {
                TurnAway(LedgerCodes.CountOpen, day, found, [], arriving, expected);
                return;
            }

            _open = all.Select(s => new Pending(s, SurelyLate: false)).ToList();
            return;
        }

        foreach (var pending in older)
            _matched[pending.Stay.Id] = pending.SurelyLate ? day : null;
        if (stillOut is not null)
            Match(arriving.Where(s => !stillOut.Contains(s.Id)), day);
        _open = arriving.Where(s => stillOut?.Contains(s.Id) != false).Select(s => new Pending(s, SurelyLate: stillOut is not null)).ToList();
    }

    /// <summary>
    /// More records than expected. Stays nobody declared, refused ones or those of a receipt that did not add up yesterday may be the rest; otherwise the account sends for somebody
    /// CasaZen does not know, and that is for a person.
    /// </summary>
    private bool Explain(DateOnly day, int excess, IReadOnlyCollection<LedgerStay> turnedAway)
    {
        var others = OthersOf(day);
        var candidates = others.Concat(turnedAway).ToList();
        var ways = SubsetsOf(Sizes(candidates), excess);
        if (ways.Only is { } only)
            Match(only.Select(i => candidates[i]).Where(s => s.Send == LedgerSend.NotDeclared), day);
        return ways.Count > 0 || excess <= others.Where(s => s.Send == LedgerSend.Uncertain).Sum(s => s.Guests);
    }

    private void TurnAway(string code, DateOnly day, int? found, IReadOnlyList<LedgerStay> dated, IReadOnlyList<LedgerStay> arriving, int? expected = null)
    {
        var touched = dated.Concat(_open.Select(p => p.Stay)).Concat(arriving).ToList();
        _issues.Add(new LedgerIssue(code, day, expected ?? Total(touched), found, Ids(touched)));
        _open = [];
        _owed = 0;
        _turnedAway = [.. arriving];
    }

    private void LeaveOpen(IReadOnlyCollection<LedgerStay> stays, DateOnly today)
    {
        _waiting.UnionWith(_open.Select(p => p.Stay.Id));
        _waiting.UnionWith(stays.Where(s => s.Send == LedgerSend.Sent && (s.SentOn ?? s.Arrival) >= today).Select(s => s.Id));
    }

    private void Match(IEnumerable<LedgerStay> stays, DateOnly day)
    {
        foreach (var stay in stays)
            _matched[stay.Id] = day;
    }

    /// <summary>The guests whose outcome nobody knows may be in the receipt in the place of these: then its number proves neither.</summary>
    private bool MayHoldOthersInstead(DateOnly day, IReadOnlyList<LedgerStay> stays, int records)
    {
        var unknown = Total(OthersOf(day).Where(s => s.Send == LedgerSend.Uncertain));
        var owed = Total(stays) - records;
        var least = Math.Max(0, -owed) + 1;
        return least <= unknown && Enumerable.Range(least, unknown - least + 1).Any(held => SubsetsOf(Sizes(stays), owed + held).Count > 0);
    }

    private List<LedgerStay> OthersOf(DateOnly day) =>
        _othersByArrival[day].Concat(_othersByArrival[day.AddDays(-1)]).Where(s => !_matched.ContainsKey(s.Id)).ToList();

    private bool OlderMayBeOut(IReadOnlyList<Pending> older, IReadOnlyList<LedgerStay> arriving)
    {
        var olderSizes = Sizes(older.Select(p => p.Stay));
        var arrivingSizes = Sizes(arriving);
        return Enumerable.Range(1, _owed).Any(part => SubsetsOf(olderSizes, part).Count > 0 && SubsetsOf(arrivingSizes, _owed - part).Count > 0);
    }

    private static List<int> Sizes(IEnumerable<LedgerStay> stays) => stays.Select(s => s.Guests).ToList();

    private static int Total(IEnumerable<LedgerStay> stays) => stays.Sum(s => s.Guests);

    private static List<Guid> Ids(IEnumerable<LedgerStay> stays) => stays.Select(s => s.Id).ToList();

    /// <summary>How many groups of the numbers make the total, counted up to two, and the group when it is the only one.</summary>
    private static (int Count, IReadOnlyList<int>? Only) SubsetsOf(IReadOnlyList<int> numbers, int total)
    {
        if (total < 0 || total > numbers.Sum())
            return (0, null);

        // ways[i][t]: groups of the first i numbers that make t.
        var ways = new byte[numbers.Count + 1][];
        ways[0] = new byte[total + 1];
        ways[0][0] = 1;
        for (var i = 0; i < numbers.Count; i++)
        {
            ways[i + 1] = (byte[])ways[i].Clone();
            for (var t = numbers[i]; t <= total; t++)
                ways[i + 1][t] = (byte)Math.Min(2, ways[i + 1][t] + ways[i][t - numbers[i]]);
        }

        if (ways[^1][total] != 1)
            return (ways[^1][total], null);

        var only = new List<int>();
        for (int i = numbers.Count, left = total; i > 0; i--)
        {
            if (ways[i - 1][left] > 0)
                continue;

            only.Add(i - 1);
            left -= numbers[i - 1];
        }

        return (1, only);
    }
}
