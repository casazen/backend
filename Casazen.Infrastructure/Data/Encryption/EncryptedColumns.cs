using System.Linq.Expressions;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Entities;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Data.Encryption;

/// <summary>
/// The list of the columns encrypted at rest (CO-14, A5-30), on the one mechanism introduced by FD-07 and PC-11: the
/// Data Protection value converter <see cref="EncryptedStringConverter"/> (one purpose per column family, values stored
/// in clear before the encryption still readable) and the EF model cached per provider
/// (<see cref="DataProtectionModelCacheKeyFactory"/>). Every encrypted column is declared here and nowhere else:
/// <see cref="AppDbContext"/> gives each one its converter, <see cref="EncryptLegacyPlaintextAsync"/> rewrites the values
/// still in clear at startup. Code reads and writes the clear value through EF; the database only holds the payload.
/// Context: <c>docs/documentazione-tecnica.md#17-dati-sicurezza-e-infrastruttura</c>.
/// </summary>
/// <remarks>
/// A Data Protection payload carries the id of the key that produced it: after a key rotation (automatic every 90 days,
/// or forced) old values stay readable with their key and new writes use the new default key. The key ring lives in
/// the <c>DataProtectionKeys</c> table, encrypted with the certificate of the environment (FD-07, CO-14).
/// </remarks>
public static class EncryptedColumns
{
    /// <summary>Purpose of the OTA partner credentials (FD-07). Never change a purpose: stored values would become unreadable.</summary>
    public const string OtaSecretsPurpose = "Casazen.OtaIntegration.Secrets";

    /// <summary>
    /// Purpose of the identity document fields of the guests, shared by <see cref="Guest"/> and <see cref="StayGuest"/>
    /// so that a payload copied from one table to the other (e.g. by a SQL backfill) stays readable.
    /// </summary>
    public const string GuestDocumentPurpose = "Casazen.Guest.Document";

    public const string QuesturaCredentialsPurpose = "Casazen.PropertyQuesturaCredentials";

    /// <summary>
    /// Purpose of the personal data of the private customers of the suppliers (SP-10): name, e-mail and phone of
    /// <see cref="ServiceCustomer"/>, and the payload of the booking that waits for the e-mail check
    /// (<see cref="ShowcaseBookingHold"/>), which is the same data before it is a customer. Unlike the guests of the hosts, nothing
    /// here is searched in clear: the address is found by its HMAC (<see cref="ServiceCustomer.EmailHash"/>).
    /// </summary>
    public const string ServiceCustomerPurpose = "Casazen.ServiceCustomer";

    /// <summary>
    /// Purpose of the words of the thread of a request on measure (SP-10b): <see cref="ServiceRequestMessage.Body"/>, free text a person
    /// wrote for the other party. Its own purpose, because it is read by the two parties of the request and by nobody else. Never change it.
    /// </summary>
    public const string ServiceRequestMessagePurpose = "Casazen.ServiceRequestMessage";

    public const string ServiceRequestLocationPurpose = "Casazen.ServiceRequest.Location";

    /// <summary>
    /// Purpose of the words of a complaint about a job paid through CasaZen (SP-15c-c): what the payer wrote, what the supplier answered and the
    /// note of the admin who decided (<see cref="ServicePaymentDispute"/>). Free text about a person's home and a job done in it; read by the people
    /// it concerns and by the admins, never searched. Never change it.
    /// </summary>
    public const string ServicePaymentDisputePurpose = "Casazen.ServicePaymentDispute";

    public const string PlatformAiSettingsPurpose = "Casazen.PlatformAiSettings";

    /// <summary>Purpose of the personal data and bank details collected for a provider registration. Never change it.</summary>
    public const string OpenapiRegistrationPurpose = "Casazen.LeaseContract.OpenapiRegistration";

    public const string LeaseDraftPurpose = "Casazen.LeaseContract.Draft";

    /// <summary>
    /// Purpose of the personal data of a party of a lease that is not already masked and hashed elsewhere (LR-12): the residence of
    /// <see cref="Party"/>. The name, the fiscal code and the e-mail of a party stay as they have always been (clear in the table, masked in every
    /// DTO); the residence is new, and is never returned. Never change it.
    /// </summary>
    public const string LeasePartyPurpose = "Casazen.LeaseParty";

    /// <summary>
    /// Purpose of the need of a transitory lease (TR): <see cref="LeaseContract.TransitoryNeed"/> and <see cref="LeaseContract.TransitoryDocumentation"/>,
    /// the reason the landlord or the tenant gives for the short term and the papers that prove it. Free text that can say why a person moves
    /// house; printed in the contract, never searched. Never change it.
    /// </summary>
    public const string LeaseTransitoryNeedPurpose = "Casazen.LeaseContract.TransitoryNeed";

    public const string DocumentImagePurpose = "Casazen.DocumentImage";

    /// <summary>
    /// Purpose of the personal half of a wizard draft (ADR-024-R2): <see cref="WizardDraft.EncryptedFieldsJson"/>, the JSON with the fields that
    /// name a person (guest name, e-mail, phone, fiscal code, document, birth, address...) split off the data the person typed. Nothing is
    /// searched in it. Never change it: stored drafts would become unreadable.
    /// </summary>
    public const string WizardDraftPiiPurpose = "Casazen.WizardDraft.PII";

