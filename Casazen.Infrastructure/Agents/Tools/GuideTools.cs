using System.Globalization;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Enums;
using Casazen.Core.Features;
using Casazen.Core.GuestPortal;
using Casazen.Core.GuestPortal.Contracts;
using Casazen.Core.Services;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Infrastructure.Data;

namespace Casazen.Infrastructure.Agents.Tools;

public static class GuideToolCodes
{
    public const string Read = "guide.read";
    public const string Complete = "guide.complete";
    public const string Saved = "guide.saved";
    public const string SectionFilled = "guide.section_filled";
    public const string PrivateData = "guide.private_data";
    public const string TooLong = "guide.too_long";
    public const string Changed = "guide.changed";
    public const string NotFinished = "guide.not_finished";
    public const string NotSaid = "guide.not_said";
}

/// <param name="Ask">What to ask the person who knows the house, when CasaZen does not know it already.</param>
public sealed record GuideSection(string Key, int MaxLength, string Ask, Func<GuestHouseGuide, string?> Read, Func<GuestHouseGuide, string, GuestHouseGuide> Write);

/// <summary>
/// The parts of the guide an agent may write, in the order it asks for them. How to enter, the password of the network and the contacts are not here: they are secrets or personal
/// data, and the person writes them in the page.
/// </summary>
public static class GuideSections
{
    internal const string FreeParking = "There is free parking.";
    internal const string PaidParking = "There is parking, to be paid.";
    internal const string Garage = "There is a garage.";

    public static IReadOnlyList<GuideSection> All { get; } =
    [
        new("arrival", 2_000, "How do the guests reach the house: address in words, floor, door, bell, the nearest stop?", guide => guide.Arrival, (guide, text) => guide with { Arrival = text }),
        new("checkInHours", 1_000, "From which hour to which hour can the guests enter, and what if they are late?", guide => guide.CheckInHours, (guide, text) => guide with { CheckInHours = text }),
        new("parking", 1_000, "Where do the guests park, and is it free?", guide => guide.Parking, (guide, text) => guide with { Parking = text }),
        new("house", 2_000, "What must the guests know about the house: heating, hot water, appliances, waste, noise?", guide => guide.House, (guide, text) => guide with { House = text }),
        new("departure", 2_000, "What do the guests do before leaving: keys, waste, windows, lights?", guide => guide.Departure, (guide, text) => guide with { Departure = text }),
        new("checkOutHours", 1_000, "By which hour do the guests leave, and may they leave the luggage?", guide => guide.CheckOutHours, (guide, text) => guide with { CheckOutHours = text }),
        new("localTips", 2_000, "Which places do you suggest nearby: food, shops, pharmacy, beach, transport?", guide => guide.LocalTips, (guide, text) => guide with { LocalTips = text }),
    ];

    /// <summary>The keys as the values of a schema.</summary>
    internal static string Names { get; } = string.Join(", ", All.Select(section => $"\"{section.Key}\""));

    /// <summary>The property of a schema with the sections to leave out.</summary>
    internal static string SkipProperty { get; } =
        $$"""
            "skip": {
              "type": "array",
              "items": { "enum": [{{Names}}] },
              "maxItems": 7,
              "description": "The sections the person does not know or does not want: next goes past them. Give all of them every time."
            }
        """;

    public static GuideSection? Find(string key) => All.FirstOrDefault(section => section.Key == key);

    /// <summary>The first section that is neither written nor left out: the only one to work on now.</summary>
    public static GuideSection? NextOf(GuestHouseGuide guide, IReadOnlyList<string>? skip) =>
        All.FirstOrDefault(section => string.IsNullOrWhiteSpace(section.Read(guide)) && skip?.Contains(section.Key, StringComparer.Ordinal) != true);

    /// <summary>What CasaZen already knows of the house for a section: it is used, not asked again.</summary>
    public static string? KnownOf(string key, Property house)
    {
        ArgumentNullException.ThrowIfNull(house);
        return key switch
        {
            "checkInHours" => house.CheckInFrom is not { } first ? null : house.CheckInTo is { } last ? $"The guests enter from {Hour(first)} to {Hour(last)}." : $"The guests enter from {Hour(first)}.",
            "checkOutHours" => house.CheckOutBy is { } latest ? $"The guests leave by {Hour(latest)}." : null,
            "parking" => Has(house, PropertyAmenity.FreeParking, FreeParking) ?? Has(house, PropertyAmenity.PaidParking, PaidParking) ?? Has(house, PropertyAmenity.Garage, Garage),
            "house" => RulesOf(house),
            _ => null,
        };
    }

