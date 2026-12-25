using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Enums;
using Casazen.Core.Features;
using Casazen.Core.Properties.Contracts;
using Casazen.Core.Properties.Services;
using Casazen.Core.Regulatory;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Octorate;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Agents.Tools;

public sealed record HouseMissingInput(Guid? PropertyId, IReadOnlyList<string>? Later);

public sealed class PropertiesMissingTool(IPropertyService properties, NewHouseDesk desk, AgentToolReach reach) : AgentTool<HouseMissingInput>
{
    private const int MostHouses = 10;

    private const int MostDocuments = 10;

    public override AgentToolDescriptor Descriptor { get; } = new(
        "properties.missing", 1, AgentToolEffect.Read, "property.read", null,
        """
        {
          "type": "object",
          "properties": {
            "propertyId": { "type": "string", "format": "uuid", "description": "Missing: the houses somebody began and did not finish." },
            "later": { "type": "array", "items": { "type": "string", "pattern": "^[a-z0-9_]{1,40}$" }, "maxItems": 20, "description": "What the person does not have now: the next one is given." }
          },
          "additionalProperties": false
        }
        """,
        AgentConfirmation.Never,
        "The next thing a new house still needs, one at a time, and how it is given: say it here (say), do it on the page (page), or connect the portals (publish). It is read from the "
        + "house, so an interrupted work goes on from there. Also the documents that can be read.");

    protected override async Task<AgentToolResult> ExecuteAsync(HouseMissingInput input, AgentToolCall call, CancellationToken ct)
    {
        if (input.PropertyId is not { } id)
        {
            var houses = await reach.OfAsync(call, ct);
            var begun = (await properties.GetPropertiesAsync(houses.Host, RentalMode.Short))
                .Where(property => houses.Contains(property.Id) && property.IsActive && property.ComplianceStatus == PropertyComplianceStatus.Pending)
                .OrderByDescending(property => property.UpdatedAt)
                .ThenBy(property => property.Id)
                .ToList();
            return Done(
                new { total = begun.Count, unfinished = begun.Take(MostHouses).Select(property => new { propertyId = property.Id, name = property.Name, begunOn = DateOnly.FromDateTime(property.CreatedAt) }).ToList() },
                begun.Count == 0 ? NewHouseToolCodes.NothingMissing : NewHouseToolCodes.Unfinished);
        }

        var setup = await desk.OpenAsync(call.OrgId, id, ct);
        var next = setup.Next(input.Later);
        var papers = await desk.DocumentsAsync(id);
        return Done(
            new
            {
                propertyId = id,
                name = setup.House.Name,
                activated = setup.IsActive,
                left = setup.Steps.Count,
                next = NewHouseDesk.OutputOf(next),
                documents = papers.Take(MostDocuments).Select(document => new { documentId = document.Id, type = document.DocumentType, uploadedOn = DateOnly.FromDateTime(document.UploadedAt) }).ToList(),
            },
            setup.Steps.Count == 0 ? NewHouseToolCodes.NothingMissing : NewHouseToolCodes.NextMissing) with
        {
            Confirmation = new AgentConfirmationRequest(
                NewHouseToolCodes.NextMissing, null, null,
                new Dictionary<string, string>(StringComparer.Ordinal) { ["house"] = setup.House.Name, ["count"] = setup.Steps.Count.ToString(CultureInfo.InvariantCulture) }, null),
            Evidence = NewHouseDesk.Evidence(id, next),
        };
    }
}

public sealed record HouseCreateInput(string Name, string Address, string? Unit, string City, string? Province, string? PostalCode, int MaxGuests, int Bathrooms);

