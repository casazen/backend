using System.Reflection;
using Casazen.Core.SupplierPayments;
using Casazen.Core.Features;
using Casazen.Core.Suppliers;
using Casazen.Web.Authorization;
using Casazen.Web.Controllers;
using Casazen.Web.Extensions;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Unit.Authorization;

/// <summary>
/// TN-3 architecture guard for endpoint authorization. Every action of the API is either explicitly anonymous or
/// protected by a policy that says <i>who</i> may call it (a context permission, a role, supplier, org admin). An action
/// whose only requirement is being signed in (<see cref="CasazenPolicies.Authenticated"/> or a bare
/// <c>[Authorize]</c>) is allowed only when listed in <see cref="AuthenticatedOnly"/> with the reason. The policies used
/// by the attributes and the policies registered at startup must be the same set.
/// </summary>
public class EndpointAuthorizationArchitectureTests
{
    private static readonly IReadOnlyDictionary<string, string> AuthenticatedOnly = new Dictionary<string, string>
    {
        ["AuthController.GetProfile"] = "Profile of the caller, read from the token.",
        ["AuthController.Logout"] = "Ends the caller's own session.",
        ["DesignPartnerController.Check"] = "Checks a signup code before the workspace exists; it reads no organization data and is rate limited per person.",
        ["MeController.GetContexts"] = "Lists the contexts the caller may enter (how the client picks host, landlord or supplier UI).",
        ["SettingsSectionsController.List"] = "The sections of Settings, for the agency owner and administrators only (org.settings.manage or billing admin, else 403), in every context: each one is filtered by the caller's own context permissions and HostScope, and the to-complete codes never name a property.",
        ["MeNotificationsController.List"] = "UI-12a: the bell of the shell, in every context (host, landlord, supplier): the caller's own notifications, by the token's sub, in the orgs the caller belongs to.",
        ["MeNotificationsController.UnreadCount"] = "UI-12a: the number on the bell, the caller's own unread notifications (same reason as List).",
        ["MeNotificationsController.MarkRead"] = "UI-12a: the caller marks one of its own notifications as read; the id of another user's is a 404 (same reason as List).",
        ["MeNotificationsController.MarkAllRead"] = "UI-12a: the caller marks all of its own notifications as read (same reason as List).",
        ["ActivitiesController.List"] = "ADR-026: the caller's own To do list, in every host context: the open items of the caller's org narrowed to the caller's own HostScope (IHostScopeResolver, from the membership in the database: a collaborator «Solo alcuni» sees only the items of the properties it was given, never an org-level one), answered as a DTO with no staff data.",
        ["ActivitiesController.UrgentCount"] = "ADR-026: the number on the nav badge, the urgent items of the caller's own To do list (same scope as List).",
        ["AlertsController.GetPending"] = "ADR-025, NF-08: the popup alerts of the caller, in every host context: its own rows by the token's sub, in the caller's org and narrowed to its own HostScope (IHostScopeResolver, from the membership in the database: a collaborator «Solo alcuni» sees only the alerts about a booking or a property it was given, never an org-level one), answered as references only (alert id, type, entity type and id, urgency), no personal data.",
        ["AlertsController.Dismiss"] = "ADR-025: the caller dismisses one of its own popup alerts (by the token's sub and org); the id of another user's alert, of another org's or an unknown one is a 404, never a 403 (same reason as GetPending).",
        ["AlertsController.Remind"] = "ADR-025: the caller snoozes one of its own popup alerts («Remind me later»); another user's alert is a 404, never a 403, and a snooze past the legal deadline of the alert is a 400 (same reason as GetPending).",
        ["MeNotificationPreferencesController.Get"] = "NF-65, ADR-025: user-scoped: the caller's own notification preferences (quiet hours and the channels of each kind of event), in every host context, by the token's sub and the caller's own host org (INotificationPreferenceService); no tenant data of anybody else, nothing from the request but the token.",
        ["MeNotificationPreferencesController.Save"] = "NF-65, ADR-025: user-scoped: the caller changes its own notification preferences, by the token's sub (never a field of the body); the legal deadline cannot be left without a channel and browser push is refused (422), and a caller with no host org is a 404 (same reason as Get).",
        ["MeController.GetTodayOrder"] = "Reads the order of the today cards the caller chose, from the caller's own user row.",
        ["MeController.PutTodayOrder"] = "Saves the order of the today cards of the caller: a fixed set of group names (422 otherwise), in one column of the caller's own user row.",
        ["MeController.PutLastContext"] = "UI-13a: remembers the area the caller entered last; it must be one of the contexts the caller can enter (422 otherwise) and it writes one column of the caller's own user row.",
        ["AskNavigationController.Resolve"] = "Resolves navigation intent without reading any app data. The destination APIs enforce their own permissions.",
        ["SearchController.Search"] = "UI-13a: the palette searches every area of the caller, so no single context policy fits; each group is returned only when the caller holds the permission of that group in its context (the policies of the endpoints that list the same objects, SearchAccessResolver), in the caller's org and, for a collaborator limited to some properties, only in those (HostScope, in SQL). Behind the GlobalSearch flag and rate limited per user.",
        ["OnboardingController.GetStatus"] = "Onboarding state of the caller, needed before any context exists.",
        ["UsersController.GetMe"] = "Profile of the caller.",
        ["UsersController.Workspaces"] = "Lists only the authenticated caller’s active owner profiles before a workspace is selected. The subject comes from the validated token.",
        ["UsersController.UpdateMe"] = "Updates the caller's own profile.",
        ["UsersController.PostOnboarding"] = "First onboarding: creates the caller's org and memberships, so no context permission exists yet.",
        ["UsersController.PutOnboarding"] = "Onboarding update of the caller's own account (same reason as PostOnboarding).",
        ["UsersController.RenewConsentsAsync"] = "Personal consent renewal before context access is restored. Only the authenticated subject and its active workspace from the server snapshot are used.",
        ["UsersController.RecordSignupAttribution"] = "Signup attribution of the org the caller's own first onboarding created (SE-03); the service reads the org from the caller's user row.",
        ["DevicesController.Register"] = "Push token of the caller's own device (hosts and suppliers alike); rows keyed by the caller's UserId.",
        ["DevicesController.Unregister"] = "Removes the caller's own push token.",
        ["SuppliersController.Claim"] = "Links the caller's own account to the supplier profile it registered (claim token or verified email, SU-02): the Supplier role does not exist yet.",
        ["OrgInvitationAcceptanceController.Accept"] = "The invited person joins the org that invited its own email (AM-02): it has no org, role or permission yet, so no context policy can exist. What decides is the secret token, a verified account email equal to the invited one, not being a platform admin, and the consents of the org it joins.",
        ["OwnerContactAcceptanceController.Accept"] = "A contact an owner lets into its portal accepts the invitation (E07/F07/US01/T02, NF-111, AC-NF111-4): like the owner of an invitation it has no org, role, permission or portal claim yet, so no policy can name it. What decides is the secret token (SHA-256 looked up under the lock of the org of the contact and of the account, one-time use), a VERIFIED account email equal to the invited one, and the state of the invitation; the email comes from the token or Auth0, never from the body. The account becomes an identity of the portal of its own and gets only the permissions the owner gave, on that owner profile.",
        ["OwnerInvitationAcceptanceController.Accept"] = "The invited property owner accepts the invitation of its agency to the owner portal (E10/F02/US02/T02, NF-109, ADR-011): it has no org, role, permission or portal claim yet, so no policy can name it. What decides is the secret token (SHA-256 looked up under the lock of the org of the invitation, one-time use), a VERIFIED account email equal to the invited one, and the state of the invitation; the email comes from the token or Auth0, never from the body. Only the ownerships of that invitation (that org, that registry owner, not over) become the account's.",
        ["HostInviteLinksController.Accept"] = "The invited person takes a host invite with the account it signed up with: it has no org, role or permission yet (the invite grants none), so no context policy can exist. What decides is the secret token (SHA-256 looked up under a lock), a VERIFIED account email equal to the invited one, and single use; the email comes from the token or Auth0, never from the body.",
        ["OrgAccessRequestsController.Create"] = "A member asks the administrators of its org for access to something its role does not give it (AM-02b): by definition it lacks the permission of the thing, and any role may ask, so no context policy fits. The service decides: the caller must be an active member of the org (403 otherwise), at most three requests a day for each person, and the endpoint is rate limited per person.",
        ["OrgRolesController.Get"] = "The matrix of the five org roles (AM-02c): what each role holds in each context and how much of each capability that is. It describes the product's roles, names no person and reads no tenant data, and any active member may read it (to know what its own role can do), so no single context permission fits. The service decides: the caller must be an active member of its org (403 otherwise); behind the OrgTeam flag.",
        ["LeaseMaintenanceRequestsController.Create"] = "The tenant of a lease opens a maintenance request. A tenant party has no lease.create permission, so no context policy fits the opener. The service decides: a verified email equal to a tenant party of that lease, in the caller's org (another org is 404). Decide and pay stay on lease.create.",
        ["LeaseMaintenanceRequestsController.List"] = "The tenant reads their requests and the decision, and so does anyone with lease.read on the property. The tenant has no lease.read, so the class cannot require it. The service decides: the tenant party or lease.read, in the caller's org (another org is 404).",
        ["LeaseMaintenanceRequestsController.GetPhoto"] = "The tenant or anyone with lease.read opens a private photo of a maintenance request. The file is not public. The service decides the same way as List, and another org or a missing photo is 404.",

        ["WizardDraftsController.Get"] = "ADR-024: the caller's own draft of a wizard, in every context (host, landlord, supplier), so no single context permission fits: by the token's sub and the caller's org (IWizardDraftService); the draft of another person or another org is a 404, never a 403.",
        ["WizardDraftsController.Save"] = "ADR-024: the caller saves its own draft, by the token's sub and the caller's org (same reason as Get); a version behind the server's is a 409 with the server's draft, and the body is bounded.",
        ["WizardDraftsController.Delete"] = "ADR-024: the caller discards its own draft, by the token's sub and the caller's org (same reason as Get); never the draft of another person.",

        ["CommercialCatalogController.Get"] = "Commercial add-on catalog from configuration, available before organization creation (#896).",
        ["BillingController.GetPlans"] = "Public plan catalog from configuration; every billing change is RequireOrgBillingAdmin.",
        ["TouristTaxRatesController.GetAll"] = "Platform reference data (tourist tax rates per comune), not tenant data; writes are AdminOnly.",
        ["TouristTaxRatesController.GetById"] = "Platform reference data, see GetAll.",
        ["TouristTaxRatesController.GetByCity"] = "Platform reference data, see GetAll.",
        ["ServiceCategoriesController.GetAll"] = "Fixed catalog of service category codes (SU-03) used by suppliers, hosts and admins alike; no tenant data.",
        ["IndexNowController.NotifyUrls"] = "NF-25: internal endpoint called by the platform when org or property content changes (published, updated, activated) to notify search engines via IndexNow protocol; queues URLs for background submission, no tenant data returned.",

        ["ServiceRequestsController.List"] = "Host list (PropertyRead + HostScope) or supplier inbox with view=supplier (RequireSupplier), each checked with IAuthorizationService inside the action.",
        ["ServiceRequestsController.GetById"] = "Supplier branch (RequireSupplier + linked supplier org) or host branch (PropertyRead + HostScope), each checked with IAuthorizationService inside the action.",
        ["ServiceRequestsController.Cancel"] = "SP-04: the supplier it was sent to cancels before the work starts (RequireSupplier + linked supplier org), or the host up to the work in progress (PropertyWrite + HostResource); each branch is checked with IAuthorizationService inside the action.",
        ["ServiceRequestsController.GetPhoto"] = "SP-04: a photo of the work, private file: the supplier it was sent to (RequireSupplier + linked supplier org) or the host (PropertyRead + HostScope), each checked with IAuthorizationService inside the action.",
        ["ConcordatoFacileController.CreateCheckout"] = "NF-03: programmatic OR-authorization (RequirePropertyWrite OR RequireOrgBillingWrite) checked with IAuthorizationService inside the action: the attribute would be AND-only, but a host needs only property write and an org admin only billing write.",
    };

