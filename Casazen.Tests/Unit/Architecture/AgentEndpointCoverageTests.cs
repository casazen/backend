using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Authorization;
using Casazen.Core.Services;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Tests.Unit.Agents;
using Casazen.Web.Authorization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Xunit;

namespace Casazen.Tests.Unit.Architecture;

// Whatever a person of the workspace can do from a screen, an agent can do through a tool, or somebody wrote here why not. An endpoint added tomorrow makes this test fail until
// it is in one of the two lists.
public class AgentEndpointCoverageTests
{
    // What an agent does through a tool: the endpoint and the tool that calls the same domain service.
    private static readonly Dictionary<string, string> Tools = new(StringComparer.Ordinal)
    {
        ["BookingCleaningController.Assign"] = "supplier.request",
        ["BookingCleaningScheduleController.Cancel"] = "supplier.replace",
        ["BookingCleaningScheduleController.Move"] = "cleaning.move",
        ["BookingGuestContactController.StartConversation"] = "guests.send_house_notice",
        ["BookingMessagesController.Reply"] = "guests.reply",
        ["CalendarChangesController.Apply"] = "pricing.apply",
        ["CalendarChangesController.Preview"] = "pricing.propose",
        ["GuestHouseGuideController.Put"] = "guide.save_section",
        ["ListingPublishController.Publish"] = "properties.publish",
        ["ManualBookingsController.Create"] = "bookings.create",
        ["OctorateExistingInventoryController.SetIntents"] = "properties.publish",
        ["PricingAdapterController.ApplySuggestions"] = "pricing.apply",
        ["PropertiesController.Create"] = "properties.create",
        ["PropertiesController.Update"] = "properties.update",
        ["PropertiesController.UpdateCin"] = "properties.set_cin",
        ["PropertyListingDataController.PutRooms"] = "properties.update",
        ["PropertyListingDataController.PutStayDiscounts"] = "pricing.set_stay_discounts",
        ["ServiceRequestsController.AcceptProposal"] = "supplier.accept_offer",
        ["ServiceRequestsController.AcceptQuote"] = "supplier.accept_offer",
        ["ServiceRequestsController.RejectProposal"] = "supplier.decline_offer",
        ["ServiceRequestsController.RejectQuote"] = "supplier.decline_offer",
        ["ServiceRequestsController.Remind"] = "supplier.remind",
        ["MarketingTemplatesController.Apply"] = "marketing.prepare_campaign",
        ["MarketingStudioController.Draft"] = "marketing.prepare_campaign",
        ["CampaignsController.SubmitForApproval"] = "marketing.prepare_campaign",
    };

    // Where a tool does not ask what the policy of its endpoint asks, and why that is right. A tool that asks less than its screen does not go here: it gets the permission of the screen.
    private static readonly Dictionary<string, string> OtherPermission = new(StringComparer.Ordinal)
    {
        ["CalendarChangesController.Preview"] = "pricing.propose writes nothing and shows prices that property.read already opens: pricing.apply, which writes them, asks property.write.",
        ["OctorateExistingInventoryController.SetIntents"] = "A tool asks one permission and properties.publish asks the one of its other endpoint: no role writes a house without writing its channels.",
    };

    // Where a tool does not belong to the plan module of its endpoint, and why that is right. A tool whose screen needs a module the plan may lack does not go here: it gets the module.
    private static readonly Dictionary<string, string> OtherModule = new(StringComparer.Ordinal)
    {
        ["PricingAdapterController.ApplySuggestions"] = "The module sells the suggested prices and pricing.apply never reads them: it writes the prices somebody chose, as the calendar does in every plan.",
        ["MarketingTemplatesController.Apply"] = "What the tool prepares is a campaign, and the campaigns are sold with the CRM: it asks for more than the page of the templates, never for less.",
        ["MarketingStudioController.Draft"] = "What the tool prepares is a campaign, and the campaigns are sold with the CRM: it asks for more than the page of the contents, never for less.",
    };

    // Who may call an endpoint already says that it is not the work of the agents of a workspace.
    private static readonly Dictionary<string, string> OtherAudiences = new(StringComparer.Ordinal)
    {
        [CasazenPolicies.AdminOnly] = "The staff of the platform: an agent works for one organization and never for CasaZen.",
        [CasazenPolicies.Supplier] = "The supplier answers and works for its own company: an agent of the host cannot say yes in its place.",
        [CasazenPolicies.GuestSession] = "The guest decides and signs for themselves.",
        [CasazenPolicies.GuestAccount] = "The guest decides and signs for themselves.",
        [CasazenPolicies.TenantAccount] = "The tenant decides and pays for themselves.",
        [CasazenPolicies.OwnerPortal] = "The owner of the house decides for themselves.",
        [CasazenPolicies.SiteConnection] = "Another system calls it, with its own token.",
    };

