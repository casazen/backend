using Casazen.Core.Entities;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Regulatory;
using Casazen.Core.Regulatory.GuestRegistration;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using static Casazen.Infrastructure.Regulatory.Services.SwissNotificationQueries;

namespace Casazen.Infrastructure.Services;

/// <inheritdoc cref="ISwissNotificationService" />
/// <remarks>
/// <para><b>Which properties.</b> The Swiss ones (country <c>CH</c>) whose regime, as the one resolver says it (<see cref="IGuestRegistrationRegimeResolver"/>: never a test of the canton
/// written here), the assisted notification covers (<see cref="SwissAssistedNotification.Covers"/>: not Ticino, an obligation to report to an authority) and, for the list, whose duty is
/// <see cref="GuestRegistrationEffectiveDuty.Required"/>: <c>Ask</c> and <c>NotRequired</c> never raise a day. The list is empty while <c>Features:GuestRegistrationRegimes</c> is off.</para>
/// <para><b>Which stays.</b> The bookings of the property that arrive on the day (the stored check-in date), confirmed, checked in or checked out
/// (<see cref="AlloggiatiStatusRules.ActiveBookingStatuses"/>, the one definition of a stay that owes a communication to the authority), not a no-show; the guests are the rows of the check-in
/// (<see cref="StayGuest"/>), or the booker alone while there are none. Every read names the org of the property, so a context with its tenant filter off (the job) never mixes orgs.
/// The day is the calendar day of the stored check-in date: Switzerland and Italy share the time zone rules.</para>
/// <para><b>A closed day</b> is a day with a <see cref="SwissNotificationDeclaration"/> of the property, the day and <i>this regime's code</i> (<see cref="Casazen.Core.Entities.SwissNotificationDeclaration.RegimeCode"/>):
/// <see cref="ListPendingDaysAsync"/> is the one place that applies it. The rows without a code are the notification to the Ticino police and close nothing here; no migration is needed
/// (the table was designed for this, E30/F02/US02/T01).</para>
/// <para><b>Nothing is sent and nothing is stored but the declaration</b>: the guests are read from the check-in on every request and never copied, the answer holds personal data and is for
/// the web layer to authorize (<c>guest.read</c>) and never to cache. The declaration is told live to the hosts of the property, best effort once the row is saved
/// (<see cref="TicinoDeclarationLiveRefresh"/>): a push that cannot be queued is logged with ids and never fails the person who declared. The logs hold ids and the day, never a guest.</para>
/// </remarks>
public sealed class SwissNotificationService(
    AppDbContext context,
    IGuestRegistrationRegimeResolver regimes,
    IFeatureFlags featureFlags,
    TimeProvider? timeProvider = null,
    IPushNotificationService? pushNotifications = null,
    ILogger<SwissNotificationService>? logger = null) : ISwissNotificationService
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;

    public async Task<SwissNotificationDay> GetDayAsync(Guid propertyId, DateOnly day, CancellationToken cancellationToken = default)
    {
        var (property, resolution) = await LoadCoveredPropertyAsync(propertyId, cancellationToken);
        var regime = resolution.Regime!;
        var today = _clock.TodayInRomeAsDateOnly();

        var stays = await ReadStaysAsync(context, property, day, cancellationToken);
        var (guests, issues) = SwissAssistedNotification.Plan(stays.Select(s => s.Facts), today);
        var declaration = await DeclarationsOf(property, regime.Code, day)
            .AsNoTracking()
            .OrderBy(d => d.DeclaredAt)
            .ThenBy(d => d.Id)
            .FirstOrDefaultAsync(cancellationToken);
        var declaredBy = declaration is null ? null : await DisplayNameAsync(context, declaration.DeclaredByUserId, cancellationToken);
        var pending = await ListPendingDaysAsync(property.OrgId, [property.Id], today, cancellationToken);

        return new SwissNotificationDay(
            property.Id,
            day,
            regime,
            resolution.EffectiveDuty,
            stays.Count,
            guests,
            issues,
            SwissAssistedNotification.DueAtUtc(regime, day, RomeCalendar.ZoneOf(property.Timezone), FirstArrival(stays)),
            declaration?.DeclaredAt,
            declaredBy,
            pending);
    }

    public async Task<IReadOnlyList<SwissPendingDay>> ListPendingDaysAsync(
        Guid? orgId,
        IReadOnlyCollection<Guid>? propertyIds,
        DateOnly today,
        CancellationToken cancellationToken = default)
    {
        if (!featureFlags.IsEnabled(FeatureFlags.GuestRegistrationRegimes) || propertyIds is { Count: 0 })
            return [];

        var propertyQuery = context.Properties.AsNoTracking().Where(p => p.Country.Trim().ToUpper() == "CH");
        if (orgId is { } onlyOrg)
            propertyQuery = propertyQuery.Where(p => p.OrgId == onlyOrg);
        if (propertyIds is not null)
            propertyQuery = propertyQuery.Where(p => propertyIds.Contains(p.Id));

        var swiss = await propertyQuery.ToListAsync(cancellationToken);
        if (swiss.Count == 0)
            return [];

        var resolutions = await regimes.ResolveManyAsync(swiss, cancellationToken);
        var raised = swiss
            .Where(p => resolutions.TryGetValue(p.Id, out var resolution)
                        && SwissAssistedNotification.Covers(resolution.Regime)
                        && resolution.EffectiveDuty == GuestRegistrationEffectiveDuty.Required)
            .ToDictionary(p => p.Id, p => (Property: p, Regime: resolutions[p.Id].Regime!));
        if (raised.Count == 0)
            return [];

        var ids = raised.Keys.ToList();
        var firstDay = today.AddDays(-ISwissNotificationService.PendingLookbackDays);
        var from = StoredDay(firstDay);
        var to = StoredDay(today.AddDays(1));
        var arrivals = await context.Bookings
            .AsNoTracking()
            .Where(b => ids.Contains(b.PropertyId)
                && AlloggiatiStatusRules.ActiveBookingStatuses.Contains(b.Status)
                && b.NoShowAt == null
                && b.CheckInDate >= from
                && b.CheckInDate < to)
            .Select(b => new { b.OrgId, b.PropertyId, b.CheckInDate, b.ArrivedAt })
            .ToListAsync(cancellationToken);

        var declared = (await context.SwissNotificationDeclarations
                .AsNoTracking()
                .Where(d => ids.Contains(d.PropertyId) && d.RegimeCode != null && d.ArrivalDay >= firstDay && d.ArrivalDay <= today)
                .Select(d => new { d.OrgId, d.PropertyId, d.RegimeCode, d.ArrivalDay })
                .ToListAsync(cancellationToken))
            .Select(d => (d.OrgId, d.PropertyId, d.RegimeCode, d.ArrivalDay))
            .ToHashSet();

        return arrivals
            .Where(a => raised.TryGetValue(a.PropertyId, out var owner) && owner.Property.OrgId == a.OrgId)
            .GroupBy(a => (a.PropertyId, Day: DateOnly.FromDateTime(a.CheckInDate)))
            .Where(g => !declared.Contains((raised[g.Key.PropertyId].Property.OrgId, g.Key.PropertyId, (string?)raised[g.Key.PropertyId].Regime.Code, g.Key.Day)))
            .Select(g =>
            {
                var (property, regime) = raised[g.Key.PropertyId];
                var recorded = g.Where(a => a.ArrivedAt.HasValue).Select(a => a.ArrivedAt!.Value).ToList();
                return new SwissPendingDay(
                    property.OrgId,
                    property.Id,
                    property.Name,
                    regime.Code,
                    g.Key.Day,
                    g.Count(),
                    SwissAssistedNotification.DueAtUtc(regime, g.Key.Day, RomeCalendar.ZoneOf(property.Timezone), recorded.Count == 0 ? null : recorded.Min()));
            })
            .OrderBy(d => d.Day)
            .ThenBy(d => d.PropertyName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    public async Task<SwissDeclaration> DeclareDayAsync(Guid propertyId, DateOnly day, string userId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);

        var (property, resolution) = await LoadCoveredPropertyAsync(propertyId, cancellationToken);
        var regimeCode = resolution.Regime!.Code;

        if (day > _clock.TodayInRomeAsDateOnly())
            throw new DomainRuleException(SwissNotificationErrorCodes.DeclarationDayInFuture, SwissNotificationErrorCodes.DeclarationDayInFutureMessageKey);

        // Idempotent: a day declared already answers the declaration that exists, whoever repeats the call; nothing else changes and nobody is told again.
        var existing = await FirstDeclarationAsync(property, regimeCode, day, cancellationToken);
        if (existing is not null)
            return await ToDeclarationAsync(existing, created: false, cancellationToken);

        var declaration = new SwissNotificationDeclaration
        {
            OrgId = property.OrgId,
            PropertyId = property.Id,
            ArrivalDay = day,
            DeclaredByUserId = userId,

            DeclaredAt = UtcDateTime.TruncateToMicroseconds(_clock.GetUtcNow().UtcDateTime),
            Channel = SwissNotificationChannels.Assisted,
            RegimeCode = regimeCode,
        };

        context.SwissNotificationDeclarations.Add(declaration);
        try
        {
            await context.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex, SwissNotificationDeclaration.NamedRegimeIndexName))
        {
            context.Entry(declaration).State = EntityState.Detached;
            var winner = await FirstDeclarationAsync(property, regimeCode, day, cancellationToken);
            if (winner is null)
                throw;

            return await ToDeclarationAsync(winner, created: false, cancellationToken);
        }

        // Ids, the regime and the day only: the log never names a guest, and the person is the Auth0 subject.
        _logger.LogInformation(
            "Swiss notification ({RegimeCode}) of property {PropertyId} for {ArrivalDay} declared by {UserId}",
            regimeCode,
            property.Id,
            day,
            userId);
        TicinoDeclarationLiveRefresh.TellSwiss(pushNotifications, property.OrgId, property.Id, property.Name, day, declared: true, declaration.DeclaredAt, _logger);
        return await ToDeclarationAsync(declaration, created: true, cancellationToken);
    }

    public async Task<bool> UndeclareDayAsync(Guid propertyId, DateOnly day, string userId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);

        var (property, resolution) = await LoadCoveredPropertyAsync(propertyId, cancellationToken);
        var regimeCode = resolution.Regime!.Code;
        var declarations = await DeclarationsOf(property, regimeCode, day).ToListAsync(cancellationToken);
        if (declarations.Count == 0)
            return false;

        context.SwissNotificationDeclarations.RemoveRange(declarations);
        try
        {
            await context.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            // A co-host undid the same declaration at the same moment and won: the row is gone, which is what was asked. This call has nothing to undo and tells nobody, the answer
            // is the idempotent one (false) and the winner told the hosts.
            foreach (var removed in declarations)
                context.Entry(removed).State = EntityState.Detached;

            _logger.LogInformation(
                "Swiss notification declaration ({RegimeCode}) of property {PropertyId} for {ArrivalDay} was already removed by a co-host when {UserId} undid it",
                regimeCode,
                property.Id,
                day,
                userId);
            return false;
        }

        _logger.LogInformation(
            "Swiss notification declaration ({RegimeCode}) of property {PropertyId} for {ArrivalDay} undone by {UserId}",
            regimeCode,
            property.Id,
            day,
            userId);
        TicinoDeclarationLiveRefresh.TellSwiss(pushNotifications, property.OrgId, property.Id, property.Name, day, declared: false, _clock.GetUtcNow().UtcDateTime, _logger);
        return true;
    }

    private async Task<(Property Property, GuestRegistrationResolution Resolution)> LoadCoveredPropertyAsync(Guid propertyId, CancellationToken cancellationToken)
    {
        var property = await context.Properties
            .AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == propertyId, cancellationToken)
            ?? throw new NotFoundException($"Property {propertyId} not found") { Code = "property_not_found", MessageKey = "PropertyNotFound" };

        var resolution = await regimes.ResolveAsync(property, cancellationToken);
        if (!SwissAssistedNotification.Covers(resolution.Regime))
            throw new DomainRuleException(SwissNotificationErrorCodes.NotApplicable, SwissNotificationErrorCodes.NotApplicableMessageKey);

        return (property, resolution);
    }

    private static DateTime? FirstArrival(IEnumerable<StayRead> stays)
    {
        var recorded = stays.Where(s => s.ArrivedAt.HasValue).Select(s => s.ArrivedAt!.Value).ToList();
        return recorded.Count == 0 ? null : recorded.Min();
    }

    private IQueryable<SwissNotificationDeclaration> DeclarationsOf(Property property, string regimeCode, DateOnly day) =>
        context.SwissNotificationDeclarations
            .Where(d => d.OrgId == property.OrgId && d.PropertyId == property.Id && d.ArrivalDay == day && d.RegimeCode == regimeCode);

    private Task<SwissNotificationDeclaration?> FirstDeclarationAsync(Property property, string regimeCode, DateOnly day, CancellationToken cancellationToken) =>
        DeclarationsOf(property, regimeCode, day).OrderBy(d => d.DeclaredAt).ThenBy(d => d.Id).FirstOrDefaultAsync(cancellationToken);

    private async Task<SwissDeclaration> ToDeclarationAsync(SwissNotificationDeclaration declaration, bool created, CancellationToken cancellationToken) =>
        new(
            declaration.PropertyId,
            declaration.ArrivalDay,
            declaration.RegimeCode ?? string.Empty,
            declaration.DeclaredAt,
            await DisplayNameAsync(context, declaration.DeclaredByUserId, cancellationToken),
            created);
}
