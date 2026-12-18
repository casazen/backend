using System.Globalization;
using Casazen.Core.Identity.Contracts;
using Casazen.Core.Utilities;

namespace Casazen.Infrastructure.Identity.Services;

public static class IdentityRegisterCsv
{
    public const string ContentType = "text/csv; charset=utf-8";

    public static readonly IReadOnlyList<string> Header =
    [
        "sequence", "recorded_at_utc", "booking_id", "property", "action", "method", "operator", "guest",
        "first_name", "last_name", "birth_date", "nationality", "document_type", "document_number", "issuing_country", "issue_place", "document_expiry",
        "note", "evidence", "channels", "entry_hash", "payload_intact",
    ];

    public static string FileName(DateTime exportedAtUtc) =>
        $"identity-register-{exportedAtUtc.ToString("yyyyMMdd-HHmm", CultureInfo.InvariantCulture)}.csv";

    // The last row states whether the hash chain of the whole register held when the file was made, so a printed or archived copy carries
    // its own integrity statement next to the hashes an inspector can recompute.
    public static byte[] Write(IdentityRegisterPage page) =>
        CsvWriter.Write(Rows(page), IdentityRegisterQuery.ExportLimit + 3);

    private static IEnumerable<IReadOnlyList<object?>> Rows(IdentityRegisterPage page)
    {
        yield return Header.Cast<object?>().ToList();
        foreach (var row in page.Items.OrderBy(r => r.Sequence))
            yield return Row(row);

        yield return [];
        yield return
        [
            "chain_intact", page.Chain.Intact ? "yes" : "no",
            "entries", page.Chain.Entries,
            "first_broken_sequence", page.Chain.FirstBrokenSequence,
        ];
    }

    private static IReadOnlyList<object?> Row(IdentityRegisterRow row)
    {
        var payload = row.Payload;
        var document = payload?.Document;
        return
        [
            row.Sequence,
            row.CreatedAt.ToString("yyyy-MM-ddTHH:mm:ss.ffffffZ", CultureInfo.InvariantCulture),
            row.BookingId.ToString(),
            row.PropertyName,
            row.Action,
            row.Method,
            payload?.ActorName ?? row.ActorUserId,
            payload?.GuestName,
            document?.FirstName,
            document?.LastName,
            document?.BirthDate,
            document?.Nationality,
            document?.DocumentType,
            document?.DocumentNumber,
            document?.IssuingCountry,
            document?.IssuePlace,
            document?.ExpiryDate,
            payload?.Note,
            payload is null ? null : string.Join(' ', payload.Evidence.Select(e => $"{e.Kind}:{e.Source}:{e.Sha256}")),
            payload is null ? null : string.Join(' ', payload.Channels),
            row.EntryHash,
            row.PayloadIntact ? "yes" : "no",
        ];
    }
}
