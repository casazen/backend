namespace Casazen.Core.Features;

/// <summary>
/// Feature flags: one boolean per flag in the <c>Features</c> configuration section
/// (<c>Features:OtaPartnerApi</c>, environment variable <c>Features__OtaPartnerApi</c>).
/// A missing or non-boolean value means <b>off</b>: a flag is on only when explicitly set to <c>true</c>.
/// </summary>
/// <remarks>
/// Adding a flag (docs/documentazione-tecnica.md#1-architettura-e-responsabilità): a constant here, listed in <see cref="All"/> (the frontend reads it
/// from <c>GET /api/public/features</c> as a camelCase key), <c>[FeatureGate(FeatureFlags.X)]</c> on the endpoints,
/// <see cref="IFeatureFlags"/> in background jobs and services.
/// </remarks>
public static class FeatureFlags
{
    public const string SectionName = "Features";

    /// <summary>
    /// D10: Airbnb / Booking.com partner API integrations (#31-35, in freeze): <c>api/ota</c>,
    /// <c>api/properties/{id}/ota-integrations</c>, <c>webhooks/ota/{platform}</c>, the OTA adapters and the
    /// <c>ota-sync-all</c> / <c>booking-pull-all</c> recurring jobs. iCal import/export is not behind this flag.
    /// </summary>
    public const string DemoWorkspaces = nameof(DemoWorkspaces);
    public const string DemoBookingSite = nameof(DemoBookingSite);

    public const string OtaPartnerApi = "OtaPartnerApi";

    public const string BookingTimelineOperations = "BookingTimelineOperations";

    public const string BookingFlowAgreedTimes = "BookingFlowAgreedTimes";

    public const string OnSiteRequestInlineLookup = "OnSiteRequestInlineLookup";

    public const string AiSupplierDiscovery = "AiSupplierDiscovery";

    public const string RliProvider = "RliProvider";

    /// <summary>
    /// D15 / LT-02: contract signature through an external e-signature provider (docs/documentazione-tecnica.md#11-affitti-lunghi-e-inquilini), off
    /// until the budget and the legal opinion on the FEA exist and a real provider client is written. Off:
    /// <c>POST api/leases/{id}/signing</c> and <c>POST webhooks/esign</c> answer 404, the <c>lease-sign-status-poll</c>
    /// job is not registered and no call reaches a provider. The offline signature (download the contract, have it
    /// signed, upload the signed PDF with the stipula date) is not behind this flag and is the default path. On:
    /// <c>ESign:WebhookSecret</c> is required at startup.
    /// </summary>
    public const string ESignProvider = "ESignProvider";

    /// <summary>
    /// SP-02 (redesign wave, decision D34): booking from the public showcase of a supplier (<c>/fornitori/{slug}</c>), off
    /// until the product owner turns it on. It gates the public reads of the showcase (services, slots, estimate: SP-09) and
    /// the booking endpoints (hold and e-mail check: SP-10) and the customer's own area of a booking (find it again, cancel it,
    /// move it, answer a proposed time: SP-11, <c>api/public/supplier-bookings/*</c>), 404 when off. <b>SP-10 and SP-11 both have
    /// to be deployed before it is turned on</b>: a customer who can book and cannot manage the booking is a promise the e-mails
    /// make and the product does not keep. <b>On, the application needs
    /// <c>Suppliers:Showcase:PrivacyNoticeVersion</c> and, outside Development and Testing, <c>Suppliers:CustomerIndexKey</c></b>
    /// or it does not start (<see cref="Casazen.Core.Options.ShowcaseBookingOptionsValidator"/>). The upkeep jobs of the
    /// bookings are registered whatever the flag says. The service catalog (<c>api/supplier/services</c>) does not depend on
    /// it: every supplier has one.
    /// </summary>
    public const string SupplierShowcaseBooking = "SupplierShowcaseBooking";

    /// <summary>
    /// SP-02 (redesign wave, decision D2): payment of a supplier's work inside CasaZen (direct charge on the supplier's
    /// Stripe account with the platform commission), off until the product owner turns it on. SP-14 puts the supplier's Stripe
    /// Connect account behind it (<c>api/supplier/payments/*</c>: onboarding, state, Express Dashboard link; 404 while it is
    /// off); SP-15a also gates the creation of the payments (a request is taken as an online one only with it on, and the supplier's
    /// payment request is a 404 without it). The processing of the Stripe webhooks (<c>account.updated</c> and, later, the payments in
    /// flight), the payer's page and sessions and the supplier's offline record are not behind it. Without it the existing manual flow
    /// ("Segna pagato" by the host) stays the only one.
    /// </summary>
    public const string SupplierOnlinePayments = "SupplierOnlinePayments";

    /// <summary>
    /// The agency's admin works in the portal of one of its trusted suppliers for it: the services and the agenda, and the requests of
    /// the agency only. Off: <c>api/trusted-suppliers/{id}/delegated-access</c> answers 404, an invite cannot ask for it and the
    /// <c>X-Casazen-Delegated-Supplier</c> header is refused on every supplier route.
    /// </summary>
    public const string SupplierDelegatedAccess = "SupplierDelegatedAccess";

    /// <summary>
    /// SP-04 (redesign wave, decision D8): automatic cancellation of the service requests nobody answered. Every request now
    /// gets a deadline (<c>ResponseDueAt</c>, 120 minutes after its creation for a host's request); with the flag on, the
    /// recurring job <c>service-request-auto-cancel</c> (every 10 minutes) moves the new requests past their deadline to
    /// <c>Annullato</c> (reason <c>NoResponse</c>) and tells the host and the supplier. <b>Off by default</b>: it changes what
    /// happens to the requests that exist, so the product owner turns it on when the console and the apps show the new
    /// status. Off: the job is not scheduled (an earlier schedule is removed) and nothing is ever cancelled by time.
    /// </summary>
    public const string SupplierRequestAutoCancel = "SupplierRequestAutoCancel";

    /// <summary>
    /// SP-BKP (product owner, 2026-10-29/30): backup suppliers for a host's request. With the flag on, a request a host sends to a
    /// supplier (the primary) is sent at the same moment to up to three backups, declared as such: the primary has one hour
    /// (<c>Suppliers:ServiceRequests:PrimaryResponseMinutes</c>) to take the job, and the first backup that accepts has it if the
    /// primary does not. <b>Off by default</b>: it changes what the suppliers receive and what the host sees. The flag only gates the
    /// <b>creation</b> of a group: a group that exists is followed to the end whatever the flag says (the recurring job
    /// <c>service-request-groups</c> is always registered, and the suppliers' answers are not gated), so turning the flag off never
    /// leaves a request hanging. A host can still turn the rule off for its org (<c>Org.SupplierBackupsEnabled</c>) or for one request.
    /// </summary>
    public const string SupplierRequestBackups = "SupplierRequestBackups";

    /// <summary>
    /// SEO-INVITE (product owner, 2026-10-13): CasaZen is on private invitation, prices and the onboarding of new customers are
    /// not defined yet. Off (the default): the public SEO pages carry no call to action to sign up ("Pubblica la tua casa"):
    /// <c>cta</c> is <c>null</c> in <c>GET api/public/content/…</c> and the crawler page has no link to <c>/signup</c>. The
    /// registration itself is closed outside the code: Auth0 "Disable Sign Ups" on every connection, and
    /// <c>Suppliers__AnyComune=false</c> with no pilot comuni (docs/documentazione-tecnica.md#1-architettura-e-responsabilità).
    /// </summary>
    public const string SeoSignupCta = "SeoSignupCta";

    public const string AgencyTier = "AgencyTier";

    /// <summary>
    /// CF-FIX (product owner, 2026-10-25): the ConcordatoFacile service (ADR-005 to ADR-009), on in the test environment and off
    /// in production until CasaZen confirms to ConcordatoFacile that the trial run and the privacy framework (v1.3 R24) are done.
    /// Off: every endpoint of <c>ConcordatoFacileController</c> (checkout, access, gift, signed link, status, the practice
    /// lookup of the upload page) and <c>POST api/leases/drafts/concordatofacile</c> answer 404, and the frontend does not show the
    /// service. <b>Not behind it</b>: the processing of the Stripe webhooks (a payment already made is still recorded), the status
    /// client, the startup validation of the <c>ConcordatoFacile</c> options and the gifts of the admin controller.
    /// </summary>
    public const string ConcordatoFacile = "ConcordatoFacile";

    /// <summary>
    /// DEB-01 (2026-10-31), E03/F04, E22/F01: the identity step of the guest's check-in page: the legal texts and the biometric consent, the reading of the
    /// identity document (MRZ, OCR, NF-10, <c>POST api/public/checkin/{token}/document</c>), the selfie check (liveness, face match, NF-11, ADR-013,
    /// <c>…/selfie-challenge</c> and <c>…/selfie</c>) and the request for a person. <b>Off by default</b>. The models run in the web process (ONNX Runtime on the
    /// CPU: YuNet, MiniFASNetV2, SFace, and the Tesseract data of the MRZ and of the printed fields); they are bundled with the application and pinned by SHA-256
    /// (<c>Biometrics:*:Sha256</c>, <c>MrzOcr:*:Sha256</c>): a file that is missing or has another hash is not used and every verification goes to a person
    /// (<c>docs/documentazione-tecnica.md#7-portale-ospite-check-in-e-accesso</c>). Off, those endpoints answer 404 before anything of the request is read, so no image reaches the application;
    /// the guest's data is entered by hand (<c>POST api/public/checkin/{token}</c>, not behind this flag). Turn it on only once the thresholds are calibrated on
    /// real data, the legal texts are approved and the assessment of the biometric data (art. 9 GDPR) is done. The self-hosted flow of E70-E74
    /// (<see cref="CheckInIdentitySelfHosted"/>) works only together with it.
    /// </summary>
    public const string CheckInIdentityVerification = "CheckInIdentityVerification";

