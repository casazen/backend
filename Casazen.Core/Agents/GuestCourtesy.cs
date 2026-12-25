using Casazen.Core.Search;

namespace Casazen.Core.Agents;

/// <summary>A message of a guest that only thanks. There is nothing in it to understand, so no AI is paid to read it.</summary>
public static class GuestCourtesy
{
    // Every word of the message has to be known and one of them has to say thanks: a word that is not here may be a request, and only the AI can tell.
    private static readonly (string Language, HashSet<string> Thanks, HashSet<string> Around)[] Languages =
    [
        ("it", Words("grazie ringrazio ringraziamo"),
            Words("mille tante infinite ancora di cuore per tutto vi ti a presto buongiorno buonasera buonanotte buona buon giornata serata ciao salve perfetto perfetta ottimo benissimo ok gentilissimi gentilissima gentilissimo")),
        ("en", Words("thanks thank"), Words("you so very much a lot again for everything hello hi good morning evening night bye perfect great ok see soon")),
        ("de", Words("danke dank"), Words("vielen schon schone herzlichen sehr fur alles hallo guten morgen abend tag tschuss perfekt super ok bis bald")),
        ("fr", Words("merci"), Words("beaucoup mille encore pour tout bonjour bonsoir bonne journee soiree au revoir parfait ok a bientot")),
        ("es", Words("gracias"), Words("muchas mil de nuevo por todo hola buenos buenas dias tardes noches adios perfecto ok hasta pronto")),
    ];

    /// <summary>The language of the thanks, or <c>null</c> when the message may say something else.</summary>
    public static string? LanguageOf(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Contains('?', StringComparison.Ordinal))
            return null;

        var words = SearchText.Fold(text).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return Languages.FirstOrDefault(known => words.Any(known.Thanks.Contains) && words.All(word => known.Thanks.Contains(word) || known.Around.Contains(word))).Language;
    }

    private static HashSet<string> Words(string words) => [.. words.Split(' ')];
}
