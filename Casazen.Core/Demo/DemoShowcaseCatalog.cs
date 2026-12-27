using Casazen.Core.Bookings;
using Casazen.Core.Entities;
using Casazen.Core.GuestPortal;
using Casazen.Core.Identity.Contracts;
using Casazen.Core.Platform.Contracts;
using Casazen.Core.Regulatory;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Fiscal;
using Casazen.Core.ServiceRequests.Enums;
using Casazen.Core.Services;
using Casazen.Core.SiteProfile;
using Casazen.Core.Suppliers;
using Casazen.Core.SupplierPayments.Enums;

namespace Casazen.Core.Demo;

/// <summary>
/// The showcase a client walks through. Every feature that adds a screen, an entity or a flow a host or a guest can
/// see adds a scenario here, in the same change, and extends <see cref="Scenarios"/>. The rule is in
/// <c>.claude/rules/demo-seed.md</c>.
/// </summary>
/// <remarks>
/// Places use the ISTAT codes the rest of the product already treats as examples (Roma <c>058091</c>) or the official
/// codes of Como and Milano. At reset the comuni table wins when the city is in it, so the region and the required
/// documents stay the ones of that comune.
/// </remarks>
public static partial class DemoShowcaseCatalog
{
    public const string Version = "2026-12-27.1";

    public const string ResetConfirmation = "RESET";

    public const string DraftKey = "monolocale-bozza";

    public const string SwissFlatKey = "appartamento-lugano";

    public const string SwissFlatStructureId = "NL-TEST0001";

    /// <summary>
    /// The email of the demo guest of the mobile app: the account the store reviewers sign in with. The bookings of
    /// <see cref="Scenario.GuestAppAccount"/> carry this address, so «Le mie prenotazioni» of the app shows them. The account itself
    /// is created by hand in Auth0, with this email and the email marked as verified (docs/documentazione-tecnica.md#2-workspace-identità-e-onboarding): CasaZen never creates one.
    /// </summary>
    public const string GuestAppEmail = "ospite.app.demo@example.com";

    public const string CrmTextVersion = "DEMO-TEST-1";

    public const string CrmSharedPhone = "+39 333 0000777";

    public const string CrmWelcomeToken = "TEST-benvenuto-villa-lago-demo-01";

    public const string BankLinkAccountId = "fca_TEST_showcase_landlord";

    public static class Scenario
    {
        public const string SubscriptionHistory = "subscription-paid-invoices";
        public const string WorkspaceAddons = "workspace-optional-ai-sdi";
        public const string WorkspaceChoice = "login-workspace-choice";
        public const string SearchVisibility = "staff-search-visibility";
        public const string WorkspacePlans = "workspace-base-plans";
        public const string PublishedLombardia = "short-stay-published-lombardia";
        public const string GuestGuideSections = "guest-guide-sections";
        public const string AssistantSourcesConflict = "assistant-sources-conflict";
        public const string PublishedLazio = "short-stay-published-lazio";
        public const string ActivationPending = "short-stay-activation-pending";
        public const string LongStayCadastral = "long-stay-cadastral";

        public const string LandlordBankLink = "landlord-bank-link";

        public const string TenantMaintenanceRequest = "tenant-maintenance-request";
        public const string StayOperations = "stay-operations";
        public const string ArrivalAccess = "stay-early-access";

        /// <summary>
        /// Extras that need the host's approval are paid only once approved, with <c>Features:GuestExtrasPayAfterApproval</c> on: one request waits for the host,
        /// one approved extra waits for the guest's payment with its deadline, one is paid and confirmed. With <c>Features:GuestPortalRedesign</c> the portal greets the
        /// guest by first name with the hours of the house and puts the payment in its "before you go" card and on the extras page; the approved extra's e-mail
        /// shows the photo of the house, the host who approved it, the amount on its pay button and the reminders still to come, and the check-in opens in its
        /// step frame (the photo panel on a computer, the step bar on a phone).
        /// </summary>
        public const string GuestExtraPayAfterApproval = "guest-extra-pay-after-approval";

        /// <summary>
        /// With <c>Features:GuestExtraRequestInbox</c> the host decides the guests' extra requests in Cruscotto → Richieste ospiti: one early check-in to decide
        /// with the guest's message and the agreed time to type, one approved request waiting for the payment, one paid, one declined with its reason.
        /// </summary>
        public const string GuestExtraRequestInbox = "guest-extra-request-inbox";

        public const string PlannerCompactGroups = "planner-compact-groups";

        public const string BookingWorkspaceNotes = "booking-workspace-notes";

        public const string OwnerBookingNet = "owner-booking-net";

        public const string BookingStayTerms = "booking-stay-terms";

        public const string BookingMoneyFiscal = "booking-money-fiscal";

        public const string OwnerNetAdjustment = "owner-net-adjustment";
        public const string BookingCharges = "booking-charges";

        public const string InboxCounts = "inbox-counts";

        public const string DashboardMoney = "dashboard-money";

        public const string PaymentReminder = "payment-reminder";

        public const string BookingGuestSlots = "booking-guest-slots";

        public const string GuestSlotsAlloggiati = "guest-slots-alloggiati";

        public const string BookingRowToCollect = "booking-row-to-collect";

        public const string PaymentVoid = "payment-void";

        public const string NotificationCenterToDo = "notification-center-todo";

        public const string CompliancePlaces = "compliance-places";

        public const string SupplierStayCounts = "supplier-stay-counts";

        public const string BookingMove = "booking-move";

        public const string ManagementAgents = "management-agents";

        // The engine of the agents (Features:AgentEngine and, for each piece, its own flag): seeded only where the function is on.
        public const string AgentRoutineFlow = "agent-routine-flow";
        public const string AgentCleaningFlow = "agent-cleaning-flow";
        public const string AgentPayFlow = "agent-pay-supplier-flow";
        public const string AgentScriptFlow = "agent-script-webhook-flow";
        public const string AgentWaitingRun = "agent-run-waiting";
        public const string AgentUpdateNotice = "agent-update-notice";
        public const string AgentMemories = "agent-memories";
        public const string AgentBuilderAnswer = "agent-builder-answer";
        public const string AgentSuggestion = "agent-suggestion";
        public const string AgentConnectedSite = "agent-connected-site";
        public const string AgentStayOffer = "agent-stay-offer";
        public const string AgentImprovement = "agent-improvement";
        public const string AgentLighterWork = "agent-lighter-work";
        public const string AgentSolvedError = "agent-solved-error";
        public const string AgentOutsideAccess = "agent-outside-access-off";
        public const string AgentAnsweredGuest = "agent-answered-guest";
        public const string AgentFlowTodo = "agent-flow-todo";

        public const string StayJourneyBlocked = "stay-journey-blocked";

        public const string StayTasksPanel = "stay-tasks-panel";

        public const string CheckinQueueCases = "checkin-queue-cases";

        public const string PropertyAccessFields = "property-access-fields";

        /// <summary>
        /// With <c>Features:GuestExtrasCart</c> the guest collects the house extras ready to pay in a cart and pays them with one card payment: two breakfasts
        /// added at once with their quantity, and a late check-out the host approved. The suppliers' services stay out of it and are booked on their own.
        /// </summary>
        public const string GuestExtrasCart = "guest-extras-cart";
        public const string GuestExtraDefaultTime = "guest-extra-default-time";
        public const string BookingUpcoming = "booking-upcoming";
        public const string TodayArrivalNeedsCheckIn = "today-arrival-needs-checkin";
        public const string BookingPast = "booking-past";
        public const string GuidedCheckoutHistory = "guided-checkout-history";
        public const string MenuCounters = "menu-counters";
        public const string BookingManualLight = "booking-manual-light";
        public const string HostInvitePending = "host-invite-pending";
        public const string HostInviteUsed = "host-invite-used";
        public const string HostInviteExpired = "host-invite-expired";
        public const string PropertyOwnerAgency = "property-owner-agency";
        public const string AgencyInvoiceIssued = "agency-invoice-issued";
        public const string CampaignDraft = "campaign-draft";
        public const string CampaignApproved = "campaign-approved";
        public const string CampaignSent = "campaign-sent";
        public const string MarketingStudioEmail = "marketing-studio-email";
        public const string MarketingStudioSocial = "marketing-studio-social";
        public const string MarketingStudioBrand = "marketing-studio-brand";
        public const string CampaignPendingApproval = "campaign-pending-approval";
        public const string AgencyPropertiesCrossRegion = "agency-properties-cross-region";
        public const string OwnerShares = "owner-shares";
        public const string OwnerMandate = "owner-mandate";
        public const string OwnerOnboarding = "owner-onboarding";
        public const string StaffCollaborator = "staff-collaborator";
        public const string TrustedSupplier = "trusted-supplier";
        public const string SupplierDelegatedAccess = "supplier-delegated-access";
        public const string PublicSupplierService = "public-supplier-service";
        public const string SupplierCoverageAreas = "supplier-coverage-areas";
        public const string BookingOtaIcal = "booking-ota-ical";
        public const string CheckInPending = "checkin-pending";
        public const string CheckInBiometricPassed = "checkin-biometric-passed";
        public const string CheckInOperatorVerified = "checkin-operator-verified";
        public const string CheckInRejected = "checkin-rejected";

        public const string CheckInIdentityVerified = "checkin-identity-verified";
        public const string IdentityVerificationRegister = "identity-verification-register";
        public const string IdentityVerificationQueue = "identity-verification-queue";
        public const string AlloggiatiSentReceiptPending = "alloggiati-sent-receipt-pending";
        public const string AlloggiatiRegistered = "alloggiati-registered";
        public const string InstitutionalSenderSettings = "institutional-sender-settings";
        public const string StatementPublished = "statement-published";
        public const string WithholdingSummary = "withholding-summary";
        public const string F24Record = "f24-record";
        public const string WireBatchGenerated = "wire-batch-generated";
        public const string RoutineActive = "routine-active";
        public const string RoutineTestMode = "routine-test-mode";
        public const string RoutinePausedLinenCheck = "routine-paused-linen-check";

        /// <summary>
        /// The ready routine «Richiesta di recensione» (E26/F01/US01/T01, NF-21, NF-69): the day after the check-out, at the check-out time of the house, the
        /// action <c>RequestReview</c> asks the guest of a direct stay for the review of the booking site, once for each booking. The demo holds it in test mode:
        /// its log shows runs that asked nobody, because the guests of the showcase are <c>@example.com</c> and nothing is sent to them.
        /// </summary>
        public const string RoutineReviewRequest = "routine-review-request";
        public const string PropertyWizardFields = "property-wizard-fields";
        public const string PropertySiteProfile = "property-site-profile";
        public const string GuestAppAccount = "guest-app-account";
        public const string ReportYearOverYear = "report-year-over-year";
        public const string ListingChannelStates = "listing-channel-states";
        public const string PropertyRoomsAndDiscounts = "property-rooms-and-discounts";

        /// <summary>
        /// The supplements of the children and of the pets (flag <c>StaySupplements</c>): the lake villa charges nothing up to 2 years, 15 euros a
        /// night from 3 to 12 and 25 from 13 to 17, and 30 euros a stay for the pets. With the flag on, its quote on the booking site shows them.
        /// </summary>
        public const string StaySupplements = "stay-supplements";
        public const string PopupAlerts = "popup-alerts";
        public const string WizardDrafts = "wizard-drafts";
        public const string TouristTaxPaid = "tourist-tax-paid";
        public const string MarketplacePartnersVisible = "marketplace-partners-visible";
        public const string MarketplaceActivationDeclared = "marketplace-activation-declared";
        public const string TouristTaxPerGuest = "tourist-tax-per-guest";
        public const string TouristTaxChannelCollected = "tourist-tax-channel-collected";

        /// <summary>
        /// The hub of messages (E05/F02/US01/T01, NF-61, NF-64): the conversations of the guests in one list. Three invented conversations, all saying
        /// TEST: one with the guest of a direct stay waiting for an answer, one of Airbnb about a booking, and a request of Booking.com with no booking
        /// yet. They are rows of the hub only: nothing is read from, or sent to, a channel manager.
        /// </summary>
        public const string WhatsAppConversation = "whatsapp-conversation";
        public const string MessageHub = "message-hub";

        /// <summary>
        /// The reviews of the guests and the drafts of the replies (E05/F06/US01/T03, NF-69, AI-06): two invented reviews of past stays of one house, saying TEST, one on the booking site (a direct
        /// stay) and one of Airbnb, each with the draft of the reply the assistant would write waiting in the approval queue. They are rows of CasaZen only: nothing is read from, or sent to, a
        /// channel manager, so the reply of the review of the channel cannot leave from the demo, and approving one sends nothing but the reply of the booking site.
        /// </summary>
        public const string Reviews = "reviews";

        public const string MessageTemplates = "message-templates";

        /// <summary>
        /// The scheduled messages of the routines (E05/F07/US01/T02, NF-71): the ready routine «Messaggio di arrivo», active, that sends the arrival instructions the day before the check-in, and
        /// on the timeline of three direct stays one message in each state the host meets: planned, held back (the house has no code of the lock to give), and skipped by a person.
        /// Invented and saying TEST; the guests of the stays are at example.com. With the module off (<c>Features:ScheduledMessages</c>) they are rows nobody reads.
        /// </summary>
        public const string ScheduledMessages = "scheduled-messages";

        public const string CheckInWizardExpected = "checkin-wizard-expected";
        public const string CheckInWizardArrived = "checkin-wizard-arrived";
        public const string CheckInWizardDeparted = "checkin-wizard-departed";
        public const string CheckInWizardNoShow = "checkin-wizard-no-show";
        public const string CheckInWizardIncomplete = "checkin-wizard-incomplete";

        public const string InvoiceData = "invoice-data";

        /// <summary>
        /// Who issues the documents of the demo organization (E06/F02/US02, FIS-02, NF-82): a complete profile of the issuer, with the choice «the
        /// accountant takes care of the documents» (no flag and no connection needed), written at reset when the org has no profile of its own and
        /// deleted by the next reset (<c>TestDataEntities.FiscalIssuerProfile</c>). A real profile has no marker and is never touched.
        /// </summary>
        public const string FiscalIssuerProfile = "fiscal-issuer-profile";

        public const string CrmProfiles = "crm-profiles";

        // The guest list with its pills (Features:GuestListInsights): a guest who stayed months ago and arrives again within the week. The two stays
        // share the e-mail, so the CRM sync puts them in one profile and the guest counts as returning; without CrmMarketing it is two plain stays.
        public const string GuestListInsights = "guest-list-insights";

        public const string CrmWelcomeLink = "crm-welcome-link";

        /// <summary>
        /// Two guests who booked and did the online check-in under the soft opt-in notice: one left the box unticked and is reachable with no
        /// confirmation e-mail; one ticked «Non voglio ricevere offerte e novità» and is suppressed with source <c>checkin</c>. Only with
        /// <c>Features:CheckInSoftOptIn</c>: without it the two stays are plain bookings, as the check-in would have made them.
        /// </summary>
        public const string CrmCheckInSoftOptIn = "crm-checkin-soft-opt-in";

        /// <summary>
        /// Guests of an imported list who never confirmed their address: one declared with a consent, one as past guests on soft opt-in. Their
        /// card shows «to confirm» and the button that sends the confirmation e-mail; no campaign reaches them until they confirm.
        /// </summary>
        public const string CrmImportedToConfirm = "crm-imported-to-confirm";

        /// <summary>
        /// A person who left an address on the welcome page of a house and has no stay: the card says «No stay yet», the collaborators of that
        /// house see it, and no campaign reaches it until the address is confirmed.
        /// </summary>
        public const string CrmWelcomeLead = "crm-welcome-lead";

        /// <summary>
        /// The money and the state of a booking that has a reservation on the channel manager (E08/F03/US03/T02, NF-74, NF-77): two bookings of a
        /// channel as the import leaves them (one with the amounts, who collects and whether the commission is taken out of the payments, one with only
        /// what Octorate gives today and the rest «not available»), a booking of the booking site whose mirror is synced, and a booking the host entered
        /// whose change Octorate refused (a conflict, with the dates and guests Octorate holds). The reservations, the amounts and the mirrors are
        /// invented and marked as showcase data; nothing is sent to Octorate.
        /// </summary>
        public const string BookingOtaAmounts = "booking-ota-amounts";

        /// <summary>
        /// The activation of CasaZen with Octorate (E10/F01/US01/T04, NF-104, NF-106): the demo org has a connected test connection (no token), three
        /// short-rent houses in different states of the bookings flow (active, all prerequisites met but not activated, listing not confirmed) and one
        /// part of the plan deferred with its "To do". Rows marked with the onboarding constants of <c>TestDataEntities</c>.
        /// </summary>
        public const string OnboardingActivation = "onboarding-activation";

        public const string OctoratePreparation = "octorate-preparation";
        public const string OctorateAgencyConsent = "octorate-agency-consent";

        public const string CalendarDayRules = "calendar-day-rules";

        public const string CalendarClosedToSale = "calendar-closed-to-sale";

        /// <summary>
        /// The compliance traffic light on two stays (E03/F02/US01/T03, NF-52): a stay whose guests the host entrusted to the channel manager (yellow: the
        /// channel manager sends them and only the host can upload the receipt, which is awaited; it needs <c>Features:OctorateConnector</c> on, otherwise
        /// the same stay reads as one the host sends by hand) and a finished stay for which the host uploaded the receipt of the Alloggiati communication
        /// (green: an archived proof, an invented one-page PDF). Invented; nothing is sent to Octorate or to the police.
        /// </summary>
        public const string ComplianceTrafficLight = "compliance-traffic-light";

        /// <summary>
        /// The document archive (NF-99, E07/F03/US03): no row of its own, because the archive is a read model over the tables the showcase already fills.
        /// Appartamento Brera carries the scenario: the TEST certificates the compliance fill writes for a published house (real PDF bytes,
        /// <c>TestDataEntities.PropertyDocument</c>) and the invented receipt of its tourist tax payment (<see cref="TouristTaxPaid"/>) are the
        /// documents the host sees under Documents. The showcase has no lease (its reset refuses to run when a showcase house has one), so no lease
        /// document is shown.
        /// </summary>
        public const string DocumentArchive = "document-archive";

        public const string RentLedgerComponents = "rent-ledger-components";

        public const string CondominiumCore = "condominium-core";

        public const string TenantCondominiumSettlement = "tenant-condominium-settlement";

        public const string TenantExpenseProposal = "tenant-expense-proposal";

        public const string CondominiumHistoricalImport = "condominium-historical-import";

        public const string AdministratorStatementPdf = "administrator-statement-pdf";

        /// <summary>
        /// The fiscal documents CasaZen issues for a direct booking (E06/F01/US01/T01, FIS-03, NF-83): a draft (no number, the amounts of the stay with
        /// the VAT separated) and an issued receipt with its number, on a direct stay of the demo. Invented amounts and a TEST recipient, marked with
        /// <c>TestDataEntities.FiscalDocument</c>; a template only, issuance being off (<c>Features:FiscalDocumentIssuance</c>).
        /// </summary>
        public const string FiscalDocumentsDirect = "fiscal-documents-direct";

        /// <summary>
        /// The Swiss document of a stay (E11/F01/US01/T03, MWSTG art. 26): an invoice of a registered Swiss issuer (TEST UID, 3.8% on the stay and the
        /// cleaning, 8.1% on an extra, the tourist tax outside the VAT, CHF) and the receipt of one that is not registered. A template only: the demo
        /// organization is Italian (one issuer profile per org), so the Swiss layout is shown by an org whose profile is in CH.
        /// </summary>
        public const string SwissFiscalDocument = "swiss-fiscal-document";

        /// <summary>
        /// The documents of the owners of the Italian demo properties (E17/F01/US01, NF-116): the receipt of two private co-owners at 50% issued on the profile of the
        /// one who holds the mandate, in his own series, with the stamp duty above 77.47 and the TEST stamp reference; the FatturaPA of a company owner in its own
        /// sezionale, with the agency as third-party issuer and the cleaning billed apart by the agency. A template only: the showcase has no owners.
        /// </summary>
        public const string OwnerIssuerDocuments = "owner-issuer-documents";

        /// <summary>
        /// An electronic invoice the SDI rejected (E17/F01/US02/T03, NF-86): issued to a TEST company, rejected with an official code (the recipient's VAT number is missing), the «Da fare»
        /// «Correggi la fattura» it raises with the reason in plain words, and the correction: a draft that keeps the number the rejected invoice gave up. A template only: the submission to
        /// the SDI is off (<c>Features:SdiSubmission</c>) and needs a channel the demo does not have.
        /// </summary>
        public const string SdiRejectedInvoice = "sdi-rejected-invoice";

        /// <summary>
        /// The channel to the SDI each organization chooses (decision of 2026-12-04): an agency that sends with CasaZen's channel, whose files of the month the staff counts, and a private host that
        /// uses its own service, for whom CasaZen sends and counts nothing. A template only: the submission to the SDI and the choice are off (<c>Features:SdiSubmission</c>,
        /// <c>Features:SdiChannelChoice</c>) and the demo has no channel.
        /// </summary>
        public const string SdiChannelChoice = "sdi-channel-choice";
        public const string SupplierCalendarRead = "supplier-calendar-read";
        public const string SupplierPaidInvoice = "supplier-paid-invoice";

        public const string PlatformFiscalAutomation = "platform-fiscal-automation";
        public const string PlatformChargeInvoices = "platform-charge-invoices";
        public const string SubscriptionInAppPayments = "subscription-in-app-payments";
        public const string DesignPartnerProgram = "design-partner-program";
        public const string StaffIntegrations = "staff-integrations";
        public const string StaffConsole = "staff-console";

        /// <summary>
        /// CasaZen's guarantee on the services of the marketplace suppliers (decision of 2026-12-04): a TEST host pays a marketplace cleaning with 10% on top and
        /// reports a problem within the day (partly refunded, CasaZen keeps its 10%), a customer of a supplier's public page says "Tutto a posto" and the supplier
        /// is paid at once, and a supplier the host invited costs nothing on top and has no guarantee. A template only: the demo moves no
        /// money.
        /// </summary>
        public const string SupplierServiceGuarantee = "supplier-service-guarantee";

        /// <summary>
        /// The proof of a supplier's work (<c>Features:ServiceWorkProof</c>): a cleaning at check-out closed with the to-do list ticked and the photos
        /// before and after, one closed with an item left open and the reason in the report, a bike rental closed with the photos of the
        /// bikes handed over and an excursion closed with the list alone (no photos of guests). A template only: no photo is stored.
        /// </summary>
        public const string ServiceWorkProof = "service-work-proof";

        /// <summary>
        /// A request a host makes for no property (<c>Features:ServiceRequestWithoutProperty</c>): an excursion with its meeting point asked of a
        /// marketplace supplier, bikes delivered to a place the host wrote by the host's own supplier, and an event with no place at all. A
        /// template only: no request is written.
        /// </summary>
        public const string ServiceRequestWithoutProperty = "service-request-without-property";

        /// <summary>
        /// A marketplace service the host books straight from the supplier's catalog and pays at once, without a request to be accepted first:
        /// a boat tour for a stay with its price and the 10% guarantee on top, and a cooking class for no property with the place written. A
        /// template only: the demo moves no money.
        /// </summary>
        public const string MarketplaceServicePrepaidBooking = "marketplace-service-prepaid-booking";

        /// <summary>
        /// The dispute of a job paid through CasaZen with its evidence and the AI first pass (<c>Features:ServiceDisputeEvidence</c>,
        /// <c>Features:ServiceDisputeAiTriage</c>): a host asks for a partial refund with two photos and the supplier offers to come back, the AI
        /// decides for the supplier above the threshold and the decision applies after the review time; one where the AI is unsure and the staff
        /// decides; one where the host asks a person to decide instead of the AI and accepts the supplier coming back; one of a private customer
        /// of the showcase about a breakfast. The AI reasons come in Italian and English. A template only: no photo is stored and no money moves.
        /// </summary>
        public const string ServiceDisputeEvidence = "service-dispute-evidence";

        /// <summary>
        /// The self-billed invoice (TD17, E17/F01/US03, NF-116) of the commissions a foreign portal charged an Italian owner company that holds the account: two Booking.com
        /// stays of the month, one line for the property, the VAT of 22% integrated on top of the sum (the rate of <c>SelfBilling:VatRatePercent</c>). A template only: the
        /// showcase has no owner ledger to draw the commissions from, so nothing is written at reset.
        /// </summary>
        public const string SelfBilling = "self-billing-td17";

        /// <summary>
        /// The correction of a self-billed invoice (TD17) the SDI rejected (FIX/BE-TD17-CORRECTION, NF-86): the TD17 of the demo month issued to be sent, rejected with an official code (the SDI code of
        /// the holder is not valid), and its correction from the self-billed invoices: a draft that keeps the number the rejected TD17 gave up, which the host fixes and issues with that number. A template
        /// only: the submission to the SDI is off (<c>Features:SdiSubmission</c>) and needs a channel the demo does not have.
        /// </summary>
        public const string SelfBillingCorrection = "self-billing-td17-correction";

        /// <summary>
        /// The exit of the replacement of a self-billed invoice (TD17) the SDI rejected when the month no longer supports it (FIX/BE-TD17-JOB-EXIT, decision 2 of the fiscal decisions of 2026-11-20): the draft that holds the
        /// number the rejected TD17 gave up, whose commissions the portal credited, closed as «non più dovuta» with a reason. The number is never freed: it stays reserved, is never given again and appears in the register of the
        /// unused numbers of the accountant package. A template only, like the correction it follows (the submission to the SDI is off and needs a channel the demo does not have).
        /// </summary>
        public const string SelfBillingClosedNotDue = "self-billing-td17-closed-not-due";

        /// <summary>
        /// The payment ledger (E06/F04/US01/T03, FIS-05, NF-85): a card payment with the commission and the net the provider reported, a cash payment
        /// the host recorded, and a booking of a channel with the amount the channel collected (commission not given by Octorate: not shown). Invented
        /// amounts, a template of the lines the ledger answers.
        /// </summary>
        public const string PaymentLedger = "payment-ledger";

        public const string PaymentRecovery = "payment-recovery";
        public const string OnSiteRequestInlineLookup = "onsite-request-inline-lookup";
        public const string OnSiteCardGuarantee = "onsite-card-guarantee";

        /// <summary>
        /// The commission rules of the channels of the agency (E13/F01/US01/T01, ⚖ R2): a rule of its own for Booking.com that replaces the configured
        /// default, and one for a portal that has no default (Agoda) on the gross without the tourist tax and the cleaning. Invented figures; a template of
        /// what <c>api/owner-accounting/channel-commission-rules</c> answers, the stays of a portal without a commission in the reservation use them.
        /// </summary>
        public const string OwnerChannelCommission = "owner-channel-commission";

        /// <summary>
        /// The collections report (E07/F03/US02/T01, NF-97): the demo stays of Villa del Lago gain the payments a host sees come in: cash at the property, a bank
        /// transfer and cards (one with a refund, one that failed and never counts), a direct stay paid in part (a card deposit, the rest to collect) and a stay of
        /// a channel with a balance still to collect whose check-out is past (overdue). The card payments carry the commission and the net the provider
        /// reported, so the credits show; the channel's net is not reported, so the credits of that channel read «not available». Invented amounts, TEST ids
        /// (<c>TestDataEntities.Payment</c>); nothing is sent to Stripe or to a channel.
        /// </summary>
        public const string ReportCollections = "report-collections";

        /// <summary>
        /// The channel costs report (E07/F03/US02/T02, NF-98): Villa del Lago has finished stays of two channels with the commission and the net the channel manager
        /// reports, one whose portal pays the host net of its commission (Airbnb: deducted from the payout, collected by the channel) and one that invoices its commission
        /// apart (Booking.com, collected by the host), and a direct stay paid by card with the fee the provider reported. The Booking.com stay of the collections
        /// scenario has no commission reported, so the report counts it apart and never takes it as free. Invented amounts, TEST reservations; nothing is sent to
        /// Octorate or Stripe.
        /// </summary>
        public const string ReportChannelCosts = "report-channel-costs";

        public const string CleaningAtCheckout = "cleaning-at-checkout";

        /// <summary>
        /// The two Italian tax checks of the owners (E18/F01/US03/T01, NF-117, ⚖ I7 and I8): an owner who lets short more apartments than the limit of a private person (two
        /// the agency manages and one it declares outside it: presumed a business, a warning and no short-let withholding), and the stay of a company tenant in the property of a
        /// private owner (a «Da fare» until a person decides, then the withholding facts follow the decision). Invented, TEST owners: a template of what the checks answer
        /// (<c>api/owners/{id}/tax-checks</c>, <c>api/owner-tax-decisions</c>), the showcase writes none of these rows.
        /// </summary>
        public const string OwnerTaxChecks = "owner-tax-checks";

        /// <summary>
        /// How the cleaning is recharged to the owner under the mandate (E14/F01/US02/T01, ⚖ I13): the flat fee of each stay (the default), or the cost of each cleaning completed in the
        /// month, one charge linked to its request on the invoice of the agency, never together with the flat fee. Invented, TEST owners and amounts: a template of what the mandate
        /// (<c>api/owners/{id}/mandates</c>, <c>cleaningRechargeMode</c>) and the posting of the month answer; the showcase writes none of these rows.
        /// </summary>
        public const string CleaningRecharge = "cleaning-recharge";

        /// <summary>
        /// The question of the VAT of a cleaning company recharged to the owner (FIX/BE-CLEANING-VAT): «La ditta di pulizie ha applicato l'IVA su questa fattura?» answered
        /// «Sì» for a Swiss and an Italian company (the rate of the table, contained in the gross), «No, senza IVA» and «Non lo so», one of them remembered for the company.
        /// Invented, TEST companies and amounts: a template of what <c>api/service-requests/{id}/cleaning-vat</c> answers; the showcase writes none of these rows.
        /// </summary>
        public const string CleaningVat = "cleaning-vat";

