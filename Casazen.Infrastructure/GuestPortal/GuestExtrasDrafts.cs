using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.GuestPortal;
using Casazen.Core.Services;
using Casazen.Core.SiteProfile;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.GuestPortal;

public sealed class GuestExtrasDrafts(IAiProvider ai, ILogger<GuestExtrasDrafts> logger)
{
    public const int MaxExtras = 3;

    private const int MaxAttempt = 5;
    private const int NameLimit = 120;
    private const int DescriptionLimit = 600;
    private const decimal MinPrice = 0.50m;
    private const decimal MaxPrice = 10_000m;

    // The facts go to the AI, never to a page: Italian letters stay readable instead of \u escapes.
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public async Task<ExtrasDraft> DraftAsync(
        Property property, IReadOnlyCollection<string> existing, string? request, int attempt, CancellationToken ct)
    {
        var taken = new HashSet<string>(existing.Select(Key), StringComparer.Ordinal);
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(20));
            var reply = await ai.GenerateAsync(
                new AiRequest(Prompt(property, existing, request), [], SystemPrompt,
                    // A new attempt follows a proposal the host refused: a warmer model proposes other extras.
                    // Capped at 1: the Anthropic API refuses a higher temperature.
                    Temperature: Math.Min(1.0, 0.4 + 0.15 * Math.Clamp(attempt, 0, MaxAttempt)),
                    MaxCompletionTokens: 1200),
                AiModelTier.Standard, "ask-extras-draft", deadline.Token);
            if (reply.ProviderConfigured && Parse(reply.Content, taken) is { Count: > 0 } extras)
                return new ExtrasDraft(extras, "ai");