    public const string CheckInFollowUp = "CheckInFollowUp";

    public const string ScheduledArrivalAccess = "ScheduledArrivalAccess";

    /// <summary>
    /// E70-E74 (NF-188..NF-199, product decisions D1-D14 of 2026-11-27): the self-hosted identity verification of the check-in, <b>off by default</b>. On, and
    /// only together with <see cref="CheckInIdentityVerification"/> (alone it does nothing), the identity step follows the self-hosted flow: the verification is
    /// bound to one guest of the session, the document is checked against the registry of the formats (the Italian electronic identity card first), the prefill is
    /// read locally by zones, the presence is proven by a challenge and a sequence of frames, and a versioned policy file decides. Automatic approval also requires
    /// <see cref="CheckInIdentityAutoApproval"/> and honors explicit property or organization segment settings.
    /// Off, the identity step is the one of E03/F04 and E22/F01, unchanged. E70/F01/US01/T01 owns the flag: the other tasks of E70-E74 only read it. It needs no
    /// variable to start (the section <c>IdentityVerification</c> has committed defaults). The frontend reads the key <c>checkInIdentitySelfHosted</c>.
    /// </summary>
    public const string CheckInIdentitySelfHosted = "CheckInIdentitySelfHosted";

    public const string CheckInIdentityAutoApproval = "CheckInIdentityAutoApproval";

    /// <summary>
    /// E70-E74 (NF-195, D9, ADR-013-R20): the minimal evidence kept for the person who reviews a verification (the crop of the portrait of the document and at
    /// most <c>IdentityVerification:Evidence:MaxFrames</c> frames chosen by the server), encrypted, with a short time to live
    /// (<c>IdentityVerification:Evidence:RetentionHours</c>), never an embedding and never for a property in Ticino, <b>off by default</b>. Off, nothing is kept,
    /// as today. It works only with <see cref="CheckInIdentitySelfHosted"/> and <see cref="CheckInIdentityVerification"/> on. E70/F01/US01/T01 owns the flag. It
    /// needs no variable to start. The frontend reads the key <c>checkInIdentityReviewEvidence</c>.
    /// </summary>
    public const string CheckInIdentityReviewEvidence = "CheckInIdentityReviewEvidence";

    /// <summary>
    /// <b>On by default</b> (decision of 2026-11-28; every other flag is off): it only offers the guest the choice. The guest who chooses the automatic validation lets the AI
    /// provider of the platform (<c>Ai:Provider</c>, the same key as every AI function) read the fields the local reading did not find. The photo leaves the process only with that
    /// explicit choice, and the values it gives are marked for the guest to check. Off, or without the choice, the document is read in the process only. The frontend reads the key
    /// <c>checkInAiDocumentReview</c>.
    /// </summary>
    public const string CheckInAiDocumentReview = "CheckInAiDocumentReview";

    /// <summary>
    /// E02/F01/US02/T01 (ADR-023): the Octorate connector, <b>off by default</b> until the sandbox is validated. Off, every endpoint of
    /// the connector answers 404 before authentication: the connection and the consent (<c>api/octorate/connection</c>,
    /// <c>api/octorate/connect/*</c>), the mapping of the listings (<c>api/octorate/properties</c>, <c>api/octorate/mapping/*</c>) and
    /// the webhook (<c>api/webhooks/octorate/{secret}</c>). On, outside Development and Testing, the <c>Octorate</c> options of the consent
    /// are required at startup (<c>OctorateOptionsValidator</c>). This task owns the flag: the other Octorate tasks only read it.
    /// </summary>
    public const string OctorateConnector = "OctorateConnector";

    public const string InstitutionalSenderSettings = "InstitutionalSenderSettings";

    /// <summary>
    /// The unfinished marketing module, <b>off by default</b> until it is safe to send. It closes the
    /// CRM profiles (<c>api/crm/*</c>), the segments and the campaigns (<c>api/campaigns/*</c>), and the menu entries of the web app that open
    /// them (the frontend reads the key <c>crmMarketing</c>). Off, every endpoint of <c>CrmController</c> and <c>CampaignsController</c> answers
    /// 404 like a route that does not exist, before authentication, and the Hangfire job that sends a campaign scheduled before
    /// (<c>CampaignSendJob</c>) sends nothing: it logs a warning, ends without a retry and puts the campaign back to <c>Approved</c>.
    /// <b>Not behind it, on purpose</b>: the public consent, confirmation, unsubscribe and welcome endpoints, the GDPR endpoints, and the
    /// collection of contacts and consents at the check-in and at the checkout: a legal record is made whatever the flag says, also without
    /// the key (the withdrawal the host records is saved and its suppression is skipped, with an error in the log). On, outside Development and
    /// Testing, <c>Crm:ContactIndexKey</c> is required at startup (<c>CrmOptionsValidator</c>), and only then.
    /// </summary>
    public const string CrmMarketing = "CrmMarketing";

    public const string MarketingGuestInterestAi = "MarketingGuestInterestAi";

    /// <summary>
    /// The content studio of the marketing module, <b>off by default</b>: content shaped for each channel (e-mail with cover, title, preheader and
    /// button; Instagram, Facebook and LinkedIn posts with hook, hashtags and photos), rewritten by the AI on the host's instruction or edited by hand,
    /// every version kept and restorable, and the preview of the e-mail drawn by the same renderer that sends it. It needs <c>CrmMarketing</c>. Off, the
    /// endpoints of the content answer 404 and the studio writes the plain copy it wrote before.
    /// </summary>
    public const string MarketingContentStudio = "MarketingContentStudio";

    /// <summary>
    /// The publication of the studio's posts on the host's own Facebook Page and Instagram account, <b>off by default</b>. The provider of new
    /// connections is <c>Social:Provider</c>: Meta Graph directly by default (<c>Social:Meta</c>), Ayrshare (<c>Social:Ayrshare</c>, also LinkedIn) as
    /// an option; Meta's deauthorize and data deletion callbacks answer whatever this flag says. It needs <c>CrmMarketing</c> and
    /// <c>MarketingContentStudio</c>. Off, the endpoints of the social accounts and of the posts answer 404, and a post scheduled before is not
    /// published: its job marks it failed with <c>marketing_social_disabled</c>.
    /// </summary>
    public const string MarketingSocialPublishing = "MarketingSocialPublishing";

    /// <summary>
    /// The confirmation e-mail sent to a whole imported list at once, <b>off by default</b>: the host asks it after an import and every
    /// address imported with a declared consent or soft opt-in, never asked before, gets one message (at most <c>Crm:ImportConfirmationDailyLimit</c>
    /// for each org a day). A message that asks for a consent is itself promotional for the Garante when nothing grounds it, so it waits for the
    /// legal review of the wording and a check of how the bounces of old lists are handled. It needs <c>CrmMarketing</c>. Off, the endpoint answers
    /// 404 and the host asks the confirmation one guest at a time. The frontend reads the key <c>marketingImportConfirmation</c>.
    /// </summary>
    public const string MarketingImportConfirmation = "MarketingImportConfirmation";

    /// <summary>
    /// The viewer of a campaign, <b>off by default</b>: one page per campaign with the e-mail drawn by the server as the guest receives it, the
    /// timeline, the audience counted at the send and the actions its status allows (edit, withdraw, reschedule, send now, duplicate, test send). It
    /// needs <c>CrmMarketing</c> and <c>MarketingContentStudio</c>, because a campaign is edited in the studio. Off, the campaigns keep the card of
    /// the list and its endpoints answer 404. The frontend reads the key <c>marketingCampaignViewer</c>.
    /// </summary>
    public const string MarketingCampaignViewer = "MarketingCampaignViewer";

    /// <summary>
    /// Why a group reaches who it reaches, <b>off by default</b>: the reasons each guest is or is not reachable (no consent, waiting for the
    /// confirmation, a channel forward address, a test address, unsubscribed), the members of a group and the system groups kept up to date from
    /// the stays. It needs <c>CrmMarketing</c> and changes no legal rule of the contacts. Off, the groups page is the one of today and the endpoints
    /// answer 404. The frontend reads the key <c>marketingAudienceInsights</c>.
    /// </summary>
    public const string MarketingAudienceInsights = "MarketingAudienceInsights";

    /// <summary>
    /// The contents for all the homes of the org («Tutte le case»), <b>off by default</b>: an e-mail, a newsletter or a post with no property,
    /// about the whole portfolio and linking the org's site, and the search of the events by comune. Only who reaches the whole org may create one,
    /// because the send reaches every guest of the org. It needs <c>CrmMarketing</c>, and <c>MarketingContentStudio</c> for the studio. Off, a
    /// content without a property is refused as before (<c>property_not_found</c>). The frontend reads the key <c>marketingAllHomes</c>.
    /// </summary>
    public const string MarketingAllHomes = "MarketingAllHomes";

    /// <summary>
    /// The org's own images for the studio, <b>off by default</b>: uploaded photos, promotional graphics drawn in the browser and photos of the place
    /// taken from Wikimedia Commons under a free licence with their credit, kept in the public storage and accepted by the studio besides the photos
    /// of the properties. It needs <c>CrmMarketing</c> and <c>MarketingContentStudio</c>. Off, the studio uses the photos of the properties only and
    /// the endpoints answer 404. The frontend reads the key <c>marketingMediaLibrary</c>.
    /// </summary>
    public const string MarketingMediaLibrary = "MarketingMediaLibrary";

    /// <summary>
    /// The e-mail templates by theme, <b>off by default</b>: preset templates in Italian and English and the org's own ones, written by hand or by
    /// the AI, from which an e-mail starts in the studio. It needs <c>CrmMarketing</c> and <c>MarketingContentStudio</c>. Off, an e-mail starts from a
    /// blank text as before and the endpoints answer 404. The frontend reads the key <c>marketingEmailTemplates</c>.
    /// </summary>
    public const string MarketingEmailTemplates = "MarketingEmailTemplates";

