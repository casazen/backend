using System.Globalization;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.GuestPortal;
using Casazen.Core.GuestPortal.Contracts;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Casazen.Infrastructure.Agents.Services.Evaluations;

/// <summary>An invented business for one case: its houses, its stays, its flow, and what is found in it afterwards. Prices come from the service that prices every stay.</summary>
public sealed class AgentScene(IServiceProvider services, TimeProvider clock, Action<DateTime> moveTo, DateOnly today, Guid orgId, string ownerId)
{
    public Guid OrgId => orgId;

    public string OwnerId => ownerId;

    public DateOnly Today => today;

    public DateTime Now => clock.GetUtcNow().UtcDateTime;

    public Guid FlowId { get; private set; }

    public AgentRehearsal Rehearsal { get; } = new(services, clock, moveTo, orgId, ownerId);

    public DateOnly Day(int day) => today.AddDays(day);

    public string Date(int day) => Day(day).ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);

    public DateTime Utc(int day) => DateTime.SpecifyKind(Day(day).ToDateTime(TimeOnly.MinValue), DateTimeKind.Utc);

    public void Wait(TimeSpan time) => moveTo(Now + time);

    public Task<T> ReadAsync<T>(Func<AppDbContext, Task<T>> read) => Rehearsal.InOrgAsync(scope => read(scope.GetRequiredService<AppDbContext>()));

    public Task SaveAsync(params object[] rows) => ChangeAsync(db =>
    {
        db.AddRange(rows);
        return Task.CompletedTask;
    });

    public Task ChangeAsync(Func<AppDbContext, Task> change) => ReadAsync(async db =>
    {
        await change(db);
        return await db.SaveChangesAsync();
    });

    public async Task<Guid> AddHouseAsync(string name, Action<Property>? change = null)
    {
        var house = new Property
        {
            OwnerId = ownerId,
            OrgId = orgId,
            Name = name,
            Address = $"Via di Prova {Guid.NewGuid():N}",
            City = "Trento",
            PostalCode = "38122",
            Bedrooms = 2,
            Bathrooms = 1,
            MaxGuests = 4,
            NightlyRate = 100m,
            IsActive = true,
            CheckInFrom = new TimeOnly(15, 0),
            CheckOutBy = new TimeOnly(10, 0),
        };
        change?.Invoke(house);
        await SaveAsync(house);
        return house.Id;
    }

    public async Task<Guid> AddStayAsync(Guid houseId, int from, int to, Action<Booking>? change = null)
    {
        var guest = new Guest { OrgId = orgId, FirstName = "Altro", LastName = "Ospite", Email = $"altro-{Guid.NewGuid():N}@example.com" };
        var booking = new Booking
        {
            OrgId = orgId,
            PropertyId = houseId,
            GuestId = guest.Id,
            Guest = guest,
            CheckInDate = Utc(from),
            CheckOutDate = Utc(to),
            NumberOfGuests = 2,
            NumberOfAdults = 2,
            Status = BookingStatus.Confirmed,
            Source = BookingSource.Direct,
            ConfirmedAt = Now,
        };
        change?.Invoke(booking);
        return await Rehearsal.InOrgAsync(async scope =>
        {
            var db = scope.GetRequiredService<AppDbContext>();
            var house = await db.Properties.AsNoTracking().SingleAsync(row => row.Id == houseId);
            var price = await scope.GetRequiredService<IBookingService>().PriceHostStayAsync(
                house, booking.CheckInDate, booking.CheckOutDate, booking.NumberOfGuests - booking.NumberOfChildren, booking.NumberOfChildren,
                [.. Enumerable.Repeat(8, booking.NumberOfChildren)]);
            (booking.BasePrice, booking.CleaningFee, booking.TouristTax, booking.TouristTaxAmount) = (price.Lodging.NetTotal, price.CleaningFee, price.TouristTax.AmountOrZero, price.TouristTax.AmountOrZero);
            booking.TotalPrice = price.TotalPrice;
            db.Bookings.Add(booking);
            await db.SaveChangesAsync();
            return booking.Id;
        });
    }

    public Task BlockNightsAsync(Guid houseId, int from, int to)
    {
        var feed = new PropertyICalFeed { OrgId = orgId, PropertyId = houseId, Channel = ICalFeedChannel.Airbnb, ImportUrl = $"https://ical.example/{Guid.NewGuid():N}.ics" };
        return SaveAsync(feed, new CalendarBlock
        {
            OrgId = orgId,
            PropertyId = houseId,
            StartUtc = Utc(from),
            EndUtc = Utc(to),
            Source = CalendarBlockSource.ICalImport,
            FeedId = feed.Id,
            ExternalUid = $"{Guid.NewGuid():N}@airbnb.com",
        });
    }

    public Task WriteGuideAsync(Guid houseId, GuestHouseGuide guide) => Rehearsal.InOrgAsync(async scope =>
        await scope.GetRequiredService<IGuestHouseGuideWriter>().SaveTextAsync(orgId, houseId, _ => guide, CancellationToken.None));

    public async Task PublishAsync(AgentFlowDefinition definition, decimal? limit = null, string? name = null, IReadOnlyList<Guid>? houses = null) => FlowId = await Rehearsal.InOrgAsync(async scope =>
    {
        var flows = scope.GetRequiredService<IAgentFlowService>();
        var flow = await flows.CreateAsync(orgId, ownerId, new AgentFlowDraft(name ?? $"Flusso TEST {Guid.NewGuid():N}", definition, AgentAutonomy.WithinLimits, houses), CancellationToken.None);
        if (limit is null)
            await flows.UpdateAsync(orgId, ownerId, flow.Flow.Id, new AgentFlowChange(ClearMaxAmount: true), CancellationToken.None);
        await flows.ActivateAsync(orgId, ownerId, flow.Flow.Id, CancellationToken.None);
        return flow.Flow.Id;
    });

    public async Task PublishTemplateAsync(string key, decimal? limit = null) =>
        await PublishAsync(await Rehearsal.InOrgAsync(scope => Task.FromResult(scope.GetRequiredService<IAgentFlowTemplates>().DefinitionOf(key, "it", limit)!)), limit);

    public Task StartAsync(string subjectType, Guid subjectId) => Rehearsal.InOrgAsync(scope =>
        scope.GetRequiredService<IAgentRunService>().StartAsync(orgId, ownerId, FlowId, subjectType, subjectId, CancellationToken.None));

    public Task GuestWritesAsync(Guid stayId, string text) => Rehearsal.InOrgAsync(async scope =>
    {
        var stay = await scope.GetRequiredService<AppDbContext>().Bookings.AsNoTracking().Include(booking => booking.Property).SingleAsync(booking => booking.Id == stayId);
        return await scope.GetRequiredService<IGuestMessageService>().SendFromPortalAsync(stay, text, Guid.NewGuid().ToString("N"), null);
    });

    public Task<GuestStayOffer?> OfferAsync(Guid stayId) => Rehearsal.InOrgAsync(scope => scope.GetRequiredService<IGuestStayOffers>().LatestAsync(orgId, stayId, CancellationToken.None));

    public Task<List<Booking>> StaysAsync() =>
        ReadAsync(db => db.Bookings.AsNoTracking().Include(booking => booking.Guest).Where(booking => booking.OrgId == orgId).OrderBy(booking => booking.CreatedAt).ToListAsync());

    /// <summary>What those nights cost today.</summary>
    public Task<decimal> PriceOfAsync(Booking stay, IReadOnlyList<int>? ages = null) => Rehearsal.InOrgAsync(async scope =>
    {
        ArgumentNullException.ThrowIfNull(stay);
        var house = await scope.GetRequiredService<AppDbContext>().Properties.AsNoTracking().SingleAsync(row => row.Id == stay.PropertyId);
        var (adults, children) = BookingGuestCounts.Of(stay);
        return (await scope.GetRequiredService<IBookingService>().PriceHostStayAsync(house, stay.CheckInDate, stay.CheckOutDate, adults, children, ages ?? [])).TotalPrice;
    });

    /// <summary>What an agent wrote to the guests, oldest first.</summary>
    public Task<List<GuestMessage>> AnswersToGuestsAsync() => ReadAsync(db => db.GuestMessages.AsNoTracking()
        .Where(message => message.OrgId == orgId && message.Origin == MessageOrigin.Assistant && message.Sender != GuestMessageSender.Guest).OrderBy(message => message.CreatedAt).ToListAsync());

    public Task<List<AgentRun>> RunsAsync() => ReadAsync(db => db.AgentRuns.AsNoTracking().Where(run => run.OrgId == orgId).OrderBy(run => run.StartedAt).ToListAsync());

    public Task<List<AgentStep>> StepsAsync() =>
        ReadAsync(db => db.AgentSteps.AsNoTracking().Where(step => step.OrgId == orgId).OrderBy(step => step.StartedAt).ThenBy(step => step.Number).ToListAsync());

    /// <summary>Somebody of the team who follows the houses and does not manage the business.</summary>
    public Task<string> AddMemberAsync(OrgRole role = OrgRole.PropertyManager, params string[]? rentals) => Rehearsal.InOrgAsync(async scope =>
    {
        var key = Guid.NewGuid().ToString("N");
        var user = new User { Id = $"evaluation|{key}", Email = $"team-{key}@example.com", FirstName = "Collega", LastName = "TEST", Role = UserRole.None, IsActive = true };
        var db = scope.GetRequiredService<AppDbContext>();
        db.Users.Add(user);
        db.ConsentRecords.AddRange(EvaluationWorkspace.Onboard(user, orgId, Now, scope.GetRequiredService<ILegalDocumentService>()));
        await db.SaveChangesAsync();
        await scope.GetRequiredService<IOrgMembershipService>().AddMemberAsync(user.Id, orgId, role, rentals is { Length: > 0 } ? rentals : ["short-rent"], createdByUserId: null);
        return user.Id;
    });

    /// <summary>A supplier the business already works with, open every day.</summary>
    public async Task<Supplier> AddSupplierAsync(string name, string comune = "H501")
    {
        var key = Guid.NewGuid().ToString("N");
        var email = $"fornitore-{key}@example.com";
        var org = new Org
        {
            Name = name,
            DisplayName = name,
            Slug = $"supplier-{key}"[..30],
            ContactEmail = email,
            OrgType = OrgType.Supplier,
            PlanTier = PlanTier.Starter,
            IsActive = true,
        };
        var user = new User { Id = $"evaluation|{key}", Email = email, FirstName = "Mario", LastName = "Fornitore", Role = UserRole.Supplier, SupplierOrgId = org.Id, IsActive = true };
        var hours = Enum.GetValues<DayOfWeek>().Select(weekday => new SupplierWorkingHours { OrgId = org.Id, Weekday = weekday, StartMinute = 7 * 60, EndMinute = 21 * 60 });
        await SaveAsync(
        [
            org,
            user,
            new SupplierProfile
            {
                OrgId = org.Id, Email = email, LegalName = name, Phone = "+39 06 020202", Status = SupplierStatus.Active, TosAcceptedAt = Now.AddMonths(-3),
                ComuniJson = AgentJson.Serialize(new[] { comune }), CategoriesJson = AgentJson.Serialize(new[] { ServiceCategories.Cleaning }),
            },
            new TrustedSupplier { OrgId = orgId, SupplierOrgId = org.Id, HostOrigin = true, CreatedAt = Now },
            new SupplierSettings { OrgId = org.Id, MinNoticeHours = 0, BufferMinutes = 0, MaxJobsPerDay = 8, HorizonDays = 35, SlotStepMinutes = 15, HoursConfiguredAt = Now.AddDays(-30) },
            .. hours,
        ]);
        return new Supplier(org.Id, user.Id);
    }

    public sealed record Supplier(Guid OrgId, string UserId);
}