        /// <summary>
        /// The facts of a payout read from the ledger (E18/F01/US01/T01, NF-117, ⚖ R5): the stays of the October statement of a private TEST owner of an Italian house,
        /// one paid with a payment the agency recorded (in the base, its tourist tax left out), one of Airbnb on the agency's account (Airbnb withholds for the private host
        /// itself: never withheld again) and one of Booking.com on the owner's account (the portal pays the owner: the agency neither collected nor intervened). A template
        /// of what the payout dialog previews (<c>GET api/owner-accounting/payouts/preview</c>); the showcase writes none of these rows.
        /// </summary>
        public const string PayoutFacts = "payout-facts";

        public const string PlanCatalogV38 = "plan-catalog-v38";
        public const string OwnerListShares = "owner-list-shares";
        public const string PaymentLedgerTotals = "payment-ledger-totals";
        public const string OrgOverviewDetails = "org-overview-details";
        public const string MemberLastAccess = "member-last-access";
        public const string StaffLongRentInternal = "staff-long-rent-internal";
        public const string StaffSecretDates = "staff-secret-dates";
        public const string StaffNavCounts = "staff-nav-counts";
        public const string StaffDashboard = "staff-dashboard";
        public const string StaffSupplierCrm = "staff-supplier-crm";
        public const string StaffCrm = "staff-crm";
        public const string StaffPanelData = "staff-panel-data";
        public const string OwnerPortalSummary = "owner-portal-summary";
        public const string OwnerPortalOwnStays = "owner-portal-own-stays";
        public const string OwnerDocumentReads = "owner-document-reads";
        public const string SupplierSearchCatalog = "supplier-search-catalog";
        public const string SupplierSettingsLastChange = "supplier-settings-last-change";

        /// <summary>
        /// The settlement of the owners as the agencies configured it in their previous software (flag <c>OwnerSettlementRules</c>): a TEST house with a «Percentuale
        /// Property Manager» row of 30,5% on the stay net of the Booking.com commission with its VAT and the withholding on the owner's share after the commission
        /// («Imposta su commissioni: Escludi»), and a TEST flat whose portal commissions stay out of the owner account («Commissioni in: Nessuno»). A template of
        /// what the ledger, the payment slip and the owner invoice show; the showcase writes none of these rows and turns no flag on.
        /// </summary>
        public const string OwnerSettlementPolicies = "owner-settlement-policies";
        public const string OwnerSettlementRules = "owner-settlement-rules";

        /// <summary>
        /// The year-end tax reporting (E18/F01/US02, NF-117, ⚖ I6 and T2): what the files for the accountant and for the comune say of two private TEST owners of an Italian house
        /// they share: the Certificazione Unica record of the signatory with the share of its co-owner, or each co-owner on its own name when the mandate says per share; the 770 line
        /// of the month with the F24 that paid it; two short lets the agency handled without withholding on them (Airbnb withholds itself, Booking.com pays the owner); and the
        /// tourist tax of a comune for the year, owed and remitted. A template of what <c>api/withholding/annual/{year}/export</c>, <c>api/withholding/770/{year}/export</c>,
        /// <c>api/withholding/contracts-communication/{year}/export</c> and <c>api/tourist-tax/year-end/{year}/declaration</c> answer; the showcase writes none of these rows.
        /// </summary>
        public const string TaxReportingYearEnd = "tax-reporting-year-end";

        /// <summary>
        /// The origin of a booking (E27/F01/US01/T01, NF-123): Appartamento Brera has one stay ahead for each of the four origins the host reads on the booking list and
        /// the booking sheet: a portal (Airbnb, with its reservation), the site of the agency (a link of the agency, and a reservation of its booking engine), CasaZen's own
        /// site and a stay the host entered. The attribution is what the checkout and the import record (invented, TEST); the origin itself is worked out from the source and
        /// the attribution, never stored. Nothing is sent to a channel manager or a payment provider.
        /// </summary>
        public const string BookingFourOrigins = "booking-four-origins";

        /// <summary>
        /// The ISTAT region table (E21/F01/US01/T01, NF-44): the Villa del Lago is in Como, in Lombardia, a region the table seeds «da verificare» (the coverage by the
        /// channel manager unknown, no statistical field required), so what <c>api/properties/{id}/istat-coverage</c> answers for it is the system of the portal of
        /// the region, the monthly deadline of day 5 and the next step «ask support», never «covered». Platform data: the showcase writes no row of the table and
        /// only names the property that shows it.
        /// </summary>
        public const string IstatRegionCoverage = "istat-region-coverage";

        /// <summary>
        /// The notification of the guests to the police in Switzerland (casazen/backend#979, NF-124..NF-133): one short-rent flat in Lugano, canton Ticino, of country <c>CH</c> with the postal
        /// code 6900 and the city and <b>no municipality stored</b> (the one resolver of the place of a Swiss property derives canton TI from them) and a TEST structure number of the Ticino
        /// portal, and one confirmed stay that arrived yesterday with two adults carrying the data of the Swiss file: a head of family with a Swiss home and a Swiss identity card and a family
        /// member with a foreign passport, the document of each stored and, as for every Swiss property, no image of a document (D6). The page of the stay, its next step and its guided check-in
        /// and check-out show the Ticino notification of its arrival day where an Italian stay shows Alloggiati Web, with its guest data judged on the Ticino file, and its history has no Alloggiati entry; the tourist tax step of its guided check-in shows the tax of canton Ticino in
        /// francs for the two adults (the canton from the same derived place), never a rate of a comune to enter, and so does the tourist tax step of its activation and the price of a
        /// new booking; its online check-in asks neither the sex nor the place of birth of the Italian record. Being Swiss, the flat owes no CIN: no CIN email, public CIN or
        /// CIN/APE document, and the proof archive lists the notification to the canton of its stay instead of an Alloggiati row. With <c>Features:GuestRegistrationRegimes</c> and
        /// <c>Features:TicinoNotificationAlerts</c> on, the cockpit lists the day to declare, the file of the day has two rows and the alerts watch its 24 hours; the showcase itself never turns a
        /// flag on. The two flats of Ticino of <see cref="AgencyPropertiesCrossRegion"/> are Italian-model properties with invented ISTAT codes and show none of this.
        /// </summary>
        public const string CheckInFollowUp = "check-in-follow-up";
        public const string CheckInGuestReminder = "check-in-guest-reminder";
        public const string SwissGuestRegistration = "swiss-guest-registration";

        /// <summary>
        /// «Chiedi a CasaZen» prepares a section of the house guide of the villa from its own facts (check-in and check-out times, quiet hours, type, area), with flags
        /// <c>AskActions</c> and <c>GuestPortal</c> on. The showcase seeds no guide: the host sees the draft, approves or rejects it, and only an approval writes the guide.
        /// The same house drafts the chat replies on the check-in and check-out times, the house rules from its structured rules (smoking, pets, parties, children,
        /// quiet hours), the listing title and description and up to three guest extras, saved unpublished only when the host approves.
        /// </summary>
        public const string AskGuideDraft = "ask-guide-draft";

        /// <summary>
        /// The page of the villa on the booking site shows the pin of the house on a street map, from the position its host entered (a public spot on the
        /// lakefront of Como, the address itself is invented), with flag <c>PublicExactPosition</c> on. Off, the map shows the area to about a kilometre.
        /// </summary>
        public const string PublicExactPosition = "public-exact-position";

        // Template only (Features:PropertyGeneralDetails): the general fields of the villa, a copy of a house and an archived house with its history.
        public const string PropertyGeneralDetails = "property-general-details";

        // Template only (Features:MarketplaceQuoteRequest): a price asked of a marketplace supplier without choosing a service, answered with a quote.
        public const string MarketplaceQuoteRequest = "marketplace-quote-request";

        // Template only: what the card of a supplier says beyond its name, the jobs done and whether it has a free slot in the next seven days.
        public const string MarketplaceSupplierFacts = "marketplace-supplier-facts";

        // Template only (Features:ServiceRequestPhotos): the photos of a request, from the host and from the supplier with its quote.
        public const string ServiceRequestPhotos = "service-request-photos";

        // Template only (Features:InterventionPayer): who pays an intervention (agency, owner, guest) and a request moved to another supplier.
        public const string InterventionPayer = "intervention-payer";

        // Template only (Features:PaymentReceivables): what the guests and the channels still owe, in euros and in francs, never added up; each filter
        // chip shows how many rows it would keep.
        public const string PaymentReceivables = "payment-receivables";

        // Template only (Features:DirectBookingDeposit): a stay booked on the site with 30% now and the balance on the day the free cancellation ends, one
        // still waiting for its balance and one whose balance has been charged.
        public const string DirectBookingDeposit = "direct-booking-deposit";

        // Template only: the own domain of an agency with each surface on or off; with the booking site off its links lead to the CasaZen address.
        public const string OwnDomainSurfaces = "own-domain-surfaces";

        // Template only (Features:DashboardCleaningAssign): a departure of the dashboard whose cleaning the host assigns in one step, and one already assigned.
        public const string DashboardCleaningAssign = "dashboard-cleaning-assign";
        // Template only (Features:OwnerMonthlyStatement): the statement of an owner for a month across all its houses, the transfers and the balances.
        public const string OwnerMonthlyStatement = "owner-monthly-statement";

        // Features:DashboardPlanner: the work of today listed on the Cruscotto, each task on the stay or the intervention it is about.
        public const string DashboardPlanner = "dashboard-planner";

        // Template only (Features:HostTaskAutomation): what CasaZen does alone on the demo houses, so nobody is asked for it.
        public const string HostTaskAutomation = "host-task-automation";

        // Template only (Features:PropertyStartingValues): the values of the agency a new house starts from, and one of them changed on several houses.
        public const string PropertyStartingValues = "property-starting-values";

        // Features:RevenueStrategy: what the agents keep to on prices and minimum stays, with the bounds of some houses and the periods of the year.
        public const string RevenueStrategy = "revenue-strategy";

        // Template only (Features:BookingLabels): the labels of the agency on two stays of the demo.
        public const string BookingLabels = "booking-labels";

        // Template only (Features:OwnerPortalVisibility): what the owners of the demo agency find in their portal.
        public const string OwnerPortalVisibility = "owner-portal-visibility";

        // Template only (Features:DashboardTodayCards): what a host writes to hand work over, with the steps it becomes.
        public const string DashboardTodayCards = "dashboard-today-cards";

        // Template only (Features:RoutineProposals): what a host asks in its own words, with the proposal, the question or the refusal it gets.
        public const string RoutineProposals = "routine-proposals";

        // Template only (Features:ReportsSuite): the stays of two years that make every figure of Report say something.
        public const string ReportsSuite = "reports-suite";

        // Template only (Features:ReportsSuite): the year of a house in the views on margin, collections and guests.
        public const string ReportsMoney = "reports-money";

        // Template only (Features:DashboardTodayCards): the automations CasaZen runs by its own rules, and three requests with what they lead to.
        public const string HostAutomations = "host-automations";

        // Template only (Features:DashboardTodayCards): the tourist tax a host gives back from the card, in cash or on the card of the guest.
        public const string DashboardGuestPanels = "dashboard-guest-panels";

        // Template only (Features:ComplianceWorkbench): the rooms a host confirms day by day before the ROSS1000 month goes out.
        public const string ComplianceWorkbench = "compliance-workbench";

        // Template only (Features:AgentEngine, AgentScripts, HostTaskAutomation): an evening of the ready flow «Ricevute e verifica degli invii», with what each receipt says.
        public const string ComplianceEveningCheck = "compliance-evening-check";

        // Template only (Features:AgentEngine, AgentScripts): which way the ISTAT month of each house takes in the ready flow, and what its receipt says.
        public const string IstatMonthRoutes = "istat-month-routes";

        // Template only (Features:DashboardTodayCards): the work a card opens, with the data its panel finds ready.
        public const string DashboardWorkPanels = "dashboard-work-panels";

        // Template only (Features:GuestListInsights): the guest list narrowed to the guests of one marketing group.
        public const string GuestListGroupFilter = "guest-list-group-filter";

        // Template only (Features:PropertyGeneralDetails): the late arrival time of the agency, inherited by a house without its own, and the CSV of the houses.
        public const string AgencyLateArrival = "agency-late-arrival";
    }

