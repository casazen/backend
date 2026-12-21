namespace Casazen.Core.Entities.Enums;

/// <summary>
/// The channel a CRM contact is reached on. The confirmation, the legal basis and the suppression belong to one channel, so
/// the same person has one <see cref="GuestContact"/> for each channel and value. Stored as an integer in <c>GuestContacts.Channel</c>,
/// <b>append only</b>: never renumber a member.
/// </summary>
public enum GuestContactChannel
{
    Email = 1,

    Phone = 2,

    WhatsApp = 3,
}

public enum GuestContactConfirmation
{
    Unconfirmed = 1,

    Pending = 2,

    Confirmed = 3,
}

public enum GuestContactLegalBasis
{
    None = 0,

    ServiceOnly = 1,

    /// <summary>
    /// Marketing to a direct customer for similar services, without consent (art. 130 c. 4 Codice privacy): the notice was shown when
    /// the contact was collected and every message carries the unsubscribe.
    /// </summary>
    SoftOptIn = 2,

    /// <summary>The explicit consent of the person for this channel (art. 6.1.a GDPR), recorded with the version of the text.</summary>
    Consent = 3,
}

public enum GuestContactOrigin
{
    OtaForward = 1,

    CheckIn = 2,

    DirectBooking = 3,

    Manual = 4,

    OctorateContactInfo = 5,

    WelcomePage = 6,

    GuestPage = 7,

    Imported = 8,
}