            logger.LogInformation("Extras draft: the provider returned no usable extra (configured: {Configured})", reply.ProviderConfigured);
        }
        catch (Exception e) when (e is AiBudgetExceededException or HttpRequestException or JsonException ||
                                  (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            logger.LogWarning("Extras draft unavailable ({ErrorType})", e.GetType().Name);
        }

        return new ExtrasDraft(Fallback(property, taken, attempt), "property");
    }

    private const string SystemPrompt = """
        Proponi in italiano servizi extra che l'host di un affitto breve può offrire agli ospiti a pagamento dal portale ospite.
        Ogni extra ha un nome breve (massimo 60 caratteri), una descrizione per l'ospite di una o due frasi (massimo 300 caratteri)
        e un prezzo indicativo in EUR, ragionevole per il mercato italiano, che l'host rivedrà prima di pubblicarlo.
        Proponi solo servizi coerenti con i fatti forniti: niente servizi che richiedono dotazioni assenti, niente trasporti con licenza,
        niente promesse che l'host non può garantire. Non riproporre gli extra che l'host ha già.
        pricing è uno tra fixed, perNight, perGuest; calendar è earlyCheckIn solo per l'arrivo anticipato, lateCheckOut solo per la
        partenza posticipata, altrimenti none; duringStay è true per un servizio che si svolge durante il soggiorno.
        Se l'host aggiunge una richiesta, seguila solo se non contraddice queste regole.
        Rispondi solo con JSON: {"extras":[{"name":"…","description":"…","price":20,"pricing":"fixed","calendar":"none","duringStay":false}]}
        """;

    private static string Prompt(Property property, IReadOnlyCollection<string> existing, string? request)
    {
        var facts = new
        {
            tipoAlloggio = property.AccommodationType?.ToString(),
            zona = property.AreaKind?.ToString(),
            ospitiMassimi = property.MaxGuests,
            checkInDalle = property.CheckInFrom?.ToString("HH\\:mm"),
            checkOutEntro = property.CheckOutBy?.ToString("HH\\:mm"),
            animali = property.PetsPolicy?.ToString(),
            dotazioni = AmenityCatalog.Entries.Where(entry => property.Amenities.Contains(entry.Amenity)).Select(entry => entry.LabelIt),
            extraGiaPresenti = existing,
        };
        var text = $"Proponi fino a {MaxExtras} extra.\nFatti sull'alloggio: {JsonSerializer.Serialize(facts, Json)}";
        return string.IsNullOrWhiteSpace(request) ? text : $"{text}\nRichiesta dell'host: {request.Trim()}";
    }

    private static List<ExtraDraft> Parse(string? content, HashSet<string> taken)
    {
        if (string.IsNullOrWhiteSpace(content))
            return [];
        var start = content.IndexOf('{');
        var end = content.LastIndexOf('}');
        if (start < 0 || end <= start)
            return [];

        using var document = JsonDocument.Parse(content[start..(end + 1)]);
        if (document.RootElement.ValueKind != JsonValueKind.Object ||
            !TryGet(document.RootElement, "extras", out var items) || items.ValueKind != JsonValueKind.Array)
            return [];

        var result = new List<ExtraDraft>();
        foreach (var item in items.EnumerateArray())
        {
            // A malformed extra is skipped on its own: one invented kind of price must not throw away the other extras of the answer.
            if (Read(item) is not { } draft || taken.Contains(Key(draft.Name)))
                continue;

            taken.Add(Key(draft.Name));
            result.Add(draft);
            if (result.Count == MaxExtras)
                break;
        }
        return result;
    }

    private static ExtraDraft? Read(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object || Text(StringOf(item, "name"), NameLimit) is not { } name || PriceOf(item) is not { } price)
            return null;
        var rounded = decimal.Round(price, 2);
        if (rounded is < MinPrice or > MaxPrice ||
            !TryChoice(item, "pricing", GuestHostExtraPricing.Fixed, out var pricing) ||
            !TryChoice(item, "calendar", GuestHostExtraCalendar.None, out var calendar))
            return null;

        var duringStay = TryGet(item, "duringStay", out var stay) &&
                         (stay.ValueKind == JsonValueKind.True || (stay.ValueKind == JsonValueKind.String && bool.TryParse(stay.GetString(), out var yes) && yes));
        return new ExtraDraft(name, Text(StringOf(item, "description"), DescriptionLimit) ?? string.Empty, rounded, pricing, calendar,
            calendar != GuestHostExtraCalendar.EarlyCheckIn && duringStay);
    }

    private static string? StringOf(JsonElement item, string property) =>
        TryGet(item, property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static decimal? PriceOf(JsonElement item)
    {
        if (!TryGet(item, "price", out var value))
            return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number))
            return number;
        return value.ValueKind == JsonValueKind.String &&
               decimal.TryParse(value.GetString()?.Replace(',', '.'), NumberStyles.Number, CultureInfo.InvariantCulture, out var written)
            ? written
            : null;
    }

    // The model does not always keep the case of the names it was given: «Price» is still the price.
    private static bool TryGet(JsonElement item, string property, out JsonElement value)
    {
        foreach (var candidate in item.EnumerateObject())
        {
            if (string.Equals(candidate.Name, property, StringComparison.OrdinalIgnoreCase))
            {
                value = candidate.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    private static bool TryChoice<TEnum>(JsonElement item, string property, TEnum fallback, out TEnum choice) where TEnum : struct, Enum
    {
        choice = fallback;
        if (!TryGet(item, property, out var value) || value.ValueKind == JsonValueKind.Null)
            return true;
        return value.ValueKind == JsonValueKind.String && Enum.TryParse(value.GetString(), ignoreCase: true, out choice) && Enum.IsDefined(choice);
    }

    private static List<ExtraDraft> Fallback(Property property, HashSet<string> taken, int attempt)
    {
        var candidates = new List<ExtraDraft>
        {
            new("Check-in anticipato", "Arrivo prima dell’orario di check-in, se l’alloggio è pronto: l’host conferma la richiesta.",
                20m, GuestHostExtraPricing.Fixed, GuestHostExtraCalendar.EarlyCheckIn, false),
            new("Check-out posticipato", "Partenza dopo l’orario di check-out, se non ci sono altri arrivi: l’host conferma la richiesta.",
                20m, GuestHostExtraPricing.Fixed, GuestHostExtraCalendar.LateCheckOut, false),
            new("Pulizia durante il soggiorno", "Una pulizia completa dell’alloggio con cambio di lenzuola e asciugamani, nel giorno concordato con l’host.",
                40m, GuestHostExtraPricing.Fixed, GuestHostExtraCalendar.None, true),
            new("Kit di benvenuto", "Una selezione di prodotti locali per la colazione, pronta all’arrivo.",
                15m, GuestHostExtraPricing.Fixed, GuestHostExtraCalendar.None, false),
        };
        if (property.PetsPolicy is PetsPolicy.OnRequest or PetsPolicy.Yes)
            candidates.Add(new("Soggiorno con animale", "Pulizia aggiuntiva per chi viaggia con un animale domestico.",
                10m, GuestHostExtraPricing.PerNight, GuestHostExtraCalendar.None, false));

        var available = candidates.Where(candidate => !taken.Contains(Key(candidate.Name))).ToList();
        if (available.Count == 0)
            return [];

        // A refused proposal is followed by the next extras of the list, so a retry without the AI still changes something.
        var offset = attempt * MaxExtras % available.Count;
        return available.Skip(offset).Concat(available.Take(offset)).Take(MaxExtras).ToList();
    }

    private static string? Text(string? value, int limit)
    {
        var text = value?.Trim();
        if (string.IsNullOrEmpty(text))
            return null;
        return text.Length <= limit ? text : text[..limit].TrimEnd();
    }

    private static string Key(string name) => name.Trim().ToLowerInvariant();
}

public sealed record ExtraDraft(
    string Name, string Description, decimal Price, GuestHostExtraPricing Pricing, GuestHostExtraCalendar Calendar, bool DuringStay);

public sealed record ExtrasDraft(IReadOnlyList<ExtraDraft> Extras, string Source);