    public static IReadOnlyList<Billing.Models.PaidSubscriptionInvoice> SubscriptionHistory { get; } =
    [
        new("TEST-002", 1200, "eur", new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc), null),
        new("TEST-001", 1200, "eur", new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc), null),
    ];

    public static IReadOnlyList<CommercialSignup> WorkspacePlans { get; } =
    [
        new() { Catalog = CommercialCatalogs.Base31, Profile = "owner", RentalArea = "Both", Rooms = 2 },
        new() { Catalog = CommercialCatalogs.Base31, Profile = "agency", AgencyName = "Agency TEST", PlanTier = "Agency", Rooms = 3, Addons = ["ai"] },
    ];

    public static IReadOnlyList<CommercialSignup> WorkspaceAddons { get; } =
    [
        WorkspacePlans[0] with { Addons = ["sdi"], VatCount = 1 },
        WorkspacePlans[1] with { Addons = ["ai", "sdi"], VatCount = 2 },
    ];

    public static IReadOnlyList<(string Scenario, string Path, string Status, int? Clicks)> SearchVisibility { get; } =
    [
        (Scenario.SearchVisibility, "/affitti-brevi", "unknown", null),
        (Scenario.SearchVisibility, "/p/tassa-soggiorno/como", "crawled", 0),
        (Scenario.SearchVisibility, "/pms-ai", "indexed", 24),
    ];

    public static IReadOnlyList<(string Scenario, string Name, bool Primary)> WorkspaceChoices { get; } =
    [
        (Scenario.WorkspaceChoice, "Casa sul lago", true),
        (Scenario.WorkspaceChoice, "Case al mare", false),
    ];

    public static IReadOnlyList<string> Scenarios { get; } =
    [
        Scenario.SubscriptionHistory,
        Scenario.WorkspaceChoice,
        Scenario.SearchVisibility,
        Scenario.WorkspacePlans,
        Scenario.WorkspaceAddons,
        Scenario.PublishedLombardia,
        Scenario.GuestGuideSections,
        Scenario.AssistantSourcesConflict,
        Scenario.PublishedLazio,
        Scenario.ActivationPending,
        Scenario.LongStayCadastral,
        Scenario.LandlordBankLink,
        Scenario.TenantMaintenanceRequest,
        Scenario.BookingUpcoming,
        Scenario.StayOperations,
        Scenario.ArrivalAccess,
        Scenario.GuestExtraPayAfterApproval,
        Scenario.GuestExtraRequestInbox,
        Scenario.PlannerCompactGroups,
        Scenario.BookingWorkspaceNotes,
        Scenario.OwnerBookingNet,
        Scenario.BookingStayTerms,
        Scenario.BookingMoneyFiscal,
        Scenario.OwnerNetAdjustment,
        Scenario.BookingCharges,
        Scenario.InboxCounts,
        Scenario.DashboardMoney,
        Scenario.PaymentReminder,
        Scenario.BookingGuestSlots,
        Scenario.GuestSlotsAlloggiati,
        Scenario.BookingRowToCollect,
        Scenario.PaymentVoid,
        Scenario.NotificationCenterToDo,
        Scenario.CompliancePlaces,
        Scenario.SupplierStayCounts,
        Scenario.BookingMove,
        Scenario.ManagementAgents,
        Scenario.AgentRoutineFlow,
        Scenario.AgentCleaningFlow,
        Scenario.AgentPayFlow,
        Scenario.AgentScriptFlow,
        Scenario.AgentWaitingRun,
        Scenario.AgentUpdateNotice,
        Scenario.AgentMemories,
        Scenario.AgentBuilderAnswer,
        Scenario.AgentSuggestion,
        Scenario.AgentConnectedSite,
        Scenario.AgentStayOffer,
        Scenario.AgentImprovement,
        Scenario.AgentLighterWork,
        Scenario.AgentSolvedError,
        Scenario.AgentOutsideAccess,
        Scenario.AgentAnsweredGuest,
        Scenario.AgentFlowTodo,
        Scenario.StayJourneyBlocked,
        Scenario.StayTasksPanel,
        Scenario.CheckinQueueCases,
        Scenario.PropertyAccessFields,
        Scenario.GuestExtrasCart,
        Scenario.GuestExtraDefaultTime,
        Scenario.TodayArrivalNeedsCheckIn,
        Scenario.BookingPast,
        Scenario.GuidedCheckoutHistory,
        Scenario.BookingManualLight,
        Scenario.MenuCounters,
        Scenario.HostInvitePending,
        Scenario.HostInviteUsed,
        Scenario.HostInviteExpired,
        Scenario.PropertyOwnerAgency,
        Scenario.AgencyInvoiceIssued,
        Scenario.CampaignDraft,
        Scenario.CampaignApproved,
        Scenario.CampaignSent,
        Scenario.MarketingStudioEmail,
        Scenario.MarketingStudioSocial,
        Scenario.MarketingStudioBrand,
        Scenario.CampaignPendingApproval,
        Scenario.AgencyPropertiesCrossRegion,
        Scenario.OwnerShares,
        Scenario.OwnerMandate,
        Scenario.OwnerOnboarding,
        Scenario.StaffCollaborator,
        Scenario.TrustedSupplier,
        Scenario.SupplierDelegatedAccess,
        Scenario.PublicSupplierService,
        Scenario.SupplierCoverageAreas,
        Scenario.BookingOtaIcal,
        Scenario.CheckInPending,
        Scenario.CheckInBiometricPassed,
        Scenario.CheckInOperatorVerified,
        Scenario.CheckInRejected,
        Scenario.CheckInIdentityVerified,
        Scenario.IdentityVerificationRegister,
        Scenario.IdentityVerificationQueue,
        Scenario.AlloggiatiSentReceiptPending,
        Scenario.AlloggiatiRegistered,
        Scenario.InstitutionalSenderSettings,
        Scenario.StatementPublished,
        Scenario.WithholdingSummary,
        Scenario.F24Record,
        Scenario.WireBatchGenerated,
        Scenario.RoutineActive,
        Scenario.RoutineTestMode,
        Scenario.RoutinePausedLinenCheck,
        Scenario.RoutineReviewRequest,
        Scenario.PropertyWizardFields,
        Scenario.PropertySiteProfile,
        Scenario.GuestAppAccount,
        Scenario.ReportYearOverYear,
        Scenario.ListingChannelStates,
        Scenario.PropertyRoomsAndDiscounts,
        Scenario.StaySupplements,
        Scenario.PopupAlerts,
        Scenario.WizardDrafts,
        Scenario.TouristTaxPaid,
        Scenario.MarketplacePartnersVisible,
        Scenario.MarketplaceActivationDeclared,
        Scenario.TouristTaxPerGuest,
        Scenario.TouristTaxChannelCollected,
        Scenario.WhatsAppConversation,
        Scenario.MessageHub,
        Scenario.Reviews,
        Scenario.MessageTemplates,
        Scenario.ScheduledMessages,
        Scenario.CheckInWizardExpected,
        Scenario.CheckInWizardArrived,
        Scenario.CheckInWizardDeparted,
        Scenario.CheckInWizardNoShow,
        Scenario.CheckInWizardIncomplete,
        Scenario.CrmProfiles,
        Scenario.GuestListInsights,
        Scenario.InvoiceData,
        Scenario.FiscalIssuerProfile,
        Scenario.CrmWelcomeLink,
        Scenario.CrmCheckInSoftOptIn,
        Scenario.CrmImportedToConfirm,
        Scenario.CrmWelcomeLead,
        Scenario.BookingOtaAmounts,
        Scenario.OnboardingActivation,
        Scenario.OctoratePreparation,
        Scenario.OctorateAgencyConsent,
        Scenario.CalendarDayRules,
        Scenario.CalendarClosedToSale,
        Scenario.ComplianceTrafficLight,
        Scenario.DocumentArchive,
        Scenario.RentLedgerComponents,
        Scenario.CondominiumCore,
        Scenario.TenantCondominiumSettlement,
        Scenario.TenantExpenseProposal,
        Scenario.CondominiumHistoricalImport,
        Scenario.AdministratorStatementPdf,
        Scenario.FiscalDocumentsDirect,
        Scenario.SwissFiscalDocument,
        Scenario.OwnerIssuerDocuments,
        Scenario.SdiRejectedInvoice,
        Scenario.SdiChannelChoice,
        Scenario.SupplierCalendarRead,
        Scenario.SupplierPaidInvoice,
        Scenario.PlatformFiscalAutomation,
        Scenario.PlatformChargeInvoices,
        Scenario.SubscriptionInAppPayments,
        Scenario.DesignPartnerProgram,
        Scenario.StaffConsole,
        Scenario.StaffIntegrations,
        Scenario.SupplierServiceGuarantee,
        Scenario.ServiceWorkProof,
        Scenario.ServiceRequestWithoutProperty,
        Scenario.MarketplaceServicePrepaidBooking,
        Scenario.ServiceDisputeEvidence,
        Scenario.SelfBilling,
        Scenario.SelfBillingCorrection,
        Scenario.SelfBillingClosedNotDue,
        Scenario.PaymentLedger,
        Scenario.PaymentRecovery,
        Scenario.OnSiteCardGuarantee,
        Scenario.OnSiteRequestInlineLookup,
        Scenario.OwnerChannelCommission,
        Scenario.ReportCollections,
        Scenario.ReportChannelCosts,
        Scenario.CleaningAtCheckout,
        Scenario.OwnerTaxChecks,
        Scenario.CleaningRecharge,
        Scenario.CleaningVat,
        Scenario.PayoutFacts,
        Scenario.OwnerSettlementRules,
        Scenario.OwnerSettlementPolicies,
        Scenario.TaxReportingYearEnd,
        Scenario.BookingFourOrigins,
        Scenario.IstatRegionCoverage,
        Scenario.CheckInFollowUp,
        Scenario.CheckInGuestReminder,
        Scenario.SwissGuestRegistration,
        Scenario.AskGuideDraft,
        Scenario.PublicExactPosition,
        Scenario.PropertyGeneralDetails,
        Scenario.MarketplaceQuoteRequest,
        Scenario.MarketplaceSupplierFacts,
        Scenario.ServiceRequestPhotos,
        Scenario.InterventionPayer,
        Scenario.PaymentReceivables,
        Scenario.DirectBookingDeposit,
        Scenario.OwnDomainSurfaces,
        Scenario.DashboardCleaningAssign,
        Scenario.OwnerMonthlyStatement,
        Scenario.DashboardPlanner,
        Scenario.HostTaskAutomation,
        Scenario.PropertyStartingValues,
        Scenario.RevenueStrategy,
        Scenario.BookingLabels,
        Scenario.OwnerPortalVisibility,
        Scenario.DashboardTodayCards,
        Scenario.RoutineProposals,
        Scenario.ReportsSuite,
        Scenario.ReportsMoney,
        Scenario.HostAutomations,
        Scenario.DashboardGuestPanels,
        Scenario.ComplianceWorkbench,
        Scenario.ComplianceEveningCheck,
        Scenario.IstatMonthRoutes,
        Scenario.DashboardWorkPanels,
        Scenario.GuestListGroupFilter,
        Scenario.AgencyLateArrival,
        Scenario.PlanCatalogV38,
        Scenario.OwnerListShares,
        Scenario.PaymentLedgerTotals,
        Scenario.OrgOverviewDetails,
        Scenario.MemberLastAccess,
        Scenario.StaffLongRentInternal,
        Scenario.StaffSecretDates,
        Scenario.StaffNavCounts,
        Scenario.StaffDashboard,
        Scenario.StaffCrm,
        Scenario.StaffPanelData,
        Scenario.StaffSupplierCrm,
        Scenario.OwnerPortalSummary,
        Scenario.OwnerPortalOwnStays,
        Scenario.OwnerDocumentReads,
        Scenario.SupplierSearchCatalog,
        Scenario.SupplierSettingsLastChange,
    ];

    public static IReadOnlyList<DemoHostInviteTemplate> HostInvites { get; } =
    [
        new("in-attesa", "host.demo.in-attesa@example.com", "Ciao, provaci anche tu (invito di dimostrazione).", -1, DemoHostInviteState.Pending, Scenario.HostInvitePending),
        new("accettato", "host.demo.accettato@example.com", null, -10, DemoHostInviteState.Used, Scenario.HostInviteUsed),
        new("scaduto", "host.demo.scaduto@example.com", null, -20, DemoHostInviteState.Expired, Scenario.HostInviteExpired),
    ];

    /// <summary>
    /// The fixed contractual advance the rent ledger posts (CondoLedger phase 1): twelve months of rent € 900 plus condominium
    /// advance € 150, total € 1.050. Not written as a lease: the showcase reset refuses a lease on a showcase house.
    /// </summary>
    /// <summary>
    /// One request the demo tenant would open: a leaking tap, normal urgency, still waiting. Not written as a row,
    /// and it does not start a payment. The title says TEST.
    /// </summary>
    public static IReadOnlyList<DemoLeaseMaintenanceTemplate> LeaseMaintenanceExamples { get; } =
    [
        new(
            "rubinetto-test",
            "TEST perdita dal rubinetto",
            "Il rubinetto del bagno perde. Dimostrazione, nessuna spesa.",
            "Normal",
            "InAttesa",
            Scenario.TenantMaintenanceRequest),
    ];

    public static IReadOnlyList<DemoRentLedgerComponentTemplate> RentLedgerComponentExamples { get; } =
    [
        new("canone-900-acconto-150", 900m, 150m, 12, Scenario.RentLedgerComponents),
    ];

    public static IReadOnlyList<DemoCondominiumCoreTemplate> CondominiumCoreExamples { get; } =
    [
        new("casa-a-2024", 6, 490.30m, 0m, 490.30m, 412.80m, 0m, 77.50m, Scenario.CondominiumCore),
    ];

    public static IReadOnlyList<DemoTenantSettlementTemplate> TenantCondominiumSettlementExamples { get; } =
    [
        new("consuntivo-1920-acconti-1800", 1920m, 0m, 1800m, 120m, Scenario.TenantCondominiumSettlement),
    ];

    public static IReadOnlyList<DemoTenantExpenseProposalTemplate> TenantExpenseProposalExamples { get; } =
    [
        new("preventivo-1920", 1800m, 1920m, 12, 160m, Scenario.TenantExpenseProposal),
    ];

    public static IReadOnlyList<DemoCondominiumImportTemplate> CondominiumHistoricalImportExamples { get; } =
    [
        new("casa-a-2024", 490.30m, 0m, 490.30m, 0m, 412.80m, 77.50m, 12, 490.30m, Scenario.CondominiumHistoricalImport),
    ];

    public static IReadOnlyList<DemoAdministratorStatementTemplate> AdministratorStatementPdfExamples { get; } =
    [
        new(
            "preventivo-casa-a",
            "Preventivo\nEsercizio 2024/2025\nQuota ordinaria 490,30\nSpese straordinarie 600,00",
            "2024/2025",
            490.30m,
            600m,
            Scenario.AdministratorStatementPdf),
    ];

    /// <summary>
    /// The fiscal documents of a direct demo stay (E06/F01/US01/T01): a draft without a number and an issued receipt, the amounts as the guest paid them
    /// (lodging and cleaning, the tourist tax without VAT) and the TEST recipient. Not written at reset while issuance is off.
    /// </summary>
    public static IReadOnlyList<DemoFiscalDocumentTemplate> FiscalDocumentExamples { get; } =
    [
        new("bozza-soggiorno-diretto", "Draft", null, "TEST Ospite Diretto", 362.00m, 12.00m, "EUR", Scenario.FiscalDocumentsDirect),
        new("ricevuta-soggiorno-diretto", "Issued", "2026/1", "TEST Ospite Diretto", 248.00m, 8.00m, "EUR", Scenario.FiscalDocumentsDirect),
    ];

    public static IReadOnlyList<DemoSwissFiscalDocumentTemplate> SwissFiscalDocumentExamples { get; } =
    [
        new("fattura-svizzera", DocumentRegime.SwissVatRegistered, "CHE-109.322.551", "TEST Ospite Svizzero", 600.00m, 80.00m, 40.00m, 16.00m, Scenario.SwissFiscalDocument),
        new("ricevuta-svizzera", DocumentRegime.SwissNotRegistered, null, "TEST Ospite Svizzero", 600.00m, 80.00m, 40.00m, 16.00m, Scenario.SwissFiscalDocument),
    ];

    /// <summary>
    /// The documents of the owners of an Italian demo stay (E17/F01/US01): 3 nights 300, cleaning 50, tourist tax 12. Two private co-owners at 50% (the receipt of
    /// the one who holds the mandate, in his own series P{year}, stamp duty 2.00, TEST stamp reference) and a company owner (FatturaPA in its sezionale SRL{year},
    /// the agency as third-party issuer, the cleaning a service of the agency on its own invoice). Invented, a template only.
    /// </summary>
    public static IReadOnlyList<DemoOwnerIssuerDocumentTemplate> OwnerIssuerDocumentExamples { get; } =
    [
        new("ricevuta-comproprietari", "TEST Mario Rossi", DocumentRegime.PrivatePerson, "P{year}", [50m, 50m], "TEST-BOLLO-1", 300.00m, 50.00m, 12.00m, false, Scenario.OwnerIssuerDocuments),
        new("fattura-societa-terzo-emittente", "TEST Immobiliare Lago Srl", DocumentRegime.VatOrdinary, "SRL{year}", [100m], null, 300.00m, 50.00m, 12.00m, true, Scenario.OwnerIssuerDocuments),
    ];

    /// <summary>
    /// The electronic invoice of a demo stay that the SDI rejected (E17/F01/US02/T03): number 2026/1 to a TEST company, 312.00 in all, rejected with the code 00417 (the VAT number or the fiscal
    /// code of the recipient is missing). The correction is a draft that keeps that number, because an invoice the SDI rejected was never delivered. Invented, a template only.
    /// </summary>
    public static IReadOnlyList<DemoSdiRejectedInvoiceTemplate> SdiRejectedInvoiceExamples { get; } =
    [
        new("fattura-scartata", "2026/1", "TEST Immobiliare Lago Srl", 312.00m, "00417", Scenario.SdiRejectedInvoice),
    ];

    public static IReadOnlyList<DemoSdiChannelTemplate> SdiChannelExamples { get; } =
    [
        new("agenzia-canale-casazen", "TEST Agenzia Lago", SdiChannel.CasaZen, 12, 11, Scenario.SdiChannelChoice),
        new("host-servizio-proprio", "TEST Host Privato", SdiChannel.Own, 0, 0, Scenario.SdiChannelChoice),
    ];

    // Display examples must never provision Stripe subscriptions or register demo VAT numbers with Openapi.
    public static IReadOnlyList<DemoPaidInvoiceTemplate> PaidInvoices { get; } =
    [
        new("TEST-REQ-01", "TEST-FT-01", 22000, "manual", Scenario.SupplierPaidInvoice),
        new("TEST-REQ-02", "TEST-FT-02", 12200, "rejected", Scenario.SupplierPaidInvoice),
    ];

    public static IReadOnlyList<DemoCalendarReadTemplate> SupplierCalendarReads { get; } =
    [
        new("TEST Pulizie Lago", ExportEnabled: true, MinutesSinceRead: null, Scenario.SupplierCalendarRead),
        new("TEST Trasporti", ExportEnabled: true, MinutesSinceRead: 12, Scenario.SupplierCalendarRead),
        new("TEST Impianti", ExportEnabled: false, MinutesSinceRead: null, Scenario.SupplierCalendarRead),
    ];

    public static IReadOnlyList<DemoSupplierInvoicingTemplate> SupplierInvoicingExamples { get; } =
    [
        new("TEST Pulizie Lago", "free", SdiChannel.Own, 0, Scenario.SdiChannelChoice),
        new("TEST Trasporti", "smart", SdiChannel.Own, 0, Scenario.SdiChannelChoice),
        new("TEST Lavanderia", "business", SdiChannel.CasaZen, 20, Scenario.SdiChannelChoice),
        new("TEST Impianti", "pro", SdiChannel.CasaZen, 50, Scenario.SdiChannelChoice),
    ];

    // Templates only. A showcase reset must never create a platform administrator or a live subscription.
    public static IReadOnlyList<DemoStaffCheck> StaffChecks { get; } =
    [
        new("einvoicing", "degraded", "Complete invoice setup in staff settings.", Scenario.StaffIntegrations),
        new("email", "degraded", "Campaigns are sent from the transactional Resend account.", Scenario.StaffIntegrations),
        new("database", "healthy", null, Scenario.StaffIntegrations),
    ];

    public static IReadOnlyList<DemoStaffWorkspaceTemplate> StaffWorkspaces { get; } =
    [
        new("TEST Agenzia Lago", PlanTier.Agency, SubscriptionStatus.Active, Scenario.StaffConsole, ActiveMembers: 0),
        new("TEST Fornitore Lago", PlanTier.Starter, SubscriptionStatus.None, Scenario.StaffConsole),
    ];

    public static IReadOnlyList<DemoPlatformInvoiceTemplate> PlatformInvoices { get; } =
    [
        new("subscription", "TEST Agenzia Lago", "CZ/2026/000001", "delivered", 1, null, Scenario.PlatformFiscalAutomation),
        new("commission", "TEST Fornitore Lago", "CZ/2026/000002", "rejected", 1, "00311", Scenario.PlatformFiscalAutomation),
        new("manual", "TEST Agenzia Lago", "", "review", 0, "buyer_incomplete", Scenario.PlatformFiscalAutomation),
    ];

    public static IReadOnlyList<DemoPlatformChargeInvoiceTemplate> PlatformChargeInvoiceExamples { get; } =
    [
        new(PlatformInvoiceOrigins.Subscription, "TEST Agenzia Lago", "TESTCZ-0101", Scenario.PlatformChargeInvoices),
        new(PlatformInvoiceOrigins.AiCredit, "TEST Agenzia Lago", "TESTCZ-0102", Scenario.PlatformChargeInvoices),
        new(PlatformInvoiceOrigins.SdiCredit, "TEST Fornitore Lago", "TESTCZ-0103", Scenario.PlatformChargeInvoices),
        new(PlatformInvoiceOrigins.Concordato, "TEST Agenzia Lago", "TESTCZ-0104", Scenario.PlatformChargeInvoices),
        new(PlatformInvoiceOrigins.LeaseRegistration, "TEST Agenzia Lago", "TESTCZ-0105", Scenario.PlatformChargeInvoices),
    ];

    // Stripe's own test card: a payment of the showcase never charges a real card.
    public static IReadOnlyList<DemoSubscriptionPaymentTemplate> SubscriptionPaymentExamples { get; } =
    [
        new("TEST Agenzia Lago", "visa", "4242", "TESTCZ-0201", 4392, true, Scenario.SubscriptionInAppPayments),
        new("TEST Agenzia Lago", "visa", "4242", "TESTCZ-0202", 4392, false, Scenario.SubscriptionInAppPayments),
        new("TEST Fornitore Lago", null, null, "TESTCZ-0203", 599, false, Scenario.SubscriptionInAppPayments),
    ];

    // A code that exists only in Stripe test mode: the showcase shows the partner offer without granting it.
    public static IReadOnlyList<DemoDesignPartnerTemplate> DesignPartnerExamples { get; } =
    [
        new("TEST Agenzia Lago", "TEST-PARTNER", Homes: 3, VatNumbers: 1, ListMonthly: 156.40m, PartnerMonthly: 109.48m, Scenario.DesignPartnerProgram),
    ];

    public static IReadOnlyList<DemoServiceGuaranteeTemplate> ServiceGuaranteeExamples { get; } =
    [
        new("pulizia-marketplace-contestata", "TEST Host Lago", Marketplace: true, 80.00m, 8.00m, 30.00m, DemoServiceGuaranteeOutcome.PartlyRefunded, Scenario.SupplierServiceGuarantee),
        new("vetrina-tutto-a-posto", "TEST Cliente Vetrina", Marketplace: true, 120.00m, 12.00m, 0m, DemoServiceGuaranteeOutcome.ConfirmedOk, Scenario.SupplierServiceGuarantee),
        new("fornitore-invitato-senza-garanzia", "TEST Host Lago", Marketplace: false, 60.00m, 0m, 0m, DemoServiceGuaranteeOutcome.NoGuarantee, Scenario.SupplierServiceGuarantee),
    ];

    public static IReadOnlyList<DemoServiceWorkProofTemplate> ServiceWorkProofExamples { get; } =
    [
        new("pulizia-checkout-provata", "villa-lago", "TEST Pulizie", ServiceCategories.Cleaning, OpenItems: [], BeforePhotos: 1, AfterPhotos: 3, Report: null, Scenario.ServiceWorkProof),
        new("pulizia-checkout-voce-aperta", "casa-trastevere", "TEST Pulizie", ServiceCategories.Cleaning, OpenItems: ["cleaning.amenities"], BeforePhotos: 1, AfterPhotos: 2,
            Report: "TEST - kit di cortesia esaurito, da riordinare", Scenario.ServiceWorkProof),
        new("noleggio-bici-consegnato", "villa-lago", "TEST Noleggio bici", ServiceCategories.Rental, OpenItems: [], BeforePhotos: 0, AfterPhotos: 2, Report: null,
            Scenario.ServiceWorkProof),
        new("escursione-svolta", "casa-trastevere", "TEST Escursioni", ServiceCategories.Excursions, OpenItems: [], BeforePhotos: 0, AfterPhotos: 0, Report: null,
            Scenario.ServiceWorkProof),
        new("pulizia-con-punti-host", "villa-lago", "TEST Pulizie", ServiceCategories.Cleaning, OpenItems: [], BeforePhotos: 1, AfterPhotos: 2, Report: null,
            Scenario.ServiceWorkProof, HostPoints: ["TEST - bagna le piante del terrazzo", "TEST - lascia le chiavi nel box"]),
        new("colazione-consegnata", "casa-trastevere", "TEST Colazioni", ServiceCategories.Breakfast, OpenItems: [], BeforePhotos: 0, AfterPhotos: 1, Report: null,
            Scenario.ServiceWorkProof),
    ];

    public static IReadOnlyList<DemoServiceRequestWithoutPropertyTemplate> ServiceRequestWithoutPropertyExamples { get; } =
    [
        new("escursione-punto-di-ritrovo", "TEST Escursioni", ServiceCategories.Excursions, "TEST - Piazza del Duomo, davanti alla fontana", Marketplace: true,
            Scenario.ServiceRequestWithoutProperty),
        new("bici-consegnate-al-porto", "TEST Noleggio bici", ServiceCategories.Rental, "TEST - Porto turistico, molo 3", Marketplace: false,
            Scenario.ServiceRequestWithoutProperty),
        new("evento-senza-luogo", "TEST Eventi", ServiceCategories.Events, Location: null, Marketplace: true, Scenario.ServiceRequestWithoutProperty),
    ];

    public static IReadOnlyList<DemoPropertyGeneralDetailsTemplate> PropertyGeneralDetailsExamples { get; } =
    [
        new("villa-lago", "013250-CNI-TEST01", StandardOccupancy: 4, MinimumOccupancy: 2, new TimeOnly(22, 0), "Arrivo tardi TEST", 20m,
            DemoPropertySheetAction.None, Scenario.PropertyGeneralDetails),
        new("villa-lago-copia", RegionalCode: null, StandardOccupancy: 4, MinimumOccupancy: 2, new TimeOnly(22, 0), LateArrivalSupplement: null, LateArrivalFee: null,
            DemoPropertySheetAction.Duplicated, Scenario.PropertyGeneralDetails),
        new("casa-archiviata", "015146-CIR-TEST02", StandardOccupancy: 2, MinimumOccupancy: 1, LateArrivalUntil: null, LateArrivalSupplement: null, LateArrivalFee: null,
            DemoPropertySheetAction.Archived, Scenario.PropertyGeneralDetails),
    ];

    public static IReadOnlyList<DemoMarketplaceQuoteRequestTemplate> MarketplaceQuoteRequestExamples { get; } =
    [
        new("preventivo-idraulico", "villa-lago", "TEST Idraulica", ServiceCategories.Plumbing, "TEST - perdita sotto il lavello della cucina", QuoteCents: 9000,
            Scenario.MarketplaceQuoteRequest),
        new("preventivo-giardino-in-attesa", "villa-lago", "TEST Giardini", ServiceCategories.Gardening, "TEST - potatura delle siepi prima dell'estate", QuoteCents: null,
            Scenario.MarketplaceQuoteRequest),
    ];

    public static IReadOnlyList<DemoMarketplaceSupplierFactsTemplate> MarketplaceSupplierFactsExamples { get; } =
    [
        new("TEST Pulizie Lago", ServiceCategories.Cleaning, CompletedJobs: 38, FreeThisWeek: true, HostRatings: [5, 5, 5, 5, 5, 5, 5, 5, 5, 4], Scenario.MarketplaceSupplierFacts),
        new("TEST Idraulica", ServiceCategories.Plumbing, CompletedJobs: 12, FreeThisWeek: false, HostRatings: [5, 4, 5, 4, 5], Scenario.MarketplaceSupplierFacts),
        new("TEST Giardini", ServiceCategories.Gardening, CompletedJobs: 0, FreeThisWeek: true, HostRatings: [], Scenario.MarketplaceSupplierFacts),
    ];

    public static IReadOnlyList<DemoServiceRequestPhotosTemplate> ServiceRequestPhotosExamples { get; } =
    [
        new("foto-lavello", "preventivo-idraulico", ["TEST - rubinetto", "TEST - sotto il lavello"], ["TEST - tubo da cambiare"], Scenario.ServiceRequestPhotos),
        new("foto-facoltative", "preventivo-giardino-in-attesa", [], [], Scenario.ServiceRequestPhotos),
    ];

    public static IReadOnlyList<DemoInterventionPayerTemplate> InterventionPayerExamples { get; } =
    [
        new("intervento-a-carico-proprietario", "villa-lago", "TEST Idraulica", ServiceCategories.Plumbing, "TEST - sostituzione del miscelatore della doccia",
            ServiceRequestPayer.Owner, PreviousSupplierName: null, FinalAmountCents: null, Scenario.InterventionPayer),
        // Completed with the supplier's final price: an expense line of the owner's statement in the month of the work (never a cleaning, which follows the mandate).
        new("intervento-proprietario-in-distinta", "villa-lago", "TEST Manutenzioni", ServiceCategories.Maintenance, "TEST - riparazione della tapparella della camera",
            ServiceRequestPayer.Owner, PreviousSupplierName: null, FinalAmountCents: 12000, Scenario.InterventionPayer),
        new("intervento-fornitore-cambiato", "villa-lago", "TEST Giardini", ServiceCategories.Gardening, "TEST - taglio dell'erba del giardino",
            ServiceRequestPayer.Agency, PreviousSupplierName: "TEST Verde", FinalAmountCents: null, Scenario.InterventionPayer),
    ];

    public static IReadOnlyList<DemoPaymentReceivableTemplate> PaymentReceivableExamples { get; } =
    [
        new("saldo-scaduto", "villa-lago", "EUR", Total: 600m, Paid: 200m, ArrivalInDays: -2, ChannelCollects: false, PaymentLinkSent: true, Scenario.PaymentReceivables),
        new("saldo-in-arrivo", "villa-lago", "EUR", Total: 450m, Paid: 0m, ArrivalInDays: 4, ChannelCollects: false, PaymentLinkSent: false, Scenario.PaymentReceivables),
        new("saldo-dal-canale", "villa-lago", "EUR", Total: 800m, Paid: 0m, ArrivalInDays: 10, ChannelCollects: true, PaymentLinkSent: false, Scenario.PaymentReceivables),
        new("saldo-in-franchi", "appartamento-lugano", "CHF", Total: 520m, Paid: 0m, ArrivalInDays: -1, ChannelCollects: false, PaymentLinkSent: false,
            Scenario.PaymentReceivables),
    ];

    public static IReadOnlyList<DemoDirectBookingDepositTemplate> DirectBookingDepositExamples { get; } =
    [
        new("saldo-da-addebitare", "villa-lago", Total: 1740m, DepositPercent: 30, Deposit: 522m, BalanceInDays: 7, BalanceCharged: false, "ospite.acconto@example.com",
            Scenario.DirectBookingDeposit),
        new("saldo-addebitato", "villa-lago", Total: 600m, DepositPercent: 30, Deposit: 180m, BalanceInDays: -2, BalanceCharged: true, "ospite.saldo@example.com",
            Scenario.DirectBookingDeposit),
    ];

    public static IReadOnlyList<DemoOwnDomainSurfacesTemplate> OwnDomainSurfacesExamples { get; } =
    [
        new("tutto-sul-dominio", "prenota.agenzia-test.example.com", BookingSite: true, GuestArea: true, Scenario.OwnDomainSurfaces),
        new("solo-area-ospiti", "ospiti.agenzia-test.example.com", BookingSite: false, GuestArea: true, Scenario.OwnDomainSurfaces),
    ];

    public static IReadOnlyList<DemoDashboardCleaningAssignTemplate> DashboardCleaningAssignExamples { get; } =
    [
        new("partenza-pulizia-da-assegnare", "villa-lago", DepartureInDays: 0, AssignedSupplierName: null, ["TEST Pulizie", "TEST Pulizie Express"],
            Scenario.DashboardCleaningAssign),
        new("partenza-pulizia-assegnata", "casa-trastevere", DepartureInDays: 1, AssignedSupplierName: "TEST Pulizie", ["TEST Pulizie"],
            Scenario.DashboardCleaningAssign),
    ];

    public static IReadOnlyList<DemoGuestGroupFilterTemplate> GuestGroupFilterExamples { get; } =
    [
        new("TEST Ospiti di lingua tedesca", Language: "de", ["ospite.de.uno@example.com", "ospite.de.due@example.com"], Scenario.GuestListGroupFilter),
    ];

    public static IReadOnlyList<DemoReceiptCheckTemplate> ReceiptCheckExamples { get; } =
    [
        new(ArrivedDaysAgo: 5, Guests: 2, HasReceipt: true, RecordsInReceipt: 2, Problem: null, Scenario.ComplianceEveningCheck),
        new(ArrivedDaysAgo: 4, Guests: 3, HasReceipt: true, RecordsInReceipt: 2, Problem: LedgerCodes.CountDiffers, Scenario.ComplianceEveningCheck),
        new(ArrivedDaysAgo: 3, Guests: 2, HasReceipt: true, RecordsInReceipt: null, Problem: LedgerCodes.ReceiptUnreadable, Scenario.ComplianceEveningCheck),
        new(ArrivedDaysAgo: 2, Guests: 4, HasReceipt: false, RecordsInReceipt: null, Problem: LedgerCodes.ReceiptMissing, Scenario.ComplianceEveningCheck),
    ];

    public static IReadOnlyList<DemoAgencyLateArrivalTemplate> AgencyLateArrivalExamples { get; } =
    [
        new(AgencyLateArrivalUntil: new TimeOnly(23, 0), "villa-lago", CheckInTo: new TimeOnly(20, 0), OwnLateArrivalUntil: null, Scenario.AgencyLateArrival),
        new(AgencyLateArrivalUntil: new TimeOnly(23, 0), "appartamento-lugano", CheckInTo: new TimeOnly(20, 0), OwnLateArrivalUntil: new TimeOnly(21, 30),
            Scenario.AgencyLateArrival),
    ];

    public static IReadOnlyList<DemoPrepaidServiceBookingTemplate> PrepaidServiceBookingExamples { get; } =
    [
        new("giro-in-barca-prepagato", "TEST Gite in barca", "TEST Giro del lago al tramonto", ServiceCategories.Excursions, PropertyKey: "villa-lago", Location: null,
            SupplierPrice: 90.00m, Guarantee: 9.00m, Scenario.MarketplaceServicePrepaidBooking),
        new("corso-di-cucina-prepagato", "TEST Cucina di casa", "TEST Corso di pasta fresca", ServiceCategories.Events, PropertyKey: null,
            Location: "TEST - Via del Mercato 5, scuola di cucina", SupplierPrice: 65.50m, Guarantee: 6.55m, Scenario.MarketplaceServicePrepaidBooking),
    ];

    public static IReadOnlyList<DemoServiceDisputeTemplate> ServiceDisputeExamples { get; } =
    [
        new("contestazione-decisa-da-ia", "pulizia-checkout-voce-aperta", ServiceDisputeReason.Incomplete, ServiceDisputeAsk.PartialRefund, PayerPhotos: 2,
            SupplierPhotos: 1, ServiceDisputeSupplierOffer.Redo, ServiceDisputeStatus.ResolvedForSupplier, AiRefundCents: null, AiConfidence: 94,
            ["TEST - le voci della lista sono spuntate durante l'intervento", "TEST - il fornitore propone di tornare per il kit di cortesia"],
            DemoServiceDisputeAiPath.AppliedByAi, Scenario.ServiceDisputeEvidence,
            AiReasonsEn: ["TEST - the checklist items were ticked during the job", "TEST - the supplier offers to come back for the courtesy kit"],
            RedoAnswer: ServiceDisputeRedoAnswer.Declined),
        new("contestazione-sotto-soglia", "pulizia-checkout-provata", ServiceDisputeReason.PoorQuality, ServiceDisputeAsk.PartialRefund, PayerPhotos: 3,
            SupplierPhotos: 0, ServiceDisputeSupplierOffer.None, ServiceDisputeStatus.ResolvedForCustomer, AiRefundCents: 2_000, AiConfidence: 72,
            ["TEST - le versioni delle parti non coincidono"], DemoServiceDisputeAiPath.StaffDecides, Scenario.ServiceDisputeEvidence,
            AiReasonsEn: ["TEST - the two sides do not tell the same story"]),
        new("contestazione-revisione-umana", "pulizia-con-punti-host", ServiceDisputeReason.Incomplete, ServiceDisputeAsk.Redo, PayerPhotos: 1,
            SupplierPhotos: 2, ServiceDisputeSupplierOffer.Redo, ServiceDisputeStatus.ResolvedForSupplier, AiRefundCents: null, AiConfidence: 91,
            ["TEST - le foto finali sono successive all'avvio"], DemoServiceDisputeAiPath.PersonAsked, Scenario.ServiceDisputeEvidence,
            AiReasonsEn: ["TEST - the final photos were taken after the start"], RedoAnswer: ServiceDisputeRedoAnswer.Accepted),
        new("vetrina-colazione-incompleta", "colazione-consegnata", ServiceDisputeReason.Incomplete, ServiceDisputeAsk.PartialRefund, PayerPhotos: 1,
            SupplierPhotos: 0, ServiceDisputeSupplierOffer.None, ServiceDisputeStatus.ResolvedForCustomer, AiRefundCents: 1_500, AiConfidence: 80,
            ["TEST - manca una voce dell'ordine nella foto finale"], DemoServiceDisputeAiPath.StaffDecides, Scenario.ServiceDisputeEvidence,
            AiReasonsEn: ["TEST - an ordered item is missing from the final photo"], PrivateCustomer: true),
    ];

    public static IReadOnlyList<DemoSelfBillingTemplate> SelfBillingExamples { get; } =
    [
        new("td17-societa-booking", "TEST Immobiliare Lago Srl", "TEST Portale B.V.", "NL", [120.00m, 80.50m], Scenario.SelfBilling),
    ];

    /// <summary>
    /// The self-billed invoice of the demo month that the SDI rejected (FIX/BE-TD17-CORRECTION): number TD17-2026/1 of the TEST owner company, to the TEST portal abroad, 244.61 in all (the TD17 of
    /// <see cref="SelfBillingExamples"/>), rejected with the code 00427 (the SDI code of the holder is not valid). The correction is a draft that keeps that number, because a TD17 the SDI rejected was
    /// never delivered: the host fixes the SDI code in the issuer profile, makes the drafts of the month again and issues it from the self-billed invoices. Invented, a template only.
    /// </summary>
    public static IReadOnlyList<DemoSelfBillingCorrectionTemplate> SelfBillingCorrectionExamples { get; } =
    [
        new("td17-scartata", "TD17-2026/1", "TEST Immobiliare Lago Srl", "TEST Portale B.V.", 244.61m, "00427", Scenario.SelfBillingCorrection),
    ];

    public static IReadOnlyList<DemoSelfBillingClosedTemplate> SelfBillingClosedExamples { get; } =
    [
        new("td17-chiusa-non-piu-dovuta", "TD17-2026/1", "TEST Immobiliare Lago Srl", "TEST Portale B.V.", "portal_credit_note", Scenario.SelfBillingClosedNotDue),
    ];

    // Illustrative amounts and masked digits only. No live Stripe object or reusable payment credential.
    public static IReadOnlyList<DemoOnSiteGuaranteeTemplate> OnSiteGuaranteeExamples { get; } =
    [
        new("saldo-in-struttura", PaymentOption.OnSite, 202m, 50m, "EUR", "4242", Scenario.OnSiteCardGuarantee),
    ];

    public static IReadOnlyList<DemoOnSiteRequestTemplate> OnSiteRequestExamples { get; } =
    [
        new(CheckoutOutcomeState.AwaitingHostApproval, "TEST1-00011", Scenario.OnSiteRequestInlineLookup),
        new(CheckoutOutcomeState.Declined, null, Scenario.OnSiteRequestInlineLookup),
        new(CheckoutOutcomeState.Expired, null, Scenario.OnSiteRequestInlineLookup),
    ];

    public static IReadOnlyList<DemoPaymentLedgerTemplate> PaymentLedgerExamples { get; } =
    [
        new("carta-soggiorno-diretto", "Card", 450.00m, 6.55m, 443.45m, "Host", "EUR", Scenario.PaymentLedger),
        new("contanti-soggiorno-manuale", "Cash", 120.00m, null, null, "Host", "EUR", Scenario.PaymentLedger),
        new("incasso-canale-booking", "Ota", 380.00m, null, null, "Channel", "EUR", Scenario.PaymentLedger),
    ];

    public static IReadOnlyList<DemoChannelCommissionRuleTemplate> ChannelCommissionRules { get; } =
    [
        new("booking-16", BookingSource.BookingCom, 16m, CommissionBase.GrossExclTouristTax, new DateOnly(2026, 1, 1), Scenario.OwnerChannelCommission),
        new("agoda-17", BookingSource.Agoda, 17m, CommissionBase.GrossExclTouristTaxAndCleaning, new DateOnly(2026, 1, 1), Scenario.OwnerChannelCommission),
    ];

    public static IReadOnlyList<DemoOwnerUnitsTemplate> OwnerUnitsExamples { get; } =
    [
        new("due-unita-privato", "TEST Mario Rossi", 2, 0, Scenario.OwnerTaxChecks),
        new("tre-unita-impresa-presunta", "TEST Giulia Bianchi", 2, 1, Scenario.OwnerTaxChecks),
    ];

    public static IReadOnlyList<DemoCompanyTenantTemplate> CompanyTenantExamples { get; } =
    [
        new("conduttore-societa-da-decidere", "TEST Mario Rossi", "TEST Impresa Lago Srl", null, null, Scenario.OwnerTaxChecks),
        new("conduttore-societa-non-locazione-breve", "TEST Mario Rossi", "TEST Impresa Lago Srl", ShortLetTaxRegime.NotShortLet, "TEST: deciso con il commercialista", Scenario.OwnerTaxChecks),
    ];

    public static IReadOnlyList<DemoCleaningRechargeTemplate> CleaningRechargeExamples { get; } =
    [
        new("forfait-per-soggiorno", "TEST Mario Rossi", CleaningRechargeMode.FlatRate, "TEST Impresa di pulizie", null, 40m, Scenario.CleaningRecharge),
        new("costo-effettivo-richiesta", "TEST Giulia Bianchi", CleaningRechargeMode.ActualCost, "TEST Impresa di pulizie", 85m, 40m, Scenario.CleaningRecharge),
        new("costo-effettivo-staff-senza-tariffa", "TEST Luca Verdi", CleaningRechargeMode.ActualCost, "TEST Personale dell'agenzia", null, 40m, Scenario.CleaningRecharge),
    ];

    /// <summary>
    /// The answers to the question of the VAT of a cleaning company recharged to the owner (FIX/BE-CLEANING-VAT): «Sì» for a Swiss company (8.1, remembered for the company) and an
    /// Italian one (22), the rates of <c>VatRates</c> on the day of the cleaning and contained in the gross; «No, senza IVA»; «Non lo so». Invented, TEST companies and amounts; a
    /// template only.
    /// </summary>
    public static IReadOnlyList<DemoCleaningVatTemplate> CleaningVatExamples { get; } =
    [
        new("si-iva-svizzera", "TEST Pulizie Lugano Sagl", "CH", new DateOnly(2026, 10, 20), 100.00m, CleaningSupplierVat.Applied, true, Scenario.CleaningVat),
        new("si-iva-italia", "TEST Pulizie Como Srl", "IT", new DateOnly(2026, 10, 20), 100.00m, CleaningSupplierVat.Applied, false, Scenario.CleaningVat),
        new("no-iva", "TEST Pulizie forfettarie", "IT", new DateOnly(2026, 10, 21), 80.00m, CleaningSupplierVat.NotApplied, false, Scenario.CleaningVat),
        new("non-lo-so", "TEST Impresa di pulizie", "CH", new DateOnly(2026, 10, 22), 90.00m, CleaningSupplierVat.Unknown, false, Scenario.CleaningVat),
    ];

    public static IReadOnlyList<DemoSettlementStayTemplate> OwnerSettlementExamples { get; } =
    [
        new("test-quattro-decimali", "TEST Casa al parco", SettlementChannel.BookingEngine, 1000m, 0m, 19.1037m, 0m, SettlementTaxTreatment.Include,
            SettlementDocumentTarget.Owner, 191.04m, 808.96m, 1000m, Scenario.OwnerSettlementPolicies),
        new("booking-percentuale-pm", "TEST Casa Trastevere", SettlementChannel.BookingCom, 1000.00m, 150.00m, 30.5m, 22m, SettlementTaxTreatment.Exclude,
            SettlementDocumentTarget.PropertyManager, 249.18m, 567.82m, 567.82m, Scenario.OwnerSettlementRules),
        new("soggiorno-personale-senza-ricavo", "TEST Casa al lago", SettlementChannel.Pms, 0m, 0m, 0m, 0m, SettlementTaxTreatment.Include,
            SettlementDocumentTarget.None, 0m, 0m, 0m, Scenario.OwnerSettlementRules),
        new("airbnb-commissioni-fuori-conto", "TEST Appartamento Lugano", SettlementChannel.Airbnb, 432.92m, 70.00m, 0m, 0m, SettlementTaxTreatment.Include,
            SettlementDocumentTarget.None, 0m, 432.92m, 432.92m, Scenario.OwnerSettlementRules),
    ];

    public static IReadOnlyList<DemoPayoutStayTemplate> PayoutFactsExamples { get; } =
    [
        new("diretta-pagata-in-base", "TEST Mario Rossi", BookingSource.Manual, 900.00m, 18.00m, true, PortalAccountHolder.Owner, Services.PayoutStayReasons.InBase, Scenario.PayoutFacts),
        new("airbnb-conto-agenzia", "TEST Mario Rossi", BookingSource.Airbnb, 600.00m, 0m, false, PortalAccountHolder.Agency, Services.OwnerWithholdingRules.AlreadyWithheldByPortal, Scenario.PayoutFacts),
        new("booking-conto-proprietario", "TEST Mario Rossi", BookingSource.BookingCom, 450.00m, 0m, false, PortalAccountHolder.Owner, Services.OwnerWithholdingRules.NoCollectionOrIntervention, Scenario.PayoutFacts),
    ];

    /// <summary>
    /// The lines of the year-end files of the demo (E18/F01/US02, NF-117, ⚖ I6 and T2): the Certificazione Unica record of the signatory of a house of two TEST co-owners (it carries
    /// the share of its co-owner) and the record of the co-owner on its own name (the other way the mandate can say it, never both for the same house), the 770 line of the month with
    /// the F24 that paid it, the two short lets of the payout of <see cref="PayoutFactsExamples"/> that the agency did not withhold on, and the tourist tax of a comune owed and
    /// remitted in part. Invented, TEST owners and amounts in euro, the withholding at the rate of the portals; a template only.
    /// </summary>
    public static IReadOnlyList<DemoYearEndExportTemplate> YearEndExportExamples { get; } =
    [
        new("cu-firmatario-con-quota", DemoYearEndFile.Cu, "TEST Mario Rossi", 1500.00m, 315.00m, null, Services.CuAttributions.Signatory, Scenario.TaxReportingYearEnd),
        new("cu-per-quota", DemoYearEndFile.Cu, "TEST Giulia Bianchi", 500.00m, 105.00m, null, Services.CuAttributions.Share, Scenario.TaxReportingYearEnd),
        new("770-ottobre", DemoYearEndFile.Tax770, "2026-10", 1500.00m, 315.00m, 315.00m, null, Scenario.TaxReportingYearEnd),
        new("contratto-airbnb-trattenuta-dal-portale", DemoYearEndFile.Contracts, "TEST Mario Rossi", 600.00m, 0m, null, Services.OwnerWithholdingRules.AlreadyWithheldByPortal, Scenario.TaxReportingYearEnd),
        new("contratto-booking-conto-proprietario", DemoYearEndFile.Contracts, "TEST Mario Rossi", 450.00m, 0m, null, Services.OwnerWithholdingRules.NoCollectionOrIntervention, Scenario.TaxReportingYearEnd),
        new("tassa-di-soggiorno-milano", DemoYearEndFile.TouristTax, "Milano", null, 126.00m, 100.00m, null, Scenario.TaxReportingYearEnd),
    ];

    public static IReadOnlyList<DemoPropertyOwnerTemplate> PropertyOwners { get; } =
    [
        new("mario-rossi", "Mario", "Rossi", "proprietario.demo@example.com", "+39 333 1234567",
            "RSSMRA70A01H501S", "IT60X0542811101000000123456", OwnerTaxRegime.Private, 100m, 15m, Scenario.PropertyOwnerAgency,
            OwnerEntityKind.NaturalPerson, "IT", "EUR"),
        new("giulia-bianchi", "Giulia", "Bianchi", "giulia.proprietario@example.com", "+39 334 9876543",
            "BNCGLI75C42F205R", "IT41W8000000292100645211151", OwnerTaxRegime.Private, 50m, 12m, Scenario.OwnerShares),
        new("luca-verdi", "Luca", "Verdi", "luca.proprietario@example.com", "+39 335 1122334",
            "VRDLCU80D15F205D", "IT35J0200805017000105432100", OwnerTaxRegime.Private, 50m, 12m, Scenario.OwnerShares),
        new("anna-ferrari", "Anna", "Ferrari", "anna.proprietario@example.com", "+39 336 5544332",
            "FRRNNA85E50H501A", "IT07X0300203280284975071923", OwnerTaxRegime.VatHolder, 100m, 18m, Scenario.OwnerMandate,
            Representation: MandateRepresentation.WithRepresentation),
        new("paolo-gialli", "Paolo", "Gialli", "paolo.proprietario@example.com", null,
            "RSSMRA80A01H501U", "IT76Q0542811101000000654321", OwnerTaxRegime.Private, 100m, 15m, Scenario.OwnerOnboarding),
    ];

    public static IReadOnlyList<DemoPropertyOwnershipTemplate> PropertyOwnerships { get; } =
    [
        new("mario-rossi", "casa-trastevere", 100m, Scenario.PropertyOwnerAgency),
        new("giulia-bianchi", "villa-lago", 50m, Scenario.OwnerShares),
        new("luca-verdi", "villa-lago", 50m, Scenario.OwnerShares),
    ];

    public static IReadOnlyList<DemoAgencyInvoiceTemplate> AgencyInvoices { get; } =
    [
        new("fattura-001", "mario-rossi", "2026", "1", 10, 2026, 100.00m, 22.00m, Scenario.AgencyInvoiceIssued),
    ];

    public static IReadOnlyList<DemoGuestSegmentTemplate> GuestSegments { get; } =
    [
        new("ospiti-fedeli", "Ospiti fedeli (DEMO)",
            new Models.Condition
            {
                Groups = [new Models.ConditionGroup { Operator = "AND", Rules = [new Models.ConditionRule { FieldId = "stage", Operator = "in", Value = new[] { "returning", "loyal" } }] }],
            },
            Scenario.CampaignDraft),
    ];

    public static IReadOnlyList<DemoCampaignTemplate> Campaigns { get; } =
    [
        new("bozza", "ospiti-fedeli", "Offerta TEST - Sconto primavera (BOZZA)",
            "<p>Caro ospite,</p><p>Ti offriamo uno sconto del 15% per soggiorni primaverili. <strong>QUESTA È UNA EMAIL DI TEST</strong>.</p>",
            false, CampaignStatus.Draft, -5, null, null, 0, 0, Scenario.CampaignDraft, PropertyKey: "villa-lago"),
        new("approvata", "ospiti-fedeli", "Novità TEST - Nuova struttura disponibile",
            "<p>Ciao,</p><p>Abbiamo una nuova villa sul lago disponibile per prenotazioni. <strong>QUESTA È UNA EMAIL DI TEST</strong>.</p>",
            false, CampaignStatus.Approved, -3, null, null, 0, 0, Scenario.CampaignApproved, PropertyKey: "villa-lago"),
        new("inviata", "ospiti-fedeli", "Grazie TEST - Fine estate",
            "<p>Grazie per averci scelto quest'estate! <strong>QUESTA È UNA EMAIL DI TEST</strong>.</p>",
            true, CampaignStatus.Sent, -10, -7, -7, 42, 3, Scenario.CampaignSent, PropertyKey: "villa-lago"),
    ];

    // Content of the studio: one e-mail written by the AI and reworked by a prompt and by hand, one post scheduled on the host's page with no
    // group, because a public post needs none, and one post about an event that speaks of no house. No photo, because the demo houses have none
    // that a network could fetch.
    public static IReadOnlyList<DemoMarketingAssetTemplate> MarketingStudioAssets { get; } =
    [
        new("email-autunno", "villa-lago", "ospiti-fedeli", "email", "Autunno sul lago TEST",
            new Marketing.MarketingCreative(
                Headline: "Il lago ti aspetta, anche in autunno",
                Preheader: "Un weekend lento con il 10% riservato a chi è già stato da noi (TEST)",
                Body: "Ciao,\n\nle giornate si accorciano e il lago diventa silenzioso: è il momento giusto per tornare.\n\nQUESTA È UNA EMAIL DI TEST.",
                CallToAction: "Scegli le date"),
            [
                new("ai", "Invito per l'autunno a chi è già stato da noi", "Torna sul lago quest'autunno TEST", new Marketing.MarketingCreative(
                    Headline: "Il lago in autunno ti aspetta",
                    Preheader: "Barche a riva, sentieri vuoti e il camino acceso: il 10% per chi è già stato da noi (TEST)",
                    Body: "Ciao,\n\nquando l'estate finisce il lago cambia volto: le barche tornano a riva, i sentieri si svuotano e la sera si accende il camino.\n\n"
                        + "È il momento giusto per un weekend lento, con il 10% riservato a chi è già stato da noi.\n\nQUESTA È UNA EMAIL DI TEST.",
                    CallToAction: "Scopri le date libere")),
                new("ai-refine", "Più calda e più breve", Content: new Marketing.MarketingCreative(
                    Headline: "Il lago ti aspetta, anche in autunno",
                    Preheader: "Un weekend lento con il 10% riservato a chi è già stato da noi (TEST)",
                    Body: "Ciao,\n\nil lago diventa silenzioso: è il momento giusto per tornare da noi.\n\nQUESTA È UNA EMAIL DI TEST.",
                    CallToAction: "Scopri le date libere")),
                new("manual", null),
            ],
            null, Scenario.MarketingStudioEmail),
        new("post-vendemmia", "villa-lago", null, "facebook", "Post vendemmia TEST",
            new Marketing.MarketingCreative(
                Headline: "Settembre sul lago",
                Body: "Cene in terrazza, acqua ancora tiepida e meno folla. POST DI TEST, non pubblicato.",
                CallToAction: "Scrivici per le date",
                Hashtags: ["lago", "autunno", "casazendemo"]),
            [new("ai", "Post per la fine dell'estate")],
            SocialPostStatus.Scheduled, Scenario.MarketingStudioSocial, PostInDays: 3),
        new("email-natale", "villa-lago", "ospiti-fedeli", "email", "Natale sul lago TEST",
            new Marketing.MarketingCreative(
                Headline: "Le feste sul lago, con calma",
                Preheader: "Tre notti tra il 27 dicembre e il 6 gennaio per chi è già stato da noi (TEST)",
                Body: "Ciao,\n\nquest'anno il lago si accende di luci e di silenzio: tre notti per staccare tra Natale e l'Epifania.\n\nQUESTA È UNA EMAIL DI TEST.",
                CallToAction: "Vedi le date"),
            [new("ai", "Invito per le feste a chi è già stato da noi")],
            null, Scenario.CampaignPendingApproval, SubmittedForApproval: true),
        new("post-evento-borgo", null, null, "facebook", "Festa del borgo TEST",
            new Marketing.MarketingCreative(
                Headline: "Sabato si fa festa in piazza",
                Body: "Musica, banchi del mercato e cena all'aperto nel borgo: ci vediamo in piazza! EVENTO DI TEST, post non pubblicato.",
                CallToAction: "Scrivici per saperne di più",
                Hashtags: ["festadelborgo", "casazendemo"]),
            [new("ai", "Post per la festa del borgo, senza parlare delle case")],
            null, Scenario.MarketingStudioBrand, SubjectKind: Marketing.MarketingSubjectKinds.Brand),
    ];

    public static IReadOnlyList<DemoArrivalAccessTemplate> ArrivalAccessExamples { get; } =
    [
        new("villa-lago", "arrivo-oggi-test", new TimeOnly(13, 30), GuestHostExtraStatus.Paid, Scenario.ArrivalAccess),
        new("villa-lago", "arrivo", new TimeOnly(12, 30), GuestHostExtraStatus.Requested, Scenario.ArrivalAccess),
    ];

    public static IReadOnlyList<DemoGuestExtraPaymentTemplate> GuestExtraPaymentExamples { get; } =
    [
        new("villa-lago", "arrivo", "Colazione in camera TEST", 18m, GuestHostExtraStatus.Requested, null, Scenario.GuestExtraPayAfterApproval),
        new("villa-lago", "arrivo", "Gita in kayak TEST", 45m, GuestHostExtraStatus.ReadyToPay, 30, Scenario.GuestExtraPayAfterApproval),
        new("villa-lago", "arrivo", "Set asciugamani extra TEST", 12m, GuestHostExtraStatus.Paid, null, Scenario.GuestExtraPayAfterApproval),
    ];

    public static IReadOnlyList<DemoGuestExtraRequestTemplate> GuestExtraRequestExamples { get; } =
    [
        new("villa-lago", "arrivo", "Early check-in TEST", 25m, GuestHostExtraStatus.Requested, GuestHostExtraCalendar.EarlyCheckIn,
            "Arriviamo con il volo delle 10, possiamo lasciare i bagagli? (TEST)", null, Scenario.GuestExtraRequestInbox),
        new("villa-lago", "arrivo", "Late check-out TEST", 20m, GuestHostExtraStatus.ReadyToPay, GuestHostExtraCalendar.LateCheckOut,
            null, null, Scenario.GuestExtraRequestInbox),
        new("villa-lago", "arrivo", "Cesto di benvenuto TEST", 30m, GuestHostExtraStatus.Paid, null, null, null, Scenario.GuestExtraRequestInbox),
        new("villa-lago", "arrivo", "Culla TEST", 15m, GuestHostExtraStatus.Declined, null, null, GuestExtraDeclineReason.NotReady,
            Scenario.GuestExtraRequestInbox),
    ];

    public static IReadOnlyList<DemoGuestExtraCartTemplate> GuestExtraCartExamples { get; } =
    [
        new("villa-lago", "arrivo", "Colazione italiana TEST", 12m, 2, false, Scenario.GuestExtrasCart),
        new("villa-lago", "arrivo", "Late check-out TEST", 30m, 1, true, Scenario.GuestExtrasCart),
    ];

    // With Features:BookingFlowAgreedTimes the late check-out paid by the guest moves the departure of the stay to its default time,
    // and the early check-in waiting for approval comes with its time already filled in.
    public static IReadOnlyList<DemoGuestExtraDefaultTimeTemplate> GuestExtraDefaultTimeExamples { get; } =
    [
        new("villa-lago", "arrivo", "Late check-out fino alle 13:00 TEST", 20m, GuestHostExtraCalendar.LateCheckOut, new TimeOnly(13, 0),
            GuestHostExtraStatus.Paid, Scenario.GuestExtraDefaultTime),
        new("villa-lago", "arrivo", "Early check-in dalle 12:00 TEST", 25m, GuestHostExtraCalendar.EarlyCheckIn, new TimeOnly(12, 0),
            GuestHostExtraStatus.Requested, Scenario.GuestExtraDefaultTime),
    ];

    public static IReadOnlyList<DemoStayOperationsTemplate> StayOperationsExamples { get; } =
    [
        new("villa-lago", "arrivo", new TimeOnly(12, 30), new TimeOnly(13, 0), GuestHostExtraStatus.Paid,
            "TEST Pulizie", new TimeOnly(14, 0), ServiceRequestStatus.PresoInCarico, Scenario.StayOperations),
    ];

    public static IReadOnlyList<DemoPropertyTemplate> Properties { get; } =
    [
        new(
            Key: "villa-lago",
            Name: "Villa del Lago (demo)",
            Place: new DemoPlace("Como", "013075", "LOM", "22100", "Via del Lungolago 12"),
            Description: "Annuncio di dimostrazione sul lago. Dati, CIN e documenti sono inventati e segnati come test.",
            Mode: RentalMode.Short,
            Publish: true,
            Bedrooms: 3,
            Bathrooms: 2,
            MaxGuests: 6,
            NightlyRate: 180m,
            CleaningFee: 40m,
            Cadastral: null,
            Scenarios: [Scenario.PublishedLombardia, Scenario.BookingUpcoming, Scenario.BookingPast, Scenario.GuidedCheckoutHistory, Scenario.BookingManualLight, Scenario.MenuCounters, Scenario.PropertyWizardFields, Scenario.PropertySiteProfile, Scenario.ListingChannelStates, Scenario.PropertyRoomsAndDiscounts, Scenario.StaySupplements, Scenario.CalendarDayRules, Scenario.CalendarClosedToSale, Scenario.IstatRegionCoverage, Scenario.AskGuideDraft, Scenario.PublicExactPosition],
            Position: new DemoPosition(45.813700m, 9.082200m),
            Profile: new DemoPropertyProfile(
                AccommodationType.HouseOrVilla, 5, 140, "Villa sul lago con giardino (demo)",
                new TimeOnly(15, 0), new TimeOnly(10, 0), SmokingPolicy.No, PetsPolicy.OnRequest, PartiesPolicy.No,
                new TimeOnly(22, 0), new TimeOnly(8, 0), 20m, ChildrenPolicy.Yes,
                ChildRateBands: [new ChildRateBand(0, 2, 0m), new ChildRateBand(3, 12, 15m), new ChildRateBand(13, 17, 25m)],
                PetFee: 30m,
                PetFeeUnit: PetFeeUnit.PerStay),
            SiteProfile: new SitePropertyProfileInput(
                FloorLevel: 0,
                RenovatedYear: 2022,
                EnergyClass: "C",
                EnergyIndex: 112.5m,
                AreaKind: null,
                ChildrenWelcome: true,
                CheckInTo: new TimeOnly(20, 0),
                VideoUrl: null,
                TourUrl: null,
                Zone: new LocalizedTextInput("Lungolago di Como (demo)", "Como lakefront (demo)"),
                Near: new LocalizedTextInput("A cinque minuti a piedi dal lago", "Five minutes on foot from the lake"),
                FloorNote: new LocalizedTextInput("Piano terra, senza scale", "Ground floor, no stairs"),
                OutdoorNote: new LocalizedTextInput("Giardino di 300 m² con accesso al lago", "300 m² garden with lake access"),
                CheckInMethod: new LocalizedTextInput("In autonomia, con cassetta a codice", "Self check-in with a code key box"),
                RulesNote: new LocalizedTextInput("Dimostrazione: silenzio dopo le 22.", "Demo: quiet after 10 pm."),
                Highlights:
                [
                    new SiteHighlightInput("sunset", new LocalizedTextInput("Vista sul lago", "Lake view"), new LocalizedTextInput("Tramonti dal giardino.", "Sunsets from the garden.")),
                    new SiteHighlightInput("trees", new LocalizedTextInput("Giardino privato", "Private garden"), null),
                    new SiteHighlightInput("key", new LocalizedTextInput("Check-in autonomo", "Self check-in"), null),
                ],
                SafetyNotes: [new LocalizedTextInput("Rilevatore di fumo", "Smoke detector"), new LocalizedTextInput("Estintore", "Fire extinguisher")],
                Tags: [],
                Translations: new Dictionary<string, ListingTextsInput>
                {
                    ["en"] = new ListingTextsInput(
                        Title: "Lake villa with garden (demo)",
                        Description: "Demo listing on the lake. Data, CIN and documents are invented and marked as test."),
                }),
            Pois:
            [
                new(PoiKind.Beach, "Lido di Como (demo)", "Como lido (demo)", PoiTravelMode.Walk, 6, CompassPoint.S, 450),
                new(PoiKind.Food, "Trattoria sul lungolago (demo)", "Lakefront trattoria (demo)", PoiTravelMode.Walk, 3, CompassPoint.SE, 250),
                new(PoiKind.Sight, "Funicolare per Brunate (demo)", "Brunate funicular (demo)", PoiTravelMode.Walk, 15, CompassPoint.NE, 1300),
                new(PoiKind.Transport, "Stazione di Como San Giovanni (demo)", "Como San Giovanni station (demo)", PoiTravelMode.Car, 10, CompassPoint.W, 3200),
            ],
            ChannelStates:
            [
                new("booking_xml", ChannelPublishStatus.Published, null, null, 3),
                new("airbnb_xml", ChannelPublishStatus.ToFix, "demo_photos_below_minimum", "Servono almeno cinque foto per questo canale (dimostrazione).", 5),
                new("expedia", ChannelPublishStatus.ManagedOnChannel, null, null, null),
            ],
            Rooms:
            [
                new(PropertyRoomType.Bedroom, [new RoomBed(BedType.Double, 1)]),
                new(PropertyRoomType.Bedroom, [new RoomBed(BedType.Double, 1)]),
                new(PropertyRoomType.Bedroom, [new RoomBed(BedType.Single, 2)]),
                new(PropertyRoomType.LivingRoom, [new RoomBed(BedType.SofaBed, 1)]),
            ],
            StayDiscounts:
            [
                new(7, 10m),
                new(28, 20m),
            ],
            DayRules:
            [
                new(50, Price: 260m, MinNights: 3),
                new(51, Price: 260m, MinNights: 3),
                new(52, ClosedToArrival: true),
                new(55, MaxNights: 5, MinAdvanceDays: 2),
                new(58, ClosedToDeparture: true),
                new(66, ClosedToSale: true),
                new(67, ClosedToSale: true),
            ],
            Bookings:
            [
                new("saldo-aperto-test", "Ospite", "Demo", "saldo.demo@example.com", 73, 2, BookingStatus.Confirmed,
                    Scenario.PaymentRecovery, BookingSource.Manual, AgreedTotal: 202m,
                    Payments: [new(PaymentMethod.BankTransfer, 202m, 0, PaymentStatus.Pending)]),
                new("arrivo", "Giulia", "Bianchi", "ospite.demo.arrivo@example.com", 14, 4, BookingStatus.Confirmed, Scenario.BookingUpcoming),
                new("verifica-da-riprendere", "Ada", "Esempio", "verifica.demo@example.com", 2, 1, BookingStatus.Confirmed,
                    Scenario.CheckInGuestReminder, BookingSource.Direct,
                    Guests: [new("Ada", "Esempio", StayGuestType.SingleGuest, 39)]),
                new(
                    "partenza-oggi-test", "Lena", "Prova", "test.partenza.oggi@example.com", -3, 3, BookingStatus.CheckedIn,
                    Scenario.DashboardPlanner, BookingSource.Manual,
                    Guests: [new("Lena", "Prova", StayGuestType.SingleGuest, 41)]),
                new(
                    "arrivo-oggi-test", "Piet", "Jansen", "test.arrivo.oggi@example.com", 0, 2, BookingStatus.Confirmed,
                    Scenario.TodayArrivalNeedsCheckIn, BookingSource.Manual,
                    Guests:
                    [
                        new("Piet", "Jansen", StayGuestType.HeadOfFamily, 52),
                        new("Mila", "Jansen", StayGuestType.FamilyMember, 50, BirthPlaceMissing: true),
                    ]),
                new(
                    "partito",
                    "Marco",
                    "Rossi",
                    "ospite.demo.partito@example.com",
                    -20,
                    4,
                    BookingStatus.CheckedOut,
                    Scenario.BookingPast,
                    Payments: [new(PaymentMethod.CashOnArrival, 760m, 20)],
                    GuidedCheckoutStarted: true),
                new(
                    "a-mano",
                    "Elena",
                    string.Empty,
                    "ospite.demo.a-mano@example.com",
                    40,
                    3,
                    BookingStatus.Confirmed,
                    Scenario.BookingManualLight,
                    BookingSource.Manual,
                    AgreedTotal: 500m,
                    PriceNote: "Concordato al telefono (dimostrazione)",
                    Payments: [new(PaymentMethod.BankTransfer, 500m, 0, PaymentStatus.Processing)]),
                // The demo guest of the mobile app (the account of the store reviewers, GuestAppEmail): three stays of the public checkout
                // (Source = Direct) so «Le mie prenotazioni» of the app has an upcoming one, a past one and a cancelled one to show. Paid
                // at the property (no online payment): nothing here reaches Stripe, and cancelling from the app refunds nothing.
                new(
                    "app-in-arrivo",
                    "Anna",
                    "Demo",
                    GuestAppEmail,
                    21,
                    3,
                    BookingStatus.Confirmed,
                    Scenario.GuestAppAccount,
                    BookingSource.Direct,
                    PaymentOption: PaymentOption.OnSite),
                new(
                    "app-passata",
                    "Anna",
                    "Demo",
                    GuestAppEmail,
                    -45,
                    4,
                    BookingStatus.CheckedOut,
                    Scenario.GuestAppAccount,
                    BookingSource.Direct,
                    PaymentOption: PaymentOption.OnSite,
                    Payments: [new(PaymentMethod.CashOnArrival, 760m, 45)]),
                new(
                    "app-annullata",
                    "Anna",
                    "Demo",
                    GuestAppEmail,
                    60,
                    2,
                    BookingStatus.Cancelled,
                    Scenario.GuestAppAccount,
                    BookingSource.Direct,
                    PaymentOption: PaymentOption.OnSite,
                    CancellationReason: BookingCancellationReason.GuestRequested),
                new("anno-prima-diretta", "Chiara", "Neri", "ospite.demo.anno-prima-1@example.com", -351, 4, BookingStatus.CheckedOut, Scenario.ReportYearOverYear, BookingSource.Direct),
                new("anno-prima-airbnb", "Pietro", "Gallo", "ospite.demo.anno-prima-2@example.com", -344, 3, BookingStatus.CheckedOut, Scenario.ReportYearOverYear, BookingSource.Airbnb),
                new("anno-prima-booking", "Sofie", "Peeters", "ospite.demo.anno-prima-3@example.com", -325, 5, BookingStatus.CheckedOut, Scenario.ReportYearOverYear, BookingSource.BookingCom),
                new(
                    "tassa-per-ospite",
                    "Laura",
                    "Conti",
                    "ospite.demo.tassa-ospiti@example.com",
                    30,
                    3,
                    BookingStatus.Confirmed,
                    Scenario.TouristTaxPerGuest,
                    BookingSource.Direct,
                    Guests:
                    [
                        new("Laura", "Conti", StayGuestType.HeadOfFamily, 45),
                        new("Paolo", "Conti", StayGuestType.FamilyMember, 47, TouristTaxExemptionReason.ResidentCode),
                        new("Sara", "Conti", StayGuestType.FamilyMember, 10),
                    ]),
                new(
                    "crm-ritorno-passato",
                    "Sofia",
                    "Marchetti",
                    "sofia.marchetti.demo@example.com",
                    -70,
                    3,
                    BookingStatus.CheckedOut,
                    Scenario.CrmProfiles,
                    BookingSource.Direct,
                    PaymentOption: PaymentOption.OnSite,
                    Phone: "+39 333 0000555",
                    Payments: [new(PaymentMethod.BankTransfer, 580m, 72)]),
                new(
                    "costi-airbnb",
                    "Katharina",
                    "Brandt",
                    "ospite.demo.costi-1@example.com",
                    -28,
                    3,
                    BookingStatus.CheckedOut,
                    Scenario.ReportChannelCosts,
                    BookingSource.Airbnb,
                    Ota: new DemoOtaTemplate(
                        "TEST-OCT-7201",
                        Commission: 69.60m,
                        Net: 510.40m,
                        Paid: 580.00m,
                        Balance: 0.00m,
                        CompanyCollect: true,
                        CommissionIncludedInPayments: true)),
                new(
                    "costi-booking",
                    "Luca",
                    "Moretti",
                    "ospite.demo.costi-2@example.com",
                    -25,
                    3,
                    BookingStatus.CheckedOut,
                    Scenario.ReportChannelCosts,
                    BookingSource.BookingCom,
                    Ota: new DemoOtaTemplate(
                        "TEST-OCT-7202",
                        Commission: 87.00m,
                        Net: 493.00m,
                        Paid: 580.00m,
                        Balance: 0.00m,
                        CompanyCollect: false,
                        CommissionIncludedInPayments: false)),
                new(
                    "costi-diretta",
                    "Ines",
                    "Duarte",
                    "ospite.demo.costi-3@example.com",
                    -22,
                    2,
                    BookingStatus.CheckedOut,
                    Scenario.ReportChannelCosts,
                    BookingSource.Direct,
                    Payments: [new(PaymentMethod.CreditCard, 400m, 30, Card: new DemoPaymentProviderTemplate(6.25m, 393.75m))]),
                new(
                    "incassi-carta",
                    "Valeria",
                    "Monti",
                    "ospite.demo.incassi-1@example.com",
                    -16,
                    3,
                    BookingStatus.CheckedOut,
                    Scenario.ReportCollections,
                    BookingSource.Direct,
                    Payments: [new(PaymentMethod.CreditCard, 580m, 25, Card: new DemoPaymentProviderTemplate(8.95m, 571.05m))]),
                new(
                    "incassi-annullata",
                    "Elio",
                    "Sartori",
                    "ospite.demo.incassi-5@example.com",
                    8,
                    3,
                    BookingStatus.Cancelled,
                    Scenario.ReportCollections,
                    BookingSource.Direct,
                    CancellationReason: BookingCancellationReason.GuestRequested,
                    Payments: [new(PaymentMethod.CreditCard, 580m, 14, PaymentStatus.PartiallyRefunded, 400m, new DemoPaymentProviderTemplate(8.95m, 571.05m))]),
                new(
                    "incassi-contanti",
                    "Dario",
                    "Fabbri",
                    "ospite.demo.incassi-2@example.com",
                    -12,
                    3,
                    BookingStatus.CheckedOut,
                    Scenario.ReportCollections,
                    BookingSource.Manual,
                    AgreedTotal: 500m,
                    PriceNote: "Concordato al telefono (dimostrazione)",
                    Payments: [new(PaymentMethod.BankTransfer, 200m, 14), new(PaymentMethod.CashOnArrival, 300m, 12)]),
                new(
                    "incassi-saldo-canale",
                    "Joana",
                    "Silva",
                    "ospite.demo.incassi-3@example.com",
                    -9,
                    3,
                    BookingStatus.CheckedOut,
                    Scenario.ReportCollections,
                    BookingSource.BookingCom,
                    Ota: new DemoOtaTemplate("TEST-OCT-7101", Paid: 200.00m, Balance: 380.00m, CompanyCollect: false, CommissionIncludedInPayments: false)),
                new(
                    "incassi-acconto",
                    "Nadia",
                    "Ricci",
                    "ospite.demo.incassi-4@example.com",
                    3,
                    3,
                    BookingStatus.Confirmed,
                    Scenario.ReportCollections,
                    BookingSource.Direct,
                    Payments:
                    [
                        new(PaymentMethod.CreditCard, 580m, 6, PaymentStatus.Failed),
                        new(PaymentMethod.CreditCard, 200m, 1, Card: new DemoPaymentProviderTemplate(3.25m, 196.75m)),
                    ]),
            ]),
        new(
            Key: "appartamento-brera",
            Name: "Appartamento Brera (demo)",
            Place: new DemoPlace("Milano", "015146", "LOM", "20121", "Via Brera 18"),
            Description: "Annuncio di dimostrazione a Milano. Dati, CIN e documenti sono inventati e segnati come test.",
            Mode: RentalMode.Short,
            Publish: true,
            Bedrooms: 1,
            Bathrooms: 1,
            MaxGuests: 3,
            NightlyRate: 140m,
            CleaningFee: 30m,
            Cadastral: null,
            Scenarios: [Scenario.PublishedLombardia, Scenario.TouristTaxPaid, Scenario.DocumentArchive],
            Profile: new DemoPropertyProfile(
                AccommodationType.Apartment, 2, 55, null,
                new TimeOnly(14, 0), new TimeOnly(11, 0), SmokingPolicy.OutdoorsOnly, PetsPolicy.No, PartiesPolicy.No,
                new TimeOnly(22, 0), new TimeOnly(8, 0), null),
            // NF-100: three finished stays of Milano. Two carry the tourist tax the engine records (3 EUR a person a night: invented, like the rest
            // of the demo) and the third comes from a channel with none, so the summary of the comune shows an amount owed, a part of it paid
            // (TouristTaxRemittances) and a stay counted apart, never taken as a tax of zero.
            Bookings:
            [
                new("tassa-versata", "Irene", "Valli", "ospite.demo.tassa-1@example.com", -75, 3, BookingStatus.CheckedOut, Scenario.TouristTaxPaid, BookingSource.Direct, TouristTax: 18.00m),
                new("tassa-da-versare", "Omar", "Haddad", "ospite.demo.tassa-2@example.com", -50, 2, BookingStatus.CheckedOut, Scenario.TouristTaxPaid, BookingSource.Direct, TouristTax: 12.00m),
                new("tassa-senza-importo", "Katja", "Novak", "ospite.demo.tassa-3@example.com", -30, 2, BookingStatus.CheckedOut, Scenario.TouristTaxPaid, BookingSource.Airbnb),
                // NF-81 (Scenario.InvoiceData): a finished direct stay, paid at the property, for which the guest asked for an invoice at the online
                // check-in and the host completed the data of the company. Invented like the rest: a VAT number with a valid check digit, an
                // address at example.com, TEST in the name.
                new(
                    "fattura-azienda",
                    "Luca",
                    "Ferri",
                    "ospite.demo.fattura@example.com",
                    -12,
                    2,
                    BookingStatus.CheckedOut,
                    Scenario.InvoiceData,
                    BookingSource.Direct,
                    PaymentOption: PaymentOption.OnSite,
                    InvoiceData: new DemoInvoiceData(
                        InvoiceRecipientKind.Company,
                        "Demo Viaggi S.r.l. (TEST)",
                        "12345678903",
                        "IT12345678903",
                        "Via Brera",
                        "18",
                        "20121",
                        "Milano",
                        "MI",
                        "ABC1234",
                        "fatture.demo@pec.example.com",
                        InvoiceDataSource.Host)),
                new(
                    "richiesta-da-approvare-test", "Tomas", "Prova", "test.richiesta.approvare@example.com", 2, 2, BookingStatus.Pending,
                    Scenario.DashboardPlanner, BookingSource.Direct, PaymentOption: PaymentOption.OnSite),
                // E27/F01/US01/T01 (Scenario.BookingFourOrigins, NF-123): one stay for each origin the host reads on the booking list, in the nights ahead of the reset. A
                // portal (Airbnb, with its reservation on the channel manager), the site of the agency by a link of the agency (the attribution of the link) and by a
                // reservation of its booking engine (the attribution the import writes), CasaZen's own site (no attribution) and a stay the host entered. Invented, like the rest.
                new(
                    "origine-portale",
                    "Ingrid",
                    "Lindqvist",
                    "ospite.demo.origine-1@example.com",
                    6,
                    2,
                    BookingStatus.Confirmed,
                    Scenario.BookingFourOrigins,
                    BookingSource.Airbnb,
                    Ota: new DemoOtaTemplate("TEST-OCT-7701", Paid: 120.00m, CommissionIncludedInPayments: false)),
                new(
                    "origine-sito-agenzia",
                    "Matteo",
                    "Pellegrini",
                    "ospite.demo.origine-2@example.com",
                    10,
                    3,
                    BookingStatus.Confirmed,
                    Scenario.BookingFourOrigins,
                    BookingSource.Direct,
                    PaymentOption: PaymentOption.OnSite,
                    Attribution: new DemoAttributionTemplate(
                        BookingAttribution.AgencySiteSource, "link", "estate-2026", "www.agenzia-test.example.com")),
                new(
                    "origine-motore-agenzia",
                    "Beatrice",
                    "Sala",
                    "ospite.demo.origine-3@example.com",
                    16,
                    2,
                    BookingStatus.Confirmed,
                    Scenario.BookingFourOrigins,
                    BookingSource.Direct,
                    Ota: new DemoOtaTemplate("TEST-OCT-7702", Paid: 200.00m),
                    Attribution: new DemoAttributionTemplate(BookingAttribution.OctorateBookingEngineSource)),
                new(
                    "origine-sito-casazen",
                    "Giacomo",
                    "Donati",
                    "ospite.demo.origine-4@example.com",
                    22,
                    2,
                    BookingStatus.Confirmed,
                    Scenario.BookingFourOrigins,
                    BookingSource.Direct,
                    PaymentOption: PaymentOption.OnSite),
                new(
                    "origine-manuale",
                    "Vittoria",
                    "Neri",
                    "ospite.demo.origine-5@example.com",
                    28,
                    2,
                    BookingStatus.Confirmed,
                    Scenario.BookingFourOrigins,
                    BookingSource.Manual,
                    AgreedTotal: 300m,
                    PriceNote: "Concordato al telefono (dimostrazione)"),
            ]),
        new(
            Key: "casa-trastevere",
            Name: "Casa Trastevere (demo)",
            Place: new DemoPlace("Roma", "058091", "LAZ", "00153", "Via della Lungaretta 42"),
            Description: "Annuncio di dimostrazione a Roma. Dati, CIN e documenti sono inventati e segnati come test.",
            Mode: RentalMode.Short,
            Publish: true,
            Bedrooms: 2,
            Bathrooms: 1,
            MaxGuests: 4,
            NightlyRate: 160m,
            CleaningFee: 35m,
            Cadastral: null,
            HouseGuide: new GuestHouseGuide
            {
                CheckInHours = "Arrivo dalle 14:00 alle 20:00 (orario di TEST per la dimostrazione).",
                Content = new GuestGuideContent(
                    [new GuestGuideSection(Guid.Parse("a3658652-cd04-4051-b513-168b304dd6e7"), "Raccolta differenziata",
                        "I contenitori per carta, vetro e organico sono nel cortile, accanto alla porta della cucina.")], [])
                {
                    Layout = new()
                    {
                        ["a3658652-cd04-4051-b513-168b304dd6e7"] = [new("paragraph", [
                            new(Size: "I contenitori per ".Length), new(Size: "carta, vetro e organico".Length, Style: 1),
                            new(Size: " sono nel cortile, accanto alla porta della cucina.".Length)])],
                    },
                },
            },
            Scenarios: [Scenario.GuestGuideSections, Scenario.AssistantSourcesConflict, Scenario.PublishedLazio, Scenario.AlloggiatiRegistered, Scenario.InstitutionalSenderSettings],
            Profile: new DemoPropertyProfile(
                AccommodationType.Apartment, 3, 70, "Casa nel cuore di Trastevere (demo)",
                new TimeOnly(15, 0), new TimeOnly(10, 30), SmokingPolicy.No, PetsPolicy.Yes, PartiesPolicy.OnRequest,
                new TimeOnly(23, 0), new TimeOnly(7, 0), 15m),
            Bookings:
            [
                new("past-guest-roma", "Francesca", "Romano", "francesca.demo@example.com", -15, 5, BookingStatus.CheckedOut, Scenario.AlloggiatiRegistered),
                new("anno-prima-roma", "Elisa", "Fontana", "ospite.demo.anno-prima-4@example.com", -380, 5, BookingStatus.CheckedOut, Scenario.ReportYearOverYear, BookingSource.Direct),
                // NF-40, NF-45: the check-in wizard in the four states of a stay (departed, no-show, arrived, expected) and one stay whose data
                // the host still has to complete (a birth place missing, a document expired before the arrival: a warning, never a block).
                new(
                    "checkin-partito", "Sara", "Galli", "ospite.demo.checkin-1@example.com", -7, 2, BookingStatus.CheckedOut,
                    Scenario.CheckInWizardDeparted, BookingSource.Direct,
                    Guests: [new("Sara", "Galli", StayGuestType.SingleGuest, 41)]),
                new(
                    "checkin-mancato-arrivo", "Tomas", "Lind", "ospite.demo.checkin-2@example.com", -4, 1, BookingStatus.Confirmed,
                    Scenario.CheckInWizardNoShow, BookingSource.Direct,
                    Guests: [new("Tomas", "Lind", StayGuestType.SingleGuest, 29)],
                    NoShow: true),
                new(
                    "checkin-arrivato", "Bianca", "Ferri", "ospite.demo.checkin-3@example.com", -1, 3, BookingStatus.CheckedIn,
                    Scenario.CheckInWizardArrived, BookingSource.Direct,
                    Guests:
                    [
                        new("Bianca", "Ferri", StayGuestType.HeadOfFamily, 38),
                        new("Leo", "Ferri", StayGuestType.FamilyMember, 9),
                    ]),
                new(
                    "checkin-atteso", "Nina", "Russo", "ospite.demo.checkin-4@example.com", 4, 2, BookingStatus.Confirmed,
                    Scenario.CheckInWizardExpected, BookingSource.Direct,
                    Guests:
                    [
                        new("Nina", "Russo", StayGuestType.HeadOfGroup, 45),
                        new("Ada", "Conti", StayGuestType.GroupMember, 44),
                    ]),
                new(
                    "checkin-da-completare", "Piet", "Jansen", "ospite.demo.checkin-5@example.com", 9, 2, BookingStatus.Confirmed,
                    Scenario.CheckInWizardIncomplete, BookingSource.Direct,
                    Guests:
                    [
                        new("Piet", "Jansen", StayGuestType.HeadOfFamily, 52, DocumentExpired: true),
                        new("Mila", "Jansen", StayGuestType.FamilyMember, 50, BirthPlaceMissing: true),
                    ]),
                new(
                    "crm-ritorno-in-arrivo",
                    "Sofia",
                    "Marchetti",
                    "sofia.marchetti.demo@example.com",
                    30,
                    3,
                    BookingStatus.Confirmed,
                    Scenario.CrmProfiles,
                    BookingSource.Direct,
                    PaymentOption: PaymentOption.OnSite,
                    Phone: "+39 333 0000555"),
                // NF-77, NF-74 (Scenario.BookingOtaAmounts): a booking of Airbnb as the import leaves it, with all the amounts of the channel and the
                // flags (the channel collects, and the portal pays net of its commission): the amounts section reads in full. Octorate gives net and
                // balance only when a documented field has them, so the sparse one at Attico Firenze shows how a missing figure reads.
                new(
                    "ota-airbnb-importata",
                    "Lena",
                    "Vogel",
                    "ospite.demo.ota-1@example.com",
                    14,
                    3,
                    BookingStatus.Confirmed,
                    Scenario.BookingOtaAmounts,
                    BookingSource.Airbnb,
                    Ota: new DemoOtaTemplate(
                        "TEST-OCT-7001",
                        Commission: 61.80m,
                        Net: 453.20m,
                        Paid: 515.00m,
                        Balance: 0.00m,
                        CompanyCollect: true,
                        CommissionIncludedInPayments: true)),
                new(
                    "ota-sincronizzata",
                    "Paul",
                    "Dupont",
                    "ospite.demo.ota-3@example.com",
                    20,
                    2,
                    BookingStatus.Confirmed,
                    Scenario.BookingOtaAmounts,
                    BookingSource.Direct,
                    PaymentOption: PaymentOption.OnSite,
                    Ota: new DemoOtaTemplate(
                        "TEST-OCT-7003",
                        Sync: new DemoOctorateSyncTemplate(OctorateSyncState.Synced, OctorateSyncOperation.Create))),
                // A booking the host entered, whose change Octorate refused because the reservation changed there: a conflict, with the stay Octorate
                // holds (one day later, one guest fewer) so the host sees both versions before they choose.
                new(
                    "ota-conflitto",
                    "Irene",
                    "Sala",
                    "ospite.demo.ota-4@example.com",
                    24,
                    2,
                    BookingStatus.Confirmed,
                    Scenario.BookingOtaAmounts,
                    BookingSource.Manual,
                    Ota: new DemoOtaTemplate(
                        "TEST-OCT-7004",
                        Sync: new DemoOctorateSyncTemplate(
                            OctorateSyncState.Conflict,
                            OctorateSyncOperation.Update,
                            Services.OctorateSyncErrorCodes.ReservationChanged,
                            VersionCheckInShiftDays: 1,
                            VersionGuests: 1))),
            ]),
        new(
            Key: "bilocale-navigli",
            Name: "Bilocale Navigli (demo)",
            Place: new DemoPlace("Milano", "015146", "LOM", "20144", "Alzaia Naviglio Grande 14"),
            Description: "Immobile di dimostrazione in locazione lunga, con dati catastali inventati.",
            Mode: RentalMode.Long,
            Publish: false,
            Bedrooms: 1,
            Bathrooms: 1,
            MaxGuests: 0,
            NightlyRate: 0m,
            CleaningFee: 0m,
            Cadastral: new DemoCadastral("12", "345", "6", "A/2", 450m),
            Scenarios: [Scenario.LongStayCadastral, Scenario.LandlordBankLink, Scenario.TenantMaintenanceRequest],
            Bookings: []),
        new(
            Key: DraftKey,
            Name: "Monolocale in attivazione (demo)",
            Place: new DemoPlace("Como", "013075", "LOM", "22100", "Via Borgovico 4"),
            Description: "Annuncio lasciato in bozza per mostrare il percorso di attivazione. Manca il CIN, i documenti e la checklist.",
            Mode: RentalMode.Short,
            Publish: false,
            Bedrooms: 0,
            Bathrooms: 1,
            MaxGuests: 2,
            NightlyRate: 90m,
            CleaningFee: 20m,
            Cadastral: null,
            Scenarios: [Scenario.ActivationPending],
            Profile: new DemoPropertyProfile(
                AccommodationType.RoomOrSuite, 1, 28, null,
                null, null, null, null, null,
                null, null, null),
            Bookings: []),
        new(
            Key: "attico-firenze",
            Name: "Attico Firenze (demo)",
            Place: new DemoPlace("Firenze", "048017", "TOS", "50122", "Via dei Calzaiuoli 8"),
            Description: "Annuncio di dimostrazione a Firenze. Dati, CIN e documenti sono inventati e segnati come test.",
            Mode: RentalMode.Short,
            Publish: true,
            Bedrooms: 2,
            Bathrooms: 2,
            MaxGuests: 5,
            NightlyRate: 200m,
            CleaningFee: 45m,
            Cadastral: null,
            Scenarios: [Scenario.AgencyPropertiesCrossRegion],
            Bookings:
            [
                new("airbnb-ical", "Thomas", "Schmidt", "thomas.demo@example.com", 7, 3, BookingStatus.Confirmed, Scenario.BookingOtaIcal, BookingSource.Airbnb),
                new("verifica-confronto-incerto", "Lorenzo", "Prova", "ospite.demo.verifica-1@example.com", 1, 2, BookingStatus.Confirmed,
                    Scenario.IdentityVerificationQueue, BookingSource.Direct, Guests: [new("Lorenzo", "Prova", StayGuestType.SingleGuest, 41)]),
                new("verifica-aiuto-operatore", "Hanna", "Berg", "ospite.demo.verifica-2@example.com", 3, 2, BookingStatus.Confirmed,
                    Scenario.IdentityVerificationQueue, BookingSource.Direct, Guests: [new("Hanna", "Berg", StayGuestType.SingleGuest, 67)]),
                new("verifica-consenso-negato", "Diego", "Ramos", "ospite.demo.verifica-3@example.com", 12, 3, BookingStatus.Confirmed,
                    Scenario.IdentityVerificationQueue, BookingSource.Direct, Guests: [new("Diego", "Ramos", StayGuestType.SingleGuest, 29)]),
                new("anno-prima-firenze", "Hugo", "Martin", "ospite.demo.anno-prima-5@example.com", -358, 3, BookingStatus.CheckedOut, Scenario.ReportYearOverYear, BookingSource.Airbnb),
                new(
                    "crm-prenotazione-ota",
                    "Hans",
                    "Weber",
                    "hans.weber.demo@example.com",
                    20,
                    2,
                    BookingStatus.Confirmed,
                    Scenario.CrmProfiles,
                    BookingSource.BookingCom),
                new(
                    "ota-booking-sparsa",
                    "Marta",
                    "Kowalska",
                    "ospite.demo.ota-2@example.com",
                    30,
                    2,
                    BookingStatus.Confirmed,
                    Scenario.BookingOtaAmounts,
                    BookingSource.BookingCom,
                    Ota: new DemoOtaTemplate("TEST-OCT-7002", Paid: 100.00m, CommissionIncludedInPayments: false)),
            ]),
        new(
            Key: "loft-torino",
            Name: "Loft Torino (demo)",
            Place: new DemoPlace("Torino", "001272", "PIE", "10123", "Via Garibaldi 25"),
            Description: "Annuncio di dimostrazione a Torino. Dati, CIN e documenti sono inventati e segnati come test.",
            Mode: RentalMode.Short,
            Publish: true,
            Bedrooms: 1,
            Bathrooms: 1,
            MaxGuests: 2,
            NightlyRate: 120m,
            CleaningFee: 25m,
            Cadastral: null,
            Scenarios: [Scenario.AgencyPropertiesCrossRegion, Scenario.CheckInRejected],
            Bookings:
            [
                new("rejected-guest", "Paolo", "Neri", "paolo.demo@example.com", -5, 2, BookingStatus.CheckedOut, Scenario.CheckInRejected),
                // NF-88, NF-89 (Scenario.CrmProfiles): a customer of the public checkout who was shown the soft opt-in notice and whose booking is
                // confirmed: the contact is on soft opt-in (art. 130 c. 4 Codice privacy), marketable with the unsubscribe in every message.
                new(
                    "crm-cliente-diretto",
                    "Chiara",
                    "Fontana",
                    "chiara.fontana.demo@example.com",
                    10,
                    2,
                    BookingStatus.Confirmed,
                    Scenario.CrmProfiles,
                    BookingSource.Direct,
                    PaymentOption: PaymentOption.OnSite,
                    SoftOptInNotice: true),
                // Scenario.CrmProfiles: a direct customer whose address no longer receives mail. The reset puts it on the suppression list as a
                // permanent bounce, the way the provider's event would, so the card shows «E-mail non consegnate» and not an opt-out.
                new(
                    "crm-email-non-consegnata",
                    "Davide",
                    "Marino",
                    "davide.marino.demo@example.com",
                    -40,
                    3,
                    BookingStatus.CheckedOut,
                    Scenario.CrmProfiles,
                    BookingSource.Direct,
                    SoftOptInNotice: true,
                    UndeliverableEmail: true),
            ]),
        new(
            Key: "villa-lugano",
            Name: "Villa Lugano (demo)",
            Place: new DemoPlace("Lugano", "999999", "TIC", "6900", "Via Nassa 15"),
            Description: "Annuncio di dimostrazione a Lugano, Ticino. Dati, CIN e documenti sono inventati e segnati come test.",
            Mode: RentalMode.Short,
            Publish: true,
            Bedrooms: 4,
            Bathrooms: 3,
            MaxGuests: 8,
            NightlyRate: 250m,
            CleaningFee: 60m,
            Cadastral: null,
            Scenarios: [Scenario.AgencyPropertiesCrossRegion],
            Bookings: []),
        new(
            Key: "chalet-locarno",
            Name: "Chalet Locarno (demo)",
            Place: new DemoPlace("Locarno", "999998", "TIC", "6600", "Via della Motta 8"),
            Description: "Annuncio di dimostrazione a Locarno, Ticino. Dati, CIN e documenti sono inventati e segnati come test.",
            Mode: RentalMode.Short,
            Publish: true,
            Bedrooms: 3,
            Bathrooms: 2,
            MaxGuests: 6,
            NightlyRate: 190m,
            CleaningFee: 50m,
            Cadastral: null,
            Scenarios: [Scenario.AgencyPropertiesCrossRegion],
            Bookings: []),
        // casazen/backend#979 (Scenario.SwissGuestRegistration): the one demo flat that is Swiss for the product, as a Swiss flat is stored: country CH, the postal code 6900 and the city, NO
        // municipality (the resolver derives Lugano, canton TI, from them), a TEST structure number of the Ticino portal and none of the Italian data (no ISTAT code, CIN, regional document or
        // safety checklist: the status of a Swiss property asks none). The two flats of Ticino above are Italian-model properties for the agency scenario and do not exercise any Swiss flow.
        new(
            Key: SwissFlatKey,
            Name: "Appartamento Lugano (demo)",
            Place: new DemoPlace("Lugano", string.Empty, string.Empty, "6900", "Via Canova 12"),
            Description: "Annuncio di dimostrazione a Lugano, Ticino, per la notifica degli ospiti alla polizia cantonale. Dati inventati e segnati come test.",
            Mode: RentalMode.Short,
            Publish: true,
            Bedrooms: 2,
            Bathrooms: 1,
            MaxGuests: 4,
            NightlyRate: 180m,
            CleaningFee: 40m,
            Cadastral: null,
            Scenarios: [Scenario.SwissGuestRegistration, Scenario.CheckInFollowUp],
            Bookings:
            [
                new(
                    "ticino-arrivo-ieri",
                    "Erika",
                    "Muster",
                    "ospite.demo.ticino-1@example.com",
                    -1,
                    3,
                    BookingStatus.Confirmed,
                    Scenario.SwissGuestRegistration,
                    BookingSource.Direct,
                    PaymentOption: PaymentOption.OnSite,
                    Guests:
                    [
                        new(
                            "Erika",
                            "Muster",
                            StayGuestType.HeadOfFamily,
                            44,
                            Swiss: new DemoSwissGuestTemplate(
                                "Svizzera",
                                "Svizzera",
                                GuestDocumentType.IdentityCard,
                                "TEST-CH-ID-0001",
                                "Zurigo",
                                new DemoSwissHome("Bahnhofstrasse 12", "8001", "Zürich", "Svizzera"))),
                        new(
                            "Hans",
                            "Muster",
                            StayGuestType.FamilyMember,
                            46,
                            Swiss: new DemoSwissGuestTemplate(
                                "Germania",
                                "Germania",
                                GuestDocumentType.Passport,
                                "TEST-DE-PASS-0002",
                                "Berlino",
                                new DemoSwissHome("Bahnhofstrasse 12", "8001", "Zürich", "Svizzera"))),
                    ]),
                new("ticino-checkin-incompleto", "Ada", "Esempio", "checkin.demo@example.com",
                    2, 2, BookingStatus.Confirmed, Scenario.CheckInFollowUp, BookingSource.Direct),
            ],
            Swiss: new DemoSwissProperty(SwissFlatStructureId)),
        new(
            Key: "appartamento-napoli",
            Name: "Appartamento Napoli (demo)",
            Place: new DemoPlace("Napoli", "063049", "CAM", "80134", "Via Toledo 156"),
            Description: "Annuncio di dimostrazione a Napoli. Dati, CIN e documenti sono inventati e segnati come test.",
            Mode: RentalMode.Short,
            Publish: true,
            Bedrooms: 2,
            Bathrooms: 1,
            MaxGuests: 4,
            NightlyRate: 150m,
            CleaningFee: 35m,
            Cadastral: null,
            Scenarios: [Scenario.AgencyPropertiesCrossRegion],
            Bookings:
            [
                new(
                    "crm-telefono-condiviso-1",
                    "Elisa",
                    "Moretti",
                    "elisa.moretti.demo@example.com",
                    -40,
                    3,
                    BookingStatus.CheckedOut,
                    Scenario.CrmProfiles,
                    BookingSource.Direct,
                    PaymentOption: PaymentOption.OnSite,
                    Phone: CrmSharedPhone),
                new(
                    "crm-telefono-condiviso-2",
                    "Paolo",
                    "Riva",
                    "paolo.riva.demo@example.com",
                    25,
                    2,
                    BookingStatus.Confirmed,
                    Scenario.CrmProfiles,
                    BookingSource.Direct,
                    PaymentOption: PaymentOption.OnSite,
                    Phone: CrmSharedPhone),
                // NF-52 (Scenario.ComplianceTrafficLight): a finished stay for which the host uploaded the receipt of the Alloggiati communication of the
                // arrival day (an invented one-page PDF): the proof is archived, so the stay reads green.
                new(
                    "semaforo-ricevuta",
                    "Hana",
                    "Sato",
                    "ospite.demo.semaforo-2@example.com",
                    -10,
                    2,
                    BookingStatus.CheckedOut,
                    Scenario.ComplianceTrafficLight,
                    BookingSource.Direct,
                    PaymentOption: PaymentOption.OnSite,
                    Guests: [new("Hana", "Sato", StayGuestType.SingleGuest, 34)],
                    Compliance: new DemoComplianceTemplate(ReceiptArchived: true)),
            ]),
        new(
            Key: "villa-amalfi",
            Name: "Villa Amalfi (demo)",
            Place: new DemoPlace("Amalfi", "065006", "CAM", "84011", "Via Lorenzo d'Amalfi 3"),
            Description: "Annuncio di dimostrazione ad Amalfi. Dati, CIN e documenti sono inventati e segnati come test.",
            Mode: RentalMode.Short,
            Publish: true,
            Bedrooms: 3,
            Bathrooms: 2,
            MaxGuests: 6,
            NightlyRate: 220m,
            CleaningFee: 55m,
            Cadastral: null,
            Scenarios: [Scenario.AgencyPropertiesCrossRegion],
            Bookings:
            [
                new("booking-com-ical", "Marie", "Dubois", "marie.demo@example.com", 21, 5, BookingStatus.Confirmed, Scenario.BookingOtaIcal, BookingSource.BookingCom),
                new("anno-prima-amalfi", "Lucia", "Esposito", "ospite.demo.anno-prima-6@example.com", -344, 5, BookingStatus.CheckedOut, Scenario.ReportYearOverYear, BookingSource.BookingCom),
                new(
                    "lista-ospiti-primo-soggiorno",
                    "Giulia",
                    "Bassi",
                    "giulia.bassi.demo@example.com",
                    -120,
                    3,
                    BookingStatus.CheckedOut,
                    Scenario.GuestListInsights,
                    BookingSource.Direct,
                    PaymentOption: PaymentOption.OnSite),
                new(
                    "lista-ospiti-ritorno",
                    "Giulia",
                    "Bassi",
                    "giulia.bassi.demo@example.com",
                    5,
                    3,
                    BookingStatus.Confirmed,
                    Scenario.GuestListInsights,
                    BookingSource.Direct,
                    PaymentOption: PaymentOption.OnSite),
                new(
                    "crm-consenso-checkin",
                    "Marco",
                    "Pellegrini",
                    "marco.pellegrini.demo@example.com",
                    12,
                    2,
                    BookingStatus.Confirmed,
                    Scenario.CrmProfiles,
                    BookingSource.Direct,
                    PaymentOption: PaymentOption.OnSite,
                    CheckInMarketingConsent: true),
                new(
                    "crm-checkin-soft-opt-in",
                    "Sara",
                    "Colombo",
                    "sara.colombo.demo@example.com",
                    -60,
                    3,
                    BookingStatus.CheckedOut,
                    Scenario.CrmCheckInSoftOptIn,
                    CheckInSoftOptIn: true),
                new(
                    "crm-checkin-opposizione",
                    "Luca",
                    "Ferrari",
                    "luca.ferrari.demo@example.com",
                    -55,
                    2,
                    BookingStatus.CheckedOut,
                    Scenario.CrmCheckInSoftOptIn,
                    CheckInSoftOptIn: true,
                    CheckInObjection: true),
                new(
                    "semaforo-affidato",
                    "Greta",
                    "Lindqvist",
                    "ospite.demo.semaforo-1@example.com",
                    0,
                    3,
                    BookingStatus.CheckedIn,
                    Scenario.ComplianceTrafficLight,
                    BookingSource.Direct,
                    PaymentOption: PaymentOption.OnSite,
                    Guests:
                    [
                        new("Greta", "Lindqvist", StayGuestType.HeadOfFamily, 39),
                        new("Olof", "Lindqvist", StayGuestType.FamilyMember, 41),
                    ],
                    Compliance: new DemoComplianceTemplate(GuestsEntrusted: true)),
            ],
            // NF-52: the host chose the channel manager as the sender of the police and ISTAT communications of this house and said it saw «Activated» in
            // the Octorate panel, so the connection reads as declared and the yellow stay above is the only item to look at.
            ComplianceSender: new DemoComplianceSenderTemplate(ComplianceSenderType.ChannelManager)),
        // NF-46, ADR-037-R3: a house in an invented comune (ISTAT 999990, a code no real comune has, so the demo channel rule below touches
        // no stay of a real comune). The comune has no official rate: the demo host declared one (with an invented source), and an Airbnb stay
        // there is collected by the channel, so the host has nothing to collect while the amounts per guest are kept.
        new(
            Key: "casa-borgo-prova",
            Name: "Casa Borgo di Prova (demo)",
            Place: new DemoPlace("Borgo di Prova (TEST)", "999990", "LOM", "20000", "Via di Prova 1"),
            Description: "Casa di dimostrazione in un comune inventato, per l'imposta di soggiorno riscossa dal canale. Tutto è segnato come test.",
            Mode: RentalMode.Short,
            Publish: false,
            Bedrooms: 1,
            Bathrooms: 1,
            MaxGuests: 2,
            NightlyRate: 95m,
            CleaningFee: 25m,
            Cadastral: null,
            Scenarios: [Scenario.TouristTaxChannelCollected],
            Bookings:
            [
                new(
                    "canale-riscuote",
                    "Jonas",
                    "Berg",
                    "ospite.demo.canale@example.com",
                    45,
                    2,
                    BookingStatus.Confirmed,
                    Scenario.TouristTaxChannelCollected,
                    BookingSource.Airbnb,
                    Guests:
                    [
                        new("Jonas", "Berg", StayGuestType.HeadOfGroup, 34),
                        new("Emma", "Berg", StayGuestType.GroupMember, 33),
                    ]),
            ],
            DeclaredTouristTaxRate: new DemoDeclaredTouristTaxRate(
                2.00m,
                MaxNights: 5,
                MinimumAge: 14,
                SourceNote: "Delibera di prova del comune (TEST): importo inventato per la dimostrazione.")),

        // E10/F01/US01/T04 (Scenario.OnboardingActivation): three short-rent houses of the activation with Octorate, left unpublished (the
        // activation is about the channel manager, not the booking site). OnboardingActivations below says which listing is confirmed on the test
        // connection and which flow is activated: the bookings flow is active on the first, ready to activate on the second, and waits for the
        // listing to be confirmed on the third.
        new(
            Key: "attivazione-attiva",
            Name: "Casa Attiva (demo)",
            Place: new DemoPlace("Como", "013075", "LOM", "22100", "Via Volta 10"),
            Description: "Casa di dimostrazione dell'attivazione con il tuo channel manager: il flusso delle prenotazioni è attivo. Tutto è segnato come test.",
            Mode: RentalMode.Short,
            Publish: false,
            Bedrooms: 1,
            Bathrooms: 1,
            MaxGuests: 2,
            NightlyRate: 110m,
            CleaningFee: 25m,
            Cadastral: null,
            Scenarios: [Scenario.OnboardingActivation],
            Bookings: []),
        new(
            Key: "attivazione-da-attivare",
            Name: "Casa da attivare (demo)",
            Place: new DemoPlace("Milano", "015146", "LOM", "20121", "Via Solferino 7"),
            Description: "Casa di dimostrazione dell'attivazione con il tuo channel manager: tutto pronto, il flusso delle prenotazioni è da attivare. Tutto è segnato come test.",
            Mode: RentalMode.Short,
            Publish: false,
            Bedrooms: 1,
            Bathrooms: 1,
            MaxGuests: 3,
            NightlyRate: 120m,
            CleaningFee: 25m,
            Cadastral: null,
            Scenarios: [Scenario.OnboardingActivation],
            Bookings: []),
        new(
            Key: "attivazione-da-collegare",
            Name: "Casa da collegare (demo)",
            Place: new DemoPlace("Roma", "058091", "LAZ", "00186", "Via del Governo Vecchio 3"),
            Description: "Casa di dimostrazione dell'attivazione con il tuo channel manager: l'annuncio non è ancora confermato sul channel manager. Tutto è segnato come test.",
            Mode: RentalMode.Short,
            Publish: false,
            Bedrooms: 1,
            Bathrooms: 1,
            MaxGuests: 2,
            NightlyRate: 100m,
            CleaningFee: 20m,
            Cadastral: null,
            Scenarios: [Scenario.OnboardingActivation],
            Bookings: []),
    ];

    public static IReadOnlyList<DemoStaffTemplate> StaffMembers { get; } =
    [
        new("sofia-conte", "Sofia", "Conte", "sofia.staff@example.com", "+39 340 1234567", OrgRole.Collaborator, Scenario.StaffCollaborator),
        new("marco-galli", "Marco", "Galli", "marco.staff@example.com", "+39 341 7654321", OrgRole.Collaborator, Scenario.StaffCollaborator),
    ];

    public static IReadOnlyList<DemoSupplierTemplate> Suppliers { get; } =
    [
        new("pulizie-express", "Pulizie Express DEMO", "Servizio pulizie di fiducia (DEMO)", "info@pulizieexpress.example.com",
            "+39 342 9988776", true, Scenario.TrustedSupplier, AutoAcceptRegulars: true),
        new("giardini-delega", "TEST Giardini Lario", "Portale gestito dall’agenzia per conto del fornitore (DEMO)", "giardini.delega@example.com",
            "+39 342 7778899", true, Scenario.SupplierDelegatedAccess, DelegatedAccess: true),
        new("biancheria-lugano", "TEST Lavanderia Lugano", "Noleggio set lenzuola e asciugamani", "biancheria@example.com",
            "+41 00 000 0000", true, Scenario.PublicSupplierService),
        new("pulizie-toscana", "TEST Pulizie Toscana", "Pulizie in tutta la Toscana (DEMO)", "toscana@example.com",
            "+39 342 1112233", false, Scenario.SupplierCoverageAreas, CoverageRegions: ["09"]),
        new("manutenzioni-milano", "TEST Manutenzioni Milano", "Manutenzioni entro 20 km da Milano (DEMO)", "milano20@example.com",
            "+39 342 4445566", false, Scenario.SupplierCoverageAreas, CoverageRadius: new SupplierRadiusArea("015146", 20)),
        new("manutenzioni-lombardia", "TEST Manutenzioni Lombardia", "Manutenzioni in tutta la Lombardia (DEMO)", "lombardia@example.com",
            "+39 342 4445567", false, Scenario.SupplierCoverageAreas, CoverageRegions: ["03"]),
    ];

    public static IReadOnlyList<DemoCheckInTemplate> CheckIns { get; } =
    [
        new("pending-verification", "villa-lago", "arrivo", "Pending", null, false, false, Scenario.CheckInPending),
        new("reminder-identity", "villa-lago", "verifica-da-riprendere", "Pending", null, true, false,
            Scenario.CheckInGuestReminder, ConsentVersion: "TEST-biometric-consent-v1"),
        new("biometric-passed", "attico-firenze", "airbnb-ical", "Completed", BiometricOutcome.Accept, true, false, Scenario.CheckInBiometricPassed, Method: VerificationMethod.Biometric, VerifiedGuestPosition: 0),
        new("operator-verified", "villa-amalfi", "booking-com-ical", "Completed", BiometricOutcome.Escalate, true, true, Scenario.CheckInOperatorVerified),
        new("rejected", "loft-torino", "rejected-guest", "Rejected", BiometricOutcome.Reject, false, false, Scenario.CheckInRejected),

        new(
            "identity-verified",
            "casa-trastevere",
            "checkin-atteso",
            "Completed",
            BiometricOutcome.Accept,
            true,
            false,
            Scenario.CheckInIdentityVerified,
            Method: VerificationMethod.Biometric,
            ConsentVersion: "TEST-biometric-consent-v1",
            LockCodeChannels: [Services.AccessCodeReleaseChannels.CheckInScreen, Services.AccessCodeReleaseChannels.Email],
            VerifiedGuestPosition: 0),
    ];

    /// <summary>
    /// Alloggiati reports demo: reports in all states including SentReceiptPending with a fake receipt.
    /// </summary>
    public static IReadOnlyList<DemoAlloggiatiTemplate> AlloggiatiReports { get; } =
    [
        new("sent-receipt-pending", "villa-lago", "partito", RegistrationStatus.SentToProvider, true, false, Scenario.AlloggiatiSentReceiptPending),
        new("registered", "casa-trastevere", "past-guest-roma", RegistrationStatus.Registered, true, true, Scenario.AlloggiatiRegistered),
    ];

    // The operator desk: a guest approved by hand after showing the document at the door, a guest still waiting for the new photo they were asked,
    // and a rejection taken back when a readable document arrived on WhatsApp.
    public static IReadOnlyList<DemoIdentityRegisterTemplate> IdentityRegisterExamples { get; } =
    [
        new("approved-in-person", "villa-amalfi", "booking-com-ical", IdentityRegisterActions.Approved, IdentityVerificationMethods.InPerson,
            "TEST documento visto alla consegna delle chiavi", [Services.AccessCodeReleaseChannels.OperatorShown], Scenario.IdentityVerificationRegister),
        new("new-photo-requested", "villa-lago", "arrivo", IdentityRegisterActions.NewPhotoRequested, null,
            "TEST selfie sfocato, chiesta una nuova foto", ["email"], Scenario.IdentityVerificationRegister),
        new("reopened-after-rejection", "villa-lago", "arrivo", IdentityRegisterActions.Reopened, null,
            "TEST l'ospite ha mandato su WhatsApp un documento leggibile", [], Scenario.IdentityVerificationRegister),
    ];

    // Three verifications waiting for the operator, one for each way a check-in reaches a person: the face comparison was uncertain (selfie and
    // document to compare), the guest asked for help (nothing to compare: the operator verifies by hand) and the guest refused the biometric consent
    // (the document only).
    public static IReadOnlyList<DemoPendingVerificationTemplate> PendingVerifications { get; } =
    [
        new("verifica-confronto-incerto", "attico-firenze", DemoPendingVerificationKind.UncertainMatch, Scenario.IdentityVerificationQueue),
        new("verifica-aiuto-operatore", "attico-firenze", DemoPendingVerificationKind.GuestAskedForHelp, Scenario.IdentityVerificationQueue),
        new("verifica-consenso-negato", "attico-firenze", DemoPendingVerificationKind.ConsentRefused, Scenario.IdentityVerificationQueue),
    ];

    public static IReadOnlyList<DemoStatementTemplate> Statements { get; } =
    [
        new("statement-2026-09", "mario-rossi", 9, 2026, StatementStatus.Published, 2500.00m, 375.00m, 2125.00m, Scenario.StatementPublished),
    ];

    public static IReadOnlyList<DemoWithholdingTemplate> WithholdingSummaries { get; } =
    [
        new("withholding-2026-q3", "mario-rossi", 3, 2026, 1200.00m, 240.00m, Scenario.WithholdingSummary),
    ];

    public static IReadOnlyList<DemoF24Template> F24Records { get; } =
    [
        new("f24-2026-09", "mario-rossi", 9, 2026, 240.00m, "1001", Scenario.F24Record),
    ];

    public static IReadOnlyList<DemoWireBatchTemplate> WireBatches { get; } =
    [
        new("batch-2026-10", 10, 2026, WireBatchStatus.Generated, 4, 8500.00m, Scenario.WireBatchGenerated),
    ];

    public static IReadOnlyList<DemoRoutineTemplate> Routines { get; } =
    [
        new(
            "checkin-todo",
            "Promemoria arrivo (TEST)",
            RoutineEventType.BeforeCheckin,
            2,
            [new DemoRoutineAction(RoutineActionType.CreateActivity, """{"text":"Controlla l'arrivo e le chiavi (DEMO)","dueInDays":1}""")],
            true,
            Scenario.RoutineActive),
        new(
            "checkout-followup",
            "Dopo il check-out (TEST)",
            RoutineEventType.BeforeCheckout,
            1,
            [
                new DemoRoutineAction(RoutineActionType.Wait, """{"hours":2}"""),
                new DemoRoutineAction(RoutineActionType.CreateActivity, """{"text":"Controlla la casa dopo la partenza (TEST)","dueInDays":1}"""),
            ],
            true,
            Scenario.RoutineTestMode),

        // Request the departure cleaning when arrival is recorded.
        new(
            "pulizia-al-checkout",
            "Pulizia al check-out (DEMO)",
            RoutineEventType.CheckinOccurred,
            0,
            [new DemoRoutineAction(RoutineActionType.CreateCleaningRequest, "{}")],
            false,
            Scenario.CleaningAtCheckout),

        new(
            "controllo-biancheria",
            "Controllo biancheria dopo soggiorni di almeno 4 notti (TEST)",
            RoutineEventType.AfterCheckout,
            0,
            [new DemoRoutineAction(RoutineActionType.CreateActivity, """{"text":"Verifica la biancheria dopo la pulizia (TEST)","dueInDays":0}""")],
            true,
            Scenario.RoutinePausedLinenCheck,
            Active: false,
            ConditionJson: """{"version":"1.0","groups":[{"operator":"AND","rules":[{"fieldId":"stayDuration","operator":"greaterThan","value":3}]}]}"""),

        // E26/F01/US01/T01: the ready routine «Richiesta di recensione»: an offset of one day after the check-out time of the property on its own clock; in test mode, because
        // the guests of the showcase are invented and nothing is sent to them.
        new(
            "review-request",
            "Richiesta di recensione (TEST)",
            RoutineEventType.AfterCheckout,
            1,
            [new DemoRoutineAction(RoutineActionType.RequestReview, "{}")],
            true,
            Scenario.RoutineReviewRequest),

        new(
            "messaggio-arrivo",
            "Messaggio di arrivo (TEST)",
            RoutineEventType.BeforeCheckin,
            1,
            [new DemoRoutineAction(RoutineActionType.MessageToGuest, $$"""{"templateId":"{{MessageTemplatePlaceholderId}}"}""")],
            false,
            Scenario.ScheduledMessages,
            MessageTemplateKey: "istruzioni-arrivo-it"),

        // Off: with the agents on it is a step of a flow that worked once and was paused, and a routine rests with the flow that holds it.
        new(
            "chiavi-prima-dell-arrivo",
            "Chiavi pronte prima dell'arrivo (TEST)",
            RoutineEventType.BeforeCheckin,
            1,
            [new DemoRoutineAction(RoutineActionType.CreateActivity, """{"text":"Prepara le chiavi per l'arrivo (DEMO)","dueInDays":1}""")],
            false,
            Scenario.AgentFlowTodo,
            Active: false),
    ];

    public const string MessageTemplatePlaceholderId = "00000000-0000-4000-8000-0000000000e5";

    public static IReadOnlyList<DemoCleaningSetupTemplate> CleaningSetups { get; } =
    [
        new("villa-lago-fornitore", "villa-lago", PropertyCleanerKind.Supplier, "pulizie-express", null, 6500, new TimeOnly(11, 0), 120, Scenario.CleaningAtCheckout),
        new("casa-trastevere-fornitore", "casa-trastevere", PropertyCleanerKind.Supplier, "pulizie-express", null, 3500, null, null, Scenario.CleaningAtCheckout),
    ];

    /// <summary>
    /// Popup alerts of the demo host (NF-08, ADR-025): one open and one snoozed, so the queue of the host shows an alert at once and has
    /// another one coming back later. They are written for the owner of the org at reset, point at the demo stays and houses by key
    /// (<see cref="DemoPopupAlertTemplate.PropertyKey"/>, <see cref="DemoPopupAlertTemplate.BookingKey"/>) and carry no text and no
    /// personal data: a type, a reference and an urgency, like every alert.
    /// </summary>
    public static IReadOnlyList<DemoPopupAlertTemplate> PopupAlerts { get; } =
    [
        new("check-in-da-completare", AlertType.CheckInPending, "villa-lago", "arrivo", AlertUrgency.High, null, Scenario.PopupAlerts),
        new("bozza-da-completare", AlertType.ComplianceIssue, DraftKey, null, AlertUrgency.Normal, 3, Scenario.PopupAlerts),
    ];

    /// <summary>
    /// Wizard drafts demo (ADR-024): one half-filled draft of the demo host (a manual booking left at the guest step), so that the screens
    /// that resume a draft have one to show. The typed data is invented (the guest is <c>@example.com</c> and the name says TEST); the
    /// reset splits it as the service does, so the guest's name, e-mail and phone are stored encrypted and the rest in clear. Saved two days
    /// ago: inside the 30 days a draft is kept, so the retention does not take it the night after a reset.
    /// </summary>
    public static IReadOnlyList<DemoWizardDraftTemplate> WizardDrafts { get; } =
    [
        new(
            "prenotazione-a-meta",
            WizardType.BookingCreate,
            """{"step":"ospite","nights":3,"guestCount":2,"guestName":"Ospite Demo (TEST)","guestEmail":"ospite.demo.bozza@example.com","guestPhone":"+390000000000","notes":"Bozza di dimostrazione: prenotazione a mano lasciata a metà."}""",
            -2,
            Scenario.WizardDrafts),
    ];

    public static IReadOnlyList<DemoTouristTaxRemittanceTemplate> TouristTaxRemittances { get; } =
    [
        new(
            "versamento-milano",
            "appartamento-brera",
            -90,
            -60,
            18.00m,
            -55,
            "Bonifico di prova (TEST)",
            "Versamento di dimostrazione con ricevuta inventata (TEST).",
            Scenario.TouristTaxPaid),
    ];

    /// <summary>
    /// Partners of the marketplace catalog (E09/F01, NF-54, NF-59): one partner that is obviously test data (TEST in its name, an example address,
    /// texts in Italian and English that say so), visible to every plan and country, so the Partners group of a test environment is not empty. It is
    /// platform data like every partner, entered by the showcase because the admin screens that enter one are not built yet; the showcase creates it
    /// only if the catalog has no partner with that code, and the reset of the org that created it deletes it.
    /// </summary>
    public static IReadOnlyList<DemoMarketplacePartnerTemplate> MarketplacePartners { get; } =
    [
        new(
            "partner-di-prova",
            "partner-di-prova-test",
            "Partner di prova (TEST)",
            MarketplacePartnerJob.Cleaning,
            0,
            "https://example.com/",
            MarketplaceCostInvoicer.Partner,
            [Casazen.Core.Suppliers.ServiceCategories.Cleaning],
            new DemoMarketplacePartnerText(
                "Una scheda di prova per vedere come appare un partner (TEST).",
                "Per chi vuole vedere un esempio di scheda del marketplace (TEST).",
                "Scheda di dimostrazione con dati inventati: non è un servizio reale e non porta a un sito vero (TEST).",
                "Nessun requisito: è una scheda di prova.\nIl sito è un indirizzo di esempio.",
                "Nessun costo reale: scheda di prova (TEST).",
                "Nessun dato viene condiviso: è una scheda di prova (TEST).",
                "Per disattivarlo basta dichiarare di averlo spento (TEST).",
                "Apri il sito di esempio e torna qui: è una guida di prova (TEST).",
                [new DemoMarketplaceFaq("Questa scheda è reale?", "No: è una scheda di dimostrazione con dati inventati (TEST).")]),
            new DemoMarketplacePartnerText(
                "A test card to see how a partner looks (TEST).",
                "For anyone who wants to see an example of a marketplace card (TEST).",
                "Demonstration card with invented data: it is not a real service and does not lead to a real site (TEST).",
                "No requirements: it is a test card.\nThe site is an example address.",
                "No real cost: test card (TEST).",
                "No data is shared: it is a test card (TEST).",
                "To turn it off it is enough to declare that you switched it off (TEST).",
                "Open the example site and come back here: this is a test guide (TEST).",
                [new DemoMarketplaceFaq("Is this card real?", "No: it is a demonstration card with invented data (TEST).")]),
            Scenario.MarketplacePartnersVisible),
    ];

    /// <summary>
    /// What the demo host declared activated on the marketplace (E09/F01, NF-56): the partner of <see cref="MarketplacePartners"/>, activated on its own
    /// site and declared by the host a few days ago, so the Active tab shows an integration whose status the host declared and Octorate did not prove.
    /// Written for the org at reset, marked as showcase data (<c>TestDataEntities.MarketplaceActivation</c>), deleted by the next reset.
    /// </summary>
    public static IReadOnlyList<DemoMarketplaceActivationTemplate> MarketplaceActivations { get; } =
    [
        new("attivazione-dichiarata", "partner-di-prova", -3, Scenario.MarketplaceActivationDeclared),
    ];

    public static readonly (string Scenario, string Contact, string Body) WhatsAppExample =
        (Scenario.WhatsAppConversation, "Fornitore pulizie TEST", "TEST: la pulizia di domani è confermata.");

    public static readonly (string Caption, string ContentType, string Base64) WhatsAppExamplePhoto =
        ("TEST: foto del bagno pulito", "image/png",
            "iVBORw0KGgoAAAANSUhEUgAAADAAAAAgCAIAAADbtmxLAAAAPklEQVR42u3VoREAIBAEsa8IQX+0i0JQwnsc7kRmtoC4rX1uVAUEBAQE9IDGmlEBAQEBAQH9gtweCAgIKBzUtddJdaaZtlQAAAAASUVORK5CYII=");

    /// <summary>
    /// The conversations of the hub of messages (E05/F02/US01/T01, NF-61, NF-64), written for the org at reset next to the stays they are about:
    /// the guest of a direct stay of the villa who asks to arrive early and has had no answer (a conversation to answer, one message unread); a guest
    /// of Airbnb about the stay at Casa Borgo di Prova, who got an answer and wrote again (a conversation of a channel, linked to its booking); and a
    /// request of Booking.com for the villa, with no booking yet; and a request of Vrbo that the assistant answered (its row says «Inviato con AI», not «Da rispondere»).
    /// Everything in them is invented and says TEST; the conversations of the channels are
    /// rows of the copy that the sync would write (<c>OtaMessageThread</c>, <c>OtaMessage</c>), with no connection to a channel manager behind them.
    /// Marked as showcase data (<c>TestDataEntities.OtaMessageThread</c>, <c>GuestThread</c>), deleted by the next reset.
    /// </summary>
    public static IReadOnlyList<DemoMessageThreadTemplate> MessageThreads { get; } =
    [
        new(
            "diretta-arrivo-anticipato",
            DemoMessageThreadKind.Direct,
            "villa-lago",
            "tassa-per-ospite",
            null,
            null,
            [
                new(true, 190, "Buongiorno (TEST): possiamo arrivare un’ora prima del check-in? Grazie."),
            ],
            Scenario.MessageHub),
        new(
            "airbnb-prenotazione",
            DemoMessageThreadKind.OtaReservation,
            "casa-borgo-prova",
            "canale-riscuote",
            OtaChannel.Airbnb,
            "Jonas B. (TEST)",
            [
                new(true, 2900, "Hello (TEST)! Is there a parking space near the house?", Read: true),
                new(false, 2800, "Hello Jonas (TEST), yes: there is free parking right in front of the house."),
                new(true, 75, "Perfect, thank you (TEST)! What time can we check in?"),
            ],
            Scenario.MessageHub),
        new(
            "booking-richiesta",
            DemoMessageThreadKind.OtaRequest,
            "villa-lago",
            null,
            OtaChannel.Booking,
            "Marta R. (TEST)",
            [
                new(true, 1500, "Buonasera (TEST): la villa è libera dal 3 al 10 agosto? Siamo in quattro."),
            ],
            Scenario.MessageHub),
        new(
            "vrbo-richiesta-assistente",
            DemoMessageThreadKind.OtaRequest,
            "villa-lago",
            null,
            OtaChannel.Vrbo,
            "Lena K. (TEST)",
            [
                new(true, 600, "Hello (TEST)! Is there a cot for a baby?", Read: true),
                new(false, 590, "Hello Lena (TEST), yes: a cot is available on request at no extra cost.", Origin: MessageOrigin.Assistant),
            ],
            Scenario.MessageHub),
    ];

    /// <summary>
    /// The reviews of the demo (E05/F06/US01/T03, NF-69, AI-06), written for the org at reset next to the past stays of the house they are about: the review of a direct stay on the booking site
    /// (the host has not answered) and the one of an Airbnb stay (a row of the copy the sync would write, with no connection to a channel manager behind it), each with the draft of the reply
    /// waiting in the approval queue (an item of type <c>ReviewReply</c>, written by the assistant, never sent). Everything in them is invented and says TEST; the drafts keep the rules of a
    /// reply (no promise of money, no mention of an AI, no link). Marked as showcase data (<c>TestDataEntities.Review</c>, <c>OtaReview</c>, <c>ApprovalQueueItem</c>), deleted by the next reset.
    /// </summary>
    public static IReadOnlyList<DemoReviewTemplate> Reviews { get; } =
    [
        new(
            "recensione-diretta",
            DemoReviewKind.Direct,
            "appartamento-brera",
            "tassa-da-versare",
            5m,
            "Appartamento curatissimo e host gentile (TEST): ci siamo trovati benissimo, torneremo volentieri.",
            45,
            "Grazie di cuore per le belle parole (TEST)! Siamo felici che il soggiorno vi sia piaciuto e speriamo di rivedervi presto.",
            Scenario.Reviews),
        new(
            "recensione-airbnb",
            DemoReviewKind.Airbnb,
            "appartamento-brera",
            "tassa-senza-importo",
            4m,
            "Posizione ottima (TEST), casa pulita; la sera si sente un po’ il rumore della strada.",
            26,
            "Grazie per la recensione (TEST)! Teniamo conto del suggerimento sul rumore e ci auguriamo di ospitarvi di nuovo.",
            Scenario.Reviews),
    ];

    /// <summary>
    /// The message templates of the demo host (E05/F02/US02/T02, NF-63), written for the org at reset: a welcome in Italian, the same welcome in
    /// English, and a reminder of the departure, then the two of the scheduled messages (the arrival instructions and the thanks with the review). Together they use the thirteen variables a
    /// template may have (guest, house, booking code, the dates and the times of the stay, the host, and the check-in method, the check-in link, the access code, the address and the review
    /// link), so a client can try them on a conversation of the hub and in the new message. Invented and saying TEST, they point
    /// at no house and no stay; a template the host already has with the same name and language is left alone. Marked as showcase data
    /// (<c>TestDataEntities.MessageTemplate</c>), deleted by the next reset.
    /// </summary>
    public static IReadOnlyList<DemoHostMessageTemplate> HostMessageTemplates { get; } =
    [
        new(
            "benvenuto-it",
            "Benvenuto (TEST)",
            "it",
            "Buongiorno {{guest_name}}, benvenuto a {{property_name}}! L'arrivo è previsto il {{check_in_date}} dalle {{check_in_time}}. Per qualsiasi dubbio scrivimi pure qui. A presto, {{host_name}} (TEST)",
            Scenario.MessageTemplates),
        new(
            "welcome-en",
            "Welcome (TEST)",
            "en",
            "Hello {{guest_name}}, welcome to {{property_name}}! We expect you on {{check_in_date}} from {{check_in_time}}. If you have any question just write to me here. See you soon, {{host_name}} (TEST)",
            Scenario.MessageTemplates),
        new(
            "partenza-it",
            "Promemoria partenza (TEST)",
            "it",
            "Ciao {{guest_name}}, un promemoria per la partenza da {{property_name}}: prenotazione {{booking_code}}, check-out il {{check_out_date}} entro le {{check_out_time}}. Grazie e buon viaggio! (TEST)",
            Scenario.MessageTemplates),

        new(
            "istruzioni-arrivo-it",
            "Istruzioni di arrivo (TEST)",
            "it",
            "Ciao {{guest_name}}, ecco come arrivare a {{property_name}} ({{property_address}}): {{check_in_method}}. Puoi fare il check-in online qui: {{check_in_link}}. Il codice della serratura è {{access_code}}. A presto, {{host_name}} (TEST)",
            Scenario.MessageTemplates),
        new(
            "grazie-recensione-it",
            "Grazie e recensione (TEST)",
            "it",
            "Grazie {{guest_name}} per aver soggiornato a {{property_name}}! Se ti va, racconta com'è andata: {{review_link}} (TEST)",
            Scenario.MessageTemplates),
        new(
            "portale-ospiti-it",
            "Link del portale ospiti (TEST)",
            "it",
            "Ciao {{guest_name}}, grazie per aver prenotato {{property_name}}! Qui trovi tutto quello che ti serve per il soggiorno: {{guest_portal_link}} (TEST)",
            Scenario.MessageTemplates),
    ];

    /// <summary>
    /// The scheduled messages of the demo host (E05/F07/US01/T02, NF-71), written for the org at reset on three direct stays of two houses: one planned (the stay of four days from now at Casa Trastevere,
    /// in Roma), one held back for the access code (the stay of thirty days from now at Villa del Lago, which has its check-in method written but no code of the lock, so the variable the stay lacks is
    /// the code), and one that the owner skipped (the stay of thirty days from now at Casa Trastevere). Each is for the routine «Messaggio di arrivo (TEST)» and is planned at the moment the plan would
    /// give it, so the plan finds the rows where it would have written them and does not write them twice. With the module off (the default) nothing is planned or sent and nobody reads them. Marked as
    /// showcase data (<c>TestDataEntities.ScheduledMessage</c>), deleted by the next reset.
    /// </summary>
    public static IReadOnlyList<DemoScheduledMessageTemplate> ScheduledMessages { get; } =
    [
        new("arrivo-pianificato", "casa-trastevere", "checkin-atteso", "messaggio-arrivo", ScheduledMessageStatus.Scheduled, null, Scenario.ScheduledMessages),
        new(
            "arrivo-trattenuto",
            "villa-lago",
            "tassa-per-ospite",
            "messaggio-arrivo",
            ScheduledMessageStatus.Blocked,
            ScheduledMessageReasons.VariableMissing(Casazen.Core.Services.MessageTemplateRenderer.AccessCodeVariable),
            Scenario.ScheduledMessages),
        new("arrivo-saltato", "casa-trastevere", "crm-ritorno-in-arrivo", "messaggio-arrivo", ScheduledMessageStatus.Skipped, ScheduledMessageReasons.Person, Scenario.ScheduledMessages),
    ];

    /// <summary>
    /// The profile of the issuer of the documents of the demo organization (E06/F02/US02, E11/F01/US01, FIS-02, NF-82): complete, so the wizard opens on
    /// an answered setting and the settings page has data to show. Invented like the rest (TEST in the name, a plausible address in Milano), with CasaZen
    /// as the issuer (the only mode since 2026-11-14) and the prudent defaults of the profile (stay at the rate of the rule, cleaning with the stay, the
    /// default series, no automatic issue). Written for the org at reset only when the org has no profile (there is one per org, and a real one is never
    /// touched), marked as showcase data (<c>TestDataEntities.FiscalIssuerProfile</c>) and deleted by the next reset.
    /// </summary>
    public static IReadOnlyList<DemoFiscalIssuerProfileTemplate> FiscalIssuerProfiles { get; } =
    [
        new(
            "emittente-demo",
            DocumentIssuerMode.CasaZen,
            DocumentRegime.VatOrdinary,
            "Casa Demo S.r.l. (TEST)",
            "Via Brera",
            "18",
            "20121",
            "Milano",
            "MI",
            "RF01",
            -5,
            Scenario.FiscalIssuerProfile),
    ];

    /// <summary>
    /// The channel rules of the tourist tax (NF-46, ADR-037-R3): platform data like every rule, so the showcase writes only the one of the
    /// invented comune of <c>casa-borgo-prova</c> (ISTAT 999990, which no real comune has: no real stay is ever touched), with an example source
    /// and a note that says it is test data. Created only when no rule exists for the channel and the comune, deleted by the reset of the org
    /// that created it.
    /// </summary>
    public static IReadOnlyList<DemoTouristTaxChannelRuleTemplate> TouristTaxChannelRules { get; } =
    [
        new(
            "airbnb-borgo-prova",
            "casa-borgo-prova",
            BookingSource.Airbnb,
            TouristTaxCollector.Channel,
            "https://example.com/tassa-di-soggiorno-borgo-di-prova",
            "Regola di prova (TEST): fonte inventata, il comune non esiste.",
            Scenario.TouristTaxChannelCollected),
    ];

    public static IReadOnlyList<DemoWelcomeLinkTemplate> WelcomeLinks { get; } =
    [
        new("benvenuto-villa-lago", "villa-lago", CrmWelcomeToken, Scenario.CrmWelcomeLink),
    ];

    public static IReadOnlyList<DemoImportedContactTemplate> ImportedContacts { get; } =
    [
        new(
            "importato-consenso",
            "villa-lago",
            "Ilaria Importata TEST",
            "ilaria.importata.demo@example.com",
            GuestContactLegalBasis.Consent,
            Scenario.CrmImportedToConfirm),
        new(
            "importato-cliente-passato",
            "villa-lago",
            "Marco Importato TEST",
            "marco.importato.demo@example.com",
            GuestContactLegalBasis.SoftOptIn,
            Scenario.CrmImportedToConfirm),
    ];

    public static IReadOnlyList<DemoWelcomeLeadTemplate> WelcomeLeads { get; } =
    [
        new("benvenuto-lead-villa-lago", "villa-lago", "Giulia Benvenuto TEST", "giulia.benvenuto.demo@example.com", Scenario.CrmWelcomeLead),
    ];

    /// <summary>
    /// The activation of CasaZen with Octorate of the demo org (E10/F01/US01/T04): a connected test connection (an account that says TEST and no
    /// token: nothing can be called with it, and a job of the connector that tries finds no token and marks it lost), the confirmed listings of two
    /// houses on it, the bookings flow activated on the first, and one part of the plan deferred with its "To do". Written at reset only when the
    /// org has no connection of its own in the environment (the houses and the deferred part are written anyway), marked with the onboarding
    /// constants of <c>TestDataEntities</c> and deleted by the next reset.
    /// </summary>
    public static IReadOnlyList<DemoOnboardingActivationTemplate> OnboardingActivations { get; } =
    [
        new(
            Key: "attivazione-octorate",
            AccountId: "TEST-DEMO-OCTORATE",
            Properties:
            [
                new("attivazione-attiva", "TEST-ACC-ATTIVA", [OnboardingFlow.Bookings]),
                new("attivazione-da-attivare", "TEST-ACC-DA-ATTIVARE", []),
                new("attivazione-da-collegare", null, []),
            ],
            DeferredPart: OnboardingPartKey.Listings,
            RemindInDays: 3,
            Scenario: Scenario.OnboardingActivation),
    ];

    public static IReadOnlyList<DemoOctoratePreparationTemplate> OctoratePreparationExamples { get; } =
    [
        new("TEST-ACC-1", null, OctoratePreparationStatus.WaitingForLicense, null, Scenario.OctoratePreparation),
        new("TEST-ACC-2", "TEST-TICKET-01", OctoratePreparationStatus.WaitingForLicense, "cm_auth_failed", Scenario.OctorateAgencyConsent,
            OctoratePreparationOperation.ReadAccommodation, 403),
        new("TEST-ACC-3", "TEST-TICKET-01", OctoratePreparationStatus.WaitingForLicense, "octorate_preparation_license_inactive", Scenario.OctoratePreparation),
        new("TEST-ACC-4", "TEST-TICKET-01", OctoratePreparationStatus.Ready, null, Scenario.OctoratePreparation),
    ];

    // Names of price list 3.8. Pro and Scale stay readable for the workspaces that still hold them, marked as no longer sold.
    public static IReadOnlyList<DemoPlanNameTemplate> PlanCatalogV38Examples { get; } =
    [
        new(PlanTier.Starter, "Host Base", Legacy: false, Scenario.PlanCatalogV38),
        new(PlanTier.Agency, "Agency Base", Legacy: false, Scenario.PlanCatalogV38),
        new(PlanTier.Pro, "Pro", Legacy: true, Scenario.PlanCatalogV38),
    ];

    public static IReadOnlyList<DemoPropertyOwnershipTemplate> OwnerListShareExamples { get; } =
    [
        .. PropertyOwnerships.Where(o => o.Scenario == Scenario.OwnerShares).Select(o => o with { Scenario = Scenario.OwnerListShares }),
    ];

    public static IReadOnlyList<DemoPaymentLedgerTotalTemplate> PaymentLedgerTotalExamples { get; } =
    [
        new("EUR", 3, Paid: 950.00m, ToCollect: 0m, Refunded: 0m, PartiallyRefunded: 0m, Scenario.PaymentLedgerTotals),
    ];

    public static IReadOnlyList<DemoOverviewPropertyTemplate> OrgOverviewDetailExamples { get; } =
    [
        new("TEST Casa Monte", ["activation_cin_missing"], Scenario.OrgOverviewDetails),
        new("TEST Casa Lago", ["activation_cin_missing", "activation_documents_missing"], Scenario.OrgOverviewDetails),
    ];

    public static IReadOnlyList<DemoMemberLastAccessTemplate> MemberLastAccessExamples { get; } =
    [
        new("sofia-conte", DaysAgo: 2, Scenario.MemberLastAccess),
        new("marco-galli", DaysAgo: null, Scenario.MemberLastAccess),
    ];

    public static IReadOnlyList<DemoLongRentInternalTemplate> StaffLongRentInternalExamples { get; } =
    [
        new("TEST Agenzia Lago", LongRentInternal: true, Scenario.StaffLongRentInternal),
        new("TEST Fornitore Lago", LongRentInternal: false, Scenario.StaffLongRentInternal),
    ];

    public static IReadOnlyList<DemoSecretDateTemplate> StaffSecretDateExamples { get; } =
    [
        new("openapi-token", DaysAgo: 40, Scenario.StaffSecretDates),
        new("ai-api-key", DaysAgo: 3, Scenario.StaffSecretDates),
    ];

    public static DemoStaffNavCountsTemplate StaffNavCountsExample { get; } = new(
        InvoicesToCheck: PlatformInvoices.Count(i => i.Status is "review" or "rejected"),
        SupplierDisputes: 1, AssistRequests: 2, FailedJobs: 0,
        WorkspacesAttention: StaffWorkspaces.Count(w => w.Subscription is SubscriptionStatus.PastDue or SubscriptionStatus.Unpaid or SubscriptionStatus.Incomplete),
        Scenario.StaffNavCounts);

    public static readonly (string Name, string ComuneCode, string Category, string ScenarioId) StaffSupplierCrmExample =
        ("TEST Pulizie Lago", "013075", ServiceCategories.Cleaning, Scenario.StaffSupplierCrm);

    public static readonly (string Name, string Area, string Email, string ScenarioId) StaffCrmExample =
        ("TEST Agenzia Lago", "Como", "demo-crm@example.org", Scenario.StaffCrm);

    /// <summary>What the staff panels say in words: who acted and the month of an invoice of commissions.</summary>
    public static readonly (string StaffName, string CommissionPeriod, string ScenarioId) StaffPanelDataExample =
        ("Sara T.", "2026-11", Scenario.StaffPanelData);

    public static IReadOnlyList<DemoStaffNewWorkspaceTemplate> StaffDashboardExamples { get; } =
    [
        new("TEST Host Nuovo", Properties: 0, WorkspaceActivationStates.NoProperty, Scenario.StaffDashboard),
        new("TEST Host Canali", Properties: 1, WorkspaceActivationStates.ChannelsToConnect, Scenario.StaffDashboard),
        new("TEST Agenzia Lago", Properties: 3, WorkspaceActivationStates.ToComplete, Scenario.StaffDashboard),
        new("TEST Host Attivo", Properties: 2, WorkspaceActivationStates.Active, Scenario.StaffDashboard),
    ];
}