    private static string? RulesOf(Property house)
    {
        var known = new List<string>();
        if (GuestHouseFacts.Tellable(house.HouseRules) is { Length: > 0 } rules)
            known.Add(rules);
        if (house is { QuietHoursFrom: { } from, QuietHoursTo: { } to })
            known.Add($"Quiet from {Hour(from)} to {Hour(to)}.");
        if (house.PetsPolicy is { } pets)
            known.Add($"Pets: {pets}.");
        if (house.SmokingPolicy is { } smoking)
            known.Add($"Smoking: {smoking}.");
        if (house.PartiesPolicy is { } parties)
            known.Add($"Parties: {parties}.");
        return known.Count == 0 ? null : string.Join(' ', known);
    }

    private static string? Has(Property house, PropertyAmenity amenity, string text) => house.Amenities.Contains(amenity) ? text : null;

    private static string Hour(TimeOnly hour) => hour.ToString("HH:mm", CultureInfo.InvariantCulture);
}

public sealed record GuideStatusInput(Guid PropertyId, IReadOnlyList<string>? Skip);

public sealed class GuideStatusTool(IGuestHouseGuideWriter guides, NewStayDesk houses, AgentToolReach reach) : AgentTool<GuideStatusInput>
{
    public const string Name = "guide.status";

    public override AgentToolDescriptor Descriptor { get; } = new(
        Name, 1, AgentToolEffect.Read, HostPermissions.GuestPortalManage, FeatureFlags.GuestPortal,
        $$"""
        {
          "type": "object",
          "properties": {
            "propertyId": { "type": "string", "format": "uuid" },
        {{GuideSections.SkipProperty}}
          },
          "required": ["propertyId"],
          "additionalProperties": false
        }
        """,
        AgentConfirmation.Never,
        "The guide of a house, section by section: what is written, what CasaZen already knows, what to ask. To who asks what is missing, say which sections are not filled and ask nothing. "
        + "To who is writing the guide, ask only about next. How to enter, the network and the contacts are written by the person in the page: here you only see whether they are there.");

    protected override async Task<AgentToolResult> ExecuteAsync(GuideStatusInput input, AgentToolCall call, CancellationToken ct)
    {
        if (await houses.HouseAsync(await reach.OfAsync(call, ct), input.PropertyId, ct) is not { } house || await guides.ReadAsync(call.OrgId, house.Id, ct) is not { } guide)
            return Refused("property_not_found");

        var sections = GuideSections.All.Select(section => new
        {
            key = section.Key,
            filled = !string.IsNullOrWhiteSpace(section.Read(guide)),
            text = GuestHouseFacts.Tellable(section.Read(guide)) is { Length: > 0 } text ? text : null,
            known = GuideSections.KnownOf(section.Key, house),
            ask = section.Ask,
            maxLength = section.MaxLength,
        }).ToList();
        var next = GuideSections.NextOf(guide, input.Skip)?.Key;
        return Done(new
        {
            propertyId = house.Id,
            property = house.Name,
            sections,
            next,
            forThePerson = new { access = !string.IsNullOrWhiteSpace(guide.Access), wifi = !string.IsNullOrWhiteSpace(guide.Wifi), contacts = !string.IsNullOrWhiteSpace(guide.Contacts) },
        }, next is null ? GuideToolCodes.Complete : GuideToolCodes.Read) with
        { Evidence = GuideSaveSectionTool.Page(house.Id) };
    }
}

public sealed record GuideSaveSectionInput(Guid PropertyId, string Section, string Text, bool? Replace, IReadOnlyList<string>? Skip);

public sealed class GuideSaveSectionTool(AppDbContext db, IGuestHouseGuideWriter guides, NewStayDesk houses, IAgentAccess access, AgentToolReach reach) : AgentTool<GuideSaveSectionInput>
{
    public const string Name = "guide.save_section";

    public override AgentToolDescriptor Descriptor { get; } = new(
        Name, 1, AgentToolEffect.ReversibleWrite, HostPermissions.GuestPortalManage, FeatureFlags.GuestPortal,
        $$"""
        {
          "type": "object",
          "properties": {
            "propertyId": { "type": "string", "format": "uuid" },
            "section": { "enum": [{{GuideSections.Names}}] },
            "text": { "type": "string", "minLength": 1, "maxLength": 2000, "description": "Only what the person said or CasaZen knows, in the language of the person, with the numbers as they wrote them. No code, password, phone or e-mail." },
            "replace": { "type": "boolean", "description": "True only when the person asked to change a section that is already written." },
        {{GuideSections.SkipProperty}}
          },
          "required": ["propertyId", "section", "text"],
          "additionalProperties": false
        }
        """,
        AgentConfirmation.OverLimit,
        "Writes one section of the guide of a house, which its guests read and CasaZen translates. A section already written is refused unless replace is true. The rest of the guide stays as it is. "
        + "It answers with the next section to work on.");

