using Casazen.Core.Suppliers;

namespace Casazen.Core.ServiceRequests;

/// <summary>
/// How a kind of service proves it was delivered. Work on the house shows the place before and after; a delivery shows what
/// was left; a vehicle handed over shows its condition; a service given to guests (check-in, excursion) never asks for
/// photos of people and rests on the list. The kind is sent to the clients, which name the steps after it.
/// </summary>
public sealed record WorkProofProfile(string Kind, IReadOnlyList<string> Items, int BeforePhotos, int AfterPhotos)
{
    public const string OnSite = "OnSite";
    public const string Delivery = "Delivery";
    public const string Handover = "Handover";
    public const string GuestService = "GuestService";
    public const string Event = "Event";

    private static readonly WorkProofProfile Cleaning = new(OnSite,
        ["cleaning.rooms", "cleaning.bathrooms", "cleaning.kitchen", "cleaning.beds", "cleaning.amenities", "cleaning.trash", "cleaning.closing"], 1, 2);

    private static readonly WorkProofProfile Repair = new(OnSite, ["repair.cause", "repair.done", "repair.tested", "repair.tidy"], 1, 2);

    private static readonly WorkProofProfile Garden = new(OnSite, ["garden.cut", "garden.watering", "garden.waste"], 1, 2);

    private static readonly WorkProofProfile Linen = new(Delivery, ["linen.delivered", "linen.counted", "linen.collected"], 0, 1);

    private static readonly WorkProofProfile Rental = new(Handover,
        ["rental.handedOver", "rental.condition", "rental.documents", "rental.returnAgreed"], 0, 2);

    private static readonly WorkProofProfile CheckIn = new(GuestService,
        ["checkin.met", "checkin.documents", "checkin.keys", "checkin.house"], 0, 0);

    private static readonly WorkProofProfile Excursion = new(GuestService,
        ["excursion.meeting", "excursion.participants", "excursion.done", "excursion.returned"], 0, 0);

    private static readonly WorkProofProfile Breakfast = new(Delivery, ["breakfast.delivered", "breakfast.complete", "breakfast.allergies"], 0, 1);

    private static readonly WorkProofProfile Events = new(Event, ["events.setup", "events.held", "events.cleared"], 0, 1);

    public static WorkProofProfile? For(string? category) => category switch
    {
        ServiceCategories.Cleaning => Cleaning,
        ServiceCategories.Maintenance or ServiceCategories.Plumbing or ServiceCategories.Electrical => Repair,
        ServiceCategories.Gardening => Garden,
        ServiceCategories.Laundry or ServiceCategories.Linen => Linen,
        ServiceCategories.Rental => Rental,
        ServiceCategories.CheckIn => CheckIn,
        ServiceCategories.Excursions => Excursion,
        ServiceCategories.Events => Events,
        ServiceCategories.Breakfast => Breakfast,
        _ => null,
    };
}