    /// <summary>
    /// Purpose of the OAuth tokens of the connection of an organization to Octorate (ADR-023-R1): the access and the refresh token of
    /// <see cref="OctorateConnection"/>. Their own purpose: a payload of another column never reads as a token. Never change it: the
    /// stored refresh tokens, which Octorate gives once, would become unreadable and every host would have to connect again.
    /// </summary>
    public const string OctorateOAuthPurpose = "Casazen.Octorate.OAuth";

    /// <summary>
    /// Purpose of the CRM contacts (NF-89, E07/F01/US01/T01): <see cref="GuestContact.Value"/>, the e-mail address or the phone number of a
    /// guest or of a lead, and <see cref="GuestContact.DisplayName"/>. Nothing is searched in them: a contact is found by its keyed hash
    /// (<see cref="GuestContact.ValueHash"/>, HMAC-SHA256 keyed by <c>Crm:ContactIndexKey</c>). Never change it: stored values would become unreadable.
    /// </summary>
    public const string GuestContactPurpose = "Casazen.GuestContact";

    /// <summary>
    /// Purpose of the invoice data of a booking (FIS-01, NF-81, E06/F02/US01/T01): the name, the fiscal code, the VAT number, the address and the PEC
    /// of <see cref="BookingInvoiceData"/>, who an invoice is made out to. Personal data of a guest or of a company's contact; nothing is searched in
    /// it. Never change it: stored values would become unreadable.
    /// </summary>
    public const string BookingInvoiceDataPurpose = "Casazen.BookingInvoiceData";

    /// <summary>
    /// Purpose of the words of the OTA conversations (ADR-032-R3, E05/F01/US01/T01): <see cref="OtaMessage.Text"/>, free text a guest or a
    /// host wrote on a channel, copied from the channel manager. Read by the hosts who reach the property of the thread and by nobody else,
    /// never searched, never logged. Never change it: stored values would become unreadable.
    /// </summary>
    public const string OtaMessageTextPurpose = "Casazen.Message.Content";

    /// <summary>
    /// Purpose of the words of the reviews of the channels (NF-69, E05/F06/US01/T01): <see cref="OtaReview.GuestReviewText"/>, what a guest wrote about the stay,
    /// <see cref="OtaReview.HostReplyText"/>, the reply of the host, and <see cref="OtaReview.HostReviewJson"/>, the host's own review of the guest (the ratings, the public
    /// text and the private text). Free text that can name a person or say anything; read by the hosts who reach the property of the booking, never searched and never
    /// logged. Its own purpose, apart from the words of the conversations. Never change it: stored values would become unreadable.
    /// </summary>
    public const string ReviewContentPurpose = "Casazen.Review.Content";

    /// <summary>
    /// Purpose of the fiscal documents (NF-83, E06/F01/US02/T01, E11/F01/US01/T01): the recipient snapshot of <see cref="FiscalDocument"/> (name, fiscal
    /// code, VAT number, address, recipient code, PEC), the snapshot of its issuer, its FatturaPA XML, which repeats them, and the note of the closing of a replacement
    /// draft as «non più dovuta» (FIX/BE-TD17-JOB-EXIT). Kept ten years for the legal retention; nothing is searched in them. Never change it: stored values would become unreadable.
    /// </summary>
    public const string FiscalDocumentPurpose = "Casazen.FiscalDocument";

    /// <summary>
    /// Purpose of the profiles of the issuers (E11/F01/US01/T01, E17/F01/US01/T01): the bank accounts (IBAN, QR-IBAN) and the personal data of
    /// <see cref="OrgFiscalIssuerProfile"/> (the legal name, the fiscal code, the VAT number, the street, the house number, the postal code, the city and the
    /// PEC), since an owner who issues is often a private person; the profile of an organization gets the same treatment. Read by the settings and by the
    /// documents that print them; never searched or logged. Never change it: stored values would become unreadable.
    /// </summary>
    public const string OrgFiscalIssuerPurpose = "Casazen.OrgFiscalIssuerProfile";

    /// <summary>
    /// Purpose of the fiscal profiles of the owners (ADR-012, NF-109, E06/F05/US02/T01): the legal name, the legal address, the fiscal code, the VAT number,
    /// the foreign tax id and the bank account of <see cref="OwnerFiscalProfile"/>. Read in full only with <c>agency.owner.financial.manage</c>; never
    /// searched. Never change it: stored values would become unreadable.
    /// </summary>
    public const string OwnerFiscalProfilePurpose = "Casazen.OwnerFiscalProfile";

    /// <summary>
    /// Purpose of the free text a host writes for the assistant (NF-66, PO-09, E05/F05/US01/T01): <see cref="PropertyKnowledgeEntry.Text"/> (a fact, a rule or the answer
    /// of a FAQ), <see cref="AssistantLesson.ProposedText"/> (what the assistant proposes to learn from a correction) and
    /// <see cref="AssistantSituationSetting.ResponseTemplate"/> (the text of an answer with its variables). Any of them can hold a Wi-Fi password, a code or a note
    /// about a person. Its own purpose, apart from the words of the conversations: it is read by the hosts who reach the property it is about, and by the draft
    /// pipeline, and never searched or logged. Never change it: stored values would become unreadable.
    /// </summary>
    public const string AssistantContentPurpose = "Casazen.Assistant.Content";

