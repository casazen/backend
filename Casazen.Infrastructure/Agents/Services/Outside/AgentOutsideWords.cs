using System.Globalization;
using System.Text.Json;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Models;
using Casazen.Core.Enums;
using Casazen.Infrastructure.Agents.Tools;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Agents.Services.Outside;

public sealed record AgentOutsideText(string Text, Guid? PropertyId);

/// <summary>
/// What a person reads before saying yes to a request of a connected assistant. Every value of the input is there with its name, written by the code from what will really be
/// used: the assistant has no way to describe its own request.
/// </summary>
public sealed class AgentOutsideWords(AppDbContext db, IAgentTextRenderer texts, IEnumerable<AgentTextSource> sources, AgentSupplierNames suppliers)
{
    public const string LabelPrefix = "AgentInput";

    private const string AmountField = "amount";
    private const string AmenitiesField = "amenities";
    private const int LongestCode = 40;

    // The queue is read by everybody in the organization: like the other questions of the agents, its words are Italian.
    private static readonly CultureInfo Language = CultureInfo.GetCultureInfo("it-IT");

    public async Task<AgentOutsideText> OfAsync(Guid orgId, string userId, AgentToolDescriptor tool, JsonElement input, AgentConfirmationRequest? asked, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tool);

        var known = await NamesAsync(orgId, input, ct);
        var values = input.EnumerateObject()
            .Where(field => !(field.NameEquals(AmountField) && asked?.Amount is not null))
            .Select(field => (Label: LabelOf(field.Name), Value: ValueOf(field.Name, field.Value, known)))
            .Where(line => line.Value.Length > 0)
            .Select(line => $"{line.Label}: {line.Value}")
            .ToList();
        if (asked?.Amount is { } amount)
            values.Add($"{LabelOf(AmountField)}: {AgentAmounts.Format(amount, asked.Currency ?? AgentFlowLimits.DefaultCurrency)}");

