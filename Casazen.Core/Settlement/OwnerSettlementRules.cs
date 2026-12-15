using System.Globalization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;

namespace Casazen.Core.Settlement;

public static class SettlementChannels
{
    public static IReadOnlyList<SettlementChannel> All { get; } = Enum.GetValues<SettlementChannel>();

    public static SettlementChannel Of(BookingSource source, string? channelLabel) => source switch
    {
        BookingSource.Airbnb => SettlementChannel.Airbnb,
        BookingSource.BookingCom => SettlementChannel.BookingCom,
        BookingSource.Expedia => SettlementChannel.Expedia,
        BookingSource.Vrbo => SettlementChannel.Vrbo,
        BookingSource.Direct => SettlementChannel.BookingEngine,
        BookingSource.Manual => SettlementChannel.Pms,
        BookingSource.Local => SettlementChannel.Offline,
        BookingSource.OtherChannel => OfLabel(channelLabel),
        _ => SettlementChannel.Other,
    };

    public static IReadOnlyList<SettlementChannel> Parse(string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored))
            return [];
        return stored.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(part => Enum.TryParse<SettlementChannel>(part, ignoreCase: true, out var channel) && Enum.IsDefined(channel) ? channel : (SettlementChannel?)null)
            .Where(channel => channel is not null)
            .Select(channel => channel!.Value)
            .Distinct()
            .Order()
            .ToList();
    }

    public static string Format(IEnumerable<SettlementChannel> channels) =>
        string.Join(',', channels.Where(Enum.IsDefined).Distinct().Order().Select(c => c.ToString()));

    private static SettlementChannel OfLabel(string? label)
    {
        var compact = new string((label ?? string.Empty).Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
        if (compact.Contains("hometogo", StringComparison.Ordinal))
            return SettlementChannel.HomeToGo;
        if (compact.Contains("marriott", StringComparison.Ordinal))
            return SettlementChannel.MarriottHv;
        if (compact.Contains("pricelabs", StringComparison.Ordinal))
            return SettlementChannel.PriceLabs;
        if (compact.Contains("vrbo", StringComparison.Ordinal) || compact.Contains("homeaway", StringComparison.Ordinal))
            return SettlementChannel.Vrbo;
        return SettlementChannel.Other;
    }
}

/// <summary>The facts of a stay the settlement rows of its property are matched and computed on.</summary>
public sealed record SettlementStay(
    SettlementChannel Channel,
    DateOnly Arrival,
    DateOnly Departure,
    DateOnly Booked,
    int Guests,
    decimal Gross,
    decimal Cleaning,
    decimal ChannelCommission)
{
    public int Nights => Math.Max(1, Departure.DayNumber - Arrival.DayNumber);

    public DateOnly DayOf(SettlementDateReference reference) => reference switch
    {
        SettlementDateReference.Arrival => Arrival,
        SettlementDateReference.Booking => Booked,
        _ => Departure,
    };
}

public sealed record SettlementItemShare(Guid ItemId, string Name, decimal Amount, SettlementParty IncludeIn, bool InManagerPercent, bool InWithholdingBase);

/// <summary>
/// How a stay is split by a «Percentuale Property Manager» row: what the owner gets before the manager's percentage (<see cref="OwnerGross"/>), the portal commission
/// the owner bears (<see cref="OwnerChannelCommission"/>, VAT of the commission included), the part the manager bears for information
/// (<see cref="ManagerChannelCommission"/>), the manager's percentage (<see cref="ManagerCommission"/>) and the base the withholding is decided on
/// (<see cref="WithholdingBase"/>).
/// </summary>
public sealed record SettlementOutcome(
    Guid RuleId,
    decimal OwnerGross,
    decimal OwnerChannelCommission,
    decimal ManagerChannelCommission,
    decimal PercentBase,
    decimal ManagerCommission,
    decimal WithholdingBase,
    IReadOnlyList<SettlementItemShare> Items)
{
    /// <summary>Present only when fees are excluded. Split before deducting the specific share's actual fee.</summary>
    public decimal? BaseBeforeManagerFee { get; init; }

    public decimal OwnerShare => OwnerGross - OwnerChannelCommission - ManagerCommission;
}

