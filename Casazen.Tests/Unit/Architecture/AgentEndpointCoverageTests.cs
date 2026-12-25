using System.Reflection;
using System.Security.Cryptography;
using System.Text;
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
        ["ServiceRequestsController.AcceptProposal"] = "supplier.accept_offer",
        ["ServiceRequestsController.AcceptQuote"] = "supplier.accept_offer",
        ["ServiceRequestsController.RejectProposal"] = "supplier.decline_offer",
        ["ServiceRequestsController.RejectQuote"] = "supplier.decline_offer",
        ["ServiceRequestsController.Remind"] = "supplier.remind",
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
            "AgentSettingsController.*", "AgentSuggestionsController.*", "AgentTemplatesController.*", "RoutinesController.*",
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
    private const int WaitingAtMost = 497;

    private static readonly IReadOnlyDictionary<string, string?> Endpoints = Read();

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
    }

    private static bool IsClassified(string endpoint) => Tools.ContainsKey(endpoint) || IsLeftOut(endpoint);

    private static bool IsLeftOut(string endpoint) => LeftOut.Any(group => group.Endpoints.Any(pattern => Matches(pattern, endpoint)));

    private static bool Matches(string pattern, string endpoint) =>
        pattern.EndsWith(".*", StringComparison.Ordinal) ? endpoint.StartsWith(pattern[..^1], StringComparison.Ordinal) : pattern == endpoint;

    private static Dictionary<string, string?> Read()
    {
        var endpoints = new SortedDictionary<string, string?>(StringComparer.Ordinal);
        foreach (var controller in typeof(Program).Assembly.GetTypes().Where(type => typeof(ControllerBase).IsAssignableFrom(type) && !type.IsAbstract))
        {
            foreach (var action in controller.GetMethods(BindingFlags.Instance | BindingFlags.Public))
            {
                var writes = action.GetCustomAttributes<HttpMethodAttribute>(inherit: true).SelectMany(attribute => attribute.HttpMethods).Any(method => method is not ("GET" or "HEAD" or "OPTIONS"));
                if (writes)
                    endpoints[$"{controller.Name}.{action.Name}"] = AudienceOf(controller, action);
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
}