    /// <summary>
    /// Purpose of the words of the owner inbox (E07/F07/US01/T02, NF-111): <see cref="OwnerMessage.Body"/> and <see cref="OwnerMessage.AttachmentFileName"/>, and the
    /// subject of the conversation (<see cref="OwnerConversation.Subject"/>). Free text an owner or the agency wrote, read by the two parties of the conversation
    /// and by nobody else, never searched, never put in an e-mail or a log. Its own purpose, apart from the words of the channels. Never change it.
    /// </summary>
    public const string OwnerPortalMessagePurpose = "Casazen.OwnerPortal.Message";

    /// <summary>
    /// Purpose of the delegated contacts of an owner (E07/F07/US01/T02, AC-NF111-4): the address and the name of <see cref="OwnerPortalContact"/>, a person the owner
    /// lets into the portal. Nothing is searched in them: an address is found by its keyed hash (<see cref="OwnerPortalContact.EmailHash"/>, HMAC-SHA256 keyed by
    /// <c>OwnerPortal:ContactIndexKey</c>). Never change it: stored values would become unreadable.
    /// </summary>
    public const string OwnerPortalContactPurpose = "Casazen.OwnerPortal.Contact";

    public const string WireBatchFilePurpose = "Casazen.WireBatch.File";

    /// <summary>
    /// Purpose of the support vault (E20/F03/US01/T01, decision O5, PO-19): the user name, the password and the further code of
    /// <see cref="SupportVaultSecret"/>, the credentials CasaZen support keeps for a host (the user of the panel of a structure CasaZen created, regional
    /// ISTAT credentials). Opened only on an open «Do it for me» request, with a reason and an audit line; never searched, never listed, never logged.
    /// Its own purpose: a payload of another column never reads as a credential of the vault. Never change it: stored values would become unreadable.
    /// </summary>
    public const string SupportVaultPurpose = "Casazen.SupportVault";

    /// <summary>
    /// Purpose of the regional ISTAT credentials of a property (E20/F03/US01/T01): the user name, the password and the code of the structure of
    /// <see cref="PropertyIstatCredentials"/>, write-only like the Alloggiati Web credentials and read only by the controlled opening of the support vault.
    /// Never change it: stored values would become unreadable.
    /// </summary>
    public const string IstatCredentialsPurpose = "Casazen.PropertyIstatCredentials";

    /// <summary>
    /// Purpose of the raw token of a check-in link kept while its delivery waits (E23/F01/US01/T01, NF-122): <see cref="CheckInLinkDelivery.LinkToken"/>, the secret that
    /// opens the guest page of a booking, which the system otherwise stores only as a hash. Kept only while the host may need it to carry the link (the «Copia link» of the
    /// «To do», the retry that sends the same link), cleared when the link is sent or the row ends, never logged and never returned to a caller who cannot copy a link.
    /// Its own purpose: a payload of another column never reads as a token. Never change it: stored values would become unreadable.
    /// </summary>
    public const string CheckInLinkTokenPurpose = "Casazen.CheckInLink.Token";

    /// <summary>
    /// Purpose of the address of the accountant of an organization (NF-101, E15/F01/US02/T01): <see cref="AccountantPackageSettings.AccountantEmail"/>, the address the package is sent to every month. Personal data of a
    /// third party; read by the settings of the organization and by the send, never searched (the job asks only whether there is one) and never logged. Never change it: stored values would become unreadable.
    /// </summary>
    public const string AccountantPackagePurpose = "Casazen.AccountantPackage.Settings";

    // The register of the identity verifications: guest name, document data and the operator's note. Never change it: stored values would become unreadable.
    public const string IdentityRegisterPurpose = "Casazen.IdentityVerificationRegister";

    /// <summary>
    /// Purpose of the annual tax data of the owners (NF-117, E18/F01/US02/T01): <see cref="TaxReportingDataset.PayloadJson"/>, the Certificazione Unica data of a year with the name, the fiscal code
    /// and the address of every recipient and the property and the period of every stay. Read to make the exports for the accountant and the view of the owner (its own record only), never searched
    /// and never logged. Data stored in clear before (the totals of each owner) is read as it is and rewritten at startup. Never change it: stored values would become unreadable.
    /// </summary>
    public const string TaxReportingDatasetPurpose = "Casazen.TaxReportingDataset";

    // The secrets of the typed access fields (door and key-box codes, Wi-Fi passwords): write-only, read only to release them to a verified guest. Never change it.
    public const string PropertyAccessFieldSecretPurpose = "Casazen.PropertyAccessField.Secret";

    /// <summary>What the flows of the agents say and what their jobs read and answer. Never change it: stored values would become unreadable.</summary>
    public const string AgentContentPurpose = "Casazen.Agents.Content";

    public const string AgentSecretPurpose = "Casazen.Agents.Secret";

    /// <summary>
    /// The credentials and the open sessions of the external sites, SPID included: a key of their own, so no other payload of the engine can ever be read as one of them.
    /// Never change it: every customer would have to connect the sites again.
    /// </summary>
    public const string PortalSecretPurpose = "Casazen.Agents.PortalSecret";

    public const string PortalSessionPurpose = "Casazen.Agents.PortalSession";

    public const string ProtectedPayloadPrefix = "CfDJ8";

    private const int BatchSize = 200;

    private static readonly Expression<Func<string, bool>> NotAPayload =
        stored => !stored.StartsWith(ProtectedPayloadPrefix);