    /// <summary>
    /// The social area of the marketing module, <b>off by default</b>: the page with the connected accounts, the posts and their calendar, and the
    /// step-by-step creation of a post or an ad. It needs <c>CrmMarketing</c> and <c>MarketingContentStudio</c>; the publication itself stays behind
    /// <c>MarketingSocialPublishing</c>. Off, posts and ads are created in the window of the campaigns page as before and the new endpoints answer
    /// 404. The frontend reads the key <c>marketingSocialHub</c>.
    /// </summary>
    public const string MarketingSocialHub = "MarketingSocialHub";

    /// <summary>
    /// E10/F01/US01/T02 (NF-104..NF-107): the activation of CasaZen with Octorate, <b>off by default</b> until the plan, the flows and the
    /// panel steps are ready to be shown. Off, every endpoint of epic E10 answers 404 before authentication
    /// (<c>api/onboarding/flows/*</c> and the ones the later tasks of E10 add) <b>except</b> <c>GET api/onboarding/status</c>, which stays
    /// reachable and answers exactly as before (its <c>flows</c> member is empty). On, that endpoint also gives the summary of the six
    /// flows to a caller who passes <c>property.read</c>. This task owns the flag: the other E10 tasks only read it. It needs no variable
    /// to start: nothing in the application is configured by it.
    /// </summary>
    public const string OctorateOnboarding = "OctorateOnboarding";

    /// <summary>
    /// E06/F02/US02/T02 (NF-82, FIS-02, PO-05): the issuance of fiscal documents by CasaZen, <b>off by default</b> until the accountant has approved the
    /// rules of the documents (<c>FiscalDocuments</c> options) and the issuance (epic E06/F01) is delivered. It gates only two things: the issuance
    /// itself, and the choice of the mode «CasaZen issues, direct bookings only» of the issuer setting (<c>PUT api/fiscal/documents/settings</c> answers
    /// 422 <c>document_issuance_not_available</c> for it while the flag is off; a booking cannot be locked to CasaZen as its issuer either). Not behind
    /// it: reading and saving the setting for the other two modes (Octorate, the accountant), the invoice data of a booking and the reading of the
    /// documents Octorate issued. It needs no variable to start. This task owns the flag: the other tasks of epic E06 only read it.
    /// </summary>
    public const string FiscalDocumentIssuance = "FiscalDocumentIssuance";

    /// <summary>
    /// E06/F02/US01/T04 (NF-81, NF-82, FIS-01, FIS-02): the sync of the billing data with Octorate, <b>off by default</b> until the customer (address
    /// book) endpoints are proven in the Octorate sandbox and CasaZen's outbound IPs are whitelisted (Octorate refuses the guests' sensitive data
    /// before that). It gates two handlers and nothing else: the pre-fill of the invoice data of a booking imported from Octorate (<c>BookingCreated</c>)
    /// and the write of the billing data saved in CasaZen to Octorate, only where Octorate is the issuer (<c>InvoiceDataSaved</c>). Both also need
    /// <c>Features:OctorateConnector</c>. It needs no variable to start. This task owns the flag: the other tasks of epic E06 only read it.
    /// </summary>
    public const string OctorateBillingSync = "OctorateBillingSync";

    /// <summary>
    /// E03/F02/US01/T03 (NF-52, CHK-12): the compliance traffic light of the cockpit, <b>off by default</b> until the proofs it asks for can be
    /// archived. It gates <c>GET api/compliance/summary</c> and the two other readers of the same summary (the Home of the day,
    /// <c>GET api/dashboard/today</c>, and «Gestisci con AI»). Off, the summary is exactly what it was before: the items carry no light, reason or
    /// evidence, the five new sections (<c>identityPending</c>, <c>receiptsToUpload</c>, <c>manualSendsRequired</c>, <c>connectionsToFix</c>,
    /// <c>periodItems</c>) are empty, the section of the stays to send by hand lists every stay as before, the status is not even evaluated and the
    /// feed of the red and yellow items into the «Da fare» list (<c>ComplianceActivityFeeder</c>) writes nothing. On, every item says whether the host
    /// is compliant and the «Da fare» list is kept in step with the cockpit. Why it is off: nothing in the application archives the proofs that turn
    /// an item green yet (the receipts and tax proofs of <c>ManualComplianceProof</c>, the receipt a report points to), so on, every stay of the last 90
    /// days would get a red To do nobody can close. Also behind it (E03/F02/US03/T01): the coverage report of the proof archive (<c>GET api/compliance/report</c> and
    /// <c>report/export</c>, 404 while off) and the coverage CSV of the ZIP of the proofs. Not behind it: <c>GET api/properties/{propertyId}/compliance/connection-health</c>,
    /// which writes nothing, and the archive of the proofs itself (list, download, export, upload, the log of a stay). It needs no variable to start. This task owns the flag: the other tasks of epic E03 only read it.
    /// </summary>
    public const string ComplianceTrafficLight = "ComplianceTrafficLight";

    /// <summary>
    /// E05/F02/US02/T02 (NF-63, AI-06, FD-21): the translation of a message by CasaZen's AI, <b>off by default</b>. What a guest wrote is personal data,
    /// and the AI provider is an external sub-processor (DeepSeek, with its seat and its archives in China, the basis of the transfer being a decision
    /// of the product owner: <c>docs/documentazione-tecnica.md#14-routine-ai-e-funzioni-generative</c>). Off, <c>POST api/messages/translate</c> never asks the AI provider anything, not even for the text
    /// the host is writing: it asks the channel manager to translate the message it holds (the id of its message, no word of CasaZen's leaves) and,
    /// when that cannot be done either, answers 422 <c>translation_unavailable</c>. The endpoint itself, the templates and the reply are not behind it.
    /// On, the text goes to the provider after the scrub of <c>MessageTranslationPrompt</c> (e-mail addresses, phone numbers, fiscal codes and the names of
    /// the conversation; documents and addresses of a person are not recognized). It needs no variable to start; it works only with an AI provider in
    /// effect (<c>Ai__Provider</c> and <c>Ai__ApiKey</c>). Turn it on only after the product owner has decided the transfer.
    /// </summary>
    public const string MessageTranslationAi = "MessageTranslationAi";

    /// <summary>
    /// E06/F03/US02/T01 (NF-84, FIS-04, D19): the import of the documents Octorate issued, <b>off by default</b> until the documents list is proven on a
    /// structure with the invoice module: the operations are documented in the OpenAPI (S24) but the sandbox answers an empty list (S25), so the
    /// names of the members are not verified. It gates the recurring job <c>octorate-document-import</c> (removed while off), the import service and
    /// <c>GET api/fiscal/documents/{id}/octorate-pdf</c> (404 while off). It also needs <c>Features:OctorateConnector</c> and an org whose issuer is
    /// Octorate with a connected connection. It needs no variable to start. This task owns the flag.
    /// </summary>
    public const string OctorateDocumentImport = "OctorateDocumentImport";

    /// <summary>
    /// E05/F05/US01/T01 (NF-66, NF-67, PO-08, PO-09): the assistant that answers guests' messages, <b>off by default</b>. What a guest wrote is personal data
    /// and the AI provider is an external sub-processor: the flag stays off until the privacy notice, the processing agreement and the <c>Ai:Subprocessor</c>
    /// details of PO-09 exist. Off, every endpoint of the assistant (<c>api/assistant/*</c>: the knowledge base, the rules, the situations and, with the later
    /// tasks of the feature, the drafts and the lessons) answers 404 before authentication, and the assistant processes no message. The frontend reads the key
    /// <c>messageAssistant</c> from <c>GET api/public/features</c>. This task owns the flag: the other tasks of feature E05/F05 only read it. It needs no
    /// variable to start: nothing in the application is configured by it. Even with the flag on, no organization is served until it turns its own switch
    /// on (<c>OrgAssistantRules.Enabled</c>, off by default).
    /// </summary>
    public const string MessageAssistant = "MessageAssistant";

    /// <summary>
    /// Lets the assistant of the guests' messages send a draft by itself, <b>off by default</b>. Even on, a draft goes out only for an organization (or a property)
    /// that turned its own auto-send switch on, when its confidence reaches the threshold of the rules and no rule of <c>ThresholdAutoSendGate</c> stops it; every
    /// other draft waits for approval as before. Off, the gate refuses every draft and the frontend (key <c>assistantAutoSend</c>) does not draw the switch.
    /// </summary>
    public const string AssistantAutoSend = "AssistantAutoSend";

    /// <summary>
    /// Adds the house guide of a property («Guida della casa») to what the assistant knows, <b>off by default</b>: the facts of the guide go into the drafts next to
    /// the listing, and where the two disagree the assistant says so and asks the host which is right (<c>KnowledgeConflicts</c>). The reserved sections of the
    /// guide (access, Wi-Fi) are never read. The frontend reads the key <c>assistantHouseGuideKnowledge</c>.
    /// </summary>
    public const string AssistantHouseGuideKnowledge = "AssistantHouseGuideKnowledge";

    public const string WhatsAppHub = "WhatsAppHub";

    /// <summary>
    /// E14/F01/US01/T01 (NF-114, D9, D15): the invoices of the property manager to the owners, made by CasaZen from a version of the owner statement, <b>off by
    /// default</b> and turned on only in the test environment until the accountant confirms the ⚖ choices (R4, I10, I11). Off, every endpoint of
    /// <c>api/owner-invoices</c> (the list, the draft, the issue, the credit note, the discard of a draft), <c>POST api/agency-invoices/generate</c> (the drafts of a
    /// period) and who holds the portal accounts (<c>PUT api/billing-setup/channels</c>, <c>api/billing-setup/channel-account-holders</c>, a part of the billing setup
    /// that needs <see cref="FiscalDocumentIssuance"/> too) answer 404 before authentication, and the section <c>channels</c> of <c>GET api/billing-setup</c> shows no
    /// values. <b>Not behind it</b>: the reading of the legacy agency invoices; the PDF and the XML of an owner invoice (reads of <c>api/fiscal/documents</c>: a
    /// document issued stays a document). The endpoints of the guest documents refuse to change an owner invoice (422 <c>document_owner_invoice</c>). It needs no
    /// variable to start. The frontend reads the key <c>ownerInvoicing</c>.
    /// </summary>
    public const string OwnerInvoicing = "OwnerInvoicing";