    private static readonly IReadOnlyDictionary<string, string> RegisteredAheadOfTheirEndpoints = new Dictionary<string, string>
    {
        [CasazenPolicies.GuestPortalManage] = "E50/F01/US01/T01 (NF-152, guest portal plan decision A7) creates the «Portale ospiti» permission once, with its seed, its token fallback and its policy, for the set-up endpoints of the guest portal epics (E51-E59: house guide, extras, suppliers and percentages, automatic replies, wizard); the endpoints of the stay link of a booking ask for booking.read and booking.write.",
    };

    /// <summary>
    /// The anonymous endpoints of the supplier showcase (SP-09), each with the reason it is public. The showcase is read by
    /// customers who have no account: they publish only what the supplier chose to publish, never a person, never the
    /// supplier's private calendar; every one is rate limited, never indexable, and (but the page) behind a feature flag.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> PublicSupplierShowcase = new Dictionary<string, string>
    {
        ["PublicSupplierController.GetSite"] = "The standalone supplier site exposes only an active supplier's public profile after publication on Smart or above.",
        ["PublicSupplierController.Widget"] = "An affirmative response for a single authorized HTTPS embedding origin without exposing the supplier's allowlist.",
        ["PublicSupplierController.GetBySlug"] = "The public page of an active supplier (SU-13): the supplier's choice to be found by a customer without an account; unknown, pending and suspended answer the same 404.",
        ["PublicSupplierController.ListServices"] = "The published services and prices of an active supplier: the price list the supplier chose to show (SP-09, behind SupplierShowcaseBooking).",
        ["PublicSupplierController.GetService"] = "One published service with its supplements: what the customer needs to price a booking (SP-09, behind SupplierShowcaseBooking).",
        ["PublicSupplierController.GetSlots"] = "The free slots of a published service, with no reason and no detail of the supplier's agenda: what a customer needs to pick a time (SP-09, behind SupplierShowcaseBooking).",
        ["PublicSupplierController.Quote"] = "The price estimate of a published service: computed from the supplier's own price list, nothing stored, nothing personal (SP-09, behind SupplierShowcaseBooking).",
    };

