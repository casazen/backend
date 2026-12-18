using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Properties.Contracts;
using Casazen.Core.Properties.Entities;
using Casazen.Core.Properties.Enums;
using Casazen.Core.Properties.Services;
using Casazen.Core.Regulatory;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Properties.Services;

public sealed class PropertyAccessFieldService(AppDbContext db, IAccessCodeService accessCodes, TimeProvider clock) : IPropertyAccessFieldService
{
    private sealed record Legacy(Guid Id, DateTime UpdatedAt);

    public async Task<IReadOnlyList<PropertyAccessFieldView>> ListAsync(Guid orgId, Guid propertyId, CancellationToken ct = default)
    {
        await RequirePropertyAsync(orgId, propertyId, ct);
        var fields = await FieldsAsync(orgId, propertyId, ct);
        var names = await AuthorNamesAsync(fields.Select(f => f.SecretSetByUserId), ct);
        var views = fields.Select(f => ViewOf(f, names)).ToList();
        if (await LegacyAsync(orgId, propertyId, fields, ct) is { } legacy)
            views.Insert(0, LegacyView(legacy));
        return [.. views.OrderBy(v => v.SortOrder).ThenBy(v => v.Key, StringComparer.Ordinal)];
    }

    public async Task<PropertyAccessFieldView> CreateAsync(
        Guid orgId, Guid propertyId, PropertyAccessFieldCommand command, string userId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        await RequirePropertyAsync(orgId, propertyId, ct);
        Validate(command, creating: true);
        var key = command.Key!;
        var fields = await FieldsAsync(orgId, propertyId, ct);
        if (fields.Any(f => f.Key == key))
            throw new DomainConflictException(PropertyAccessFieldErrors.KeyTaken, PropertyAccessFieldErrors.KeyTakenMessageKey);

        if (key == PropertyAccessFieldRules.LegacyAccessCodeKey)
        {
            if (await LegacyAsync(orgId, propertyId, fields, ct) is not null)
                throw new DomainConflictException(PropertyAccessFieldErrors.KeyTaken, PropertyAccessFieldErrors.KeyTakenMessageKey);
            RequireLegacyShape(command);
            await accessCodes.SetAccessCodeAsync(propertyId, command.Value!.Trim(), userId, ct);
            return LegacyView((await LegacyAsync(orgId, propertyId, [], ct))!);
        }

        var now = clock.GetUtcNow().UtcDateTime;
        var field = new PropertyAccessField { OrgId = orgId, PropertyId = propertyId, CreatedAt = now };
        Apply(field, command, userId, now);
        db.Set<PropertyAccessField>().Add(field);
        await SaveAsync(ct);
        return ViewOf(field, await AuthorNamesAsync([field.SecretSetByUserId], ct));
    }

    public async Task<PropertyAccessFieldView> UpdateAsync(
        Guid orgId, Guid propertyId, Guid fieldId, PropertyAccessFieldCommand command, string userId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        await RequirePropertyAsync(orgId, propertyId, ct);
        Validate(command, creating: false);
        var field = await db.Set<PropertyAccessField>()
            .SingleOrDefaultAsync(f => f.Id == fieldId && f.OrgId == orgId && f.PropertyId == propertyId, ct);
        if (field is null)
        {
            var legacy = await LegacyAsync(orgId, propertyId, await FieldsAsync(orgId, propertyId, ct), ct);
            if (legacy is null || legacy.Id != fieldId)
                throw NotFound();
            if (command.Key != PropertyAccessFieldRules.LegacyAccessCodeKey)
                throw Invalid("key");
            RequireLegacyShape(command);
            if (!string.IsNullOrWhiteSpace(command.Value))
                await accessCodes.SetAccessCodeAsync(propertyId, command.Value.Trim(), userId, ct);
            return LegacyView((await LegacyAsync(orgId, propertyId, [], ct))!);
        }

        if (command.Key == PropertyAccessFieldRules.LegacyAccessCodeKey && field.Key != command.Key)
            throw Invalid("key");
        if (command.Type == AccessFieldType.Secret && field.Type != AccessFieldType.Secret && string.IsNullOrWhiteSpace(command.Value))
            throw Invalid("value");
        if (field.Key != command.Key && await db.Set<PropertyAccessField>()
                .AnyAsync(f => f.OrgId == orgId && f.PropertyId == propertyId && f.Key == command.Key && f.Id != fieldId, ct))
            throw new DomainConflictException(PropertyAccessFieldErrors.KeyTaken, PropertyAccessFieldErrors.KeyTakenMessageKey);

        Apply(field, command, userId, clock.GetUtcNow().UtcDateTime);
        await SaveAsync(ct);
        return ViewOf(field, await AuthorNamesAsync([field.SecretSetByUserId], ct));
    }

