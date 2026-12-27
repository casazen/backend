using Casazen.Core.Authorization;
using Casazen.Core.Calendar.Contracts;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Casazen.Infrastructure.Calendar.Services;

/// <summary>
/// Where a change of the price or of the rules of a night arrives by itself. The site of CasaZen reads the calendar where it is and the channel manager receives it; a portal
/// connected with an iCal calendar gets the taken nights and nothing else, so there a person repeats the change by hand.
/// </summary>
public sealed class CalendarChannelReader(AppDbContext db, ICalendarChangeService changes, IListingStatusService listings, IConfiguration configuration)
{
    private const string Booking = "Booking.com";
    private const string Airbnb = "Airbnb";

    /// <param name="firstChangeOf">The first change that would really be made to a house; <c>null</c> when nothing changes there.</param>
    public async Task<IReadOnlyDictionary<Guid, CalendarChannelReach>> OfAsync(
        HostScope scope, IReadOnlyList<Property> properties, Func<Guid, CalendarChangeRequest?> firstChangeOf, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(properties);
        ArgumentNullException.ThrowIfNull(firstChangeOf);

        var ids = properties.Select(property => property.Id).ToList();
        var listed = (await listings.GetSummaryAsync(scope, ct)).Where(summary => ids.Contains(summary.PropertyId)).ToDictionary(summary => summary.PropertyId, summary => summary.Channels);
        var calendars = await db.PropertyICalFeeds.AsNoTracking().Where(feed => feed.OrgId == scope.OrgId && ids.Contains(feed.PropertyId)).Select(feed => new { feed.PropertyId, feed.Channel }).ToListAsync(ct);
        var connected = await CommercialModuleAccess.HasAsync(db, scope.OrgId, CommercialAddon.Channels, configuration, ct);

        var reach = new Dictionary<Guid, CalendarChannelReach>(properties.Count);
        foreach (var property in properties)
        {
            var (mirrored, roomNotChosen) = connected ? await ReachOfAsync(scope, firstChangeOf(property.Id), ct) : (false, false);
            var receives = mirrored && !roomNotChosen;
            var byManager = listed.GetValueOrDefault(property.Id, []).Select(code => new CalendarChannel(NameOf(code), CalendarChannelWay.ChannelManager, receives)).ToList();
            if (mirrored && byManager.Count == 0)
                byManager.Add(new CalendarChannel("channel manager", CalendarChannelWay.ChannelManager, receives));

            reach[property.Id] = new CalendarChannelReach(
                [
                    .. PublicListing.Includes(property) ? new[] { new CalendarChannel("CasaZen", CalendarChannelWay.Direct, Receives: true) } : [],
                    .. byManager,
                    .. calendars.Where(feed => feed.PropertyId == property.Id).Select(feed => NameOf(feed.Channel)).Distinct(StringComparer.OrdinalIgnoreCase)
                        .Where(name => !byManager.Exists(channel => string.Equals(channel.Name, name, StringComparison.OrdinalIgnoreCase)))
                        .Select(name => new CalendarChannel(name, CalendarChannelWay.CalendarOnly, Receives: false)),
                ],
                roomNotChosen);
        }

        return reach;
    }

    // Asked with the change that would really be made: the preview of the calendar is the one that knows whether the channel manager takes it.
    private async Task<(bool Mirrored, bool RoomNotChosen)> ReachOfAsync(HostScope scope, CalendarChangeRequest? change, CancellationToken ct)
    {
        if (change is null)
            return (false, false);

        var preview = await changes.PreviewAsync(scope, change, ct);
        return (preview.Properties[0].Mirrored, preview.Warnings.Any(warning => warning.Code == CalendarPushErrorCodes.RoomNotChosenWarning));
    }

    // The codes of the channel manager carry the kind of the connection («booking_xml»): a person knows the portal.
    private static string NameOf(string code) =>
        code.StartsWith("booking", StringComparison.OrdinalIgnoreCase) ? Booking
        : code.StartsWith("airbnb", StringComparison.OrdinalIgnoreCase) ? Airbnb
        : code.StartsWith("homeaway", StringComparison.OrdinalIgnoreCase) ? "Vrbo"
        : code;

    private static string NameOf(ICalFeedChannel channel) => channel switch
    {
        ICalFeedChannel.BookingCom => Booking,
        ICalFeedChannel.Airbnb => Airbnb,
        _ => "iCal",
    };
}
