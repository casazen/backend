using Casazen.Core.Authorization;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Infrastructure.Services;
using Casazen.Web.Authorization;
using Casazen.Web.DTOs;
using Casazen.Web.DTOs.GuestMessages;
using Casazen.Web.DTOs.Messages;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Controllers;

/// <summary>
/// The host's list of message threads (DB-14a): <c>GET api/messages?needsReply=true</c> is the «Da rispondere» of the Home (open threads
/// whose last message is the guest's). What a caller sees follows its <see cref="HostScope"/> in SQL, so a collaborator reaches the
/// threads of its properties only, and a thread of another org is never listed. With <c>includeOta=true</c> the same endpoints answer the hub of
/// messages (E05/F02/US01/T01): the conversations of the channels and the direct ones in one list; without it they answer exactly as before.
/// </summary>
/// <remarks>The hub service is an optional constructor parameter at the end, so a test that builds the controller for the direct threads is untouched.</remarks>
[ApiController]
[Route("api/messages")]
[Authorize(Policy = CasazenPolicies.BookingRead)]
[PrivateAnswer]
public class HostMessagesController(
    IGuestMessageService messages,
    IOrgContextResolver orgContextResolver,
    IHostScopeResolver hostScopeResolver,
    IMessageHubService? hub = null,
    IFeatureFlags? featureFlags = null) : ControllerBase
{
    /// <summary>
    /// The threads of the properties the caller reaches, the latest message first, a page at a time; <c>needsReply</c> true keeps the open
    /// threads that wait for an answer (false the others), <c>propertyId</c> those of one property. With <c>includeOta=true</c> the answer is a page of
    /// <see cref="MessageHubThreadDto"/>, the conversations of the channels and the direct ones together, which the filters <c>channel</c> (<c>Direct</c>,
    /// <c>Airbnb</c>, <c>Booking</c>, <c>Vrbo</c>, <c>Expedia</c>), <c>bookingId</c>, <c>unread</c>, <c>kind</c> (<c>Reservation</c>, <c>Request</c>, or <c>Review</c>: the reviews of the guests, of the booking site and of the channels, E05/F06/US01/T03 - they are in no other view, and a row of them opens <c>GET api/messages/reviews/{threadKey}</c>) and
    /// <c>q</c> (the name of the guest, the booking code, the name of the property or of a supplier linked to a WhatsApp chat; not the words of a message) narrow further.
    /// <c>suppliers=true</c> keeps the WhatsApp chats linked to a supplier (false the others) and <c>supplierId</c> those of one supplier. These filters are
    /// read only with <c>includeOta=true</c>.
    /// </summary>
    [HttpGet]
    [ProducesResponseType(typeof(PagedResultDto<HostThreadSummaryDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(MessageHubPageDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<PagedResultDto<HostThreadSummaryDto>>> List(
        [FromQuery] bool? needsReply,
        [FromQuery] Guid? propertyId,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = GuestMessageRules.DefaultPageSize,
        CancellationToken cancellationToken = default,
        [FromQuery] bool includeOta = false,
        [FromQuery] MessageHubChannel? channel = null,
        [FromQuery] Guid? bookingId = null,
        [FromQuery] bool? unread = null,
        [FromQuery] MessageHubThreadKind? kind = null,
        [FromQuery] string? q = null,
        [FromQuery] bool? suppliers = null,
        [FromQuery] Guid? supplierId = null)
    {
        var orgId = await orgContextResolver.GetOrProvisionOrgIdAsync(cancellationToken);
        var scope = orgId is null ? null : await hostScopeResolver.ResolveHostScopeAsync(User, orgId.Value, cancellationToken);
        if (scope is null)
            return this.ApiProblem(StatusCodes.Status403Forbidden, ProblemCodes.Forbidden, "Forbidden");

        if (includeOta)
        {
            var modules = HttpContext.Features.Get<CommercialEntitlements>()?.Modules ?? [];
            var filter = new MessageHubFilter(needsReply, propertyId, channel, bookingId, unread, kind, q, suppliers, supplierId)
            {
                IncludeOta = modules.Contains("channels"),
                IncludeStorefront = modules.Contains("direct-booking"),
            };
            var hubPage = await Hub().ListAsync(scope, filter, page, pageSize, cancellationToken);
            var counts = featureFlags?.IsEnabled(FeatureFlags.InboxTwoColumns) == true
                ? MessageHubCountsDto.From(await Hub().CountAsync(scope, filter, cancellationToken))
                : null;
            return Ok(new MessageHubPageDto
            {
                Items = hubPage.Items.Select(MessageHubThreadDto.From).ToList(),
                TotalCount = hubPage.TotalCount,
                Page = hubPage.Page,
                PageSize = hubPage.PageSize,
                Counts = counts,
            });
        }

        var result = await messages.ListForHostAsync(scope, needsReply, propertyId, page, pageSize, cancellationToken);
        return Ok(new PagedResultDto<HostThreadSummaryDto>
        {
            Items = result.Items.Select(HostThreadSummaryDto.From).ToList(),
            TotalCount = result.TotalCount,
            Page = result.Page,
            PageSize = result.PageSize,
        });
    }

    /// <summary>
    /// The open threads with messages of the guest the host has not read, one item per booking with its <c>unreadCount</c>, for the badges of
    /// the calendar and the lists (at most 200, the latest first). Same permission and scope as the list; never the text of a message. With
    /// <c>includeOta=true</c> the answer is <see cref="MessageHubUnreadDto"/>: one item per conversation, the direct ones and then the ones of the
    /// channels (at most 200 of each), each with its <c>threadKey</c>, the booking it is about when there is one, and its <c>unreadCount</c>.
    /// </summary>
    [HttpGet("unread")]
    [ProducesResponseType(typeof(HostUnreadThreadsDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(MessageHubUnreadDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<HostUnreadThreadsDto>> Unread(CancellationToken cancellationToken, [FromQuery] bool includeOta = false)
    {
        var orgId = await orgContextResolver.GetOrProvisionOrgIdAsync(cancellationToken);
        var scope = orgId is null ? null : await hostScopeResolver.ResolveHostScopeAsync(User, orgId.Value, cancellationToken);
        if (scope is null)
            return this.ApiProblem(StatusCodes.Status403Forbidden, ProblemCodes.Forbidden, "Forbidden");

        if (includeOta)
        {
            var modules = HttpContext.Features.Get<CommercialEntitlements>()?.Modules ?? [];
            var unread = await Hub().ListUnreadAsync(scope, modules.Contains("channels"), modules.Contains("direct-booking"), cancellationToken);
            return Ok(MessageHubUnreadDto.From(unread));
        }

        return Ok(HostUnreadThreadsDto.From(await messages.ListUnreadForHostAsync(scope, cancellationToken)));
    }

    /// <summary>
    /// Whether the chat of each listing the caller reaches works (E23/F01/US01/T03, NF-61, NF-62): one item per listing with a confirmed mapping to a property in the caller's
    /// <see cref="HostScope"/>, with <c>status</c> <c>pending_sync</c>, <c>available</c>, <c>waiting_permission</c> (the chat module is not in the license of the listing yet) or <c>error</c>, and
    /// <c>lastCheckedAt</c>. The inbox reads it to say why a listing has no conversations instead of showing an empty list. It reads what the copy of the conversations
    /// stored and asks the channel manager nothing; same permission and scope as the list, so a collaborator «Solo alcuni» sees its own listings only.
    /// </summary>
    [HttpGet("channel-status")]
    [ProducesResponseType(typeof(MessageChannelStatusDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<MessageChannelStatusDto>> ChannelStatus(CancellationToken cancellationToken)
    {
        var orgId = await orgContextResolver.GetOrProvisionOrgIdAsync(cancellationToken);
        var scope = orgId is null ? null : await hostScopeResolver.ResolveHostScopeAsync(User, orgId.Value, cancellationToken);
        if (scope is null)
            return this.ApiProblem(StatusCodes.Status403Forbidden, ProblemCodes.Forbidden, "Forbidden");

        return Ok(MessageChannelStatusDto.From(await Hub().GetChannelStatusAsync(scope, cancellationToken)));
    }

    private IMessageHubService Hub() =>
        hub ?? throw new InvalidOperationException("The hub of messages is not registered (AddMessagesHub).");
}