    public async Task DeleteAsync(Guid orgId, Guid propertyId, Guid fieldId, CancellationToken ct = default)
    {
        await RequirePropertyAsync(orgId, propertyId, ct);
        var deleted = await db.Set<PropertyAccessField>()
            .Where(f => f.Id == fieldId && f.OrgId == orgId && f.PropertyId == propertyId)
            .ExecuteDeleteAsync(ct);
        if (deleted > 0)
            return;
        var legacy = await db.PropertyAccessCodes.Where(c => c.Id == fieldId && c.OrgId == orgId && c.PropertyId == propertyId).ExecuteDeleteAsync(ct);
        if (legacy == 0)
            throw NotFound();
    }

    public async Task<IReadOnlyList<AccessFieldPlaceholder>> PlaceholdersAsync(Guid orgId, Guid propertyId, CancellationToken ct = default) =>
        [.. (await ListAsync(orgId, propertyId, ct))
            .Select(v => new AccessFieldPlaceholder(v.Placeholder, v.Label, v.Type == AccessFieldType.Secret))];

    public async Task<IReadOnlySet<string>> OrgKeysAsync(Guid orgId, CancellationToken ct = default)
    {
        var keys = await db.Set<PropertyAccessField>().AsNoTracking().Where(f => f.OrgId == orgId).Select(f => f.Key).Distinct().ToListAsync(ct);
        if (await db.PropertyAccessCodes.AsNoTracking().AnyAsync(c => c.OrgId == orgId, ct))
            keys.Add(PropertyAccessFieldRules.LegacyAccessCodeKey);
        return keys.ToHashSet(StringComparer.Ordinal);
    }

    public async Task<AccessFieldMessageValues> MessageValuesAsync(Guid orgId, Guid propertyId, string? language, CancellationToken ct = default)
    {
        var fields = await FieldsAsync(orgId, propertyId, ct);
        var values = fields
            .Where(f => f.Type != AccessFieldType.Secret && f.Visibility != AccessFieldVisibility.Internal)
            .Select(f => (f.Key, Value: PropertyAccessFieldRules.ValueIn(f.Value, PropertyAccessFieldRules.ReadTranslations(f.TranslationsJson), language)))
            .Where(f => !string.IsNullOrWhiteSpace(f.Value))
            .ToDictionary(f => f.Key, f => f.Value!, StringComparer.Ordinal);
        var secrets = fields
            .Where(f => f.Type == AccessFieldType.Secret && f.Visibility == AccessFieldVisibility.VerifiedGuest && !string.IsNullOrEmpty(f.EncryptedSecret))
            .Select(f => f.Key)
            .ToHashSet(StringComparer.Ordinal);
        if (await LegacyAsync(orgId, propertyId, fields, ct) is not null)
            secrets.Add(PropertyAccessFieldRules.LegacyAccessCodeKey);
        return new AccessFieldMessageValues(values, secrets);
    }

    public async Task<IReadOnlyList<GuestAccessField>> GuestListAsync(Guid orgId, Guid bookingId, string? language, CancellationToken ct = default)
    {
        var stay = await StayAsync(orgId, bookingId, ct);
        if (stay is null)
            return [];
        var fields = await FieldsAsync(orgId, stay.PropertyId, ct);
        var visible = fields
            .Where(f => PropertyAccessFieldRules.GuestMaySee(f.Visibility, stay.IdentityApproved, stay.InProgress))
            .OrderBy(f => f.SortOrder).ThenBy(f => f.Key, StringComparer.Ordinal)
            .Select(f => f.Type == AccessFieldType.Secret
                ? new GuestAccessField(f.Key, f.Label, f.Type, null, true)
                : new GuestAccessField(f.Key, f.Label, f.Type,
                    PropertyAccessFieldRules.ValueIn(f.Value, PropertyAccessFieldRules.ReadTranslations(f.TranslationsJson), language), false))
            .ToList();
        if (stay.IdentityApproved && stay.InProgress && await LegacyAsync(orgId, stay.PropertyId, fields, ct) is not null)
            visible.Insert(0, new GuestAccessField(PropertyAccessFieldRules.LegacyAccessCodeKey, string.Empty, AccessFieldType.Secret, null, true));
        return visible;
    }