    private static readonly IReadOnlyDictionary<string, string> PublicSupplierBooking = new Dictionary<string, string>
    {
        ["PublicSupplierBookingController.Create"] = "A customer without an account holds a slot of an active supplier and leaves the data of the request; nothing reaches the supplier until the e-mail is checked (SP-10, behind SupplierShowcaseBooking, rate limited per IP and per address).",
        ["PublicSupplierBookingController.ConfirmEmail"] = "The customer follows the link of the verification e-mail: the token in the body is the secret, and only then the request exists (SP-10, behind SupplierShowcaseBooking, rate limited).",
    };

    private static readonly IReadOnlyDictionary<string, string> PublicSupplierInquiry = new Dictionary<string, string>
    {
        ["PublicSupplierInquiryController.Create"] = "A customer without an account asks an active supplier for something on measure and leaves the data of the request and its words; nothing reaches the supplier until the e-mail is checked (SP-10b, behind SupplierShowcaseBooking, rate limited per IP and per address).",
        ["PublicSupplierInquiryController.ConfirmEmail"] = "The customer follows the link of the verification e-mail: the token in the body is the secret, and only then the request exists (SP-10b, behind SupplierShowcaseBooking, rate limited).",
    };

    private static IEnumerable<MethodInfo> PublicInquiryActions() =>
        typeof(PublicSupplierInquiryController)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(m => !m.IsSpecialName && m.GetCustomAttributes(inherit: true).OfType<IActionHttpMethodProvider>().Any());