    public const string AccountantPackage = "AccountantPackage";

    /// <summary>
    /// E25/F01/US01/T01 (NF-119, decision O12): the tourist tax paid online in the guest check-in, on the organization's own connected account, <b>off by
    /// default</b> and turned on only in the test environment after the merge. Off, the endpoints of the guest (<c>GET api/public/checkin/{token}/tourist-tax</c>,
    /// <c>POST …/tourist-tax/payment-intent</c>), the host's «Pagata in struttura» (<c>POST api/bookings/{id}/tourist-tax/paid-at-property</c>) and the setting of
    /// the organization (<c>api/orgs/me/tourist-tax-settings</c>) answer 404 before authentication, <c>GET api/bookings/{id}/tourist-tax</c> has no
    /// <c>collection</c> block and the consumer of the booking events (the refund of a cancelled stay, the «To do» of a difference) does nothing. On, a guest
    /// pays only where the organization turned its own setting on and its account takes payments (409 <c>tourist_tax_payment_not_available</c> otherwise).
    /// <b>Not behind it</b>: the Stripe webhooks of a payment already made (it is recorded). It needs no variable to start. The frontend reads the key
    /// <c>touristTaxOnlinePayment</c>. The lock code is never held back unless the organization turns on <c>TouristTaxRequiredBeforeAccessCode</c>: then the server
    /// holds it back (<c>IAccessCodeService.ReleaseToGuestAsync</c>, the gate of every release to a guest) while the stay owes a tax the guest can pay online and has
    /// not paid; the selfie step answers <c>lockCodeHeld: tourist_tax_due</c> instead of the code.
    /// </summary>
    public const string TouristTaxOnlinePayment = "TouristTaxOnlinePayment";

    /// <summary>
    /// E01/F04/US01/T03 (NF-21, DEB-06, ADR-022): the automation routines, <b>off by default</b> until the actions a host needs are real (today the To do of
    /// <c>CreateActivity</c> and the wait; the others are listed by <c>RoutineActionCatalog</c> as not available yet). It closes the whole module. Off, every
    /// endpoint of <c>RoutinesController</c> (<c>api/routines</c>: the list, one routine, its changes, its log, the simulation and the catalog of the actions)
    /// answers 404 like a route that does not exist, before authentication; no routine runs (the engine ignores the events of the bus, and a wait that
    /// comes due changes nothing: the job reads and writes nothing and the execution stays waiting); and <c>TimeEventEmitterJob</c> writes no time trigger.
    /// The routines already saved are kept. It needs no variable to start. The frontend reads the key <c>routines</c> (the routines page).
    /// </summary>
    public const string Routines = "Routines";

    /// <summary>
    /// E23/F01/US01/T01 (NF-122, NF-63, decision O10 of the operations plan of 2026-11-14): the check-in link of a booking of a portal that has no e-mail address goes to the guest
    /// in the reservation thread of the portal chat, once, as an automatic message, and the booking shows a waiting state («in attesa del permesso chat», «in attesa della
    /// conversazione») with a «To do» whose «Copia link» lets the host carry the link itself. <b>Off by default</b> and turned on only in the test environment: the chat of the
    /// channel manager needs a permission of the application that Octorate has not given in the sandbox. Off, the daily job <c>guest-checkin-send</c> behaves as before (it
    /// writes the delivery record of the booking with the state <c>WaitingContact</c>, so the host can see why, and raises no «To do»), the hourly job
    /// <c>checkin-link-delivery-retry</c> is not scheduled and <c>GET api/bookings/{id}/checkin/link-delivery</c> only reads what was recorded. It needs no variable to start,
    /// and works only while <see cref="OctorateConnector"/> is on too. The frontend reads the key <c>portalChatCheckInLink</c>.
    /// </summary>
    public const string PortalChatCheckInLink = "PortalChatCheckInLink";

    /// <summary>
    /// E23/F01/US01/T02 (NF-122, NF-63, S18, D24): for a booking of a portal that has no e-mail address, CasaZen reads the e-mail address of the guest from the channel manager
    /// (<c>POST /rest/v2/reservation/{acc}/{refer}/contactInfo</c>), <b>once for the booking, for the check-in link only</b>, never in bulk and never into the CRM, and sends the link
    /// by e-mail; a phone number that comes with it is kept for the host's view only. <b>Off by default</b>: Octorate releases the contact only to the static outbound IP
    /// addresses registered with it, and the Railway plan that gives them (Pro) is not active. Off, nothing is asked. On without the registration, the read is refused (401 or
    /// 403): the booking waits in the state <c>WaitingStaticIps</c> and the read is repeated at most once a day. It needs no variable to start, and works only while
    /// <see cref="OctorateConnector"/> is on too. The frontend reads the key <c>guestContactInfo</c>.
    /// </summary>
    public const string GuestContactInfo = "GuestContactInfo";

    /// <summary>
    /// E17/F01/US02/T01 (NF-116, NF-86, D13, D15): the submission of the Italian electronic invoices to the SDI through the accredited channel (the provider adapter) and
    /// their correction after a rejection, <b>off by default</b> and turned on only in the test environment until the accountant confirms the ⚖ choices (the provider, the
    /// reuse of the number of a rejected document). Off, the write endpoints of <c>api/fiscal/documents/{id}/sdi</c> (<c>submit</c>, <c>declare</c>, <c>correct</c>) and the webhook
    /// of the provider (<c>api/webhooks/sdi/{secret}</c>) answer 404 before authentication, and the recurring job <c>fiscal-sdi-status</c> is removed; the state of a document
    /// (<c>GET api/fiscal/documents/{id}/sdi</c>) is a read and stays. They are behind <see cref="FiscalDocumentIssuance"/> too. With no provider configured
    /// (<c>Sdi:Provider:*</c>) a submission answers <c>NotConfigured</c> and changes nothing, and the manual declaration works all the same. The frontend reads the key
    /// <c>sdiSubmission</c>.
    /// </summary>
    public const string SdiSubmission = "SdiSubmission";

    public const string PlatformFiscalAutomation = nameof(PlatformFiscalAutomation);

    /// <summary>
    /// Every payment collected by CasaZen ends in the staff list of the CasaZen invoices, <b>off by default</b>: the checkouts of the lease on agreed rent and of the lease
    /// registration ask Stripe for an invoice, as the AI and SDI top-ups already do, and a daily job records the paid Stripe invoices that no webhook delivered
    /// (<c>platform-invoices-reconcile</c>). Off, those checkouts create no invoice and the schedule of an earlier deploy is removed. It needs no variable to start.
    /// </summary>
    public const string PlatformChargeInvoices = nameof(PlatformChargeInvoices);

    /// <summary>
    /// The subscription to CasaZen paid from inside CasaZen (decision of the product owner, 2026-12-19): the billing pages of the workspace and of the supplier list the open
    /// invoices of the Stripe customer, pay one with the saved card after a confirmation, and save or change the card in the Stripe Payment Element embedded in the page
    /// (<c>api/billing/payment</c>, <c>api/supplier/billing/payment</c>). Saving a card makes it the default of the customer and of its live subscriptions and turns a
    /// subscription sold by invoice into one charged automatically. The Stripe portal stays for cancelling and changing plan. <b>Off by default</b>: off, those
    /// endpoints answer 404 and the pages open the Stripe portal as before. Needs <c>Stripe:SecretKey</c> and <c>Stripe:PublishableKey</c> of the same mode. The frontend
    /// reads the key <c>subscriptionInAppPayments</c>.
    /// </summary>
    public const string SubscriptionInAppPayments = nameof(SubscriptionInAppPayments);

    /// <summary>
    /// The Design Partner program of the agreement of the product owner (docs/partnership-design-partner.md, art. 4): a code typed at signup gives 30% off the Base
    /// offer for 36 months, and with it two monthly packages sold only to partners, AI 10M tokens (module plus <c>ai-partner</c>) and SDI 300 documents per VAT number
    /// (module plus <c>sdi-partner</c>). The code is a Stripe promotion code of the coupon <c>casazen-design-partner-30</c> (30%, 36 months), the same one the move to the current price list applies; checkout applies it
    /// and records it in the subscription (<c>POST api/billing/design-partner/check</c> checks it first). <b>Off by default</b>: off, the check answers 404, a signup with a
    /// code is refused and the packages are not sold. Needs <see cref="Base31Checkout"/> and <c>Billing:Base31:Prices:ai-partner</c> and <c>sdi-partner</c>.
    /// The frontend reads the key <c>designPartnerProgram</c>.
    /// </summary>
    public const string DesignPartnerProgram = nameof(DesignPartnerProgram);

    /// <summary>
    /// The channel of each organization's electronic invoices to the SDI (decision of the product owner, 2026-12-04): CasaZen pays the intermediary for every file it sends, so
    /// it sends only for the organizations that chose its channel (<c>Org.SdiChannel</c>, <c>PUT api/fiscal/sdi/channel</c>); every other organization uploads the XML to its
    /// own service and declares it sent. <b>Off by default</b>: off, the channel is the same for everybody, as before (<see cref="SdiSubmission"/> and the provider decide),
    /// <c>api/fiscal/sdi/channel</c> and the count of the submissions for the staff (<c>GET api/admin/sdi-usage</c>) answer 404. The submissions are counted whatever the flag
    /// says. Needs <see cref="SdiSubmission"/> and <see cref="FiscalDocumentIssuance"/> to matter. It needs no variable to start. The frontend reads the key <c>sdiChannelChoice</c>.
    /// </summary>
    public const string SdiChannelChoice = "SdiChannelChoice";

