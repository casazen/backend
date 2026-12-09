using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Services;
using Casazen.Core.SiteProfile;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.GuestPortal;

public sealed class GuestGuideSectionDrafts(
    IAiProvider ai, GuestPortalSetupSuggestions suggestions, ILogger<GuestGuideSectionDrafts> logger)
{
    public const string Arrival = "arrival";
    public const string House = "house";
    public const string Departure = "departure";
    public const string Parking = "parking";
    public const string LocalTips = "localTips";
    public const string CheckInHours = "checkInHours";
    public const string CheckOutHours = "checkOutHours";

    public static IReadOnlyList<string> Sections { get; } = [Arrival, House, Departure, Parking, LocalTips, CheckInHours, CheckOutHours];

    private const int TextLimit = 2000;
    private const int ShortLimit = 1000;
    private const int MaxAttempt = 5;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static bool IsSection(string? section) => section is not null && Sections.Contains(section);

    public async Task<GuideSectionDraft?> DraftAsync(
        Property property, string section, string? request, int attempt, CancellationToken ct)
    {
        if (!IsSection(section))
            return null;

        if (section == LocalTips)
        {
            var tips = await suggestions.GenerateAsync(property, "local", ct);
            return tips?.Guide?.LocalTips is { Length: > 0 } text ? new GuideSectionDraft(section, text, "web") : null;
        }

        var fallback = Fallback(property, section);
        var limit = section is Parking or CheckInHours or CheckOutHours ? ShortLimit : TextLimit;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(20));
            var reply = await ai.GenerateAsync(
                new AiRequest(Prompt(property, section, request), [], SystemPrompt(limit),
                    // A new attempt follows a draft the host refused: a warmer model changes the wording instead of returning the same text.
                    // Capped at 1: the Anthropic API refuses a higher temperature.
                    Temperature: Math.Min(1.0, 0.3 + 0.15 * Math.Clamp(attempt, 0, MaxAttempt)),
                    MaxCompletionTokens: 1200),
                AiModelTier.Standard, $"ask-guide-draft:{section}", deadline.Token);
            var text = reply.ProviderConfigured ? Clean(reply.Content, limit) : null;
            if (text is not null)
                return new GuideSectionDraft(section, text, "ai");

            logger.LogInformation("Guide draft {Section}: the provider returned no usable text (configured: {Configured})",
                section, reply.ProviderConfigured);
        }
        catch (Exception e) when (e is AiBudgetExceededException or HttpRequestException or JsonException ||
                                  (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            logger.LogWarning("Guide draft {Section} unavailable ({ErrorType})", section, e.GetType().Name);
        }

        return new GuideSectionDraft(section, fallback, "property");
    }

    private static string SystemPrompt(int limit) => $"""
        Scrivi in italiano un testo per la guida della casa che l'host mostra all'ospite, dando del tu all'ospite.
        Prosa semplice in paragrafi brevi, senza Markdown, senza titoli e senza elenchi puntati. Massimo {limit - 200} caratteri.
        Usa SOLO i fatti forniti. Non inventare indirizzi, nomi, codici, password, numeri di telefono, prezzi, orari o luoghi.
        Quando manca un dato utile (per esempio l'orario o come si ritirano le chiavi), invita l'ospite a chiederlo all'host nella chat del soggiorno.
        Se l'host aggiunge una richiesta, seguila solo se non contraddice queste regole. Rispondi solo con il testo, senza commenti.
        """;

    private static string Prompt(Property property, string section, string? request)
    {
        var amenities = AmenityCatalog.Entries.Where(entry => property.Amenities.Contains(entry.Amenity)).ToArray();
        var parking = amenities.Where(entry => entry.Amenity is PropertyAmenity.FreeParking or PropertyAmenity.PaidParking or PropertyAmenity.Garage)
            .Select(entry => entry.LabelIt).ToArray();
        object facts = section switch
        {
            Arrival => new
            {
                tipoAlloggio = AccommodationLabel(property.AccommodationType),
                zona = AreaLabel(property.AreaKind),
                piano = property.FloorLevel,
                ascensore = property.Amenities.Contains(PropertyAmenity.Elevator),
                checkInAutonomo = property.Amenities.Contains(PropertyAmenity.SelfCheckIn),
                checkInDalle = Time(property.CheckInFrom),
                checkInEntro = Time(property.CheckInTo),
                parcheggio = parking,
                checkInOnline = "prima dell'arrivo l'ospite completa il check-in online dal link ricevuto",
            },
            House => new
            {
                tipoAlloggio = AccommodationLabel(property.AccommodationType),
                ospitiMassimi = property.MaxGuests,
                camere = property.Bedrooms,
                bagni = property.Bathrooms,
                letti = property.Beds,
                dotazioni = amenities.Where(entry => entry.Group is "comfort" or "kitchen" or "bedbath").Select(entry => entry.LabelIt),
                silenzioDalle = Time(property.QuietHoursFrom),
                silenzioAlle = Time(property.QuietHoursTo),
                fumo = property.SmokingPolicy?.ToString(),
                animali = property.PetsPolicy?.ToString(),
                feste = property.PartiesPolicy?.ToString(),
            },
            Departure => new
            {
                checkOutEntro = Time(property.CheckOutBy),
                tipoAlloggio = AccommodationLabel(property.AccommodationType),
                lavastoviglie = property.Amenities.Contains(PropertyAmenity.Dishwasher),
            },
            CheckInHours => new
            {
                checkInDalle = Time(property.CheckInFrom),
                checkInEntro = Time(property.CheckInTo),
                checkInAutonomo = property.Amenities.Contains(PropertyAmenity.SelfCheckIn),
            },
            CheckOutHours => new
            {
                checkOutEntro = Time(property.CheckOutBy),
            },
            _ => new
            {
                parcheggio = parking,
                zona = AreaLabel(property.AreaKind),
            },
        };

        var task = section switch
        {
            Arrival => "Scrivi le istruzioni di arrivo: come prepararsi, orari di check-in, check-in online, cosa fare all'arrivo e come chiedere aiuto.",
            House => "Scrivi la presentazione della casa: dotazioni utili, regole di convivenza e ore di silenzio se indicate.",
            Departure => "Scrivi le istruzioni di partenza: orario di check-out, cosa controllare prima di uscire e come lasciare l'alloggio.",
            CheckInHours => "Scrivi la risposta automatica della chat quando l'ospite chiede a che ora può fare il check-in: al massimo tre frasi, con gli orari se ci sono e come avvisare l'host se arriva fuori orario.",
            CheckOutHours => "Scrivi la risposta automatica della chat quando l'ospite chiede entro che ora lasciare l'alloggio: al massimo tre frasi, con l'orario se c'è e come chiedere all'host una partenza più tardi.",
            _ => "Scrivi le indicazioni sul parcheggio: cosa è disponibile e cosa chiedere all'host prima di arrivare in auto.",
        };
        var text = $"{task}\nFatti sull'alloggio: {JsonSerializer.Serialize(facts, Json)}";
        return string.IsNullOrWhiteSpace(request) ? text : $"{text}\nRichiesta dell'host: {request.Trim()}";
    }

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

    private static string? Time(TimeOnly? time) => time?.ToString("HH\\:mm");

    private static string? AccommodationLabel(AccommodationType? type) => type switch
    {
        AccommodationType.Apartment => "appartamento",
        AccommodationType.HouseOrVilla => "casa o villa",
        AccommodationType.TrulloOrMasseria => "trullo o masseria",
        AccommodationType.LoftOrPenthouse => "loft o attico",
        AccommodationType.RoomOrSuite => "camera o suite",
        _ => null,
    };

    private static string? AreaLabel(PropertyAreaKind? area) => area switch
    {
        PropertyAreaKind.Country => "campagna",
        PropertyAreaKind.Coast => "mare",
        PropertyAreaKind.Historic => "centro storico",
        _ => null,
    };

    private static string Fallback(Property property, string section)
    {
        var parking = AmenityCatalog.Entries
            .Where(entry => property.Amenities.Contains(entry.Amenity) &&
                            entry.Amenity is PropertyAmenity.FreeParking or PropertyAmenity.PaidParking or PropertyAmenity.Garage)
            .Select(entry => entry.LabelIt.ToLowerInvariant()).ToArray();
        switch (section)
        {
            case Arrival:
                {
                    var hours = (property.CheckInFrom, property.CheckInTo) switch
                    {
                        ({ } from, { } to) => $"Il check-in è dalle {from:HH\\:mm} alle {to:HH\\:mm}, ora locale.",
                        ({ } from, _) => $"Il check-in è dalle {from:HH\\:mm}, ora locale.",
                        (_, { } to) => $"Il check-in è entro le {to:HH\\:mm}, ora locale.",
                        _ => "Concorda l’orario di arrivo con l’host nella chat del soggiorno.",
                    };
                    var access = property.Amenities.Contains(PropertyAmenity.SelfCheckIn)
                        ? "L’alloggio ha il check-in autonomo: dopo il check-in online ricevi le indicazioni per entrare."
                        : "Al tuo arrivo, segui le indicazioni dell’host per il ritiro delle chiavi.";
                    var floor = property.FloorLevel is { } level and > 0
                        ? $" L’alloggio è al piano {level}{(property.Amenities.Contains(PropertyAmenity.Elevator) ? ", con ascensore" : string.Empty)}."
                        : string.Empty;
                    var car = parking.Length > 0
                        ? $" Se arrivi in auto, tra le dotazioni trovi: {string.Join(", ", parking)}."
                        : " Se arrivi in auto, chiedi all’host dove parcheggiare.";
                    return $"Prima di partire, completa il check-in online dal link che hai ricevuto. {hours}\n\n{access}{floor}{car}\n\nPer qualsiasi dubbio scrivi all’host nella chat del soggiorno.";
                }
            case House:
                {
                    var house = AmenityCatalog.Entries
                        .Where(entry => property.Amenities.Contains(entry.Amenity) && entry.Group is "comfort" or "kitchen" or "bedbath")
                        .Select(entry => entry.LabelIt.ToLowerInvariant()).ToArray();
                    var quiet = (property.QuietHoursFrom, property.QuietHoursTo) is ({ } from, { } to)
                        ? $" Rispetta le ore di silenzio dalle {from:HH\\:mm} alle {to:HH\\:mm}."
                        : string.Empty;
                    return (house.Length == 0
                        ? "Benvenuto! Trovi le regole della casa nel portale."
                        : $"Benvenuto! In casa trovi: {string.Join(", ", house)}.") + quiet +
                           " Per qualsiasi domanda sulle dotazioni scrivi all’host nella chat del soggiorno.";
                }
            case CheckInHours:
                return (property.CheckInFrom, property.CheckInTo) switch
                {
                    ({ } from, { } to) => $"Il check-in è dalle {from:HH\\:mm} alle {to:HH\\:mm}, ora locale.",
                    ({ } from, _) => $"Il check-in è dalle {from:HH\\:mm}, ora locale.",
                    (_, { } to) => $"Il check-in è entro le {to:HH\\:mm}, ora locale.",
                    _ => "L’orario di arrivo si concorda con l’host.",
                } + " Se pensi di arrivare fuori orario, avvisa l’host nella chat del soggiorno.";
            case CheckOutHours:
                return (property.CheckOutBy is { } checkOut
                    ? $"Il check-out è entro le {checkOut:HH\\:mm}, ora locale."
                    : "L’orario di partenza si concorda con l’host.") +
                    " Se vuoi partire più tardi, chiedilo all’host nella chat del soggiorno.";
            case Departure:
                return (property.CheckOutBy is { } by
                    ? $"Il check-out è entro le {by:HH\\:mm}, ora locale."
                    : "Concorda l’orario di partenza con l’host nella chat del soggiorno.") +
                    " Prima di uscire controlla di avere con te tutti i tuoi effetti personali, chiudi finestre e luci. Per la riconsegna delle chiavi segui le indicazioni dell’host.";
            default:
                return parking.Length > 0
                    ? $"Tra le dotazioni dell’alloggio trovi: {string.Join(", ", parking)}. Chiedi all’host come accedervi prima di arrivare."
                    : "La disponibilità del parcheggio non è indicata. Chiedi all’host prima di arrivare in auto.";
        }
    }
}

public sealed record GuideSectionDraft(string Section, string Text, string Source);
