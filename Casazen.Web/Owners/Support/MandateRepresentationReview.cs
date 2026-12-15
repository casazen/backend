using System.Text.Json;
using System.Text.RegularExpressions;
using Casazen.Core.Services;

namespace Casazen.Web.Infrastructure;

public sealed record MandateClauseReview(string Status, string? Suggestion = null, int? Page = null, string? Excerpt = null);

internal static class MandateRepresentationReview
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(250);
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private static readonly Regex Clause = new(
        @"\b(?:mandato\s+(?<it>con|senza)\s+rappresentanza|mandate\s+(?<en>with|without)\s+representation)\b", Options, Timeout);
    private static readonly Regex Qualifier = new(
        @"\b(?:non|né|mai|salvo|tranne|limitatamente|esclus[oaie]|eccetto|solo|revoca\w*|precedente|eventuale|esempio|alternativa|oppure|ovvero|se|qualora|ipotesi|not|never|unless|except|only|previous|example|or|if|revok\w*)\b|[?☐☑]", Options, Timeout);
    private static readonly Regex Mention = new(@"\b(?:rappresentanza|representation)\b", Options, Timeout);

    // Keep the citation local. Neither page numbers nor quotes returned by the model are trusted.
    internal static MandateClauseReview Inspect(ContractText document)
    {
        var pages = document.PageTexts();
        if (pages.Count != document.Pages || document.Truncated)
            return new("unavailable");

        MandateClauseReview? candidate = null;
        var ambiguous = false;
        for (var i = 0; i < pages.Count; i++)
        {
            var page = pages[i];
            var matches = Clause.Matches(page);
            if (Mention.Matches(page).Count != matches.Count)
                ambiguous = true;
            foreach (Match match in matches)
            {
                var value = match.Groups["it"].Success ? match.Groups["it"].Value : match.Groups["en"].Value;
                var kind = value.Equals("con", StringComparison.OrdinalIgnoreCase) || value.Equals("with", StringComparison.OrdinalIgnoreCase)
                    ? "WithRepresentation" : "WithoutRepresentation";
                if (candidate is not null && candidate.Suggestion != kind)
                    return new("conflict");

                var start = page.LastIndexOfAny(['.', '!', ';'], match.Index) + 1;
                var end = page.IndexOfAny(['.', '!', ';'], match.Index + match.Length);
                var length = (end < 0 ? page.Length : end) - start;
                if (length > 512 || match.Length > 90 || Qualifier.IsMatch(page.Substring(start, length)))
                    ambiguous = true;
                candidate ??= new("suggested", kind, i + 1, match.Value);
            }
        }
        return ambiguous ? new("ambiguous") : candidate ?? new("missing");
    }

    internal static MandateClauseReview? Confirm(MandateClauseReview? review, JsonElement response)
    {
        if (review?.Suggestion is null)
            return review;
        return response.TryGetProperty("representation", out var value) && value.ValueKind == JsonValueKind.String
            && value.GetString() == review.Suggestion ? review : new("ambiguous");
    }
}
