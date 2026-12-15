# Documentazione tecnica di progetto CasaZen

**Versione 1.8 · Riferimento tecnico di progetto**

**Revisioni di partenza su `develop`** · [Backend `40b2b1b`](https://github.com/casazen/backend/tree/40b2b1bff) · [Webapp `ccba26a`](https://github.com/casazen/frontend/tree/ccba26ac) · [Mobile `78f26a2`](https://github.com/casazen/mobile/tree/78f26a2)

La versione 1.8 integra la fatturazione della piattaforma tramite Openapi e le modifiche a onboarding, accessi e abbonamenti Base 3.1 preparate per `develop` a partire da queste revisioni. I collegamenti al codice e alla guida nelle sezioni successive seguono il ramo di sviluppo. Per verificare un ambiente distribuito occorre identificarne la versione e la configurazione effettive.

CasaZen è un **PMS multi-tenant (Property Management System)** per affitti brevi e lunghi. Gestisce il portafoglio degli immobili e il ciclo di vita della prenotazione o del contratto. Al PMS si affiancano Booking Engine, Channel Manager, Revenue Manager, strumenti Agency, portali, marketplace dei fornitori e automazioni AI.

Il documento descrive responsabilità, dati, flussi e confini delle integrazioni. **Implementato** indica una capacità riscontrata nelle sorgenti esaminate. **Configurabile** indica un flusso che richiede abilitazione, piano, credenziali, mapping o collegamento esterno. **Da validare** indica una condizione di go-live per cui il solo codice non basta.

Verificato il 2026-12-15 su develop@4b97fc5bd per la fatturazione CasaZen e sulle modifiche in corso di integrazione per Base 3.1.

## Indice

1. [Architettura e responsabilità](#1-architettura-e-responsabilità)
2. [Workspace, identità e onboarding](#2-workspace-identità-e-onboarding)
3. [Immobili, PMS e calendario](#3-immobili-pms-e-calendario)
4. [Booking Engine e siti pubblici](#4-booking-engine-e-siti-pubblici)
5. [Channel Manager e OTA](#5-channel-manager-e-ota)
6. [Revenue Manager e Price Adapter](#6-revenue-manager-e-price-adapter)
7. [Portale ospite, check-in e accesso](#7-portale-ospite-check-in-e-accesso)
8. [Adempimenti, imposta e archivio](#8-adempimenti-imposta-e-archivio)
9. [Pagamenti, fiscalità e abbonamenti](#9-pagamenti-fiscalità-e-abbonamenti)
10. [Agency e proprietari](#10-agency-e-proprietari)
11. [Affitti lunghi e inquilini](#11-affitti-lunghi-e-inquilini)
12. [Marketplace, fornitori e interventi](#12-marketplace-fornitori-e-interventi)
13. [Inbox, CRM e marketing](#13-inbox-crm-e-marketing)
14. [Routine AI e funzioni generative](#14-routine-ai-e-funzioni-generative)
15. [Applicazione mobile e notifiche](#15-applicazione-mobile-e-notifiche)
16. [Amministrazione e supporto](#16-amministrazione-e-supporto)
17. [Dati, sicurezza e infrastruttura](#17-dati-sicurezza-e-infrastruttura)
18. [Collaudo, rilascio e operatività](#18-collaudo-rilascio-e-operatività)
19. [Inventario delle interfacce](#19-inventario-delle-interfacce)
20. [Mappa della guida operativa](#20-mappa-della-guida-operativa)

## 1. Architettura e responsabilità

Il backend .NET 10 è suddiviso in **Core**, **Infrastructure** e **Web**. Il Core modella entità, stati, contratti dei servizi e regole. Infrastructure implementa persistenza EF Core su PostgreSQL, storage compatibile S3, job Hangfire, outbox e adattatori ai provider. Web espone l’API ASP.NET Core e applica autenticazione, policy, validazione degli input e gestione degli ingressi pubblici e webhook.

| Componente | Dati e responsabilità |
|---|---|
| Backend PMS | Fonte applicativa per immobili, regole giornaliere, prenotazioni, contratti e processi operativi. Applica la policy di accesso anche a richieste provenienti da UI autorizzate. |
| Webapp React, TypeScript e Vite | Interfaccia per gestori, amministrazione e portali web. Le superfici pubbliche includono il sito CasaZen, i siti di prenotazione e le vetrine dei fornitori. |
| Mobile React Native ed Expo | Accesso alle funzioni implementate per il ruolo attivo. Condivide API e identità con il web, con UX e perimetro propri. |
| PostgreSQL e object storage | PostgreSQL conserva i dati strutturati e lo stato operativo. Lo storage conserva i file. Accesso e conservazione dipendono dal loro contenuto e dal contesto applicativo. |
| Provider | Octorate per distribuzione OTA, Stripe per pagamenti e billing, Auth0 per identità, Resend per email, Meta per WhatsApp e social. Gli adattatori normativi, fiscali e AI sono descritti nelle rispettive sezioni. |

Il *workspace* è il contesto dell’organizzazione. L’identità identifica l’utente, la membership e le policy decidono quali aree e risorse può usare. Gli accessi a prenotazioni, documenti o immobili non si ricavano dal solo possesso di un identificativo. I portali pubblici hanno confini distinti per dominio, pubblicabilità, token o sessione ospite. Le lavorazioni asincrone conservano lo stato dell’operazione, così il backend può elaborare esiti e tentativi anche dopo che la richiesta HTTP è terminata.

[Struttura backend](https://github.com/casazen/backend/tree/develop) · [Webapp](https://github.com/casazen/frontend/tree/develop) · [Mobile](https://github.com/casazen/mobile/tree/develop) · [Outbox Dispatcher](../Casazen.Infrastructure/Jobs/OutboxDispatcherJob.cs)

## 2. Workspace, identità e onboarding

**Flusso di accesso.** L’utente accede o accetta un invito, seleziona il workspace disponibile e ottiene le aree consentite. L’onboarding raccoglie dati dell’organizzazione, impostazioni fiscali e operative, piano, immobili iniziali e connessioni. Per un portafoglio esistente sono previsti percorsi di importazione e mappatura con revisione. La pubblicazione e le integrazioni restano soggette ai propri prerequisiti anche dopo l’onboarding.

**Flusso team.** Un amministratore invita una persona, assegna ruolo e perimetro di lavoro e può modificare, disattivare o revocare l’accesso. L’invito e la membership sono stati distinti. I ruoli limitano azioni e aree, l’ambito immobiliare limita le risorse raggiungibili. I proprietari, gli ospiti, gli inquilini e i fornitori entrano in portali con autorizzazioni specifiche. Il piano e i moduli governano ulteriormente le funzionalità disponibili.

**Posti e rinnovo dei consensi.** Host Base prevede due posti di default, incluso il titolare (`Billing:Base31:HostSeats`). Anche un invito in attesa occupa un posto fino alla revoca o alla scadenza. Agency Base consente posti illimitati. Chi ha già completato l’onboarding può rinnovare i soli consensi con `POST /api/users/onboarding/consents`. Il server verifica l’identità e l’appartenenza al workspace. Il rinnovo lascia invariati piano, aree operative e ruolo.

**Attivazione del workspace.** Il catalogo 4 identifica l’offerta Base 3.1. Host e Agency condividono calendario, iCal, gestione dei canali, prenotazione diretta, identificazione locale, adempimenti, operatività degli affitti e preparazione dei documenti fiscali. Agency aggiunge portale proprietari e rendiconti. AI operativa e SDI richiedono un acquisto separato. I permessi del membro, gli immobili assegnati, le abilitazioni e le credenziali necessarie continuano a limitare le singole operazioni.

Il preventivo e il ritorno dal checkout lasciano il workspace in attesa della conferma del pagamento. Le API verificano l’abbonamento del workspace e i moduli confermati anche se il client mostra dati precedenti. Gli stati ammessi sono attivo, in prova e in ritardo entro il periodo di tolleranza configurato. La sospensione lascia accessibili i percorsi per gestire l’abbonamento. L’accesso come fornitore è indipendente.

**Contratti precedenti.** I workspace già abbonati mantengono le condizioni del proprio catalogo. Per un nuovo account l’accesso all’offerta precedente richiede il claim firmato `https://casazen.app/previous_offer` con valore `true` o il soggetto dell’utente in `Billing:PreviousOfferSubjects`. Il server verifica il diritto anche quando la richiesta arriva direttamente all’API.

[Onboarding](../Casazen.Web/Controllers/OnboardingController.cs) · [Profilo e consensi](../Casazen.Web/Controllers/UsersController.cs) · [Importazione portafoglio](../Casazen.Web/Controllers/OnboardingBulkImportController.cs) · [Inviti](../Casazen.Web/Controllers/OrgInvitationsController.cs) · [Ruoli](../Casazen.Web/Controllers/OrgRolesController.cs) · [Entitlement](../Casazen.Infrastructure/Services/EntitlementService.cs)

## 3. Immobili, PMS e calendario

**Immobili in abbonamento.** Nel catalogo 4 il limite del workspace è la quantità confermata da Stripe. Rientrano nel conteggio gli immobili attivi, esclusi quelli in pausa, eliminati o di prova. Il backend verifica la disponibilità quando si crea un immobile o lo si riattiva. La pausa libera un posto per un altro immobile e lascia invariato il canone fino a quando si modifica la quantità in abbonamento.

**Cambio della quantità.** Con abbonamento attivo o in prova e acquisti abilitati, chi gestisce la fatturazione apre **Amministrazione › Fatturazione e piano**, modifica **Immobili in abbonamento** e seleziona **Aggiorna immobili**. Il minimo è il numero di immobili conteggiati, con almeno un’unità. Prima della conferma il pannello mostra il nuovo canone Base, IVA esclusa. Stripe calcola il conguaglio e i moduli restano invariati. In caso di aumento, i nuovi posti sono disponibili dopo la conferma tramite webhook. Per una riduzione, il server applica subito il limite inferiore se Stripe ha già confermato la modifica.

[Verifica del limite](../Casazen.Infrastructure/Services/EntitlementService.cs) · [Riattivazione](../Casazen.Infrastructure/Services/PropertyActivationCapacity.cs) · [Cambio di quantità](../Casazen.Infrastructure/Services/CommercialAddonPurchaseService.Properties.cs) · [Pannello web](https://github.com/casazen/frontend/blob/develop/src/features/account/billing/base-plan.tsx)

Un immobile raccoglie dati descrittivi, configurazione di utilizzo, dotazioni, capienza, condizioni di soggiorno e impostazioni fiscali, operative e di compliance. Per la parte vendibile, configurazione interna e stato di pubblicazione sono separati. La pagina pubblica usa solo dati idonei alla visualizzazione. La gestione include profili del sito, testi, documenti, addetti, pulizie, credenziali di adempimento e impostazioni di accesso.

**Ciclo della prenotazione.** Una richiesta può nascere dal Booking Engine, dall’operatore o dall’importazione OTA. La creazione controlla disponibilità e regole applicabili. La conferma può richiedere approvazione o pagamento in base al flusso. Il PMS conserva contatti, date, importi, provenienza, cronologia e stato operativo. L’arrivo avvia i flussi di check-in e presenza. La partenza chiude il soggiorno, con percorso guidato o registrazione manuale secondo configurazione. Modifiche e cancellazioni devono rispettare origine, stato e politiche applicabili.

**Disponibilità e operazioni.** Il calendario compone prenotazioni, blocchi manuali, blocchi iCal e regole giornaliere. Prezzi e restrizioni si leggono per notte e le regole del calendario possono aggiornare intervalli di giorni. Il backend convalida occupazione e condizioni al momento in cui registra l’operazione. La disponibilità visualizzata prima non costituisce una conferma. La fonte della prenotazione distingue l’aggiornamento locale da quello da riconciliare su canale.

Operativamente si separano **stato della prenotazione**, **presenza/check-in**, **stato dei pagamenti**, **stato della documentazione** e **stato di sincronizzazione**. Una prenotazione confermata può ancora richiedere un pagamento, un’azione sugli ospiti o un invio all’ente.

[Immobili](../Casazen.Web/Controllers/PropertiesController.cs) · [Prenotazioni](../Casazen.Web/Controllers/BookingController.cs) · [Ciclo soggiorno](../Casazen.Web/Controllers/BookingLifecycleController.cs) · [Disponibilità](../Casazen.Web/Controllers/PropertyAvailabilityController.cs) · [Regole giornaliere](../Casazen.Web/Controllers/CalendarDaysController.cs) · [Lead e richieste di conferma](../Casazen.Web/Controllers/BookingApprovalController.cs)

## 4. Booking Engine e siti pubblici

1. **Pubblicazione.** L’organizzazione configura branding, schede immobile, contenuti, politiche e modalità di pagamento. Il backend espone solo proprietà pubblicabili. L’indirizzo può usare il percorso CasaZen o un dominio del cliente quando verificato e abilitato. Il cliente può inserire widget o usare l’integrazione WordPress secondo il proprio setup.
2. **Ricerca.** L’ospite cerca per destinazione, periodo e requisiti. Disponibilità e filtri derivano dai dati pubblici applicabili. La vetrina centrale, le ricerche sul sito del singolo gestore e le pagine SEO locali hanno perimetri distinti. Sitemap, indicizzazione e tracciamento non governano la disponibilità delle prenotazioni.
3. **Preventivo server-side.** Il backend compone date, prezzi effettivi per notte, restrizioni, oneri e politiche. Il flusso rivalida i dati in fase di creazione. L’interfaccia pubblica non determina l’importo autorevole.
4. **Prenotazione e incasso.** La creazione registra i dati operativi e genera, dove prevista, la sessione Stripe per acconto o saldo. L’esito backend e gli eventi del provider determinano la riconciliazione. Sono previsti flussi per pagamento esterno, link di incasso o carta a garanzia secondo la modalità configurata.
5. **Dopo la prenotazione.** L’ospite può accedere ai percorsi di consultazione, portale del soggiorno e cancellazione diretta ove applicabile. Le prenotazioni da OTA seguono il flusso del rispettivo canale.

Il collegamento di un dominio passa da configurazione, controllo delle impostazioni DNS e stato di verifica. Un dominio non verificato non deve diventare l’indirizzo attivo. Branding e host pubblico non costituiscono autorizzazione per API del workspace.

[API Booking Engine](../Casazen.Web/Controllers/PublicBookingsController.cs) · [Ricerca sul sito](../Casazen.Web/Controllers/PublicSiteSearchController.cs) · [Pubblicazione alloggio](../Casazen.Web/Controllers/ListingPublishController.cs) · [Domini](../Casazen.Web/Controllers/OrgDomainController.cs) · [Sitemap](../Casazen.Web/Controllers/PublicOrgSitemapController.cs) · [Contenuti SEO](../Casazen.Web/Controllers/PublicSeoController.cs)

## 5. Channel Manager e OTA

**Connessione e mapping.** Si collega l’account Octorate e si associa ogni immobile CasaZen a una struttura o unità vendibile ammessa. L’onboarding da inventario esistente prevede importazione e revisione. I riferimenti esterni e il mapping vanno verificati prima di pubblicare ARI. Il mezzo di integrazione e l’eventuale autorità di scrittura si scelgono per immobile e canale.

**Flusso in entrata.** Webhook e job acquisiscono creazioni, conferme, modifiche e cancellazioni. Il servizio applica l’evento alla prenotazione locale con provenienza Octorate. Gestisce eventi ripetuti e conserva l’origine per evitare che l’import rientri nel connettore come modifica CasaZen. Oltre alle prenotazioni, sono presenti flussi di sincronizzazione per lo stato degli annunci e, dove supportato, messaggi, recensioni, documenti e passaggi operativi del soggiorno.

**Flusso in uscita.** La modifica del calendario registra il processo di pubblicazione e i suoi tentativi. `CalendarPushService` costruisce **ARI (Availability, Rates and Inventory)**, occupazione, chiusure e restrizioni per l’unità mappata. La sincronizzazione può concludersi, essere parziale o richiedere intervento. In caso di connessione mancante o mapping non confermato, la modifica interna e quella esterna devono essere distinguibili.

**Confine iCal.** Importazione ed esportazione iCal scambiano blocchi e date e sono utili per calendari di terzi. Prezzi, soggiorno minimo e disponibilità tariffaria usano il collegamento strutturato del Channel Manager. L’operatore deve poter distinguere l’origine del blocco. In caso di doppia integrazione, evitare scritture concorrenti di disponibilità e prezzi e verificare la coerenza con il portale.

[Mapping](../Casazen.Web/Controllers/OctorateMappingController.cs) · [Import inventario](../Casazen.Web/Controllers/OctorateExistingInventoryController.cs) · [Webhook prenotazioni](../Casazen.Infrastructure/Octorate/OctorateBookingWebhookHandler.cs) · [Import prenotazioni](../Casazen.Infrastructure/Octorate/BookingImportService.cs) · [Pubblicazione calendario](../Casazen.Infrastructure/Octorate/CalendarPushService.cs) · [Feed iCal](../Casazen.Web/Controllers/PublicIcalController.cs)

## 6. Revenue Manager e Price Adapter

Il Revenue Manager raccoglie regole di prezzo, restrizioni e suggerimenti. Il **Price Adapter** applicativo gestisce la configurazione per immobile e genera suggerimenti stagionali su una finestra di 90 giorni. Legge prezzo base, parametri stagionali e festività. Una rigenerazione produce suggerimenti. L’operatore può approvare o modificare quelli voluti prima di renderli efficaci. Vendita e distribuzione usano i prezzi applicati.

| Priorità per notte | Sorgente |
|---|---|
| 1 | Override di prezzo impostato per la data. |
| 2 | Prezzo stagionale applicato alla notte. |
| 3 | Tariffa base con eventuale supplemento weekend. |

Le restrizioni come soggiorno minimo si risolvono con regole giornaliere e configurazione dell’immobile. Il Booking Engine usa i prezzi risultanti nel preventivo. Il Channel Manager li usa insieme al mapping e alle regole di disponibilità durante il push. La modifica di una tariffa non aggiorna automaticamente l’importo di una prenotazione già conclusa.

**Suggerimento AI della tariffa iniziale.** È un percorso separato dal calcolo stagionale. Si basa sui dati dell’immobile e su statistiche aggregate di annunci pubblici comparabili quando il campione è sufficiente. La risposta può contenere prezzo per notte, intervallo, pulizie, supplemento weekend e soggiorno minimo. Viene validata prima di essere mostrata. Se la risposta non è valida, il servizio può ricorrere al riferimento statistico. L’operatore autorizzato conferma l’eventuale modifica.

[Servizio Price Adapter](../Casazen.Infrastructure/Services/PricingAdapterService.cs) · [Regole e precedenza](../Casazen.Core/Services/DayRules.cs) · [API Price Adapter](../Casazen.Web/Controllers/PricingAdapterController.cs) · [Suggerimento AI del prezzo](../Casazen.Infrastructure/Services/ListingPriceSuggestionService.cs)

## 7. Portale ospite, check-in e accesso

1. Il gestore abilita le funzioni desiderate per immobile e soggiorno, prepara guida e istruzioni e invia il link. L’accesso è limitato alla prenotazione o alla sessione prevista. Il link può essere recuperato, rigenerato o revocato.
2. L’ospite conferma i dati propri e degli eventuali componenti del gruppo. Quando previsto, il gestore può eseguire il percorso assistito. Completezza dei dati, esito di riconoscimento e decisione dell’operatore sono registrati separatamente. La verifica locale include OCR e comparazione biometrica dove abilitata. Fatti mancanti, errori tecnici o esiti dubbi possono richiedere verifica umana.
3. Il sistema registra avanzamento del check-in e presenza. Prima di mostrare informazioni di accesso verifica le condizioni del soggiorno e l’eventuale decisione richiesta. Il codice della serratura viene gestito secondo le impostazioni del gestore. Il portale non implica provisioning universale delle serrature.
4. Durante il soggiorno il portale può mostrare guida, documenti, chat, pagamenti, extra, ordini o richieste di variazione secondo il perimetro attivo. Il check-out, la cancellazione, l’invito alla recensione e l’anonimizzazione seguono flussi separati.

L’account ospite associa i soggiorni consultabili alla sessione autorizzata. I percorsi via QR porta e link soggiorno hanno controlli dedicati. I documenti di identità e le prove di verifica richiedono minimizzazione, accessi circoscritti e tempi di conservazione definiti. L’OCR e la biometria del pilota restano locali.

[Check-in pubblico](../Casazen.Web/Controllers/PublicGuestCheckInController.cs) · [Identità](../Casazen.Web/Controllers/PublicGuestCheckInController.Identity.cs) · [QR porta](../Casazen.Web/Controllers/PublicDoorCheckInController.cs) · [Portale e accesso](../Casazen.Web/Controllers/GuestPortalLinkController.cs) · [Guida casa](../Casazen.Web/Controllers/GuestHouseGuideController.cs) · [Soggiorni ospite](../Casazen.Web/Controllers/GuestAccountStaysController.cs)

## 8. Adempimenti, imposta e archivio

| Flusso | Dati in ingresso e attore | Esito e gestione eccezioni |
|---|---|---|
| **Alloggiati Web** | Proprietà e soggetto trasmittente, credenziali autorizzate, dati ospiti e presenza verificata. Gestore o soggetto delegato secondo configurazione. | Generazione e invio diretto dove abilitato, oppure gestione della prova per l’invio svolto esternamente. Esito e ricevuta sono distinti dai dati di check-in. |
| **ISTAT** | Dati soggiorno e copertura regionale con impostazioni per immobile. | Flusso di invio, export o prova secondo territorio e abilitazione. In assenza di copertura o credenziali, l’operatore gestisce l’adempimento fuori dal connettore. |
| **CIN e identificazione** | Dati identificativi dell’immobile e configurazione del gestore. | Controlli e segnalazioni di completezza. Il prodotto espone stato e azioni dell’operatore. |
| **Svizzera e Ticino** | Ubicazione dell’immobile, configurazione locale, dati ospiti e soggetto competente. | Procedure dedicate dove supportate. Negli altri casi seguire le istruzioni territoriali. La regola dipende dall’immobile e dal relativo territorio. |
| **Imposta di soggiorno** | Tariffe, esenzioni, date, occupanti e regole territoriali. | Stima, controllo del gestore, eventuale incasso, rendicontazione e registrazione del versamento. La rendicontazione conserva la distinzione tra imponibile, imposta e incasso. |
| **Archivio** | Documenti, esiti, ricevute e prove manuali. | Accesso autorizzato, esportazione e cancellazione secondo categoria e politica di conservazione. |

Il completamento del check-in fornisce i dati al flusso di adempimento, senza produrre di per sé la prova di trasmissione. L’operatore deve poter distinguere scadenza, dati mancanti, invio pianificato o eseguito, anomalia ed esito. Gli automatismi di assistenza e gli avvisi di scadenza preservano le regole del soggetto trasmittente e richiedono revisione nei casi dubbi.

[Alloggiati](../Casazen.Web/Controllers/AlloggiatiController.cs) · [Job invio](../Casazen.Infrastructure/Jobs/AlloggiatiSendJob.cs) · [Job ricevuta](../Casazen.Infrastructure/Jobs/AlloggiatiReceiptJob.cs) · [Copertura ISTAT](../Casazen.Web/Controllers/PropertyIstatCoverageController.cs) · [Svizzera](../Casazen.Web/Controllers/SwissComplianceController.cs) · [Tariffe soggiorno](../Casazen.Web/Controllers/TouristTaxRatesController.cs) · [Archivio](../Casazen.Web/Controllers/ComplianceArchiveController.cs)

## 9. Pagamenti, fiscalità e abbonamenti

**Incassi degli ospiti.** Il Booking Engine genera l’operazione Stripe nel contesto del conto collegato. Acconto, saldo, carta a garanzia, cauzione, recupero o rimborso seguono policy e disponibilità del flusso scelto. L’operatore può generare link o registrare un pagamento esterno. Il ledger mantiene natura, stato e riconciliazione dell’operazione. Le notifiche di pagamento non sostituiscono il riscontro del provider o la registrazione autorizzata di un incasso esterno.

**Commissioni e riconciliazione.** La regola commerciale assegna al beneficiario i costi del proprio incasso e a CasaZen quelli dei propri canoni. Il gateway SEPA corrente prevede ancora 1 € di commissione CasaZen. La rimozione e il test di riconciliazione sul conto corretto sono condizioni da verificare prima del go-live. Vanno preservati gli incassi già contabilizzati. L’entitlement applicativo e la configurazione dei conti Stripe Connect sono controlli separati.

**Documenti fiscali.** Il flusso parte da operazione, emittente e dati fiscali. Si produce una bozza, si eseguono i controlli, si emette o si scarta la bozza nel perimetro consentito. Il documento può essere legato a prenotazione, contratto, intervento o rendiconto. Export, importi, aliquote e soggetto emittente vanno trattati per tipologia. La contabilità applicativa, l’incasso e l’adempimento fiscale conservano stati propri.

**SDI facoltativo.** La preparazione dei documenti fiscali nel Base resta indipendente dall’invio tramite CasaZen. Con `Features:SdiQuota31`, il catalogo 4 conteggia 50 documenti al mese per partita IVA tra invii accettati e fatture ricevute. Prima di un invio volontario il backend riserva la disponibilità nella transazione del documento. Un rifiuto del provider lascia intatta la quota. A esaurimento si attende una ricarica da 50 documenti. Ricezione ed esiti proseguono. I cataloghi precedenti mantengono il contatore degli invii accettati. Vanno validati con il provider deleghe, flussi attivi e passivi, notifiche, scarti, reinvii, conservazione ed export.

**Abbonamenti e canoni CasaZen.** La vendita di Base 3.1 richiede `Features:Base31Checkout`, disattivato per impostazione iniziale. Gli identificativi Stripe in `Billing:Base31:Prices` distinguono primo immobile Host, immobili aggiuntivi, appartamenti Agency, moduli e ricariche. I prezzi ricorrenti sono mensili in euro, IVA esclusa. Prima dell’attivazione occorre verificare importi, quantità, configurazione dei moduli e riconciliazione degli eventi Stripe. Le ricariche sono pagamenti singoli e uno stesso checkout può accreditare la quota una sola volta. [Listino prezzi](listino-prezzi.md) · [Offerta Base](../Casazen.Infrastructure/Services/Base31Offer.cs) · [Accesso del workspace](../Casazen.Infrastructure/Services/CommercialEntitlements.cs)

[Stripe Connect](../Casazen.Web/Controllers/ConnectController.cs) · [Ledger incassi](../Casazen.Web/Controllers/PaymentLedgerController.cs) · [Webhook](../Casazen.Web/Controllers/WebhooksController.cs) · [Gateway SEPA](../Casazen.Infrastructure/External/StripeRentSepaGateway.cs) · [Documenti fiscali](../Casazen.Web/Controllers/FiscalDocumentsController.cs) · [SDI](../Casazen.Web/Controllers/FiscalDocumentSdiController.cs) · [Conservazione](../Casazen.Infrastructure/External/Sdi/SdiPreservationClient.cs) · [Abbonamenti](../Casazen.Web/Controllers/BillingController.cs)

### Fatturazione della piattaforma e invio allo SdI

**Ambito.** Il super admin di CasaZen usa **Console staff → Fatturazione e SdI** per le fatture di CasaZen ai clienti e ai fornitori. Il canale dedicato è [Openapi Invoice Italia](https://console.openapi.com/oas/it/invoice.openapi.json), versione di riferimento 1.9.1. I documenti emessi dai workspace per conto proprio mantengono configurazioni, permessi, credenziali e consumi distinti.

**Impostazioni → Fatturazione CasaZen.** Inserire l’identità fiscale di CasaZen, la sede italiana, il regime, la serie, l’ultimo numero già usato e le regole IVA delle commissioni. Salvare il token dedicato e verificare la connessione. Il server conserva il token cifrato. Dopo il salvataggio il pannello ne segnala la presenza. Se l’azienda è assente o il servizio di emissione è spento, controllare le condizioni di Openapi e confermare l’attivazione per la partita IVA corretta. Ripetere il test prima di abilitare l’invio. In dev si usa il dominio di prova. La configurazione dell’ambiente e le autorizzazioni della chiave devono coincidere.

**Flusso di emissione.** Per un abbonamento già pagato, verificare che la fattura non sia stata emessa con un altro gestionale. In quel caso registrare il riferimento esterno. Altrimenti usare la riga esistente e verificare i dati recuperati da Stripe e dal workspace. Per le commissioni partire dalla chiusura del mese. Per prestazioni aggiuntive creare una fattura libera e scegliere il workspace. Ogni bozza mantiene il riferimento di origine. Completare il destinatario, le righe, l’IVA, la natura e l’eventuale bollo. Una verifica IVA richiede una motivazione e la coerenza con l’incasso. I casi OSS non supportati restano bloccati.

**Conferma.** Controllare l’anteprima e il riepilogo, salvare e confermare la revisione corrente. Il numero fiscale è distinto dal riferimento Stripe. Solo la conferma consente di assegnare numero e data, produrre l’XML definitivo e autorizzare il processo di trasmissione. Le bozze restano preparabili anche senza credenziali. Il canale spento blocca le nuove trasmissioni. Gli esiti delle pratiche già inviate restano consultabili.

**Openapi e recupero.** Le API amministrative sono sotto `/api/admin/platform-issuance`. I controlli di accesso richiedono il ruolo amministrativo della piattaforma. La verifica dell’impresa usa `IT-configurations`. Il processo periodico convalida il documento, lo affida a `IT-invoices` e interroga Openapi per conoscerne l’esito. Dopo un timeout con esito incerto cerca la trasmissione per partita IVA, numero e data. Una corrispondenza ambigua richiede controllo. Non ripetere l’invio alla cieca.

**Rettifiche e archivio.** Distinguere presa in carico, consegna, impossibilità di recapito e scarto. Per uno scarto correggere la pratica e approvare una nuova revisione dello stesso documento. Per un documento emesso valutare una nota di credito TD04 collegata. Per il mancato recapito seguire la procedura di avviso al destinatario. Il registro consente di recuperare XML e resoconto dell’esito. Il resoconto JSON del provider non costituisce una ricevuta SdI firmata. La specifica 1.9.1 indica che l’opzione `legal_storage` è ancora indisponibile. Per la produzione definire il servizio esterno di conservazione a norma, verificare il deposito e registrarne il riferimento. Le stime commerciali del modulo facoltativo per i clienti non dimostrano l’attivazione della conservazione di CasaZen.

**Collaudo.** Provare in sandbox una bozza su dati fittizi, conferma ripetuta, scarto, correzione, recupero dopo interruzione e nota di credito. Prima dell’attivazione live verificare con l’amministrazione anagrafiche, serie, calendario, trattamento IVA, eventuali arretrati e conservazione. Verificare anche la disponibilità degli esiti e il comportamento del provider sul contratto effettivo. Non trasferire dati di test nella numerazione reale.

[API di emissione](../Casazen.Web/Controllers/PlatformIssuanceController.cs) · [Impostazioni](../Casazen.Web/Controllers/PlatformBillingSettingsController.cs) · [Canale Openapi](../Casazen.Infrastructure/External/Sdi/OpenapiSdiClient.cs)

## 10. Agency e proprietari

1. **Onboarding proprietario.** L’agenzia registra o importa anagrafiche, assegna immobili e quote, immette riferimenti fiscali, mandato e decorrenza. I mandati sono versionati. Si invia un invito e si attribuiscono permessi per calendario, richieste soggiorno, messaggi, contabilità e documenti secondo contratto.
2. **Operazioni e contabilità.** Il portale permette accesso al perimetro autorizzato. L’agenzia gestisce richieste di soggiorno del proprietario, prove documentali e collaborazione. Prenotazioni, commissioni di canale, compensi agenzia, spese, rettifiche, IVA, ritenute e pagamenti alimentano righe contabili separate.
3. **Chiusura a periodo.** Il rendiconto nasce come bozza. Si controllano anomalie, importi, periodi, quote ed eventuali differenze di cambio. L’approvazione e la pubblicazione rendono la versione consultabile al proprietario. La rettifica mantiene la traccia della versione sostituita.
4. **Regolamento.** Fattura verso il proprietario o documento esterno sono flussi dipendenti dal mandato e dal soggetto emittente. Bonifici, distinte, pagamenti e riconciliazione del periodo sono operazioni tracciate. Il pagamento non coincide con la pubblicazione del rendiconto né con l’emissione di una fattura.

L’autorizzazione attraversa workspace, relazione proprietario/immobile e permesso sul documento o rendiconto. Invito revocato, quota o mandato cambiati e accesso a versioni storiche sono casi di regressione rilevanti.

[Mandati](../Casazen.Web/Controllers/OwnerMandatesController.cs) · [Inviti](../Casazen.Web/Controllers/OwnerInvitationsController.cs) · [Portale](../Casazen.Web/Controllers/OwnerPortalController.cs) · [Contabilità](../Casazen.Web/Controllers/OwnerAccountingController.cs) · [Rendiconti](../Casazen.Web/Controllers/OwnerReportsController.cs) · [Regolamento](../Casazen.Web/Controllers/OwnerSettlementController.cs) · [Fatture](../Casazen.Web/Controllers/OwnerInvoicesController.cs)

## 11. Affitti lunghi e inquilini

**Contratti.** Un operatore configura immobile, locatore, conduttori, modello, date e regime fiscale oppure importa un contratto già sottoscritto. Il workflow distingue bozza, attesa firme, firma parziale, firma completata e registrazione. Deve trattare sovrapposizioni, rinnovi, disdette, proroghe o altre operazioni nel perimetro supportato. La registrazione RLI usa una delega e il provider o i documenti del percorso manuale. Un invio avviato non è una registrazione conclusa. RLI è un servizio a pratica.

**Canoni e scadenze.** Il contratto alimenta il piano rate. La rata conserva stato (`Scheduled`, `Processing`, `Paid`, `Failed`, `Cancelled`), data, canale e riconciliazione. L’operatore può usare pagamento online, registrare bonifico o altri pagamenti esterni e confrontare un estratto importato. I solleciti si basano sullo stato delle scadenze. Cauzioni, spese condominiali e conguagli sono componenti distinte dal canone.

**Portale inquilino.** L’inquilino vede il contratto e le rate consentiti, può accedere ai pagamenti dove disponibili e inviare richieste di manutenzione. La gestione prende in carico, valuta, risponde e, se necessario, trasforma la richiesta in intervento. Per il canone concordato esistono percorsi separati, compresa l’integrazione ConcordatoFacile dove attivata.

[Contratti](../Casazen.Web/Controllers/LeasesController.cs) · [Avvio locazione](../Casazen.Web/Controllers/LongRentLeaseSetupController.cs) · [RLI](../Casazen.Infrastructure/Services/RliRegistrationService.cs) · [Canoni](../Casazen.Web/Controllers/LongRentRentsController.cs) · [Estratti conto](../Casazen.Web/Controllers/LongRentBankImportController.cs) · [Condominio](../Casazen.Web/Controllers/LeaseCondominiumSettlementsController.cs) · [Inquilini](../Casazen.Web/Controllers/TenantAreaController.cs) · [ConcordatoFacile](../Casazen.Web/Controllers/ConcordatoFacileController.cs)

## 12. Marketplace, fornitori e interventi

Il Marketplace mostra servizi, partner, fornitori e funzioni attivabili. Il fornitore gestisce profilo, aree servite, offerte, disponibilità e agenda. Il gestore cerca per immobile, zona e categoria, può usare fornitori fidati e assegnare servizi come pulizia o manutenzione. L’agenda combina impegni, finestre di disponibilità e, dove configurato, calendari. Catalogo pubblico, offerta e richiesta operativa hanno stati propri.

**Flusso intervento.** Il gestore o il flusso ospite apre una richiesta per immobile e contesto. Il fornitore può accettare o rifiutare, proporre un preventivo e concordare l’intervento. La richiesta può essere `Richiesto`, `PresoInCarico`, `InCorso`, `Completato` o `Pagato`. `Rifiutato` e `Annullato` indicano le uscite alternative. La conferma dell’importo finale, il documento fiscale e l’incasso sono operazioni correlate ma distinte. I solleciti, l’assegnazione a una riserva e le contestazioni hanno prerequisiti propri. Nel portale ospite sono presenti anche extra e ordini del fornitore con un perimetro di accesso distinto.

[Marketplace](../Casazen.Web/Controllers/MarketplaceController.cs) · [Richieste del gestore](../Casazen.Web/Controllers/ServiceRequestsController.cs) · [Richieste del fornitore](../Casazen.Web/Controllers/SupplierRequestsController.cs) · [Offerte](../Casazen.Web/Controllers/SupplierRequestOfferController.cs) · [Agenda](../Casazen.Web/Controllers/SupplierAgendaController.cs) · [Stati intervento](../Casazen.Core/Entities/Enums/ServiceRequestStatus.cs) · [Ordini ospite](../Casazen.Web/Controllers/GuestPortalSupplierOrdersController.cs)

## 13. Inbox, CRM e marketing

| Area | Flusso e confini |
|---|---|
| Inbox e messaggistica | Thread e messaggi di ospiti, gestori e canali collegati. Associazione al contesto di prenotazione, sincronizzazione dove supportata, modelli e invii pianificati. Riconciliare la consegna con l’esito del canale. |
| WhatsApp Business | Configurazione per organizzazione. Il costo e il numero del cliente sono distinti dai mittenti di piattaforma. Acquisizione dei webhook mediante adattatore, instradamento al workspace e gestione autorizzata del contesto. |
| Assistente e recensioni | Bozze, traduzioni e suggerimenti basati su contesto e regole. Flusso per invito a recensione, importazione recensioni e bozze di risposta. L’invio automatico dipende da configurazione e verifiche del flusso. |
| CRM | Profilo ospite, segmenti, tag, gruppi, consensi, importazione e deduplicazione. Un contatto importato passa dalla procedura di conferma dove prevista. |
| Campagne | Composizione, destinatari ammessi, pianificazione, consegna e stato. Un opt-out condiziona gli invii successivi. Quote e consensi non sono controlli intercambiabili. |
| Content Studio e social | Con i servizi social abilitati e un account collegato, Base 3.1 consente di scrivere, rivedere, pianificare e pubblicare direttamente su Facebook e Instagram. Il job verifica di nuovo l’accesso prima della pubblicazione. Campagne, segmenti, inserzioni e generazione di contenuti tramite Studio mantengono i controlli CRM. |

[Thread](../Casazen.Web/Controllers/MessageThreadsController.cs) · [Webhook WhatsApp](../Casazen.Web/Controllers/WhatsAppWebhookController.cs) · [Assistente](../Casazen.Web/Controllers/AssistantDraftsController.cs) · [Recensioni](../Casazen.Web/Controllers/BookingReviewsController.cs) · [Import CRM](../Casazen.Web/Controllers/CrmImportedContactsController.cs) · [Campagne](../Casazen.Web/Controllers/CampaignsController.cs) · [Social](../Casazen.Web/Controllers/MarketingSocialController.cs)

## 14. Routine AI e funzioni generative

Una routine combina un evento, condizioni, azioni configurate ed eventuali attese. Il runtime registra le esecuzioni e può riprenderle dopo un ritardo. In modalità agente, il planner riceve i fatti rilevanti, la cronologia e le azioni candidate. Il modello restituisce gli indici delle azioni da eseguire. Il backend valida ordine e indici ed esegue soltanto le azioni configurate, con i controlli previsti per ciascun comando. La simulazione consente di valutare una routine prima dell’abilitazione.

Le funzioni generative comprendono bozze e traduzioni di messaggi, guide ospiti, risposte a recensioni, suggerimenti tariffari, contenuti per annunci e supporto alla navigazione o alla scelta di un intervento. Le informazioni autorevoli restano nei dati dell’applicazione. Un output senza dati sufficienti o con schema non valido va scartato o lasciato in bozza o in revisione. Identità, accessi, prezzi applicati, fatture e incassi restano governati dai controlli applicativi. Quote e costi delle chiamate devono essere leggibili per workspace. Le chiamate di piattaforma hanno un budget distinto.

**Credito AI del workspace.** Il modulo AI di Base 3.1 richiede `Features:AiTokenCredit`. Include due milioni di token al mese per organizzazione. Una ricarica aggiunge un milione di token al mese corrente. Il credito residuo scade al cambio di mese. Le bozze automatiche e quelle richieste dall’operatore usano il credito del workspace anche per classificare il messaggio. Per una conversazione OTA è richiesto anche l’accesso al canale. A credito esaurito restano disponibili le funzioni Base. [Controllo del credito](../Casazen.Infrastructure/Services/OrgAiCreditBudgetGuard.cs) · [Consumi e ricariche](../Casazen.Web/Controllers/AddonUsageController.cs)

Per il pilota si prevede **OpenRouter Business** sull’endpoint regionale europeo e **Mistral Small 4** (`mistralai/mistral-small-2603`) come candidato iniziale. Prima dell’uso con dati reali verificare provider effettivo, regione SEE, DPA, retention e assenza di fallback fuori regione. OCR e biometria rimangono in locale. Per il pilota si esclude l’invio in cloud delle immagini tramite `CheckInAiDocumentReview`.

| Flusso | Controllo di accettazione |
|---|---|
| Bozze, messaggi, traduzioni | Dati, importi, indicazioni e date preservati. La risposta automatica richiede contesto sufficiente e configurazione esplicita. |
| Agenti e routine | Indici e schema validi. Permessi e prerequisiti verificati. Un piano invalido non modifica lo stato. |
| Ricerca e assistenza | Risorse ricondotte al tenant e al ruolo. Dati mancanti richiedono chiarimenti. |
| Prezzi, descrizioni e campagne | Proposta verificabile e mantenuta in bozza prima dell’applicazione o invio autorizzato. |

La soglia iniziale richiede **19 casi utilizzabili su 20 per gruppo, in due esecuzioni, con zero errori critici**. Misurare latenza p95, token, costo per risultato utilizzabile e interventi manuali. Per i gruppi che non passano valutare Mistral Large 4 nello stesso perimetro regionale. Il collaudo con i prompt CasaZen resta da eseguire prima dell’attivazione.

[API routine](../Casazen.Web/Controllers/RoutinesController.cs) · [Runtime](../Casazen.Infrastructure/Services/RoutineService.cs) · [Planner](../Casazen.Infrastructure/Services/RoutineAgentPlanner.cs) · [Job di ripresa](../Casazen.Infrastructure/Jobs/RoutineDelayJob.cs) · [Routing regionale OpenRouter](https://openrouter.ai/docs/guides/features/in-region-routing)

## 15. Applicazione mobile e notifiche

Il repository mobile contiene percorsi per gestori, ospiti, fornitori e inquilini. Per i gestori copre consultazione calendario e prenotazioni, arrivi e check-in, notifiche, interventi e controlli disponibili dal telefono. I fornitori accedono a richieste, agenda, avanzamento, prove e operazioni economiche nel perimetro mobile implementato. Gli ospiti e gli inquilini accedono alle funzioni del relativo portale. Non tutte le procedure di amministrazione e setup sono esposte dall’app.

**Accesso del gestore.** Dopo l’accesso tramite Auth0, l’app legge il profilo da `GET /api/users/me`. Per aprire le schermate operative richiede la conferma dell’abbonamento del workspace e, dove previsto, il modulo corrispondente. Se manca la conferma, il profilo ridotto salvato sul dispositivo non concede l’accesso. L’app indirizza alla webapp per completare l’onboarding, rinnovare i consensi o gestire l’abbonamento. La schermata account resta raggiungibile in assenza di abbonamento. Dopo un rifiuto commerciale dell’API, l’app aggiorna i permessi locali e richiede di nuovo il profilo. Gli accessi di fornitori e inquilini seguono percorsi distinti.

**Sincronizzazione e notifiche.** Prima di affidarsi all’uso in assenza di connessione vanno verificati il flusso specifico, lo stato della sincronizzazione e gli eventuali dati in cache. Il sistema di notifiche distingue preferenze utente, avvisi in-app e consegna email o push. Il registro del dispositivo collega il token push a una sessione autorizzata. La consegna può dipendere da permessi del dispositivo, token valido, configurazione del provider e rete. Il piano di lancio è **web-first** e non presume nuovi costi mobile.

[Codice mobile](https://github.com/casazen/mobile/tree/develop) · [Accesso del gestore](https://github.com/casazen/mobile/blob/develop/src/auth/HostAccessGate.tsx) · [Aggiornamento del profilo](https://github.com/casazen/mobile/blob/develop/src/auth/HostAccessProvider.tsx) · [Guida mobile](https://github.com/casazen/frontend/blob/develop/guida/contenuti/90-app-mobile.md) · [Dispositivi](../Casazen.Web/Controllers/DevicesController.cs) · [Preferenze](../Casazen.Web/Controllers/MeNotificationPreferencesController.cs) · [Notifiche](../Casazen.Web/Controllers/MeNotificationsController.cs)

## 16. Amministrazione e supporto

L’amministrazione di workspace comprende dati dell’organizzazione, team, ruolo, immobili, branding, configurazione dei piani e integrazioni. Lo staff di piattaforma governa inviti, workspace, dati di riferimento, supporto e verifiche di attivazione, diagnosi, contestazioni, fatture CasaZen e uso dei canali SDI. Le azioni staff devono rimanere separate dalle operazioni dell’organizzazione. Supporto e revisione non autorizzano accessi generalizzati ai dati del tenant.

Per i gestori la home operativa riassume attività, notifiche, ricerca e lavoro in sospeso. Gli avvisi puntano al flusso da risolvere, mentre la risorsa rimane soggetta alla propria autorizzazione. Demo e ambienti di prova vanno tenuti distinguibili dagli immobili, ospiti e operazioni di produzione. Le procedure di assistenza e importazione devono tracciare il contesto e gli esiti delle azioni.

[Workspace](../Casazen.Web/Controllers/OrgsController.cs) · [Cruscotto](../Casazen.Web/Controllers/DashboardController.cs) · [Console staff](../Casazen.Web/Controllers/AdminController.cs) · [Assistenza onboarding](../Casazen.Web/Controllers/AdminOnboardingAssistController.cs) · [Diagnostica](../Casazen.Web/Controllers/AdminDiagnosticsController.cs) · [Fatture CasaZen](../Casazen.Web/Controllers/AdminPlatformInvoicesController.cs)

## 17. Dati, sicurezza e infrastruttura

### Confini dei dati

Il modello distingue entità del workspace, dati dell’immobile, risorse pubblicate, persone e dati finanziari. Dati identificativi, prove biometriche, documenti contrattuali e ricevute si trattano per finalità e perimetro specifici. Le routine di scadenza e cancellazione devono essere coerenti con le politiche di conservazione applicabili e tenere conto delle copie di backup. Export, revoca e cancellazione sono operazioni tracciabili e soggette ad autorizzazione. La presenza dei job di pulizia non costituisce da sola una verifica degli intervalli effettivi in produzione.

L’API richiede autenticazione nelle aree protette e autorizzazione sulle risorse. Le integrazioni usano credenziali specifiche per ambiente e workspace dove previsto. I segreti vanno esclusi da repository, risposte e log. Gli ingressi webhook devono verificare autenticità e riconciliazione dell’evento. I collegamenti pubblici richiedono una scadenza e un perimetro conforme al processo che li ha generati. DPA, residenza effettiva dei dati e condizioni dei subfornitori fanno parte della verifica di release.

### Topologia e operatività

| Superficie | Impostazione di riferimento |
|---|---|
| Webapp e siti pubblici | Vercel. Il go-live commerciale considera Vercel Pro e conserva separazione fra ambienti. |
| API e job | Railway. L’IP statico in uscita del servizio backend per Octorate è previsto alla firma del design partner. Verificare che l’indirizzo sia accettato da Octorate, mantenendo nota del vincolo alla regione. Un add-on IP su Vercel resta condizionato all’effettiva provenienza delle richieste. |
| Database e file | PostgreSQL su Supabase secondo il piano operativo, file su storage compatibile S3. Prima del go-live verificare capacità, disponibilità e ripristino anche se il piano attuale resta gratuito. |
| Identità e comunicazioni | Auth0 e Resend mantengono i piani correnti finché i limiti sono compatibili. Il nuovo fornitore AI è una scelta da collaudare, non una conferma di attivazione. |
| Telemetria | Health check per dipendenze, log applicativi e stati dei job e dei processi di sincronizzazione. Frequenza operativa e soglie di allarme vanno validate sul carico. |

Gli indicatori operativi includono errori e latenza dell’API, arretrati dei job e webhook, stato delle sincronizzazioni OTA, esiti SDI e Alloggiati, riconciliazione dei pagamenti, coda delle routine, costo e latenza AI, spazio disco e costi dei provider. Ogni incidente deve poter essere ricondotto all’operazione applicativa e al relativo evento esterno senza registrare dati non necessari.

[Health check](../Casazen.Web/HealthChecks/) · [Osservabilità](../observability/) · [GDPR](../Casazen.Web/Controllers/GdprController.cs) · [Rimozione documenti ospiti](../Casazen.Infrastructure/Jobs/GuestDocumentPurgeJob.cs) · [Retention identità](../Casazen.Infrastructure/Jobs/IdentityEvidencePurgeJob.cs) · [Budget operativo](costi-servizi-esterni.md)

## 18. Collaudo, rilascio e operatività

La CI distingue verifiche unitarie, integrazione e percorsi end-to-end. Produzione e ambienti di prova devono separare dati, credenziali, callback e condizioni dei feature flag. L’attivazione dei moduli verso il cliente richiede controllo dei prerequisiti, evidenza di esito e possibilità di intervenire manualmente. Le regole di rilascio e le definizioni dei workflow sono versionate nel repository.

| Area | Verifica prima di abilitare il flusso |
|---|---|
| Identità e scope | Ruoli e accessi cross-tenant, inviti, revoche e perimetro proprietario, inquilino, fornitore e ospite. |
| Prenotazioni | Disponibilità concorrente, modifica e cancellazione, tariffe per data, quote e coerenza di incasso e soggiorno. |
| Octorate | Mappatura struttura/unità, allowlist IP lato backend, import e push ARI, gestione di replay e mancata sincronizzazione. |
| Stripe | Conferma, fallimento, rimborso, replay, ledger e verifica dell’attribuzione delle commissioni. Migrazione SEPA con riconciliazione delle operazioni esistenti. |
| Compliance e SDI | Controllo soggetto delegato, credenziali, esito e prova. Prova di recupero delle ricevute, dei documenti e della conservazione. |
| AI e routine | Casi sintetici per gruppo, controllo di scope e costi, timeout, esiti invalidi e percorso manuale. |
| Continuità | Backup e ripristino provati, campagne e job controllati dopo interruzione, verifica dei limiti dei servizi e dei piani. |

[Workflow CI/CD](../.github/workflows/ci-cd.yml) · [E2E Golden Journey](../.github/workflows/e2e-golden-journey.yml) · [Verifica Railway](../.github/workflows/verify-railway-deploy.yml) · [Test backend](../Casazen.Tests/)

## 19. Inventario delle interfacce

Le API sono raggruppate per controller e percorso applicativo. Per ogni integrazione, controller, servizi e tipi di dominio definiscono contratto e perimetro. I percorsi di seguito sono esempi verificabili e il riferimento alla guida copre le varianti operative dell’interfaccia. La guida serve a navigare le funzioni. L’implementazione e la configurazione effettiva determinano cosa è abilitato.

| Percorso o famiglia | Uso |
|---|---|
| `GET /api/booking/calendar` | Calendario prenotazioni nell’area operativa. |
| `POST /api/public/bookings/quote`, `POST /api/public/bookings` | Preventivo server-side e creazione della prenotazione diretta. |
| `POST /api/public/bookings/{bookingId}/payment-session` | Sessione di pagamento per una prenotazione. |
| `GET /api/pricing-adapter/suggestions/{propertyId}`, `POST /api/pricing-adapter/suggestions/{propertyId}/apply` | Lettura e applicazione dei suggerimenti stagionali. |
| `POST /api/properties/{propertyId}/price-suggestion` | Proposta AI della tariffa con riferimento statistico quando disponibile. |
| `POST /api/routines/{id}/simulate`, `GET /api/routines/{id}/executions` | Simulazione e consultazione degli esiti delle routine. |
| `/api/public/checkin` | Superficie del check-in ospite con controlli dedicati su accesso e soggiorno. |
| `/api/billing/addons` | Famiglia per moduli e accesso commerciale del workspace. |
| `POST /api/billing/base31/properties` | Verifica del preventivo e aggiornamento della quantità di immobili nel piano Base. |
| `GET /api/billing/addon-usage` | Credito AI e consumi SDI del workspace per il mese corrente. |

**Guide per area.** La guida web comprende account e onboarding, cruscotto, immobili, canali, prezzi, prenotazioni, check-in, messaggi, CRM e routine, adempimenti IT e CH, imposta, pagamenti, documenti fiscali, commercialista, agenzie, rendiconti, locazioni, inquilini, fornitori, siti, portale ospite, SEO e mobile. [Indice guide utente](https://github.com/casazen/frontend/tree/develop/guida/contenuti) · [Controller API](../Casazen.Web/Controllers/) · [Job infrastrutturali](../Casazen.Infrastructure/Jobs/) · [Business plan](business-plan.md)

## 20. Mappa della guida operativa

Le guide descrivono i percorsi nell’interfaccia. Per verificare comportamento, permessi, stati e integrazioni fanno riferimento alla baseline tecnica e ai percorsi di codice indicati nel documento.

| Area | Guide utente |
|---|---|
| Avvio e accessi | [Introduzione](https://github.com/casazen/frontend/blob/develop/guida/contenuti/00-inizia-qui.md) · [Avvio](https://github.com/casazen/frontend/blob/develop/guida/contenuti/01-per-iniziare.md) · [Account, team e piano](https://github.com/casazen/frontend/blob/develop/guida/contenuti/02-account-team-piano.md) · [Cruscotto e assistente](https://github.com/casazen/frontend/blob/develop/guida/contenuti/03-cruscotto-da-fare-notifiche-assistente.md) |
| Immobili, distribuzione e tariffe | [Immobili](https://github.com/casazen/frontend/blob/develop/guida/contenuti/10-immobili.md) · [Channel Manager](https://github.com/casazen/frontend/blob/develop/guida/contenuti/11-canali-calendari-octorate.md) · [Prezzi e tariffe](https://github.com/casazen/frontend/blob/develop/guida/contenuti/12-prezzi-e-tariffe.md) |
| Prenotazioni, ospiti e automazione | [Prenotazioni e calendario](https://github.com/casazen/frontend/blob/develop/guida/contenuti/20-prenotazioni-calendario.md) · [Check-in](https://github.com/casazen/frontend/blob/develop/guida/contenuti/21-ospiti-checkin.md) · [Messaggi e recensioni](https://github.com/casazen/frontend/blob/develop/guida/contenuti/22-messaggi-recensioni.md) · [Routine AI e CRM](https://github.com/casazen/frontend/blob/develop/guida/contenuti/23-routine-ai-crm-marketing.md) |
| Adempimenti | [Alloggiati e ISTAT](https://github.com/casazen/frontend/blob/develop/guida/contenuti/30-adempimenti-alloggiati-istat.md) · [CIN, identificazione e Ticino](https://github.com/casazen/frontend/blob/develop/guida/contenuti/31-cin-identificazione-ticino.md) · [Imposta di soggiorno e documenti](https://github.com/casazen/frontend/blob/develop/guida/contenuti/32-imposta-di-soggiorno-documenti.md) |
| Incassi, fiscale e report | [Incassi](https://github.com/casazen/frontend/blob/develop/guida/contenuti/40-incassi-pagamenti.md) · [Documenti fiscali](https://github.com/casazen/frontend/blob/develop/guida/contenuti/41-regime-fiscale-documenti-fiscali.md) · [Report per il commercialista](https://github.com/casazen/frontend/blob/develop/guida/contenuti/42-report-commercialista.md) |
| Agenzie e proprietari | [Agenzie e proprietari](https://github.com/casazen/frontend/blob/develop/guida/contenuti/50-agenzie-proprietari.md) · [Chiusura mensile e rendiconti](https://github.com/casazen/frontend/blob/develop/guida/contenuti/51-chiusura-mensile-rendiconti-fatture.md) |
| Locazioni lunghe e inquilini | [Immobili in locazione](https://github.com/casazen/frontend/blob/develop/guida/contenuti/60-affitti-lunghi-panoramica-immobili.md) · [Contratti](https://github.com/casazen/frontend/blob/develop/guida/contenuti/61-contratti.md) · [Canoni e scadenze](https://github.com/casazen/frontend/blob/develop/guida/contenuti/62-canoni-scadenze-inquilini.md) · [Area inquilino](https://github.com/casazen/frontend/blob/develop/guida/contenuti/63-area-inquilino-manutenzione.md) |
| Marketplace e fornitori | [Marketplace e richieste](https://github.com/casazen/frontend/blob/develop/guida/contenuti/70-marketplace-richieste-interventi.md) · [Area fornitore](https://github.com/casazen/frontend/blob/develop/guida/contenuti/71-area-fornitore.md) · [Vetrina fornitore](https://github.com/casazen/frontend/blob/develop/guida/contenuti/72-vetrina-fornitore.md) |
| Siti, contenuti e portale ospite | [Sito di prenotazione](https://github.com/casazen/frontend/blob/develop/guida/contenuti/80-sito-di-prenotazione.md) · [Dominio e WordPress](https://github.com/casazen/frontend/blob/develop/guida/contenuti/81-dominio-incorpora-wordpress.md) · [Portale ospite](https://github.com/casazen/frontend/blob/develop/guida/contenuti/82-portale-ospite-checkin.md) · [Pagine pubbliche e SEO](https://github.com/casazen/frontend/blob/develop/guida/contenuti/83-pagine-pubbliche-seo.md) |
| App mobile | [App mobile](https://github.com/casazen/frontend/blob/develop/guida/contenuti/90-app-mobile.md) |