    /// <summary>
    /// E18/F01/US03/T01 and E18/F01/US02 (NF-117, D15): the Italian tax reporting of the owners (the checks of the limit of units and of the company tenant, and the exports of the
    /// Certificazione Unica, the 770 and the communication of the short-let contracts, the owner's view of its withholding, and the year-end exports of the tourist tax), <b>off by default</b>
    /// and turned on only in the test environment until the accountant confirms the ⚖ choices (I6, I7, I8, T2). Off, every endpoint of <c>OwnerTaxDecisionsController</c>
    /// (<c>api/owner-tax-decisions</c>, <c>api/owners/{id}/tax-checks</c>, <c>api/owners/{id}/external-short-let-units</c>) answers 404 before authentication, and the warnings the UI shows are
    /// not made: no <c>warnings</c> in the owner readiness, no non-blocking issue on the statement versions, no «Da fare» <c>company_tenant_decision</c>. The same 404 for the new exports of
    /// <c>WithholdingController</c> (<c>api/withholding/annual/{year}/export</c>, <c>api/withholding/annual/{year}/owners/{id}/pdf</c>, <c>api/withholding/770/{year}/export</c>,
    /// <c>api/withholding/contracts-communication/{year}/export</c>) and of <c>TouristTaxSummaryController</c> (<c>api/tourist-tax/year-end/{year}/declaration|agent-account|ticino</c>);
    /// with it off <c>GET api/owner-portal/withholding</c> answers the empty summary it was. <b>Not behind it, on purpose</b>: the facts of the withholding
    /// (<c>IOwnerTaxChecks.TreatmentOfStaysAsync</c>: an owner past the limit is a business whatever the screens show; a decision already recorded is followed), the field
    /// <c>coOwnerTaxReporting</c> of the mandate, the annual data and its filing states (<c>api/withholding/annual</c>) and the F24 data. It needs no variable to start.
    /// The frontend reads the key <c>taxReportingExports</c>.
    /// </summary>
    public const string TaxReportingExports = "TaxReportingExports";

    /// <summary>
    /// E20/F02/US01/T02 (NF-121, NF-16, decision O4): the deletion of the guests' documents once the stay is covered by an archived Alloggiati receipt, <b>off by default</b>: the
    /// deletion cannot be undone, so it is turned on in the test environment after the merge and in production only after the test has shown it. Off, the daily job
    /// <c>guest-document-purge</c> and the run queued after a receipt upload read nothing and delete nothing. On, the photos of identity documents a verification kept (the objects
    /// and the rows) and the legacy scan of the booker of every stay that a receipt covers are deleted; the document data of the guests of the stay (<c>StayGuest</c>) are never
    /// touched. No endpoint is behind it and it needs no variable to start. The frontend reads the key <c>purgeDocumentsAfterReceipt</c>.
    /// </summary>
    public const string PurgeDocumentsAfterReceipt = "PurgeDocumentsAfterReceipt";

    /// <summary>
    /// E05/F07/US01/T01 (NF-71, MSG-11, ADR-022-R11): the scheduled messages of the routines, <b>off by default</b> and turned on only in the test environment until the product owner
    /// confirms the send window and the retry times (<c>Messaging:ScheduledMessages</c>). Off, nothing is planned (the hourly job <c>scheduled-message-plan</c> and the handler of the booking
    /// events do nothing), the sweep <c>scheduled-message-sweep</c> is not scheduled, the three endpoints of <c>ScheduledMessagesController</c> answer 404 before authentication, and the
    /// action <c>MessageToGuest</c> of a routine does what it did before (it writes to the conversation of the booking with the template it names, no row of the plan, no variable of the
    /// check-in link or of the access code). On, the action goes through the plan: the message is planned for each booking, edited or skipped by the host, and sent once, whichever of the
    /// routine, the sweep and «Send now» reaches it first. It works on the routines, so it also needs <see cref="Routines"/> on: with the module of the routines closed nothing is planned or
    /// sent, whatever this flag says. It needs no variable to start. The frontend reads the key <c>scheduledMessages</c>.
    /// </summary>
    public const string ScheduledMessages = "ScheduledMessages";

    /// <summary>
    /// E40 (NF-140..NF-143, site integration plan §5.8-§5.10): the guest area, the owner portal and the links on the agency's own domain, <b>off by default</b>. Off, every org is
    /// served exactly as before: <c>GET api/public/resolve-host</c> reports no surface (<c>surfaces</c> and <c>ownerLoginReady</c> false), <c>GET api/orgs/{orgId}/domain</c> has no
    /// <c>surfaces</c> block and <c>PUT api/orgs/{orgId}/domain/surfaces</c> answers 404 before authentication, the links of the e-mails stay on the CasaZen domain and the CORS of a
    /// verified domain covers <c>/api/public</c> and <c>/api/legal</c> only. On, an org with a verified custom domain it pays for chooses what its domain serves besides the
    /// booking site (<c>HostSurfaceRules</c>); a platform subdomain never serves more. It needs no variable to start. The frontend reads the key <c>whiteLabelHost</c>.
    /// </summary>
    public const string WhiteLabelHost = "WhiteLabelHost";

    /// <summary>
    /// E40 (NF-141, site integration plan §5.7): the automatic registration of the callback, logout and web-origin URLs of each verified domain in the shared Auth0 tenant through
    /// the Management API, <b>off by default</b>: it needs Management credentials with <c>update:clients</c>. Off, the owner sign-in on an agency domain waits for CasaZen (the state
    /// <c>Pending</c>, shown as <c>ownerLoginAutomatic: false</c> in the domain settings) and the step is done by hand. It works only with
    /// <see cref="WhiteLabelHost"/> on. The frontend reads the key <c>auth0HostSync</c>.
    /// </summary>
    public const string Auth0HostSync = "Auth0HostSync";

    /// <summary>
    /// E41-E43 (NF-144..NF-149, site integration plan §5.2-§5.4): the embeddable booking pages, the page «Incorpora nel tuo sito», the WordPress plugin and the Google Tag Manager
    /// container of the agency, <b>off by default</b>. Off, <c>GET api/public/resolve-host</c> and <c>GET api/public/orgs/{slug}</c> report <c>embedEnabled</c> false,
    /// <c>resolve-host</c> gives no container id (<c>tracking.gtmContainerId</c> null), <c>GET api/orgs/{orgId}/domain</c> has no <c>tracking</c> block and
    /// <c>PUT api/orgs/{orgId}/domain/tracking</c> answers 404 before authentication. It needs no variable to start. The frontend reads the key <c>siteEmbed</c>.
    /// </summary>
    public const string SiteEmbed = "SiteEmbed";

    /// <summary>
    /// E30/F02/US01/T01 (NF-127, D9, casazen/backend#979): the staged alerts about the 24 hours of the notification of the guests of a Ticino property to the
    /// cantonal police, <b>off by default</b> and turned on only in the test environment until the product owner has seen them on a real arrival. Off, the hourly
    /// <c>stay-alerts</c> job reads no Ticino day and writes no alert state, and nothing is queued: no e-mail, no push, no entry of the bell. On, every
    /// arrival day of a Ticino property that is not closed (no receipt of the portal, and the declaration when it exists) gets three stages, each sent once:
    /// the arrival day («prepare the file»), six hours before the deadline, and overdue followed by at most two reminders, to the contact address of the organization
    /// (the one e-mail) and to the person in charge of the property and the administrators of the organization who also hold <c>alloggiati.submit</c>, the permission that declares the day
    /// (push, bell and the live update of the open pages, the types <c>ticino-notification-due</c> and <c>ticino-notification-overdue</c>; <c>ComplianceAlertAudience</c>). The cockpit section of the days to notify (<c>ticinoNotifications</c>) is not behind it. Independent of
    /// <see cref="ComplianceTrafficLight"/>. It needs no variable to start. The thresholds are <c>Compliance__Ticino*</c>. The same job and flag also run the alerts of the arrival
    /// days of a property in another canton (E31/F02/US01/T01, <c>swiss-notification-due</c> and <c>swiss-notification-overdue</c>, the same thresholds), for the days that
    /// <see cref="GuestRegistrationRegimes"/> lets the assisted notification list.
    /// </summary>
    public const string TicinoNotificationAlerts = "TicinoNotificationAlerts";

    /// <summary>
    /// The alerts of the deadlines of the month-end close of the owners in the bell of the administrators of the org (the owner and the <c>Admin</c>s, the people the page
    /// «Chiusura mensile» is for), <b>off by default</b> and turned on only in the test environment until the product owner has seen them on a real month. Off, the daily
    /// <c>owner-close-deadline-alerts</c> job is not scheduled and nothing is written. On, each org gets once per stage: the F24 of the withholding of the previous month ten
    /// and three days before the 16th and once it is late (<c>owner-f24-deadline</c>, <c>owner-f24-overdue</c>), the Certificazione Unica of the previous year in the same
    /// stages before 16 March (<c>owner-cu-deadline</c>, <c>owner-cu-overdue</c>), and the owners of the previous month still open from the 10th (<c>owner-close-reminder</c>).
    /// No push on a phone, no e-mail. The page shows the same deadlines whatever this says. It needs no variable to start. The frontend reads the key <c>ownerCloseDeadlineAlerts</c>.
    /// </summary>
    public const string OwnerCloseDeadlineAlerts = "OwnerCloseDeadlineAlerts";