public sealed record PercentChargeAmount(Guid ChargeId, string Description, decimal Base, decimal Taxable, decimal Vat, decimal VatPercent)
{
    public decimal Total => Taxable + Vat;
}

public static class OwnerSettlementRules
{
    /// <summary>
    /// The cities where Booking.com keeps 18% instead of 15% on an Italian property (the list the agency keeps with its previous PMS): the default of the portal's
    /// commission there when neither the reservation nor a rule says it.
    /// </summary>
    public static IReadOnlySet<string> BookingComEighteenPercentCities { get; } = new HashSet<string>(
        [
            "abano terme", "agrigento", "arezzo", "assisi", "bari", "bergamo", "bologna", "brescia", "cagliari", "catania", "cortona", "firenze", "genova",
            "grosseto", "la spezia", "livorno", "lucca", "mantova", "maranello", "marghera", "mestre", "milano", "milazzo", "modena", "montegrotto terme", "monza",
            "napoli", "noto", "olbia", "orvieto", "padova", "palermo", "parma", "pavia", "perugia", "pisa", "reggio emilia", "rho", "roma", "salerno",
            "san giuliano terme", "siena", "siracusa", "taormina", "torino", "trapani", "treviso", "trieste", "udine", "varese", "verona", "vicenza",
        ],
        StringComparer.Ordinal);

    public const decimal BookingComCityPercent = 18m;

    public static bool IsBookingComEighteenPercentCity(string? city, string? country) =>
        (string.IsNullOrWhiteSpace(country) || string.Equals(country.Trim(), "IT", StringComparison.OrdinalIgnoreCase))
        && !string.IsNullOrWhiteSpace(city)
        && BookingComEighteenPercentCities.Contains(city.Trim().ToLower(CultureInfo.GetCultureInfo("it-IT")));

    public static bool Covers(IEnumerable<SettlementChannel> channels, DateOnly validFrom, DateOnly? validTo, SettlementChannel channel, DateOnly day) =>
        channels.Contains(channel) && validFrom <= day && (validTo is not { } last || last >= day);

    public static PropertySettlementRule? RuleFor(IEnumerable<PropertySettlementRule> rules, SettlementStay stay)
    {
        ArgumentNullException.ThrowIfNull(rules);
        return rules
            .Where(r => Covers(SettlementChannels.Parse(r.Channels), r.ValidFrom, r.ValidTo, stay.Channel, stay.DayOf(r.DateReference)))
            .Where(r => (r.MinNights is null || stay.Nights >= r.MinNights) && (r.MaxNights is null || stay.Nights <= r.MaxNights))
            .OrderByDescending(r => r.Priority)
            .ThenByDescending(r => r.ValidFrom)
            .ThenBy(r => r.SortOrder)
            .ThenByDescending(r => r.UpdatedAt)
            .ThenBy(r => r.Id)
            .FirstOrDefault();
    }

    public static IReadOnlyList<PropertyBookingRevenueItem> ItemsFor(IEnumerable<PropertyBookingRevenueItem> items, SettlementStay stay) =>
        items.Where(i => Covers(SettlementChannels.Parse(i.Channels), i.ValidFrom, i.ValidTo, stay.Channel, stay.DayOf(i.DateReference)))
            .OrderBy(i => i.Name, StringComparer.Ordinal)
            .ThenBy(i => i.Id)
            .ToList();

    public static IReadOnlyList<OwnerPercentCharge> ChargesFor(IEnumerable<OwnerPercentCharge> charges, SettlementStay stay) =>
        charges.Where(c => Covers(SettlementChannels.Parse(c.Channels), c.ValidFrom, c.ValidTo, stay.Channel, stay.DayOf(c.DateReference)))
            .OrderBy(c => c.SortOrder)
            .ThenBy(c => c.CreatedAt)
            .ThenBy(c => c.Id)
            .ToList();