public sealed record DemoOctoratePreparationTemplate(
    string AccommodationId,
    string? SupplierReference,
    OctoratePreparationStatus Status,
    string? ErrorCode,
    string Scenario,
    OctoratePreparationOperation? LastFailedOperation = null,
    int? LastUpstreamStatusCode = null);

public sealed record DemoOnboardingActivationTemplate(
    string Key,
    string AccountId,
    IReadOnlyList<DemoOnboardingPropertyTemplate> Properties,
    OnboardingPartKey DeferredPart,
    int RemindInDays,
    string Scenario);

public sealed record DemoOnboardingPropertyTemplate(string PropertyKey, string? AccommodationId, IReadOnlyList<OnboardingFlow> ActivatedFlows);

public sealed record DemoFiscalIssuerProfileTemplate(
    string Key,
    DocumentIssuerMode Mode,
    DocumentRegime Regime,
    string LegalName,
    string AddressStreet,
    string AddressCivic,
    string PostalCode,
    string City,
    string Province,
    string FatturaPaRegimeCode,
    int ConfirmedOffsetDays,
    string Scenario);

public sealed record DemoPlace(string City, string IstatCode, string RegionCode, string PostalCode, string Address);

public sealed record DemoCadastral(
    string Sheet,
    string Parcel,
    string Subaltern,
    string Category,
    decimal Income);

