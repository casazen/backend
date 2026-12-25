using Casazen.Core.Authorization;

namespace Casazen.Core.Cleaning.Contracts;

public enum HouseNotice
{
    Ready,
    Late,
}

/// <summary>Tells the guest who arrives next about the house, with texts of CasaZen in the language of the guest: nothing written by somebody else is sent.</summary>
public interface IHouseNoticeSender
{
    Task<bool> CanReachAsync(HostScope scope, Guid bookingId, CancellationToken cancellationToken = default);

    /// <summary><paramref name="time"/> is the hour the guest may enter, on the clock of the house.</summary>
    Task SendAsync(HostScope scope, Guid bookingId, HouseNotice notice, TimeOnly time, string key, CancellationToken cancellationToken = default);
}
