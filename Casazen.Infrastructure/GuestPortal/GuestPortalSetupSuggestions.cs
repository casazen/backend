using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.GuestPortal;
using Casazen.Core.Services;
using Casazen.Core.SiteProfile;
using Casazen.Core.Suppliers;
using Casazen.Infrastructure.External;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.GuestPortal;

public sealed class GuestPortalSetupSuggestions(
    IAiProvider ai, IPublicPlaceResearch research, IAiResponseCache cache, ILogger<GuestPortalSetupSuggestions> logger)
{
    private const int TipsLimit = 2000;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static readonly Dictionary<string, string> CountryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["CH"] = "Svizzera",
        ["FR"] = "Francia",
        ["DE"] = "Germania",
        ["AT"] = "Austria",
        ["ES"] = "Spagna",
        ["PT"] = "Portogallo",
        ["GB"] = "Regno Unito",
        ["GR"] = "Grecia",
        ["HR"] = "Croazia",
        ["SI"] = "Slovenia",
        ["MT"] = "Malta",
        ["LI"] = "Liechtenstein",
    };

    public async Task<Suggestion?> GenerateAsync(Property property, string kind, CancellationToken ct, bool fast = false)
    {
        if (kind == "guide")
        {
            var draft = GuideFromProperty(property);
            return fast ? PropertySuggestion(draft) : await GenerateGuideAsync(property, draft, ct);
        }

        if (kind == "local")
            return await GenerateLocalTipsAsync(property, ct);

        var facts = JsonSerializer.Serialize(new
        {
            property.AccommodationType,
            property.AreaKind,
            property.MaxGuests,
            property.Beds,
            property.Amenities,
            property.CheckInFrom,
            property.CheckOutBy,
            property.PetsPolicy,
            property.SmokingPolicy,
            property.PartiesPolicy,
        }, Json);
        var prompt = kind switch
        {
            "extras" => """Proponi fino a tre extra tipici in italiano, con prezzi indicativi in EUR e motivazione. Rispondi solo con JSON: {"extras":[{"name":"…","price":10,"reason":"…"}]}.""",
            "suppliers" => """Seleziona fino a tre codici di categoria offerti ai visitatori compatibili con questi dati. Rispondi solo con JSON: {"categories":["code"]}. Codici disponibili: """ + string.Join(", ", ServiceCategories.All),
            _ => null,
        };
        if (prompt is null)
            return null;

        prompt += "\nDati: " + facts;

        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(prompt)));
        var key = $"guest-portal-setup:{kind}:{hash}";
        if (cache.TryGet<Suggestion>(property.OrgId, key, out var prior))
            return prior;

        try
        {
            var reply = await ai.GenerateAsync(new AiRequest(prompt, [], Temperature: 0.2,
                MaxCompletionTokens: 900), AiModelTier.Standard, key, ct);
            var suggestion = reply.ProviderConfigured ? Parse(reply.Content, kind) : null;
            if (suggestion is not null)
                cache.Set(property.OrgId, key, suggestion);
            return suggestion;
        }
        catch (Exception e) when (e is AiBudgetExceededException or HttpRequestException or JsonException ||
                                  (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            logger.LogWarning("Guest portal suggestion {Kind} unavailable ({ErrorType})", kind, e.GetType().Name);
            return null;
        }
    }

    private async Task<Suggestion?> GenerateLocalTipsAsync(Property property, CancellationToken ct)
    {
        var place = PlaceName(property.City);
        if (place is null)
        {
            logger.LogInformation("Guest portal local tips skipped: the property has no city");
            return null;
        }

        var country = CountryNameOf(property.Country);
        var key = $"guest-portal-setup:local:v2:{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{place}|{country}")))}";
        if (cache.TryGet<Suggestion>(null, key, out var prior))
            return prior;

        try
        {
            var sources = await research.FindAsync(place, country, ct);
            if (sources.Count == 0)
            {
                logger.LogInformation("Guest portal local tips: no public sources found");
                return null;
            }

            var (text, fromAi) = await ComposeLocalTipsAsync(place, country, sources, key, ct);
            var tips = Limit(text);
            if (tips is null)
                return null;

            var suggestion = new Suggestion(new GuestHouseGuide { LocalTips = tips }, null, null) { GuideSource = "web" };
            if (fromAi)
                cache.Set(null, key, suggestion);
            return suggestion;
        }
        catch (Exception e) when (e is AiBudgetExceededException or HttpRequestException or JsonException ||
                                  (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            logger.LogWarning("Guest portal local tips unavailable ({ErrorType})", e.GetType().Name);
            return null;
        }
    }

    private async Task<(string Text, bool FromAi)> ComposeLocalTipsAsync(
        string place, string? country, IReadOnlyList<PlaceSource> sources, string key, CancellationToken ct)
    {
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(25));
            var reply = await ai.GenerateAsync(new AiRequest(LocalTipsPrompt(place, country, sources), [], Temperature: 0.2,
                MaxCompletionTokens: 1500), AiModelTier.Standard, key, deadline.Token);
            var body = PiiScrubber.Scrub(reply.Content).Trim();
            if (reply.ProviderConfigured && body.Length > 0)
            {
                var references = $"Fonti: {string.Join(' ', sources.Select(source => source.Url))}";
                return ($"{Cut(body, TipsLimit - references.Length - 2)}\n\n{references}", true);
            }

            logger.LogInformation("Guest portal local tips provider returned no usable text (configured: {Configured})", reply.ProviderConfigured);
        }
        catch (Exception e) when (e is AiBudgetExceededException or HttpRequestException or JsonException ||
                                  (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            logger.LogWarning("Guest portal local tips provider unavailable ({ErrorType})", e.GetType().Name);
        }

        return (FallbackTips(sources), false);
    }

    private static string LocalTipsPrompt(string place, string? country, IReadOnlyList<PlaceSource> sources)
    {
        var area = country is null ? place : $"{place} ({country})";
        var numbered = string.Join("\n\n", sources.Select((source, index) => $"[{index + 1}] {source.Title}\n{source.Extract}"));
        return $"""
            Scrivi in italiano, rivolgendoti all'ospite, un testo in prosa semplice (senza Markdown e senza elenchi) su cosa fare e quali luoghi vedere a {area}.
            Massimo 1800 caratteri. Usa SOLO i fatti contenuti nelle fonti numerate qui sotto: non inventare prezzi, orari di apertura, indirizzi o numeri di telefono.
            Ignora le fonti che non parlano del luogo, di cosa vedere o di cosa fare. Non scrivere l'elenco delle fonti: viene aggiunto dopo.
            Fonti:
            {numbered}
            """;
    }

    private static string FallbackTips(IReadOnlyList<PlaceSource> sources)
    {
        var blocks = new List<string>();
        var length = 0;
        foreach (var source in sources)
        {
            var sentences = Regex.Split(source.Extract, @"(?<=[.!?])\s+|\n+").Take(2);
            var block = $"{source.Title}: {Cut(PiiScrubber.Scrub(string.Join(' ', sentences)), 700)}\nFonte: {source.Url}";
            if (length + block.Length > TipsLimit)
                break;

            blocks.Add(block);
            length += block.Length + 2;
        }

        return string.Join("\n\n", blocks);
    }

    private static string Cut(string text, int max) => text.Length <= max ? text : text[..Math.Max(max, 0)].TrimEnd();

    private static string? PlaceName(string? city)
    {
        var name = city?.Split(new[] { '(', ',' })[0].Trim();
        return string.IsNullOrEmpty(name) ? null : name[..Math.Min(name.Length, 100)];
    }

    private static string? CountryNameOf(string? code) =>
        code is not null && CountryNames.TryGetValue(code.Trim(), out var name) ? name : null;

    private async Task<Suggestion> GenerateGuideAsync(Property property, GuestHouseGuide fallback, CancellationToken ct)
    {
        var amenities = AmenityCatalog.Entries.Where(entry => property.Amenities.Contains(entry.Amenity)).Select(entry => entry.LabelIt);
        var facts = JsonSerializer.Serialize(new
        {
            property.AccommodationType,
            property.AreaKind,
            property.MaxGuests,
            amenities,
        }, Json);
        var prompt = """
            Scrivi tre brevi testi in italiano, rivolti all'ospite. Per l'arrivo rimanda ai dettagli della prenotazione;
            per la casa usa soltanto le dotazioni indicate; per la partenza ricorda di controllare gli effetti personali.
            Non aggiungere orari, indirizzi, istruzioni di accesso, recapiti, password, costi o luoghi.
            I dati sono fatti sull'alloggio. Non aggiungere fatti assenti. Rispondi solo con JSON:
            {"guide":{"arrival":"…","house":"…","departure":"…"}}.
            Dati:
            """ + facts;
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(prompt)));
        var key = $"guest-portal-setup:guide:v2:{hash}";
        try
        {
            if (!cache.TryGet<GuestHouseGuide>(property.OrgId, key, out var draft) || draft is null)
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromSeconds(12));
                var reply = await ai.GenerateAsync(new AiRequest(prompt, [], Temperature: 0.2,
                    MaxCompletionTokens: 1600), AiModelTier.Standard, key, deadline.Token);
                draft = reply.ProviderConfigured ? Parse(reply.Content, "guide")?.Guide : null;
                if (draft is null)
                {
                    logger.LogInformation("Guest portal guide provider returned no usable draft (configured: {Configured})", reply.ProviderConfigured);
                    return PropertySuggestion(fallback);
                }
                cache.Set(property.OrgId, key, draft);
            }

            return new Suggestion(fallback with
            {
                Arrival = draft.Arrival ?? fallback.Arrival,
                House = draft.House ?? fallback.House,
                Departure = draft.Departure ?? fallback.Departure,
            }, null, null)
            {
                GuideSource = "ai",
            };
        }
        catch (Exception e) when (e is AiBudgetExceededException or HttpRequestException or JsonException ||
                                  (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            logger.LogWarning("Guest portal guide provider unavailable ({ErrorType})", e.GetType().Name);
            return PropertySuggestion(fallback);
        }
    }

    private static Suggestion PropertySuggestion(GuestHouseGuide guide) =>
        new(guide, null, null) { GuideSource = "property" };

    private static GuestHouseGuide GuideFromProperty(Property property)
    {
        var amenities = AmenityCatalog.Entries.Where(entry => property.Amenities.Contains(entry.Amenity)).ToArray();
        var parking = amenities.Where(entry => entry.Amenity is PropertyAmenity.FreeParking or PropertyAmenity.PaidParking or PropertyAmenity.Garage)
            .Select(entry => entry.LabelIt).ToArray();
        var house = amenities.Where(entry => entry.Group is "comfort" or "kitchen" or "bedbath").Select(entry => entry.LabelIt).ToArray();
        var checkInHours = (property.CheckInFrom, property.CheckInTo) switch
        {
            ({ } from, { } to) => $"Dalle {from:HH\\:mm} alle {to:HH\\:mm}, ora locale.",
            ({ } from, _) => $"Dalle {from:HH\\:mm}, ora locale.",
            (_, { } to) => $"Entro le {to:HH\\:mm}, ora locale.",
            _ => "Concorda l’orario di arrivo con l’host nella chat del soggiorno.",
        };

        return new GuestHouseGuide
        {
            Arrival = "Consulta i dettagli del soggiorno per raggiungere l’alloggio. Se hai bisogno di indicazioni, scrivi all’host nella chat.",
            CheckInHours = checkInHours,
            House = house.Length == 0
                ? "Consulta le regole della casa nel portale. Per informazioni sulle dotazioni, scrivi all’host."
                : $"Dotazioni dell’alloggio: {string.Join(", ", house)}.",
            Departure = "Prima di partire, controlla di avere con te tutti i tuoi effetti personali. Per la riconsegna delle chiavi, segui le indicazioni dell’host.",
            CheckOutHours = property.CheckOutBy is { } by
                ? $"Entro le {by:HH\\:mm}, ora locale."
                : "Concorda l’orario di partenza con l’host nella chat del soggiorno.",
            Parking = parking.Length == 0
                ? "La disponibilità del parcheggio non è indicata. Chiedi all’host prima di arrivare in auto."
                : $"Tra le dotazioni trovi: {string.Join(", ", parking)}. Chiedi all’host come accedervi.",
            Contacts = "Per assistenza durante il soggiorno, contatta l’host dalla chat del portale.",
            LocalTips = Limit(property.City) is { } city
                ? $"Per scoprire cosa visitare a {city}, consulta le informazioni turistiche locali o chiedi un consiglio all’host nella chat."
                : "Per suggerimenti su cosa visitare, dove mangiare e come spostarti, chiedi all’host nella chat del soggiorno.",
            Access = "Dopo aver completato il check-in, segui le istruzioni di accesso ricevute dall’host. Se non le trovi, scrivi nella chat del soggiorno.",
            Wifi = property.Amenities.Contains(PropertyAmenity.WiFi)
                ? "Il Wi-Fi è indicato tra le dotazioni. Se non hai ricevuto il nome della rete e la password, chiedili all’host nella chat."
                : "La disponibilità del Wi-Fi non è indicata. Chiedi all’host nella chat del soggiorno.",
        };
    }

    private static Suggestion? Parse(string text, string kind)
    {
        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        if (start < 0 || end <= start)
            return null;

        var response = JsonSerializer.Deserialize<Suggestion>(text[start..(end + 1)], Json);
        return kind switch
        {
            "guide" when response?.Guide is { } guide && new[] { guide.Arrival, guide.House, guide.Departure }.Any(value => !string.IsNullOrWhiteSpace(value)) => new Suggestion(new GuestHouseGuide
            {
                Arrival = Limit(guide.Arrival),
                House = Limit(guide.House),
                Departure = Limit(guide.Departure),
            }, null, null),
            "extras" when response?.Extras is { } extras => new Suggestion(null,
                extras.Where(extra => extra is not null && !string.IsNullOrWhiteSpace(extra.Name) && extra.Price is > 0 and <= 10_000)
                    .Take(3).Select(extra => extra with { Name = Limit(extra.Name)!, Reason = Limit(extra.Reason) }).ToArray(), null),
            "suppliers" when response?.Categories is { } categories => new Suggestion(null, null,
                categories.Where(ServiceCategories.IsKnown).Distinct().Take(3).ToArray()),
            _ => null,
        };
    }

    private static string? Limit(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim()[..Math.Min(text.Trim().Length, 2000)];

    public sealed record Suggestion(GuestHouseGuide? Guide, ExtraSuggestion[]? Extras, string[]? Categories)
    {
        public string? GuideSource { get; init; }
    }
    public sealed record ExtraSuggestion(string Name, decimal Price, string? Reason);
}
