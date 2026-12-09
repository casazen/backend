using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Casazen.Infrastructure.External;

public enum CommonsAssessment
{
    None = 0,
    Valued = 1,
    Quality = 2,
    Featured = 3,
}

public enum PlacePhotoOrigin
{
    Text = 0,
    Nearby = 1,
    Category = 2,
    Views = 3,
    PlaceImage = 4,
}

public sealed record WikidataPlace(string Id, string Label, string? CommonsCategory, string? Image, double? Latitude, double? Longitude);

public sealed record PlacePhotoQuery(string Search, PlacePhotoOrigin Origin);

public sealed record PlacePhotoHit(CommonsPhoto Photo, PlacePhotoOrigin Origin, int Order);

public static partial class CommonsPlacePhotos
{
    public const int FullHdLong = 1920;
    public const int FullHdShort = 1080;
    public const int UltraHdLong = 3840;
    public const int MaxResults = 24;
    public const int EnoughPlaceResults = 8;
    public const double MaxPortraitRatio = 1.6;
    public const int DetailCropSide = 8000;
    public const double NearSquareRatio = 1.2;

    // CirrusSearch refuses a search string longer than 300 characters.
    internal const int MaxSearchLength = 300;
    internal const string Bitmap = "filetype:bitmap filew:>1919";
    internal const string Assessed =
        "incategory:Featured_pictures_on_Wikimedia_Commons|Quality_images|Valued_images_sorted_by_promotion_date";
    private const string NearbyRadius = "5km";

    private static readonly string[] ExcludedTitleWords =
        ["map", "mappa", "stemma", "logo", "flag", "bandiera", "calcio", "football", "portrait", "ritratto", "diagram", "locator", "interior", "interno"];

    // People, clubs and teams carry a Commons category too, and a sports club named after its town is often the first match on Wikidata.
    private static readonly HashSet<string> NotAPlace = ["Q5", "Q476028", "Q847017", "Q12973014"];

    public static IReadOnlyList<PlacePhotoQuery> PlaceQueries(WikidataPlace place)
    {
        var queries = new List<PlacePhotoQuery>();
        if (CategoryTerm(place.CommonsCategory, "Views of ") is { } views)
            queries.Add(new PlacePhotoQuery(Fit($"{views} {Bitmap}"), PlacePhotoOrigin.Views));
        if (CategoryTerm(place.CommonsCategory) is { } category)
        {
            queries.Add(new PlacePhotoQuery(Fit($"{category} {Assessed} {Bitmap}"), PlacePhotoOrigin.Category));
            queries.Add(new PlacePhotoQuery(Fit($"{category} {Bitmap}"), PlacePhotoOrigin.Category));
        }
        if (place.Latitude is { } lat && place.Longitude is { } lon && Phrase(place.Label) is { } label)
        {
            var near = string.Create(CultureInfo.InvariantCulture, $"nearcoord:{NearbyRadius},{lat:0.####},{lon:0.####}");
            queries.Add(new PlacePhotoQuery(Fit($"{label} {near} {Bitmap}"), PlacePhotoOrigin.Nearby));
        }
        return queries;
    }

    public static IReadOnlyList<PlacePhotoQuery> TextQueries(string text)
    {
        var words = Words(text);
        if (words.Length == 0) return [];
        return
        [
            new PlacePhotoQuery(Fit($"{words} {Assessed} {Bitmap}"), PlacePhotoOrigin.Text),
            new PlacePhotoQuery(Fit($"{words} {Bitmap}"), PlacePhotoOrigin.Text),
        ];
    }

    // Each negative word costs characters, so they are appended one by one while the search still fits.
    internal static string Fit(string core)
    {
        var search = core.Length > MaxSearchLength ? core[..MaxSearchLength] : core;
        foreach (var word in ExcludedTitleWords)
        {
            var next = $"{search} -intitle:{word}";
            if (next.Length > MaxSearchLength) break;
            search = next;
        }
        return search;
    }