    private const string Anonymous = "Public pages, webhooks and links with their own secret: nobody is signed in, so there is no organization to work for.";

    // «Controller.*» leaves out a whole controller, also the endpoints it will get: only where the reason holds for all of them.
    private static readonly (string Reason, string[] Endpoints)[] LeftOut =
    [
        ("It moves money, charges a card or changes what the organization pays: a person decides, and no tool pays.",
        [
            "AddonUsageController.*", "BillingController.*", "BookingWorkspaceController.CollectCharge", "CommercialAddonsController.*", "ConcordatoFacileController.CreateCheckout",
            "ConnectController.*", "LongRentServiceRequestsController.ConfirmFinalAmount", "LongRentServiceRequestsController.ConfirmOk",
            "LongRentServiceRequestsController.CreatePaymentSession", "LongRentServiceRequestsController.MarkPaid", "LongRentServiceRequestsController.SetPayer",
            "LeaseMaintenanceRequestsController.Pay", "LeasesController.CreateOpenapiRegistrationCheckout", "OrgBankLinkController.*", "OrgsController.UpdateMyPlan",
            "OwnerPayoutsController.*", "PaymentRecoveryController.Charge", "PaymentVoidController.*", "PaymentsController.Refund", "ServiceRequestsController.ConfirmFinalAmount",
            "ServiceRequestsController.ConfirmOk", "ServiceRequestsController.CreatePaymentSession", "ServiceRequestsController.MarkPaid", "ServiceRequestsController.SetPayer",
            "SubscriptionPaymentController.*", "WireTransferController.*", "WorkspaceSdiModuleController.*",
        ]),
        ("It declares something to an authority or issues a document that cannot be taken back: a person answers for it.",
        [
            "AgencyInvoicesController.*", "AlloggiatiController.*", "FiscalDocumentSdiController.*", "FiscalDocumentsController.CreditNote", "FiscalDocumentsController.Issue",
            "FiscalDocumentsController.IssueBatch", "LeasesController.DeclareDeliveryDate", "LeasesController.DeclareManualRegistration", "LeasesController.DeclareOfflineSignature",
            "LeasesController.DeclareStipula", "LeasesController.InitiateSigning", "LeasesController.MarkImuNotificationSent", "LeasesController.MarkQuesturaCommunicationDone",
            "LeasesController.TriggerRegistration", "OwnerInvoiceSdiController.*", "OwnerInvoicesController.CreditNote", "OwnerInvoicesController.Issue", "Ross1000Controller.Send",
            "SelfBillingController.*", "SwissComplianceController.*", "SwissNotificationController.*", "WithholdingController.*",
        ]),
        ("It looks at faces and documents or decides who a guest is: the law wants a person.",
        [
            "BiometricSettingsController.*", "CheckInWizardController.*", "VerificationController.*",
        ]),
        ("Passwords, codes, keys and who can enter: an agent never reads them and never gives them out.",
        [
            "AccessCodeController.*", "AgentFlowWebhookController.*", "AgentMcpController.*", "AgentPortalsController.*", "AgentWebhookTargetsController.*",
            "GuestPortalAccessFieldsController.*", "HostInvitationsController.*", "OrgAccessRequestsController.*", "OrgDomainController.*",
            "OrgInvitationsController.*", "OrgMembersController.*", "OwnerInvitationBatchController.*", "OwnerInvitationsController.*", "PropertyAccessFieldsController.*",
            "PropertyActivationAccountsController.*", "PropertyDoorQrController.*", "PropertyIstatCredentialsController.*", "PropertySenderController.*", "QuesturaCredentialsController.*",
            "SiteConnectionsController.*", "WhatsAppNumberSettingsController.*", "WorkspaceSdiController.*",
        ]),
        ("The yes of a person: an agent that could give it would approve itself.",
        [
            "AgentImprovementsController.*", "ApprovalQueueController.*", "BookingApprovalController.*", "GdprController.*", "GuestExtraRequestsController.*", "HostStayChangeController.*",
        ]),
        ("The guest asks for other dates and says yes to an offer in their own portal: an agent makes the offer with stays.offer_change and never answers it.",
        [
            "GuestStayChangeController.*",
        ]),
        ("The rules the agents work under: an agent never changes its own.",
        [
            "AgentFlowsController.*", "AgentMemoryController.*", "AgentRequestsController.*", "AgentRunsController.*",
            "AgentSettingsController.*", "AgentSuggestionsController.*", "AgentTemplatesController.*", "RevenueStrategyController.*", "RoutinesController.*",
        ]),
        ("It belongs to the person who is signed in: their account, their devices, what they accepted.",
        [
            "AgentNoticesController.*", "AuthController.*", "DevicesController.*", "HostInviteLinksController.*", "MeController.*", "MeNotificationPreferencesController.*", "MeNotificationsController.*",
            "OrgInvitationAcceptanceController.*", "OwnerContactAcceptanceController.*", "OwnerInvitationAcceptanceController.*", "UsersController.*", "WizardDraftsController.*",
        ]),
        ("The AI writes a draft on a screen for a person: nothing happens until they use it, and an agent writes its own.",
        [
            "AskExtrasDraftsController.*", "AskGuideDraftsController.*", "AskNavigationController.*", "AskPropertyDraftsController.*", "AssistantDraftsController.*",
            "PropertyListingTextController.*", "ReviewDraftsController.*", "ServiceRequestAssistController.*",
        ]),
        ("The first steps of a new organization: a person does them once, with somebody next to them.",
        [
            "DesignPartnerController.*", "OnboardingActivationController.*", "OnboardingAssistController.*", "OnboardingBulkController.*", "OnboardingBulkImportController.*",
            "OnboardingIntegrationController.*", "OnboardingPanelStepsController.*", "OnboardingPlanController.*",
        ]),
    ];

