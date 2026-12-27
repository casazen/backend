using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Core.Validation;
using Casazen.Infrastructure.Services;
using Casazen.Web.DTOs;
using Casazen.Web.DTOs.Compliance;
using Casazen.Web.DTOs.Fiscal;
using Casazen.Web.DTOs.Onboarding;

namespace Casazen.Web.Infrastructure;

/// <summary>Commercial catalog codes required by host actions. The normal permissions on the action still apply.</summary>
internal static class CommercialEndpointModules
{
    internal static IEnumerable<string> Required(string controller, string action, IDictionary<string, object?> args)
    {
        args.TryGetValue("request", out var request);
        args.TryGetValue("body", out var body);
        args.TryGetValue("view", out var view);
        args.TryGetValue("threadKey", out var threadKey);

        args.TryGetValue("input", out var input);
        var module = controller switch
        {
            "SiteConnections" when action == "Authorize" => SiteDomainAccessFilter.Module,
            "FiscalDocumentSdi" or "OwnerInvoiceSdi" => CommercialAddon.Sdi,
            "AskNavigation" or "AskPropertyDrafts" or "AskGuideDrafts" or "AskExtrasDrafts" or "PropertyListingText" => CommercialAddon.Ai,
            "MarketingStudio" when action is "Events" or "Generate" or "SuggestVoice" or "SuggestSegment" or "Refine" => CommercialAddon.Ai,
            "MarketingTemplates" when action == "Propose" => CommercialAddon.Ai,
            "MarketingGuestCategories" when action == "Suggest" => CommercialAddon.Ai,
            "FiscalDelegation" when action == "Put" => CommercialAddon.Sdi,
            "WorkspaceSdi" when action == "Activate" => CommercialAddon.Sdi,
            "SdiChannel" when action == "Put" => CommercialAddon.Sdi,
            "Ota" or "OtaIntegrations" or "Octorate" or "OctorateMapping" or "OctorateExistingInventory" or
            "BookingOctorateSync" or "OtaReviews" or "ListingPublish" or "ListingStatus" or "MarketplaceFunctions" or
            "MarketplaceActivations" or "MarketplaceActivationChanges" or "MarketplaceHealth" => "channels",
            "BookingReviews" when action == "Refresh" => "channels",
            "PropertyActivationServices" when action is "Select" or "Connections" => "channels",
            "PropertyActivationServices" when action == "RequestHelp" => "compliance",
            "PropertyActivationAccounts" when input is ActivationAccountInput account => ActivationModule(account.Service),
            "OnboardingIntegration" when action == "GetOverview" => "channels",
            "OnboardingPanelSteps" when body is StartPanelStepDto start => PanelModule(start.Kind),
            "HostMessages" when action == "ChannelStatus" => "channels",
            "MessageTemplates" when action == "Translate" => CommercialAddon.Ai,
            "MessageTemplates" when action == "ChannelTemplates" => "channels",
            "MessageThreads" when action == "Attachment" => "channels",
            "MessageThreads" => ThreadModule(threadKey as string),
            "Connect" or "OrgDomain" or "OrgSiteDocuments" or "OrgBranding" or "BookingReviewInvite" or "Reviews" or
            "BookingPaymentLink" => "direct-booking",
            "ManualBookings" when request is CreateManualBookingRequest { PaymentArrangement: HostPaymentArrangement.PaymentLink } => "direct-booking",
            "BookingApproval" when action != "Approve" => "direct-booking",
            "PropertySiteProfile" when action is not ("GetPhotos" or "PutPhotos") => "direct-booking",
            "Verification" or "BiometricSettings" or "BookingCheckInLink" or "PropertyDoorQr" or "AccessCode" or "CheckinQueue" => "identification",
            "CheckInWizard" when action != "MarkNoShow" => "identification",
            "Istat" or "Compliance" or "ComplianceAutopilot" or "ComplianceArchive" or "ComplianceConnectionHealth" or "PropertySender" or
            "OrgComplianceSender" or "PropertyIstatCredentials" or "PropertyIstatCoverage" or "Alloggiati" or
            "SwissCompliance" or "QuesturaCredentials" or "OctorateComplianceHandoff" or "TouristTaxSummary" or
            "StayTouristTax" or "TouristTaxReceivables" or "OnboardingBulkImport" or "ComoStayTour" or "Ross1000" or "DirectPortalRoutes" or
            "PropertyGuestRegistration" or "SwissNotification" => "compliance",
            "OnboardingBulk" when action == "Apply" => "compliance",
            "Booking" when action == "GetAlloggiatiStatus" => "compliance",
            "AssistantRules" or "AssistantDrafts" or "AssistantKnowledge" or "AssistantSituations" or "ReviewDrafts" or "GuestPortalAutoReplySettings" => CommercialAddon.Ai,
            "Routines" or "AgentOverview" or "AgentFlows" or "AgentRuns" or "AgentSettings" or "AgentMemory" or "AgentSuggestions" or "AgentReports" => CommercialAddon.Ai,
            "AgentWebhookTargets" or "AgentFlowWebhook" or "AgentNotices" or "AgentImprovements" or "AgentKnowledge" => CommercialAddon.Ai,
            "RevenueStrategy" => CommercialAddon.Ai,
            "ServiceRequests" when action == "List" && string.Equals(view as string, "supplier", StringComparison.OrdinalIgnoreCase) => null,
            "ServiceRequests" or "ServiceRequestSuppliers" or "ServiceRequestAssist" or "LongRentServiceRequests" or
            "HostServiceRequestDisputes" or "HostSupplierCatalog" or "TrustedSuppliers" or "PropertyCleaningSetup" or
            "InternalActivities" or "MarketplacePartners" or "LeaseMaintenanceRequests" or "ServiceRequestCleaningVat" or "HostGuestSupplierOrders" => "operations",
            "Suppliers" when action is "GetSupplier" or "GetSuppliers" => "operations",
            "Orgs" when action is "GetMyServiceRequestSettings" or "UpdateMyServiceRequestSettings" => "operations",
            "BookingLifecycle" when request is CompleteCheckoutWizardRequest { SupplierOrgId: not null } or
                CompleteCheckoutWizardRequest { CleaningChoice: CheckoutCleaningChoice.Request } or
                SaveCheckoutProgressRequest { SupplierOrgId: not null } or SaveCheckoutProgressRequest { CleaningChoice: CheckoutCleaningChoice.Request } => "operations",
            "BillingSetup" when request is SaveBillingSetupSectionRequest { AutoIssueGuestDocuments: true } => CommercialAddon.Fiscal,
            "FiscalDocumentSettings" when request is SaveFiscalDocumentSettingsRequest { Issuer.AutoIssueGuestDocuments: true } => CommercialAddon.Fiscal,
            "Fiscal" or
            "OctorateDocuments" or "LongRentFiscal" or "AccountantPackage" or "OwnerInvoices" or
            "OwnerIssuerProfiles" or "OwnerTaxDecisions" or "AgencyInvoices" or "SelfBilling" or
            "Withholding" or "InvoiceData" or "OwnerFiscalProfiles" => "fiscal",
            "PricingAdapter" or "PropertyPriceSuggestion" => CommercialAddon.Pricing,
            "PropertyListingData" when action is "GetStayDiscounts" or "PutStayDiscounts" => CommercialAddon.Pricing,
            "Reports" or "ReportSuiteRevenue" or "ReportSuiteOccupancy" or "ReportSuiteChannels" or "CollectionsReports" or "ChannelCostsReports" or "OwnerReports" => "revenue",
            "ReportSuiteMoney" => "revenue",
            "ReportSuiteFiles" when action == "MarginsFile" => "revenue",
            "MarketingImport" or "Crm" or "CrmContacts" or "Campaigns" or "PropertyWelcomeLinks" => "crm",
            _ => null,
        };
        if (module is not null) yield return module;
        if (controller == "BiometricSettings")
            yield return CommercialAddon.Ai;
        // These helpers also require the underlying pricing or operations module.
        if (controller is "PropertyPriceSuggestion" or "ServiceRequestAssist" ||
            controller == "ServiceRequests" && action == "MatchSupplier")
            yield return CommercialAddon.Ai;
        if (controller == "AssistantDrafts" && ThreadModule(threadKey as string) is { } assistantSource)
            yield return assistantSource;
        if (controller == "ReviewDrafts" && args.TryGetValue("reviewKey", out var review) && ThreadModule(review as string) is { } source)
            yield return source;

        if (controller is ("OnboardingPlan" or "OnboardingIntegration") && args.TryGetValue("key", out var keyValue) &&
            OnboardingPartCatalog.TryParse(keyValue as string, out var part) && PartModule(part) is { } partModule)
            yield return partModule;

        if (controller == "OnboardingAssist" && body is CreateAssistRequestDto assist &&
            OnboardingPartCatalog.TryParse(assist.Part, out var assistPart) && PartModule(assistPart) is { } assistModule)
            yield return assistModule;

        if (controller is ("OnboardingActivation" or "OnboardingFlows") &&
            args.TryGetValue("flow", out var flow) && FlowModule(flow as string) is { } single)
            yield return single;
        if (controller == "OnboardingBulk" && body is BulkActivateRequestDto selection)
        {
            foreach (var name in selection.Flows ?? [])
                if (FlowModule(name) is { } required) yield return required;
        }
    }