    public static decimal ItemAmount(PropertyBookingRevenueItem item, SettlementStay stay)
    {
        ArgumentNullException.ThrowIfNull(item);
        var amount = item.Amount;
        if (item.Frequency == RevenueItemFrequency.PerNight)
            amount *= stay.Nights;
        if (item.GuestBasis == RevenueItemGuestBasis.PerGuest)
            amount *= Math.Max(1, stay.Guests);
        return Round(amount);
    }

    /// <summary>
    /// Splits a stay by its row. The items are taken out of the gross at their amount (they are already net of the portal's cut: a Booking.com cleaning of 90 is an
    /// item of 73.53), so the commission of the whole reservation is borne by the stay and, pro rata, by the cleaning the reservation carries. With «Scorpora
    /// commissioni» the commission (with «IVA Commissioni» on it, the VAT of the reverse charge) leaves the shared amount before the manager's percentage, so the owner
    /// bears its part; otherwise the party of «Commissioni in carico a» bears it. «Includi commissioni in: Non includere» keeps the commission out of the owner's
    /// account (another row charges it, as the percentage of the portals does in Switzerland).
    /// </summary>
    public static SettlementOutcome Split(PropertySettlementRule rule, SettlementStay stay, IReadOnlyList<PropertyBookingRevenueItem> items)
    {
        ArgumentNullException.ThrowIfNull(rule);
        ArgumentNullException.ThrowIfNull(stay);
        ArgumentNullException.ThrowIfNull(items);

        var gross = Math.Max(0m, stay.Gross);
        var cleaning = Math.Clamp(stay.Cleaning, 0m, gross);
        var available = gross - cleaning;
        var shares = new List<SettlementItemShare>(items.Count);
        foreach (var item in items)
        {
            var amount = Math.Min(ItemAmount(item, stay), available);
            if (amount <= 0m)
                continue;
            available -= amount;
            shares.Add(new SettlementItemShare(
                item.Id, item.Name, amount, item.IncludeIn, item.IncludeInManagerPercent, item.WithholdingTreatment == SettlementTaxTreatment.Include));
        }

        var accommodation = available;
        var commission = Round(Math.Max(0m, stay.ChannelCommission) * (1m + rule.ChannelCommissionVatPercent / 100m));
        var onStay = accommodation + cleaning > 0m ? Round(commission * accommodation / (accommodation + cleaning)) : commission;
        var onCleaning = commission - onStay;

        var cleaningToOwner = rule.CleaningIn == SettlementDocumentTarget.Owner;
        var commissionsOutOfOwnerAccount = rule.CommissionsIn == SettlementDocumentTarget.None;
        var ownerBears = !commissionsOutOfOwnerAccount && (rule.DeductChannelCommission || rule.CommissionsBorneBy == SettlementParty.Owner);
        var ownerCommission = ownerBears ? onStay + (cleaningToOwner ? onCleaning : 0m) : 0m;
        var managerCommission = commission - ownerCommission;

        var percentBase = rule.DeductChannelCommission ? accommodation - onStay : accommodation;
        if (rule.PercentBase == ManagerPercentBase.StayAndFinalCleaning)
            percentBase += rule.DeductChannelCommission ? cleaning - onCleaning : cleaning;
        percentBase += shares.Where(s => s.InManagerPercent).Sum(s => s.Amount);
        if (rule.DeductVat && rule.StayVatPercent is > 0m)
            percentBase /= 1m + rule.StayVatPercent.Value / 100m;
        percentBase = Round(Math.Max(0m, percentBase));
        var managerPart = Round(percentBase * rule.ManagerPercent / 100m);
        if (percentBase > 0m)
            managerPart = Math.Clamp(managerPart, rule.MinimumFee ?? 0m, rule.MaximumFee ?? decimal.MaxValue);

        var ownerGross = accommodation + (cleaningToOwner ? cleaning : 0m) + shares.Where(s => s.IncludeIn == SettlementParty.Owner).Sum(s => s.Amount);
        var outOfBase = shares.Where(s => s.IncludeIn == SettlementParty.Owner && !s.InWithholdingBase).Sum(s => s.Amount);
        decimal? beforeFee = rule.WithholdingOnCommissions == SettlementTaxTreatment.Exclude
            ? ownerGross - ownerCommission - outOfBase
            : null;
        var withholdingBase = beforeFee is { } basis ? basis - managerPart : ownerGross - outOfBase;
        return new SettlementOutcome(rule.Id, ownerGross, ownerCommission, managerCommission, percentBase, managerPart, Math.Max(0m, withholdingBase), shares)
        {
            BaseBeforeManagerFee = beforeFee,
        };
    }