    private static readonly IReadOnlyDictionary<string, string> PublicSupplierBookingManagement = new Dictionary<string, string>
    {
        ["PublicSupplierBookingManagementController.Lookup"] = "A customer without an account finds its booking again with the code and the e-mail address of the booking: one 404 for everything that does not identify it (SP-11, behind SupplierShowcaseBooking, rate limited per IP and per address).",
        ["PublicSupplierBookingManagementController.Cancel"] = "The customer cancels its own booking, proving it with the code and the e-mail address in the body (SP-11, behind SupplierShowcaseBooking, rate limited per IP and per address).",
        ["PublicSupplierBookingManagementController.Reschedule"] = "The customer moves its own new request to another free slot, proving it with the code and the e-mail address in the body (SP-11, behind SupplierShowcaseBooking, rate limited per IP and per address).",
        ["PublicSupplierBookingManagementController.AcceptProposal"] = "The customer accepts the other time the supplier proposed for its own booking, proving it with the code and the e-mail address in the body (SP-11, behind SupplierShowcaseBooking, rate limited per IP and per address).",
        ["PublicSupplierBookingManagementController.RejectProposal"] = "The customer turns down the other time the supplier proposed for its own booking, proving it with the code and the e-mail address in the body (SP-11, behind SupplierShowcaseBooking, rate limited per IP and per address).",
        ["PublicSupplierBookingManagementController.AcceptQuote"] = "The customer accepts the quote the supplier sent for its own booking, proving it with the code and the e-mail address in the body, and the version of the quote it read (SP-04b, behind SupplierShowcaseBooking, rate limited per IP and per address).",
        ["PublicSupplierBookingManagementController.RejectQuote"] = "The customer turns down the quote the supplier sent for its own booking, proving it with the code and the e-mail address in the body, and the version of the quote it read (SP-04b, behind SupplierShowcaseBooking, rate limited per IP and per address).",
        ["PublicSupplierBookingManagementController.AcceptOffer"] = "The customer accepts the offer the supplier sent for its own request on measure, proving it with the code and the e-mail address in the body, and the version of the offer it read (SP-10b-b, behind SupplierShowcaseBooking, rate limited per IP and per address); any other booking is the same 404.",
        ["PublicSupplierBookingManagementController.DeclineOffer"] = "The customer turns down the offer the supplier sent for its own request on measure, proving it with the code and the e-mail address in the body, and the version of the offer it read (SP-10b-b, behind SupplierShowcaseBooking, rate limited per IP and per address); any other booking is the same 404.",
        ["PublicSupplierBookingManagementController.PostMessage"] = "The customer writes in the conversation of its own request on measure, proving it with the code and the e-mail address in the body (SP-10b, behind SupplierShowcaseBooking, rate limited per IP and per address); any other booking is the same 404.",
        ["PublicSupplierBookingManagementController.ConfirmOk"] = "The customer of a booking paid inside CasaZen says the work is fine, proving it with the code and the e-mail address in the body, and the money CasaZen holds goes to the supplier at once (SP-15c-a, behind SupplierShowcaseBooking, rate limited per IP and per address); a booking not paid inside CasaZen is the same 422 as one whose work is not done.",
        ["PublicSupplierBookingManagementController.ReportProblem"] = "The customer of a booking paid inside CasaZen reports a problem with the job, proving it with the code and the e-mail address in the body, and the money CasaZen holds stops until a person decides (SP-15c-c, behind SupplierShowcaseBooking, rate limited per IP and per address).",
        ["PublicSupplierBookingManagementController.Alternatives"] = "The customer of a request that CasaZen closed because the supplier did not answer in time reads the other suppliers it can turn to (at most three, no personal data), proving it is the one who made the request with the code and the e-mail address in the body (SP-10c, behind SupplierShowcaseBooking, rate limited per IP and per address); for any other booking the list is empty.",
        ["PublicSupplierBookingManagementController.AddProblemPhoto"] = "The customer of a booking paid inside CasaZen adds a photo of the problem it reported, proving it with the code and the e-mail address in the multipart form (behind SupplierShowcaseBooking and ServiceDisputeEvidence, rate limited per IP and per address, one photo of at most 4 MB).",
        ["PublicSupplierBookingManagementController.GetProblemPhoto"] = "The customer opens a photo of its own complaint, proving it with the code and the e-mail address in the body (behind SupplierShowcaseBooking, rate limited per IP and per address); any other photo is the same 404.",
        ["PublicSupplierBookingManagementController.GetWorkPhoto"] = "The customer opens a photo of the work proof of its own job paid inside CasaZen, proving it with the code and the e-mail address in the body (behind SupplierShowcaseBooking, rate limited per IP and per address); any other photo is the same 404.",
        ["PublicSupplierBookingManagementController.RequestHumanReview"] = "The customer asks a person of CasaZen to decide instead of the announced AI decision on its own complaint, proving it with the code and the e-mail address in the body (behind SupplierShowcaseBooking, rate limited per IP and per address).",
        ["PublicSupplierBookingManagementController.AnswerRedo"] = "The customer accepts or declines the supplier's offer to come back and redo the job of its own complaint, proving it with the code and the e-mail address in the body (behind SupplierShowcaseBooking, rate limited per IP and per address).",
        ["PublicSupplierBookingManagementController.WithdrawProblem"] = "The customer takes its complaint back, proving it with the code and the e-mail address in the body (SP-15c-c, behind SupplierShowcaseBooking, rate limited per IP and per address).",
    };

