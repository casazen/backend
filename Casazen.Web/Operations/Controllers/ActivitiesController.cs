using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Platform;
using Casazen.Core.Services;
using Casazen.Core.SupplierPayments.Contracts;
using Casazen.Infrastructure.Messages.Services;
using Casazen.Infrastructure.Services;
using Casazen.Web.Authorization;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Controllers;

/// <summary>
/// The caller's "To do" list, raised and completed by the business processes through
/// <see cref="IInternalActivityService"/>. Reading reconciles persisted completion; visiting the page never completes a task.
/// </summary>
/// <remarks>
/// <para>The list and count use the caller's database-resolved <see cref="HostScope"/>, never a request-supplied scope.</para>
/// <para>The legacy close endpoint cannot dismiss an unfinished process. Manual staff work has its own API.</para>
/// <para>The answer is <see cref="TodoActivityDto"/>, never the <see cref="InternalActivity"/> entity: no staff user, rate, note
/// or person (ADR-026-R3); the client reads the detail from the API of the entity. It is private and never cached. This
/// controller is not <c>InternalActivitiesController</c>, the agency-plan staff API, which stays as it is.</para>
/// <para><b>The self-billed invoices (FIX/BE-TD17-ALERTS).</b> The items about them (<see cref="SelfBillingTodos.ActivityTypes"/>) are listed, and counted
/// in the badge, only to a caller who holds <c>agency.invoice.manage</c>, the policy of <c>api/fiscal/self-billing</c> (<see cref="CasazenPolicies.AgencyInvoiceManage"/>): the
/// «Do now» of those items leads to a page that refuses everybody else. They are organization-level, so a caller restricted to some properties never reaches
/// them (no property), whatever it is allowed to do. The decision is made here, in the web layer; the service only leaves out the types it is told to.</para>
/// </remarks>
[ApiController]
[Route("api/me/activities")]
[Authorize(Policy = CasazenPolicies.Authenticated)]
public class ActivitiesController(
    IInternalActivityService activities,
    IHostScopeResolver hostScopeResolver,
    IOrgContextResolver orgContextResolver,
    OnboardingTodoReconciler? onboardingTodos = null,
    ImportedListingTodoReconciler? importedListings = null,
    IAuthorizationService? authorization = null,
    ArrivalIdentityTodoReconciler? arrivalIdentity = null,
    AnsweredMessageTodoReconciler? answeredMessages = null,
    ISupplierPaymentTodos? supplierPayments = null,
    OutsideDelivery? delivery = null) : ControllerBase
{
    [HttpGet]
    [ProducesResponseType(typeof(IReadOnlyList<TodoActivityDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<ActionResult<IReadOnlyList<TodoActivityDto>>> List(CancellationToken cancellationToken, [FromQuery] bool excludeRoutineTasks = false)
    {
        if (User.GetUserId() is not { Length: > 0 })
            return Unauthorized();

        Response.Headers.CacheControl = "private, no-store";
        if (await ScopeAsync(cancellationToken) is not { } scope)
            return Ok(Array.Empty<TodoActivityDto>());

        if (onboardingTodos is not null)
            await onboardingTodos.ReconcileAsync(scope, cancellationToken);
        if (importedListings is not null)
            await importedListings.ReconcileAsync(scope, cancellationToken);
        if (arrivalIdentity is not null)
            await arrivalIdentity.ReconcileAsync(scope, cancellationToken);
        if (answeredMessages is not null)
            await answeredMessages.ReconcileAsync(scope, cancellationToken);
        if (supplierPayments is not null)
            await supplierPayments.CloseSettledAsync(scope, cancellationToken);

        var items = await activities.GetPendingAsync(scope, cancellationToken, excludeRoutineTasks, await HiddenTypesAsync(scope, cancellationToken));
        var flows = await activities.FlowNamesAsync(scope.OrgId, items, cancellationToken);
        return Ok(items.Select(item => TodoActivityDto.From(item, flows.GetValueOrDefault(item.Id))).ToList());
    }

    [HttpGet("count")]
    [ProducesResponseType(typeof(TodoCountDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<ActionResult<TodoCountDto>> UrgentCount(CancellationToken cancellationToken, [FromQuery] bool excludeRoutineTasks = false)
    {
        if (User.GetUserId() is not { Length: > 0 })
            return Unauthorized();

        Response.Headers.CacheControl = "private, no-store";
        if (await ScopeAsync(cancellationToken) is not { } scope)
            return Ok(new TodoCountDto(0));

        if (onboardingTodos is not null)
            await onboardingTodos.ReconcileAsync(scope, cancellationToken);
        if (importedListings is not null)
            await importedListings.ReconcileAsync(scope, cancellationToken);
        if (arrivalIdentity is not null)
            await arrivalIdentity.ReconcileAsync(scope, cancellationToken);
        if (answeredMessages is not null)
            await answeredMessages.ReconcileAsync(scope, cancellationToken);
        if (supplierPayments is not null)
            await supplierPayments.CloseSettledAsync(scope, cancellationToken);

        return Ok(new TodoCountDto(await activities.CountUrgentAsync(scope, cancellationToken, excludeRoutineTasks, await HiddenTypesAsync(scope, cancellationToken))));
    }

    /// <summary>
    /// Legacy endpoint: a process already completed still answers 204; an open process cannot be dismissed manually (409).
    /// Tenant and property scope checks still happen before its state is disclosed.
    /// </summary>
    /// <response code="204">Already completed.</response>
    /// <response code="409">The source process is still open.</response>
    /// <response code="404">The caller reaches no such item.</response>
    [HttpPost("{id:guid}/close")]
    [Authorize(Policy = CasazenPolicies.PropertyWrite)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Close(Guid id, CancellationToken cancellationToken)
    {
        if (User.GetUserId() is not { Length: > 0 } userId)
            return Unauthorized();

        if (await ScopeAsync(cancellationToken) is not { } scope)
            throw new NotFoundException("To do not found.");

        await activities.CloseInScopeAsync(id, scope, userId, cancellationToken);
        return NoContent();
    }

    private static readonly ActivityType[] PoliceSendTypes =
        [ActivityType.AlloggiatiDeadline, ActivityType.ReceiptToRetrieve, ActivityType.CredentialsToRenew, ActivityType.PoliceNotificationDue, ActivityType.ReceiptToCheck];

    private async Task<HostScope?> ScopeAsync(CancellationToken cancellationToken)
    {
        var orgId = await orgContextResolver.GetOrProvisionOrgIdAsync(cancellationToken);
        return orgId is null ? null : await hostScopeResolver.ResolveHostScopeAsync(User, orgId.Value, cancellationToken);
    }

    /// <summary>
    /// The kinds of item the caller is not shown: the ones about the self-billed invoices unless it holds <c>agency.invoice.manage</c> (the policy of their endpoints). A scope that is not the
    /// whole org needs no check, it reaches no organization-level item at all; the permission is looked up only when the org has such an item open (this runs on every page of the shell, and
    /// almost never does); without the authorization service nothing is shown (never «everything»).
    /// </summary>
    private async Task<IReadOnlyCollection<ActivityType>?> HiddenTypesAsync(HostScope scope, CancellationToken cancellationToken)
    {
        IReadOnlyCollection<ActivityType>? unsendable = (delivery ?? OutsideDelivery.Default).Real ? null : PoliceSendTypes;
        if (!scope.IsOrgWide || !await activities.AnyOpenAsync(scope.OrgId, SelfBillingTodos.ActivityTypes, cancellationToken))
            return unsendable;

        if (authorization is not null && (await authorization.AuthorizeAsync(User, CasazenPolicies.AgencyInvoiceManage)).Succeeded)
            return unsendable;

        return [.. SelfBillingTodos.ActivityTypes, .. unsendable ?? []];
    }
}

/// <summary>
/// An item of the "To do" list as the API answers it (ADR-026-R3): what it is, where its "Do now" leads and what it is about,
/// by type and id. No personal data, no staff data: the person it is for, the rate, the notes and who closed it stay in the
/// database.
/// </summary>
/// <param name="Id">The item, to close it.</param>
/// <param name="ActivityType">What it is: the name of a <see cref="Casazen.Core.Entities.Enums.ActivityType"/> member.</param>
/// <param name="Action">Where its "Do now" button leads (<c>ACTION_ROUTE_MAP</c> of the frontend).</param>
/// <param name="EntityType">The kind of entity it is about (<c>Booking</c>, ...).</param>
/// <param name="EntityId">The id of that entity.</param>
/// <param name="PropertyId">The property, <c>null</c> for an organization-level item.</param>
/// <param name="DueAt">The deadline (UTC), when it has one.</param>
/// <param name="Urgency">How urgent it is.</param>
/// <param name="Reason">Why it was raised, one line (a code), never personal data.</param>
/// <param name="CreatedAt">When it was raised (UTC).</param>
/// <param name="ScheduledAt">When the work is planned (UTC), independently of its deadline.</param>
/// <param name="FlowName">The flow whose run raised the item, when one did and the flows are on.</param>
public sealed record TodoActivityDto(
    Guid Id,
    string ActivityType,
    ActivityAction Action,
    string EntityType,
    Guid EntityId,
    Guid? PropertyId,
    DateTime? DueAt,
    ActivityUrgency Urgency,
    string? Reason,
    DateTime CreatedAt,
    DateTime? ScheduledAt = null,
    string? FlowName = null)
{
    public static TodoActivityDto From(InternalActivity activity, string? flowName = null)
    {
        ArgumentNullException.ThrowIfNull(activity);
        if (activity.Action is not { } action)
            throw new InvalidOperationException($"Activity {activity.Id} is staff work, not a To do item.");

        return new TodoActivityDto(
            activity.Id,
            activity.ActivityType,
            action,
            activity.EntityType ?? string.Empty,
            activity.EntityId ?? Guid.Empty,
            activity.PropertyId,
            activity.Deadline,
            activity.Urgency ?? ActivityUrgency.Low,
            activity.Reason,
            activity.CreatedAt,
            activity.ScheduledAt,
            flowName);
    }
}

public sealed record TodoCountDto(int Count);
