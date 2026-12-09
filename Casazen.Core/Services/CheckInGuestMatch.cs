using Casazen.Core.Entities;
using Casazen.Core.Regulatory;

namespace Casazen.Core.Services;

public static class CheckInGuestMatch
{
    public static bool SameName(string? booked, string? entered) =>
        string.Equals(AlloggiatiRecordRules.NormalizeDescription(booked), AlloggiatiRecordRules.NormalizeDescription(entered), StringComparison.Ordinal);

    private static bool OneMisreadLetter(string booked, string read)
    {
        if (booked.Length < 3)
            return false;

        if (booked.Length == read.Length)
            return booked.Zip(read).Count(pair => pair.First != pair.Second) == 1;

        var (longer, shorter) = booked.Length > read.Length ? (booked, read) : (read, booked);
        if (shorter.Length < 3 || longer.Length - shorter.Length != 1)
            return false;

        var index = 0;
        while (index < shorter.Length && longer[index] == shorter[index])
            index++;

        return longer.AsSpan(index + 1).SequenceEqual(shorter.AsSpan(index));
    }

    /// <summary>
    /// The one booked guest whose full name is at most two letters away from the name read on the document, when no name matched exactly. Two equally near
    /// guests are not chosen: the caller then asks nothing and the guest is refused as before.
    /// </summary>
    public static StayGuest? Nearest(IReadOnlyList<StayGuest> roster, CheckInDocumentFields fields)
    {
        var given = AlloggiatiRecordRules.NormalizeDescription(fields.FirstName);
        var surname = AlloggiatiRecordRules.NormalizeDescription(fields.LastName);
        if (given.Length + surname.Length < 3)
            return null;

        // The AI reading can put the surname and the given names the other way round: both orders are compared.
        var ranked = roster
            .Select(row =>
            {
                var bookedFirst = AlloggiatiRecordRules.NormalizeDescription(row.FirstName);
                var bookedLast = AlloggiatiRecordRules.NormalizeDescription(row.LastName);
                var distance = Math.Min(Distance(given + surname, bookedFirst + bookedLast), Distance(surname + given, bookedFirst + bookedLast));
                return (Guest: row, Distance: distance);
            })
            .OrderBy(pair => pair.Distance)
            .ToList();
        if (ranked.Count == 0 || ranked[0].Distance > 2)
            return null;
        return ranked.Count > 1 && ranked[1].Distance == ranked[0].Distance ? null : ranked[0].Guest;
    }

    private static int Distance(string a, string b)
    {
        var previous = Enumerable.Range(0, b.Length + 1).ToArray();
        for (var i = 1; i <= a.Length; i++)
        {
            var current = new int[b.Length + 1];
            current[0] = i;
            for (var j = 1; j <= b.Length; j++)
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            previous = current;
        }

        return previous[b.Length];
    }

    public static (int Position, bool Confirm)? Find(IReadOnlyList<StayGuest> roster, CheckInDocumentFields fields)
    {
        var first = AlloggiatiRecordRules.NormalizeDescription(fields.FirstName);
        var last = AlloggiatiRecordRules.NormalizeDescription(fields.LastName);
        if (first.Length == 0 || last.Length == 0)
            return null;

        var matches = new List<(int Position, bool Confirm)>();
        foreach (var row in roster)
        {
            var bookedFirst = AlloggiatiRecordRules.NormalizeDescription(row.FirstName);
            var bookedLast = AlloggiatiRecordRules.NormalizeDescription(row.LastName);
            if (first == bookedFirst && last == bookedLast)
                matches.Add((row.Position, false));
            else if ((last == bookedLast && OneMisreadLetter(bookedFirst, first)) ||
                (first == bookedFirst && OneMisreadLetter(bookedLast, last)))
                matches.Add((row.Position, true));
        }

        var candidates = matches.Any(m => !m.Confirm) ? matches.Where(m => !m.Confirm).ToList() : matches;
        return candidates.Count == 1 ? candidates[0] : null;
    }
}
