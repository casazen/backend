namespace Casazen.Core.GuestPortal.Contracts;

/// <summary>The translation of a guide is made after the save, by a job: who saves only has to ask for it.</summary>
public interface IGuestGuideTranslationQueue
{
    void Queue(Guid orgId, Guid propertyId);
}

public interface IGuestHouseGuideWriter
{
    /// <summary>The guide of a house of the organization, or <c>null</c> when the house is not there.</summary>
    Task<GuestHouseGuide?> ReadAsync(Guid orgId, Guid propertyId, CancellationToken ct);

    /// <summary>
    /// Writes the plain text of the guide and nothing else: photos, layout and own sections stay. <paramref name="change"/> receives the guide as it is now. <c>false</c> when
    /// somebody saved it in the meantime.
    /// </summary>
    Task<bool> SaveTextAsync(Guid orgId, Guid propertyId, Func<GuestHouseGuide, GuestHouseGuide> change, CancellationToken ct);
}