    protected override async Task<AgentToolResult> ExecuteAsync(GuideSaveSectionInput input, AgentToolCall call, CancellationToken ct)
    {
        // The page of the guide asks for both permissions: here too.
        if (await houses.HouseAsync(await reach.OfAsync(call, ct), input.PropertyId, ct) is not { } house
            || !await access.CanAsync(call.OrgId, call.UserId, "property.write", house.Id, ct)
            || await guides.ReadAsync(call.OrgId, house.Id, ct) is not { } guide)
        {
            return Refused("property_not_found");
        }

        var section = GuideSections.Find(input.Section)!;
        var text = input.Text.Trim();
        if (text.Length == 0 || text.Length > section.MaxLength)
            return Refused(GuideToolCodes.TooLong, new { maxLength = section.MaxLength });
        if (AgentMemoryGuard.Refuse(text) is AgentMemoryGuard.Contact or AgentMemoryGuard.Access or AgentMemoryGuard.Payment or AgentMemoryGuard.Document || MessageChannelRules.ContainsContactDetails(text))
            return Refused(GuideToolCodes.PrivateData);
        if (call.RunId is { } runId && await InventsAsync(call.OrgId, runId, section, house, guide, text, ct))
            return Refused(GuideToolCodes.NotSaid);

        var written = section.Read(guide)?.Trim();
        if (written == text)
            return Saved(house, section, guide, input.Skip);
        if (!string.IsNullOrEmpty(written) && input.Replace != true)
            return Refused(GuideToolCodes.SectionFilled);

        var confirmation = new AgentConfirmationRequest(
            string.IsNullOrEmpty(written) ? Name : GuideToolCodes.SectionFilled, null, null, new Dictionary<string, string>(StringComparer.Ordinal) { ["house"] = house.Name, ["text"] = text }, null);
        if (call.DryRun)
            return new AgentToolResult(string.IsNullOrEmpty(written) ? AgentStepOutcome.Ok : AgentStepOutcome.NeedsConfirmation, GuideToolCodes.Saved, Confirmation: confirmation);

        // What the person was shown and what is there now have to be the same words: nobody's text is written over without being seen.
        return await guides.SaveTextAsync(call.OrgId, house.Id, now => section.Read(now)?.Trim() == written ? section.Write(now, text) : now, ct)
               && await guides.ReadAsync(call.OrgId, house.Id, ct) is { } saved && section.Read(saved)?.Trim() == text
            ? Saved(house, section, saved, input.Skip) with { Confirmation = confirmation }
            : Refused(GuideToolCodes.Changed);
    }

    // The guests of the house act on what they read here: an hour, a price, a distance or a date has to come from the person or from CasaZen.
    private async Task<bool> InventsAsync(Guid orgId, Guid runId, GuideSection section, Property house, GuestHouseGuide guide, string text, CancellationToken ct)
    {
        var said = await AgentRunAnswers.NewestFirstAsync(db, orgId, runId, ct);
        if (said.Any(words => words.Contains(text, StringComparison.OrdinalIgnoreCase)))
            return false;

        var known = said.Append(GuideSections.KnownOf(section.Key, house)).Append(section.Read(guide)).OfType<string>().Select(words => new GuestReplyFact(section.Key, words)).ToList();
        return GuestReplyGuard.Violation(text, known) is GuestReplyGuard.Amount or GuestReplyGuard.Hour or GuestReplyGuard.Date or GuestReplyGuard.Number;
    }

    private static AgentToolResult Saved(Property house, GuideSection section, GuestHouseGuide guide, IReadOnlyList<string>? skip)
    {
        var next = GuideSections.NextOf(guide, skip);
        return Done(new
        {
            propertyId = house.Id,
            section = section.Key,
            next = next?.Key,
            known = next is null ? null : GuideSections.KnownOf(next.Key, house),
            ask = next?.Ask,
            maxLength = next?.MaxLength,
        }, GuideToolCodes.Saved) with
        { Evidence = Page(house.Id) };
    }

    internal static IReadOnlyList<AgentEvidence> Page(Guid propertyId) => [new("guide", $"/app/short-rent/settings/house-guide?propertyId={propertyId:D}")];
}