    // The user types free text: only letters, digits and a few separators reach CirrusSearch, so no keyword or regex can be injected.
    internal static string Words(string text) => Spaces().Replace(SearchSyntax().Replace(text, " "), " ").Trim();

    private static string? Phrase(string text) => Words(text) is { Length: > 0 } words ? $"\"{words}\"" : null;

    // Commons groups the landscapes of a place under «Views of <category>» where someone has sorted them; a missing category just
    // returns nothing.
    private static string? CategoryTerm(string? category, string prefix = "")
    {
        if (string.IsNullOrWhiteSpace(category)) return null;
        var name = category.Replace('"', ' ').Trim();
        if (name.StartsWith("Category:", StringComparison.OrdinalIgnoreCase)) name = name["Category:".Length..].Trim();
        return name.Length == 0 ? null : $"deepcategory:\"{prefix}{name}\"";
    }

    // Wanted only if what the import stores (the 4K rendition, or the original when smaller) is still Full HD: a narrow panorama
    // scaled to 3840 pixels wide would be a strip a few hundred pixels high.
    public static bool IsWanted(CommonsPhoto photo)
    {
        var size = photo.Mime switch
        {
            "image/jpeg" => IsFullHd(RenditionAt(photo, UltraHdLong)),
            "image/png" => photo.Width >= FullHdLong && IsFullHd(RenditionAt(photo, UltraHdLong)),
            _ => false,
        };
        return size && HasPlaceFrame(photo.Width, photo.Height) && !IsJunk(photo.Title, photo.Categories);
    }

    // A very tall frame is a tower, a column or a nave, not the place; a huge square-ish file is almost always a stitched detail
    // (a vault, a ceiling, a floor), not a view.
    public static bool HasPlaceFrame(int width, int height)
    {
        if (width <= 0 || height <= 0) return false;
        if (height > MaxPortraitRatio * width) return false;
        var longSide = Math.Max(width, height);
        return longSide <= DetailCropSide || (double)longSide / Math.Min(width, height) > NearSquareRatio;
    }

    // Commons scales a file down to the requested width and never up.
    public static (int Width, int Height) RenditionAt(CommonsPhoto photo, int width) =>
        photo.Width <= width || photo.Width <= 0
            ? (photo.Width, photo.Height)
            : (width, (int)Math.Round((double)photo.Height * width / photo.Width, MidpointRounding.AwayFromZero));

    public static bool IsFullHd((int Width, int Height) size) =>
        Math.Max(size.Width, size.Height) >= FullHdLong && Math.Min(size.Width, size.Height) >= FullHdShort;

    public static bool IsJunk(string title, IEnumerable<string> categories) =>
        Junk().IsMatch(Allowed().Replace(FileName(title), " ")) || categories.Any(c => Junk().IsMatch(Allowed().Replace(c, " ")));

    public static bool IsView(string title, IEnumerable<string> categories) =>
        View().IsMatch(FileName(title)) || categories.Any(c => View().IsMatch(c));

    private static string FileName(string title)
    {
        var name = title.StartsWith("File:", StringComparison.Ordinal) ? title["File:".Length..] : title;
        return Path.GetFileNameWithoutExtension(name).Replace('_', ' ');
    }

    public static int Score(PlacePhotoHit hit, IReadOnlyCollection<string>? placeNames = null)
    {
        var longSide = Math.Max(hit.Photo.Width, hit.Photo.Height);
        var resolution = longSide >= UltraHdLong ? 2 : longSide >= 2560 ? 1 : 0;
        // The deep category of a large place reaches the buildings of every town around it: a landscape frame is more often a view of the
        // place than a portrait one, and it fits a post or a cover without losing half of the picture.
        var landscape = hit.Photo.Width > hit.Photo.Height ? 1 : 0;
        var named = placeNames is not null && placeNames.Any(name => NamesPlace(hit.Photo.Title, name)) ? 1 : 0;
        // A view outweighs any rating: a featured town hall is still not what a post about the place needs.
        var view = hit.Origin == PlacePhotoOrigin.Views || IsView(hit.Photo.Title, hit.Photo.Categories) ? 4 : 0;
        return (int)hit.Origin + (int)hit.Photo.Assessment + resolution + landscape + named + view;
    }