public sealed class PropertiesCreateTool(
    AppDbContext db, NewHouseDesk desk, AgentToolReach reach, IPropertyService properties, IEntitlementService plans, IPropertyStartingValuesService startingValues, IStayDiscountService discounts,
    IComuneDirectory comuni, TimeProvider clock, ILogger<PropertiesCreateTool> logger, IBackgroundJobClient? jobs = null) : AgentTool<HouseCreateInput>
{
    public const string Name = "properties.create";

    public override AgentToolDescriptor Descriptor { get; } = new(
        Name, 1, AgentToolEffect.ReversibleWrite, "property.write", null,
        """
        {
          "type": "object",
          "properties": {
            "name": { "type": "string", "minLength": 1, "maxLength": 100 },
            "address": { "type": "string", "minLength": 3, "maxLength": 500, "description": "Street and number." },
            "unit": { "type": "string", "maxLength": 30, "description": "Staircase, floor or number of the flat." },
            "city": { "type": "string", "minLength": 1, "maxLength": 50, "description": "The Italian comune." },
            "province": { "type": "string", "pattern": "^[A-Za-z]{2}$", "description": "For example BR." },
            "postalCode": { "type": "string", "pattern": "^[0-9]{5}$" },
            "maxGuests": { "type": "integer", "minimum": 1, "maximum": 100 },
            "bathrooms": { "type": "integer", "minimum": 1, "maximum": 50 }
          },
          "required": ["name", "address", "city", "maxGuests", "bathrooms"],
          "additionalProperties": false
        }
        """,
        AgentConfirmation.Always,
        "Adds a house for short stays in Italy, within the plan, with only what the person said. It is a draft: nobody can book it until a person activates it. A house in another country is "
        + "added from its page.");

    protected override async Task<AgentToolResult> ExecuteAsync(HouseCreateInput input, AgentToolCall call, CancellationToken ct)
    {
        // Who works on some houses only, a person or a flow, cannot reach a house that is not there yet.
        if ((await reach.OfAsync(call, ct)).PropertyIds is not null)
            return Refused(AgentReasons.ToolOutOfScope);

        var id = IdOf(call);
        if (!call.DryRun && await db.Properties.AsNoTracking().AnyAsync(property => property.Id == id && property.OrgId == call.OrgId, ct))
            return await CreatedAsync(call, id, ct);

        var unit = PropertyAddress.NormalizeUnit(input.Unit);
        var address = input.Address.Trim();
        var city = input.City.Trim();
        var same = await db.Properties.AsNoTracking()
            .Where(property => property.OrgId == call.OrgId && property.Address.ToLower() == address.ToLower() && property.City.ToLower() == city.ToLower() && property.Unit == unit)
            .Select(property => (Guid?)property.Id).FirstOrDefaultAsync(ct);
        if (same is { } known)
            return Refused(PropertyAddress.DuplicateCode, new { propertyId = known });
        if (!await plans.CanAddPropertyAsync(call.OrgId, ct))
            return Refused(NewHouseToolCodes.PlanLimit);

        var comune = await ComuneOfAsync(city, input.Province, ct);
        if (call.DryRun)
        {
            return new AgentToolResult(AgentStepOutcome.NeedsConfirmation, Name, Confirmation: new AgentConfirmationRequest(
                Name, null, null,
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["house"] = input.Name.Trim(),
                    ["address"] = string.Join(", ", new[] { address, unit, input.PostalCode, comune is null ? city : $"{comune.Name} ({comune.ProvinceCode})" }.Where(part => !string.IsNullOrWhiteSpace(part))),
                    ["guests"] = input.MaxGuests.ToString(CultureInfo.InvariantCulture),
                    ["bathrooms"] = input.Bathrooms.ToString(CultureInfo.InvariantCulture),
                },
                null));
        }

        var now = clock.GetUtcNow().UtcDateTime;
        var house = new Property
        {
            Id = id,
            OrgId = call.OrgId,
            OwnerId = call.UserId,
            Name = input.Name.Trim(),
            Address = address,
            Unit = unit,
            City = comune?.Name ?? city,
            PostalCode = input.PostalCode ?? string.Empty,
            Country = "IT",
            ComuneIstatCode = comune?.IstatCode,
            RegionCode = comune?.RegionCode,
            MaxGuests = input.MaxGuests,
            Bathrooms = input.Bathrooms,
            RentalMode = RentalMode.Short,
            CreatedAt = now,
            UpdatedAt = now,
        };
        var starting = await startingValues.ApplyToNewAsync(house, new PropertyCreationInput(false, false, false), ct);
        var created = await plans.CreatePropertyWithinLimitAsync(
            call.OrgId,
            async () =>
            {
                var added = await properties.CreatePropertyAsync(house);
                if (starting.Count > 0)
                    await discounts.ReplaceAsync(added.Id, starting, ct);
                return added;
            },
            ct);
        if (created is null)
            return Refused(NewHouseToolCodes.PlanLimit);

        QueueTownProfile(created.ComuneIstatCode);
        return await CreatedAsync(call, created.Id, ct);
    }

    // The rates of the town are read in the background, as from the page. If the queue is down the monthly refresh reads them: the house is there anyway.
    private void QueueTownProfile(string? istatCode)
    {
        if (istatCode is null || jobs is null)
            return;

        try
        {
            jobs.Enqueue<IComuneOfficialProfileService>(profiles => profiles.EnsureAsync(istatCode, CancellationToken.None));
        }
        catch (BackgroundJobClientException ex)
        {
            logger.LogError(ex, "Could not queue the official profile of comune {IstatCode}", istatCode);
        }
    }

    // The same call made twice, after a stop in the middle, finds the house it already added.
    private static Guid IdOf(AgentToolCall call) => new(SHA256.HashData(Encoding.UTF8.GetBytes($"{call.OrgId:N}:{Name}:{call.IdempotencyKey}")).AsSpan(0, 16));

    private async Task<AgentToolResult> CreatedAsync(AgentToolCall call, Guid id, CancellationToken ct)
    {
        var setup = await desk.AgainAsync(call.OrgId, id, ct);
        return Done(new { propertyId = id, name = setup.House.Name, townKnown = setup.House.ComuneIstatCode is not null, left = setup.Steps.Count, next = NewHouseDesk.OutputOf(setup.Next()) }, NewHouseToolCodes.Created) with
        {
            Confirmation = new AgentConfirmationRequest(NewHouseToolCodes.Created, null, null, new Dictionary<string, string>(StringComparer.Ordinal) { ["house"] = setup.House.Name }, null),
            Evidence = NewHouseDesk.Evidence(id),
        };
    }

    // Two towns with the same name are told apart only by the province: with a doubt none is written, and the page asks for it.
    private async Task<Comune?> ComuneOfAsync(string city, string? province, CancellationToken ct)
    {
        if (!await comuni.IsAvailableAsync(ct))
            return null;

        var found = province is { Length: 2 }
            ? await comuni.FindByNamesAndProvincesAsync([(city, province.ToUpperInvariant())], ct)
            : [.. (await comuni.SearchAsync(city, 20, ct)).Where(comune => string.Equals(comune.Name, city, StringComparison.OrdinalIgnoreCase))];
        return found is [{ IsActive: true, RegionCode: not null } only] ? only : null;
    }
}