    private static readonly IEncryptedEntity[] Entities =
    [
        new EncryptedEntity<OtaIntegration>(
            OtaSecretsPurpose,
            nameof(OtaIntegration.ApiKey),
            nameof(OtaIntegration.ApiSecret)),
        new EncryptedEntity<PropertyICalFeed>(
            PropertyICalFeedUrlEncryption.Purpose,
            PropertyICalFeedUrlEncryption.IsLegacyPlaintext,
            stored => stored.ToLower().StartsWith("https://") || stored.ToLower().StartsWith("http://"),
            nameof(PropertyICalFeed.ImportUrl)),
        new EncryptedEntity<Guest>(
            GuestDocumentPurpose,
            nameof(Guest.DocumentNumber),
            nameof(Guest.DocumentIssuingCountry)),
        // NF-46: the tourist tax exemption the host chose travels with the document, under the same purpose: its reason can reveal a
        // health condition (art. 9 GDPR). NF-132 (casazen/backend#979): the home address of the guest (street, postal code, town), personal data of a
        // person that is never searched, gets the treatment of every address added since E06 (the invoice data, the residence of a lease party).
        new EncryptedEntity<StayGuest>(
            GuestDocumentPurpose,
            nameof(StayGuest.DocumentNumber),
            nameof(StayGuest.DocumentIssuePlaceName),
            nameof(StayGuest.TaxExemptionCode),
            nameof(StayGuest.ResidenceStreet),
            nameof(StayGuest.ResidencePostalCode),
            nameof(StayGuest.ResidenceCityName)),
        new EncryptedEntity<Booking>(
            GuestDocumentPurpose,
            nameof(Booking.VehiclePlate)),
        // NF-46: the same reason on the confirmed tax of the stay, kept 10 years for the comune's checks: encrypted too (art. 9 GDPR), and
        // cleared with the guest's data; only the kind of the exemption and the amount stay for the fiscal retention.
        new EncryptedEntity<StayTouristTaxGuest>(
            GuestDocumentPurpose,
            nameof(StayTouristTaxGuest.ExemptionCode)),
        new EncryptedEntity<PropertyQuesturaCredentials>(
            QuesturaCredentialsPurpose,
            nameof(PropertyQuesturaCredentials.Username),
            nameof(PropertyQuesturaCredentials.Password),
            nameof(PropertyQuesturaCredentials.WsKey)),
        // ADR-012: property owner financial data (IBAN and fiscal code) and, since the owner import (E10/F02/US02/T01), the VAT number and the BIC
        // of the owner profile: the same purpose, never shared with the guests' or the channels'. Since E13/F01/US01/T01 the structured billing address
        // too (personal data of a person, the same treatment for a company): the recipient of the owner invoice, the QR-bill and the pain.001.09 transfer.
        new EncryptedEntity<PropertyOwner>(
            PropertyOwnerEncryptionPurpose.Purpose,
            nameof(PropertyOwner.Iban),
            nameof(PropertyOwner.FiscalCode),
            nameof(PropertyOwner.VatNumber),
            nameof(PropertyOwner.Bic),
            nameof(PropertyOwner.BillingStreet),
            nameof(PropertyOwner.BillingCivic),
            nameof(PropertyOwner.BillingPostalCode),
            nameof(PropertyOwner.BillingCity),
            nameof(PropertyOwner.BillingProvince),
            nameof(PropertyOwner.BillingCountry)),
        new EncryptedEntity<ServiceCustomer>(
            ServiceCustomerPurpose,
            nameof(ServiceCustomer.FullName),
            nameof(ServiceCustomer.Email),
            nameof(ServiceCustomer.Phone)),
        new EncryptedEntity<ShowcaseBookingHold>(
            ServiceCustomerPurpose,
            nameof(ShowcaseBookingHold.Payload)),
        new EncryptedEntity<ShowcaseInquiry>(
            ServiceCustomerPurpose,
            nameof(ShowcaseInquiry.Payload)),
        new EncryptedEntity<ServiceRequestMessage>(
            ServiceRequestMessagePurpose,
            nameof(ServiceRequestMessage.Body)),
        new EncryptedEntity<GuestSupplierOrder>(
            "Casazen.GuestSupplierOrder.Billing",
            nameof(GuestSupplierOrder.CustomerBillingJson)),
        new EncryptedEntity<ServiceRequest>(
            ServiceRequestLocationPurpose,
            nameof(ServiceRequest.CustomerBillingJson),
            nameof(ServiceRequest.LocationAddress),
            nameof(ServiceRequest.LocationFloor),
            nameof(ServiceRequest.LocationAccessNotes),
            nameof(ServiceRequest.Location)),
        new EncryptedEntity<ServicePaymentDispute>(
            ServicePaymentDisputePurpose,
            nameof(ServicePaymentDispute.CustomerText),
            nameof(ServicePaymentDispute.SupplierReply),
            nameof(ServicePaymentDispute.AdminNote),
            nameof(ServicePaymentDispute.AiReasons)),
        new EncryptedEntity<PlatformAiSettings>(
            PlatformAiSettingsPurpose,
            nameof(PlatformAiSettings.ApiKey)),
        new EncryptedEntity<LeaseContract>(
            LeaseDraftPurpose,
            nameof(LeaseContract.DraftData)),
        new EncryptedEntity<LeaseContract>(
            OpenapiRegistrationPurpose,
            nameof(LeaseContract.OpenapiRegistrationData)),
        new EncryptedEntity<Party>(
            LeasePartyPurpose,
            nameof(Party.Residence),
            nameof(Party.ContactPhone)),
        new EncryptedEntity<LeaseContract>(
            LeaseTransitoryNeedPurpose,
            nameof(LeaseContract.TransitoryNeed),
            nameof(LeaseContract.TransitoryDocumentation)),
        new EncryptedEntity<DocumentImage>(
            DocumentImagePurpose,
            nameof(DocumentImage.FrontImageUrl),
            nameof(DocumentImage.BackImageUrl)),
        new EncryptedEntity<PropertyAccessCode>(
            PropertyAccessCodeEncryptionPurpose.Purpose,
            nameof(PropertyAccessCode.EncryptedCode)),
        new EncryptedEntity<Casazen.Core.Properties.Entities.PropertyAccessField>(
            PropertyAccessFieldSecretPurpose,
            nameof(Casazen.Core.Properties.Entities.PropertyAccessField.EncryptedSecret)),
        new EncryptedEntity<WizardDraft>(
            WizardDraftPiiPurpose,
            nameof(WizardDraft.EncryptedFieldsJson)),
        new EncryptedEntity<OctorateConnection>(
            OctorateOAuthPurpose,
            nameof(OctorateConnection.EncryptedAccessToken),
            nameof(OctorateConnection.EncryptedRefreshToken)),
        new EncryptedEntity<OctoratePreparation>(
            "Casazen.Octorate.Preparation",
            nameof(OctoratePreparation.EncryptedAccessToken),
            nameof(OctoratePreparation.EncryptedRefreshToken)),
        new EncryptedEntity<PropertyActivationCredential>(
            "Casazen.PropertyActivation.Credential",
            nameof(PropertyActivationCredential.Username),
            nameof(PropertyActivationCredential.Password),
            nameof(PropertyActivationCredential.WebServiceKey)),
        new EncryptedEntity<PropertyActivationCredentialAssignment>(
            "Casazen.PropertyActivation.Assignment",
            nameof(PropertyActivationCredentialAssignment.UnitCode)),
        new EncryptedEntity<GuestContact>(
            GuestContactPurpose,
            nameof(GuestContact.Value),
            nameof(GuestContact.DisplayName)),
        // NF-81: who an invoice of a booking is made out to (E06/F02/US01/T01); the code of the SDI and the province are not personal data.
        new EncryptedEntity<BookingInvoiceData>(
            BookingInvoiceDataPurpose,
            nameof(BookingInvoiceData.Name),
            nameof(BookingInvoiceData.FiscalCode),
            nameof(BookingInvoiceData.VatNumber),
            nameof(BookingInvoiceData.AddressStreet),
            nameof(BookingInvoiceData.AddressCivic),
            nameof(BookingInvoiceData.PostalCode),
            nameof(BookingInvoiceData.City),
            nameof(BookingInvoiceData.Pec),
            nameof(BookingInvoiceData.OctorateBillingHash)),
        new EncryptedEntity<OtaMessage>(
            OtaMessageTextPurpose,
            nameof(OtaMessage.Text)),
        new EncryptedEntity<OtaReview>(
            ReviewContentPurpose,
            nameof(OtaReview.GuestReviewText),
            nameof(OtaReview.HostReplyText),
            nameof(OtaReview.HostReviewJson)),
        // The key of the organization's profile at the publishing provider (the Ayrshare profile key or the Meta Page token): whoever holds it can post
        // on the host's pages. Never change the purpose.
        new EncryptedEntity<MarketingSocialConnection>("Casazen.Marketing.SocialProfile", nameof(MarketingSocialConnection.ProfileKey)),
        // The long-lived Meta user token of a connection in progress, kept only until the host chooses the Page. Never change the purpose.
        new EncryptedEntity<MarketingSocialLinkSession>("Casazen.Marketing.SocialLinkToken", nameof(MarketingSocialLinkSession.UserToken)),
        new EncryptedEntity<WhatsAppThread>("Casazen.WhatsApp.Contact", nameof(WhatsAppThread.Recipient)),
        new EncryptedEntity<WhatsAppMessage>("Casazen.WhatsApp.Text", nameof(WhatsAppMessage.Text)),
        new EncryptedEntity<StorefrontChatThread>("Casazen.StorefrontChat.Contact", nameof(StorefrontChatThread.VisitorEmail)),
        new EncryptedEntity<StorefrontChatMessage>("Casazen.StorefrontChat.Text", nameof(StorefrontChatMessage.Text)),
        new EncryptedEntity<WorkspaceSdiConfiguration>("Casazen.WorkspaceSdi.Token", nameof(WorkspaceSdiConfiguration.Token)),
        new EncryptedEntity<PlatformBillingConfiguration>("Casazen.PlatformBilling.Issuer", nameof(PlatformBillingConfiguration.Data)),
        new EncryptedEntity<PlatformBillingConfiguration>("Casazen.PlatformBilling.Token", nameof(PlatformBillingConfiguration.OpenapiToken)),
        new EncryptedEntity<PlatformInvoice>("Casazen.PlatformInvoice.Draft", nameof(PlatformInvoice.DraftJson), nameof(PlatformInvoice.EventHistory)),
        new EncryptedEntity<PlatformInvoice>("Casazen.PlatformInvoice.Source", nameof(PlatformInvoice.RecipientSnapshot), nameof(PlatformInvoice.SourceSnapshot)),
        new EncryptedEntity<PlatformInvoiceAttempt>("Casazen.PlatformInvoice.File", nameof(PlatformInvoiceAttempt.InputJson), nameof(PlatformInvoiceAttempt.Xml), nameof(PlatformInvoiceAttempt.TransmittedXml)),
        new EncryptedEntity<FiscalDocument>(
            FiscalDocumentPurpose,
            nameof(FiscalDocument.RecipientName),
            nameof(FiscalDocument.RecipientFiscalCode),
            nameof(FiscalDocument.RecipientVatNumber),
            nameof(FiscalDocument.RecipientAddressStreet),
            nameof(FiscalDocument.RecipientAddressCivic),
            nameof(FiscalDocument.RecipientPostalCode),
            nameof(FiscalDocument.RecipientCity),
            nameof(FiscalDocument.RecipientProvince),
            nameof(FiscalDocument.RecipientCountryCode),
            nameof(FiscalDocument.RecipientSdiCode),
            nameof(FiscalDocument.RecipientPec),
            nameof(FiscalDocument.FatturaPaXml),
            nameof(FiscalDocument.IssuerSnapshot),
            nameof(FiscalDocument.ClosedNotDueNote)),
        // E11/F01/US01/T01: the bank accounts of the issuer of an organization; E17/F01/US01/T01: the personal data of an issuer (an owner who issues is often a
        // private person: the same treatment for every profile). The province, the country and the SDI code are no personal data.
        new EncryptedEntity<OrgFiscalIssuerProfile>(
            OrgFiscalIssuerPurpose,
            nameof(OrgFiscalIssuerProfile.Iban),
            nameof(OrgFiscalIssuerProfile.QrIban),
            nameof(OrgFiscalIssuerProfile.LegalName),
            nameof(OrgFiscalIssuerProfile.FiscalCode),
            nameof(OrgFiscalIssuerProfile.VatNumber),
            nameof(OrgFiscalIssuerProfile.SdiDelegationVatNumber),
            nameof(OrgFiscalIssuerProfile.AddressStreet),
            nameof(OrgFiscalIssuerProfile.AddressCivic),
            nameof(OrgFiscalIssuerProfile.PostalCode),
            nameof(OrgFiscalIssuerProfile.City),
            nameof(OrgFiscalIssuerProfile.IssuerPec)),
        new EncryptedEntity<OwnerFiscalProfile>(
            OwnerFiscalProfilePurpose,
            nameof(OwnerFiscalProfile.LegalName),
            nameof(OwnerFiscalProfile.LegalAddress),
            nameof(OwnerFiscalProfile.FiscalCode),
            nameof(OwnerFiscalProfile.VatNumber),
            nameof(OwnerFiscalProfile.ForeignTaxId),
            nameof(OwnerFiscalProfile.BankAccountReference)),
        // ADR-032-R3: the text of an item of the approval queue is the text of a message to a guest (or of a mailing) before it is sent, and the one the host
        // edited: the same purpose as the words of the conversations, so a draft is never in clear where the message it becomes is not (E05/F04/US01/T01).
        // The reason of a rejection is the host's own note, a column of its own with a length, and stays in clear.
        new EncryptedEntity<ApprovalQueueItem>(
            OtaMessageTextPurpose,
            nameof(ApprovalQueueItem.ContentText),
            nameof(ApprovalQueueItem.EditedContentText)),
        new EncryptedEntity<PropertyKnowledgeEntry>(
            AssistantContentPurpose,
            nameof(PropertyKnowledgeEntry.Text)),
        new EncryptedEntity<AssistantLesson>(
            AssistantContentPurpose,
            nameof(AssistantLesson.ProposedText)),
        new EncryptedEntity<AssistantSituationSetting>(
            AssistantContentPurpose,
            nameof(AssistantSituationSetting.ResponseTemplate)),
        new EncryptedEntity<OwnerMessage>(
            OwnerPortalMessagePurpose,
            nameof(OwnerMessage.Body),
            nameof(OwnerMessage.AttachmentFileName)),
        new EncryptedEntity<OwnerConversation>(
            OwnerPortalMessagePurpose,
            nameof(OwnerConversation.Subject)),
        new EncryptedEntity<OwnerPortalContact>(
            OwnerPortalContactPurpose,
            nameof(OwnerPortalContact.Email),
            nameof(OwnerPortalContact.FirstName),
            nameof(OwnerPortalContact.LastName)),
        new EncryptedEntity<WireBatch>(
            WireBatchFilePurpose,
            nameof(WireBatch.XmlContent),
            nameof(WireBatch.DebitAccount)),
        // E20/F03/US01/T01 (decision O5, PO-19): the credentials of the support vault, and the regional ISTAT credentials the host enters (write-only).
        new EncryptedEntity<SupportVaultSecret>(
            SupportVaultPurpose,
            nameof(SupportVaultSecret.Username),
            nameof(SupportVaultSecret.Password),
            nameof(SupportVaultSecret.ExtraCode)),
        new EncryptedEntity<PropertyIstatCredentials>(
            IstatCredentialsPurpose,
            nameof(PropertyIstatCredentials.Username),
            nameof(PropertyIstatCredentials.Password),
            nameof(PropertyIstatCredentials.StructureCode)),
        // E23/F01/US01/T01 (NF-122): the raw token of a check-in link whose delivery waits, so the host can copy the link and a retry sends the same one.
        new EncryptedEntity<CheckInLinkDelivery>(
            CheckInLinkTokenPurpose,
            nameof(CheckInLinkDelivery.LinkToken)),
        new EncryptedEntity<ScheduledMessage>(
            OtaMessageTextPurpose,
            nameof(ScheduledMessage.TextOverride)),
        new EncryptedEntity<AccountantPackageSettings>(
            AccountantPackagePurpose,
            nameof(AccountantPackageSettings.AccountantEmail)),
        new EncryptedEntity<TaxReportingDataset>(
            TaxReportingDatasetPurpose,
            nameof(TaxReportingDataset.PayloadJson)),
        new EncryptedEntity<Casazen.Core.Identity.Entities.IdentityVerificationRegisterEntry>(
            IdentityRegisterPurpose,
            nameof(Casazen.Core.Identity.Entities.IdentityVerificationRegisterEntry.PayloadJson)),
        new EncryptedEntity<AgentFlowVersion>(
            AgentContentPurpose,
            nameof(AgentFlowVersion.Goal),
            nameof(AgentFlowVersion.DefinitionJson),
            nameof(AgentFlowVersion.Reason)),
        new EncryptedEntity<AgentScript>(
            AgentContentPurpose,
            nameof(AgentScript.Code),
            nameof(AgentScript.Explanation)),
        new EncryptedEntity<AgentFlowNotice>(
            AgentContentPurpose,
            nameof(AgentFlowNotice.ItemsJson)),
        new EncryptedEntity<AgentRequest>(
            AgentContentPurpose,
            nameof(AgentRequest.Text),
            nameof(AgentRequest.StateJson)),
        new EncryptedEntity<AgentRun>(
            AgentContentPurpose,
            nameof(AgentRun.StateJson)),
        new EncryptedEntity<AgentStep>(
            AgentContentPurpose,
            nameof(AgentStep.InputJson),
            nameof(AgentStep.OutputJson),
            nameof(AgentStep.DetailJson),
            nameof(AgentStep.EvidenceJson)),
        new EncryptedEntity<AgentWait>(
            AgentContentPurpose,
            nameof(AgentWait.QuestionJson),
            nameof(AgentWait.ValueJson)),
        new EncryptedEntity<AgentToolExecution>(
            AgentContentPurpose,
            nameof(AgentToolExecution.ResultJson)),
        new EncryptedEntity<AgentMemory>(
            AgentContentPurpose,
            nameof(AgentMemory.Value)),
        new EncryptedEntity<AgentLesson>(
            AgentContentPurpose,
            nameof(AgentLesson.Cause),
            nameof(AgentLesson.Fix)),
        new EncryptedEntity<AgentBuilderExperience>(
            AgentContentPurpose,
            nameof(AgentBuilderExperience.Asked),
            nameof(AgentBuilderExperience.PlanJson)),
        new EncryptedEntity<AgentBuilderSignal>(
            AgentContentPurpose,
            nameof(AgentBuilderSignal.Question),
            nameof(AgentBuilderSignal.Answer)),
        new EncryptedEntity<AgentCandidate>(
            AgentContentPurpose,
            nameof(AgentCandidate.DefinitionJson),
            nameof(AgentCandidate.Summary),
            nameof(AgentCandidate.ResultsJson)),
        new EncryptedEntity<AgentTestCase>(
            AgentContentPurpose,
            nameof(AgentTestCase.FactsJson)),
        new EncryptedEntity<AutomationSuggestion>(
            AgentContentPurpose,
            nameof(AutomationSuggestion.DetailJson)),
        new EncryptedEntity<AgentWebhookTarget>(
            AgentSecretPurpose,
            nameof(AgentWebhookTarget.Url),
            nameof(AgentWebhookTarget.Secret)),
        new EncryptedEntity<AgentTrigger>(
            AgentSecretPurpose,
            nameof(AgentTrigger.Secret)),
        new EncryptedEntity<PortalConnection>(
            PortalSecretPurpose,
            nameof(PortalConnection.SecretCipher)),
        new EncryptedEntity<PortalConnection>(
            PortalSessionPurpose,
            nameof(PortalConnection.SessionCipher)),
    ];