        string?[] parts = [NameOf(tool.Name), QuestionOf(asked), values.Count == 0 ? null : string.Join('\n', values), await WhoAsync(userId, ct)];
        return new AgentOutsideText(string.Join("\n\n", parts.Where(part => !string.IsNullOrWhiteSpace(part))), known.Houses is [var house] ? house : null);
    }

    /// <summary>The resource with the name of a field of the input, and the one with the name of a value it can have.</summary>
    public static string LabelKeyOf(string field, string? value = null) => field == AmenitiesField && Enum.TryParse<PropertyAmenity>(value, ignoreCase: true, out var amenity)
        ? $"Amenity{amenity}"
        : LabelPrefix + AgentTextKeys.Pascal(field) + (value is null ? string.Empty : AgentTextKeys.Pascal(value));

    private string NameOf(string tool) => Find($"AgentTool{AgentTextKeys.Pascal(tool)}") ?? tool;

    private string LabelOf(string field) => Find(LabelKeyOf(field)) ?? field.ReplaceLineEndings(" ");

    private string? QuestionOf(AgentConfirmationRequest? asked)
    {
        if (asked is null or { Code: AgentReasons.ToolNeedsConfirmation or AgentReasons.ToolAmountOverLimit })
            return null;

        var question = new AgentQuestion(asked.Code, asked.Facts, []);
        var said = texts.Question(question, Language);
        return said.Title == texts.Question(question with { Code = "-" }, Language).Title ? null : string.Join(' ', new[] { said.Title, said.Detail }.OfType<string>());
    }

    private async Task<string?> WhoAsync(string userId, CancellationToken ct)
    {
        var name = (await AgentPeople.NamesAsync(db, [userId], ct)).GetValueOrDefault(userId);
        return name is null ? Find("AgentOutsideAskedByColleague") : Find("AgentOutsideAskedBy")?.Replace("{who}", name, StringComparison.Ordinal);
    }

    private string ValueOf(string field, JsonElement value, Names known) => value.ValueKind switch
    {
        JsonValueKind.String => WordsOf(field, value.GetString()!, known),
        JsonValueKind.True => Find($"{LabelPrefix}Yes") ?? "true",
        JsonValueKind.False => Find($"{LabelPrefix}No") ?? "false",
        JsonValueKind.Number when value.TryGetDecimal(out var number) => number.ToString("#,0.##", Language),
        JsonValueKind.Array => string.Join(value.EnumerateArray().Any(item => item.ValueKind == JsonValueKind.Object) ? "; " : ", ", value.EnumerateArray().Select(item => ValueOf(field, item, known))),
        JsonValueKind.Object => string.Join(", ", value.EnumerateObject().Select(member => $"{LabelOf(member.Name)} {ValueOf(member.Name, member.Value, known)}")),
        JsonValueKind.Null or JsonValueKind.Undefined => string.Empty,
        _ => value.GetRawText(),
    };

    private string WordsOf(string field, string text, Names known)
    {
        if (Guid.TryParse(text, out var id))
            return known.Labels.GetValueOrDefault(id) ?? text;
        if (DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            return DayOf(day);
        if (HouseTime.Parse(text) is { } moment)
            return moment.ToString("d MMMM yyyy, HH:mm", Language);

        // A new line inside a value never looks like another value.
        return (text.Length <= LongestCode ? Find(LabelKeyOf(field, text)) : null) ?? text.ReplaceLineEndings("\n    ");
    }

    private async Task<Names> NamesAsync(Guid orgId, JsonElement input, CancellationToken ct)
    {
        var ids = Ids(input).Distinct().ToList();
        if (ids.Count == 0)
            return new Names([], []);

        var labels = new Dictionary<Guid, string>();
        var stays = await db.Bookings.AsNoTracking().Where(stay => stay.OrgId == orgId && ids.Contains(stay.Id))
            .Select(stay => new { stay.Id, stay.PropertyId, stay.CheckInDate, stay.CheckOutDate }).ToListAsync(ct);
        var jobs = await db.ServiceRequests.AsNoTracking().Where(job => job.OrgId == orgId && ids.Contains(job.Id))
            .Select(job => new { job.Id, job.PropertyId, job.ScheduledStartUtc }).ToListAsync(ct);
        var wanted = ids.Concat(stays.Select(stay => stay.PropertyId)).Concat(jobs.Select(job => job.PropertyId).OfType<Guid>()).Distinct().ToList();
        var houses = await db.Properties.AsNoTracking().Where(house => house.OrgId == orgId && wanted.Contains(house.Id))
            .Select(house => new { house.Id, house.Name }).ToDictionaryAsync(house => house.Id, house => house.Name, ct);
        var guests = await db.Guests.AsNoTracking().Where(guest => guest.OrgId == orgId && ids.Contains(guest.Id))
            .Select(guest => new { guest.Id, guest.FirstName, guest.LastName }).ToListAsync(ct);

        var groups = await db.GuestSegments.AsNoTracking().Where(group => group.OrgId == orgId && ids.Contains(group.Id))
            .Select(group => new { group.Id, group.Name }).ToListAsync(ct);

        foreach (var (id, name) in houses)
            labels[id] = name;
        foreach (var group in groups)
            labels[group.Id] = group.Name;
        foreach (var guest in guests)
            labels[guest.Id] = $"{guest.FirstName} {guest.LastName}".Trim();
        foreach (var stay in stays)
            labels[stay.Id] = $"{houses.GetValueOrDefault(stay.PropertyId)}, {DayOf(DateOnly.FromDateTime(stay.CheckInDate))} – {DayOf(DateOnly.FromDateTime(stay.CheckOutDate))}";
        foreach (var job in jobs)
            labels[job.Id] = string.Join(", ", new[] { job.PropertyId is { } house ? houses.GetValueOrDefault(house) : null, job.ScheduledStartUtc is { } start ? DayOf(DateOnly.FromDateTime(start)) : null }.OfType<string>());
        foreach (var id in ids.Where(id => !labels.ContainsKey(id)))
        {
            if (await suppliers.OfAsync(id, ct) is { } supplier)
                labels[id] = supplier;
        }

        return new Names(labels, [.. houses.Keys]);
    }

    private static IEnumerable<Guid> Ids(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String when Guid.TryParse(value.GetString(), out var id) => [id],
        JsonValueKind.Array => value.EnumerateArray().SelectMany(Ids),
        JsonValueKind.Object => value.EnumerateObject().SelectMany(member => Ids(member.Value)),
        _ => [],
    };

    private static string DayOf(DateOnly day) => day.ToString("d MMMM yyyy", Language);

    private string? Find(string key) => sources.Select(source => source.Find(key, Language)).FirstOrDefault(text => text is not null);

    private sealed record Names(Dictionary<Guid, string> Labels, IReadOnlyList<Guid> Houses);
}
