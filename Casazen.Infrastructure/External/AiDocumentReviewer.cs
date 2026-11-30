using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Infrastructure.Services;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.External;

/// <summary>
/// Reads, with the AI provider of the platform, the fields of a document the local reading did not find. It is called only for a guest who gave the explicit consent and with
/// <c>Features:CheckInAiDocumentReview</c> on: the picture leaves the process only here. <b>Fail closed</b>: a provider that is a stub, that did not receive the picture, that
/// fails or that answers something else gives nothing, and a value that does not pass the format of its field is dropped. Never a log of a picture or a value.
/// </summary>
public sealed class AiDocumentReviewer(IAiProvider provider, ILogger<AiDocumentReviewer> logger, TimeProvider? clock = null) : IDocumentAiReviewer
{
    private const string SystemPrompt =
        "You read one photo of an identity document (identity card, passport or driving licence). Answer with one JSON object and nothing else. " +
        "Use null for any value that is not clearly legible on the document: never guess, never infer a value from another one, never invent one. " +
        "Dates are yyyy-MM-dd. Names and places are written as printed, in capitals.";

    private static readonly Dictionary<string, string> Descriptions = new(StringComparer.Ordinal)
    {
        [CheckInPrefillFields.LastName] = "surname",
        [CheckInPrefillFields.FirstName] = "given names",
        [CheckInPrefillFields.Gender] = "sex, 'M' or 'F'",
        [CheckInPrefillFields.DateOfBirth] = "date of birth",
        [CheckInPrefillFields.BirthPlace] = "town of birth, without the province",
        [CheckInPrefillFields.Citizenship] = "citizenship as an ISO 3166-1 alpha-3 code",
        [CheckInPrefillFields.DocumentKind] = "'IdentityCard', 'Passport' or 'DriversLicense'",
        [CheckInPrefillFields.DocumentNumber] = "document number",
        [CheckInPrefillFields.IssuePlace] = "town of the authority that issued it",
    };

