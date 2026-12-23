using System.Globalization;
using Casazen.Core.Entities;
using Casazen.Core.Exceptions;

namespace Casazen.Core.Properties.Services;

public abstract class PropertyBulkField
{
    public const int MaxProperties = 200;

    public const string FieldUnknownCode = "property_bulk_field_unknown";

    public const string ValueInvalidCode = "property_bulk_value_invalid";

    public const string PropertiesInvalidCode = "property_bulk_properties_invalid";

    // «0» is what an empty value writes on the amounts the property has no «not set» for, and the preview has to say so.
    private const string Zero = "0";

    private static readonly PropertyBulkField[] All =
    [
        new Time("checkInFrom", p => p.CheckInFrom, (p, time) => p.CheckInFrom = time,
            (p, time) => PropertyHouseRules.EnsureCheckInWindow(time, p.CheckInTo)),
        new Time("checkOutBy", p => p.CheckOutBy, (p, time) => p.CheckOutBy = time),
        new Time("lateArrivalUntil", p => p.LateArrivalUntil, (p, time) => p.LateArrivalUntil = time,
            (p, time) => PropertyGeneralDetails.EnsureLateArrival(p.CheckInTo, time)),
        new Number("damageDeposit", 50000m, "PropertyDamageDepositRange", p => p.DamageDeposit, (p, amount) => p.DamageDeposit = amount ?? 0m, Zero),
        new Number("cleaningFee", 10000m, "PropertyCleaningFeeRange", p => p.CleaningFee, (p, amount) => p.CleaningFee = amount ?? 0m, Zero),
        new CancellationPolicy(),
        new MinimumStay(),
        new Number("weekendSurchargePercent", PropertyStayRules.MaxWeekendSurchargePercent, "PropertyWeekendSurchargeRange",
            p => p.WeekendSurchargePercent, (p, percent) => p.WeekendSurchargePercent = percent ?? 0m, Zero),
        new StayDiscount("weeklyDiscountPercent", PropertyStartingValueRules.WeeklyNights),
        new StayDiscount("monthlyDiscountPercent", PropertyStartingValueRules.MonthlyNights),
        new Number("petFee", 1000m, "PropertyPetFeeRange", p => p.PetFee, (p, fee) => p.PetFee = fee),
        new Number("extraGuestFeePerNight", PropertyHouseRules.MaxExtraGuestFeePerNight, "PropertyExtraGuestFeeRange",
            p => p.ExtraGuestFeePerNight, (p, fee) => p.ExtraGuestFeePerNight = fee),
    ];

    private PropertyBulkField(string name) => Name = name;

    public static IReadOnlyList<string> Names { get; } = [.. All.Select(field => field.Name)];

    public string Name { get; }

    public virtual bool IsCancellationPolicy => false;

    public static PropertyBulkField Of(string? name) =>
        All.FirstOrDefault(field => string.Equals(field.Name, name, StringComparison.Ordinal))
        ?? throw new DomainRuleException(FieldUnknownCode, "PropertyBulkFieldUnknown");

    public abstract string? Normalize(string? value);

    public abstract string? Read(Property property);

    public abstract void Write(Property property, string? normalized);

    public virtual void EnsureFits(Property property, string? normalized)
    {
    }

    private static DomainRuleException Invalid() => new(ValueInvalidCode, "PropertyBulkValueInvalid");

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? Text(decimal? amount) => amount?.ToString("0.##", CultureInfo.InvariantCulture);

    private static decimal Amount(string text) =>
        decimal.TryParse(text, NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var amount)
            ? Math.Round(amount, 2, MidpointRounding.AwayFromZero)
            : throw Invalid();

    private sealed class Time(
        string name, Func<Property, TimeOnly?> read, Action<Property, TimeOnly?> write, Action<Property, TimeOnly?>? ensureFits = null)
        : PropertyBulkField(name)
    {
        public override string? Normalize(string? value) => Blank(value) is { } text ? Format(Parse(text)) : null;

        public override string? Read(Property property) => Format(read(property));

        public override void Write(Property property, string? normalized) => write(property, normalized is null ? null : Parse(normalized));

        public override void EnsureFits(Property property, string? normalized) =>
            ensureFits?.Invoke(property, normalized is null ? null : Parse(normalized));

        private static string? Format(TimeOnly? time) => time?.ToString("HH:mm", CultureInfo.InvariantCulture);

        private static TimeOnly Parse(string text) =>
            TimeOnly.TryParseExact(text, ["HH:mm", "HH:mm:ss"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)
                ? new TimeOnly(time.Hour, time.Minute)
                : throw Invalid();
    }

    private sealed class Number(
        string name, decimal max, string rangeKey, Func<Property, decimal?> read, Action<Property, decimal?> write, string? whenEmpty = null)
        : PropertyBulkField(name)
    {
        public override string? Normalize(string? value)
        {
            if (Blank(value) is not { } text)
                return whenEmpty;
            var amount = Amount(text);
            return amount >= 0m && amount <= max ? Text(amount) : throw new DomainRuleException(ValueInvalidCode, rangeKey, Name, 0, max);
        }

        public override string? Read(Property property) => Text(read(property));

        public override void Write(Property property, string? normalized) => write(property, normalized is null ? null : Amount(normalized));
    }

    private sealed class MinimumStay() : PropertyBulkField("minNights")
    {
        public override string? Normalize(string? value)
        {
            if (Blank(value) is not { } text)
                return null;
            return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var nights) && PropertyStayRules.IsValidMinNights(nights)
                ? nights.ToString(CultureInfo.InvariantCulture)
                : throw new DomainRuleException(ValueInvalidCode, "PropertyMinNightsInvalid");
        }

        public override string? Read(Property property) => property.MinNights?.ToString(CultureInfo.InvariantCulture);

        public override void Write(Property property, string? normalized) =>
            property.MinNights = normalized is null ? null : int.Parse(normalized, CultureInfo.InvariantCulture);
    }

    private sealed class CancellationPolicy() : PropertyBulkField("cancellationPolicyId")
    {
        public override bool IsCancellationPolicy => true;

        public override string? Normalize(string? value) =>
            Blank(value) is not { } text ? null : Guid.TryParse(text, out var id) && id != Guid.Empty ? id.ToString() : throw Invalid();

        public override string? Read(Property property) => property.CancellationPolicyId?.ToString();

        public override void Write(Property property, string? normalized) =>
            property.CancellationPolicyId = normalized is null ? null : Guid.Parse(normalized);
    }

    // The discount of a stay is a row of its own (PropertyStayDiscount), read and written by the service of the stay discounts, not a column of the property.
    public sealed class StayDiscount(string name, int nights) : PropertyBulkField(name)
    {
        public int Nights { get; } = nights;

        public override string? Normalize(string? value)
        {
            if (Blank(value) is not { } text)
                return null;
            var percent = Amount(text);
            return percent > 0m && percent <= PropertyStayDiscount.MaxPercentOff
                ? Text(percent)
                : throw new DomainRuleException(ValueInvalidCode, "PropertyStayDiscountsPercentInvalid", PropertyStayDiscount.MaxPercentOff);
        }

        public override string? Read(Property property) => throw new NotSupportedException();

        public override void Write(Property property, string? normalized) => throw new NotSupportedException();

        public static string? Format(decimal? percent) => Text(percent);

        public static decimal PercentOf(string normalized) => Amount(normalized);
    }
}