    public static List<CommonsPhoto> Rank(IEnumerable<PlacePhotoHit> hits, IReadOnlyCollection<string>? placeNames = null, int take = MaxResults) =>
        hits.Where(h => IsWanted(h.Photo))
            .GroupBy(h => h.Photo.Title, StringComparer.Ordinal)
            .Select(g => g.OrderByDescending(h => h.Origin).ThenBy(h => h.Order).First())
            .OrderByDescending(h => Score(h, placeNames)).ThenByDescending(h => h.Origin).ThenBy(h => h.Order)
            .Take(take).Select(h => h.Photo).ToList();

    public static IReadOnlyCollection<string> NamesOf(WikidataPlace? place) =>
        place is null ? [] : new[] { place.Label, place.CommonsCategory }.OfType<string>().Where(n => n.Trim().Length >= 3).Distinct().ToList();

    private static bool NamesPlace(string title, string name) =>
        title.Replace('_', ' ').Contains(name.Trim(), StringComparison.OrdinalIgnoreCase);

    public static CommonsAssessment AssessmentOf(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return CommonsAssessment.None;
        var marks = value.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (marks.Any(m => m.Equals("featured", StringComparison.OrdinalIgnoreCase) || m.Equals("poty", StringComparison.OrdinalIgnoreCase)))
            return CommonsAssessment.Featured;
        if (marks.Any(m => m.Equals("quality", StringComparison.OrdinalIgnoreCase))) return CommonsAssessment.Quality;
        return marks.Any(m => m.Equals("valued", StringComparison.OrdinalIgnoreCase)) ? CommonsAssessment.Valued : CommonsAssessment.None;
    }

    public static IReadOnlyList<string> SearchIds(JsonElement root) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty("search", out var search) && search.ValueKind == JsonValueKind.Array
            ? search.EnumerateArray().Select(e => Text(e, "id")).OfType<string>().Where(IsItemId).ToList()
            : [];