    // How many endpoints still wait for a tool or for a reason. It only goes down: lower it when a tool takes one of them.
    private const int WaitingAtMost = 441;

    private static readonly IReadOnlyDictionary<string, string?> Endpoints = Read(AudienceOf);

    private static readonly IReadOnlyDictionary<string, string?> Policies = Read(PolicyOf);

    // The filter of the screens is not public: read as it is, so that the modules here are the ones a request meets.
    private static readonly MethodInfo RequiredModules =
        typeof(Program).Assembly.GetType("Casazen.Web.Infrastructure.CommercialEndpointModules", throwOnError: true)!.GetMethod("Required", BindingFlags.Static | BindingFlags.NonPublic)!;

    [Fact]
    public void EveryEndpointThatWrites_HasAToolOrAReason()
    {
        var known = AgentEndpointBaseline.Endpoints.ToHashSet(StringComparer.Ordinal);
        var missing = Endpoints.Where(endpoint => endpoint.Value is null && !IsClassified(endpoint.Key) && !known.Contains(endpoint.Key)).Select(endpoint => endpoint.Key).ToList();

        Assert.True(
            missing.Count == 0,
            $"{missing.Count} endpoints can write and no agent knows about them. Name the tool that does the same in {nameof(Tools)}, or say in {nameof(LeftOut)} why no agent should:\n{AgentEndpointBaseline.Format(missing)}");
    }

