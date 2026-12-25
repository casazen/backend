namespace Casazen.Tests.Unit.Architecture;

/// <summary>The endpoints that could write when the agents arrived and that no tool did yet. This list is closed: an endpoint leaves it by getting a tool or a reason in <see cref="AgentEndpointCoverageTests"/>.</summary>
internal static class AgentEndpointBaseline
{
    public const string Fingerprint = "7bb5baff786446c9859585612af74e1069dd9c0b00b974e0c7c1f4d83123778a";

    private const string Text = """
        AccountantPackageController: SaveSettings, Send
        ActivitiesController: Close
        AdminDemoController: AddVerificationToReview, ApplyCompliance, Reset, SetEnabled
        AdminGuestSupplierOrdersController: ClaimCase, CloseCaseReview
        AlertsController: Dismiss, Remind
        AssistantKnowledgeController: CreateForOrganization, CreateForProperty, DeleteForOrganization, DeleteForProperty, ResolveConflict, UpdateForOrganization, UpdateForProperty
        AssistantRulesController: DeleteForProperty, Save, SaveForProperty
        AssistantSituationsController: DeleteForProperty, SaveForOrganization, SaveForProperty
        BillingSetupController: PutAccountHolders, PutChannels, PutPortalComuni, PutSection
        BookingCancellationController: Cancel, SendGuestCancelLink
        BookingCheckInLinkController: CreateCheckInLink, RemindCheckIn, ResendCheckInLink
        BookingCleaningScheduleController: PlanOwn
        BookingFlowSettingsController: Put
        BookingLabelsController: Create, Delete, PutForBooking, Update
        BookingLifecycleController: CheckIn, CheckOut, CompleteCheckoutWizard, ConfirmPropertyReady, Quote, QuoteEdit, SaveCheckoutProgress, StartCheckoutWizard, Update
        BookingMessagesController: MarkRead, Reply
        BookingMoveController: Move
        BookingOctorateSyncController: Retry
        BookingPaymentLinkController: Create, Remind
        BookingReviewInviteController: Send
        BookingReviewsController: Refresh
        BookingSpecialRequestsController: MarkHandled
        BookingWorkspaceController: AddCharge, CreateNote, DeleteNote, RemoveCharge, ShareChargeLink, UpdateNote
        BookingsController: Create
        CalendarChangesController: Apply, Preview, Retry
        CampaignsController: Approve, CreateCampaign, CreateSegment, Delete, DeleteSegment, Duplicate, PreviewCondition, RequestConfirmations, Reschedule, ReturnToDraft, ScheduleCampaign, SendNow, SendTest, SubmitForApproval, Unschedule, UpdateSegment, UpdateText, Withdraw
        ChannelCommissionRulesController: Put
        ComplianceArchiveController: Upload
        ComplianceAutopilotController: Run
        ConcordatoFacileController: AcceptPrivacy, ConsumeGift, GenerateLink, Sync
        CondominiumImportsController: Confirm, Stage, VerifyProperty
        CondominiumsController: ConfirmBudget, ConfirmFinal, ConfirmProposal, Create, CreatePeriod, Import, LinkProperty, MarkManualPayment, ReadInstallments, ReadStatement, RecordPayment, RecordPriorBalance, SetupProperty
        CrmContactsController: SendConfirmation
        CrmController: DismissMergeCandidate, MergeProfiles, SearchGuests, SetTags
        CrmImportedContactsController: SendConfirmations
        DirectPortalRoutesController: Activate
        FiscalAddonController: ActivateHost
        FiscalController: AssignRegime, PutTaxProfile, SetTaxpayer, Simulate
        FiscalDelegationController: Put
        FiscalDocumentSettingsController: PutSettings
        FiscalDocumentsController: CreateDraft, Discard, Refresh, SendEmail
        GuestHostExtrasController: ChangeStatus, Save, Translate
        GuestHouseGuideController: Put, PutContent
        GuestPortalAutoReplySettingsController: Set
        GuestPortalCancellationController: Cancel
        GuestPortalChatController: Send
        GuestPortalDocumentsController: SaveInvoiceData
        GuestPortalLinkController: GetOrCreate, Regenerate, Resend, Revoke
        GuestPortalMarketingController: Put, Resend
        GuestPortalPaymentsController: Prepare
        GuestPortalRequestsController: RequestCorrection, RequestPrivacy
        GuestPortalReviewController: Submit
        GuestPortalSetupController: Save, Suggest
        GuestPortalStayController: AccessCode, SetArrival
        GuestPortalSupplierOrdersController: AuthorizeOrder, Checkout, Create, Dispute, Reconcile, RequestCaseReview, UploadCasePhoto
        GuestStayChangeController: Quote, RequestChange
        GuestsController: Create, Delete, Search, Update
        HostAutomationsController: Preview, Run, Save
        HostGuestSupplierOrdersController: Configure, Invite, Resolve
        IndexNowController: NotifyUrls
        InternalActivitiesController: CreateActivity, UpdateStatus
        InvoiceDataController: Put
        LeaseCondominiumSettlementsController: Calculate, Confirm, Post
        LeaseDraftsController: ConfirmReview, Create, Delete, Import, MarkSent, ProposeExpense, ReopenReview, RevokeSent, Save
        LeaseMaintenanceRequestsController: Create, Decide
        LeaseOperationsController: AggiornamentoIstat, CalculateDepositReturn, CalculateIstat, ConfermaEsigenza, Disdetta, MarkSent, OpzioneCedolare, PresaAttoRecesso, RecordDepositReturn, RestituzioneCauzione, Riconsegna, Rinnovo
        LeaseRentController: Configure, ConfirmCondominiumTerms, Disable, MarkPaid, SendPaymentRequest
        LeaseTermController: RecordNotice, RecordRenewal, RecordWithdrawal, RemoveNotice, Terminate
        LeasesController: Create, CreateCfDraft, DeleteDocument, EvaluateRliAdvisory, RequestErasure, SaveRegistrationPreparation, UploadDocument, UploadRegistrationDocument
        ListingPublishController: Publish
        ListingStatusController: Resolve
        LongRentBankImportController: Confirm, Preview
        LongRentRentsController: SendReminder, SendReminders, SendWhatsAppReminder
        LongRentServiceRequestDisputesController: AddPhoto, AnswerRedo, Report, RequestHumanReview, Withdraw
        LongRentServiceRequestsController: AcceptProposal, AcceptQuote, Cancel, Create, Reassign, RejectProposal, RejectQuote, Remind
        LongRentTenantsController: RequestErasure
        ManualBlocksController: Create, Delete
        ManualBookingsController: Create
        MarketingGuestCategoriesController: Edit, Suggest
        MarketingImportController: Import, Preview
        MarketingMediaController: Delete, ImportPlace, Upload
        MarketingSocialController: Cancel, Connect, Disconnect, MetaComplete, MetaSelect, Publish, Reschedule, Retry
        MarketingStudioController: Approve, CreateSocialPost, Dismiss, Draft, EmailPreview, Events, Generate, Refine, Restore, SaveSettings, SuggestSegment, SuggestVoice, UpdateContent
        MarketingTemplatesController: Apply, Create, Delete, Preview, Propose, Update
        MarketplaceActivationChangesController: Deactivate, RequestChange, UpdateSettings
        MarketplaceActivationsController: Activate, Import, SaveMapping, Start
        MarketplaceFunctionsController: Refresh, RequestFunction, RequestFunctionForAll
        MarketplacePartnersController: Declare
        MessageTemplatesController: Create, Delete, Render, Translate, Update
        MessageThreadsController: MarkRead, Reply
        OctorateComplianceHandoffController: Start
        OctorateController: Complete, Disconnect, Start
        OctorateExistingInventoryController: ConfirmAccess, Connect, Continue, Create, Run, SetIntents, StartAccess
        OctorateMappingController: Confirm, Import, Refresh, Reject, SetRoom
        OrgBrandingController: RemoveHero, RemoveLogo, Update, UploadHero, UploadLogo
        OrgComplianceSenderController: Put
        OrgSiteDocumentsController: Publish, Withdraw
        OrgsController: UpdateMyServiceRequestSettings, UpdateMySettings
        OtaController: SyncAll
        OtaIntegrationsController: Create, Delete, Update
        OtaReviewsController: Reply, SendHostReview
        OtaStaysController: CreateFromBlock, ResolveReview
        OwnerAccountingController: AddExternalDocument, AddFxRate, Approve, ApproveCharge, Bulk, CancelCharge, Close, Correct, CreateCharge, Generate, LegalHold, Post, Publish, RemoveExternalDocument, ResendNotice, VerifyExternalDocument
        OwnerCollaborationController: AddVersion, AskOwner, PostMessage, RestoreDocument, RevokeContact, RevokeDocument, ShareDocument, StartConversation
        OwnerFiscalProfilesController: ApprovePolicy, CreatePolicy, Save
        OwnerInvoicesController: CreateDraft, Discard
        OwnerIssuerProfilesController: Save
        OwnerMandatesController: ApplyTemplate, Create, CreateWithDocument, ReadDocument
        OwnerOnboardingController: Import
        OwnerPortalSettingsController: Put
        OwnerSettlementController: CreateCompany, DeleteCompany, PreviewProperty, SaveProperty, SetCounters, SetOwnerCompanies, UpdateCompany, UploadLogo
        OwnerStaysController: Approve, Cancel, DeleteRule, Reject, RetrySync, SaveRule
        OwnerTaxDecisionsController: Decide, DeclareExternalUnits
        OwnersController: SaveAddress
        PaymentRecoveryController: Remind
        PaymentsController: Create
        PricingAdapterController: ApplySuggestions, DisableConfig, Recalculate, SaveConfig
        PropertiesController: Activate, AddIcalFeed, CompleteComplianceActivation, Create, Delete, DeleteDocument, DeleteImage, Pause, ReadApeIdentification, RegenerateIcalExportUrl, RemoveIcalFeed, ReorderImages, ReplaceIcalFeedUrl, SaveSafetyChecklist, SetCoverImage, SyncIcalFeed, Update, UpdateApeIdentification, UpdateCadastral, UpdateCin, UploadDocument, UploadImages
        PropertyActivationServicesController: RequestHelp, Select
        PropertyBulkSettingsController: Apply, Preview
        PropertyCleaningSetupController: Put, PutBulk
        PropertyGuestRegistrationController: Put
        PropertyImportReviewsController: Recheck
        PropertyListingDataController: PutRooms, PutStayDiscounts
        PropertyModeController: Cancel, Schedule
        PropertyPlannerController: CreateGroup, DeleteGroup, SetPlannerIdentity, UpdateGroup
        PropertyPriceSuggestionController: Suggest
        PropertyResponsibleController: Set
        PropertySheetActionsController: Archive, Duplicate, Unarchive
        PropertySiteProfileController: AddFloorPlan, DeleteFloorPlan, Put, PutPhotos, PutPois, UpdateFloorPlan
        PropertyStartingValuesController: PutPricing, PutValues
        PropertyWelcomeLinksController: CreateOrGet, Rotate
        PublicGuestCheckInController: IssuePresenceChallenge, OpenIdentity, ProbePresencePose, SubmitPresence
        PublicGuestHostExtrasController: Cancel, ChangeQuantity, ConfirmAuthorization, Order, Pay, PayCart
        ReportEmailController: Disable, Enable
        ReviewsController: Reply, Report
        Ross1000Controller: Preview
        Ross1000MonthController: SaveCapacity
        ScheduledMessagesController: Edit, SendNow, Skip
        SdiChannelController: Put
        ServiceRequestCleaningVatController: Answer
        ServiceRequestDisputesController: AddPhoto, AnswerRedo, Report, RequestHumanReview, Withdraw
        ServiceRequestsController: AddRequestPhoto, Cancel, Create, MatchSupplier, RateSupplier, Reassign
        StatementsController: Approve, Generate, Publish
        StayJourneyController: PutSettings
        StayTouristTaxController: Confirm, RecordPaidAtProperty, RecordRefund, SaveMunicipalityRate, SaveSettings, SetCollector, SetExemptions
        SupplierGuestOrdersController: RequestCaseReview, UploadCasePhoto
        SupplierProfileController: AcceptTos, CompleteActivation, DecideFreeCalendarEvent, DisconnectIcalFeed, SetActivationStep, SetIcalFeed, SyncCalendarNow, UpdateAvailability, UpdateProfile, UploadPhotos
        SuppliersController: Claim
        TenantAreaController: AutomaticSepa, PaySepa, SetupSepa
        TouristTaxRatesController: Create, Delete, Update
        TouristTaxSummaryController: DeleteRemittance, RecordRemittance
        TrustedSuppliersController: InviteSupplier, RemoveTrustedSupplier, UpdateAutoAccept, UpdateDelegatedAccess, UpdateVisibility
        WhatsAppContextController: Link, SaveLead, Search
        WhatsAppConversationsController: Start
        """;

    public static IReadOnlyList<string> Endpoints { get; } = [.. Read()];

    public static string Format(IEnumerable<string> endpoints) => string.Join('\n', endpoints
        .Select(endpoint => endpoint.Split('.'))
        .GroupBy(parts => parts[0], parts => parts[1], StringComparer.Ordinal)
        .OrderBy(group => group.Key, StringComparer.Ordinal)
        .Select(group => $"{group.Key}: {string.Join(", ", group.Order(StringComparer.Ordinal))}"));

    private static IEnumerable<string> Read()
    {
        foreach (var line in Text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = line.Split(':', 2, StringSplitOptions.TrimEntries);
            foreach (var action in parts[1].Split(',', StringSplitOptions.TrimEntries))
                yield return $"{parts[0]}.{action}";
        }
    }
}
