namespace Casazen.Core.Services;

public interface IDocumentAiReviewer
{
    Task<DocumentAiReview> ReviewAsync(
        Stream picture,
        IReadOnlyList<string> missing,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Whether the name printed on the document is the name of the booked guest, tolerating the letters the local reading misreads. Only an explicit yes counts: anything else is <c>false</c>.
    /// </summary>
    Task<bool> IsSameGuestAsync(
        Stream picture,
        string bookedFirstName,
        string bookedLastName,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// What the AI reading gave for the fields the local reading missed: only values that passed the format rules, named in <see cref="Filled"/> like
/// <see cref="CheckInPrefillFields"/>. <b>Personal data</b>: <see cref="ToString"/> leaves the values out.
/// </summary>
public sealed record DocumentAiReview(CheckInDocumentFields? Fields, IReadOnlyList<string> Filled)
{
    public static DocumentAiReview Nothing { get; } = new(null, []);

    public override string ToString() => $"DocumentAiReview {{ Filled = {Filled.Count} }}";

    public CheckInDocumentFields? FillMissing(CheckInDocumentFields? current)
    {
        if (Fields is null || Filled.Count == 0)
            return current;

        if (current is null)
            return Fields;

        static string? Keep(string? existing, string? reviewed) => string.IsNullOrWhiteSpace(existing) ? reviewed : existing;

        return current with
        {
            FirstName = Keep(current.FirstName, Fields.FirstName),
            LastName = Keep(current.LastName, Fields.LastName),
            Gender = Keep(current.Gender, Fields.Gender),
            DateOfBirth = Keep(current.DateOfBirth, Fields.DateOfBirth),
            BirthPlace = Keep(current.BirthPlace, Fields.BirthPlace),
            Citizenship = Keep(current.Citizenship, Fields.Citizenship),
            DocumentKind = Keep(current.DocumentKind, Fields.DocumentKind),
            DocumentNumber = Keep(current.DocumentNumber, Fields.DocumentNumber),
            IssuePlace = Keep(current.IssuePlace, Fields.IssuePlace),
        };
    }
}