    /// <summary>
    /// E29/F02/US01/T01 (NF-125, D3, D5, D12, casazen/backend#979): the regimes of the registration of the guests of Italy and of the 26 cantons, <b>off by default</b> and
    /// turned on only in the test environment until the product owner has read what the catalog says of a canton. Off, <c>GET</c> and <c>PUT api/properties/{id}/guest-registration</c>
    /// answer 404 before authentication, nothing reads the host's setting of a property (<c>Properties.GuestNotificationOverride</c>: the one resolver answers as if it were
    /// empty) and Ticino behaves exactly as before. On, the card of a property says what its place asks (obligation, channel, deadline, retention, sources and how certain they
    /// are, and what CasaZen does) and whether CasaZen treats the duty as required, not required or left to the host (<c>Ask</c>): only a regime verified as an obligation to report
    /// to an authority that covers private rentals is <c>Required</c> by default, any other canton is <c>Ask</c>. It also gates the assisted notification of the other cantons
    /// (E31/F02/US01/T01, NF-131): <c>GET api/properties/{id}/swiss/notification-day</c> and <c>POST</c> and <c>DELETE …/swiss/notification-declare</c> (404 before authentication while off)
    /// and the cockpit section <c>swissNotifications</c> (empty while off), and the guest register of any Swiss property (E31/F01/US01/T01, NF-130): <c>GET api/properties/{id}/swiss/guest-register</c>
    /// and <c>…/guest-register/info</c> (404 before authentication while off). The readiness of a Swiss property (the municipality, the structure
    /// number of Ticino) is <b>not</b> behind it. It needs no variable to start. The frontend reads the key <c>guestRegistrationRegimes</c>.
    /// </summary>
    public const string GuestRegistrationRegimes = "GuestRegistrationRegimes";

    public const string GuestPortal = "GuestPortal";

    public const string GuestPortalSupplierServices = "GuestPortalSupplierServices";

    public const string GuestGuideMedia = "GuestGuideMedia";
    public const string GuestPortalAutoReplies = "GuestPortalAutoReplies";

    /// <summary>
    /// The redesigned guest portal: the overview carries the photos of the house, the check-in and services sections with their badges and the next step that asks the guest
    /// to pay an approved extra or to check in. Off: the overview is exactly the one before. The frontend reads the key <c>guestPortalRedesign</c>.
    /// </summary>
    public const string GuestPortalRedesign = "GuestPortalRedesign";

    /// <summary>
    /// A host extra that needs approval is requested without touching the guest's card: the host approves, the guest is e-mailed and pays from the portal before a deadline,
    /// with reminders, and the extra is confirmed only once paid; an unpaid one lapses at the deadline. Off: the guest authorizes a hold on the card when asking, as before.
    /// Orders already approved keep their deadline and their reminders whatever the flag.
    /// </summary>
    public const string GuestExtrasPayAfterApproval = "GuestExtrasPayAfterApproval";

    /// <summary>
    /// The requests of extras from the guest portal reach the host: the page «Richieste ospiti» of the Cruscotto lists them across bookings, a new one rings the bell, pops up,
    /// pushes and e-mails the people who manage the bookings of the house, one still undecided after 12 hours is reminded, and one never decided closes at the time of the
    /// service at no cost for the guest. The host declines with a reason and a message for the guest and may withdraw an approval not paid yet. Off: the requests are only in
    /// the guest portal panel of each booking, as before, and nobody is told.
    /// </summary>
    public const string GuestExtraRequestInbox = "GuestExtraRequestInbox";

    /// <summary>
    /// The guest portal collects the house extras ready to pay in a cart and charges them together, with one Stripe payment on the host's account: an instant extra is
    /// added to the cart instead of being paid at once, an approved one joins it, and the quantity can change until payment. Supplier services stay out: they are charged
    /// on the supplier's account with a hold. Off: each extra is paid on its own, as before.
    /// </summary>
    public const string GuestExtrasCart = "GuestExtrasCart";

    /// <summary>
    /// A supplier's work zone can also be whole regions (every comune of Toscana) or a radius from a comune ("entro 20 km da Milano"),
    /// besides the comuni it picks one by one. Off: the profile does not take them (422 <c>coverage_areas_disabled</c>), the matching of
    /// every flow ignores the ones already stored and works by comune as before, so turning it off gives back exactly the old answers.
    /// </summary>
    public const string SupplierCoverageAreas = "SupplierCoverageAreas";

    /// <summary>
    /// Ask CasaZen prepares what it explains, off by default: <c>POST api/ask/guide-drafts</c> writes a draft of one section of the guest house guide of a
    /// property (arrival, house, departure, parking, local tips) that the host reads and approves before it is saved with the guide editor's own endpoint.
    /// Off, the endpoint answers 404 before authentication and Ask only explains where to do it and links the page. It also needs <see cref="GuestPortal"/>.
    /// It needs no variable to start; without an AI provider the draft is composed from the property's data. The frontend reads the key <c>askActions</c>.
    /// </summary>
    public const string AskActions = "AskActions";

    /// <summary>
    /// The scenarios that stand for what happens on Octorate's side (a reservation from a portal, its change and cancellation, a price, a minimum stay or a
    /// closed night set there, a description edited there) so the two-way sync can be proven on the test environment without a portal. Off by default, and
    /// never acting outside Octorate's test environment even when on: <c>OctorateTestScenarioJob</c> is only started by hand. It also needs
    /// <see cref="OctorateConnector"/>.
    /// </summary>
    public const string OctorateTestScenarios = "OctorateTestScenarios";

    /// <summary>
    /// The daily check that the webhook subscriptions of the Octorate application point at this environment (<c>OctorateWebhookSubscriptionJob</c>): it adds the
    /// missing ones and never removes one. Off by default, because the subscriptions hold for the whole application and the test and production environments may
    /// share it. It also needs <see cref="OctorateConnector"/>, an https <c>App:ApiBaseUrl</c> and <c>Octorate:WebhookSecret</c>.
    /// </summary>
    public const string OctorateWebhookSubscriptions = "OctorateWebhookSubscriptions";

    /// <summary>
    /// The refusal of an Octorate webhook call whose <c>hmac</c> does not match <c>Octorate:WebhookHmacKey</c>: on, a notification that would be recorded and is
    /// unsigned or wrongly signed is answered 401 (<c>invalid_webhook_signature</c>), and a missing key is a configuration error (500). Off by default: the
    /// signature is then checked and logged only, until real deliveries have shown it matches. It also needs <see cref="OctorateConnector"/>.
    /// </summary>
    public const string OctorateWebhookHmac = "OctorateWebhookHmac";

    /// <summary>
    /// The monthly token credit of the AI add-on (DEC-GEN-90), <b>off by default</b>: on, the calls of the agents and of the message assistant of an org that signed up through the
    /// commercial offer use its credit of the month (<c>Billing:AiCredit:MonthlyTokens</c>, 2,000,000 by default, not carried over) and the top-ups it bought, and stop when it is
    /// used up (<c>ai_credit_exhausted</c>); a top-up is a one-off Stripe payment of <c>Billing:AiCredit:TopUpPriceId</c> that adds <c>Billing:AiCredit:TopUpTokens</c>. Off, the
    /// usage is not counted and only the platform budget applies. The frontend reads the key <c>aiTokenCredit</c>.
    /// </summary>
    public const string Base31Checkout = "Base31Checkout";
    public const string AiTokenCredit = "AiTokenCredit";

    // With AiTokenCredit, workspaces of the add-on offers (catalogs 2 and 3) that pay for the AI module get the monthly credit and buy top-ups at the listino price.
    public const string PreviousOfferAiCredit = "PreviousOfferAiCredit";

    // Moves every host and agency workspace to the current price list (catalog 4) and stops selling the earlier offers.
    // Paid subscriptions change prices on Stripe without proration, so the new amounts start at the next renewal.
    public const string CurrentOfferOnly = "CurrentOfferOnly";

    // Shared monthly allowance per VAT number. Receipts and provider notifications remain open at zero.
    public const string SdiSendMetering = "SdiSendMetering";

    public const string SdiQuota31 = "SdiQuota31";

    /// <summary>
    /// The page of a house on the booking site shows the pin of the house on a street map, before any booking: the detail of a public property
    /// (<c>api/public/orgs/{slug}/properties/{property}</c> and <c>api/properties/{id}/public</c>) also gives <c>exactPosition</c>, the latitude and
    /// longitude the host entered, as they are stored. <b>Off by default</b>: it makes the place of the house public, so the product owner turns it on
    /// once the privacy notice of the sites says so. Off, <c>exactPosition</c> is always <c>null</c> and every public position stays rounded to about
    /// a kilometre. Lists, searches and the crawler pages (JSON-LD) stay rounded whatever the flag says. It needs no variable to start.
    /// </summary>
    public const string PublicExactPosition = "PublicExactPosition";

    /// <summary>
    /// The supplements of the children and of the pets (product owner, 2026-12-08), <b>off by default</b>: on, the age bands of the children
    /// (<c>childRateBands</c> of a property: up to three, each with an amount per night per child or free) and the pet supplement
    /// (<c>petFee</c>, per stay or per night) are added to the price of a stay on every path that prices one: the quote and the checkout of
    /// the booking site, the host's quote, a manual booking and the change of a booking. Off, the host can still set them, and no price
    /// changes: the children and the pets pay only the tourist tax, as before. The frontend reads the key <c>staySupplements</c>.
    /// </summary>
    public const string StaySupplements = "StaySupplements";

    /// <summary>
    /// The deposit at the checkout of the booking site, <b>off by default</b>: on, a stay whose charge day is still ahead can be paid
    /// <c>DirectBooking:DepositPercent</c> (30) now and the rest on that day, on the saved card. Off, no new booking can choose it; the balance
    /// of the bookings already made is still charged.
    /// </summary>
    public const string DirectBookingDeposit = nameof(DirectBookingDeposit);