    public async Task<string?> GuestRevealAsync(Guid orgId, Guid bookingId, string key, CancellationToken ct = default)
    {
        var stay = await StayAsync(orgId, bookingId, ct) ?? throw NotFound();
        var fields = await FieldsAsync(orgId, stay.PropertyId, ct);
        var field = fields.SingleOrDefault(f => f.Key == key);
        if (field is null)
        {
            if (key != PropertyAccessFieldRules.LegacyAccessCodeKey || await LegacyAsync(orgId, stay.PropertyId, fields, ct) is null)
                throw NotFound();
            return stay.InProgress ? await accessCodes.ReleaseToGuestAsync(bookingId, AccessCodeReleaseChannels.GuestArea, ct) : null;
        }

        if (field.Type != AccessFieldType.Secret)
            throw NotFound();
        if (!PropertyAccessFieldRules.GuestMaySee(field.Visibility, stay.IdentityApproved, stay.InProgress) || !stay.Active
            || await accessCodes.GetHoldReasonAsync(bookingId, ct) is not null || string.IsNullOrEmpty(field.EncryptedSecret))
            return null;

        await accessCodes.RecordReleaseAsync(bookingId, AccessCodeReleaseChannels.GuestArea, ct);
        return field.EncryptedSecret;
    }

    private sealed record Stay(Guid PropertyId, bool IdentityApproved, bool InProgress, bool Active);

    private async Task<Stay?> StayAsync(Guid orgId, Guid bookingId, CancellationToken ct)
    {
        var booking = await db.Bookings.AsNoTracking()
            .Where(b => b.Id == bookingId && b.OrgId == orgId)
            .Select(b => new { b.PropertyId, b.CheckInDate, b.CheckOutDate, b.Status, b.NoShowAt, b.Property.Timezone })
            .SingleOrDefaultAsync(ct);
        if (booking is null)
            return null;
        var latest = await db.BiometricVerificationLogs.AsNoTracking()
            .Where(l => l.OrgId == orgId && l.BookingId == bookingId)
            .OrderByDescending(l => l.CreatedAt)
            .Select(l => (BiometricOutcome?)l.Outcome)
            .FirstOrDefaultAsync(ct);
        var timezone = string.IsNullOrWhiteSpace(booking.Timezone) ? "Europe/Rome" : booking.Timezone;
        var today = DateOnly.FromDateTime(TimezoneHelper.ConvertUtcToLocal(clock.GetUtcNow().UtcDateTime, timezone));
        var active = AlloggiatiStatusRules.ActiveBookingStatuses.Contains(booking.Status) && booking.NoShowAt == null
            && booking.Status != BookingStatus.CheckedOut;
        var inProgress = active && today >= DateOnly.FromDateTime(booking.CheckInDate) && today <= DateOnly.FromDateTime(booking.CheckOutDate);
        return new Stay(booking.PropertyId, latest == BiometricOutcome.Accept, inProgress, active);
    }

    private static void Validate(PropertyAccessFieldCommand command, bool creating)
    {
        if (PropertyAccessFieldRules.InvalidFieldOf(command.Key, command.Label, command.Type, command.Visibility, command.Value, creating) is { } invalid)
            throw Invalid(invalid);
        if (command.Type == AccessFieldType.Secret && command.Visibility == AccessFieldVisibility.Public)
            throw new DomainRuleException(PropertyAccessFieldErrors.SecretNotPrivate, PropertyAccessFieldErrors.SecretNotPrivateMessageKey);
        if (command.Translations is { } translations && (translations.Count > PropertyAccessFieldRules.MaxTranslations
                || translations.Any(t => string.IsNullOrWhiteSpace(t.Language) || t.Language.Length > 10 || t.Value is { Length: > PropertyAccessField.ValueMaxLength })))
            throw Invalid("translations");
    }

    private static void RequireLegacyShape(PropertyAccessFieldCommand command)
    {
        if (command.Type != AccessFieldType.Secret)
            throw Invalid("type");
        if (command.Visibility != AccessFieldVisibility.VerifiedGuest)
            throw Invalid("visibility");
    }