public sealed record DemoArrivalAccessTemplate(
    string PropertyKey, string BookingKey, TimeOnly EarlyCheckIn, GuestHostExtraStatus ExtraStatus, string Scenario);

public sealed record DemoGuestExtraPaymentTemplate(
    string PropertyKey, string BookingKey, string ExtraName, decimal Amount, GuestHostExtraStatus Status, int? PaymentDueInHours, string Scenario);

public sealed record DemoGuestExtraCartTemplate(
    string PropertyKey, string BookingKey, string ExtraName, decimal UnitPrice, int Quantity, bool Approved, string Scenario);

public sealed record DemoGuestExtraDefaultTimeTemplate(
    string PropertyKey, string BookingKey, string ExtraName, decimal Amount, GuestHostExtraCalendar Calendar, TimeOnly DefaultTime,
    GuestHostExtraStatus Status, string Scenario);

public sealed record DemoGuestExtraRequestTemplate(
    string PropertyKey, string BookingKey, string ExtraName, decimal Amount, GuestHostExtraStatus Status, GuestHostExtraCalendar? Calendar,
    string? GuestNote, GuestExtraDeclineReason? DeclineReason, string Scenario);

public sealed record DemoStayOperationsTemplate(
    string PropertyKey, string BookingKey, TimeOnly EarlyCheckIn, TimeOnly LateCheckOut, GuestHostExtraStatus ExtraStatus,
    string CleaningSupplier, TimeOnly CleaningStart, ServiceRequestStatus CleaningStatus, string Scenario);

