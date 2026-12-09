using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Multitenancy;
using Casazen.Core.Options;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Jobs;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Octorate;

public enum OctorateRoomCalendarOutcome
{
    NotLinked,
    AlreadyOpen,
    Opened,
    StillClosed,
    Refused,
}

public sealed class OctorateLinkActivation(
    AppDbContext db,
    IOctorateApiClient client,
    IOctorateOrgScope scope,
    IBackgroundTenantScope tenant,
    ICalendarChangeRecorder recorder,
    IFeatureFlags featureFlags,
    IOptions<OctorateCalendarOptions> calendar,
    IHostEnvironment host,
    TimeProvider clock,
    ILogger<OctorateLinkActivation> logger,
    IBackgroundJobClient? jobs = null)
{
    private const string Tenant = AppDbContext.TenantQueryFilter;

    [AutomaticRetry(Attempts = 3)]
    public async Task RunAsync(Guid preparationId, CancellationToken ct)
    {
        if (!featureFlags.IsEnabled(FeatureFlags.OctorateConnector))
            return;

        var link = await LinkAsync(preparationId, ct);
        if (link is null)
        {
            logger.LogInformation("Octorate preparation {PreparationId} has no confirmed room mapping: nothing to activate", preparationId);
            return;
        }

        tenant.EnterOrg(link.OrgId);
        var room = await OpenRoomAsync(link, ct);
        var chat = await ChatModuleAsync(link, ct);
        var publication = await PublishCalendarAsync(preparationId, link, ct);
        jobs?.Enqueue<OctorateBookingImportJob>(job => job.ExecuteLinkedPropertyAsync(link.OrgId, link.PropertyId, CancellationToken.None));
        jobs?.Enqueue<OctorateListingAutoSyncJob>(job => job.ExecutePropertyAsync(link.OrgId, link.PropertyId, CancellationToken.None));
        logger.LogInformation(
            "Octorate preparation {PreparationId} activated: room {RoomOutcome}, chat module {ChatModule}, calendar process {ProcessId}, booking import, direct bookings and content queued",
            preparationId, room, chat?.ToString() ?? "not stated", publication);
    }

    // Octorate refuses every chat call of a license without the chat module: the flag tells that refusal from a broken message sync.
    private async Task<bool?> ChatModuleAsync(Link link, CancellationToken ct)
    {
        using var _ = scope.Use(link.OrgId);
        try
        {
            var license = await client.GetAccommodationLicenseAsync(link.AccommodationId, ct);
            return license.Modules.TryGetValue("chat", out var on) ? on : null;
        }
        catch (OctorateException ex) when (ex is not (OctorateRateLimitException or OctorateServerException))
        {
            return null;
        }
    }

    private async Task<Link?> LinkAsync(Guid preparationId, CancellationToken ct)
    {
        var environment = OctorateEnvironments.Of(host);
        var row = await db.OctoratePreparations.IgnoreQueryFilters([Tenant]).AsNoTracking()
            .Where(r => r.Id == preparationId && r.Environment == environment && r.Status == OctoratePreparationStatus.Ready && r.AccommodationId != null)
            .Select(r => new { r.OrgId, r.PropertyId, r.AccommodationId })
            .SingleOrDefaultAsync(ct);
        if (row is null)
            return null;

        var product = await db.OctorateListingMappings.IgnoreQueryFilters([Tenant]).AsNoTracking()
            .Where(m => m.OrgId == row.OrgId && m.PropertyId == row.PropertyId && m.OctorateAccommodationId == row.AccommodationId
                && m.Status == OctorateMappingStatus.Confirmed && m.OctorateProductId != null)
            .Select(m => m.OctorateProductId)
            .SingleOrDefaultAsync(ct);
        return product is null ? null : new Link(row.OrgId, row.PropertyId, row.AccommodationId!, product);
    }

    private async Task<OctorateRoomCalendarOutcome> OpenRoomAsync(Link link, CancellationToken ct)
    {
        using var _ = scope.Use(link.OrgId);
        var room = (await client.GetRoomsAsync(link.AccommodationId, ct)).FirstOrDefault(r => r.Id == link.RoomId);
        if (room is null)
            return OctorateRoomCalendarOutcome.NotLinked;
        if (IsOpen(room))
            return OctorateRoomCalendarOutcome.AlreadyOpen;

        try
        {
            await client.OpenRoomToCalendarAsync(link.AccommodationId, link.RoomId, ct);
        }
        catch (OctorateException ex) when (ex is not (OctorateRateLimitException or OctorateServerException))
        {
            logger.LogWarning("Octorate room {RoomId} of accommodation {AccommodationId}: the calendar flags were refused ({Code})",
                link.RoomId, link.AccommodationId, ex.Code);
            return OctorateRoomCalendarOutcome.Refused;
        }

        var reread = (await client.GetRoomsAsync(link.AccommodationId, ct)).FirstOrDefault(r => r.Id == link.RoomId);
        return reread is not null && IsOpen(reread) ? OctorateRoomCalendarOutcome.Opened : OctorateRoomCalendarOutcome.StillClosed;
    }

    internal static bool IsOpen(OctorateRoom room) => room.InCalendar == true && room.InManualReservations == true;

    private async Task<Guid> PublishCalendarAsync(Guid preparationId, Link link, CancellationToken ct)
    {
        var processId = PublicationIdOf(preparationId);
        if (await db.CalendarChangeProcesses.AnyAsync(p => p.Id == processId, ct))
            return processId;

        var first = clock.TodayInRomeAsDateOnly();
        CalendarChangeRecord record;
        try
        {
            record = await recorder.RecordAsync(
                CalendarChangeKind.Publication,
                [new CalendarWindow(link.PropertyId, first, first.AddDays(calendar.Value.Horizon - 1))],
                null,
                JsonSerializer.Serialize(new { preparationId = preparationId.ToString("N") }),
                ct,
                processId);
            await db.SaveChangesAsync(ct);
        }
        catch (NotFoundException)
        {
            return processId;
        }
        catch (DbUpdateException)
        {
            // A concurrent run of this job may have recorded the same publication first.
            db.ChangeTracker.Clear();
            if (await db.CalendarChangeProcesses.AsNoTracking().AnyAsync(p => p.Id == processId, ct))
                return processId;
            throw;
        }

        if (record.NeedsRun)
            jobs?.Enqueue<CalendarChangeProcessJob>(job => job.RunAsync(processId, CancellationToken.None));
        return processId;
    }

    internal static Guid PublicationIdOf(Guid preparationId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes("calendar-link:" + preparationId.ToString("N")));
        return new Guid(hash.AsSpan(0, 16));
    }

    private sealed record Link(Guid OrgId, Guid PropertyId, string AccommodationId, string RoomId);
}