public sealed record HouseRoomInput(string Type, IReadOnlyList<HouseBedInput>? Beds);

public sealed record HouseBedInput(string Type, int Count);

public sealed record HouseUpdateInput(Guid PropertyId, string What, string? Text, decimal? Number, IReadOnlyList<HouseRoomInput>? Rooms, IReadOnlyList<string>? Amenities);

public sealed class PropertiesUpdateTool(AppDbContext db, NewHouseDesk desk, IPropertyService properties, IPropertyRoomService rooms) : AgentTool<HouseUpdateInput>
{
    public const string Name = "properties.update";

    private const string Description = "description";
    private const string Title = "title";
    private const string Guests = "guests";
    private const string Bathrooms = "bathrooms";
    private const string Area = "area";
    private const string Price = "price";
    private const string Rooms = "rooms";
    private const string Amenities = "amenities";

    public override AgentToolDescriptor Descriptor { get; } = new(
        Name, 1, AgentToolEffect.ReversibleWrite, "property.write", null,
        $$"""
        {
          "type": "object",
          "properties": {
            "propertyId": { "type": "string", "format": "uuid" },
            "what": { "type": "string", "enum": ["description", "title", "guests", "bathrooms", "area", "price", "rooms", "amenities"], "description": "One thing for each call. price is for one night, area in square metres." },
            "text": { "type": "string", "minLength": 1, "maxLength": 3000, "description": "For description, and for title up to 60 characters." },
            "number": { "type": "number", "minimum": 1, "maximum": 100000, "description": "For guests, bathrooms, area, price." },
            "rooms": {
              "type": "array", "minItems": 1, "maxItems": 30, "description": "All the rooms of the house: the list is replaced.",
              "items": {
                "type": "object",
                "properties": {
                  "type": { "type": "string", "enum": ["bedroom", "livingRoom", "studio", "other"] },
                  "beds": {
                    "type": "array", "maxItems": 7,
                    "items": {
                      "type": "object",
                      "properties": { "type": { "type": "string", "enum": ["single", "double", "queen", "king", "sofaBed", "bunk", "crib"] }, "count": { "type": "integer", "minimum": 1, "maximum": 20 } },
                      "required": ["type", "count"],
                      "additionalProperties": false
                    }
                  }
                },
                "required": ["type"],
                "additionalProperties": false
              }
            },
            "amenities": { "type": "array", "items": { "type": "string", "enum": [{{string.Join(", ", Enum.GetNames<PropertyAmenity>().Select(name => $"\"{JsonNamingPolicy.CamelCase.ConvertName(name)}\""))}}] }, "minItems": 1, "maxItems": 60, "description": "What is added: nothing is taken away." }
          },
          "required": ["propertyId", "what"],
          "additionalProperties": false
        }
        """,
        AgentConfirmation.Never,
        "Writes on a house one thing the person said, and gives the next one that is missing. It asks for a yes for a price, for a house already on sale, when something else was written "
        + "there and when the house has documents. Never write what the person did not say.");