    // The first entity with coordinates wins (a comune, a lake, a monument); then any place-like one with a Commons category.
    public static WikidataPlace? PlaceOf(JsonElement root, IReadOnlyList<string> order)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("entities", out var entities) || entities.ValueKind != JsonValueKind.Object)
            return null;
        var places = new List<WikidataPlace>();
        foreach (var id in order)
        {
            if (!entities.TryGetProperty(id, out var entity) || entity.ValueKind != JsonValueKind.Object) continue;
            var claims = entity.TryGetProperty("claims", out var c) ? c : default;
            if (Values(claims, "P31").Select(v => Text(v, "id")).Any(type => type is not null && NotAPlace.Contains(type))) continue;
            var label = Label(entity, "it") ?? Label(entity, "en");
            if (label is null) continue;
            var category = Values(claims, "P373").Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString()).FirstOrDefault();
            var image = Values(claims, "P18").Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString()).FirstOrDefault();
            var coordinates = Values(claims, "P625").FirstOrDefault();
            places.Add(new WikidataPlace(id, label, category, image, Coordinate(coordinates, "latitude"), Coordinate(coordinates, "longitude")));
        }
        return places.FirstOrDefault(p => p.Latitude is not null && (p.CommonsCategory is not null || p.Image is not null)) ??
               places.FirstOrDefault(p => p.CommonsCategory is not null);
    }

    private static bool IsItemId(string id) => id.Length > 1 && id[0] == 'Q' && id[1..].All(char.IsAsciiDigit);

    private static string? Label(JsonElement entity, string language) =>
        entity.TryGetProperty("labels", out var labels) && labels.ValueKind == JsonValueKind.Object && labels.TryGetProperty(language, out var label)
            ? Text(label, "value")
            : null;

    private static IEnumerable<JsonElement> Values(JsonElement claims, string property)
    {
        if (claims.ValueKind != JsonValueKind.Object || !claims.TryGetProperty(property, out var statements) || statements.ValueKind != JsonValueKind.Array)
            yield break;
        foreach (var statement in statements.EnumerateArray())
        {
            if (statement.TryGetProperty("mainsnak", out var snak) && snak.ValueKind == JsonValueKind.Object &&
                snak.TryGetProperty("datavalue", out var data) && data.ValueKind == JsonValueKind.Object && data.TryGetProperty("value", out var value))
                yield return value;
        }
    }

    private static double? Coordinate(JsonElement value, string key) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var number) && number.ValueKind == JsonValueKind.Number
            ? number.GetDouble()
            : null;

    private static string? Text(JsonElement value, string key) => value.ValueKind == JsonValueKind.Object &&
        value.TryGetProperty(key, out var child) && child.ValueKind == JsonValueKind.String ? child.GetString() : null;

    [GeneratedRegex(@"[^\p{L}\p{N}\s'’.,-]")]
    private static partial Regex SearchSyntax();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    // A Blue Flag is an award for clean beaches, not a flag: its category holds some of the best seaside photos.
    [GeneratedRegex(@"blue flag|bandiera blu", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Allowed();

    [GeneratedRegex(
        @"(?<!\p{L})(" +
        @"maps?|mappa|mappe|cartina|cartine|locator|stemma|stemmi|coats? of arms|blasons?|wappen|flags?|bandiera|bandiere|logos?|loghi|" +
        @"diagrams?|diagramma|charts?|grafico|grafici|infographics?|documents?|documento|documenti|scans?|scanned|scansione|" +
        @"stamps?|francobollo|francobolli|banknotes?|banconota|banconote|postcards?|cartolina|cartoline|paintings?|dipinto|dipinti|" +
        @"drawings?|disegno|disegni|engravings?|incisione|incisioni|illustrations?|screenshots?|floor plans?|" +
        @"people|persone|portraits?|ritratto|ritratti|selfies?|men|women|footballers?|calciatori|calciatore|football|soccer|calcio|" +
        @"futsal|matches|match|partita|teams?|squadra|squadre|players?|giocatori|giocatore|sportspeople|athletes?|atleti|" +
        @"politicians?|politici|mayors?|sindaco|actors?|actresses|attori|attrici|musicians?|singers?|cantanti|" +
        @"basketball|pallacanestro|volleyball|pallavolo|rugby|cyclists?|ciclismo|" +
        @"interiors?|interno|interni|altars?|altare|altari|crucifix(es)?|crocifiss[oi]|vaults?|volta|frescos?|frescoes|affresco|affreschi|" +
        @"organs?|organo|organi|naves|navata|navate|church nave|apses?|abside|absidi|ceilings?|soffitto|soffitti|pulpits?|pulpito|" +
        @"museum exhibits?|exhibits|reperto|reperti|sculptures?|scultura|sculture|statues?|statua|details?|dettaglio|dettagli|" +
        @"tombs?|tomba|tombe|coins?|moneta|monete|inscriptions?|iscrizione|iscrizioni|lapide|lapidi|plaques?|memorial tablets?|" +
        @"air ?shows?|frecce tricolori|aircraft|airplanes?|aeroplanes?|aereo|aerei|car races?|auto races?|motor racing|rally|" +
        @"boat races?|regatt?as?|regate|concerts?|concerto|concerti|hotels?|albergo|alberghi|restaurants?|ristorante|ristoranti|" +
        @"trattoria|pizzeria|shops?|negozio|negozi|stores?" +
        @")(?!\p{L})",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Junk();

    [GeneratedRegex(
        @"(?<!\p{L})(" +
        @"views? (of|from|over|on)|veduta|vedute|vista|panoramas?|panoramic|panoramica|panoramiche|landscapes?|paesaggio|paesaggi|aerial|aerea|aeree|" +
        @"skylines?|sunsets?|tramonto|tramonti|beach(es)?|spiaggia|spiagge|lungolago|lakefront|waterfront|harbou?rs?|porto|" +
        @"old town|centro storico" +
        @")(?!\p{L})",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex View();
}