    /// <summary>
    /// The base of each percentage charge on a stay, in their order, not rounded: they are summed over the month and rounded once, as «addebiti mensili».
    /// «Pernottamento (commissioni escluse)» is the stay without the cleaning, less the portal's commission and less the taxable part of the charges before it on
    /// the same stay (so the manager's 28% is on what is left after the portals' 17.3%); «Commissioni» adds the portal's commission back; «Pulizie» adds the cleaning.
    /// </summary>
    public static IReadOnlyList<(OwnerPercentCharge Charge, decimal Base)> PercentChargeBases(IReadOnlyList<OwnerPercentCharge> charges, SettlementStay stay)
    {
        ArgumentNullException.ThrowIfNull(charges);
        ArgumentNullException.ThrowIfNull(stay);
        var gross = Math.Max(0m, stay.Gross);
        var cleaning = Math.Clamp(stay.Cleaning, 0m, gross);
        var commission = Math.Max(0m, stay.ChannelCommission);
        var accommodation = gross - cleaning;
        var previousTaxable = 0m;
        var previousTotal = 0m;
        var result = new List<(OwnerPercentCharge, decimal)>(charges.Count);
        foreach (var charge in charges)
        {
            // The original method deducts only taxable percentage components, without the per-stay flat charges.
            var before = charge.Basis switch
            {
                PercentChargeBasis.Independent => 0m,
                PercentChargeBasis.PreviousTotal => previousTotal,
                _ => previousTaxable,
            };
            var basis = (charge.OnStay ? Math.Max(0m, accommodation - commission - before) : 0m)
                + (charge.OnCommissions ? commission : 0m)
                + (charge.OnCleaning ? cleaning : 0m);
            var amount = basis * charge.Percent / 100m;
            var multiplier = 1m + Math.Max(0m, charge.VatPercent) / 100m;
            previousTaxable += charge.PercentIncludesVat ? amount / multiplier : amount;
            var withFixed = amount + (charge.AmountPerBooking ?? 0m);
            previousTotal += charge.PercentIncludesVat ? withFixed : withFixed * multiplier;
            result.Add((charge, basis));
        }

        return result;
    }

    /// <summary>
    /// The charge of a month from the sum of its bases and the number of stays: a percentage that contains its VAT gives the total (17.3% = 16% + 8.1%), one without
    /// gives the taxable amount and the VAT goes on top. <c>null</c> when there is nothing to charge.
    /// </summary>
    public static PercentChargeAmount? PercentChargeOf(OwnerPercentCharge charge, decimal monthBase, decimal stays)
    {
        ArgumentNullException.ThrowIfNull(charge);
        var amount = Round(monthBase * charge.Percent / 100m) + Round((charge.AmountPerBooking ?? 0m) * stays);
        if (amount <= 0m)
            return null;

        var rate = Math.Max(0m, charge.VatPercent);
        decimal taxable;
        decimal vat;
        if (charge.PercentIncludesVat)
        {
            taxable = Round(amount / (1m + rate / 100m));
            vat = amount - taxable;
        }
        else
        {
            taxable = amount;
            vat = Round(amount * rate / 100m);
        }

        return new PercentChargeAmount(charge.Id, charge.Description, Round(monthBase), taxable, vat, rate);
    }

    public static decimal Round(decimal value) => Math.Round(value, 2, MidpointRounding.ToEven);
}