    protected override async Task<AgentToolResult> ExecuteAsync(HouseUpdateInput input, AgentToolCall call, CancellationToken ct)
    {
        if (ChangeOf(input) is not { } change)
            return Refused(AgentReasons.ToolInputInvalid);

        var setup = await desk.OpenAsync(call.OrgId, input.PropertyId, ct);
        var current = await rooms.GetAsync(input.PropertyId, ct) ?? [];
        var facts = new Dictionary<string, string>(change.Facts, StringComparer.Ordinal) { ["house"] = setup.House.Name };
        if (input.What == Price)
            facts["value"] = AgentAmounts.Format(input.Number!.Value, setup.House.Currency);
        if (change.IsThere(setup.House, current))
            return Done(new { next = NewHouseDesk.OutputOf(setup.Next()), left = setup.Steps.Count }, NewHouseToolCodes.AlreadySaved) with { Evidence = NewHouseDesk.Evidence(input.PropertyId, setup.Next()) };

        var code = $"{Name}_{input.What}";
        var confirmation = new AgentConfirmationRequest(code, null, null, facts, null);
        if (call.DryRun)
        {
            // What was read on a paper is not the word of the person who manages the house.
            var ask = input.What == Price || setup.IsActive || !change.IsEmpty(setup.House, current)
                || await db.PropertyDocuments.AsNoTracking().AnyAsync(document => document.PropertyId == input.PropertyId, ct);
            return new AgentToolResult(ask ? AgentStepOutcome.NeedsConfirmation : AgentStepOutcome.Ok, ask ? code : NewHouseToolCodes.Saved, Confirmation: confirmation);
        }

        if (input.What == Rooms)
        {
            await rooms.ReplaceAsync(input.PropertyId, change.Rooms, ct);
        }
        else
        {
            var house = await properties.GetPropertyRecordAsync(input.PropertyId) ?? throw new InvalidOperationException("The house went away while it was written.");
            change.Write(house);
            await properties.UpdatePropertyAsync(house);
        }

        var after = await desk.AgainAsync(call.OrgId, input.PropertyId, ct);
        var next = after.Next();
        return Done(new { saved = input.What, left = after.Steps.Count, next = NewHouseDesk.OutputOf(next) }, NewHouseToolCodes.Saved) with
        {
            Confirmation = confirmation,
            Evidence = NewHouseDesk.Evidence(input.PropertyId, next),
        };
    }

    private sealed record Change(Action<Property> Write, Func<Property, IReadOnlyList<PropertyRoomView>, bool> IsThere, Func<Property, IReadOnlyList<PropertyRoomView>, bool> IsEmpty)
    {
        public Dictionary<string, string> Facts { get; init; } = [];

        public IReadOnlyList<RoomInput> Rooms { get; init; } = [];
    }