    private static readonly Regex Name = new(@"^\p{L}[\p{L} '’.-]{0,59}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex Number = new(@"^[A-Z0-9]{5,20}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex Alpha3 = new(@"^[A-Z]{3}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly string[] Kinds = ["IdentityCard", "Passport", "DriversLicense"];

    public async Task<DocumentAiReview> ReviewAsync(Stream picture, IReadOnlyList<string> missing, CancellationToken cancellationToken = default)
    {
        var wanted = missing.Where(Descriptions.ContainsKey).Distinct(StringComparer.Ordinal).ToList();
        if (wanted.Count == 0)
            return DocumentAiReview.Nothing;

        var started = Stopwatch.GetTimestamp();
        byte[]? bytes = null;
        try
        {
            bytes = await ImageBytes.ReadAllAsync(picture, CheckInDocumentLimits.MaxImageBytes, cancellationToken);
            var mediaType = MediaTypeOf(bytes);
            if (mediaType is null)
                return DocumentAiReview.Nothing;

            var prompt = "Read only these keys: " + string.Join("; ", wanted.Select(name => $"{name} ({Descriptions[name]})")) + ".";
            var request = new AiRequest(prompt, [new AiImage(mediaType, bytes)], SystemPrompt, Temperature: 0, MaxCompletionTokens: 400, DisableThinking: true);
            var answer = await provider.GenerateAsync(request, AiModelTier.Standard, "checkin-document-review:" + Guid.NewGuid().ToString("N"), cancellationToken);
            if (!answer.ProviderConfigured || answer.ImagesRead == 0)
            {
                logger.LogInformation("Document AI review: the provider did not read the picture; nothing is filled");
                return DocumentAiReview.Nothing;
            }

            var review = Validate(answer.Content, wanted, (clock ?? TimeProvider.System).GetUtcNow());
            logger.LogInformation(
                "Document AI review: requested={Requested} filled={Filled} durationMs={DurationMs}",
                wanted.Count, review.Filled.Count, (int)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            return review;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning("Document AI review failed ({ErrorType}); nothing is filled", ex.GetType().Name);
            return DocumentAiReview.Nothing;
        }
        finally
        {
            if (bytes is not null)
                ImageBytes.Zero(bytes);
        }
    }

    public async Task<bool> IsSameGuestAsync(Stream picture, string bookedFirstName, string bookedLastName, CancellationToken cancellationToken = default)
    {
        byte[]? bytes = null;
        try
        {
            bytes = await ImageBytes.ReadAllAsync(picture, CheckInDocumentLimits.MaxImageBytes, cancellationToken);
            var mediaType = MediaTypeOf(bytes);
            if (mediaType is null)
                return false;

            var prompt =
                $"The guest booked as \"{bookedFirstName} {bookedLastName}\" (given names, surname). Is the name printed on this document the same person's name? " +
                "Tolerate spacing, accents, capital letters and one or two letters misread by OCR, but not a different name. " +
                "Answer with one JSON object: {\"same\": true} or {\"same\": false}.";
            var request = new AiRequest(prompt, [new AiImage(mediaType, bytes)], SystemPrompt, Temperature: 0, MaxCompletionTokens: 40, DisableThinking: true);
            var answer = await provider.GenerateAsync(request, AiModelTier.Standard, "checkin-document-same-guest:" + Guid.NewGuid().ToString("N"), cancellationToken);
            if (!answer.ProviderConfigured || answer.ImagesRead == 0)
                return false;

            var same = SameGuestOf(answer.Content);
            logger.LogInformation("Document AI same-guest check: same={Same}", same);
            return same;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning("Document AI same-guest check failed ({ErrorType}); the name is not accepted", ex.GetType().Name);
            return false;
        }
        finally
        {
            if (bytes is not null)
                ImageBytes.Zero(bytes);
        }
    }

    internal static bool SameGuestOf(string? content)
    {
        var json = JsonObjectOf(content);
        if (json is null)
            return false;

        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("same", out var value)
                && value.ValueKind == JsonValueKind.True;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    internal static DocumentAiReview Validate(string? content, IReadOnlyList<string> wanted, DateTimeOffset now)
    {
        var json = JsonObjectOf(content);
        if (json is null)
            return DocumentAiReview.Nothing;

        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return DocumentAiReview.Nothing;

            string? Read(string name) =>
                wanted.Contains(name) && document.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                    ? value.GetString()
                    : null;

            var lastName = Text(Read(CheckInPrefillFields.LastName));
            var firstName = Text(Read(CheckInPrefillFields.FirstName));
            var gender = Gender(Read(CheckInPrefillFields.Gender));
            var birth = BirthDate(Read(CheckInPrefillFields.DateOfBirth), now);
            var birthPlace = Text(Read(CheckInPrefillFields.BirthPlace));
            var citizenship = Citizenship(Read(CheckInPrefillFields.Citizenship));
            var kind = Kind(Read(CheckInPrefillFields.DocumentKind));
            var number = DocumentNumber(Read(CheckInPrefillFields.DocumentNumber));
            var issuePlace = Text(Read(CheckInPrefillFields.IssuePlace));

            var filled = new List<string>();
            void Mark(string name, string? value)
            {
                if (value is not null)
                    filled.Add(name);
            }

            Mark(CheckInPrefillFields.LastName, lastName);
            Mark(CheckInPrefillFields.FirstName, firstName);
            Mark(CheckInPrefillFields.Gender, gender);
            Mark(CheckInPrefillFields.DateOfBirth, birth);
            Mark(CheckInPrefillFields.BirthPlace, birthPlace);
            Mark(CheckInPrefillFields.Citizenship, citizenship);
            Mark(CheckInPrefillFields.DocumentKind, kind);
            Mark(CheckInPrefillFields.DocumentNumber, number);
            Mark(CheckInPrefillFields.IssuePlace, issuePlace);
            if (filled.Count == 0)
                return DocumentAiReview.Nothing;

            return new DocumentAiReview(
                new CheckInDocumentFields(firstName, lastName, gender, birth, null, birthPlace, null, citizenship, kind, number, issuePlace),
                filled);
        }
        catch (JsonException)
        {
            return DocumentAiReview.Nothing;
        }
    }

    private static string? JsonObjectOf(string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
            return null;

        var start = content.IndexOf('{');
        var end = content.LastIndexOf('}');
        return start >= 0 && end > start ? content[start..(end + 1)] : null;
    }

    private static string? Text(string? raw)
    {
        var value = raw?.Trim();
        return value is not null && Name.IsMatch(value) ? value.ToUpperInvariant() : null;
    }

    private static string? Gender(string? raw) => raw?.Trim().ToUpperInvariant() switch
    {
        "M" or "MALE" => "Male",
        "F" or "FEMALE" => "Female",
        _ => null,
    };

    private static string? BirthDate(string? raw, DateTimeOffset now) =>
        DateOnly.TryParseExact(raw?.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
        && date >= new DateOnly(1900, 1, 1) && date <= DateOnly.FromDateTime(now.UtcDateTime)
            ? date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : null;

    private static string? Citizenship(string? raw)
    {
        var value = raw?.Trim().ToUpperInvariant();
        return value is not null && Alpha3.IsMatch(value) ? value : null;
    }

    private static string? Kind(string? raw) => Kinds.FirstOrDefault(kind => string.Equals(kind, raw?.Trim(), StringComparison.OrdinalIgnoreCase));

    private static string? DocumentNumber(string? raw)
    {
        var value = raw?.Replace(" ", string.Empty, StringComparison.Ordinal).ToUpperInvariant();
        return value is not null && Number.IsMatch(value) ? value : null;
    }

    private static string? MediaTypeOf(byte[] bytes) => bytes switch
    {
        [0xFF, 0xD8, 0xFF, ..] => "image/jpeg",
        [0x89, 0x50, 0x4E, 0x47, ..] => "image/png",
        [(byte)'R', (byte)'I', (byte)'F', (byte)'F', _, _, _, _, (byte)'W', (byte)'E', (byte)'B', (byte)'P', ..] => "image/webp",
        _ => null,
    };
}