    public static IReadOnlyList<EncryptedColumn> All { get; } =
        Entities.SelectMany(e => e.Properties.Select(p => new EncryptedColumn(e.EntityType, p, e.Purpose))).ToList();

    public static bool IsLegacyPlaintext(string stored) =>
        !stored.StartsWith(ProtectedPayloadPrefix, StringComparison.Ordinal);

    internal static void Configure(ModelBuilder modelBuilder, IDataProtectionProvider provider)
    {
        foreach (var entity in Entities)
            entity.Configure(modelBuilder, provider);
    }

    public static bool IsConfigured(AppDbContext db) =>
        All.All(c => db.Model.FindEntityType(c.EntityType)?.FindProperty(c.Property)?.GetValueConverter()
            is EncryptedStringConverter);

    /// <summary>
    /// Rewrites, encrypted, the values still stored in clear (written before their column was encrypted). Idempotent:
    /// run at every startup after the migrations, a no-op once done; returns the number of rows rewritten. Rows are
    /// found on the stored text (a context without converters) and rewritten through the EF converter of
    /// <paramref name="db"/>, the same one every later read uses; only the encrypted columns are updated.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// <paramref name="db"/> has no Data Protection: the application must not run while it would store these values in clear.
    /// </exception>
    public static async Task<int> EncryptLegacyPlaintextAsync(AppDbContext db, ILogger logger, CancellationToken ct = default)
    {
        if (!IsConfigured(db))
        {
            throw new InvalidOperationException(
                "The encrypted columns are not encrypted: AppDbContext was built without Data Protection " +
                "(docs/documentazione-tecnica.md#17-dati-sicurezza-e-infrastruttura).");
        }

        var options = (DbContextOptions<AppDbContext>)db.GetService<IDbContextOptions>();
        await using var stored = new AppDbContext(options);

        var total = 0;
        foreach (var entity in Entities)
        {
            var rewritten = await entity.EncryptLegacyPlaintextAsync(stored, db, ct);
            if (rewritten > 0)
            {
                logger.LogInformation(
                    "Encrypted {Count} {Entity} rows stored in clear", rewritten, entity.EntityType.Name);
            }

            total += rewritten;
        }

        return total;
    }