    private static Change? ChangeOf(HouseUpdateInput input) => input.What switch
    {
        Description when input.Text?.Trim() is { Length: > 0 } text =>
            Of(text, house => house.Description, (house, value) => house.Description = value),
        Title when input.Text?.Trim() is { Length: > 0 and <= PropertyHouseRules.ListingTitleMaxLength } text =>
            Of(text, house => house.ListingTitle, (house, value) => house.ListingTitle = value),
        Guests when Whole(input.Number, 100) is { } number => Of(number, house => house.MaxGuests, (house, value) => house.MaxGuests = value),
        Bathrooms when Whole(input.Number, 50) is { } number => Of(number, house => house.Bathrooms, (house, value) => house.Bathrooms = value),
        Area when Whole(input.Number, PropertyHouseRules.MaxAreaSqm) is { } number => Of(number, house => house.AreaSqm ?? 0, (house, value) => house.AreaSqm = value),
        Price when input.Number is { } number && decimal.Round(number, 2) == number =>
            new Change(house => house.NightlyRate = number, (house, _) => house.NightlyRate == number, (house, _) => house.NightlyRate == 0),
        Rooms when input.Rooms is { Count: > 0 } list => RoomsOf(list),
        Amenities when input.Amenities is { Count: > 0 } list => AmenitiesOf([.. list.Select(name => Enum.Parse<PropertyAmenity>(name, ignoreCase: true)).Distinct()]),
        _ => null,
    };

    private static int? Whole(decimal? number, int most) => number is { } value && value == decimal.Truncate(value) && value >= 1 && value <= most ? (int)value : null;

    private static Change Of(string text, Func<Property, string?> read, Action<Property, string> write) => new(
        house => write(house, text), (house, _) => string.Equals(read(house)?.Trim(), text, StringComparison.Ordinal), (house, _) => string.IsNullOrWhiteSpace(read(house)))
    {
        Facts = new Dictionary<string, string>(StringComparer.Ordinal) { ["value"] = text },
    };

    private static Change Of(int number, Func<Property, int> read, Action<Property, int> write) => new(
        house => write(house, number), (house, _) => read(house) == number, (house, _) => read(house) == 0)
    {
        Facts = new Dictionary<string, string>(StringComparer.Ordinal) { ["value"] = number.ToString(CultureInfo.InvariantCulture) },
    };

    private static Change RoomsOf(IReadOnlyList<HouseRoomInput> list)
    {
        var wanted = PropertyRoomRules.Normalize(
            [.. list.Select(room => new RoomInput(
                null, Enum.Parse<PropertyRoomType>(room.Type, ignoreCase: true), [.. (room.Beds ?? []).Select(bed => new RoomBed(Enum.Parse<BedType>(bed.Type, ignoreCase: true), bed.Count))]))]);
        return new Change(
            _ => { },
            (_, current) => current.Count == wanted.Rooms.Count && current.OrderBy(room => room.Position).Zip(wanted.Rooms).All(pair => pair.First.Type == pair.Second.Type && pair.First.Beds.SequenceEqual(pair.Second.Beds ?? [])),
            (_, current) => current.Count == 0)
        {
            Rooms = wanted.Rooms,
            Facts = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["rooms"] = wanted.Rooms.Count.ToString(CultureInfo.InvariantCulture),
                ["bedrooms"] = wanted.Bedrooms.ToString(CultureInfo.InvariantCulture),
                ["beds"] = wanted.Beds.ToString(CultureInfo.InvariantCulture),
            },
        };
    }

    private static Change AmenitiesOf(IReadOnlyList<PropertyAmenity> added) => new(
        house => house.Amenities = [.. house.Amenities.Union(added).Order()], (house, _) => added.All(house.Amenities.Contains), (_, _) => true)
    {
        // Each language reads its own list: the names are words, not numbers.
        Facts = new Dictionary<string, string>(StringComparer.Ordinal) { ["listIt"] = Names(added, "it"), ["listEn"] = Names(added, "en") },
    };

    private static string Names(IEnumerable<PropertyAmenity> amenities, string language) => string.Join(", ", amenities.Select(amenity => ManagementAgentTexts.Get($"Amenity{amenity}", language)));
}

public sealed record HouseCinInput(Guid PropertyId, string Cin);

public sealed class PropertiesSetCinTool(AppDbContext db, NewHouseDesk desk, IPropertyService properties) : AgentTool<HouseCinInput>
{
    public const string Name = "properties.set_cin";

    public const string OtherTown = "properties.set_cin_other_town";

    public const string NotOnPaper = "properties.set_cin_not_on_paper";