    /// <summary>
    /// The settlement of the owners as an agency set it in its previous PMS, <b>off by default</b>: the rows of each property («Percentuale Property Manager», «Ricavi
    /// per prenotazione», «Addebiti mensili automatici in percentuale», the portal commission of the property), the further companies of the organization, the
    /// numbered payment slip («Distinta di pagamento») and the boxed layout of the owner invoice. Off, the routes of
    /// <c>api/owner-accounting</c> for the settlement, the companies and the slip answer 404 and the posting of the owner ledger ignores the rows. The frontend reads the key <c>ownerSettlementRules</c>.
    /// </summary>
    public const string OwnerSettlementRules = "OwnerSettlementRules";

    public const string OwnerMandateRepresentation = "OwnerMandateRepresentation";

    /// <summary>
    /// The soft opt-in at the check-in and the reachability of the guests who stayed (product owner, 2026-12-09), <b>off by default</b>. On: the
    /// check-in shows the guest who booked a purchase the soft opt-in notice (<c>Gdpr:SoftOptInNoticeVersion</c>) with an unticked box to object, and
    /// an e-mail address given while buying or staying (checkout, check-in, guest page, booking engine) receives the promotions on its recorded basis
    /// with no confirmation e-mail; only an address from an anonymous source (an imported list, the welcome page) or a consent with no recorded
    /// source needs the double opt-in. Off: every address needs the double opt-in, the check-in gives no soft opt-in, and the checkout, the check-in
    /// and the guest page send the confirmation e-mail as before. The only reader is <see cref="Casazen.Core.Services.CrmReachability.For(IFeatureFlags?)"/>.
    /// The check-in page follows the context the backend gives (<c>softOptInNoticeVersion</c>); the frontend reads the key <c>checkInSoftOptIn</c>
    /// for the texts of the CRM.
    /// </summary>
    public const string CheckInSoftOptIn = "CheckInSoftOptIn";

    /// <summary>
    /// The operator's identity workbench, <b>off by default</b>. On: the person who reviews a verification sees the whole document (front and back) and the selfie the guest
    /// sent, kept encrypted until the decision (or until the day after the check-out when nobody decides), adds the pictures received outside CasaZen (WhatsApp, e-mail, in
    /// person), keeps working on a verification while a new photo is awaited, approves by hand with the method, the document data and a note, sends or shows the access code,
    /// and every step goes to the append-only register of the verifications (a hash chain per organization). Off, the queue and the evidence behave as before. The frontend
    /// reads the key <c>identityOperatorWorkbench</c>.
    /// </summary>
    public const string IdentityOperatorWorkbench = nameof(IdentityOperatorWorkbench);

    public const string PaymentRecovery = "PaymentRecovery";
    public const string StaffConsole = nameof(StaffConsole);

    /// <summary>
    /// The proof of a supplier's work, <b>off by default</b>. On, a request taken or started from then on gets the to-do list of its category
    /// (<c>ServiceRequest.ChecklistJson</c>); to be completed it needs every item ticked or the reason of the open ones in the report and, for work
    /// with a visible result, two photos of the end state taken after the start. Before photos are optional. A request keeps the list it got:
    /// turning the flag off does not relax the jobs already under way. The frontend reads the key <c>serviceWorkProof</c>.
    /// </summary>
    public const string ServiceWorkProof = nameof(ServiceWorkProof);

    /// <summary>
    /// The photos of a request, <b>off by default</b>. On, the host may add up to five photos of what has to be done and the supplier up to five
    /// with its quote: both are optional and both sides see them. The frontend reads the key <c>serviceRequestPhotos</c>.
    /// </summary>
    public const string ServiceRequestPhotos = nameof(ServiceRequestPhotos);

    /// <summary>
    /// The evidence of a dispute on a job paid through CasaZen, <b>off by default</b>. On, the payer says what it asks (redo, partial or full
    /// refund) and may add up to three photos, the supplier may answer with one tap ("I come back to fix it today") and add its own photos, and
    /// each side sees the other's answer. Off, the dispute is text only (VT-D12). The frontend reads the key <c>serviceDisputeEvidence</c>.
    /// </summary>
    public const string ServiceDisputeEvidence = nameof(ServiceDisputeEvidence);

    /// <summary>
    /// The AI first pass on disputes, <b>off by default</b>. On, a dispute waiting for a decision is read by the AI (text and facts, never the
    /// photos), which proposes an outcome with a confidence. Above the staff's threshold, within the refund the staff allows and with
    /// "decide automatically" on, the decision applies after <c>DisputeAiReviewHours</c> unless either party asks for a person; otherwise the
    /// staff decides with the proposal in view. The frontend reads the key <c>serviceDisputeAiTriage</c>.
    /// </summary>
    public const string ServiceDisputeAiTriage = nameof(ServiceDisputeAiTriage);

    /// <summary>
    /// A short-rent request to a supplier that names no property, and so no stay (an excursion with a meeting point, a delivery to an address),
    /// <b>off by default</b>. Off, <c>POST api/service-requests</c> and the helpers of its wizard still require a property. On, only a person who
    /// reaches the whole org may create or read such a request; the frontend reads the key <c>serviceRequestWithoutProperty</c>.
    /// </summary>
    public const string ServiceRequestWithoutProperty = nameof(ServiceRequestWithoutProperty);

    // Mockup of 2026-12-18: every flag below starts off and gates only what it names in docs/documentazione-tecnica.md.
    public const string UnifiedNavigation = nameof(UnifiedNavigation);

    public const string PlannerCompact = nameof(PlannerCompact);

    public const string BookingWorkspace = nameof(BookingWorkspace);

    public const string StayJourney = nameof(StayJourney);

    public const string CheckinQueue = nameof(CheckinQueue);

    public const string OwnerBookingNet = nameof(OwnerBookingNet);

    public const string PropertyAccessFields = nameof(PropertyAccessFields);

    // Long-term rentals stay for internal organizations only while the price list still sells them: the server hides the context from the others.
    public const string LongRentInternal = nameof(LongRentInternal);

    // Declared so the client can show the closed sections; no collection flow exists behind them yet.
    public const string BookingDeposits = nameof(BookingDeposits);

    public const string BookingDueDates = nameof(BookingDueDates);

    public const string PlannerDragMove = nameof(PlannerDragMove);

    public const string DashboardQueues = nameof(DashboardQueues);

    public const string InboxTwoColumns = nameof(InboxTwoColumns);

    public const string BookingGuestSlots = nameof(BookingGuestSlots);

    /// <summary>
    /// A host's work (a cleaning, a service request, its backups) may go to a supplier that works in another currency than the property's. The request, its
    /// agreed price and its payment stay in the property's currency; the catalog estimate of the supplier, in its own currency, is not copied. Off: a supplier
    /// serves only the properties in its currency (<c>*_supplier_currency_mismatch</c>). The public showcase of a supplier is not behind it.
    /// </summary>
    public const string CrossCurrencySuppliers = nameof(CrossCurrencySuppliers);

    // Price list 3.8: Host Base and Agency Base without a maximum number of properties. Off, the plan lists keep the names and limits of the earlier catalog.
    public const string PlanCatalogV38 = nameof(PlanCatalogV38);

    // Off, the payment ledger answers without the totals of the period.
    public const string PaymentLedgerTotals = nameof(PaymentLedgerTotals);

    // Off, the overview of the account answers only its counts, without the renewal dates and the properties behind them.
    public const string OrgOverviewDetails = nameof(OrgOverviewDetails);

    // Off, nobody's access is recorded and the team list carries no last access.
    public const string MemberLastAccess = nameof(MemberLastAccess);

    // Off, the owner portal serves no summary, no read state of the shared documents and no own stays in the list of the bookings.
    public const string OwnerPortalLayout = nameof(OwnerPortalLayout);

    // Off, the global search of a supplier finds only its requests, and its settings carry no last change.
    public const string SupplierPortalLayout = nameof(SupplierPortalLayout);

    // Only the web app reads it: the payment detail and «Registra incasso» open as side panels over Incassi. The API is the same either way.
    public const string PaymentDetailPanels = nameof(PaymentDetailPanels);

    // Off, the guest list answers as before: only the text search, no status pills, filters, sort or counts, and no stays, spend, language or consent per guest.
    // On, a caller with booking.read but without guest.read also reaches the list, without e-mail, phone and consent.
    public const string GuestListInsights = nameof(GuestListInsights);

    // Only the web app reads it: the public booking site, checkout, widget and supplier showcase use the CasaZen tokens. The API is the same either way.
    public const string PublicSiteTokens = nameof(PublicSiteTokens);

    // Only the mobile app reads it: the conversation of a booking, the portal and the inbox in the app. The API is the same either way.
    public const string MobileGuestMessages = nameof(MobileGuestMessages);

    // Off, the bell list answers as before. On, it takes the «Da fare» filter and a window of days, and every row says whether it asks for an action.
    public const string MobileNotificationCenter = nameof(MobileNotificationCenter);

    // Off, the property record has no regional code, standard and minimum occupancy, late arrival time or late arrival supplement,
    // and duplicate, archive, unarchive and export of a property answer 404.
    public const string PropertyGeneralDetails = nameof(PropertyGeneralDetails);

    // Off, a host cannot send a supplier a quote request without a chosen service.
    public const string MarketplaceQuoteRequest = nameof(MarketplaceQuoteRequest);

    // Off, a host cannot rate the supplier of a job that was done, and no supplier shows an average.
    public const string SupplierRatings = nameof(SupplierRatings);

    // Off, a service request has no payer to choose (the agency pays, as before) and cannot be moved to another supplier once sent.
    public const string InterventionPayer = nameof(InterventionPayer);

    // Off, the list of what the guests and the channels still owe answers 404.
    public const string PaymentReceivables = nameof(PaymentReceivables);

