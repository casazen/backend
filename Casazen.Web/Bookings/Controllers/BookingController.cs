using System.Globalization;
using System.Security.Claims;
using Casazen.Core.Authorization;
using Casazen.Core.Bookings;
using Casazen.Core.Bookings.Contracts;
using Casazen.Core.Bookings.Services;
using Casazen.Core.Features;
using Casazen.Infrastructure.Bookings.Services;
using Casazen.Infrastructure.Data;
using Casazen.Core.Entities;
using Casazen.Core.Services;
using Casazen.Core.TouristTax;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Services;
using Casazen.Web.Agents.Support;
using Casazen.Web.Authorization;
using Casazen.Web.Bookings.Mapping;
using Casazen.Web.Configuration;
using Casazen.Web.DTOs;
using Casazen.Web.DTOs.Alloggiati;
using Casazen.Web.Infrastructure;
using Casazen.Web.Resources;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;

namespace Casazen.Web.Controllers;

[ApiController]
[Route("api/[controller]")]
[Authorize(Policy = CasazenPolicies.BookingRead)]
public class BookingsController(
    IBookingService bookingService,
    IAlloggiatiWebService alloggiatiWebService,
    IPropertyService propertyService,
    IPropertyAuthorizationService authorizationService,
    PropertyICalSyncService propertyICalSyncService,
    IOtaStayService otaStays,
    ILogger<BookingsController> logger,
    IOptions<BookingsOptions> bookingsOptions,
    IBookingOctorateSyncReader octorateSync,
    OtaChannelActionPolicy channelPolicy,
    AppDbContext? db = null) : ControllerBase
{
    public const string InvalidStatusCode = "booking_list_invalid_status";

    public const string InvalidRangeCode = "booking_list_invalid_range";

    private const int MaxPageSize = 100;

    private readonly BookingsOptions _bookingsOptions = bookingsOptions.Value;

    public const string InvalidViewCode = "booking_list_invalid_view";

    public const string InvalidChannelCode = "booking_list_invalid_channel";

    public const string InvalidOriginCode = "booking_list_invalid_origin";

    public const string InvalidCheckInStatusCode = "booking_list_invalid_check_in_status";

    public const string InvalidSortCode = "booking_list_invalid_sort";

    public const string InvalidColumnsCode = "booking_list_invalid_columns";

    /// <summary>
    /// The bookings the caller sees, latest check-in first, a page at a time (PC-14: <c>{ items, totalCount, page, pageSize }</c>,
    /// <c>Bookings:DefaultPageSize</c> when <c>pageSize</c> is missing): <c>propertyId</c> and <c>guestId</c> narrow it.
    /// TN-3: filtered in SQL by the caller's scope (org, and the owned properties for a non org-wide role) in one query whatever
    /// the number of bookings (A2-17). With <c>propertyId</c>: 404 when the property is not in the caller's org, 403 without
    /// <c>booking.read</c> on it. <c>GET /api/bookings/search</c> adds days, status, text, the chips and the order. Since SR-03b it
    /// is that search without a filter but these two (<see cref="IBookingSearchService"/>: one rule for the order and the scope), so
    /// the answer is the same, rows included.
    /// </summary>
    [HttpGet]
    [ProducesResponseType(typeof(PagedResultDto<BookingListItemDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<PagedResultDto<BookingListItemDto>>> GetAll(
        [FromServices] IBookingSearchService searchService,
        [FromServices] IOrgContextResolver orgContextResolver,
        [FromServices] IAuthorizationService hostAuthorization,
        [FromServices] IHostScopeResolver hostScopeResolver,
        [FromQuery] Guid? propertyId = null,
        [FromQuery] Guid? guestId = null,
        [FromQuery] int page = 1,
        [FromQuery] int? pageSize = null,
        [FromQuery] Guid? labelId = null)
    {
        if (GetUserId() == null)
            return Unauthorized();

        page = Math.Max(page, 1);
        var effectivePageSize = Math.Clamp(pageSize ?? _bookingsOptions.DefaultPageSize, 1, MaxPageSize);

        var cancellationToken = HttpContext.RequestAborted;
        var orgId = await orgContextResolver.GetOrProvisionOrgIdAsync(cancellationToken);
        if (orgId is null
            || await hostScopeResolver.ResolveHostScopeAsync(User, orgId.Value, cancellationToken) is not { } scope)
            return Ok(new PagedResultDto<BookingListItemDto> { Items = [], TotalCount = 0, Page = page, PageSize = effectivePageSize });

        if (await DenyPropertyFilterAsync(propertyId, hostAuthorization) is { } denied)
            return denied;

        var result = await searchService.SearchAsync(
            scope,
            new BookingSearchCriteria(
                PropertyId: propertyId,
                GuestId: guestId,
                Page: page,
                PageSize: effectivePageSize,
                IncludePaidAmount: await CanReadPaymentsAsync(hostAuthorization),
                LabelId: LabelFilter(labelId)),
            cancellationToken);

        return Ok(await WithLabelsAsync(ToPage(result, channelPolicy), scope.OrgId, cancellationToken));
    }

    /// <summary>
    /// The paged list of <c>GET /api/bookings</c> (PC-14: the same bookings, the same order, the same
    /// <c>{ items, totalCount, page, pageSize }</c> answer) narrowed by days, status and text, for the screens that look for a
    /// booking (SR-03). <c>from</c> and <c>to</c> (<c>yyyy-MM-dd</c>, stay dates, both included): the stays that have a day in
    /// the range, arrival day to departure day. <c>status</c>: one or more names (<c>Pending</c>, <c>Confirmed</c>,
    /// <c>CheckedIn</c>, <c>CheckedOut</c>, <c>Cancelled</c>), repeated or separated by commas. <c>q</c>: the name or email of the
    /// guest, the name of the property or the booking code, any case. <c>propertyId</c> and <c>guestId</c> as in the plain list.
    /// <c>page</c> (from 1) and <c>pageSize</c> (the <c>Bookings:DefaultPageSize</c> of the plain list when missing, at most
    /// 100). Latest check-in first unless <c>sort</c> says otherwise, the id as the last criterion: a total order, so a page never
    /// repeats or skips a booking.
    /// <para>
    /// SR-03b, all optional: <c>arrivalFrom</c> and <c>arrivalTo</c> (<c>yyyy-MM-dd</c>, both included) keep the stays that
    /// <i>arrive</i> in the range (the check-in date: not the stays that have a day in it, which <c>from</c>/<c>to</c> do);
    /// <c>view</c> is a chip, <c>all</c> (default), <c>toConfirm</c>, <c>upcoming</c>, <c>inProgress</c>, <c>completed</c> or
    /// <c>cancelled</c> (<see cref="BookingListRules.InView"/>); <c>channel</c> one or more of <c>Direct</c>, <c>Manual</c>,
    /// <c>Airbnb</c>, <c>BookingCom</c>, <c>Expedia</c>, <c>Vrbo</c>, <c>TripAdvisor</c>, <c>Agoda</c>, <c>Other</c> (every other source: <c>Other</c> no longer returns the four portals, ask for them by name); <c>checkInStatus</c> one or more of <c>NotSent</c>, <c>Sent</c>,
    /// <c>InProgress</c>, <c>Completed</c>, <c>Expired</c> (the state of the online check-in link, as in
    /// <c>GET /api/dashboard/today</c>); <c>sort</c> is <c>checkIn</c>, <c>createdAt</c>, <c>total</c>, <c>status</c> or
    /// <c>guest</c>, then <c>:asc</c> (default) or <c>:desc</c>. Each row also says <c>channel</c>, <c>paymentState</c>,
    /// <c>paidAmount</c> (only for a caller with <c>payment.read</c>), <c>alloggiatiStatus</c> and <c>respondBy</c>.
    /// </para>
    /// <para>
    /// E27/F01/US01/T01 (NF-123): <c>origin</c> one or more of <c>Portal</c>, <c>AgencySite</c>, <c>CasaZenSite</c>, <c>Manual</c>, repeated or separated by
    /// commas, keeps the bookings that came from there (<see cref="BookingOrigins.Matching"/>); every row says its <c>origin</c> and, for a portal, its
    /// <c>originChannel</c>. 400 <c>booking_list_invalid_origin</c> for any other word.
    /// </para>
    /// TN-3: filtered in SQL by the caller's scope; with <c>propertyId</c>: 404 when the property is not in the caller's org,
    /// 403 without <c>booking.read</c> on it. 400 <c>booking_list_invalid_status</c>, <c>booking_list_invalid_range</c> (also for
    /// <c>arrivalFrom</c> after <c>arrivalTo</c>), <c>booking_list_invalid_view</c>, <c>booking_list_invalid_channel</c>,
    /// <c>booking_list_invalid_check_in_status</c>, <c>booking_list_invalid_sort</c> and <c>booking_list_invalid_origin</c>.
    /// </summary>
    [HttpGet("search")]
    [ProducesResponseType(typeof(PagedResultDto<BookingListItemDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<PagedResultDto<BookingListItemDto>>> Search(
        [FromServices] IBookingSearchService searchService,
        [FromServices] IOrgContextResolver orgContextResolver,
        [FromServices] IAuthorizationService hostAuthorization,
        [FromServices] IHostScopeResolver hostScopeResolver,
        [FromQuery(Name = "from")] DateOnly? fromDay = null,
        [FromQuery(Name = "to")] DateOnly? toDay = null,
        [FromQuery(Name = "status")] string[]? status = null,
        [FromQuery] string? q = null,
        [FromQuery] Guid? propertyId = null,
        [FromQuery] Guid? guestId = null,
        [FromQuery] int page = 1,
        [FromQuery] int? pageSize = null,
        [FromQuery] DateOnly? arrivalFrom = null,
        [FromQuery] DateOnly? arrivalTo = null,
        [FromQuery] string? view = null,
        [FromQuery(Name = "channel")] string[]? channel = null,
        [FromQuery(Name = "checkInStatus")] string[]? checkInStatus = null,
        [FromQuery] string? sort = null,
        [FromQuery(Name = "origin")] string[]? origin = null,
        [FromServices] IFeatureFlags? featureFlags = null,
        [FromQuery] Guid? labelId = null)
    {
        if (GetUserId() == null)
            return Unauthorized();

        var requestedPageSize = pageSize ?? _bookingsOptions.DefaultPageSize;

        if (TryReadFilters(
                fromDay, toDay, status, q, propertyId, guestId, arrivalFrom, arrivalTo, view, channel, checkInStatus, sort, origin, out var filters)
            is { } invalid)
            return invalid;

        var cancellationToken = HttpContext.RequestAborted;
        var orgId = await orgContextResolver.GetOrProvisionOrgIdAsync(cancellationToken);
        if (orgId is null
            || await hostScopeResolver.ResolveHostScopeAsync(User, orgId.Value, cancellationToken) is not { } scope)
        {
            return Ok(new PagedResultDto<BookingListItemDto>
            {
                Items = [],
                TotalCount = 0,
                Page = Math.Clamp(page, 1, BookingSearchCriteria.MaxPage),
                PageSize = Math.Clamp(requestedPageSize, 1, BookingSearchCriteria.MaxPageSize),
            });
        }

        if (await DenyPropertyFilterAsync(propertyId, hostAuthorization) is { } denied)
            return denied;

        var result = await searchService.SearchAsync(
            scope,
            filters with { Page = page, PageSize = requestedPageSize, IncludePaidAmount = await CanReadPaymentsAsync(hostAuthorization), LabelId = LabelFilter(labelId) },
            cancellationToken);

        var found = ToPage(result, channelPolicy, featureFlags?.IsEnabled(FeatureFlags.BookingWorkspace) == true);
        return Ok(await WithLabelsAsync(found, scope.OrgId, cancellationToken));
    }

    /// <summary>
    /// The list of <c>GET /api/bookings/search</c> as a CSV file: the same filters, permissions and order, with every row. 422 <c>csv_too_many_rows</c> when it does not fit in a file.
    /// <c>columns</c> (the names of the columns of the page, separated by commas) keeps only those, in that order; 400 <c>booking_list_invalid_columns</c> for any other word.
    /// </summary>
    [HttpGet("export")]
    [RecordsExport("bookings")]
    [ProducesResponseType(typeof(FileContentResult), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Export(
        [FromServices] IBookingSearchService searchService,
        [FromServices] IOrgContextResolver orgContextResolver,
        [FromServices] IAuthorizationService hostAuthorization,
        [FromServices] IHostScopeResolver hostScopeResolver,
        [FromServices] IStringLocalizer<SharedResources> localizer,
        [FromServices] TimeProvider clock,
        [FromQuery(Name = "from")] DateOnly? fromDay = null,
        [FromQuery(Name = "to")] DateOnly? toDay = null,
        [FromQuery(Name = "status")] string[]? status = null,
        [FromQuery] string? q = null,
        [FromQuery] Guid? propertyId = null,
        [FromQuery] Guid? guestId = null,
        [FromQuery] DateOnly? arrivalFrom = null,
        [FromQuery] DateOnly? arrivalTo = null,
        [FromQuery] string? view = null,
        [FromQuery(Name = "channel")] string[]? channel = null,
        [FromQuery(Name = "checkInStatus")] string[]? checkInStatus = null,
        [FromQuery] string? sort = null,
        [FromQuery(Name = "origin")] string[]? origin = null,
        [FromQuery] Guid? labelId = null,
        [FromQuery] string? columns = null)
    {
        if (GetUserId() == null)
            return Unauthorized();

        if (TryReadFilters(
                fromDay, toDay, status, q, propertyId, guestId, arrivalFrom, arrivalTo, view, channel, checkInStatus, sort, origin, out var filters)
            is { } invalid)
            return invalid;

        if (!BookingListRules.TryParseNames<BookingListColumn>([columns ?? string.Empty], out var chosen))
            return this.ApiProblem(StatusCodes.Status400BadRequest, InvalidColumnsCode, "BookingListInvalidColumns");

        var cancellationToken = HttpContext.RequestAborted;
        var orgId = await orgContextResolver.GetOrProvisionOrgIdAsync(cancellationToken);
        if (orgId is null
            || await hostScopeResolver.ResolveHostScopeAsync(User, orgId.Value, cancellationToken) is not { } scope)
            return this.ApiProblem(StatusCodes.Status403Forbidden, ProblemCodes.Forbidden, "Forbidden");

        if (await DenyPropertyFilterAsync(propertyId, hostAuthorization) is { } denied)
            return denied;

        var content = await BookingListExport.CsvAsync(
            searchService, scope, filters with { IncludePaidAmount = await CanReadPaymentsAsync(hostAuthorization), LabelId = LabelFilter(labelId) }, chosen, localizer, cancellationToken);
        return this.ReportFile(
            ReportFormat.Csv, content, string.Create(CultureInfo.InvariantCulture, $"{localizer["BookingExportFileName"].Value}-{clock.TodayInRomeAsDateOnly():yyyy-MM-dd}.csv"));
    }

    [HttpGet("counts")]
    [ProducesResponseType(typeof(BookingCountsDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<BookingCountsDto>> Counts(
        [FromServices] IBookingSearchService searchService,
        [FromServices] IOrgContextResolver orgContextResolver,
        [FromServices] IAuthorizationService hostAuthorization,
        [FromServices] IHostScopeResolver hostScopeResolver,
        [FromQuery(Name = "from")] DateOnly? fromDay = null,
        [FromQuery(Name = "to")] DateOnly? toDay = null,
        [FromQuery(Name = "status")] string[]? status = null,
        [FromQuery] string? q = null,
        [FromQuery] Guid? propertyId = null,
        [FromQuery] Guid? guestId = null,
        [FromQuery] DateOnly? arrivalFrom = null,
        [FromQuery] DateOnly? arrivalTo = null,
        [FromQuery(Name = "channel")] string[]? channel = null,
        [FromQuery(Name = "checkInStatus")] string[]? checkInStatus = null,
        [FromQuery(Name = "origin")] string[]? origin = null,
        [FromQuery] Guid? labelId = null)
    {
        if (GetUserId() == null)
            return Unauthorized();

        if (TryReadFilters(
                fromDay, toDay, status, q, propertyId, guestId, arrivalFrom, arrivalTo, null, channel, checkInStatus, null, origin, out var filters)
            is { } invalid)
            return invalid;

        var cancellationToken = HttpContext.RequestAborted;
        var orgId = await orgContextResolver.GetOrProvisionOrgIdAsync(cancellationToken);
        if (orgId is null
            || await hostScopeResolver.ResolveHostScopeAsync(User, orgId.Value, cancellationToken) is not { } scope)
            return Ok(new BookingCountsDto());

        if (await DenyPropertyFilterAsync(propertyId, hostAuthorization) is { } denied)
            return denied;

        return Ok(BookingCountsDto.From(await searchService.CountAsync(scope, filters with { LabelId = LabelFilter(labelId) }, cancellationToken)));
    }

    private ObjectResult? TryReadFilters(
        DateOnly? fromDay,
        DateOnly? toDay,
        string[]? status,
        string? q,
        Guid? propertyId,
        Guid? guestId,
        DateOnly? arrivalFrom,
        DateOnly? arrivalTo,
        string? view,
        string[]? channel,
        string[]? checkInStatus,
        string? sort,
        string[]? origin,
        out BookingSearchCriteria filters)
    {
        filters = new BookingSearchCriteria();

        if (!TryParseStatuses(status, out var statuses))
            return this.ApiProblem(StatusCodes.Status400BadRequest, InvalidStatusCode, "BookingListInvalidStatus");

        if (fromDay is { } first && toDay is { } last && first > last)
            return this.ApiProblem(StatusCodes.Status400BadRequest, InvalidRangeCode, "BookingListInvalidRange");

        if (arrivalFrom is { } firstArrival && arrivalTo is { } lastArrival && firstArrival > lastArrival)
            return this.ApiProblem(StatusCodes.Status400BadRequest, InvalidRangeCode, "BookingListInvalidArrivalRange");

        if (!BookingListRules.TryParseView(view, out var chip))
            return this.ApiProblem(StatusCodes.Status400BadRequest, InvalidViewCode, "BookingListInvalidView");

        if (!BookingListRules.TryParseNames<BookingChannel>(channel, out var channels))
            return this.ApiProblem(StatusCodes.Status400BadRequest, InvalidChannelCode, "BookingListInvalidChannel");

        if (!BookingListRules.TryParseNames<BookingOrigin>(origin, out var origins))
            return this.ApiProblem(StatusCodes.Status400BadRequest, InvalidOriginCode, "BookingListInvalidOrigin");

        if (!BookingListRules.TryParseNames<HostTodayCheckInState>(checkInStatus, out var checkInStates))
            return this.ApiProblem(StatusCodes.Status400BadRequest, InvalidCheckInStatusCode, "BookingListInvalidCheckInStatus");

        if (!BookingListRules.TryParseSort(sort, out var order))
            return this.ApiProblem(StatusCodes.Status400BadRequest, InvalidSortCode, "BookingListInvalidSort");

        filters = new BookingSearchCriteria(
            fromDay,
            toDay,
            statuses,
            q,
            propertyId,
            guestId,
            ArrivalFrom: arrivalFrom,
            ArrivalTo: arrivalTo,
            View: chip,
            Channels: channels,
            CheckInStates: checkInStates,
            Sort: order,
            Origins: origins);
        return null;
    }

    private static PagedResultDto<BookingListItemDto> ToPage(BookingSearchPage result, OtaChannelActionPolicy channelPolicy, bool withToCollect = false)
    {
        var nowUtc = DateTime.UtcNow;
        return new PagedResultDto<BookingListItemDto>
        {
            Items = result.Items.Select(b =>
            {
                var details = result.Details.GetValueOrDefault(b.Id);
                var item = BookingMapper.ToListItem(b, details, nowUtc, channelPolicy);
                item.ToCollect = withToCollect ? details?.ToCollect : null;
                return item;
            }).ToList(),
            TotalCount = result.TotalCount,
            Page = result.Page,
            PageSize = result.PageSize,
        };
    }

    private bool LabelsEnabled() =>
        HttpContext.RequestServices?.GetService<IFeatureFlags>()?.IsEnabled(FeatureFlags.BookingLabels) == true;

    private Guid? LabelFilter(Guid? labelId) => LabelsEnabled() ? labelId : null;

    private async Task<PagedResultDto<BookingListItemDto>> WithLabelsAsync(PagedResultDto<BookingListItemDto> page, Guid orgId, CancellationToken ct)
    {
        if (!LabelsEnabled())
            return page;

        var labels = await HttpContext.RequestServices.GetRequiredService<IBookingLabelService>()
            .GetForBookingsAsync(orgId, [.. page.Items.Select(item => item.Id)], ct);
        foreach (var item in page.Items)
            item.Labels = labels.GetValueOrDefault(item.Id) ?? [];
        return page;
    }

    private async Task<bool> CanReadPaymentsAsync(IAuthorizationService hostAuthorization) =>
        (await hostAuthorization.AuthorizeAsync(User, CasazenPolicies.PaymentRead)).Succeeded;

    // The mirror of the booking on Octorate as the booking answer says it (E08/F03/US03/T02): null when it is not mirrored. Asking again is a write on the
    // booking (POST .../octorate-sync/retry needs booking.write on its property, 404 otherwise), so a caller who may only read never gets canRetry.
    private async Task<BookingOctorateSyncDto?> OctorateSyncOfAsync(
        Booking booking, BookingSyncStatus? status, IAuthorizationService hostAuthorization)
    {
        if (status is null)
            return null;

        var canRetry = status.CanRetry
                       && booking.Property is { } property
                       && await hostAuthorization.IsAuthorizedAsync(User, HostResource.ForProperty(property), BookingOperations.Write);
        return BookingOctorateSyncDto.From(status, canRetry, booking);
    }

    private async Task<ActionResult?> DenyPropertyFilterAsync(Guid? propertyId, IAuthorizationService hostAuthorization)
    {
        if (propertyId is not { } id)
            return null;

        var property = await propertyService.GetPropertyRecordAsync(id);
        if (property == null)
            return this.ApiProblem(StatusCodes.Status404NotFound, ProblemCodes.NotFound, "PropertyNotFound");

        if (!await hostAuthorization.IsAuthorizedAsync(User, HostResource.ForProperty(property), BookingOperations.Read))
        {
            logger.LogWarning(
                "User {UserId} denied booking.read on the bookings of property {PropertyId}",
                User.GetUserId(), id);
            return Forbid();
        }

        return null;
    }

    public static bool TryParseStatuses(IEnumerable<string>? values, out IReadOnlyList<BookingStatus> statuses)
    {
        var parsed = new List<BookingStatus>();
        statuses = parsed;
        foreach (var token in (values ?? []).SelectMany(v => (v ?? string.Empty).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)))
        {
            if (!Enum.TryParse<BookingStatus>(token, ignoreCase: true, out var parsedStatus)
                || !Enum.IsDefined(parsedStatus)
                || token.All(char.IsAsciiDigit))
                return false;

            if (!parsed.Contains(parsedStatus))
                parsed.Add(parsedStatus);
        }

        return true;
    }

    /// <summary>
    /// One booking, with the state of what is tied to it (SR-05a): <c>paymentState</c> (<c>None</c>, <c>Partial</c>, <c>Paid</c>,
    /// <c>Refunded</c>), <c>paidAmount</c> (euros; <c>null</c> for a caller without <c>payment.read</c>, who still gets the state),
    /// <c>guestDataComplete</c> (<c>null</c> for a booking with no Alloggiati communication), and, as on every booking, the times it kept
    /// (<c>confirmedAt</c>, <c>arrivedAt</c>, <c>checkedOutAt</c>, <c>cancelledAt</c>), <c>canEdit</c> and <c>changeOptions</c>. Its history is
    /// <c>GET /api/bookings/{id}/timeline</c>.
    /// <para>
    /// E08/F03/US03/T02: a booking that came from a channel through the channel manager has <c>otaSource</c>, <c>otaAmounts</c> (commission, net,
    /// paid, balance, as stored: a figure Octorate did not give is <c>null</c>, never zero) and <c>collection</c> (who collects, whether the commission
    /// is already taken out of the payments). <c>otaAmounts</c> is also there for a reservation of the booking engine of the agency that the import made
    /// (it counts as direct, so it has no <c>otaSource</c>, but its money is Octorate's). <c>amountSources</c> says where each figure comes from
    /// (<c>Stripe</c>, <c>ChannelManager</c>, <c>Manual</c>). Like <c>paidAmount</c>, <c>otaAmounts</c>, <c>collection</c> and <c>amountSources</c> are
    /// left out for a caller without <c>payment.read</c>, who still gets <c>paymentState</c>. <c>octorateSync</c> is the mirror of the booking on
    /// Octorate (<c>null</c> when it is not mirrored) and carries no money.
    /// </para>
    /// <para>
    /// E27/F01/US01/T01 (NF-123): every booking answer has its <c>origin</c> (<c>Portal</c>, <c>AgencySite</c>, <c>CasaZenSite</c> or <c>Manual</c>) and, for a
    /// portal, its <c>originChannel</c>. The attribution it is worked out from (source, medium, campaign, referrer host) is not part of the answer.
    /// </para>
    /// </summary>
    [HttpGet("{id}")]
    [ProducesResponseType(typeof(BookingDetailDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<BookingDetailDto>> GetById(
        Guid id, [FromServices] IAuthorizationService hostAuthorization, [FromServices] IFeatureFlags? features = null)
    {
        var booking = await bookingService.GetBookingAsync(id);
        if (booking == null)
            return NotFound();

        var userId = GetUserId();
        if (userId == null)
            return Unauthorized();

        if (!await authorizationService.CanAccessPropertyAsync(userId, booking.PropertyId, GetUserRoles()))
            return NotFound();

        var response = BookingMapper.Fill(new BookingDetailDto { GuestId = booking.GuestId }, booking, DateTime.UtcNow, channelPolicy);

        if (db is not null)
        {
            var times = await AgreedStayTimes.ForBookingAsync(db, booking.OrgId, booking.Id,
                booking.Property.CheckInFrom, booking.Property.CheckOutBy, HttpContext.RequestAborted);
            if (times.EarlyCheckIn)
                response.AgreedCheckInTime = times.Arrival.ToString("HH':'mm", System.Globalization.CultureInfo.InvariantCulture);
            if (times.LateCheckOut)
                response.AgreedCheckOutTime = times.Departure.ToString("HH':'mm", System.Globalization.CultureInfo.InvariantCulture);
        }

        // The notes of the channel are the guest's words as the channel sent them: read-only, apart from the notes the team writes.
        if (OtaChannelActionPolicy.IsChannelBooking(booking) && !string.IsNullOrWhiteSpace(booking.SpecialRequests))
            response.ChannelNotes = booking.SpecialRequests;
        if (db is not null && booking.Property?.PropertyGroupId is { } groupId)
        {
            response.PropertyGroup = await db.PropertyGroups.AsNoTracking()
                .Where(g => g.Id == groupId && g.OrgId == booking.OrgId)
                .Select(g => new BookingPropertyGroupDto(g.Id, g.Name, g.Color))
                .FirstOrDefaultAsync(HttpContext.RequestAborted);
        }

        // The mirror of the booking on Octorate, read once (the booking and the org together). Its row is the state the screen shows, and its very
        // existence tells whose money the booking has: only the push of CasaZen makes the row, never the import.
        var mirror = await octorateSync.GetAsync(booking.OrgId, booking.Id, HttpContext.RequestAborted);
        var pushedByCasaZen = mirror is not null;

        var payments = booking.Payments.Select(p => new BookingPaymentFact(p.Status, p.Amount, p.RefundedAmount)).ToList();
        response.PaymentState = BookingListRules.PaymentStateOf(booking.TotalPrice, payments).ToString();
        var canReadPayments = await CanReadPaymentsAsync(hostAuthorization);
        response.PaidAmount = canReadPayments ? BookingListRules.PaidAmount(payments) : null;
        if (canReadPayments)
        {
            // The amounts of the channel (E02/F02/US01/T01, ADR-033-R8): money too, so the same reach as the paid amount; read-only, exactly as
            // stored (a figure Octorate did not give stays null, never zero). A booking of a channel has them, and so does a reservation of the
            // booking engine of the agency that the import made (Direct, a reservation on Octorate, no row of the mirror): their money is Octorate's.
            // One CasaZen made and sent to Octorate has a reservation there too (and a row), and its money is CasaZen's.
            response.OtaAmounts = BookingAmountSourceRules.HoldsChannelManagerMoney(booking, pushedByCasaZen)
                ? new OtaAmountsDto
                {
                    Commission = booking.OtaCommission,
                    Net = booking.OtaNetAmount,
                    Paid = booking.OtaPaidAmount,
                    Balance = booking.OtaBalanceAmount,
                    Currency = response.Currency,
                }
                : null;

            response.Collection = BookingCollectionDto.From(booking);
            response.AmountSources = BookingAmountSourcesDto.From(BookingAmountSourceRules.Of(booking, booking.Payments, pushedByCasaZen));
        }

        response.OctorateSync = await OctorateSyncOfAsync(booking, mirror, hostAuthorization);
        response.GuestDataComplete = booking.Status is BookingStatus.Confirmed or BookingStatus.CheckedIn or BookingStatus.CheckedOut
            ? await alloggiatiWebService.IsStayDataCompleteAsync(id)
            : null;
        if (booking.ICalFeedId is not null)
        {
            var block = await otaStays.GetLinkedBlockAsync(id, HttpContext.RequestAborted);
            response.ChannelBlock = block is null ? null : OtaChannelBlockDto.From(block);
        }

        if (db is not null && features?.IsEnabled(FeatureFlags.BookingWorkspace) == true)
            await AddStayTermsAsync(db, response, booking, HttpContext.RequestAborted);

        return Ok(response);
    }

    private static async Task AddStayTermsAsync(AppDbContext db, BookingDetailDto response, Booking booking, CancellationToken ct)
    {
        var catalog = booking.Property?.CancellationPolicyId is { } policyId
            ? await db.CancellationPolicies.AsNoTracking().FirstOrDefaultAsync(p => p.Id == policyId, ct)
            : null;
        if (catalog is not null)
        {
            var nights = (booking.CheckOutDate.Date - booking.CheckInDate.Date).Days;
            var effective = CancellationRefundPolicy.EffectivePolicy(catalog, HostCancellationOverrides.Of(booking.Property!), nights);
            var today = DateOnly.FromDateTime(RomeCalendar.TodayAt(DateTimeOffset.UtcNow));
            var terms = BookingCancellationTerms.Of(catalog, effective, booking.CheckInDate, today, OtaChannelActionPolicy.IsChannelBooking(booking));
            response.CancellationPolicy = terms is null ? null : BookingCancellationPolicyDto.From(terms);
        }

        var checkInLanguage = await db.GuestCheckInSessions.AsNoTracking()
            .Where(s => s.OrgId == booking.OrgId && s.BookingId == booking.Id && s.Language != null)
            .OrderByDescending(s => s.UpdatedAt)
            .Select(s => s.Language)
            .FirstOrDefaultAsync(ct);
        response.GuestLanguage = BookingGuestLanguage.Of(checkInLanguage, booking.Guest?.Country) is { } language
            ? new BookingGuestLanguageDto(language.Language, language.Source)
            : null;
    }

    /// <summary>
    /// Booking entered by the host (phone, walk-in, another channel): created <c>Confirmed</c> with source
    /// <c>Manual</c>, so it occupies its dates on the booking site and in the iCal export at once and is never
    /// cancelled by the expiry of abandoned checkout holds (PC-01, A2-01). Overlapping dates answer 409
    /// <c>booking_dates_unavailable</c>; a property in long-term mode (PM-01) takes no stay: 422
    /// <c>property_not_bookable_in_long_mode</c>.
    /// </summary>
    [HttpPost]
    [Authorize(Policy = CasazenPolicies.BookingWrite)]
    [ProducesResponseType(typeof(BookingResponseDto), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<BookingResponseDto>> Create(
        [FromBody] CreateBookingRequest request,
        [FromServices] IAuthorizationService hostAuthorization)
    {
        if (!ModelState.IsValid)
            return ValidationProblem(ModelState);

        // TN-3: the tenant filter hides a property of another org (404); a visible one still needs booking.write on
        // it (owner or org-wide role), otherwise 403.
        var property = await propertyService.GetPropertyAsync(request.PropertyId);
        if (property == null)
            return this.ApiProblem(StatusCodes.Status404NotFound, ProblemCodes.NotFound, "PropertyNotFound");

        if (!await hostAuthorization.IsAuthorizedAsync(User, HostResource.ForProperty(property), BookingOperations.Write))
        {
            logger.LogWarning(
                "User {UserId} denied booking.write on property {PropertyId}",
                User.GetUserId(), request.PropertyId);
            return Forbid();
        }

        PropertyRentalModeRules.EnsureShortRent(property);

        if (!StayCurrency.IsSupported(property.Currency))
        {
            return this.ApiProblem(
                StatusCodes.Status501NotImplemented,
                DirectBookingErrorCodes.CurrencyNotSupported,
                "DirectBookingCurrencyNotSupported");
        }

        if (request.NumberOfGuests > property.MaxGuests)
        {
            return this.ApiProblem(
                StatusCodes.Status422UnprocessableEntity,
                BookingErrorCodes.TooManyGuests,
                "BookingTooManyGuests",
                property.MaxGuests);
        }

        // Same pricing as the change of a manual booking and the host quote (PC-07): nightly rate x nights + cleaning
        // fee, tourist tax of BK-03 with the minors and their ages when the rates of the comune depend on them. Unknown
        // rate: no tax, never an invented one.
        var adults = request.NumberOfGuests - request.NumberOfChildren;
        var price = await bookingService.PriceHostStayAsync(
            property,
            request.CheckInDate,
            request.CheckOutDate,
            adults,
            request.NumberOfChildren,
            request.ChildrenAges,
            cancellationToken: HttpContext.RequestAborted);
        if (price.TouristTax.Status == TouristTaxQuoteStatus.ChildAgesRequired)
        {
            return this.ApiProblem(
                StatusCodes.Status422UnprocessableEntity,
                DirectBookingErrorCodes.ChildAgesRequired,
                "TouristTaxChildAgesRequired");
        }

        if (price.Supplements.ChildAgesRequired)
        {
            return this.ApiProblem(
                StatusCodes.Status422UnprocessableEntity,
                DirectBookingErrorCodes.StayChildAgesRequired,
                "StayChildAgesRequired");
        }

        logger.LogInformation("Creating manual booking for property {PropertyId}", request.PropertyId);

        var booking = new Booking
        {
            PropertyId = request.PropertyId,
            OrgId = property.OrgId,
            CheckInDate = price.CheckInDate,
            CheckOutDate = price.CheckOutDate,
            NumberOfGuests = request.NumberOfGuests,
            NumberOfAdults = adults,
            NumberOfChildren = request.NumberOfChildren,
            SpecialRequests = request.SpecialRequests ?? string.Empty,
            BasePrice = price.BasePrice,
            CleaningFee = price.CleaningFee,
            TouristTax = price.TouristTax.AmountOrZero,
            TouristTaxAmount = price.TouristTax.AmountOrZero,
            TotalPrice = price.TotalPrice,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        };

        var created = await bookingService.CreateManualBookingAsync(booking, NewGuestSnapshot(property.OrgId, request.Guest));
        var loaded = await bookingService.GetBookingAsync(created.Id);
        var response = loaded is null ? BookingMapper.ToResponse(created) : BookingMapper.ToResponse(loaded);
        logger.LogInformation(
            "Manual booking created: {BookingId}, tourist tax: {Tax} {Currency}",
            created.Id,
            created.TouristTax,
            StayCurrency.ForProperty(property));
        return CreatedAtAction(nameof(GetById), new { id = created.Id }, response);
    }

    /// <summary>
    /// Host calendar of a property, read by the web console and the app (MO-06): its bookings and calendar blocks from
    /// <paramref name="startDate"/> to <paramref name="endDate"/>. The two ends are stay dates (<c>2026-09-01</c>,
    /// <c>2026-09-30</c>), both included, never converted to a time zone; an entry is returned when a day of it, from
    /// arrival to departure, falls in the range (<see cref="HostCalendarRange"/>). The dates of the entries are stay
    /// dates too. <paramref name="timezone"/> (default: the property's) only fills <c>timezone</c> and
    /// <c>utcOffsetMinutes</c>. Blocks are <c>ical-block</c> items with the channel of their feed: they have no guest and
    /// no booking detail.
    /// </summary>
    [HttpGet("calendar")]
    [ProducesResponseType(typeof(CalendarResponseDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<CalendarResponseDto>> GetCalendar(
        [FromQuery] Guid propertyId,
        [FromQuery] DateTime startDate,
        [FromQuery] DateTime endDate,
        [FromServices] IAuthorizationService hostAuthorization,
        [FromQuery] string? timezone = null)
    {
        var property = await propertyService.GetPropertyAsync(propertyId);
        if (property == null)
            return this.ApiProblem(StatusCodes.Status404NotFound, ProblemCodes.NotFound, "PropertyNotFound");

        if (!await hostAuthorization.IsAuthorizedAsync(User, HostResource.ForProperty(property), BookingOperations.Read))
        {
            logger.LogWarning(
                "User {UserId} denied booking.read on the calendar of property {PropertyId}",
                User.GetUserId(), propertyId);
            return Forbid();
        }

        if (endDate.Date < startDate.Date)
        {
            return this.ApiProblem(
                StatusCodes.Status400BadRequest, BookingErrorCodes.CalendarRangeInvalid, "BookingCalendarRangeInvalid");
        }

        var targetTimezone = timezone ?? property.Timezone;
        if (!TimezoneHelper.IsValidTimezone(targetTimezone))
            return this.ApiProblem(StatusCodes.Status400BadRequest, ProblemCodes.BadRequest, "PropertyTimezoneInvalid");

        var bookings = await bookingService.GetCalendarAsync(propertyId, startDate, endDate);
        var blocks = await propertyICalSyncService.GetBlocksInRangeAsync(propertyId, startDate, endDate);

        var utcOffsetMinutes = TimezoneHelper.GetUtcOffsetMinutes(targetTimezone, DateTime.UtcNow);

        var calendarBookings = bookings
            .OrderBy(b => b.CheckInDate)
            .Select(b => new CalendarBookingDto
            {
                Id = b.Id,
                PropertyId = b.PropertyId,
                GuestId = b.GuestId,
                CheckInDate = HostCalendarRange.StayDate(b.CheckInDate),
                CheckOutDate = HostCalendarRange.StayDate(b.CheckOutDate),
                CheckInDateUtc = b.CheckInDate,
                CheckOutDateUtc = b.CheckOutDate,
                Status = b.Status.ToString(),
                Source = b.Source.ToString(),
                NumberOfGuests = b.NumberOfGuests,
                TotalPrice = b.TotalPrice,
                GuestName = b.Guest != null ? $"{b.Guest.FirstName} {b.Guest.LastName}".Trim() : ""
            }).ToList();

        var items = calendarBookings.Select(b => new CalendarItemDto
        {
            Type = "booking",
            Id = b.Id,
            PropertyId = b.PropertyId,
            StartDate = b.CheckInDate,
            EndDate = b.CheckOutDate,
            StartDateUtc = b.CheckInDateUtc,
            EndDateUtc = b.CheckOutDateUtc,
            Status = b.Status,
            Source = b.Source,
            NumberOfGuests = b.NumberOfGuests,
            TotalPrice = b.TotalPrice,
            GuestName = b.GuestName,
        }).ToList();

        var stays = bookings.ToDictionary(b => b.Id);
        foreach (var item in items)
        {
            var stay = stays[item.Id];
            item.Origin = BookingOrigins.Of(stay).ToString();
            item.IcalFeedId = stay.ICalFeedId;
            item.ChannelLabel = stay.ChannelLabel;
            item.OtaReviewReason = stay.Status == BookingStatus.Cancelled ? null : stay.OtaReviewReason?.ToString();
        }

        items.AddRange(blocks.Where(block => !block.RepresentedByStay).Select(block => new CalendarItemDto
        {
            Type = "ical-block",
            Id = block.Id,
            PropertyId = block.PropertyId,
            StartDate = HostCalendarRange.StayDate(block.StartUtc),
            EndDate = HostCalendarRange.StayDate(block.EndUtc),
            StartDateUtc = block.StartUtc,
            EndDateUtc = block.EndUtc,
            Summary = block.Summary,
            Channel = block.Channel?.ToString(),
            FeedLabel = block.FeedLabel,
            BlockSource = block.Source.ToString(),
            FeedId = block.FeedId,
            BookingId = block.StayId,
            Convertible = block.Convertible,
            BlockReason = block.ManualReason?.ToString(),
        }));

        var response = new CalendarResponseDto
        {
            Timezone = targetTimezone,
            UtcOffsetMinutes = utcOffsetMinutes,
            Bookings = calendarBookings,
            Items = items.OrderBy(i => i.StartDate).ThenBy(i => i.Type).ToList(),
        };

        return Ok(response);
    }

    [HttpGet("{id}/alloggiati-status")]
    [Authorize(Policy = "RequireContext:short-rent:booking.read")]
    public async Task<IActionResult> GetAlloggiatiStatus(Guid id)
    {
        var booking = await bookingService.GetBookingAsync(id);
        if (booking == null)
            return NotFound();

        var userId = GetUserId();
        if (userId == null)
            return Unauthorized();

        if (!await authorizationService.CanAccessPropertyAsync(userId, booking.PropertyId, GetUserRoles()))
            return NotFound();

        var status = await alloggiatiWebService.GetStatusAsync(id);
        return Ok(AlloggiatiStatusDto.From(status));
    }

    private static Guest NewGuestSnapshot(Guid orgId, CreateBookingGuestRequest guestInfo) => new()
    {
        OrgId = orgId,
        FirstName = guestInfo.FirstName,
        LastName = guestInfo.LastName,
        Email = guestInfo.Email,
        PhoneNumber = guestInfo.Phone,
        Country = guestInfo.Country,
        CreatedAt = DateTime.UtcNow,
        UpdatedAt = DateTime.UtcNow,
    };

    private string? GetUserId() =>
        User.FindFirst("sub")?.Value
        ?? User.FindFirst(ClaimTypes.NameIdentifier)?.Value
        ?? User.FindFirst("http://schemas.xmlsoap.org/ws/2005/05/identity/claims/nameidentifier")?.Value;

    private IReadOnlyList<string> GetUserRoles() =>
        User.FindAll(ClaimTypes.Role).Select(c => c.Value).ToArray();
}
