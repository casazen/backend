using System.Text.Encodings.Web;
using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Services;
using Casazen.Core.SiteProfile;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Services;

public sealed class PropertyTextDrafts(
    IAiProvider ai, IPropertyListingTextService listing, ILogger<PropertyTextDrafts> logger)
{
    public const string HouseRules = "houseRules";
    public const string Listing = "listing";

    public static IReadOnlyList<string> Kinds { get; } = [HouseRules, Listing];

    private const int HouseRulesLimit = 1000;
    private const int MaxAttempt = 5;

    // The facts go to the AI, never to a page: Italian letters stay readable instead of \u escapes.
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static bool IsKind(string? kind) => kind is not null && Kinds.Contains(kind);

    public async Task<PropertyTextDraft?> DraftAsync(
        Property property, string kind, string? request, int attempt, CancellationToken ct) => kind switch
        {
            HouseRules => await HouseRulesAsync(property, request, attempt, ct),
            Listing => await ListingAsync(property, request, attempt, ct),
            _ => null,
        };

    private async Task<PropertyTextDraft> ListingAsync(Property property, string? request, int attempt, CancellationToken ct)
    {
        var suggestion = await listing.SuggestForRequestAsync(property, request, regenerate: attempt > 0, ct);
        if (suggestion is { AiUsed: true, Title: { Length: > 0 } title, Description: { Length: > 0 } description })
            return new PropertyTextDraft(Listing, Fields(("listingTitle", title), ("description", description)), "ai");

        logger.LogInformation("Listing draft of property {PropertyId} written from the data ({Reason})", property.Id, suggestion.Reason);
        return new PropertyTextDraft(Listing,
            Fields(("listingTitle", ListingTitleFallback(property)), ("description", DescriptionFallback(property))), "property");
    }

    private async Task<PropertyTextDraft> HouseRulesAsync(Property property, string? request, int attempt, CancellationToken ct)
    {
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(20));
            var reply = await ai.GenerateAsync(
                new AiRequest(HouseRulesPrompt(property, request), [], HouseRulesSystemPrompt,
                    // A new attempt follows a draft the host refused: a warmer model changes the wording instead of returning the same text.
                    Temperature: 0.3 + 0.15 * Math.Clamp(attempt, 0, MaxAttempt),
                    MaxCompletionTokens: 800),
                AiModelTier.Standard, "ask-property-draft:houseRules", deadline.Token);
            if (reply.ProviderConfigured && Clean(reply.Content, HouseRulesLimit) is { } text)
                return new PropertyTextDraft(HouseRules, Fields(("houseRules", text)), "ai");

            logger.LogInformation("House rules draft: the provider returned no usable text (configured: {Configured})", reply.ProviderConfigured);
        }
        catch (Exception e) when (e is AiBudgetExceededException or HttpRequestException or JsonException ||
                                  (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            logger.LogWarning("House rules draft unavailable ({ErrorType})", e.GetType().Name);
        }

        return new PropertyTextDraft(HouseRules, Fields(("houseRules", HouseRulesFallback(property))), "property");
    }

    private const string HouseRulesSystemPrompt = """
        Scrivi in italiano le regole della casa che l'ospite legge nell'annuncio e prima di prenotare.
        Una regola per riga, frasi brevi e cortesi, senza Markdown, senza titoli e senza simboli di elenco. Massimo 800 caratteri.
        Usa SOLO i fatti forniti. Non inventare divieti, penali, cauzioni, orari, prezzi o numeri di telefono.
        Se ci sono regole già scritte dall'host, mantienine il senso e migliorane solo la forma.
        Se l'host aggiunge una richiesta, seguila solo se non contraddice queste regole. Rispondi solo con il testo, senza commenti.
        """;

    private static string HouseRulesPrompt(Property property, string? request)
    {
        var facts = new
        {
            ospitiMassimi = property.MaxGuests,
            checkInDalle = Time(property.CheckInFrom),
            checkInEntro = Time(property.CheckInTo),
            checkOutEntro = Time(property.CheckOutBy),
            silenzioDalle = Time(property.QuietHoursFrom),
            silenzioAlle = Time(property.QuietHoursTo),
            fumo = SmokingRule(property.SmokingPolicy),
            animali = PetsRule(property.PetsPolicy),
            feste = PartiesRule(property.PartiesPolicy),
            bambini = ChildrenRule(property.ChildrenPolicy),
            regoleGiaScritte = string.IsNullOrWhiteSpace(property.HouseRules) ? null : property.HouseRules.Trim(),
        };
        var text = $"Scrivi le regole della casa.\nFatti sull'alloggio: {JsonSerializer.Serialize(facts, Json)}";
        return string.IsNullOrWhiteSpace(request) ? text : $"{text}\nRichiesta dell'host: {request.Trim()}";
    }

    private static string HouseRulesFallback(Property property)
    {
        var lines = new List<string>();
        if (property.MaxGuests > 0)
            lines.Add($"Possono soggiornare al massimo {property.MaxGuests} ospiti.");
        var checkIn = (property.CheckInFrom, property.CheckInTo) switch
        {
            ({ } from, { } to) => $"Check-in dalle {from:HH\\:mm} alle {to:HH\\:mm}",
            ({ } from, _) => $"Check-in dalle {from:HH\\:mm}",
            (_, { } to) => $"Check-in entro le {to:HH\\:mm}",
            _ => null,
        };
        var checkOut = property.CheckOutBy is { } by ? $"check-out entro le {by:HH\\:mm}" : null;
        var times = string.Join(", ", new[] { checkIn, checkOut }.OfType<string>());
        if (times.Length > 0)
            lines.Add(char.ToUpperInvariant(times[0]) + times[1..] + ".");
        if ((property.QuietHoursFrom, property.QuietHoursTo) is ({ } quietFrom, { } quietTo))
            lines.Add($"Ore di silenzio dalle {quietFrom:HH\\:mm} alle {quietTo:HH\\:mm}.");
        lines.AddRange(new[]
        {
            SmokingRule(property.SmokingPolicy), PetsRule(property.PetsPolicy),
            PartiesRule(property.PartiesPolicy), ChildrenRule(property.ChildrenPolicy),
        }.OfType<string>());
        lines.Add("Rispetta l’alloggio e i vicini; per qualsiasi dubbio scrivi all’host.");
        return string.Join("\n", lines);
    }

    private static string? SmokingRule(SmokingPolicy? policy) => policy switch
    {
        SmokingPolicy.No => "Non è consentito fumare nell’alloggio.",
        SmokingPolicy.OutdoorsOnly => "Si può fumare solo all’aperto.",
        SmokingPolicy.Yes => "È consentito fumare.",
        _ => null,
    };

    private static string? PetsRule(PetsPolicy? policy) => policy switch
    {
        PetsPolicy.No => "Non sono ammessi animali.",
        PetsPolicy.OnRequest => "Animali ammessi su richiesta: chiedi all’host prima di prenotare.",
        PetsPolicy.Yes => "Gli animali sono benvenuti.",
        _ => null,
    };

    private static string? PartiesRule(PartiesPolicy? policy) => policy switch
    {
        PartiesPolicy.No => "Non sono consentite feste o eventi.",
        PartiesPolicy.OnRequest => "Feste ed eventi solo su richiesta, con l’accordo dell’host.",
        _ => null,
    };

    private static string? ChildrenRule(ChildrenPolicy? policy) => policy switch
    {
        ChildrenPolicy.No => "L’alloggio non è adatto ai bambini.",
        ChildrenPolicy.OnRequest => "Bambini su richiesta: chiedi all’host prima di prenotare.",
        ChildrenPolicy.Yes => "I bambini sono benvenuti.",
        _ => null,
    };

    private static string ListingTitleFallback(Property property)
    {
        var type = AccommodationLabel(property.AccommodationType) ?? "Alloggio";
        var city = string.IsNullOrWhiteSpace(property.City) ? null : property.City.Trim();
        var title = city is null ? $"{type} per {property.MaxGuests} ospiti" : $"{type} a {city} per {property.MaxGuests} ospiti";
        if (title.Length > PropertyHouseRules.ListingTitleMaxLength)
            title = city is null ? type : $"{type} a {city}";
        return title.Length <= PropertyHouseRules.ListingTitleMaxLength ? title : title[..PropertyHouseRules.ListingTitleMaxLength].TrimEnd();
    }

    private static string DescriptionFallback(Property property)
    {
        var type = property.AccommodationType switch
        {
            AccommodationType.Apartment => "Un appartamento",
            AccommodationType.HouseOrVilla => "Una casa",
            AccommodationType.TrulloOrMasseria => "Una masseria",
            AccommodationType.LoftOrPenthouse => "Un loft",
            AccommodationType.RoomOrSuite => "Una camera",
            _ => "Un alloggio",
        };
        var city = string.IsNullOrWhiteSpace(property.City) ? string.Empty : $" a {property.City.Trim()}";
        var rooms = new List<string>();
        if (property.Bedrooms > 0)
            rooms.Add(property.Bedrooms == 1 ? "1 camera" : $"{property.Bedrooms} camere");
        if (property.Beds is > 0)
            rooms.Add(property.Beds == 1 ? "1 letto" : $"{property.Beds} letti");
        if (property.Bathrooms > 0)
            rooms.Add(property.Bathrooms == 1 ? "1 bagno" : $"{property.Bathrooms} bagni");
        var opening = $"{type}{city} per {property.MaxGuests} ospiti" + (rooms.Count > 0 ? $", con {string.Join(", ", rooms)}." : ".");
        var amenities = AmenityCatalog.Entries.Where(entry => property.Amenities.Contains(entry.Amenity))
            .Select(entry => entry.LabelIt.ToLowerInvariant()).Take(8).ToArray();
        var equipment = amenities.Length > 0 ? $"\n\nTra le dotazioni trovate: {string.Join(", ", amenities)}." : string.Empty;
        return opening + equipment + "\n\nPer qualsiasi domanda sul soggiorno scrivete all’host prima di prenotare.";
    }

    private static string? AccommodationLabel(AccommodationType? type) => type switch
    {
        AccommodationType.Apartment => "Appartamento",
        AccommodationType.HouseOrVilla => "Casa",
        AccommodationType.TrulloOrMasseria => "Masseria",
        AccommodationType.LoftOrPenthouse => "Loft",
        AccommodationType.RoomOrSuite => "Camera",
        _ => null,
    };

    private static string? Time(TimeOnly? time) => time?.ToString("HH\\:mm");

    private static string? Clean(string content, int limit)
    {
        var text = content.Trim();
        if (text.StartsWith("<think>", StringComparison.Ordinal) && text.IndexOf("</think>", StringComparison.Ordinal) is var end and >= 0)
            text = text[(end + "</think>".Length)..].Trim();
        text = text.Trim('`', '"', ' ', '\n', '\r');
        if (text.Length == 0)
            return null;

        return text.Length <= limit ? text : text[..limit].TrimEnd();
    }

    private static IReadOnlyDictionary<string, string> Fields(params (string Name, string Value)[] fields) =>
        fields.ToDictionary(field => field.Name, field => field.Value);
}

public sealed record PropertyTextDraft(string Kind, IReadOnlyDictionary<string, string> Fields, string Source);