    // Off, the host assigns the cleaning of a departure only from the interventions page, and the dashboard cleaning endpoints answer 404.
    public const string DashboardCleaningAssign = nameof(DashboardCleaningAssign);
    // Off, the monthly statement of an owner across its properties, the schedule of the transfers and the balance per property answer 404.
    public const string OwnerMonthlyStatement = nameof(OwnerMonthlyStatement);

    // Client only, no endpoint: on, the web dashboard shows the week of the planner with each task on its booking.
    public const string DashboardPlanner = nameof(DashboardPlanner);

    // The user decided on 2026-12-21 that Agency Base includes the CRM with the e-mail and WhatsApp campaigns. On, an Agency workspace on the
    // Base 3.1 catalog gets the `crm` module without buying it (it still needs CrmMarketing). Off, the CRM stays a module to buy as before.
    public const string AgencyBaseCrm = nameof(AgencyBaseCrm);

    /// <summary>
    /// The host is asked only for what needs them. On: no receipt or ISTAT proof is asked while an automatic sender is on it, the Alloggiati receipts are downloaded every day
    /// (production only) with the credentials kept in CasaZen whoever sent, the cleaning of a stay goes to the usual cleaner of the property without a routine, and a calendar that
    /// failed to sync is told only when it keeps failing. Off, everything is asked as before. The frontend reads the key <c>hostTaskAutomation</c>.
    /// </summary>
    public const string HostTaskAutomation = nameof(HostTaskAutomation);

    public const string PropertyStartingValues = nameof(PropertyStartingValues);

    public const string BookingLabels = nameof(BookingLabels);

    public const string OwnerPortalVisibility = nameof(OwnerPortalVisibility);

    // On, the web dashboard is one page of cards with the work of today and «Automatizza», and `POST api/routines/draft` turns the host's words into
    // the steps of a routine. It needs DashboardPlanner. Off, the dashboard stays the list of before and the endpoint answers 404.
    public const string DashboardTodayCards = nameof(DashboardTodayCards);

    // On, `POST api/routines/proposals` turns a conversation into a whole routine, asks what is missing, says what CasaZen cannot do and lists the work that
    // keeps coming back. It needs DashboardTodayCards, whose panels show it. Off, the wizard reads one sentence into the steps of the lists as before.
    public const string RoutineProposals = nameof(RoutineProposals);

    // On, a routine can apply by itself the change of a stay the guest asked for and accepted in the guest portal, within the limits of the host. It needs
    // GuestPortal and Routines. Off, every request waits for the host.
    public const string RoutineStayChanges = nameof(RoutineStayChanges);

    // On, a routine can start from what suppliers and guests do around a stay: a job agreed or declined, a quote, a late cleaning, an extra asked for, a late
    // check-out. It needs Routines. Off, those starts are neither proposed nor saved.
    public const string RoutineCases = nameof(RoutineCases);

    // On, Report is one place with ten views under the same filters, and `GET api/reports/suite/*` answers. Off, the reports of before stay as they are.
    public const string ReportsSuite = nameof(ReportsSuite);

    // On, Adempimenti has the status per property, the register to download and the ROSS1000 month day by day. Off, those endpoints answer 404.
    // It opens no way to an authority: the sends keep their own gates (production, credentials, delegation, `Ross1000:Enabled`).
    public const string ComplianceWorkbench = nameof(ComplianceWorkbench);

    // On, the check-out is one page with three questions and proposes the usual cleaner of the property with its time and price, which the request then keeps.
    // Off, the check-out stays the wizard of five steps and the request to the cleaner carries no agreed price.
    public const string CheckoutOnePage = nameof(CheckoutOnePage);

    public const string AgentEngine = nameof(AgentEngine);

    public const string AgentBuilder = nameof(AgentBuilder);

    public const string AgentScripts = nameof(AgentScripts);

    public const string AgentWebhooks = nameof(AgentWebhooks);

    public const string AgentFlowUpdates = nameof(AgentFlowUpdates);

    public const string AgentMemory = nameof(AgentMemory);

    public const string AgentImprovement = nameof(AgentImprovement);

    public const string AgentBuilderSkill = nameof(AgentBuilderSkill);

    public const string AgentDistillation = nameof(AgentDistillation);

    public const string AutomationSuggestions = nameof(AutomationSuggestions);

    public const string AgentMcp = nameof(AgentMcp);

    public const string AgentBrowser = nameof(AgentBrowser);

    public const string AgentSpidAccess = nameof(AgentSpidAccess);

    // The staff page on how the agents are doing, its alerts and the trials with a real AI. It does not follow AgentEngine: what went wrong has to stay readable after the
    // engine is switched off.
    public const string AgentObservability = nameof(AgentObservability);

    // On, an organization writes the limits its agents keep when they change prices and minimum stays (`api/orgs/me/revenue-strategy`). Off, the endpoints answer
    // 404 and nothing limits the agents: a change made by hand is never limited either way.
    public const string RevenueStrategy = nameof(RevenueStrategy);

    public static IReadOnlyList<string> All { get; } =
    [
        OtaPartnerApi,
        DemoWorkspaces,
        DemoBookingSite,
        AiSupplierDiscovery,
        RliProvider,
        ESignProvider,
        SupplierShowcaseBooking,
        SupplierOnlinePayments,
        SupplierRequestAutoCancel,
        SeoSignupCta,
        AgencyTier,
        ConcordatoFacile,
        SupplierRequestBackups,
        CheckInIdentityVerification,
        CheckInFollowUp,
        ScheduledArrivalAccess,
        OctorateConnector,
        InstitutionalSenderSettings,
        CrmMarketing,
        OctorateOnboarding,
        FiscalDocumentIssuance,
        OctorateBillingSync,
        ComplianceTrafficLight,
        MessageTranslationAi,
        OctorateDocumentImport,
        MessageAssistant,
        AssistantAutoSend,
        AssistantHouseGuideKnowledge,
        WhatsAppHub,
        OwnerInvoicing,
        AccountantPackage,
        TouristTaxOnlinePayment,
        Routines,
        PortalChatCheckInLink,
        GuestContactInfo,
        SdiSubmission,
        PlatformFiscalAutomation,
        PlatformChargeInvoices,
        SubscriptionInAppPayments,
        DesignPartnerProgram,
        SdiChannelChoice,
        TaxReportingExports,
        PurgeDocumentsAfterReceipt,
        ScheduledMessages,
        WhiteLabelHost,
        Auth0HostSync,
        SiteEmbed,
        TicinoNotificationAlerts,
        OwnerCloseDeadlineAlerts,
        GuestRegistrationRegimes,
        GuestPortal,
        GuestPortalSupplierServices,
        GuestGuideMedia,
        GuestPortalAutoReplies,
        SupplierCoverageAreas,
        MarketingGuestInterestAi,
        MarketingContentStudio,
        MarketingSocialPublishing,
        MarketingImportConfirmation,
        MarketingCampaignViewer,
        MarketingAudienceInsights,
        MarketingAllHomes,
        MarketingMediaLibrary,
        MarketingEmailTemplates,
        MarketingSocialHub,
        CheckInIdentitySelfHosted,
        CheckInIdentityAutoApproval,
        CheckInIdentityReviewEvidence,
        CheckInAiDocumentReview,
        AskActions,
        OctorateTestScenarios,
        OctorateWebhookSubscriptions,
        OctorateWebhookHmac,
        Base31Checkout,
        AiTokenCredit,
        SdiSendMetering,
        SdiQuota31,
        PublicExactPosition,
        StaySupplements,
        DirectBookingDeposit,
        OwnerSettlementRules,
        OwnerMandateRepresentation,
        CheckInSoftOptIn,
        PaymentRecovery,
        StaffConsole,
        ServiceWorkProof,
        ServiceRequestPhotos,
        ServiceDisputeEvidence,
        ServiceDisputeAiTriage,
        ServiceRequestWithoutProperty,
        BookingTimelineOperations,
        BookingFlowAgreedTimes,
        OnSiteRequestInlineLookup,
        SupplierDelegatedAccess,
        IdentityOperatorWorkbench,
        GuestPortalRedesign,
        GuestExtrasPayAfterApproval,
        GuestExtraRequestInbox,
        UnifiedNavigation,
        PlannerCompact,
        BookingWorkspace,
        StayJourney,
        CheckinQueue,
        OwnerBookingNet,
        PropertyAccessFields,
        LongRentInternal,
        BookingDeposits,
        BookingDueDates,
        PlannerDragMove,
        DashboardQueues,
        InboxTwoColumns,
        BookingGuestSlots,
        GuestExtrasCart,
        CrossCurrencySuppliers,
        PlanCatalogV38,
        PaymentLedgerTotals,
        OrgOverviewDetails,
        MemberLastAccess,
        OwnerPortalLayout,
        SupplierPortalLayout,
        PreviousOfferAiCredit,
        CurrentOfferOnly,
        PaymentDetailPanels,
        GuestListInsights,
        PublicSiteTokens,
        MobileGuestMessages,
        MobileNotificationCenter,
        PropertyGeneralDetails,
        MarketplaceQuoteRequest,
        SupplierRatings,
        InterventionPayer,
        PaymentReceivables,
        DashboardCleaningAssign,
        OwnerMonthlyStatement,
        DashboardPlanner,
        AgencyBaseCrm,
        HostTaskAutomation,
        PropertyStartingValues,
        BookingLabels,
        OwnerPortalVisibility,
        DashboardTodayCards,
        RoutineProposals,
        RoutineStayChanges,
        RoutineCases,
        ReportsSuite,
        ComplianceWorkbench,
        CheckoutOnePage,
        AgentEngine,
        AgentBuilder,
        AgentScripts,
        AgentWebhooks,
        AgentFlowUpdates,
        AgentMemory,
        AgentImprovement,
        AgentBuilderSkill,
        AgentDistillation,
        AutomationSuggestions,
        AgentMcp,
        AgentBrowser,
        AgentSpidAccess,
        AgentObservability,
        RevenueStrategy,
    ];
}