    public override AgentToolDescriptor Descriptor { get; } = new(
        Name, 1, AgentToolEffect.ReversibleWrite, "property.write", null,
        """
        {
          "type": "object",
          "properties": {
            "propertyId": { "type": "string", "format": "uuid" },
            "cin": { "type": "string", "minLength": 1, "maxLength": 40, "description": "Exactly as the person wrote it or as properties.read_document found it. Never complete it, correct it or make it from another code." }
          },
          "required": ["propertyId", "cin"],
          "additionalProperties": false
        }
        """,
        AgentConfirmation.Always,
        "Saves the CIN of a house after checking its form, that no other house has it, the town inside it and the document the person uploaded. A person always says yes. If the form is "
        + "wrong ask the person to read it again.");

    protected override async Task<AgentToolResult> ExecuteAsync(HouseCinInput input, AgentToolCall call, CancellationToken ct)
    {
        var setup = await desk.OpenAsync(call.OrgId, input.PropertyId, ct);
        if (!CinFormat.IsRequiredForCountry(setup.House.Country))
            return Refused(NewHouseToolCodes.CinNotForThisCountry);
        if (CinFormat.GetStatus(input.Cin) != CinStatus.Valid)
            return Refused(NewHouseToolCodes.CinInvalid);

        var cin = CinFormat.Normalize(input.Cin)!;
        var otherTown = CinFormat.HasIstatComuneMismatch(cin, setup.House.ComuneIstatCode);
        if (string.Equals(CinFormat.Normalize(setup.House.CinCode), cin, StringComparison.Ordinal))
            return Saved(setup, cin, otherTown);

        if (call.DryRun)
        {
            if (await db.Properties.AsNoTracking().AnyAsync(property => property.OrgId == call.OrgId && property.Id != input.PropertyId && property.CinCode == cin, ct))
                return Refused(NewHouseToolCodes.CinTaken);

            // The one who says yes knows it when the number is not the one on the paper, or belongs to another town.
            var code = await IsOnPaperAsync(input.PropertyId, cin, ct) == false ? NotOnPaper : otherTown ? OtherTown : Name;
            return new AgentToolResult(AgentStepOutcome.NeedsConfirmation, code, Confirmation: new AgentConfirmationRequest(code, null, null, Facts(setup, cin), null));
        }

        await properties.UpdatePropertyCinAsync(input.PropertyId, cin);
        return Saved(await desk.AgainAsync(call.OrgId, input.PropertyId, ct), cin, otherTown);
    }

    private async Task<bool?> IsOnPaperAsync(Guid propertyId, string cin, CancellationToken ct)
    {
        bool? found = null;
        foreach (var document in (await desk.DocumentsAsync(propertyId)).Where(document => document.DocumentType == DocumentType.CinCertificate).Take(3))
        {
            if (await desk.TextOfAsync(document, alsoScanned: false, ct) is not { } text)
                continue;
            if (NewHouseDesk.IsWritten(cin, text))
                return true;
            found = false;
        }

        return found;
    }

    private static Dictionary<string, string> Facts(HouseSetup setup, string cin) => new(StringComparer.Ordinal) { ["house"] = setup.House.Name, ["cin"] = cin };

    private static AgentToolResult Saved(HouseSetup setup, string cin, bool otherTown) =>
        Done(new { cin, townInTheCodeIsAnother = otherTown, left = setup.Steps.Count, next = NewHouseDesk.OutputOf(setup.Next()) }, NewHouseToolCodes.CinSaved) with
        {
            Confirmation = new AgentConfirmationRequest(NewHouseToolCodes.CinSaved, null, null, Facts(setup, cin), null),
            Evidence = NewHouseDesk.Evidence(setup.House.Id, setup.Next()),
        };
}

public sealed record HouseDocumentInput(Guid PropertyId, Guid? DocumentId);

public sealed class PropertiesReadDocumentTool(NewHouseDesk desk, IUntrustedReader reader, IComuneDirectory comuni) : AgentTool<HouseDocumentInput>
{
    public const string Purpose = "house_document";