    private static void Apply(PropertyAccessField field, PropertyAccessFieldCommand command, string userId, DateTime now)
    {
        var previousValue = field.Value;
        field.Key = command.Key!;
        field.Label = command.Label!.Trim();
        field.Type = command.Type!.Value;
        field.Visibility = command.Visibility!.Value;
        field.SortOrder = command.SortOrder ?? field.SortOrder;
        field.UpdatedAt = now;
        if (field.Type == AccessFieldType.Secret)
        {
            field.Value = null;
            field.TranslationsJson = "[]";
            if (!string.IsNullOrWhiteSpace(command.Value))
            {
                field.EncryptedSecret = command.Value.Trim();
                field.SecretSetAt = now;
                field.SecretSetByUserId = userId;
            }

            return;
        }

        field.EncryptedSecret = null;
        field.SecretSetAt = null;
        field.SecretSetByUserId = null;
        field.Value = command.Value!.Trim();
        var changed = previousValue is not null && !string.Equals(previousValue, field.Value, StringComparison.Ordinal);
        field.TranslationsJson = PropertyAccessFieldRules.WriteTranslations(
            PropertyAccessFieldRules.Merge(PropertyAccessFieldRules.ReadTranslations(field.TranslationsJson), command.Translations, changed));
    }

    private Task<List<PropertyAccessField>> FieldsAsync(Guid orgId, Guid propertyId, CancellationToken ct) =>
        db.Set<PropertyAccessField>().AsNoTracking().Where(f => f.OrgId == orgId && f.PropertyId == propertyId).ToListAsync(ct);

    private async Task<Legacy?> LegacyAsync(Guid orgId, Guid propertyId, IReadOnlyList<PropertyAccessField> fields, CancellationToken ct)
    {
        if (fields.Any(f => f.Key == PropertyAccessFieldRules.LegacyAccessCodeKey))
            return null;
        return await db.PropertyAccessCodes.AsNoTracking()
            .Where(c => c.OrgId == orgId && c.PropertyId == propertyId)
            .Select(c => new Legacy(c.Id, c.UpdatedAt))
            .FirstOrDefaultAsync(ct);
    }

    private async Task RequirePropertyAsync(Guid orgId, Guid propertyId, CancellationToken ct)
    {
        if (!await db.Properties.AsNoTracking().AnyAsync(p => p.Id == propertyId && p.OrgId == orgId, ct))
            throw NotFound();
    }

    private async Task<Dictionary<string, string>> AuthorNamesAsync(IEnumerable<string?> userIds, CancellationToken ct)
    {
        var ids = userIds.OfType<string>().Distinct().ToList();
        if (ids.Count == 0)
            return [];
        return (await db.Users.AsNoTracking().Where(u => ids.Contains(u.Id)).Select(u => new { u.Id, u.FirstName, u.LastName }).ToListAsync(ct))
            .ToDictionary(u => u.Id, u => string.IsNullOrWhiteSpace(u.LastName) ? u.FirstName.Trim() : $"{u.FirstName.Trim()} {u.LastName.Trim()[0]}.");
    }

    private static PropertyAccessFieldView ViewOf(PropertyAccessField field, IReadOnlyDictionary<string, string> names)
    {
        var secret = field.Type == AccessFieldType.Secret;
        return new PropertyAccessFieldView(
            field.Id, field.Key, field.Label, field.Type, field.Visibility, field.SortOrder, PropertyAccessFieldRules.Placeholder(field.Key),
            secret ? null : field.Value,
            secret && !string.IsNullOrEmpty(field.EncryptedSecret),
            secret ? field.SecretSetAt : null,
            secret && field.SecretSetByUserId is { } by ? names.GetValueOrDefault(by) : null,
            secret ? [] : PropertyAccessFieldRules.ReadTranslations(field.TranslationsJson),
            PropertyAccessFieldRules.WarningsOf(field.Type, field.Visibility, field.Value));
    }

    private static PropertyAccessFieldView LegacyView(Legacy legacy) =>
        new(legacy.Id, PropertyAccessFieldRules.LegacyAccessCodeKey, string.Empty, AccessFieldType.Secret, AccessFieldVisibility.VerifiedGuest, -1,
            PropertyAccessFieldRules.Placeholder(PropertyAccessFieldRules.LegacyAccessCodeKey), null, true, legacy.UpdatedAt, null, [], []);

    private async Task SaveAsync(CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (OrgTeamAccess.IsUniqueViolation(ex, PropertyAccessField.OncePerPropertyIndexName))
        {
            db.ChangeTracker.Clear();
            throw new DomainConflictException(PropertyAccessFieldErrors.KeyTaken, PropertyAccessFieldErrors.KeyTakenMessageKey);
        }
    }

    private static DomainRuleException Invalid(string field) =>
        new(PropertyAccessFieldErrors.Invalid, PropertyAccessFieldErrors.InvalidMessageKey)
        {
            Extensions = new Dictionary<string, object?> { ["field"] = field },
        };

    private static NotFoundException NotFound() => new("Access field not found")
    {
        Code = PropertyAccessFieldErrors.NotFound,
        MessageKey = PropertyAccessFieldErrors.NotFoundMessageKey,
    };
}