    internal static string PanelModule(PanelStepKind kind) =>
        kind == PanelStepKind.ChannelAccess ? "channels" : "compliance";

    internal static string ActivationModule(string? service) =>
        service?.StartsWith("ota:", StringComparison.Ordinal) == true ? "channels" : "compliance";

    private static string? ThreadModule(string? raw) =>
        MessageThreadKey.TryParse(raw, out var key) ? CommercialModuleAccess.ThreadModule(key.Source) : null;

    internal static IEnumerable<string> ApprovalModules(string? type, string? threadKey)
    {
        if (ApprovalModule(type) is { } module) yield return module;
        if (type is (ApprovalItemTypes.MessageDraft or ApprovalItemTypes.ReviewReply) && ThreadModule(threadKey) is { } source)
            yield return source;
    }

    private static string? ApprovalModule(string? type) => type switch
    {
        ApprovalItemTypes.MessageDraft or ApprovalItemTypes.ReviewReply => CommercialAddon.Ai,
        ApprovalItemTypes.Campaign => "crm",
        ApprovalItemTypes.Routine or ApprovalItemTypes.AiText or ApprovalItemTypes.AgentAction => CommercialAddon.Ai,
        _ => null,
    };

    private static string? PartModule(OnboardingPartKey part) => part switch
    {
        OnboardingPartKey.OctorateConnection or OnboardingPartKey.Channels or OnboardingPartKey.Listings => "channels",
        OnboardingPartKey.PricesRules => CommercialAddon.Pricing,
        OnboardingPartKey.Compliance => "compliance",
        OnboardingPartKey.Identification => "identification",
        OnboardingPartKey.MessagesAi => CommercialAddon.Ai,
        OnboardingPartKey.Partners => "operations",
        _ => null,
    };

    private static string? FlowModule(string? name) => EnumNames.TryParseDefined<OnboardingFlow>(name, out var flow) ? flow switch
    {
        OnboardingFlow.Listings or OnboardingFlow.Bookings or OnboardingFlow.Messages => "channels",
        OnboardingFlow.CheckInCompliance => "compliance",
        OnboardingFlow.Documents => "fiscal",
        OnboardingFlow.Reports => "revenue",
        _ => null,
    } : null;
}