    // The one action that takes a file: a multipart form, still carrying the code and the address the per-address limit counts.
    private const string PhotoUpload = nameof(PublicSupplierBookingManagementController.AddProblemPhoto);

    private static IEnumerable<MethodInfo> PublicBookingManagementActions() =>
        typeof(PublicSupplierBookingManagementController)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(m => !m.IsSpecialName && m.GetCustomAttributes(inherit: true).OfType<IActionHttpMethodProvider>().Any());

    private static IEnumerable<MethodInfo> PublicBookingActions() =>
        typeof(PublicSupplierBookingController)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(m => !m.IsSpecialName && m.GetCustomAttributes(inherit: true).OfType<IActionHttpMethodProvider>().Any());

    [Fact]
    public void PublicSupplierBookingManagement_EveryAnonymousAction_IsListedWithItsReason()
    {
        var anonymous = Actions()
            .Where(a => a.IsAnonymous && a.Key.StartsWith(nameof(PublicSupplierBookingManagementController) + ".", StringComparison.Ordinal))
            .Select(a => a.Key)
            .Order()
            .ToList();

        Assert.Equal(PublicSupplierBookingManagement.Keys.Order(), anonymous);
        Assert.All(PublicSupplierBookingManagement, entry => Assert.True(entry.Value.Length >= 40, $"{entry.Key}: say why it is public"));
    }

    [Fact]
    public void PublicSupplierBookingManagement_EveryAction_IsBehindTheFlag_RateLimitedPerIpAndPerAddress_AndBoundedInSize()
    {
        var registered = RateLimitingServiceCollectionExtensions.Policies.Select(p => p.Name).ToHashSet(StringComparer.Ordinal);

        Assert.Equal(PublicSupplierBookingManagement.Count, PublicBookingManagementActions().Count());
        foreach (var action in PublicBookingManagementActions())
        {
            var gates = action.GetCustomAttributes<FeatureGateAttribute>(inherit: true).Select(g => g.Flag).ToList();
            var upload = action.Name == PhotoUpload;
            Assert.Equal(
                upload ? new[] { FeatureFlags.SupplierShowcaseBooking, FeatureFlags.ServiceDisputeEvidence } : new[] { FeatureFlags.SupplierShowcaseBooking },
                gates);

            Assert.Equal(RateLimitPolicies.PublicGuestBookingLookup, RateLimitPolicyOf(action));
            Assert.Contains(RateLimitPolicyOf(action)!, registered);
            Assert.Single(action.GetCustomAttributes<SupplierBookingManageRateLimitAttribute>());

            var limit = action.GetCustomAttribute<RequestSizeLimitAttribute>();
            Assert.NotNull(limit);
            if (upload)
            {
                Assert.Equal((long?)(ServiceDisputeEvidence.MaxPhotoBytes + 64 * 1024), GetBytes(limit));
                continue;
            }

            Assert.Equal((long?)ShowcaseBookingLimits.ManageMaxBodyBytes, GetBytes(limit));
            Assert.True(GetBytes(limit) <= 64 * 1024, $"{action.Name}: the body of an anonymous call is small");
        }
    }

    [Fact]
    public void PublicSupplierBookingManagement_TheCodeAndTheAddressAreInTheBody_NeverInTheUrl()
    {
        var controllerRoute = typeof(PublicSupplierBookingManagementController).GetCustomAttribute<RouteAttribute>();

        Assert.Equal("api/public/supplier-bookings", controllerRoute?.Template);
        Assert.NotNull(typeof(PublicSupplierBookingManagementController).GetCustomAttribute<AllowAnonymousAttribute>());
        foreach (var action in PublicBookingManagementActions())
        {
            var verbs = action.GetCustomAttributes<HttpMethodAttribute>().ToList();
            var template = Assert.Single(verbs).Template ?? string.Empty;

            Assert.Equal(new[] { "POST" }, Assert.Single(verbs).HttpMethods);
            Assert.DoesNotContain("{", template);
            Assert.DoesNotContain(action.GetParameters(), p => p.GetCustomAttributes<FromQueryAttribute>().Any() || p.GetCustomAttributes<FromRouteAttribute>().Any());
            Assert.All(
                action.GetParameters().Where(p => p.ParameterType != typeof(CancellationToken)),
                p => Assert.NotEmpty(action.Name == PhotoUpload ? p.GetCustomAttributes<FromFormAttribute>() : p.GetCustomAttributes<FromBodyAttribute>()));
        }
    }

    [Fact]
    public void PublicSupplierBookingManagement_TheBodiesAreCountedByTheLimitPerAddress()
    {
        foreach (var action in PublicBookingManagementActions())
        {
            var body = Assert.Single(
                action.GetParameters(),
                p => p.GetCustomAttributes<FromBodyAttribute>().Any() || (action.Name == PhotoUpload && p.GetCustomAttributes<FromFormAttribute>().Any()));
            Assert.True(
                typeof(Casazen.Web.DTOs.IPerEmailRateLimitedRequest).IsAssignableFrom(body.ParameterType),
                $"{action.Name}: its body has to carry the address the limit counts");
        }
    }

    [Fact]
    public void PublicSupplierBookingManagement_TheFlagMakesThemAnswerLikeARouteThatDoesNotExist_BeforeAuthenticationAndBinding()
    {
        Assert.All(
            PublicBookingManagementActions(),
            action => Assert.NotEmpty(action.GetCustomAttributes<FeatureGateAttribute>(inherit: true)));
        Assert.Empty(typeof(PublicSupplierBookingManagementController).GetCustomAttributes<FeatureGateAttribute>(inherit: true));
    }

