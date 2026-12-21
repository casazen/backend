using Casazen.Core.Entities.Enums;
using Casazen.Core.GuestPortal;

namespace Casazen.Core.Assistant;

public static class HouseGuideFactSources
{
    public const string Prefix = "guide.";

    public const string CheckInHours = Prefix + "checkInHours";
    public const string Arrival = Prefix + "arrival";
    public const string CheckOutHours = Prefix + "checkOutHours";
    public const string Departure = Prefix + "departure";
    public const string Parking = Prefix + "parking";
    public const string House = Prefix + "house";
    public const string Contacts = Prefix + "contacts";
    public const string LocalTips = Prefix + "localTips";
    public const string Section = Prefix + "section";

    public static bool IsGuide(string? source) => source?.StartsWith(Prefix, StringComparison.Ordinal) == true;

    public static string FieldOf(string source) => IsGuide(source) ? source[Prefix.Length..] : source;
}

/// <summary>
/// The facts of a property that the host wrote in its house guide («Guida della casa»), pure and never stored, like <see cref="ListingKnowledgeBuilder"/>.
/// </summary>
/// <remarks>
/// <b>The reserved sections are never read.</b> The access instructions and the Wi-Fi of the guide are shown only to a guest whose identity was checked
/// (<see cref="GuestHouseGuide.ForVisitor"/>); a message to the assistant comes from a conversation where nobody checked it, so neither is a fact here.
/// The prose is read in the language asked when the guide has an up-to-date translation of it, as written otherwise.
/// </remarks>
public static class HouseGuideKnowledgeBuilder
{
    public static IReadOnlyList<ListingFact> Build(GuestHouseGuide? guide, string? language)
    {
        if (guide is null)
            return [];

        var en = ListingKnowledgeBuilder.ResolveLanguage(language) == ListingKnowledgeBuilder.English;
        var text = guide.ForLanguage(en ? ListingKnowledgeBuilder.English : ListingKnowledgeBuilder.Italian);
        var facts = new List<ListingFact>();

        void Add(KnowledgeTopic topic, string frameIt, string frameEn, string? value, string source)
        {
            if (!string.IsNullOrWhiteSpace(value))
                facts.Add(new ListingFact(topic, (en ? frameEn : frameIt) + value.Trim(), source));
        }

        Add(KnowledgeTopic.CheckIn, "Orari di check-in: ", "Check-in hours: ", text.CheckInHours, HouseGuideFactSources.CheckInHours);
        Add(KnowledgeTopic.CheckIn, "Arrivo: ", "Arrival: ", text.Arrival, HouseGuideFactSources.Arrival);
        Add(KnowledgeTopic.CheckOut, "Orari di check-out: ", "Check-out hours: ", text.CheckOutHours, HouseGuideFactSources.CheckOutHours);
        Add(KnowledgeTopic.CheckOut, "Partenza: ", "Departure: ", text.Departure, HouseGuideFactSources.Departure);
        Add(KnowledgeTopic.Parking, "Parcheggio: ", "Parking: ", text.Parking, HouseGuideFactSources.Parking);
        Add(KnowledgeTopic.HouseRules, "La casa: ", "The house: ", text.House, HouseGuideFactSources.House);
        Add(KnowledgeTopic.Contacts, "Contatti: ", "Contacts: ", text.Contacts, HouseGuideFactSources.Contacts);
        Add(KnowledgeTopic.Directions, "Consigli sulla zona: ", "Local tips: ", text.LocalTips, HouseGuideFactSources.LocalTips);

        foreach (var section in text.Content?.Sections ?? [])
        {
            if (!string.IsNullOrWhiteSpace(section.Text))
                facts.Add(new ListingFact(KnowledgeTopic.Faq, $"{section.Title.Trim()}: {section.Text.Trim()}", HouseGuideFactSources.Section));
        }

        return [.. facts.OrderBy(fact => (int)fact.Topic)];
    }
}