    private interface IEncryptedEntity
    {
        Type EntityType { get; }

        string Purpose { get; }

        IReadOnlyList<string> Properties { get; }

        void Configure(ModelBuilder modelBuilder, IDataProtectionProvider provider);

        Task<int> EncryptLegacyPlaintextAsync(AppDbContext stored, AppDbContext db, CancellationToken ct);
    }

    /// <param name="purpose">Data Protection purpose of the columns.</param>
    /// <param name="isLegacyPlaintext">Stored values read back as they are (written in clear before the encryption).</param>
    /// <param name="storedInClear">The same test, translatable to SQL, to find the rows to rewrite.</param>
    /// <param name="properties">Encrypted string properties of the entity.</param>
    private sealed class EncryptedEntity<TEntity>(
        string purpose,
        Func<string, bool> isLegacyPlaintext,
        Expression<Func<string, bool>> storedInClear,
        params string[] properties) : IEncryptedEntity
        where TEntity : class
    {
        public EncryptedEntity(string purpose, params string[] properties)
            : this(purpose, IsLegacyPlaintext, NotAPayload, properties)
        {
        }

        public Type EntityType => typeof(TEntity);

        public string Purpose => purpose;

        public IReadOnlyList<string> Properties => properties;

        public void Configure(ModelBuilder modelBuilder, IDataProtectionProvider provider)
        {
            var converter = new EncryptedStringConverter(provider, purpose, isLegacyPlaintext);
            foreach (var property in properties)
                modelBuilder.Entity<TEntity>().Property<string>(property).HasConversion(converter);
        }

        public async Task<int> EncryptLegacyPlaintextAsync(AppDbContext stored, AppDbContext db, CancellationToken ct)
        {
            var key = GuidKeyOf(stored);
            var ids = await stored.Set<TEntity>()
                .IgnoreQueryFilters()
                .AsNoTracking()
                .Where(StoredInClear())
                .Select(e => EF.Property<Guid>(e, key))
                .ToListAsync(ct);

            foreach (var batch in ids.Chunk(BatchSize))
            {
                var rows = await db.Set<TEntity>()
                    .IgnoreQueryFilters()
                    .Where(e => batch.Contains(EF.Property<Guid>(e, key)))
                    .ToListAsync(ct);

                foreach (var row in rows)
                {
                    foreach (var property in properties)
                        db.Entry(row).Property(property).IsModified = true;
                }

                await db.SaveChangesAsync(ct);
                db.ChangeTracker.Clear();
            }

            return ids.Count;
        }

        // Not every encrypted entity is keyed by "Id" (a social connection is keyed by its organization): the rows are found by the
        // key of the model, which must be a single Guid for the batches below.
        private static string GuidKeyOf(AppDbContext db)
        {
            var key = db.Model.FindEntityType(typeof(TEntity))?.FindPrimaryKey()?.Properties;
            return key is [{ ClrType: var type, Name: var name }] && type == typeof(Guid)
                ? name
                : throw new InvalidOperationException($"{typeof(TEntity).Name} needs a single Guid key to have encrypted columns.");
        }

        private Expression<Func<TEntity, bool>> StoredInClear()
        {
            var entity = Expression.Parameter(typeof(TEntity), "e");
            Expression? body = null;
            foreach (var property in properties)
            {
                var column = Expression.Call(
                    typeof(EF), nameof(EF.Property), [typeof(string)], entity, Expression.Constant(property));
                var inClear = Expression.AndAlso(
                    Expression.AndAlso(
                        Expression.NotEqual(column, Expression.Constant(null, typeof(string))),
                        Expression.NotEqual(column, Expression.Constant(string.Empty))),
                    new ReplaceParameter(storedInClear.Parameters[0], column).Visit(storedInClear.Body));
                body = body is null ? inClear : Expression.OrElse(body, inClear);
            }

            return Expression.Lambda<Func<TEntity, bool>>(body!, entity);
        }
    }

    private sealed class ReplaceParameter(ParameterExpression parameter, Expression replacement) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node) =>
            node == parameter ? replacement : base.VisitParameter(node);
    }
}

public sealed record EncryptedColumn(Type EntityType, string Property, string Purpose);