    // The list of the day the agents were born is closed: a name added to it would be an endpoint nobody thought about.
    [Fact]
    public void Baseline_NeverGrows()
    {
        var fingerprint = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(AgentEndpointBaseline.Format(AgentEndpointBaseline.Endpoints))));
        var waiting = AgentEndpointBaseline.Endpoints.Count(endpoint => Endpoints.TryGetValue(endpoint, out var audience) && audience is null && !IsClassified(endpoint));

        Assert.Equal(AgentEndpointBaseline.Fingerprint, fingerprint);
        Assert.True(waiting <= WaitingAtMost, $"{waiting} endpoints wait for a tool, they were {WaitingAtMost}: one that had a tool or a reason lost it.");
    }

    [Fact]
    public void Tools_AreInTheCatalog_AndTheirEndpointsExist()
    {
        var catalog = AgentParts.Tools.Select(tool => tool.Name).ToHashSet(StringComparer.Ordinal);

        Assert.DoesNotContain(Tools.Values, tool => !catalog.Contains(tool));
        Assert.DoesNotContain(Tools.Keys, endpoint => !Endpoints.ContainsKey(endpoint));
    }

    // A run works with the permissions of the owner of its flow and a member answers its questions with the permission of the tool: a tool that asked less than its screen would
    // let them do through a flow what the screen refuses.
    [Fact]
    public void Tools_AskThePermissionOfTheirEndpoint_OrSayWhyNot()
    {
        var different = Tools.Where(pair => !AsksTheSame(pair.Key, pair.Value)).Select(pair => pair.Key).ToList();
        var unexplained = different.Except(OtherPermission.Keys, StringComparer.Ordinal).Select(endpoint => $"{endpoint} asks {Policies[endpoint]}, {Tools[endpoint]} asks {PermissionsOf(Tools[endpoint])}").ToList();
        var stale = OtherPermission.Keys.Except(different, StringComparer.Ordinal).ToList();

        Assert.True(
            unexplained.Count == 0,
            $"Give the tool the permission of its screen, or say in {nameof(OtherPermission)} why another one is right:\n{string.Join('\n', unexplained)}");
        Assert.True(stale.Count == 0, "The tool and its endpoint ask the same now: " + string.Join(", ", stale));
        Assert.All(OtherPermission.Values, reason => Assert.True(reason.Length > 40));
    }

    // The runner and the Builder open a tool to the plans that have its module: a tool without the module of its screen would give through a flow what the plan does not include.
    [Fact]
    public void Tools_BelongToThePlanModuleOfTheirEndpoint_OrSayWhyNot()
    {
        var different = Tools.Where(pair => AgentParts.Modules.Any(tool => tool.Tool == pair.Value && (tool.Module ?? string.Empty) != ModuleOf(pair.Key))).Select(pair => pair.Key).ToList();
        var unexplained = different.Except(OtherModule.Keys, StringComparer.Ordinal).Select(endpoint => $"{endpoint} needs «{ModuleOf(endpoint)}», {Tools[endpoint]} does not").ToList();
        var stale = OtherModule.Keys.Except(different, StringComparer.Ordinal).ToList();

        Assert.True(
            unexplained.Count == 0,
            $"Give the tool the module of its screen ({nameof(IAgentToolModule)}), or say in {nameof(OtherModule)} why it needs none:\n{string.Join('\n', unexplained)}");
        Assert.True(stale.Count == 0, "The tool and its endpoint need the same module now: " + string.Join(", ", stale));
        Assert.All(OtherModule.Values, reason => Assert.True(reason.Length > 40));
    }

    // What lets properties.publish ask property.write alone.
    [Fact]
    public void Roles_ThatWriteAHouse_WriteItsChannels()
    {
        var roles = OrgRoleCatalog.SeededRoles.Select(role => (role.ContextKey, role.RoleKey, role.Permissions))
            .Concat(ContextAccessBootstrap.BuildFallbackAccess(["PropertyOwner"]).Select(role => (role.ContextKey, role.RoleKey, role.Permissions)))
            .Where(role => role.ContextKey == OrgRoleCatalog.ShortRent && role.Permissions.Contains("property.write"))
            .ToList();

        Assert.True(roles.Count >= 2, "The roles that write a house were not found.");
        Assert.DoesNotContain(roles, role => !role.Permissions.Contains("ota.write"));
    }

    [Fact]
    public void Reasons_AreForEndpointsThatExist_AndForNoTool()
    {
        var stale = LeftOut.SelectMany(group => group.Endpoints).Where(pattern => !Endpoints.Keys.Any(endpoint => Matches(pattern, endpoint))).ToList();
        var twice = LeftOut.SelectMany(group => group.Endpoints).GroupBy(pattern => pattern, StringComparer.Ordinal).Where(group => group.Count() > 1).Select(group => group.Key).ToList();

        Assert.True(stale.Count == 0, "No such endpoint any more: " + string.Join(", ", stale));
        Assert.True(twice.Count == 0, "Written twice: " + string.Join(", ", twice));
        Assert.DoesNotContain(Tools.Keys, IsLeftOut);
        Assert.All(LeftOut, group => Assert.True(group.Reason.Length > 40));
    }

    // The scan finds what it looks for: a filter that stopped matching would make every other test here pass on nothing.
    [Fact]
    public void Scan_SeesTheWholeApplication()
    {
        Assert.True(Endpoints.Count > 900, $"Only {Endpoints.Count} endpoints that write were found.");
        Assert.Null(Endpoints["BookingsController.Create"]);
        Assert.Equal(OtherAudiences[CasazenPolicies.AdminOnly], Endpoints["AdminDemoController.Reset"]);
        Assert.Equal(OtherAudiences[CasazenPolicies.Supplier], Endpoints["ServiceRequestsController.Take"]);
        Assert.Equal(CasazenPolicies.PropertyWrite, Policies["ServiceRequestsController.AcceptQuote"]);
        Assert.Equal(CasazenPolicies.ServiceRequestWrite, Policies["BookingCleaningController.Assign"]);
        Assert.Equal("operations", ModuleOf("ServiceRequestsController.Remind"));
        Assert.Equal(string.Empty, ModuleOf("BookingCleaningController.Assign"));
    }

    private static bool IsClassified(string endpoint) => Tools.ContainsKey(endpoint) || IsLeftOut(endpoint);

    private static bool IsLeftOut(string endpoint) => LeftOut.Any(group => group.Endpoints.Any(pattern => Matches(pattern, endpoint)));

    private static bool Matches(string pattern, string endpoint) =>
        pattern.EndsWith(".*", StringComparison.Ordinal) ? endpoint.StartsWith(pattern[..^1], StringComparison.Ordinal) : pattern == endpoint;

    // The same permission, in an area the policy opens: a permission counts only in its own area.
    private static bool AsksTheSame(string endpoint, string tool)
    {
        if (Policies[endpoint] is not { } policy || !policy.StartsWith(CasazenPolicies.ContextPolicyPrefix, StringComparison.Ordinal))
            return false;

        var (areas, permission) = CasazenPolicies.ParseContextPolicy(policy);
        return AgentParts.Tools.Where(descriptor => descriptor.Name == tool)
            .All(descriptor => AgentAccess.ContextsOf(descriptor.Permission).All(asked => asked.Permission == permission && areas.Contains(asked.Context)));
    }

    // What the plan must include to call the endpoint whatever is sent to it, besides the AI module every flow needs.
    private static string ModuleOf(string endpoint)
    {
        var dot = endpoint.IndexOf('.', StringComparison.Ordinal);
        var required = (IEnumerable<string>)RequiredModules.Invoke(null, [endpoint[..dot][..^"Controller".Length], endpoint[(dot + 1)..], new Dictionary<string, object?>()])!;
        return string.Join(" + ", required.Where(module => module != CommercialAddon.Ai).Order(StringComparer.Ordinal));
    }

    private static string PermissionsOf(string tool) => string.Join(" / ", AgentParts.Tools.Where(descriptor => descriptor.Name == tool).Select(descriptor => descriptor.Permission).Distinct());

    private static Dictionary<string, string?> Read(Func<Type, MethodInfo, string?> what)
    {
        var endpoints = new SortedDictionary<string, string?>(StringComparer.Ordinal);
        foreach (var controller in typeof(Program).Assembly.GetTypes().Where(type => typeof(ControllerBase).IsAssignableFrom(type) && !type.IsAbstract))
        {
            foreach (var action in controller.GetMethods(BindingFlags.Instance | BindingFlags.Public))
            {
                var writes = action.GetCustomAttributes<HttpMethodAttribute>(inherit: true).SelectMany(attribute => attribute.HttpMethods).Any(method => method is not ("GET" or "HEAD" or "OPTIONS"));
                if (writes)
                    endpoints[$"{controller.Name}.{action.Name}"] = what(controller, action);
            }
        }

        return new(endpoints, StringComparer.Ordinal);
    }

    private static string? AudienceOf(Type controller, MethodInfo action)
    {
        if (action.IsDefined(typeof(AllowAnonymousAttribute), inherit: true) || controller.IsDefined(typeof(AllowAnonymousAttribute), inherit: true))
            return Anonymous;

        return action.GetCustomAttributes<AuthorizeAttribute>(inherit: true)
            .Concat(controller.GetCustomAttributes<AuthorizeAttribute>(inherit: true))
            .Select(attribute => attribute.Policy is { } policy ? OtherAudiences.GetValueOrDefault(policy) : null)
            .FirstOrDefault(reason => reason is not null);
    }

    // Both attributes hold: the one of the action is the one written for it.
    private static string? PolicyOf(Type controller, MethodInfo action) =>
        action.GetCustomAttributes<AuthorizeAttribute>(inherit: true)
            .Concat(controller.GetCustomAttributes<AuthorizeAttribute>(inherit: true))
            .Select(attribute => attribute.Policy)
            .FirstOrDefault(policy => policy is not null);
}