    private const string Wanted =
        """
        {
          "type": "object",
          "properties": {
            "cin": { "type": ["string", "null"], "maxLength": 40, "description": "Codice identificativo nazionale, exactly as written." },
            "town": { "type": ["string", "null"], "maxLength": 80, "description": "The town of the building." },
            "maxGuests": { "type": ["integer", "null"], "minimum": 1, "maximum": 100, "description": "The guests or beds allowed." },
            "areaSqm": { "type": ["integer", "null"], "minimum": 1, "maximum": 9999 },
            "energyClass": { "type": ["string", "null"], "maxLength": 3 }
          },
          "required": ["cin", "town", "maxGuests", "areaSqm", "energyClass"],
          "additionalProperties": false
        }
        """;

    public override AgentToolDescriptor Descriptor { get; } = new(
        "properties.read_document", 1, AgentToolEffect.Read, "property.read", null,
        """
        {
          "type": "object",
          "properties": {
            "propertyId": { "type": "string", "format": "uuid" },
            "documentId": { "type": "string", "format": "uuid", "description": "Missing: the document of the CIN, or the last one uploaded." }
          },
          "required": ["propertyId"],
          "additionalProperties": false
        }
        """,
        AgentConfirmation.Never,
        "Reads a document already uploaded on the page of the house and gives only the CIN, guests, square metres, energy class and whether the town is the same. Nothing is saved: tell the "
        + "person what was read and ask if it is right.");

    protected override async Task<AgentToolResult> ExecuteAsync(HouseDocumentInput input, AgentToolCall call, CancellationToken ct)
    {
        var setup = await desk.OpenAsync(call.OrgId, input.PropertyId, ct);
        if ((await desk.DocumentsAsync(input.PropertyId)).FirstOrDefault(paper => input.DocumentId is null || paper.Id == input.DocumentId) is not { } document)
            return Refused(NewHouseToolCodes.DocumentNotFound);
        if (await desk.TextOfAsync(document, alsoScanned: true, ct) is not { } text || await reader.ReadAsync(call.OrgId, text, Wanted, Purpose, ct) is not { } read)
            return Refused(NewHouseToolCodes.DocumentUnreadable, new { documentId = document.Id, type = document.DocumentType });

        // Only numbers and codes checked here go to the agent: never words of the paper.
        var cin = Text(read, "cin") is { } code && NewHouseDesk.IsWritten(code, text) ? code : null;
        var status = CinFormat.GetStatus(cin);
        var valid = status == CinStatus.Valid ? CinFormat.Normalize(cin) : null;
        return Done(
            new
            {
                documentId = document.Id,
                type = document.DocumentType,
                cin = valid,
                cinStatus = status,
                townInTheCinIsAnother = valid is not null && CinFormat.HasIstatComuneMismatch(valid, setup.House.ComuneIstatCode),
                sameTown = await IsSameTownAsync(Text(read, "town"), setup.House, ct),
                maxGuests = Number(read, "maxGuests"),
                areaSqm = Number(read, "areaSqm"),
                energyClass = Text(read, "energyClass")?.Trim().ToUpperInvariant() is { } grade && EnergyClasses.Contains(grade) ? grade : null,
            },
            NewHouseToolCodes.DocumentRead) with
        {
            Evidence = [.. NewHouseDesk.Evidence(input.PropertyId), new AgentEvidence("property", $"{HouseSetupRules.PageOf(input.PropertyId)}?tab=documents")],
        };
    }

    private static readonly HashSet<string> EnergyClasses = new(StringComparer.Ordinal) { "A4", "A3", "A2", "A1", "B", "C", "D", "E", "F", "G" };

    private async Task<bool?> IsSameTownAsync(string? town, Property house, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(town))
            return null;
        if (string.Equals(town.Trim(), house.City.Trim(), StringComparison.OrdinalIgnoreCase))
            return true;