    [Fact]
    public void PublicSupplierBooking_EveryAnonymousAction_IsListedWithItsReason()
    {
        var anonymous = Actions()
            .Where(a => a.IsAnonymous && a.Key.StartsWith(nameof(PublicSupplierBookingController) + ".", StringComparison.Ordinal))
            .Select(a => a.Key)
            .Order()
            .ToList();

        Assert.Equal(PublicSupplierBooking.Keys.Order(), anonymous);
        Assert.All(PublicSupplierBooking, entry => Assert.True(entry.Value.Length >= 40, $"{entry.Key}: say why it is public"));
    }

    [Fact]
    public void PublicSupplierBooking_EveryAction_IsBehindTheFlag_RateLimited_AndBoundedInSize()
    {
        var registered = RateLimitingServiceCollectionExtensions.Policies.Select(p => p.Name).ToHashSet(StringComparer.Ordinal);

        Assert.Equal(PublicSupplierBooking.Count, PublicBookingActions().Count());
        foreach (var action in PublicBookingActions())
        {
            var gates = action.GetCustomAttributes<FeatureGateAttribute>(inherit: true).Select(g => g.Flag).ToList();
            Assert.Equal(new[] { FeatureFlags.SupplierShowcaseBooking }, gates);

            var policy = RateLimitPolicyOf(action);
            Assert.False(string.IsNullOrEmpty(policy), $"{action.Name} has no rate limit");
            Assert.Contains(policy!, registered);

            var limit = action.GetCustomAttribute<RequestSizeLimitAttribute>();
            Assert.NotNull(limit);
            Assert.True(GetBytes(limit) <= 64 * 1024, $"{action.Name}: the body of an anonymous call is small");
        }
    }

    [Fact]
    public void PublicSupplierBooking_TheCreateHasTheTightestLimitsOfThePublicSite_TheCheckUsesTheLookupOne()
    {
        var create = typeof(PublicSupplierBookingController).GetMethod(nameof(PublicSupplierBookingController.Create))!;
        var confirm = typeof(PublicSupplierBookingController).GetMethod(nameof(PublicSupplierBookingController.ConfirmEmail))!;

        Assert.Equal(RateLimitPolicies.PublicSupplierBookingCreate, RateLimitPolicyOf(create));
        Assert.Single(create.GetCustomAttributes<SupplierBookingEmailRateLimitAttribute>());
        Assert.Equal(RateLimitPolicies.PublicBookingLookup, RateLimitPolicyOf(confirm));
        Assert.Empty(confirm.GetCustomAttributes<SupplierBookingEmailRateLimitAttribute>());
    }

    [Fact]
    public void PublicSupplierBooking_TheRoutesAreUnderThePublicSuppliersPrefix_SoTheProxyAndTheRobotsRulesCoverThem()
    {
        var route = typeof(PublicSupplierBookingController).GetCustomAttribute<RouteAttribute>();

        Assert.Equal("api/public/suppliers/{slug}/bookings", route?.Template);
        Assert.NotNull(typeof(PublicSupplierBookingController).GetCustomAttribute<AllowAnonymousAttribute>());
    }

    [Fact]
    public void PublicSupplierInquiry_EveryAnonymousAction_IsListedWithItsReason()
    {
        var anonymous = Actions()
            .Where(a => a.IsAnonymous && a.Key.StartsWith(nameof(PublicSupplierInquiryController) + ".", StringComparison.Ordinal))
            .Select(a => a.Key)
            .Order()
            .ToList();

        Assert.Equal(PublicSupplierInquiry.Keys.Order(), anonymous);
        Assert.All(PublicSupplierInquiry, entry => Assert.True(entry.Value.Length >= 40, $"{entry.Key}: say why it is public"));
    }

    [Fact]
    public void PublicSupplierInquiry_EveryAction_IsBehindTheFlag_RateLimited_AndBoundedInSize()
    {
        var registered = RateLimitingServiceCollectionExtensions.Policies.Select(p => p.Name).ToHashSet(StringComparer.Ordinal);

        Assert.Equal(PublicSupplierInquiry.Count, PublicInquiryActions().Count());
        foreach (var action in PublicInquiryActions())
        {
            var gates = action.GetCustomAttributes<FeatureGateAttribute>(inherit: true).Select(g => g.Flag).ToList();
            Assert.Equal(new[] { FeatureFlags.SupplierShowcaseBooking }, gates);

            var policy = RateLimitPolicyOf(action);
            Assert.False(string.IsNullOrEmpty(policy), $"{action.Name} has no rate limit");
            Assert.Contains(policy!, registered);

            var limit = action.GetCustomAttribute<RequestSizeLimitAttribute>();
            Assert.NotNull(limit);
            Assert.True(GetBytes(limit) <= 64 * 1024, $"{action.Name}: the body of an anonymous call is small");
        }

        Assert.Empty(typeof(PublicSupplierInquiryController).GetCustomAttributes<FeatureGateAttribute>(inherit: true));
    }