public sealed record DemoBookingTemplate(
    string Key,
    string FirstName,
    string LastName,
    string Email,
    int CheckInOffsetDays,
    int Nights,
    BookingStatus Status,
    string Scenario,
    BookingSource Source = BookingSource.Local,
    decimal? AgreedTotal = null,
    string? PriceNote = null,
    PaymentOption PaymentOption = PaymentOption.Immediate,
    BookingCancellationReason? CancellationReason = null,
    decimal? TouristTax = null,
    IReadOnlyList<DemoStayGuestTemplate>? Guests = null,
    bool NoShow = false,
    string? Phone = null,
    bool SoftOptInNotice = false,
    bool CheckInMarketingConsent = false,
    DemoOtaTemplate? Ota = null,
    DemoInvoiceData? InvoiceData = null,
    DemoComplianceTemplate? Compliance = null,
    IReadOnlyList<DemoPaymentTemplate>? Payments = null,
    DemoAttributionTemplate? Attribution = null,
    bool UndeliverableEmail = false,
    bool CheckInSoftOptIn = false,
    bool CheckInObjection = false,
    bool GuidedCheckoutStarted = false);

/// <summary>
/// Where the guest of a demo stay came from (E27/F01/US01/T01, NF-123): the attribution the checkout or the import would have recorded on the booking, invented like
/// the rest. Every value passes <c>BookingAttribution.Sanitize</c> unchanged (a test of the demo checks it), so the origin of the stay (a link of the agency, the booking
/// engine of the agency) is one the real rules would give.
/// </summary>
/// <param name="Source">The source: <c>agency-site</c> for a link of the agency, <c>octorate-booking-engine</c> for a reservation of its booking engine.</param>
/// <param name="Medium">The medium of the link; <c>null</c> when it had none.</param>
/// <param name="Campaign">The campaign of the link; <c>null</c> when it had none.</param>
/// <param name="ReferrerHost">The host of the site the guest came from (a test host at example.com); <c>null</c> when none.</param>
public sealed record DemoAttributionTemplate(
    string Source,
    string? Medium = null,
    string? Campaign = null,
    string? ReferrerHost = null);