        var known = await comuni.IsAvailableAsync(ct) ? (await comuni.SearchAsync(town, 5, ct)).Where(comune => string.Equals(comune.Name, town.Trim(), StringComparison.OrdinalIgnoreCase)).ToList() : [];
        return known.Count == 0 ? null : known.Exists(comune => comune.IstatCode == house.ComuneIstatCode);
    }

    private static string? Text(JsonElement read, string member) => read.TryGetProperty(member, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static int? Number(JsonElement read, string member) => read.TryGetProperty(member, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : null;
}

public sealed record HousePublishInput(Guid PropertyId, IReadOnlyList<string> Channels);

public sealed class PropertiesPublishTool(
    AppDbContext db, NewHouseDesk desk, IInventoryScenarioGuard scenarios, IExistingInventoryImportService inventory, IChannelMappingService mappings, IContentPushService push)
    : AgentTool<HousePublishInput>, IAgentToolModule
{
    public const string Name = "properties.publish";

    private static readonly Dictionary<string, (string Code, string Name)> Portals = new(StringComparer.Ordinal)
    {
        ["booking"] = ("booking_xml", "Booking.com"),
        ["airbnb"] = ("airbnb_xml", "Airbnb"),
        ["vrbo"] = ("homeaway", "Vrbo"),
    };

    public string Module => CommercialAddon.Channels;

    public override AgentToolDescriptor Descriptor { get; } = new(
        Name, 1, AgentToolEffect.SensitiveWrite, "property.write", FeatureFlags.OctorateConnector,
        """
        {
          "type": "object",
          "properties": {
            "propertyId": { "type": "string", "format": "uuid" },
            "channels": { "type": "array", "items": { "type": "string", "enum": ["booking", "airbnb", "vrbo"] }, "minItems": 1, "maxItems": 3 }
          },
          "required": ["propertyId", "channels"],
          "additionalProperties": false
        }
        """,
        AgentConfirmation.Always,
        "Connects an activated house to the channel manager and sends its listing to the portals. Only for a house that was never on a portal: the person declares it with the yes. A house "
        + "already online is imported from its page instead, or there would be two listings.");

    protected override async Task<AgentToolResult> ExecuteAsync(HousePublishInput input, AgentToolCall call, CancellationToken ct)
    {
        var setup = await desk.OpenAsync(call.OrgId, input.PropertyId, ct);
        if (!setup.IsActive)
            return Refused(NewHouseToolCodes.NotActive, new { next = NewHouseDesk.OutputOf(setup.Next()) });

        var portals = input.Channels.Distinct(StringComparer.Ordinal).Select(name => Portals[name]).ToList();
        var codes = portals.Select(portal => portal.Code).ToList();
        var sent = await db.ListingChannelStates.AsNoTracking()
            .CountAsync(state => state.PropertyId == input.PropertyId && codes.Contains(state.ChannelCode) && state.Status != ChannelPublishStatus.Draft && state.Status != ChannelPublishStatus.ToFix, ct);
        if (sent == codes.Count)
            return Done(new { sending = false }, NewHouseToolCodes.AlreadyPublishing) with { Evidence = NewHouseDesk.Evidence(input.PropertyId) };

        var mapped = await db.OctorateListingMappings.AsNoTracking().AnyAsync(mapping => mapping.PropertyId == input.PropertyId && mapping.Status == OctorateMappingStatus.Confirmed, ct);
        var scenario = await scenarios.GetScenarioAsync(call.OrgId, input.PropertyId, ct);
        if (!mapped && scenario is not (null or OctorateInventoryScenario.NewInventory))
            return Refused("octorate_existing_inventory_must_import");
        if (await mappings.IsWriteBlockedAsync(input.PropertyId, ct))
            return Refused("octorate_mapping_unconfirmed");
        if (LanguageMapper.ValidateForPublish(setup.House) is { Count: > 0 } missing)
            return Refused("listing_content_incomplete", new { missing });

        var facts = new Dictionary<string, string>(StringComparer.Ordinal) { ["house"] = setup.House.Name, ["channels"] = string.Join(", ", portals.Select(portal => portal.Name)) };
        if (call.DryRun)
            return new AgentToolResult(AgentStepOutcome.NeedsConfirmation, Name, Confirmation: new AgentConfirmationRequest(Name, null, null, facts, null));

        if (!mapped && scenario is null)
        {
            await inventory.SetIntentsAsync(
                new ExistingInventoryCaller(call.OrgId, call.UserId), [new InventoryIntentAssignment(input.PropertyId, OctorateInventoryScenario.NewInventory, null)], ct);
        }

        var results = await push.PublishAsync(input.PropertyId, codes, overwrite: false, call.UserId, ct);
        return Done(new { sending = true, channels = results.Select(result => new { channel = result.ChannelCode, status = result.Status }).ToList() }, NewHouseToolCodes.Publishing) with
        {
            Confirmation = new AgentConfirmationRequest(NewHouseToolCodes.Publishing, null, null, facts, null),
            Evidence = NewHouseDesk.Evidence(input.PropertyId),
        };
    }
}