    [Fact]
    public void PublicSupplierInquiry_TheCreateHasTheLimitsOfTheBooking_TheCheckUsesTheLookupOne_TheRoutesAreUnderThePublicSuppliersPrefix()
    {
        var create = typeof(PublicSupplierInquiryController).GetMethod(nameof(PublicSupplierInquiryController.Create))!;
        var confirm = typeof(PublicSupplierInquiryController).GetMethod(nameof(PublicSupplierInquiryController.ConfirmEmail))!;

        Assert.Equal(RateLimitPolicies.PublicSupplierBookingCreate, RateLimitPolicyOf(create));
        Assert.Single(create.GetCustomAttributes<SupplierBookingEmailRateLimitAttribute>());
        Assert.Equal(RateLimitPolicies.PublicBookingLookup, RateLimitPolicyOf(confirm));
        Assert.Empty(confirm.GetCustomAttributes<SupplierBookingEmailRateLimitAttribute>());

        var route = typeof(PublicSupplierInquiryController).GetCustomAttribute<RouteAttribute>();
        Assert.Equal("api/public/suppliers/{slug}/inquiries", route?.Template);
        Assert.NotNull(typeof(PublicSupplierInquiryController).GetCustomAttribute<AllowAnonymousAttribute>());
    }

    [Fact]
    public void PublicSupplierShowcase_EveryAnonymousAction_IsListedWithItsReason()
    {
        var anonymous = Actions()
            .Where(a => a.IsAnonymous && a.Key.StartsWith(nameof(PublicSupplierController) + ".", StringComparison.Ordinal))
            .Select(a => a.Key)
            .Order()
            .ToList();

        Assert.Equal(PublicSupplierShowcase.Keys.Order(), anonymous);
        Assert.All(PublicSupplierShowcase, entry => Assert.True(entry.Value.Length >= 40, $"{entry.Key}: say why it is public"));
    }

    [Fact]
    public void PublicSupplierShowcase_EveryAction_IsRateLimited_WithAPolicyOfTheRegistry()
    {
        var registered = RateLimitingServiceCollectionExtensions.Policies.Select(p => p.Name).ToHashSet(StringComparer.Ordinal);

        foreach (var (name, policy) in PublicSupplierActions().Select(m => (m.Name, Policy: RateLimitPolicyOf(m))))
        {
            Assert.False(string.IsNullOrEmpty(policy), $"{name} has no rate limit");
            Assert.Contains(policy!, registered);
        }
    }

    [Fact]
    public void PublicSupplierShowcase_TheSlotsAndTheEstimate_HaveALimitOfTheirOwn_TheReadsShareThePublicOne()
    {
        var policies = PublicSupplierActions().ToDictionary(m => m.Name, RateLimitPolicyOf);

        Assert.Equal(RateLimitPolicies.PublicSupplierSlots, policies[nameof(PublicSupplierController.GetSlots)]);
        Assert.Equal(RateLimitPolicies.PublicSupplierQuote, policies[nameof(PublicSupplierController.Quote)]);
        Assert.Equal(RateLimitPolicies.PublicRead, policies[nameof(PublicSupplierController.GetBySlug)]);
        Assert.Equal(RateLimitPolicies.PublicRead, policies[nameof(PublicSupplierController.ListServices)]);
        Assert.Equal(RateLimitPolicies.PublicRead, policies[nameof(PublicSupplierController.GetService)]);
    }

    [Fact]
    public void PublicSupplierShowcase_TheEndpointsOfSp09_AreBehindTheFlag_ThePageIsNot()
    {
        foreach (var action in PublicSupplierActions())
        {
            var gates = action.GetCustomAttributes<FeatureGateAttribute>(inherit: true).Select(g => g.Flag).ToList();
            if (action.Name is nameof(PublicSupplierController.GetBySlug) or nameof(PublicSupplierController.GetSite))
                Assert.Empty(gates);
            else
                Assert.Equal(new[] { FeatureFlags.SupplierShowcaseBooking }, gates);
        }

        Assert.Empty(typeof(PublicSupplierController).GetCustomAttributes<FeatureGateAttribute>(inherit: true));
    }

    [Fact]
    public void PublicSupplierShowcase_TheEstimateBody_HasASmallSizeLimit()
    {
        var limit = typeof(PublicSupplierController).GetMethod(nameof(PublicSupplierController.Quote))!
            .GetCustomAttribute<RequestSizeLimitAttribute>();

        Assert.NotNull(limit);
        Assert.Equal((long?)PublicShowcaseLimits.QuoteMaxBodyBytes, GetBytes(limit));
        Assert.True(PublicShowcaseLimits.QuoteMaxBodyBytes <= 16 * 1024);
    }

    [Fact]
    public void EveryAction_IsAnonymousOrHasAnAuthorizationDecision()
    {
        var undecided = Actions()
            .Where(a => !a.IsAnonymous && a.Policies.Count == 0)
            .Select(a => a.Key)
            .ToList();

        Assert.True(undecided.Count == 0,
            "Actions without [Authorize] nor [AllowAnonymous] (there is no fallback policy): " + string.Join(", ", undecided));
    }

    [Fact]
    public void EveryProtectedAction_HasAPolicyBeyondAuthenticated_OrIsAllowListed()
    {
        var authenticatedOnly = Actions()
            .Where(a => !a.IsAnonymous && a.Policies.Count > 0 && a.Policies.All(IsAuthenticatedOnly))
            .Select(a => a.Key)
            .ToHashSet();

        var missing = authenticatedOnly.Where(k => !AuthenticatedOnly.ContainsKey(k)).Order().ToList();
        Assert.True(missing.Count == 0,
            "Actions protected only by authentication: give them a context/role policy (CasazenPolicies) or add them, " +
            "with the reason, to AuthenticatedOnly: " + string.Join(", ", missing));

        var stale = AuthenticatedOnly.Keys.Where(k => !authenticatedOnly.Contains(k)).Order().ToList();
        Assert.True(stale.Count == 0, "Allow-list entries that no longer match an authentication-only action: " + string.Join(", ", stale));
    }