/// <summary>
/// A payment of a demo stay (E07/F03/US02, NF-97): written with the stay at the reset, marked as showcase data (<c>TestDataEntities.Payment</c>) and gone with the
/// stay at the next one (the table cascades). Invented like the rest: the transaction says TEST and nothing is sent to a payment provider.
/// </summary>
/// <param name="Method">How it was paid.</param>
/// <param name="Amount">The amount, to the cent.</param>
/// <param name="DaysAgo">How many days before the reset it came in (at 10:00 in Rome, never in the future).</param>
/// <param name="Status">Where the payment stands; a payment that is not completed (or partly refunded) is never counted as collected.</param>
/// <param name="RefundedAmount">What was refunded of it.</param>
/// <param name="Card">
/// Set for a card payment the provider settled: the payment has a (TEST) payment intent and the commission, the net and the credit day the capture would have
/// stored; left out for a payment that never went through the provider.
/// </param>
public sealed record DemoPaymentTemplate(
    PaymentMethod Method,
    decimal Amount,
    int DaysAgo,
    PaymentStatus Status = PaymentStatus.Completed,
    decimal RefundedAmount = 0m,
    DemoPaymentProviderTemplate? Card = null);

public sealed record DemoPaymentProviderTemplate(decimal Fee, decimal Net, int CreditAfterDays = 2);

/// <summary>
/// What the compliance traffic light finds on a demo stay (E03/F02/US01/T03, NF-52): invented like the rest of the demo, nothing is sent to Octorate or
/// to the police. The registered guests of the stay (<see cref="DemoBookingTemplate.Guests"/>) are the ones it works on.
/// </summary>
/// <param name="GuestsEntrusted">
/// Every registered guest is on Octorate for good (a <c>StayGuestOctorateLink</c> accepted two hours before the reset), as the channel manager holds
/// them when the house is sent by it: the stay reads yellow while the receipt is awaited. The booking must be checked in; its arrival is set a few hours
/// before the reset, so the legal term is open whatever time the showcase is reset.
/// </param>
/// <param name="ReceiptArchived">
/// The host uploaded the receipt of the Alloggiati communication of the arrival day (a <c>ManualComplianceProof</c> with an invented one-page PDF in the
/// private bucket): the proof is archived, so the stay reads green.
/// </param>
public sealed record DemoComplianceTemplate(bool GuestsEntrusted = false, bool ReceiptArchived = false);

/// <summary>
/// Who sends the police and ISTAT communications of a demo house (a row of <c>PropertyComplianceSender</c>, E03/F02/US01/T03, NF-52): the stored choice,
/// the same for both (ISTAT follows Alloggiati, ADR-029-R5).
/// </summary>
/// <param name="Sender">Who sends.</param>
/// <param name="ActivationDeclared">
/// The host said it saw «Activated» in the Octorate panel (its word, never a verification), so the connection of the channel manager does not read as
/// «to verify» beside the stay the showcase wants to show.
/// </param>
public sealed record DemoComplianceSenderTemplate(ComplianceSenderType Sender, bool ActivationDeclared = true);

/// <summary>
/// The reservation of a demo stay on the channel manager (E08/F03/US03/T02, NF-74, NF-77): invented like the rest of the demo, nothing is sent to
/// Octorate. The booking carries the reservation id (<c>TEST-OCT-…</c>, unique in the org) and, for a booking of a channel, the amounts and the flags the
/// import would have stored; a booking CasaZen holds has no amount, and its mirror is <paramref name="Sync"/>. A figure left out is «not available».
/// </summary>
/// <param name="ReservationId">The id of the reservation on Octorate; it says TEST and is at most 50 characters.</param>
/// <param name="Commission">What the channel kept.</param>
/// <param name="Net">What the host receives.</param>
/// <param name="Paid">What the guest paid.</param>
/// <param name="Balance">What is still to pay.</param>
/// <param name="CompanyCollect">Who collects: <c>true</c> the channel, <c>false</c> the host, <c>null</c> not said.</param>
/// <param name="CommissionIncludedInPayments">Whether the portal pays the host net of its commission; <c>null</c> not known.</param>
/// <param name="Sync">The mirror of the booking on Octorate (a row of <c>OctorateBookingSync</c>); <c>null</c> for a booking that has none.</param>
public sealed record DemoOtaTemplate(
    string ReservationId,
    decimal? Commission = null,
    decimal? Net = null,
    decimal? Paid = null,
    decimal? Balance = null,
    bool? CompanyCollect = null,
    bool? CommissionIncludedInPayments = null,
    DemoOctorateSyncTemplate? Sync = null);

/// <summary>
/// The mirror of a demo booking on Octorate: the state of the last operation sent. For a conflict, the stay Octorate holds is the booking's own with the
/// arrival moved by <paramref name="VersionCheckInShiftDays"/> days (the departure with it) and <paramref name="VersionGuests"/> guests.
/// </summary>
/// <param name="State">Where the mirror stands.</param>
/// <param name="LastOperation">The last operation sent.</param>
/// <param name="ErrorCode">A code of <c>OctorateSyncErrorCodes</c> when the operation failed or was refused.</param>
/// <param name="VersionCheckInShiftDays">Days between the arrival of the booking and the one Octorate holds (a conflict only).</param>
/// <param name="VersionGuests">The guests Octorate holds (a conflict only).</param>
public sealed record DemoOctorateSyncTemplate(
    OctorateSyncState State,
    OctorateSyncOperation LastOperation,
    string? ErrorCode = null,
    int? VersionCheckInShiftDays = null,
    int? VersionGuests = null);

/// <summary>
/// Who an invoice of a demo stay is made out to (NF-81): the invoice data written for the booking at reset, the guest's «yes» at the check-in included.
/// Invented: a VAT number with a valid check digit, an address and a PEC at example.com, TEST in the name.
/// </summary>
public sealed record DemoInvoiceData(
    InvoiceRecipientKind Kind,
    string Name,
    string? FiscalCode,
    string? VatNumber,
    string AddressStreet,
    string AddressCivic,
    string PostalCode,
    string City,
    string Province,
    string? SdiRecipientCode,
    string? Pec,
    InvoiceDataSource Source);

/// <summary>
/// A registered guest of a demo stay (NF-40, NF-46): invented like the rest of the demo, with complete Alloggiati data of the right shape (an
/// Italian identity card for a single guest or a head, the document number says TEST). The date of birth is set so the guest has
/// <paramref name="AgeAtCheckIn"/> years on the arrival day.
/// </summary>
/// <param name="FirstName">First name.</param>
/// <param name="LastName">Last name.</param>
/// <param name="Type">Kind of guest of the Alloggiati record.</param>
/// <param name="AgeAtCheckIn">Age on the check-in day.</param>
/// <param name="TaxExemptionCode">The tourist tax exemption the host chose (a non-automatic reason), if any.</param>
/// <param name="DocumentExpired">The document of the guest expired before the arrival (the check-in wizard warns, never blocks).</param>
/// <param name="BirthPlaceMissing">The comune of birth is not entered yet (the check-in wizard asks for it).</param>
public sealed record DemoStayGuestTemplate(
    string FirstName,
    string LastName,
    StayGuestType Type,
    int AgeAtCheckIn,
    string? TaxExemptionCode = null,
    bool DocumentExpired = false,
    bool BirthPlaceMissing = false,
    DemoSwissGuestTemplate? Swiss = null);

/// <summary>
/// What the Swiss check-in records about a guest of a demo stay in Switzerland (casazen/backend#979, NF-132) in place of the Italian data every other demo guest has: where the guest was
/// born and the nationality, the <b>document of the guest</b> (the Swiss file notifies every adult on their own row, so the document of each adult is stored, a family member's included:
/// kind, number and place of issue, invented and saying TEST) and the home (street, postal code, town and state), which the file writes as «Indirizzo», «CAP», «Domicilio» and «Nazione».
/// The check-in of a Swiss property keeps no image of the document (decision D6): the template has none to write, and no <see cref="DemoCheckInTemplate"/> names such a stay.
/// </summary>
/// <param name="BirthCountryName">The state of birth, as the Alloggiati list names it (the guest was born abroad of Italy).</param>
/// <param name="CitizenshipName">The nationality, as the Alloggiati list names it: the file writes its alpha-3 code.</param>
/// <param name="DocumentType">The kind of the document the guest showed.</param>
/// <param name="DocumentNumber">The number of the document: invented, it says TEST.</param>
/// <param name="DocumentIssuePlaceName">The place that issued it.</param>
/// <param name="Home">The home of the guest.</param>
public sealed record DemoSwissGuestTemplate(
    string BirthCountryName,
    string CitizenshipName,
    GuestDocumentType DocumentType,
    string DocumentNumber,
    string DocumentIssuePlaceName,
    DemoSwissHome Home);

/// <summary>The home of a guest of a Swiss stay (NF-132): invented, like the rest of the demo.</summary>
/// <param name="Street">Street and number.</param>
/// <param name="PostalCode">Postal code.</param>
/// <param name="City">Town.</param>
/// <param name="CountryName">The state of the home, as the Alloggiati list names it.</param>
public sealed record DemoSwissHome(string Street, string PostalCode, string City, string CountryName);

/// <summary>
/// A demo property in Switzerland (country <c>CH</c>, casazen/backend#979), written as the product stores a Swiss flat: the franc and the clock of Zurich
/// (<c>PropertyService.ApplyCountryDefaults</c>), the postal code and the city and <b>no stored municipality</b> (the place is derived by the one resolver), and none of what is Italian:
/// no ISTAT comune and region, no CIN, no regional documents and no safety checklist, which the status of a Swiss property never asks.
/// </summary>
/// <param name="TicinoStructureId">The «Numero identificativo LEAR / NO-LEAR» of the structure (a TEST number valid for <see cref="Regulatory.TicinoStructureId"/>).</param>
public sealed record DemoSwissProperty(string TicinoStructureId);

public sealed record DemoLeaseMaintenanceTemplate(
    string Key,
    string Title,
    string Description,
    string Urgency,
    string Status,
    string Scenario,
    bool Paid = false);

public sealed record DemoRentLedgerComponentTemplate(
    string Key,
    decimal Rent,
    decimal CondominiumAdvance,
    int Months,
    string Scenario);

public sealed record DemoTenantSettlementTemplate(
    string Key,
    decimal RecoverableFinal,
    decimal PriorBalance,
    decimal AdvancesPosted,
    decimal ExpectedSettlement,
    string Scenario);

public sealed record DemoOnSiteRequestTemplate(CheckoutOutcomeState Outcome, string? BookingCode, string Scenario);

public sealed record DemoOnSiteGuaranteeTemplate(
    string Key, PaymentOption Option, decimal Authorized, decimal PaidOnSite, string Currency, string LastFour, string Scenario);

public sealed record DemoPaymentLedgerTemplate(
    string Key,
    string Kind,
    decimal Gross,
    decimal? ProviderFee,
    decimal? Net,
    string CollectedBy,
    string Currency,
    string Scenario);

public sealed record DemoSwissFiscalDocumentTemplate(
    string Key,
    DocumentRegime Regime,
    string? SwissVatNumber,
    string RecipientName,
    decimal Stay,
    decimal Cleaning,
    decimal Extra,
    decimal TouristTax,
    string Scenario);

public sealed record DemoOwnerIssuerDocumentTemplate(
    string Key,
    string OwnerName,
    DocumentRegime Regime,
    string Series,
    IReadOnlyList<decimal> CoOwnerShares,
    string? StampDutyReference,
    decimal Stay,
    decimal Cleaning,
    decimal TouristTax,
    bool CleaningByTheAgency,
    string Scenario);

/// <summary>
/// An electronic invoice of a demo stay that the SDI rejected (E17/F01/US02/T03): its number, the TEST recipient, the total and the official code of the rejection (the reason in plain words
/// is the one <c>SdiRejectionReasons</c> gives for it).
/// </summary>
public sealed record DemoSdiRejectedInvoiceTemplate(
    string Key,
    string Number,
    string RecipientName,
    decimal Total,
    string ErrorCode,
    string Scenario);

public enum DemoServiceGuaranteeOutcome
{
    PartlyRefunded,

    ConfirmedOk,

    NoGuarantee,
}

public sealed record DemoServiceWorkProofTemplate(
    string Key,
    string PropertyKey,
    string SupplierName,
    string Category,
    IReadOnlyList<string> OpenItems,
    int BeforePhotos,
    int AfterPhotos,
    string? Report,
    string Scenario,
    IReadOnlyList<string>? HostPoints = null);

public sealed record DemoPrepaidServiceBookingTemplate(
    string Key,
    string SupplierName,
    string ServiceName,
    string Category,
    string? PropertyKey,
    string? Location,
    decimal SupplierPrice,
    decimal Guarantee,
    string Scenario);

public enum DemoPropertySheetAction
{
    None,
    Duplicated,
    Archived,
}

public sealed record DemoPropertyGeneralDetailsTemplate(
    string PropertyKey,
    string? RegionalCode,
    int StandardOccupancy,
    int MinimumOccupancy,
    TimeOnly? LateArrivalUntil,
    string? LateArrivalSupplement,
    decimal? LateArrivalFee,
    DemoPropertySheetAction Action,
    string Scenario);

public sealed record DemoInterventionPayerTemplate(
    string Key,
    string PropertyKey,
    string SupplierName,
    string Category,
    string Notes,
    ServiceRequestPayer Payer,
    string? PreviousSupplierName,
    int? FinalAmountCents,
    string Scenario);

public sealed record DemoPaymentReceivableTemplate(
    string Key,
    string PropertyKey,
    string Currency,
    decimal Total,
    decimal Paid,
    int ArrivalInDays,
    bool ChannelCollects,
    bool PaymentLinkSent,
    string Scenario);

public sealed record DemoDirectBookingDepositTemplate(
    string Key,
    string PropertyKey,
    decimal Total,
    int DepositPercent,
    decimal Deposit,
    int BalanceInDays,
    bool BalanceCharged,
    string GuestEmail,
    string Scenario);

public sealed record DemoOwnDomainSurfacesTemplate(
    string Key,
    string Domain,
    bool BookingSite,
    bool GuestArea,
    string Scenario);

public sealed record DemoDashboardCleaningAssignTemplate(
    string Key,
    string PropertyKey,
    int DepartureInDays,
    string? AssignedSupplierName,
    IReadOnlyList<string> CandidateSupplierNames,
    string Scenario);

public sealed record DemoGuestGroupFilterTemplate(string GroupName, string Language, IReadOnlyList<string> GuestEmails, string Scenario);

/// <param name="RecordsInReceipt">Null when there is no receipt, or its number cannot be read.</param>
/// <param name="Problem">Null when the receipt proves the arrival.</param>
public sealed record DemoReceiptCheckTemplate(int ArrivedDaysAgo, int Guests, bool HasReceipt, int? RecordsInReceipt, string? Problem, string Scenario);

public sealed record DemoAgencyLateArrivalTemplate(
    TimeOnly AgencyLateArrivalUntil, string PropertyKey, TimeOnly? CheckInTo, TimeOnly? OwnLateArrivalUntil, string Scenario);

public sealed record DemoServiceRequestPhotosTemplate(
    string Key,
    string RequestKey,
    IReadOnlyList<string> HostPhotos,
    IReadOnlyList<string> SupplierPhotos,
    string Scenario);

public sealed record DemoMarketplaceSupplierFactsTemplate(string SupplierName, string Category, int CompletedJobs, bool FreeThisWeek, IReadOnlyList<int> HostRatings, string Scenario);

public sealed record DemoMarketplaceQuoteRequestTemplate(
    string Key,
    string PropertyKey,
    string SupplierName,
    string Category,
    string Notes,
    int? QuoteCents,
    string Scenario);