    [Fact]
    public void AllowList_EntriesHaveAReason()
    {
        Assert.All(AuthenticatedOnly, entry => Assert.False(string.IsNullOrWhiteSpace(entry.Value), entry.Key));
    }

    [Fact]
    public async Task EveryPolicyUsedByAnAction_IsRegistered()
    {
        var provider = BuildPolicyProvider();
        var used = Actions()
            .SelectMany(a => a.Policies)
            .Where(p => p is not null && !p.StartsWith(RolesPrefix, StringComparison.Ordinal))
            .Select(p => p!)
            .Distinct();

        foreach (var policy in used)
            Assert.True(await provider.GetPolicyAsync(policy) is not null, $"Policy '{policy}' is used but not registered.");
    }

    [Fact]
    public async Task EveryRegisteredPolicy_IsUsedByAnAction()
    {
        var provider = BuildPolicyProvider();
        var used = Actions().SelectMany(a => a.Policies).Where(p => p is not null).ToHashSet();

        if (used.Contains(CasazenPolicies.ApprovalQueueAccess))
            used.UnionWith(CasazenPolicies.ApprovalQueuePolicies);
        foreach (var policy in RegisteredPolicyNames())
        {
            Assert.True(await provider.GetPolicyAsync(policy) is not null, $"CasazenPolicies.{policy} is not registered.");
            Assert.True(
                used.Contains(policy) || RegisteredAheadOfTheirEndpoints.ContainsKey(policy),
                $"Policy '{policy}' is registered but no action uses it: use it or remove it.");
        }

        Assert.All(RegisteredAheadOfTheirEndpoints, entry => Assert.True(entry.Value.Length >= 40, $"{entry.Key}: say why it comes before its endpoints"));
    }

    [Fact]
    public async Task LegacyPolicies_AreNotRegistered()
    {
        var provider = BuildPolicyProvider();

        foreach (var legacy in new[] { "PropertyOwner", "PropertyManagerOrAdmin", "LongTermLandlord" })
            Assert.Null(await provider.GetPolicyAsync(legacy));
    }

    private const string RolesPrefix = "roles:";

    private static IEnumerable<MethodInfo> PublicSupplierActions() =>
        typeof(PublicSupplierController)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(m => !m.IsSpecialName && m.GetCustomAttributes(inherit: true).OfType<IActionHttpMethodProvider>().Any());

    private static string? RateLimitPolicyOf(MethodInfo action) =>
        (action.GetCustomAttribute<EnableRateLimitingAttribute>()
         ?? action.DeclaringType!.GetCustomAttribute<EnableRateLimitingAttribute>())?.PolicyName;

    private static long? GetBytes(RequestSizeLimitAttribute attribute) => ((IRequestSizeLimitMetadata)attribute).MaxRequestBodySize;

    private static bool IsAuthenticatedOnly(string? policy) =>
        policy is null || policy == CasazenPolicies.Authenticated;

    private static IAuthorizationPolicyProvider BuildPolicyProvider()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddCasazenAuthorization();
        return services.BuildServiceProvider().GetRequiredService<IAuthorizationPolicyProvider>();
    }

    private static IEnumerable<string> RegisteredPolicyNames() =>
        typeof(CasazenPolicies)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f is { IsLiteral: true, FieldType.Name: nameof(String) } && f.Name != nameof(CasazenPolicies.ContextPolicyPrefix))
            .Select(f => (string)f.GetRawConstantValue()!);

    private sealed record ActionInfo(string Key, bool IsAnonymous, IReadOnlyList<string?> Policies);

    private static IEnumerable<ActionInfo> Actions()
    {
        var controllers = typeof(PaymentsController).Assembly.GetTypes()
            .Where(t => typeof(ControllerBase).IsAssignableFrom(t) && t is { IsAbstract: false, IsPublic: true });

        foreach (var controller in controllers)
        {
            var controllerAttributes = controller.GetCustomAttributes(inherit: true);
            var controllerAnonymous = controllerAttributes.OfType<IAllowAnonymous>().Any();
            var controllerAuthorize = controllerAttributes.OfType<IAuthorizeData>().ToList();

            var actions = controller
                .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Where(m => !m.IsSpecialName && m.GetCustomAttribute<NonActionAttribute>() is null)
                .Where(m => m.GetCustomAttributes(inherit: true).OfType<IActionHttpMethodProvider>().Any());

            foreach (var action in actions)
            {
                var attributes = action.GetCustomAttributes(inherit: true);
                var authorize = controllerAuthorize.Concat(attributes.OfType<IAuthorizeData>()).ToList();
                var policies = authorize
                    .Select(a => a.Policy ?? (string.IsNullOrWhiteSpace(a.Roles) ? null : RolesPrefix + a.Roles))
                    .ToList();

                yield return new ActionInfo(
                    $"{controller.Name}.{action.Name}",
                    controllerAnonymous || attributes.OfType<IAllowAnonymous>().Any(),
                    policies);
            }
        }
    }
}