public sealed record DemoServiceRequestWithoutPropertyTemplate(
    string Key,
    string SupplierName,
    string Category,
    string? Location,
    bool Marketplace,
    string Scenario);

public enum DemoServiceDisputeAiPath
{
    AppliedByAi,

    StaffDecides,

    PersonAsked,
}

public sealed record DemoServiceDisputeTemplate(
    string Key,
    string WorkProofKey,
    ServiceDisputeReason Reason,
    ServiceDisputeAsk Ask,
    int PayerPhotos,
    int SupplierPhotos,
    ServiceDisputeSupplierOffer Offer,
    ServiceDisputeStatus AiOutcome,
    int? AiRefundCents,
    int AiConfidence,
    IReadOnlyList<string> AiReasons,
    DemoServiceDisputeAiPath Path,
    string Scenario,
    IReadOnlyList<string>? AiReasonsEn = null,
    ServiceDisputeRedoAnswer RedoAnswer = ServiceDisputeRedoAnswer.None,
    bool PrivateCustomer = false);

public sealed record DemoServiceGuaranteeTemplate(
    string Key,
    string PayerName,
    bool Marketplace,
    decimal SupplierPrice,
    decimal Guarantee,
    decimal Refund,
    DemoServiceGuaranteeOutcome Outcome,
    string Scenario);

public sealed record DemoSdiChannelTemplate(
    string Key,
    string OrgName,
    SdiChannel Channel,
    int Attempts,
    int Accepted,
    string Scenario);

public sealed record DemoCalendarReadTemplate(string Supplier, bool ExportEnabled, int? MinutesSinceRead, string Scenario);

public sealed record DemoPaidInvoiceTemplate(string Request, string Number, int AmountCents, string Status, string Scenario);

public sealed record DemoSupplierInvoicingTemplate(
    string OrgName,
    string Plan,
    SdiChannel Channel,
    int MonthlyDocuments,
    string Scenario);

public sealed record DemoSelfBillingTemplate(
    string Key,
    string HolderName,
    string PortalName,
    string PortalCountry,
    IReadOnlyList<decimal> Commissions,
    string Scenario);

/// <summary>
/// A self-billed invoice of a demo month that the SDI rejected (FIX/BE-TD17-CORRECTION): its number, the TEST holder that issues it, the TEST portal abroad that is its cedente, the total and the
/// official code of the rejection (the reason in plain words is the one <c>SdiRejectionReasons</c> gives for it).
/// </summary>
public sealed record DemoSelfBillingCorrectionTemplate(
    string Key,
    string Number,
    string HolderName,
    string PortalName,
    decimal Total,
    string ErrorCode,
    string Scenario);

public sealed record DemoSelfBillingClosedTemplate(
    string Key,
    string Number,
    string HolderName,
    string PortalName,
    string Reason,
    string Scenario);

public sealed record DemoFiscalDocumentTemplate(
    string Key,
    string Status,
    string? Number,
    string RecipientName,
    decimal Total,
    decimal TouristTax,
    string Currency,
    string Scenario);

public sealed record DemoAdministratorStatementTemplate(
    string Key,
    string Text,
    string Label,
    decimal Ordinary,
    decimal Extraordinary,
    string Scenario);

public sealed record DemoCondominiumImportTemplate(
    string Key,
    decimal Ordinary,
    decimal Extraordinary,
    decimal FinalAmount,
    decimal Prior,
    decimal Payments,
    decimal ExpectedSettlement,
    int InstallmentCount,
    decimal InstallmentTotal,
    string Scenario);

public sealed record DemoTenantExpenseProposalTemplate(
    string Key,
    decimal PreviousConsuntivo,
    decimal Preventivo,
    int Installments,
    decimal ExpectedInstallment,
    string Scenario);

public sealed record DemoCondominiumCoreTemplate(
    string Key,
    int FiscalStartMonth,
    decimal Ordinary,
    decimal Extraordinary,
    decimal FinalAmount,
    decimal Paid,
    decimal Prior,
    decimal ExpectedSettlement,
    string Scenario);

public sealed record DemoDeclaredTouristTaxRate(
    decimal RatePerPersonPerNight,
    int? MaxNights,
    int MinimumAge,
    string SourceNote);

public sealed record DemoStaffCheck(string Name, string Status, string? Description, string Scenario);

public sealed record DemoStaffWorkspaceTemplate(string Name, PlanTier Plan, SubscriptionStatus Subscription, string Scenario, int ActiveMembers = 1);

public sealed record DemoPlatformChargeInvoiceTemplate(string Origin, string Customer, string StripeNumber, string Scenario);

public sealed record DemoDesignPartnerTemplate(
    string Customer, string Code, int Homes, int VatNumbers, decimal ListMonthly, decimal PartnerMonthly, string Scenario);

public sealed record DemoSubscriptionPaymentTemplate(
    string Customer, string? CardBrand, string? CardLast4, string StripeNumber, long AmountDue, bool Overdue, string Scenario);

public sealed record DemoPlatformInvoiceTemplate(string Kind, string Customer, string Number, string Status, int Revision, string? ErrorCode, string Scenario);

public sealed record DemoChannelCommissionRuleTemplate(string Key, BookingSource Channel, decimal Percent, CommissionBase Base, DateOnly ValidFrom, string Scenario);

public sealed record DemoOwnerUnitsTemplate(string Key, string OwnerName, int ManagedUnits, int ExternalUnits, string Scenario);

public sealed record DemoCompanyTenantTemplate(string Key, string OwnerName, string TenantName, ShortLetTaxRegime? Decision, string? Reason, string Scenario);

public sealed record DemoCleaningRechargeTemplate(
    string Key,
    string OwnerName,
    CleaningRechargeMode Mode,
    string Cleaner,
    decimal? RequestAmount,
    decimal MandateFlatRate,
    string Scenario);

/// <summary>
/// An answer to the question of the VAT of a cleaning company (FIX/BE-CLEANING-VAT): the company, the country and the day of the cleaning (whose standard rate «Sì» uses), the
/// gross the company invoiced, the answer of the agency and whether it was remembered for the company. What the invoice of the agency does with it is <c>CleaningVatRules</c>'.
/// </summary>
public sealed record DemoCleaningVatTemplate(
    string Key,
    string Company,
    string Country,
    DateOnly CleaningDate,
    decimal Gross,
    CleaningSupplierVat Answer,
    bool RememberForCompany,
    string Scenario);

/// <summary>
/// A stay settled by a «Percentuale Property Manager» row: the channel, the gross and the portal commission, the row (its percent, the VAT of the commission, the
/// withholding on the commissions and where the commissions go) and what <c>OwnerSettlementRules.Split</c> answers for it.
/// </summary>
public sealed record DemoSettlementStayTemplate(
    string Key,
    string Property,
    SettlementChannel Channel,
    decimal Gross,
    decimal ChannelCommission,
    decimal ManagerPercent,
    decimal ChannelCommissionVatPercent,
    SettlementTaxTreatment WithholdingOnCommissions,
    SettlementDocumentTarget CommissionsIn,
    decimal ManagerCommission,
    decimal OwnerShare,
    decimal WithholdingBase,
    string Scenario);

public sealed record DemoPayoutStayTemplate(
    string Key,
    string OwnerName,
    BookingSource Channel,
    decimal Gross,
    decimal TouristTax,
    bool PostedFromPayments,
    PortalAccountHolder AccountHolder,
    string Reason,
    string Scenario);

public enum DemoYearEndFile
{
    Cu,

    Tax770,

    Contracts,

    TouristTax,
}

/// <summary>
/// A line of a year-end file of the demo (E18/F01/US02): the <paramref name="File"/> it is in, whom it is about (an owner, a month or a comune), the base in euro it is made on (none for
/// the tourist tax), the amount due (the withholding, or the tourist tax owed), the amount settled (the F24 paid, or the tourist tax remitted; none when the file does not say) and, in
/// <paramref name="Detail"/>, how a Certificazione Unica record was made out (<see cref="Services.CuAttributions"/>) or why the agency did not withhold on a contract
/// (<see cref="Services.OwnerWithholdingRules"/>).
/// </summary>
public sealed record DemoYearEndExportTemplate(
    string Key,
    DemoYearEndFile File,
    string Subject,
    decimal? Base,
    decimal Due,
    decimal? Settled,
    string? Detail,
    string Scenario);

public sealed record DemoTouristTaxChannelRuleTemplate(
    string Key,
    string PropertyKey,
    BookingSource Channel,
    TouristTaxCollector Collector,
    string SourceUrl,
    string Notes,
    string Scenario);

public sealed record DemoPropertyTemplate(
    string Key,
    string Name,
    DemoPlace Place,
    string Description,
    RentalMode Mode,
    bool Publish,
    int Bedrooms,
    int Bathrooms,
    int MaxGuests,
    decimal NightlyRate,
    decimal CleaningFee,
    DemoCadastral? Cadastral,
    IReadOnlyList<string> Scenarios,
    IReadOnlyList<DemoBookingTemplate> Bookings,
    DemoPropertyProfile? Profile = null,
    SitePropertyProfileInput? SiteProfile = null,
    IReadOnlyList<DemoPoi>? Pois = null,
    IReadOnlyList<DemoChannelState>? ChannelStates = null,
    IReadOnlyList<DemoRoom>? Rooms = null,
    IReadOnlyList<DemoStayDiscount>? StayDiscounts = null,
    DemoDeclaredTouristTaxRate? DeclaredTouristTaxRate = null,
    DemoComplianceSenderTemplate? ComplianceSender = null,
    IReadOnlyList<DemoDayRule>? DayRules = null,
    DemoSwissProperty? Swiss = null,
    DemoPosition? Position = null,
    GuestHouseGuide? HouseGuide = null);

public sealed record DemoPosition(decimal Latitude, decimal Longitude);

public sealed record DemoRoom(PropertyRoomType Type, IReadOnlyList<RoomBed> Beds);

public sealed record DemoStayDiscount(int MinNights, decimal PercentOff);

public sealed record DemoDayRule(
    int OffsetDays,
    decimal? Price = null,
    int? MinNights = null,
    int? MaxNights = null,
    bool ClosedToArrival = false,
    bool ClosedToDeparture = false,
    int? MinAdvanceDays = null,
    int? MaxAdvanceDays = null,
    bool ClosedToSale = false);

/// <summary>
/// The state of a demo property on one channel of the channel manager (NF-27, NF-38): invented like the rest of the demo. It exists so the list
/// of the channels of the host is not empty and shows each state; nothing is sent, a demo property is connected to no channel manager.
/// </summary>
/// <param name="ChannelCode">The code of the portal, as <see cref="ListingChannelState.ChannelCode"/> keeps it.</param>
/// <param name="Status">Where the content stands on the channel.</param>
/// <param name="ErrorCode">A stable code of what is wrong (only for <see cref="ChannelPublishStatus.ToFix"/>).</param>
/// <param name="ErrorMessage">What is wrong, in simple words (only for <see cref="ChannelPublishStatus.ToFix"/>).</param>
/// <param name="LastSyncedHoursAgo">How many hours before the reset the channel last answered; <c>null</c> = never.</param>
public sealed record DemoChannelState(
    string ChannelCode,
    ChannelPublishStatus Status,
    string? ErrorCode,
    string? ErrorMessage,
    int? LastSyncedHoursAgo);

public sealed record DemoPoi(PoiKind Kind, string NameIt, string NameEn, PoiTravelMode Mode, int Minutes, CompassPoint Direction, int DistanceMeters);

public sealed record DemoPropertyProfile(
    AccommodationType Type,
    int Beds,
    int AreaSqm,
    string? ListingTitle,
    TimeOnly? CheckInFrom,
    TimeOnly? CheckOutBy,
    SmokingPolicy? Smoking,
    PetsPolicy? Pets,
    PartiesPolicy? Parties,
    TimeOnly? QuietHoursFrom,
    TimeOnly? QuietHoursTo,
    decimal? ExtraGuestFeePerNight,
    ChildrenPolicy? Children = null,
    IReadOnlyList<ChildRateBand>? ChildRateBands = null,
    decimal? PetFee = null,
    PetFeeUnit? PetFeeUnit = null);

public enum DemoHostInviteState
{
    Pending,
    Used,
    Expired,
}

public sealed record DemoHostInviteTemplate(
    string Key,
    string Email,
    string? Message,
    int CreatedOffsetDays,
    DemoHostInviteState State,
    string Scenario);

/// <summary>
/// A property owner of the agency demo (ADR-012): fiscal code and IBAN are test data, encrypted at rest.
/// Includes ownership share percentage and mandate commission rate; the kind, the residence and the currency are the registry facts the
/// owner readiness asks (E10/F02/US02): an owner without them shows what is still to complete.
/// </summary>
public sealed record DemoPropertyOwnerTemplate(
    string Key,
    string FirstName,
    string LastName,
    string Email,
    string? Phone,
    string FiscalCode,
    string Iban,
    OwnerTaxRegime TaxRegime,
    decimal OwnershipSharePercent,
    decimal CommissionRate,
    string Scenario,
    OwnerEntityKind? EntityKind = null,
    string? TaxResidenceCountry = null,
    string? SettlementCurrency = null,
    MandateRepresentation? Representation = null);

public sealed record DemoPropertyOwnershipTemplate(string OwnerKey, string PropertyKey, decimal SharePercent, string Scenario);

public sealed record DemoGuestSegmentTemplate(
    string Key,
    string Name,
    Models.Condition Condition,
    string Scenario);

public sealed record DemoCampaignTemplate(
    string Key,
    string SegmentKey,
    string Subject,
    string Body,
    bool IsAiGenerated,
    CampaignStatus Status,
    int CreatedOffsetDays,
    int? ScheduledOffsetDays,
    int? SentOffsetDays,
    int SentCount,
    int ErrorCount,
    string Scenario,
    string? PropertyKey = null);

// A scheduled post of the demo never leaves: the seed queues no job for it. An e-mail submitted for approval waits in the queue as its campaign,
// so the host can open it in the studio from there. Without a house the content is about an event or the brand, as SubjectKind says.
public sealed record DemoMarketingAssetTemplate(
    string Key,
    string? PropertyKey,
    string? SegmentKey,
    string Channel,
    string Subject,
    Marketing.MarketingCreative Content,
    IReadOnlyList<DemoMarketingRevisionTemplate> History,
    SocialPostStatus? Post,
    string Scenario,
    int? PostInDays = null,
    bool SubmittedForApproval = false,
    string? SubjectKind = null);

// A version without its own subject or content is the final one of the asset.
public sealed record DemoMarketingRevisionTemplate(string Source, string? Instruction, string? Subject = null, Marketing.MarketingCreative? Content = null);

public sealed record DemoAgencyInvoiceTemplate(
    string Key,
    string OwnerKey,
    string Series,
    string InvoiceNumber,
    int Month,
    int Year,
    decimal TaxableBase,
    decimal VatRate,
    string Scenario);

public sealed record DemoStaffTemplate(
    string Key,
    string FirstName,
    string LastName,
    string Email,
    string? Phone,
    OrgRole Role,
    string Scenario);

public sealed record DemoSupplierTemplate(
    string Key,
    string Name,
    string Description,
    string Email,
    string? Phone,
    bool IsTrusted,
    string Scenario,
    IReadOnlyList<string>? CoverageRegions = null,
    SupplierRadiusArea? CoverageRadius = null,
    bool AutoAcceptRegulars = false,
    bool DelegatedAccess = false);

public sealed record DemoCheckInTemplate(
    string Key,
    string PropertyKey,
    string BookingKey,
    string VerificationStatus,
    BiometricOutcome? BiometricOutcome,
    bool HasConsent,
    bool OperatorVerified,
    string Scenario,
    VerificationMethod Method = VerificationMethod.Biometric,
    string? ConsentVersion = null,
    IReadOnlyList<string>? LockCodeChannels = null,
    int VerifiedGuestPosition = 0);

public sealed record DemoIdentityRegisterTemplate(
    string Key,
    string PropertyKey,
    string BookingKey,
    string Action,
    string? Method,
    string Note,
    IReadOnlyList<string> Channels,
    string Scenario);

public sealed record DemoPendingVerificationTemplate(
    string BookingKey,
    string PropertyKey,
    DemoPendingVerificationKind Kind,
    string Scenario);

public enum DemoPendingVerificationKind
{
    UncertainMatch,
    GuestAskedForHelp,
    ConsentRefused,
}

/// <summary>An alloggiati report demo: demonstrates report states including SentReceiptPending with fake receipt.</summary>
public sealed record DemoAlloggiatiTemplate(
    string Key,
    string PropertyKey,
    string BookingKey,
    RegistrationStatus Status,
    bool HasFakeReceipt,
    bool IsRegistered,
    string Scenario);

public sealed record DemoStatementTemplate(
    string Key,
    string OwnerKey,
    int Month,
    int Year,
    StatementStatus Status,
    decimal GrossRevenue,
    decimal Commission,
    decimal NetAmount,
    string Scenario);

public sealed record DemoWithholdingTemplate(
    string Key,
    string OwnerKey,
    int Quarter,
    int Year,
    decimal TaxableBase,
    decimal WithholdingAmount,
    string Scenario);

public sealed record DemoF24Template(
    string Key,
    string OwnerKey,
    int Month,
    int Year,
    decimal Amount,
    string TaxCode,
    string Scenario);

public sealed record DemoWireBatchTemplate(
    string Key,
    int Month,
    int Year,
    WireBatchStatus Status,
    int TransferCount,
    decimal TotalAmount,
    string Scenario);

/// <summary>
/// An automation routine demo (NF-21, NF-26): can be scheduled, simulated or left paused. It becomes a <c>Routine</c> row marked as showcase data
/// (<c>TestDataEntities.Routine</c>): <paramref name="Active"/> controls scheduling and <paramref name="IsTestMode"/> controls side effects. The event is a time trigger
/// of <paramref name="DaysBefore"/> days (<c>{ "days": N }</c>), before the check-in or the check-out, or after it for the events «after».
/// <paramref name="MessageTemplateKey"/> is the key of the <see cref="DemoHostMessageTemplate"/> a <c>MessageToGuest</c> action of the routine sends: the reset writes the template first and puts its
/// id in the action in place of <see cref="DemoShowcaseCatalog.MessageTemplatePlaceholderId"/>; when the host already had a template with that name and language the showcase wrote none, and the
/// routine is not written (an action with no template is a routine that cannot run).
/// </summary>
public sealed record DemoRoutineTemplate(
    string Key,
    string Name,
    RoutineEventType EventType,
    int DaysBefore,
    IReadOnlyList<DemoRoutineAction> Actions,
    bool IsTestMode,
    string Scenario,
    bool Active = true,
    string ConditionJson = "{}",
    string? MessageTemplateKey = null);

public sealed record DemoRoutineAction(RoutineActionType Type, string ConfigJson);

public sealed record DemoCleaningSetupTemplate(
    string Key,
    string PropertyKey,
    PropertyCleanerKind Kind,
    string? SupplierKey,
    string? StaffKey,
    int PriceCents,
    TimeOnly? StartTime,
    int? DurationMinutes,
    string Scenario);

public enum DemoMessageThreadKind
{
    Direct = 0,

    OtaReservation = 1,

    OtaRequest = 2,
}

/// <summary>
/// A conversation of the hub of messages (E05/F02/US01/T01, NF-61, NF-64): invented like the rest of the demo, written for the org at reset next
/// to the stay it is about and marked as showcase data (<c>TestDataEntities.OtaMessageThread</c> or <c>GuestThread</c>), so the next reset deletes it.
/// </summary>
/// <param name="Key">Stable key of the conversation inside the template.</param>
/// <param name="Kind">Where it is kept and what it is about.</param>
/// <param name="PropertyKey">The demo property (<see cref="DemoPropertyTemplate.Key"/>) it belongs to.</param>
/// <param name="BookingKey">The demo stay (<see cref="DemoBookingTemplate.Key"/>) of that property it is about; <c>null</c> for a request.</param>
/// <param name="Channel">The channel of a conversation of a channel; <c>null</c> for a direct one.</param>
/// <param name="GuestName">The name the channel gives for the guest of a conversation of a channel (it says TEST); <c>null</c> for a direct one, which takes the guest of the stay.</param>
/// <param name="Messages">The messages, in the order they were written.</param>
/// <param name="Scenario">The scenario it exercises.</param>
public sealed record DemoMessageThreadTemplate(
    string Key,
    DemoMessageThreadKind Kind,
    string PropertyKey,
    string? BookingKey,
    OtaChannel? Channel,
    string? GuestName,
    IReadOnlyList<DemoMessageTemplate> Messages,
    string Scenario);

public enum DemoReviewKind
{
    Direct = 0,

    Airbnb = 1,
}

/// <summary>
/// A review of the demo with the draft of the reply to it (E05/F06/US01/T03, NF-69): invented like the rest of the demo, written for the org at reset next to the stay it is about and
/// marked as showcase data (<c>TestDataEntities.Review</c> or <c>OtaReview</c>, and <c>ApprovalQueueItem</c> for the draft), so the next reset deletes it.
/// </summary>
/// <param name="Key">Stable key of the review inside the template.</param>
/// <param name="Kind">Where it is kept.</param>
/// <param name="PropertyKey">The demo property (<see cref="DemoPropertyTemplate.Key"/>) it belongs to.</param>
/// <param name="BookingKey">The demo stay (<see cref="DemoBookingTemplate.Key"/>) of that property it is about: a stay that is over, of the public checkout for <see cref="DemoReviewKind.Direct"/>, of Airbnb for <see cref="DemoReviewKind.Airbnb"/>.</param>
/// <param name="Rating">The stars, 1 to 5 (a whole number for the booking site).</param>
/// <param name="Text">What the guest wrote (it says TEST).</param>
/// <param name="PublishedDaysAgo">How many days before the reset the review was published.</param>
/// <param name="DraftReply">The draft of the reply waiting for approval (it says TEST and keeps the rules of a reply).</param>
/// <param name="Scenario">The scenario it exercises.</param>
public sealed record DemoReviewTemplate(
    string Key,
    DemoReviewKind Kind,
    string PropertyKey,
    string BookingKey,
    decimal Rating,
    string Text,
    int PublishedDaysAgo,
    string DraftReply,
    string Scenario);

public sealed record DemoMessageTemplate(bool FromGuest, int MinutesAgo, string Text, bool Read = false, MessageOrigin? Origin = null);

/// <summary>
/// A message template of the demo host (E05/F02/US02/T02, NF-63): invented like the rest of the demo, written for the org at reset and marked as
/// showcase data (<c>TestDataEntities.MessageTemplate</c>), so the next reset deletes it. The body uses the variables a real template may use.
/// </summary>
/// <param name="Key">Stable key of the template inside the catalog.</param>
/// <param name="Name">The name the host sees (it says TEST).</param>
/// <param name="Language">The language of the body, <c>it</c> or <c>en</c>.</param>
/// <param name="Body">The text, with its variables between double braces.</param>
/// <param name="Scenario">The scenario it exercises.</param>
public sealed record DemoHostMessageTemplate(string Key, string Name, string Language, string Body, string Scenario);

public sealed record DemoScheduledMessageTemplate(
    string Key,
    string PropertyKey,
    string BookingKey,
    string RoutineKey,
    ScheduledMessageStatus Status,
    string? Reason,
    string Scenario);

/// <summary>
/// A popup alert of the demo host (NF-08, ADR-025): invented like the rest of the demo, written for the owner of the org at reset and
/// marked as showcase data (<c>TestDataEntities.PopupAlert</c>), so the next reset deletes it. It names what it is about by key: the demo
/// stay <paramref name="BookingKey"/> of the house <paramref name="PropertyKey"/>, or the house itself when there is no booking key.
/// </summary>
/// <param name="Key">Stable key of the alert inside the template.</param>
/// <param name="Type">What the alert is about.</param>
/// <param name="PropertyKey">The demo property (<see cref="DemoPropertyTemplate.Key"/>) the alert is about, or the one of the stay.</param>
/// <param name="BookingKey">The demo stay (<see cref="DemoBookingTemplate.Key"/>) of that property; <c>null</c> = the alert is about the property.</param>
/// <param name="Urgency">How urgent it is.</param>
/// <param name="SnoozedForHours">Hours from the reset until the alert is pending again (it was snoozed); <c>null</c> = open, pending at once.</param>
/// <param name="Scenario">The scenario it exercises.</param>
public sealed record DemoPopupAlertTemplate(
    string Key,
    AlertType Type,
    string PropertyKey,
    string? BookingKey,
    AlertUrgency Urgency,
    int? SnoozedForHours,
    string Scenario);

public sealed record DemoWizardDraftTemplate(
    string Key,
    WizardType Type,
    string DataJson,
    int SavedOffsetDays,
    string Scenario);

/// <summary>
/// A payment of the tourist tax of the demo host (NF-100): invented like the rest of the demo. It pays the comune of the demo house
/// <paramref name="PropertyKey"/> for the days from <paramref name="PeriodFromOffsetDays"/> to <paramref name="PeriodToOffsetDays"/> from the
/// reset (negative: in the past), was made <paramref name="PaidOnOffsetDays"/> days from it (never after today) and comes with a receipt,
/// an invented one-page PDF that says it is test data. Written for the org at reset and marked as showcase data
/// (<c>TestDataEntities.TouristTaxRemittance</c>), so the next reset deletes it and its file.
/// </summary>
/// <param name="Key">Stable key of the payment inside the template.</param>
/// <param name="PropertyKey">The demo property (<see cref="DemoPropertyTemplate.Key"/>) whose comune is paid.</param>
/// <param name="PeriodFromOffsetDays">First day of the period the payment pays, in days from the reset.</param>
/// <param name="PeriodToOffsetDays">Last day of that period, included, in days from the reset.</param>
/// <param name="PaidAmount">Euros, above zero, to the cent.</param>
/// <param name="PaidOnOffsetDays">The day it was paid, in days from the reset: today or earlier.</param>
/// <param name="Reference">The reference the host wrote.</param>
/// <param name="Notes">The note of the host.</param>
/// <param name="Scenario">The scenario it exercises.</param>
public sealed record DemoTouristTaxRemittanceTemplate(
    string Key,
    string PropertyKey,
    int PeriodFromOffsetDays,
    int PeriodToOffsetDays,
    decimal PaidAmount,
    int PaidOnOffsetDays,
    string Reference,
    string Notes,
    string Scenario);

/// <summary>
/// A partner of the marketplace catalog (E09/F01): platform data like every partner, marked as showcase data by the org whose reset created it
/// (<c>TestDataEntities.MarketplacePartner</c>). <paramref name="Code"/> is the lowercase slug the activations name it by.
/// </summary>
/// <param name="Key">Stable key of the partner inside the template.</param>
/// <param name="Code">The slug of the partner (unique in the catalog).</param>
/// <param name="Name">The name; it says TEST.</param>
/// <param name="Job">The work it does, which orders the Partners group.</param>
/// <param name="SortOrder">The place among the partners of the same job.</param>
/// <param name="WebsiteUrl">An example address (https).</param>
/// <param name="InvoicedBy">Who invoices the cost.</param>
/// <param name="ServiceCategories">The codes of <c>GET api/service-categories</c> it works for.</param>
/// <param name="Italian">The Italian texts.</param>
/// <param name="English">The English texts.</param>
/// <param name="Scenario">The scenario it exercises.</param>
public sealed record DemoMarketplacePartnerTemplate(
    string Key,
    string Code,
    string Name,
    MarketplacePartnerJob Job,
    int SortOrder,
    string WebsiteUrl,
    MarketplaceCostInvoicer InvoicedBy,
    IReadOnlyList<string> ServiceCategories,
    DemoMarketplacePartnerText Italian,
    DemoMarketplacePartnerText English,
    string Scenario);

public sealed record DemoMarketplacePartnerText(
    string Benefit,
    string Audience,
    string Description,
    string Requirements,
    string? CostText,
    string DataShared,
    string Deactivation,
    string ActivationGuide,
    IReadOnlyList<DemoMarketplaceFaq> Faq);

public sealed record DemoMarketplaceFaq(string Question, string Answer);

public sealed record DemoMarketplaceActivationTemplate(string Key, string PartnerKey, int DeclaredOffsetDays, string Scenario);

public sealed record DemoWelcomeLinkTemplate(string Key, string PropertyKey, string Token, string Scenario);

public sealed record DemoWelcomeLeadTemplate(string Key, string PropertyKey, string Name, string Email, string Scenario);

public sealed record DemoImportedContactTemplate(
    string Key,
    string PropertyKey,
    string Name,
    string Email,
    GuestContactLegalBasis Basis,
    string Scenario);

public sealed record DemoPlanNameTemplate(PlanTier Tier, string DisplayName, bool Legacy, string Scenario);

public sealed record DemoPaymentLedgerTotalTemplate(
    string Currency, int Lines, decimal Paid, decimal ToCollect, decimal Refunded, decimal PartiallyRefunded, string Scenario);

public sealed record DemoOverviewPropertyTemplate(string PropertyName, IReadOnlyList<string> Missing, string Scenario);

public sealed record DemoMemberLastAccessTemplate(string StaffKey, int? DaysAgo, string Scenario);

public sealed record DemoLongRentInternalTemplate(string Workspace, bool LongRentInternal, string Scenario);

public sealed record DemoSecretDateTemplate(string Secret, int DaysAgo, string Scenario);

public sealed record DemoStaffNavCountsTemplate(
    int InvoicesToCheck, int SupplierDisputes, int AssistRequests, int FailedJobs, int WorkspacesAttention, string Scenario);

public sealed record DemoStaffNewWorkspaceTemplate(string Name, int Properties, string ActivationState, string Scenario);
