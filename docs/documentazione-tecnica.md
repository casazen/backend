# CasaZen · Architettura e contratti tecnici

**Versione 2.26 · Riferimento di ingegneria**

Verificato il 2026-12-15 su backend `develop@59e370838`, frontend `develop@81ace249` e sulle modifiche agli abbonamenti in corso di integrazione. Il banco di verifica dell’identità è descritto come verificato il 2026-12-17 sul ramo `claude/affectionate-sagan-bzp4f5` (foto già inviate dall’ospite, Ticino) e prima sul ramo di integrazione basato su backend `develop@ec9ae0127` e frontend `develop@2609e5d0`. Le sezioni sul portale ospite rinnovato e sugli extra pagati dopo l’approvazione sono verificate il 2026-12-17 su backend `b125d1c` e frontend `f1f2c58` con le modifiche del ramo `claude/jolly-brahmagupta-n12rcd`. Il paragrafo sulle richieste extra da approvare è verificato il 2026-12-17 sui test unitari dello stesso ramo, non ancora in un ambiente. Il paragrafo sul carrello degli extra è verificato il 2026-12-18 sui test unitari dello stesso ramo, non ancora in un ambiente. La sezione sull’assistente dei messaggi è verificata il 2026-12-17 su backend `fe6e5ee` e frontend `84b75e0`. I paragrafi sulle prove e sulla prima lettura dell’AI nelle contestazioni sono verificati il 2026-12-18 sui test unitari del ramo `claude/bold-gauss-am3fg6`, non ancora in un ambiente. La disponibilità dei servizi dipende dalla configurazione dell’ambiente.

## 1. Componenti e direzione delle dipendenze

Il backend è un **monolite modulare .NET 10** con API HTTP, SignalR e worker Hangfire ospitati nel processo Web. Le separazioni sono a livello di progetti e servizi, con PostgreSQL condiviso dai moduli della stessa istanza. Non esiste un database per microservizio.

| Componente | Contratto e responsabilità |
|---|---|
| `Casazen.Web` | Composition root in `Program.cs`, configurazione DI, middleware, controller, DTO, endpoint health, hub e job di ingresso. Referenzia Core e Infrastructure. |
| `Casazen.Core` | Entità, value object, regole, tipi di evento e interfacce di repository e servizi. Definisce i contratti usati dall’infrastruttura. |
| `Casazen.Infrastructure` | Implementa repository, servizi applicativi, connettori, job e accesso EF Core/Npgsql. Referenzia Core. |
| `casazen/frontend` | React e Vite. Webapp, portali, siti di prenotazione, routing per domini e prerender delle pagine pubbliche. Il client API si occupa delle richieste al backend. |
| `casazen/mobile` | React Native ed Expo Router. Client API e notifiche push con procedure mobile proprie. |
| `Casazen.Tests` | Unit test, integrazione PostgreSQL, fixture e vincoli architetturali. I workflow contengono i controlli di build, formato ed end-to-end. |

[Composition root](../Casazen.Web/Program.cs) · [Progetto Web](../Casazen.Web/Casazen.Web.csproj) · [Progetto Infrastructure](../Casazen.Infrastructure/Casazen.Infrastructure.csproj) · [Client HTTP web](https://github.com/casazen/frontend/blob/0ca27ec3/src/api/client.ts) · [Routing Vercel](https://github.com/casazen/frontend/blob/0ca27ec3/vercel.json) · [Client HTTP mobile](https://github.com/casazen/mobile/blob/def1aff/src/api/client.ts)

```text
Browser / sito pubblico ── HTTPS ── Vercel ── API e portali ASP.NET Core su Railway
App Expo ─────────────────── HTTPS ──────────┘
Provider esterni ────────── callback HTTPS ──┘
                                               │
                            controller → servizi → EF Core → PostgreSQL
                                               │
                            job Hangfire ↔ schema coda dell'ambiente
                                               │
                          adapter HTTPS → Stripe, OTA, SDI, email, AI
                                               │
                          accesso file  → storage configurato
```

Auth0 rilascia i token agli utenti autenticati. I portali pubblici espongono contratti propri, con accesso limitato alla risorsa o all’operazione autorizzata. I provider esterni chiamano ingressi webhook dedicati.

## 2. Pipeline HTTP e isolamento dei tenant

Il runtime applica forwarded headers, policy CORS, localizzazione, error handling e feature gate. Poi esegue autenticazione, risoluzione tenant, blocco account inattivo, autorizzazione e rate limiting. La pipeline mappa controller, hub e health check. Swagger è esposto in sviluppo. Per chiamate autenticate il backend valida JWT e individua il perimetro del soggetto nel workspace. Le azioni per immobile applicano uno scope ulteriore quando richiesto. Un identificativo nel body o nel path non conferisce accesso.

`AppDbContext` applica il filtro EF denominato `Tenant` alle entità che lo supportano, con predicato sull’`OrgId`. Per `Property` il filtro `SoftDelete` è distinto. Le elaborazioni cross-org devono usare esplicitamente il contesto di sistema e ripristinare lo scope del tenant per l’operazione a valle. I portali proprietario, inquilino, fornitore e ospite aggiungono la verifica della relazione con l’oggetto. Gli endpoint pubblici e i webhook hanno contromisure specifiche. CORS governa gli origin browser e non sostituisce l’autorizzazione.

| Controllo | Dove verificare |
|---|---|
| Validità del token, API audience e policy applicative | [Registrazione autenticazione](../Casazen.Web/Users/DependencyInjection/AuthenticationServiceCollectionExtensions.cs) · [Policy](../Casazen.Web/Authorization/DependencyInjection/AuthorizationPoliciesServiceCollectionExtensions.cs) |
| Workspace e scope immobili | [OrgContextResolver](../Casazen.Web/Organizations/Support/OrgContextResolver.cs) · [OrgPropertyAccessService](../Casazen.Infrastructure/Organizations/Services/OrgPropertyAccessService.cs) |
| Filtro EF e cancellazione logica | [AppDbContext](../Casazen.Infrastructure/Data/AppDbContext.cs) |
| Origin, limiti e risposte errore | [CORS](../Casazen.Web/Authorization/Support/CasazenCorsPolicyProvider.cs) · [Rate limiting](../Casazen.Web/Platform/DependencyInjection/RateLimitingServiceCollectionExtensions.cs) · [Problem Details](../Casazen.Web/Platform/Support/ApiProblemDetails.cs) |

L’API produce errori applicativi con Problem Details nei percorsi che adottano il relativo helper. I client devono trattare errori di validazione, autenticazione, autorizzazione, conflitto o indisponibilità secondo il contratto del controller. La configurazione e gli esiti di dominio restano distinti dallo status HTTP.

### Accesso commerciale del workspace

**Onboarding.** Il catalogo 4 (`CommercialCatalogs.Base31`) associa Host a `Starter` e l’agenzia ad `Agency`. Il server valida profilo, tipo di affitto, nome dell’agenzia, immobili, moduli e numero di partite IVA per SDI. Per i contratti preesistenti conserva il catalogo acquistato. Per un nuovo account l’offerta precedente richiede il claim firmato `https://casazen.app/previous_offer` con valore `true` o il soggetto in `Billing:PreviousOfferSubjects`. Dopo l’onboarding, `POST /api/users/onboarding/consents` verifica l’appartenenza e rinnova solo i consensi.

**Autorizzazione.** Per il catalogo 4, `CommercialEntitlements` richiede workspace attivo, conferma di pagamento, ID abbonamento, piano valido e quota immobili positiva. Ammette `Active`, `Trialing` e `PastDue` entro `Billing:PastDueGraceDays`. Le API incrociano moduli inclusi o confermati, abilitazioni, ruolo e immobili assegnati. Il limite di posti Host è configurabile in `Billing:Base31:HostSeats`. Gli inviti pendenti validi riservano un posto.

**Check-in e identificazione.** Dal 16 dicembre 2026 la regola di inclusione si applica anche ai cataloghi 1 e 2 per tutti i piani Host e Agency. Il catalogo e il checkout escludono il sovrapprezzo per l’identificazione. Il rilascio non modifica le sottoscrizioni già registrate in Stripe. Restano necessari un abbonamento valido, la funzione `CheckInIdentityVerification` attiva e, per generare il link, il permesso `booking.write` sull’immobile. Il portale ospite mostra il check-in per un soggiorno idoneo con una sessione valida.

**Verifica manuale e AI.** Il check-in pubblico ricava l’organizzazione dalla sessione. Senza il modulo AI restano disponibili la lettura locale MRZ e OCR, la correzione dei dati e il passaggio a un operatore. Il contesto espone `aiDocumentReviewAvailable` solo come indicazione per l’interfaccia. A ogni lettura il server richiede modulo AI, funzione `CheckInAiDocumentReview` e consenso prima di inviare una foto al servizio AI. Il confronto biometrico e l’approvazione automatica richiedono il modulo AI anche per Agency e per le sessioni già avviate. Restano valide le condizioni su consenso, configurazione e idoneità. La verifica da parte di un operatore resta disponibile indipendentemente dal modulo AI.

**Mobile.** Dopo Auth0 l’app legge `GET /api/users/me`. La sola cache locale non abilita le schermate del gestore. Se l’API nega l’accesso commerciale, il client aggiorna i permessi e rilegge il profilo. L’account resta raggiungibile. Attivazione, consensi e fatturazione rimandano al web. Fornitori e inquilini seguono percorsi distinti.

[Selezione](../Casazen.Core/Billing/Services/CommercialSignup.cs) · [Profilo e consensi](../Casazen.Web/Users/Controllers/UsersController.cs) · [Offerta precedente](../Casazen.Web/Billing/Support/PreviousOffer.cs) · [Posti](../Casazen.Infrastructure/Organizations/Services/OrgSeatService.cs) · [Accesso mobile](https://github.com/casazen/mobile/blob/develop/src/auth/HostAccessGate.tsx) · [Profilo mobile](https://github.com/casazen/mobile/blob/develop/src/auth/HostAccessProvider.tsx)

## 3. Persistenza, transazioni e asincronia

| Contesto | Oggetti persistiti o adapter | Invariante da preservare |
|---|---|---|
| PMS, disponibilità e tariffe | `Property`, `Booking`, regole per data, configurazione e storico Price Adapter | Il preventivo usa stato e tariffe del server. I cambi tariffari non riscrivono i valori pattuiti. |
| Agency e locazioni | `OwnerMandate`, `OwnerLedgerEntry`, `RentLedgerEntry`, `RentLedgerComponent` | Mandato, periodo e valuta determinano il perimetro. Rata, rendiconto e movimento conservano semantiche proprie. |
| Fiscalità | `OrgFiscalIssuerProfile`, `FiscalDocument`, `FiscalDocumentLine`, `FiscalNumberSequence` | Emittente, numerazione, stato del documento e stato di trasmissione sono dati separati. |
| Automazioni e integrazioni | `Routine`, `RoutineExecution`, `OutboxEvent`, `OctorateBookingSync` | Il replay deve rispettare le chiavi e gli stati idempotenti della singola integrazione. |

L’outbox persistente separa la registrazione degli eventi dalla consegna ai consumer. Il dispatcher legge elementi non consegnati in ordine di data e ID, a batch di 100 ogni minuto, con budget di 40 secondi e lock di esecuzione. Imposta `DispatchedAt` dopo la consegna ai consumer, registra tentativi ed errore e passa a dead letter a cinque tentativi. La semantica è **at least once**. Una consegna interrotta può essere ripetuta. Il runtime delle routine usa la chiave unica `(RoutineId, EventId)` e gestisce anche la violazione concorrente del vincolo. Queste garanzie valgono per i flussi che usano i relativi meccanismi.

Per gli import si conserva la correlazione col provider. Per una chiamata esterna con esito incerto, verificare l’esito persistito e lo stato remoto prima di ripetere l’effetto. Verificare sempre se il recupero corretto è un retry della richiesta, un replay dell’evento o una riconciliazione applicativa.

[Modello dati](../Casazen.Infrastructure/Data/AppDbContext.cs) · [Migrazioni EF](../Casazen.Infrastructure/Migrations/) · [Dispatcher](../Casazen.Infrastructure/Notifications/Jobs/OutboxDispatcherJob.cs) · [Runtime routine](../Casazen.Infrastructure/Routines/Services/RoutineService.cs)

## 4. Contratti HTTP e automi principali

### Booking Engine, PMS e calendario

| Interfaccia | Input e vincoli | Risultato |
|---|---|---|
| `GET /api/public/bookings/property/{propertyId}/availability` | Identificativo immobile e parametri di disponibilità previsti dal controller. | Disponibilità pubblicabile dell’immobile. |
| `POST /api/public/bookings/quote` | Immobile, intervallo, adulti, minori ed eventuali animali. | Preventivo server-side. Il soggiorno è risolto da disponibilità, regole tariffarie e imposta applicabile. |
| `POST /api/public/bookings` | Soggiorno, dati ospite, consenso dati, opzione di pagamento, extra dove ammessi. | `bookingId`, importo, valuta, esito di imposta, token checkout ed eventuali client secret Stripe. |
| `POST /api/public/bookings/{bookingId}/outcome` | Booking ID e token checkout. | Stato ottenuto dal servizio di outcome. |
| `POST /api/public/bookings/{bookingId}/payment-session` | Booking ID e token checkout. | Ripresa della sessione quando consentita dallo stato. |
| `POST /api/public/bookings/{bookingId}/confirm-email` | Booking ID e token di conferma. | Nel percorso applicabile conferma del recapito, seguita dalla decisione del gestore. |

Il prezzo per notte risolve override giornaliero, prezzo stagionale applicato e tariffa base con eventuale supplemento weekend, in quest’ordine. Le modifiche PMS transitano nei flussi dedicati di modifica o cancellazione. Lo stato del pagamento proviene dall’integrazione o dalla registrazione autorizzata e va riconciliato con lo stato del soggiorno. I test possono simulare concorrenza sulla disponibilità, token errato, rifiuto, disponibilità cambiata e callback duplicate. [Controller Booking Engine](../Casazen.Web/Bookings/Controllers/PublicBookingsController.cs) · [DTO creazione](../Casazen.Web/Bookings/DTOs/CreateDirectBookingRequest.cs) · [DTO esito](../Casazen.Web/Bookings/DTOs/DirectBookingResponse.cs) · [Regole per giorno](../Casazen.Core/Calendar/Services/DayRules.cs) · [Modifica prenotazione](../Casazen.Web/Bookings/Controllers/BookingLifecycleController.cs)

### Conferma email della richiesta con pagamento in struttura

Con `Features__OnSiteRequestInlineLookup=true` la risposta di `POST /api/public/bookings/{bookingId}/confirm-email` espone `outcome` dopo la verifica del token nel corpo della richiesta. Il codice formattato `bookingCode` è disponibile in attesa di approvazione entro il termine o per una prenotazione confermata. La risposta omette il codice su richiesta rifiutata, scaduta o annullata e dopo la registrazione dell’arrivo. Un token errato restituisce ancora HTTP 404 e un tentativo tardivo di prima conferma HTTP 409. Con il flag spento entrambi i nuovi campi sono assenti.

La risposta usa `Cache-Control: no-store`. Il recupero della prenotazione continua a richiedere il sito, il codice e l’email. Il codice resta fuori dall’URL.

### Storico operativo del soggiorno

Con `Features__BookingTimelineOperations=true`, `GET /api/bookings/{id}/timeline` integra nel medesimo ordinamento modifiche, richieste dell’ospite, interventi e dichiarazione di alloggio pronto. Quest’ultima richiede `StayCheckout.PropertyReady` e `PropertyReadyAt`. L’attore proviene dall’origine registrata o dalla transizione documentata. Se manca resta assente.

Le richieste visibili al gestore richiedono lettura dell’immobile. La richiesta automatica deve coincidere con quella di `StayCleaning`. Le esecuzioni delle routine richiedono anche accesso all’intera organizzazione e `Features__Routines=true`. Il collegamento usa gli identificativi degli eventi conservati nell’outbox. Dopo la loro eliminazione alcune esecuzioni non sono più ricostruibili. Ogni azione espone solo tipo ed esito. Gli orari degli extra confermati seguono il flag degli orari concordati.

### Arrivo e partenza automatici

Con `Features__BookingFlowAgreedTimes=true` il job Hangfire `booking-flow-automation` verifica ogni minuto gli orari secondo il fuso IANA dell’immobile. Usa `CheckInFrom` e `CheckOutBy`, rispettivamente le 15:00 e le 10:00 quando mancano. Per gli extra con orario concordato in stato `Paid` o `Fulfilled` valgono l’ingresso anticipato più vicino all’inizio della giornata e l’uscita posticipata più tarda. `GET /api/bookings/{id}` espone `agreedCheckInTime` e `agreedCheckOutTime` in formato `HH:mm` solo in presenza di queste variazioni. La preferenza `ExpectedArrivalTime` dell’ospite rimane indicativa.

Il job rispetta le modalità manuali dell’organizzazione ed esclude i mancati arrivi. Il servizio del soggiorno ricontrolla date, stato e accordi dopo aver acquisito il blocco della prenotazione. Registra l’arrivo per una prenotazione confermata e la partenza per un soggiorno iniziato. Può recuperare entrambe le operazioni insieme quando sono entrambe automatiche e scadute. Restano invariati i flussi di pagamento e gli adempimenti. Con il flag spento il flusso ordinario mantiene il controllo orario al minuto 20. Per gli altri minuti il job `booking-flow-existing-agreements` verifica gli accordi già confermati. Gli arrivi senza anticipo restano a fine giornata e le partenze senza posticipo seguono l’orario ordinario.

Per un extra di ingresso anticipato o uscita posticipata il gestore invia `agreedTime` in ora locale `HH:mm` a `PUT /api/bookings/{bookingId}/guest-host-extras/{id}` con `status=CapturePending`. Per un acquisto già pagato senza approvazione può assegnare l’orario una volta con `status=Paid`. Il servizio verifica lo stesso immobile e la stessa organizzazione, la direzione della variazione e che l’istante sia futuro e univoco. La migrazione `GuestExtraAgreedTimes` aggiunge il tipo di extra e l’orario all’ordine. Per gli ordini esistenti recupera solo il tipo dal catalogo dell’organizzazione e lascia vuoto l’orario.

Il riepilogo del portale espone `stay.agreedCheckInTime` e `stay.agreedCheckOutTime` quando la variazione è confermata. Spegnere il flag disabilita i nuovi accordi ma preserva visibilità e applicazione di quelli già pagati. I dati di un ordine ancora in attesa di incasso restano separati dagli orari effettivi.

I client precedenti che omettono l’orario nell’approvazione di un extra orario con il flag attivo ricevono HTTP 409 e il codice `guest_host_extra_time_required`. L’ordine resta aperto. Il gestore può riaprirlo nella versione corrente e indicare l’ora. La richiesta incompleta non comporta alcuna cattura del pagamento. Distribuire prima lo schema, poi API e worker, quindi il web. Abilitare la creazione degli accordi dopo l’aggiornamento dei client.

Con `Features__ScheduledArrivalAccess=true` la soglia per l’accesso programmato, l’invio automatico e l’attività di verifica coincide con l’arrivo effettivo concordato. Una richiesta, una preautorizzazione, un rifiuto o una cancellazione non lo anticipano. Restano valide le verifiche di organizzazione, stato del soggiorno, identità, disponibilità del codice ed eventuali sospensioni. Il processo di consegna acquisisce il blocco della prenotazione prima del controllo finale e mantiene la deduplicazione per canale.

### Rettifica di un arrivo automatico

Con `BookingFlowAgreedTimes` attivo il percorso di check-in può offrire il mancato arrivo anche dopo la registrazione automatica nella stessa giornata di arrivo a Roma e nella struttura. Servono un evento di sistema elaborato e coerente con la prenotazione e l’assenza di attività incompatibili. Tra le cause di esclusione rientrano l’inserimento degli ospiti, le verifiche dell’identità, il rilascio del codice, gli invii e gli adempimenti avviati, le routine eseguite, le sincronizzazioni esterne e i movimenti legati all’arrivo. Un pagamento del solo soggiorno documentato prima dell’arrivo può restare valido. Gli extra pagati o già erogati impediscono la rettifica anche quando non risulta un rilascio del codice. Con il flag spento il gestore può segnalare il mancato arrivo solo prima della registrazione dell’arrivo.

Il server ricontrolla l’idoneità dopo il blocco. Se la rettifica riesce, la prenotazione torna confermata, `arrivedAt` si azzera e `noShowAt` impedisce un nuovo arrivo automatico. Il gestore può registrare un successivo arrivo manuale. Un arrivo confermato da una persona resta escluso dalla rettifica automatica.

### Portale ospite rinnovato ed extra pagati dopo l’approvazione

Tre flag, spenti di default, governano le novità del portale ospite.

| Flag | Effetto |
|---|---|
| `Features__GuestPortalRedesign` | `GET` della panoramica del portale espone `photos`: fino a 8 URL `https` delle foto dell’immobile, senza duplicati, con ripiego sull’immagine di copertina dell’organizzazione. Le sezioni `checkin` e `services` riportano stato e contatore; i passi successivi `checkin.start` e `services.payExtra` indicano il check-in da completare e l’extra approvato da pagare. Il campo `welcome` porta il nome dell’ospite (solo la prima parola del nome registrato) e gli orari abituali di arrivo e partenza della casa in `HH:mm`, nel fuso dell’immobile. La webapp li usa nella pagina iniziale a tutta larghezza: sezioni in alto su desktop e in una barra in basso su mobile, foto di copertina, attività con avanzamento, extra, guida e riepilogo della prenotazione. Per l’app, `GET /api/guest/bookings/{id}` aggiunge `photoUrl` e `portalUrl`: il collegamento è quello già inviato dall’host finché è valido; l’app non ne crea uno. Con il flag spento i campi `photos`, `welcome`, `photoUrl` e `portalUrl` sono assenti e le due sezioni non aggiungono stato. |
| `Features__GuestExtrasPayAfterApproval` | Un extra dell’host che richiede approvazione nasce `Requested`, senza autorizzazione sulla carta. L’approvazione dell’host lo porta a `ReadyToPay` con `ApprovedAt` e `PaymentDueAt` e l’ospite paga dal portale. Il servizio è confermato solo a pagamento riuscito. Con il flag spento resta il flusso con preautorizzazione (`AwaitingAuthorization`). |
| `Features__GuestExtraRequestInbox` | Pagina Richieste ospiti per l’host, avvisi (campanella, popup, push, email), promemoria all’host dopo 12 ore, chiusura automatica all’orario del servizio e messaggio dell’ospite. Con il flag spento le API rispondono 404 e le due preferenze di notifica sono nascoste. |
| `Features__GuestExtrasCart` | Il portale raccoglie gli extra dell’host pronti da pagare in un carrello e li addebita insieme con un solo PaymentIntent sull’account Connect dell’host. Con il flag spento le due API del carrello rispondono 404 e ogni extra si paga da solo. |

La scadenza del pagamento (`GuestExtraPaymentDeadline`) è il minimo tra 48 ore dall’approvazione e 12 ore prima dell’inizio del servizio, con almeno 2 ore dall’approvazione senza superare l’inizio del servizio. L’inizio è l’orario di arrivo anticipato o di partenza posticipata concordato, la partenza per gli extra durante il soggiorno, altrimenti l’arrivo; senza orario si usano le 15:00 e le 10:00 nel fuso dell’immobile. Un extra senza approvazione si paga subito, come prima.

Il job ricorrente `guest-host-extra-payment-deadlines` (ogni 15 minuti, senza esecuzioni concorrenti) legge gli ordini `ReadyToPay` approvati con scadenza entro 24 ore per tutte le organizzazioni. Invia al massimo due promemoria, a 24 e a 2 ore dalla scadenza, e non ripete quelli già coperti dall’email di approvazione. Alla scadenza osserva il PaymentIntent: se è in elaborazione o riuscito l’ordine resta; altrimenti annulla l’intent con chiave di idempotenza `guest-host-extra-lapse:{id}`, porta l’ordine a `Cancelled` senza addebito e avvisa l’ospite. Il pagamento dopo la scadenza restituisce `Unavailable`.

Le email all’ospite usano `EmailHtmlBuilder` con testi in italiano, inglese, tedesco, francese e spagnolo: approvazione con importo, scadenza e collegamento al portale; promemoria. L’approvazione e i promemoria mostrano la prima foto `https` dell’immobile (o la copertina dell’organizzazione), l’host che ha approvato, una tabella con quantità e totale, il pulsante «Paga {importo} e conferma», il riquadro del portale, il codice della prenotazione e i promemoria ancora previsti; un’immagine non `https` non viene inserita e ogni valore è codificato. Seguono rifiuto, rifiuto; scadenza senza pagamento; conferma dopo il pagamento. L’invio passa dalla coda Hangfire. Un errore di invio viene registrato e non annulla il cambio di stato dell’ordine. Il pagamento continua a essere incassato da CasaZen tramite Stripe Connect, come per gli altri extra.

**Disponibilità dei servizi dei fornitori.** Con il pagamento con carta attivo (`stripe-sandbox` o `stripe-live`), `GET /api/public/guest-portal/{token}/supplier-orders` aggiunge `availability`: per ogni offerta, i giorni del soggiorno (da oggi o dall’arrivo fino alla partenza, al massimo 31) in cui l’agenda del fornitore ha almeno uno slot libero, calcolati con `ISupplierAgendaService.PlanAsync` su durata, preavviso e giorni della settimana dell’offerta (`GuestSupplierOrders.AvailableDaysAsync`). Un’offerta di un altro host o immobile non riceve giorni. In simulazione e nel solo catalogo il campo è `null`, perché lì gli slot non vengono riservati. La pagina degli extra mette in fondo le offerte senza giorni, con l’avviso «Non disponibile nelle date del tuo soggiorno» e il pulsante disattivato; nella scheda di richiesta propone solo i giorni disponibili. La creazione dell’ordine continua a riverificare lo slot. Gli extra dell’host restano filtrati da `GuestHostExtraService` (scadenza, conflitti di calendario per arrivo anticipato e partenza posticipata, disponibilità).

La migrazione `AddGuestExtraPaymentDeadline` aggiunge a `GuestHostExtraOrders` le colonne `ApprovedAt`, `PaymentDueAt` e `PaymentRemindersSent`. La risposta degli ordini espone `paymentDueAt` per gli ordini da pagare, pagati o evasi. La demo descrive il flusso nello scenario `guest-extra-pay-after-approval`.

**Richieste extra da approvare.** Con `Features__GuestExtraRequestInbox` (spento di default) l’host decide le richieste degli ospiti da Cruscotto → Richieste ospiti, senza aprire ogni prenotazione. Le API, con la policy `booking.write` e limitate agli immobili raggiunti dall’utente, sono:

| Metodo e percorso | Effetto |
|---|---|
| `GET /api/guest-extra-requests?tab=todo\|pay\|done\|closed[&bookingId=]` | Fino a 100 richieste della scheda, con i contatori delle quattro schede (che ignorano `bookingId`). «Da decidere» è ordinata per inizio del servizio, le altre dalla più recente. |
| `GET /api/guest-extra-requests/count` | `{ pending }` per il contatore del menu. |
| `GET /api/guest-extra-requests/{id}` | Una richiesta. |
| `POST .../{id}/approve` `{ agreedTime? }` | Come `CapturePending` sull’ordine; `409 guest_host_extra_time_required` se serve l’orario concordato. |
| `POST .../{id}/decline` `{ reason: Date\|NotReady\|Other, message? }` | Rifiuto con motivo e messaggio (al massimo 500 caratteri) mostrati nell’email all’ospite. |
| `POST .../{id}/withdraw` | Annulla un’approvazione finché l’ospite non ha iniziato il pagamento; la richiesta torna da decidere e l’ospite riceve un’email. |

Sono richieste solo gli ordini con `NeedsApproval`; quelli con preautorizzazione non ancora conclusa non compaiono. L’ospite può aggiungere al portale un messaggio per l’host (`note`, al massimo 300 caratteri) che si conserva solo con il flag acceso. Il job `guest-host-extra-payment-deadlines` ricorda all’host una richiesta non decisa dopo 12 ore e, all’orario del servizio, la chiude senza addebito (`ClosedReason=NotDecided`), annulla un’eventuale preautorizzazione e avvisa l’ospite; le richieste scadute da più di un giorno si chiudono senza messaggi. `GuestExtraHostAlerts` avvisa gli host tramite `INotificationPreferenceService`: evento `GuestExtraRequest` (nuova richiesta e promemoria; app, push ed email di default) ed evento `GuestExtraOutcome` (pagata, non pagata in tempo, scaduta; solo app). Ogni avviso scrive la campanella (tipi `guest-extra-*`, entità la richiesta), il popup `GuestExtraRequest` per le richieste da decidere, il push verso `/guest-requests/{id}` senza il nome dell’ospite e l’email con i pulsanti Approva e Rifiuta che aprono la pagina. Alla decisione popup e campanelle da decidere si chiudono. La migrazione `AddGuestExtraRequestInbox` aggiunge `NeedsApproval`, `GuestNote`, `ServiceStartsAt`, `HostRemindedAt`, `DeclineReason`, `DeclineMessage`, `ClosedReason`, `ClosedAt` e `PaidAt` e marca come da approvare gli ordini esistenti nati da una richiesta. La demo descrive il flusso nello scenario `guest-extra-request-inbox`.

**Carrello degli extra.** Con `Features__GuestExtrasCart` (spento di default) un extra dell’host senza approvazione, che nasce `ReadyToPay`, resta nel catalogo come «nel carrello» (`inCart`, `extraId` nella risposta degli ordini), insieme agli extra approvati da pagare. Le API pubbliche del portale, con il token dell’ospite e il limite di scrittura del portale, sono:

| Metodo e percorso | Effetto |
|---|---|
| `POST /api/public/guest-portal/{token}/host-extra-orders/payment` `{ orderIds }` | Da 1 a 10 ordini `ReadyToPay` della stessa prenotazione, nella stessa valuta e non scaduti. Crea un PaymentIntent sull’account dell’host per la somma, con `order_ids` nei metadati e una chiave di idempotenza derivata da ordini, quantità e importi; se gli stessi ordini hanno già un pagamento aperto solo loro, restituisce quello. |
| `PUT /api/public/guest-portal/{token}/host-extra-orders/{id}/quantity` `{ quantity }` | Da 1 a 100, solo per un extra a quantità senza approvazione: ricalcola l’importo dopo il controllo di disponibilità. |

Prima di creare il nuovo pagamento il servizio stacca gli ordini dai PaymentIntent precedenti e li annulla; se uno di questi ha già incassato o è in elaborazione, applica l’esito e rifiuta il carrello. Togliere un extra o la scadenza di quello approvato stacca prima gli altri ordini, così l’annullamento comunicato da Stripe non chiude anche loro. Il webhook con `order_ids` applica l’esito a ogni ordine sotto i lock consultivi di tutti gli extra, presi in ordine. Un ordine passa a pagato solo se l’importo incassato è uguale alla somma degli ordini che condividono il PaymentIntent. I servizi dei fornitori restano fuori dal carrello: usano l’account del fornitore e la preautorizzazione. Ogni extra approvato pagato nel carrello invia ancora la propria email di conferma. Con il carrello la sezione servizi della panoramica conta come da pagare anche gli extra senza approvazione. La demo descrive il flusso nello scenario `guest-extras-cart`.

[Servizio extra](../Casazen.Infrastructure/GuestPortal/GuestHostExtraService.cs) · [Carrello](../Casazen.Infrastructure/GuestPortal/GuestHostExtraService.Cart.cs) · [Scadenza](../Casazen.Core/GuestPortal/GuestExtraPaymentDeadline.cs) · [Richieste](../Casazen.Infrastructure/GuestPortal/Services/GuestExtraRequestInbox.cs) · [Avvisi all’host](../Casazen.Infrastructure/GuestPortal/Services/GuestExtraHostAlerts.cs) · [Email](../Casazen.Infrastructure/GuestPortal/GuestHostExtraEmails.cs) · [Job](../Casazen.Web/GuestPortal/Jobs/GuestHostExtraPaymentDeadlineJob.cs) · [Panoramica](../Casazen.Infrastructure/GuestPortal/GuestPortalOverviewService.cs)

### Calendario delle attività

Il calendario legge gli interventi programmati da `GET /api/service-requests` e gli ordini degli ospiti da `GET /api/guest-supplier-orders/calendar?from=YYYY-MM-DD&to=YYYY-MM-DD`. La seconda lettura accetta fino a 93 giorni inclusivi con estremi in Europe/Rome. Richiede i moduli del portale e dei servizi ospite, i permessi di gestione del portale e scrittura sull’immobile. Include gli ordini accettati e quelli successivi all’esecuzione, solo per gli immobili brevi accessibili all’utente e per l’ambiente di pagamento corrente. Non espone importi o dati di contatto.

### Channel Manager e Revenue Manager

- **Inbound Octorate.** L’ingresso gestisce callback sul percorso dedicato. Import e riconciliazione passano per i job di sincronizzazione. Lo stato del mapping, l’identificativo remoto e l’esito di import sono controlli separati dalla disponibilità PMS. Gli import iCal costituiscono un flusso di calendario distinto.
- **Outbound ARI.** La modifica del calendario alimenta il job di elaborazione. `CalendarChangeProcessJob` protegge dalla concorrenza le esecuzioni previste. `CalendarPushService` costruisce e invia disponibilità, prezzi e restrizioni secondo mapping e regole. Separare aggiornamento locale e prova di esecuzione remota. Un’unità senza mapping valido richiede correzione prima del push.
- **Price Adapter.** `GET /api/pricing-adapter/suggestions/{propertyId}` legge le proposte. `POST .../recalculate/{propertyId}` rigenera e `POST .../suggestions/{propertyId}/apply` applica quelle autorizzate. Il preventivo e l’ARI consumano prezzi applicati. Il suggerimento AI di partenza è una superficie separata.

[Webhook Octorate](../Casazen.Web/Octorate/Controllers/OctorateWebhookController.cs) · [Import](../Casazen.Infrastructure/Octorate/Jobs/OctorateBookingImportJob.cs) · [iCal](../Casazen.Infrastructure/Calendar/Jobs/CalendarSyncJob.cs) · [Job calendario](../Casazen.Infrastructure/Calendar/Jobs/CalendarChangeProcessJob.cs) · [Push ARI](../Casazen.Infrastructure/Octorate/Calendar/CalendarPushService.cs) · [Contratto Price Adapter](../Casazen.Web/Pricing/Controllers/PricingAdapterController.cs)

### Stripe, ledger e abbonamenti

`POST /webhooks/stripe` e `POST /webhooks/stripe/connect` validano la firma sul body originale con le configurazioni del rispettivo ingresso, distinguono `Platform` da `Connected` e accodano evento e origine a `StripeWebhookJob`. L’acknowledgement segue l’accodamento. Una risposta non 2xx permette il retry di Stripe. Il ramo per `invoice.created` relativo a un rinnovo di piattaforma esegue anche la propria verifica sincrona prima della coda. La riconciliazione usa l’identità dell’account oltre all’ID dell’evento o dell’operazione.

`GET /api/billing/commercial-catalog` espone il catalogo autorizzato. `POST /api/billing/checkout-session` crea la sessione SaaS. `BillingEntryGate` controlla la possibilità di addebitare. Il ritorno dal checkout non concede accesso. Il backend riconcilia la sottoscrizione e le righe confermate da Stripe. Prima di aprire le vendite, verificare prezzi e quantità del catalogo e di Stripe rispetto al [listino](listino-prezzi.md), inclusi rinnovi e ricariche.

- **Collaudo Stripe.** `Billing:Base31:PrepareSandbox` è un comando di avvio facoltativo per Railway test in Staging. Il servizio verifica sia la chiave di test sia l’account sandbox di CasaZen. Recupera o crea sette prezzi con chiavi di ricerca stabili, controlla il totale di quattro sessioni senza clienti e le fa scadere. Registra soltanto i codici e gli ID dei prezzi e l’esito. Disattivarlo dopo il collaudo. I prezzi SdI per emittente vanno nelle impostazioni del servizio dedicato.
- **Modifiche.** `POST /api/billing/addons/{code}` e `POST /api/billing/base31/properties` richiedono `OrgBillingAdmin` e un preventivo valido. Il cambio di quantità verifica il limite precedente e gli immobili conteggiati sotto lock. Un aumento attende il webhook. Una riduzione confermata da Stripe si applica subito. Creazione e riattivazione verificano `CommercialRoomAllowance`.
- **Visibilità dei moduli.** Il [listino 3.6](listino-prezzi.md) distingue la preparazione manuale e l’esportazione XML dall’invio SDI. Per Host e Agency il frontend combina i flag tecnici con `workspaceSubscriptionActive` e `commercialEnabledAddons` di `/me`. I moduli `ai` e `sdi` sono indipendenti. Senza il relativo diritto si nascondono anche i comandi nelle pagine condivise. Restano disponibili l’acquisto in Fatturazione, il recupero del contratto e le fatture ricevute da CasaZen. Il filtro commerciale verifica i diritti anche sulle chiamate dirette. Per i fornitori valgono il piano fornitore e l’abilitazione dell’emittente.
- **Consumi.** `GET /api/billing/addon-usage` restituisce le quote applicabili. Le ricariche sono pagamenti singoli con accredito idempotente. Nel percorso SDI a quantità, il catalogo 4 conta per partita IVA e mese invii accettati e fatture ricevute. Con `Features:SdiChannelChoice` il preventivo Base esclude il modulo, la risposta utente indica `separateSdi` e acquisto, ricariche e conteggio passano al servizio per emittente descritto sotto. Un invio Openapi usa solo il registro di quel servizio. La transazione riserva la quota prima dell’invio volontario. Un rifiuto del provider libera la riserva. I cataloghi precedenti contano gli invii accettati.

[Offerta](../Casazen.Infrastructure/Billing/Services/Base31Offer.cs) · [Righe Stripe](../Casazen.Infrastructure/Billing/Services/Base31StripePricing.cs) · [Modifiche](../Casazen.Web/Billing/Controllers/CommercialAddonsController.cs) · [Quantità](../Casazen.Infrastructure/Billing/Services/CommercialAddonPurchaseService.Properties.cs) · [Riattivazione](../Casazen.Infrastructure/Billing/Services/PropertyActivationCapacity.cs) · [Consumi](../Casazen.Web/Billing/Controllers/AddonUsageController.cs) · [Quota SDI](../Casazen.Infrastructure/Fiscal/Services/SdiDocumentQuota.cs)

Il gateway SEPA rilevato nella baseline imposta ancora una commissione applicativa. La rimozione è un prerequisito per attivare quel percorso secondo il modello commerciale. Il circuito fornitori ha una contabilità dedicata con importo, commissione, netto, account, rimborsi e dispute. Il codice contempla percorsi con fondi sul conto del fornitore e percorsi con gestione fondi di piattaforma. Selezione, costi e responsabilità vanno validati sul percorso che si attiva.

[Webhook Stripe](../Casazen.Web/Platform/Controllers/WebhooksController.cs) · [Job Stripe](../Casazen.Web/Payments/Jobs/StripeWebhookJob.cs) · [Ledger](../Casazen.Web/Payments/Controllers/PaymentLedgerController.cs) · [Gateway SEPA](../Casazen.Infrastructure/Payments/External/StripeRentSepaGateway.cs) · [Catalogo](../Casazen.Web/Billing/Controllers/CommercialCatalogController.cs) · [Entitlement](../Casazen.Infrastructure/Billing/Services/CommercialEntitlements.cs) · [Fondi fornitori](../Casazen.Infrastructure/SupplierPayments/Services/SupplierPaymentService.Funds.cs) · [Rimborsi fornitori](../Casazen.Infrastructure/SupplierPayments/Services/SupplierPaymentService.Refunds.cs)

### Fiscalità, locazioni, adempimenti e consensi

| Famiglia | Contratto e processo | Verifica |
|---|---|---|
| Documenti fiscali e SDI | Bozza, emissione e trasmissione indipendenti. `GET /api/fiscal/documents/{id}/sdi` legge lo stato. `POST .../submit`, `.../declare`, `.../correct` sono comandi distinti. Callback e conservazione usano adapter dedicati. | Identità dell’emittente, esito remoto, scarto, deduplica e prove di conservazione ed export. |
| Rendiconto Agency | Lettura rendiconto in `/api/reports/by-owner`. Configurazione e preview del regolamento in `/api/owner-accounting/settlement/properties/{propertyId}`. | Mandato, date, proprietà, valuta, movimenti, accesso storico e riconciliazione del pagamento. |
| Locazioni lunghe | `/api/long-rent/rents` espone scadenze. `/api/leases/{leaseId}/concordatofacile` separa checkout, accesso, associazione, stato e sync della pratica. RLI ha servizio di submit e polling. | Collegamento pratica/contratto, stato firma, delega e prova di registrazione. Un pagamento o un invio avviato non implica registrazione. |
| Check-in e documenti ospite | Scope per soggiorno o sessione, raccolta dati e decisione identità distinti. Link e token hanno ciclo di vita dedicato. | Scadenza, revoca, presenza, autorizzazione, regole di accesso e conservazione minima. |
| Adempimenti di soggiorno | Job Alloggiati per invio e ricevuta. Copertura ISTAT per immobile. Flussi Swiss, imposta e archivio separati. | Credenziali e deleghe, territorio, prova/esito, gestione manuale fuori copertura. |
| Messaggi, social e CRM | Thread, coda invii, acquisizione webhook WhatsApp e campagne con criteri di eleggibilità. | Destinatario, opt-out, account, esito di consegna e impostazioni di pubblicazione. |

Nel catalogo 4 il permesso [social](../Casazen.Web/Marketing/Controllers/MarketingSocialController.cs) abilita la pubblicazione diretta dove configurata. Il job verifica di nuovo l’accesso prima della pubblicazione. Campagne, segmenti, inserzioni e generazione di contenuti tramite Studio mantengono i controlli CRM.

[SDI](../Casazen.Web/Fiscal/Controllers/FiscalDocumentSdiController.cs) · [Callback SDI](../Casazen.Web/Fiscal/Controllers/SdiWebhookController.cs) · [Conservazione](../Casazen.Infrastructure/Fiscal/External/Sdi/SdiPreservationClient.cs) · [Rendiconti](../Casazen.Web/Owners/Controllers/OwnerReportsController.cs) · [Regolamento](../Casazen.Web/Owners/Controllers/OwnerSettlementController.cs) · [Canone concordato](../Casazen.Web/Concordato/Controllers/ConcordatoFacileController.cs) · [Registrazione RLI](../Casazen.Infrastructure/Leases/Services/RliRegistrationService.cs) · [Polling registrazione](../Casazen.Web/Leases/Jobs/LeaseRegistrationStatusPollingJob.cs) · [Check-in](../Casazen.Web/CheckIn/Controllers/PublicGuestCheckInController.cs) · [Ricevuta Alloggiati](../Casazen.Infrastructure/Regulatory/Jobs/AlloggiatiReceiptJob.cs) · [Copertura ISTAT](../Casazen.Web/Properties/Controllers/PropertyIstatCoverageController.cs) · [Campagne](../Casazen.Web/Marketing/Controllers/CampaignsController.cs)

### Banco di verifica dell’identità e registro

Con `Features__IdentityOperatorWorkbench=true` la scheda **Adempimenti → Verifiche** diventa un banco di lavoro per l’operatore con permesso `verification.decision`. Con il flag spento restano la coda e le decisioni precedenti. Gli endpoint del banco rispondono 404 prima di leggere qualunque dato.

| Contratto | Comportamento | Verifica |
|---|---|---|
| Coda | `GET /api/verification/pending` aggiunge `stage` (`to_review`, `awaiting_guest`) e `photoRequestedAt`. Una richiesta di nuova foto scrive un esito `Escalate` dell’operatore e lascia la verifica in coda fino alla decisione. | Isolamento per organizzazione e immobili assegnati, soggiorno attivo, nessuna perdita della verifica dopo la richiesta. |
| Caso | `GET /api/verification/{bookingId}/case` restituisce soggiorno, esito, dati precompilati dal check-in, foto conservate e metodi ammessi. Funziona anche senza check-in online. | Prenotazione dell’organizzazione, `canDecide` falso per soggiorni cancellati o conclusi. |
| Foto | Documento e selfie restano cifrati (`Casazen.IdentityEvidence.Content.v1`) finché la verifica è aperta, anche durante l’attesa della nuova foto. Quando l’ospite sceglie una persona, il banco riceve ciò che ha già inviato: i lati letti dalla scansione del modulo di check-in se non c’è un documento archiviato, i fotogrammi e il documento di un tentativo guidato fallito, senza duplicati (stesso SHA-256 del contenuto). Nel Ticino il documento non va in archivio ma, con il banco acceso, documento e fotogrammi restano cifrati solo per l’operatore. `POST .../evidence` accetta JPEG, PNG, WebP o PDF fino a 12 MB, riconosciuti dal contenuto. `GET/POST .../evidence/whatsapp` elenca e importa i media in ingresso delle conversazioni collegate alla prenotazione, con il flag `WhatsAppHub`. Ogni lettura scrive `IdentityEvidenceViewed`. | Hash SHA-256, origine e autore per ogni foto. Cancellazione alla decisione, all’esito positivo della verifica automatica o alla scadenza, anche per il Ticino. Senza banco il Ticino non conserva foto. |
| Decisione | `POST .../decision` richiede metodo (`online_review`, `in_person`, `chat`, `whatsapp`, `email`, `other`) e nota di 3–2000 caratteri. L’approvazione richiede nome, cognome, tipo e numero del documento. Il blocco advisory per prenotazione impedisce decisioni concorrenti. | 409 per doppia approvazione o soggiorno non attivo, 400 per dati mancanti. |
| Messaggio all’ospite | `POST .../message` con testo di 1–1000 caratteri lo invia come messaggio dell’operatore nella chat CasaZen della prenotazione e nelle conversazioni WhatsApp collegate (`WhatsAppHub`), con chiave di idempotenza propria. Restituisce i canali usati; senza canali l’elenco è vuoto e il client offre il testo da copiare. Sostituisce la proposta di videochiamata nel banco, che resta solo nella coda con il flag spento; `video_call` non è più un metodo ammesso ma resta leggibile nelle voci storiche. | 400 per testo vuoto o troppo lungo, 404 fuori ambito, 409 per soggiorno non attivo. Il registro scrive `guest_messaged` con i canali, non il testo. |
| Codice di accesso | Con `sendAccessCode` il codice parte per email, chat del portale o WhatsApp. Senza canali l’esito è `no_channel` e `POST .../access-code/reveal` mostra il codice con `Cache-Control: no-store`. `POST .../access-code/send` lo rimanda. | Solo dopo un’ultima decisione `Accept`, nel rispetto di sospensioni e codice impostato. Ogni invio o visualizzazione entra nel registro. |
| Registro | `IdentityVerificationRegisterEntries` è una catena per organizzazione: `EntryHash` è lo SHA-256 di hash precedente, sequenza, organizzazione, prenotazione, immobile, azione, metodo, autore, istante in microsecondi e SHA-256 del contenuto cifrato (`Casazen.IdentityVerificationRegister`). La scrittura usa il blocco advisory `70_501`. `GET /api/verification/register` ricalcola la catena; `GET .../register/export.csv` esporta fino a 10.000 voci con l’esito dell’integrità. | `chain.intact`, `firstBrokenSequence`, `payloadIntact` per voce. Le approvazioni automatiche entrano come `auto_approved`. |

**Demo.** Fuori produzione, `POST /api/admin/demo/orgs/{orgId}/verification` (solo staff) crea sul prossimo soggiorno attivo di un ospite `@example.com`, fuori dalla Svizzera e senza check-in, una verifica da validare con documento e selfie di prova conservati come foto del check-in online. Restituisce `created`, `no_stay` o `photos_off` (banco spento); le righe sono marcate `TestDataMarkers` con origine `verification`.

La conservazione legale del registro e il trattamento del selfie come dato biometrico restano da confermare con il legale, insieme al [questionario](questionario-avvocato.md). Il registro conserva le impronte delle foto, non le immagini.

[Banco](../Casazen.Web/Identity/Controllers/VerificationController.Workbench.cs) · [Servizio](../Casazen.Infrastructure/Identity/Services/IdentityOperatorWorkbench.cs) · [Registro](../Casazen.Infrastructure/Identity/Services/IdentityVerificationRegister.cs) · [Consegna del codice](../Casazen.Infrastructure/CheckIn/Services/VerifiedAccessCodeDelivery.cs) · [Foto](../Casazen.Infrastructure/Identity/IdentityReviewEvidenceStore.cs) · [Pagina web](https://github.com/casazen/frontend/blob/develop/src/features/verification/workbench/verification-workbench-page.tsx)

### Mandati Agency e provvigioni per quota

Con `OwnerMandateRepresentation` attivo, gli amministratori dell’agenzia con accesso al profilo finanziario selezionano il proprietario in **Impostazioni → Mandati e rappresentanza**. Le impostazioni di piattaforma restano separate. La lettura del PDF restituisce il campo opzionale `clause`. Per lo stato `suggested` il server ricava dal testo la formula esplicita in italiano o inglese e la pagina, numerata da 1. Accetta la classificazione solo se concorda con quella del modello. Il modulo richiede conferma per mantenere il suggerimento. In caso di formula assente, ambigua, discordante o lettura indisponibile (`missing`, `ambiguous`, `conflict`, `unavailable`) l’utente può scegliere manualmente o lasciare «Da verificare». La lettura non salva dati. Solo il salvataggio della versione registra la scelta, senza effetti automatici su fatture o ritenute.

**Mandati per quota.** In Impostazioni, l’agenzia può scegliere il mandato generale oppure un immobile con quota e periodo. `GET /api/owners/{ownerId}/mandates/ownerships` restituisce le quote accessibili. La creazione di una versione specifica usa `ownershipId`, un PDF o il riferimento al documento firmato e una scadenza facoltativa `validTo` inclusiva. La presenza del documento non certifica la firma. La versione successiva chiude solo la precedente dello stesso ambito. L’operazione massiva non accetta un ambito specifico. L’importazione conserva i giorni civili italiani, compreso l’ultimo giorno importato. I periodi storici che terminano alla mezzanotte UTC mantengono l’estremo finale esclusivo.

**Calcolo della provvigione.** Per ciascuna quota si applicano in ordine il mandato specifico documentato e valido, la regola di liquidazione applicabile al canale e, in assenza della regola, il mandato in vigore. Un’aliquota contrattuale dello 0% è valida. La ripartizione delle commissioni del portale rimane quella della regola. Se la regola esclude le provvigioni dalla base della ritenuta, si sottrae il compenso effettivo della quota. La registrazione conserva il riferimento alla versione specifica e il trattamento IVA dei compensi e degli addebiti contrattuali. La fattura può così distinguere importi netti e lordi. I periodi chiusi restano immutati.

### Fatturazione della piattaforma e invio allo SdI

**Abbonamenti e incassi.** La coda automatica accetta un evento `invoice.paid` solo se il totale è positivo, il residuo è zero e i pagamenti Stripe in stato `paid` con Charge o PaymentIntent coprono l’intero documento. Un saldo mediante crediti, un importo sotto soglia riportato al periodo successivo o un pagamento esterno richiedono riconciliazione separata. Il controllo si applica ai nuovi eventi. Per lo storico verificare il riferimento Stripe e la modalità test o live prima di correggere i dati. Le note di credito, le commissioni e i documenti manuali hanno flussi separati.

**Accessi.** In Utenti, Host e Agency descrivono il workspace principale. Proprietario e Admin derivano dai ruoli del workspace, Super admin riguarda la piattaforma. Un account può anche essere Fornitore. Il filtro dei ruoli opera prima della paginazione. La cancellazione del proprietario di un workspace con abbonamento Stripe attivo, in prova o in ritardo viene bloccata prima della chiamata ad Auth0. Un abbonamento attivo senza membri richiede una verifica dei collegamenti agli account. Il numero di membri non misura gli accessi effettuati.

**Ambito.** Il super admin di CasaZen usa **Console staff → Fatturazione e SdI** per le fatture di CasaZen ai clienti e ai fornitori. Il canale dedicato è [Openapi Invoice Italia](https://console.openapi.com/oas/it/invoice.openapi.json), versione di riferimento 1.9.1. I documenti emessi dai workspace per conto proprio mantengono configurazioni, permessi, credenziali e consumi distinti.

**Impostazioni → Fatturazione CasaZen.** Inserire l’identità fiscale di CasaZen, la sede italiana, il regime, la serie, l’ultimo numero già usato e le regole IVA delle commissioni. Salvare il token dedicato e verificare la connessione. Il server conserva il token cifrato. Dopo il salvataggio il pannello ne segnala la presenza. Se l’azienda è assente o il servizio di emissione è spento, controllare le condizioni di Openapi e confermare l’attivazione per la partita IVA corretta. Ripetere il test prima di abilitare l’invio. In dev si usa il dominio di prova. La configurazione dell’ambiente e le autorizzazioni della chiave devono coincidere.

**Flusso di emissione.** Per un abbonamento già pagato, verificare che la fattura non sia stata emessa con un altro gestionale. In quel caso registrare il riferimento esterno. Altrimenti usare la riga esistente e verificare i dati recuperati da Stripe e dal workspace. Per le commissioni partire dalla chiusura del mese. Per prestazioni aggiuntive creare una fattura libera e scegliere il workspace. Ogni bozza mantiene il riferimento di origine. Completare il destinatario, le righe, l’IVA, la natura e l’eventuale bollo. Una verifica IVA richiede una motivazione e la coerenza con l’incasso. I casi OSS non supportati restano bloccati.

**Conferma.** Controllare l’anteprima e il riepilogo, salvare e confermare la revisione corrente. Il numero fiscale è distinto dal riferimento Stripe. Solo la conferma consente di assegnare numero e data, produrre l’XML definitivo e autorizzare il processo di trasmissione. Le bozze restano preparabili anche senza credenziali. Il canale spento blocca le nuove trasmissioni. Gli esiti delle pratiche già inviate restano consultabili.

**Openapi e recupero.** Le API amministrative sono sotto `/api/admin/platform-issuance`. I controlli di accesso richiedono il ruolo amministrativo della piattaforma. La verifica dell’impresa usa `IT-configurations`. Il processo periodico convalida il documento, lo affida a `IT-invoices` e interroga Openapi per conoscerne l’esito. Dopo un timeout con esito incerto cerca la trasmissione per partita IVA, numero e data. Una corrispondenza ambigua richiede controllo. Non ripetere l’invio alla cieca.

**Rettifiche e archivio.** Distinguere presa in carico, consegna, impossibilità di recapito e scarto. Per uno scarto correggere la pratica e approvare una nuova revisione dello stesso documento. Per un documento emesso valutare una nota di credito TD04 collegata. Per il mancato recapito seguire la procedura di avviso al destinatario. Il registro consente di recuperare XML e resoconto dell’esito. Il resoconto JSON del provider non costituisce una ricevuta SdI firmata.

**Conservazione delle fatture CasaZen.** L’invio fiscale resta su Invoice Italia. La modalità Openapi usa l’[API SDI](https://console.openapi.com/oas/it/sdi.openapi.json) con lo stesso token cifrato di CasaZen e permessi SDI specifici. Verificare la partita IVA con `GET /business_registry_configurations/{fiscal_id}`. Dopo la conferma esplicita dei costi, impostare `apply_legal_storage` a `true` con `PATCH` sulla configurazione esistente o `POST /business_registry_configurations` se manca. Scegliere un servizio esterno già attivo non disdice Openapi.

**Deposito e verifica.** Per una fattura emessa, anche in caso di mancato recapito, il super admin conferma il costo dell’importazione. `POST /customer_invoice_imports_legal_storage` deposita l’XML originale con `invoice_file_name` e `sdi_id` senza ritrasmetterlo allo SdI. Con `GET /invoices/{uuid}` il server confronta emittente, nome del file e identificativo SdI. Conferma la conservazione solo se `preserved_document` riporta `status` uguale a `stored`, l’identificativo `preserved_object_id` e la data della ricevuta `receipt_received_at`. Se l’esito è incerto, verificare la pratica senza ripetere automaticamente l’importazione.

**Collaudo.** La sandbox non ha valore fiscale. Usare dati fittizi e una numerazione separata per provare conferma ripetuta, scarto, correzione, recupero, nota di credito e deposito. Prima dell’uso reale verificare con l’amministrazione anagrafiche, serie, calendario, IVA e arretrati. Validare il servizio di conservazione sul contratto effettivo, compresi gli esiti e la disponibilità delle ricevute.

[API di emissione](../Casazen.Web/Fiscal/Controllers/PlatformIssuanceController.cs) · [Impostazioni](../Casazen.Web/Fiscal/Controllers/PlatformBillingSettingsController.cs) · [Invio Openapi](../Casazen.Infrastructure/Fiscal/External/Sdi/OpenapiSdiClient.cs) · [Conservazione Openapi](../Casazen.Infrastructure/Fiscal/External/Sdi/OpenapiStorageClient.cs)

### Origine della richiesta di pulizie

Il 16 dicembre 2026 il contratto di lettura per il gestore in Affitti brevi aggiunge `createdByCleaningRoutine` alla lista e al dettaglio di `/api/service-requests`. Il valore è vero solo se `StayCleanings` collega la richiesta alla stessa organizzazione, prenotazione e immobile. Lo stato della richiesta indica se il fornitore ha accettato. L’origine rimane valida anche se il gestore disattiva la routine.

### Accesso delegato al portale fornitore

Dal 17 dicembre 2026 l’amministratore di un’agenzia può lavorare nel portale di un proprio fornitore di fiducia, per suo conto. Il flag `Features:SupplierDelegatedAccess` è disattivato nella configurazione di base. Con il flag spento `PUT /api/trusted-suppliers/{id}/delegated-access` risponde 404, un invito non può chiedere la delega e l’intestazione di delega viene rifiutata.

| Contratto | Effetto |
|---|---|
| `POST /api/trusted-suppliers/invite` con `delegatedAccess: true` | L’invito registra la richiesta. La relazione creata all’accettazione nasce con la delega attiva. |
| `PUT /api/trusted-suppliers/{id}/delegated-access` con `{ "enabled": bool }` | Attiva o disattiva la delega su tutte le relazioni attive della coppia agenzia–fornitore. Policy `TrustedSupplierManage`. 404 `trusted_supplier_not_found`. |
| `GET /api/trusted-suppliers` | Ogni voce espone `delegatedAccessEnabled`. |
| Intestazione `X-Casazen-Delegated-Supplier: {supplierOrgId}` sulle rotte fornitore | La policy `RequireSupplier` accetta la richiesta solo su una rotta marcata `[SupplierDelegable]`. Il chiamante deve superare `TrustedSupplierManage` sulla propria agenzia, che deve avere una relazione attiva con la delega. Ogni altra rotta fornitore risponde 403, anche a un fornitore. |

**Perimetro.** Le rotte delegabili sono il catalogo servizi (`/api/supplier/services`), l’agenda (`/api/supplier/availability/*`, `/api/supplier/calendar`, `/calendar/conflicts`, `/preview/slots`) e la disponibilità giornaliera (`/api/supplier/availability`). Sono delegabili anche la lista e il dettaglio delle richieste (`/api/supplier/inbox`, `/inbox/{id}`), l’accettazione multipla (`/inbox/accept`) e `POST /api/service-requests/{id}/take`. L’elenco è fissato dal test `SupplierDelegableRoutesArchitectureTests`: aggiungere una rotta allarga ciò che un’agenzia vede di un’altra impresa e richiede una decisione esplicita. Profilo, impostazioni, guadagni, clienti, fatturazione, pagamenti, piano, AI, sito vetrina e collegamenti del calendario restano riservati al fornitore.

**Riservatezza.** In delega la lista richieste mostra solo le richieste dell’agenzia, perché `clientId` è forzato all’organizzazione dell’agenzia. Il dettaglio di un’altra richiesta risponde 404. Il calendario mantiene gli impegni degli altri clienti come blocchi orari senza `clientLabel` e `comune`. Le etichette di assenze e blocchi sono sempre nascoste. Per una richiesta che non viene dall’agenzia, l’accettazione multipla risponde `supplier_delegation_not_agency_request` e `take` risponde 403 con lo stesso codice.

**Tracciamento.** Ogni richiesta delegata accettata scrive nel log applicativo utente, agenzia, fornitore, metodo e percorso. I rifiuti scrivono un avviso. Le modifiche della delega scrivono utente, agenzia e fornitore. Il catalogo delle attività dell’organizzazione non ha ancora un evento dedicato: per aggiungerlo serve una decisione di prodotto, perché il catalogo è chiuso.

**Webapp.** Con il flag pubblico `supplierDelegatedAccess` attivo, la pagina Fornitori di fiducia mostra l’opzione nell’invito e in Modifica. Mostra anche il pulsante «Apri portale fornitore» quando la delega è attiva. Il portale delegato vive in `/app/short-rent/trusted-suppliers/{id}/portal/` (`services`, `availability`, `requests`), riservato agli amministratori dell’agenzia. La webapp aggiunge l’intestazione solo alle chiamate `/supplier/*` e a `take`. Svuota la cache dei dati fornitore all’ingresso e all’uscita, e non legge i collegamenti del calendario né gli eventi da confermare.

**Da confermare.** Il fornitore non riceve una notifica quando la delega viene attivata e dal proprio portale non può revocarla. Prima dell’attivazione in produzione verificare con il consulente legale informativa e base contrattuale verso i fornitori.

[Delega](../Casazen.Infrastructure/Suppliers/Services/SupplierDelegationService.cs) · [Contesto della richiesta](../Casazen.Web/Suppliers/Support/SupplierDelegationContext.cs) · [Policy](../Casazen.Web/Authorization/SupplierAccessAuthorizationHandler.cs) · [Viste redatte](../Casazen.Web/Suppliers/Mapping/SupplierDelegatedViews.cs) · [Test delle rotte](../Casazen.Tests/Unit/Architecture/SupplierDelegableRoutesArchitectureTests.cs)

### Sito vetrina e Booking Engine fornitori

**API presenti.** La pagina pubblica usa lo slug del fornitore. Il flag `Features:SupplierShowcaseBooking`, disattivato nella configurazione di base, governa la superficie di prenotazione. Il flag operativo va separato dalle autorizzazioni commerciali per organizzazione.

| Contratto | Effetto |
|---|---|
| `GET /api/public/suppliers/{slug}` | Profilo pubblico e contenuti della vetrina secondo configurazione. |
| `GET .../{slug}/services` e `GET .../{slug}/slots` | Servizi pubblicati e disponibilità. Riverificare lo slot al momento della richiesta. |
| `POST .../{slug}/bookings` o `.../{slug}/inquiries` | Crea una prenotazione temporanea o una richiesta. HTTP 201 e successivo POST sul percorso relativo `{id}/confirm-email`. |
| `POST /api/public/supplier-bookings/` con suffisso `lookup`, `cancel`, `reschedule` o `quote/accept` | Operazioni successive con credenziali della pratica e controlli di stato. |

**Contratto da completare prima della vendita.** Con Free consentire personalizzazione del profilo, caricamento della galleria, creazione, modifica, pubblicazione e vendita dei servizi. Verificare che lettura del profilo e del catalogo, POST su `inquiries` e conferma email funzionino senza abbonamento anche dopo downgrade. Riservare il controllo del piano per questi canali alla pubblicazione del sito autonomo e alle nuove prenotazioni tramite Booking Engine. Smart, Business e Pro devono abilitare sia il sito sia il widget incorporabile nel dominio del fornitore. Entrambi usano gli stessi servizi, disponibilità e identificativi di prenotazione. Verificare domini autorizzati, compatibilità mobile, conferma email, pagamenti, gestione degli errori e ritorno al sito ospitato se il browser impedisce l’incorporamento. Il widget esterno e le abilitazioni commerciali richiedono collaudo dedicato.

**Attribuzione e fatturazione.** Conservare lato server origine dell’ordine e condizioni applicate alla creazione. Verificare zero commissioni CasaZen sui canali diretti, incluse le richieste dal profilo Free, mantenere le regole del marketplace per gli ordini da esso generati ed evitare doppi addebiti dopo retry. Il contesto `Showcase` identifica un pagatore privato. Verificare anche la commissione effettiva nella sessione Stripe e nel ledger. Controllare le quote SDI di 20 e 50 documenti e la gestione delle pratiche aperte dopo downgrade.

**AI fornitori.** Prevedere un diritto di accesso indipendente dal piano, acquistabile da Smart, con saldo per organizzazione e ricariche. Limitare il contesto ai servizi e alle richieste autorizzate. L’output è una bozza da approvare. Provare isolamento fra fornitori, consumo concorrente, credito esaurito, disattivazione e continuità del Booking Engine durante indisponibilità AI.

[Profilo e slot](../Casazen.Web/Suppliers/Controllers/PublicSupplierController.cs) · [Prenotazione](../Casazen.Web/Suppliers/Controllers/PublicSupplierBookingController.cs) · [Preventivo](../Casazen.Web/Suppliers/Controllers/PublicSupplierInquiryController.cs) · [Gestione pratica](../Casazen.Web/Suppliers/Controllers/PublicSupplierBookingManagementController.cs) · [Pagamenti](../Casazen.Infrastructure/SupplierPayments/Services/SupplierPaymentService.cs) · [Test di integrazione](../Casazen.Tests/Integration/Suppliers/PublicSupplierBookingIntegrationTests.cs)

### Openapi per Host, property manager e fornitori

**Configurazione.** In Impostazioni staff, Servizio fatturazione elettronica gestisce un account dedicato ai workspace. Le API sotto `/api/admin/workspace-sdi` espongono configurazione, test della connessione, indicatori mensili, emittenti e revoca. Il token è cifrato, separato da quello di CasaZen e visibile in lettura solo come indicatore di presenza. `GET /IT-configurations` verifica il collegamento senza creare imprese. Una rotazione richiede un nuovo controllo e la verifica di ogni emittente. In dev si usa soltanto la sandbox. Prima di abilitare il servizio reale definire il contratto per conto terzi, la verifica delle autorizzazioni e il servizio di conservazione esterna.

**Acquisto.** Con scelta del canale attiva, `/api/billing/sdi-module` e `/api/supplier/billing/sdi-module` espongono il preventivo per profilo. Il checkout usa un abbonamento mensile a quantità uno per partita IVA e, per la ricarica, un acquisto singolo. Controlla valuta, prezzo, periodicità, tipo IVA, ambiente, cliente e revisione del preventivo. Il webhook Stripe verifica la sessione e aggiorna l’ordine dedicato. Il ritorno alla pagina del cliente non concede accesso. Rimangono validi gli abbonamenti storici idonei del profilo principale.

**Piani e prezzi.** In Impostazioni si configurano tre prezzi Stripe mensili distinti per Host e PM, Business fornitori e Pro fornitori. Il quarto prezzo è una ricarica una tantum. Tutti i prezzi sono in EUR, IVA esclusa. In dev gli ID devono appartenere al catalogo Stripe di test. Per un nuovo abbonamento fornitore il preventivo espone `plans` e la conferma richiede `plan` uguale a `business` o `pro`. Il server salva il piano, il prezzo e la quota confermati. I limiti iniziali sono 20 e 50 documenti al mese. Free e Smart permettono di esportare gli XML disponibili. La configurazione di un canone SdI per Host e PM non abilita la vendita ai fornitori.

**Attivazione.** La verifica dell’identità usa il profilo dell’organizzazione autenticata o del fornitore collegato. Gli endpoint `/api/fiscal/openapi` e `/api/supplier/fiscal/openapi` espongono stato, disponibilità e quantità residue. I comandi `activate` e `revoke` agiscono sul singolo profilo. Ogni registrazione è vincolata al workspace, alla partita IVA, alla versione delle credenziali, alla delega e all’ambiente. L’attivazione per un proprietario gestito richiede una conferma distinta. L’intermediario non riceve richieste di abilitazione dal semplice acquisto.

**Documenti.** Il pannello fornitore richiede un modulo attivo. I documenti disponibili per le prestazioni e le fatture libere rimangono esportabili in XML. La compilazione di una fattura libera, la conferma, la correzione e la nota di credito passano dalle API `/api/supplier/invoicing/documents`. Per Host e PM il canale proprio mantiene l’esportazione. Il super admin non approva i documenti dei clienti dal registro di CasaZen.

**Trasmissione e riconciliazione.** Il provider salva in una transazione indipendente la prenotazione del credito e l’impronta del documento. Prima dell’invio controlla profilo, autorizzazioni, ambiente e quota. Dopo un’interruzione cerca l’operazione e confronta l’XML prima di associare l’identificativo. Se la risposta resta ambigua, il documento resta in verifica senza un secondo invio automatico. Gli esiti delle precedenti trasmissioni restano sul canale originario. Il conteggio mensile segue il calendario italiano. Una trasmissione incerta occupa un credito. Le ricariche confermate valgono per la partita IVA e il mese di acquisto. Il costo esposto è una stima delle operazioni registrate e della quota annua ripartita sui mesi. Il margine esclude commissioni Stripe, fatturazione storica e costi non registrati. La ricezione delle fatture passive e il deposito automatico a norma richiedono integrazioni ulteriori.

**Prova di rilascio.** Usare almeno due organizzazioni e un profilo gestito. Verificare che un cliente senza modulo possa esportare XML ma non emettere dal pannello. Provare pagamento confermato, annullato e duplicato, esaurimento della quota, ricarica, revoca, esito incerto e riapertura dello stesso documento. Verificare che il numero di appartamenti non aumenti il canone SdI e che la partita IVA di CasaZen resti separata.

[Servizio](../Casazen.Web/Fiscal/Controllers/WorkspaceSdiController.cs) · [Checkout](../Casazen.Web/Fiscal/Controllers/WorkspaceSdiModuleController.cs) · [Invio](../Casazen.Infrastructure/Fiscal/External/Sdi/WorkspaceSdiProvider.cs) · [Documenti fornitore](../Casazen.Web/Suppliers/Controllers/SupplierInvoiceDocumentsController.cs)

### Routine AI e adapter generativi

Il [controllo del credito](../Casazen.Infrastructure/Billing/Services/OrgAiCreditBudgetGuard.cs) applica la quota mensile del workspace. Le [bozze](../Casazen.Web/Assistant/Controllers/AssistantDraftsController.cs) automatiche e su richiesta consumano credito anche per la classificazione. Per i thread OTA serve anche il permesso del canale di origine. Alla scadenza mensile decade il credito residuo, comprese le ricariche.

### Assistente dei messaggi: fonti e invio automatico

**Fonti.** L’assistente risponde con i fatti dell’annuncio, le risposte dell’host e, con `Features:AssistantHouseGuideKnowledge`, la guida della casa dell’immobile. Il [costruttore dei fatti della guida](../Casazen.Core/Assistant/HouseGuideKnowledgeBuilder.cs) legge orari e istruzioni di arrivo e partenza, parcheggio, la casa, contatti, consigli sulla zona e sezioni personalizzate nella lingua della conversazione. Non legge mai le sezioni riservate (accesso e Wi-Fi). Il prompt indica la fonte di ogni fatto (`listing`, `house guide`, `host note`). Con il flag spento la guida resta esclusa e `GET /api/assistant/properties/{propertyId}/knowledge` non restituisce `guideFacts` e `conflicts`.

**Fonti discordanti.** Le [regole deterministiche](../Casazen.Core/Assistant/KnowledgeConflicts.cs) confrontano l’orario di check-in, l’orario di check-out e il costo del parcheggio tra annuncio e guida. Ogni discordanza ha un codice stabile (`check_in_time`, `check_out_time`, `parking_cost`), i due valori e, per gli orari, le due proposte di correzione. `POST /api/assistant/properties/{propertyId}/knowledge/conflicts/{code}/resolve` con `keep` uguale a `Listing` riscrive l’orario nella guida, con `Guide` aggiorna l’annuncio tramite il servizio degli immobili. Richiede `PropertyWrite` sull’immobile e il flag. La riscrittura della guida è condizionata al contenuto letto, così un salvataggio concorrente dall’editor prevale. La risposta restituisce le discordanze rimaste. Una discordanza senza proposta risponde 422 `assistant_conflict_not_resolvable`, una già risolta 404 `assistant_conflict_not_found`. Quando il modello segnala fatti in contrasto (`conflictingFacts`) o la situazione tocca un argomento con discordanza nota, la bozza non sceglie un valore, chiede conferma all’host e l’esito espone `sourcesConflict`.

**Invio automatico.** Con `Features:AssistantAutoSend` il [gate a soglia](../Casazen.Infrastructure/Assistant/Services/ThresholdAutoSendGate.cs) applica le [regole di invio](../Casazen.Core/Assistant/AutoSendRules.cs) ai messaggi in arrivo. Le regole dell’organizzazione hanno `autoSend` (spento di default) e la soglia `confidenceThreshold` (0,50–0,99, default 0,85). Ogni immobile può attivare o spegnere l’invio e fissare una propria soglia. Il messaggio parte senza intervento solo se l’assistente e l’invio sono attivi e l’affidabilità è uguale o superiore alla soglia. Restano bozze da approvare le situazioni sensibili, quelle in modalità Escalate, i messaggi urgenti, quelli fuori dalla fascia oraria dell’immobile, le regole violate e le fonti discordanti. Il registro delle decisioni conserva i codici dei motivi (`auto_send_off`, `confidence_below_threshold`, `sensitive_category`, `situation_not_automatic`, `urgent_message`, `outside_hours`, `rules_broken`, `sources_conflict`). Con il flag spento il gate risponde `auto_send_not_enabled` e l’assistente prepara solo bozze. La migrazione `AddAssistantAutoSend` aggiunge le colonne `AutoSend` a `OrgAssistantRules` e `PropertyAssistantSettings`.

**Webapp.** La guida della casa si modifica in Impostazioni › Immobili e unità › Guida della casa (`/app/short-rent/settings/house-guide?propertyId=`). Il Portale ospiti non mostra più il passo della guida e rimanda alla pagina dell’immobile finché la guida non è completa. I vecchi collegamenti con `step=guide` vengono reindirizzati. Le impostazioni dell’assistente mostrano interruttore e soglia in percentuale con il flag pubblico `assistantAutoSend`. Con `assistantHouseGuideKnowledge` la scheda dell’immobile mostra i fatti della guida e le fonti discordanti con le due scelte.

`POST /api/routines/{id}/simulate` esegue la simulazione. `GET /api/routines/{id}/executions` restituisce le esecuzioni. Il runtime seleziona routine attive per evento e workspace, applica condizioni di esecuzione e gate del modulo AI. In modalità agente il planner riceve un insieme finito di azioni candidate. Gli indici restituiti dal modello sono validati prima di eseguire le azioni configurate. Un ritardo usa un job di ripresa e la traccia dell’esecuzione. Le bozze, i suggerimenti tariffari e gli altri generatori usano contratti distinti.

Il percorso di lancio prevede OpenRouter Business con routing regionale europeo e Mistral Small 4 come candidato. Verificare modello effettivo, provider, perimetro SEE, fallback, DPA e retention prima del traffico reale. Configurare prove ripetibili per rubriche, bozze, lingue e routine, con errori critici pari a zero. OCR e biometria del pilota restano locali. Dati da inviare, eventi autorizzati e quote di modulo vanno verificati prima di attivare un nuovo consumer. [API](../Casazen.Web/Routines/Controllers/RoutinesController.cs) · [Planner](../Casazen.Infrastructure/Routines/Services/RoutineAgentPlanner.cs) · [Runtime](../Casazen.Infrastructure/Routines/Services/RoutineService.cs) · [Ripresa](../Casazen.Infrastructure/Routines/Jobs/RoutineDelayJob.cs)

## 5. Infrastruttura e ambienti

| Strato | Configurazione e vincoli |
|---|---|
| Vercel | Build Vite, output `dist`, prerender e routing dei siti. Separare env di preview e produzione. Usare il piano commerciale al go-live. |
| Railway | Container ASP.NET Core multistage dalla SDK .NET 10 all’immagine runtime, porta 8080 nel Dockerfile. Lo stesso processo esegue API e worker. Endpoint del backend e callback devono corrispondere all’ambiente. |
| Egress OTA | IP fisso in uscita richiesto alla firma per il servizio backend che effettua le chiamate Octorate. Verificare allowlist e connettività dalla runtime Railway. |
| PostgreSQL e Hangfire | Connessione EF/Npgsql, schema dati per ambiente secondo configurazione e schema coda dedicato. Fuori da Development e Testing la connessione mancante blocca lo startup. Il pooler transazionale è incompatibile con gli assunti di lock e Hangfire applicati dalla configurazione. Il numero di worker e le connessioni devono rientrare nel budget del pool. |
| Storage e chiavi | Storage file e Data Protection hanno configurazioni proprie. Separare credenziali per ambiente, verificare continuità del key ring e accessibilità degli oggetti dopo ripristino. Le immagini d’identità e le prove hanno processi di eliminazione distinti. |
| Identità e comunicazioni | Auth0 per accesso, Resend per invio email configurato, Expo per push dove abilitato. Ambiente, domini, callback e credenziali dei provider vanno validati prima del traffico. |

[Dockerfile](../Dockerfile) · [Connessioni DB](../Casazen.Web/Platform/Configuration/DatabaseConnectionSettings.cs) · [Hangfire](../Casazen.Web/Platform/DependencyInjection/HangfireServiceCollectionExtensions.cs) · [Data Protection](../Casazen.Web/Platform/DependencyInjection/DataProtectionExtensions.cs) · [Storage](../Casazen.Web/Platform/DependencyInjection/StorageExtensions.cs) · [Eliminazione documenti](../Casazen.Infrastructure/Legal/Jobs/GuestDocumentPurgeJob.cs) · [Retention identità](../Casazen.Infrastructure/Identity/Jobs/IdentityEvidencePurgeJob.cs)

### Contratto di configurazione

| Gruppo | Chiavi di riferimento | Controllo prima del rilascio |
|---|---|---|
| Persistenza | `ConnectionStrings__DefaultConnection`, `Hangfire__Schema` | L’API e il worker raggiungono il database e usano lo schema previsto. In readiness controllare anche la disponibilità di connessioni. |
| Identità e provider | `Auth0__Domain`, `Auth0__Audience`, `Stripe__SecretKey`, sezioni `Storage` e `Octorate` | Allineare audience e credenziali agli endpoint dell’ambiente. Verificare che ogni provider lavori con il tenant e la modalità attesi. |
| Attivazione | `Features__<Nome>` e configurazione commerciale del workspace | Verificare feature flag, entitlement, configurazione dei connettori e quote come controlli distinti. |
| Vendita Base | `Features:Base31Checkout`, `Billing:Base31:Prices` | Vendita disattivata per impostazione iniziale. Distinguere prezzi mensili e ricariche una tantum in euro, IVA esclusa. Impostare `Billing:Base31:PricesIncludeVat` a `false` per mantenere separata la regola IVA dei prezzi storici. Se il valore manca si eredita `Billing:PricesIncludeVat`. |
| Moduli Base | `Features:AiTokenCredit`, `Features:SdiSubmission`, `Features:SdiQuota31` | Verificare il credito AI. La quota SDI a quantità è alternativa al checkout per emittente. Per il percorso a quantità controllare anche `Sdi:Quota:IndexKey`, credenziali e segreto del webhook del provider. |

Gli esempi versionati descrivono i nomi delle chiavi. Le credenziali reali risiedono nelle variabili protette degli ambienti. La configurazione frontend esposta a client contiene soltanto informazioni pubblicabili. [Configurazione base](../Casazen.Web/appsettings.json) · [Configurazione locale di esempio](../Casazen.Web/appsettings.Development.example.json) · [Feature flag](../Casazen.Core/Features/FeatureFlags.cs)

## 6. Deploy, osservabilità e recupero

La CI esegue build Release, controlli formato, test a shard in PostgreSQL e Golden Journey. Il workflow Railway parte dall’evento di deploy riuscito del provider e verifica che la revisione attesa sia pronta. La liveness misura il processo. La readiness verifica dipendenze, può restituire uno stato degradato per configurazioni esterne mancanti e fallisce quando database o Hangfire sono indisponibili secondo i controlli implementati.

**Diagnosi su richiesta.** `POST /api/admin/health/{name}/guidance` richiede la policy `AdminOnly` e la funzione `StaffConsole`, con un limite di frequenza. Il browser indica il controllo senza inviare prompt. Il server ripete solo la verifica richiesta e consulta il provider IA configurato solo se lo stato resta `degraded` o `unhealthy`. Seleziona le possibili cause da un elenco predefinito ed esclude log, messaggi grezzi e segreti. La generazione usa il budget IA della piattaforma. Gli aggiornamenti automatici non attivano l’IA.

| Evento | Sequenza di triage |
|---|---|
| Deploy senza readiness | Controllare revisione, env, connessione DB, migrazioni, stato Hangfire e configurazioni segnalate dal health check. |
| Ritardo webhook o coda | Correlare evento provider, origine, job e record applicativo. Verificare backlog, tentativi e dead letter. Per il replay provare idempotenza e perimetro. |
| Divergenza prenotazione o incasso | Confrontare ID esterni, account, valuta, stato remoto e ledger. Ripristinare la riconciliazione con operazioni tracciate. |
| Connettore OTA o SDI in anomalia | Verificare mapping, autorizzazione e ultimo esito esterno. Isolare i record sospetti prima di tentare un nuovo invio. |
| Perdita o ripristino di un ambiente | Validare backup di database e file, chiavi Data Protection, migrazioni compatibili, credenziali e callback. Verificare conteggi e operazioni pendenti prima di riattivare le code. |

Prima di ampliare il traffico occorrono evidenze di isolamento tenant, flussi principali e casi di errore, restore provato e configurazioni di produzione verificate. Soglie di allarme, obiettivi di ripristino e capacità vanno fissati e misurati sul perimetro attivato. [Health check](../Casazen.Web/Platform/DependencyInjection/HealthCheckExtensions.cs) · [CI/CD](../.github/workflows/ci-cd.yml) · [Golden Journey](../.github/workflows/e2e-golden-journey.yml) · [Verify Railway](../.github/workflows/verify-railway-deploy.yml) · [Test backend](../Casazen.Tests/)

## Appendice · Mappa del codice per area

I numeri preceduti da § rimandano ai capitoli tecnici sopra. Le voci seguenti conservano i riferimenti per area usati nei sorgenti.

### 1. Architettura e responsabilità

Segui una prenotazione dal [controller](../Casazen.Web/Bookings/Controllers/BookingController.cs) al [contratto](../Casazen.Core/Bookings/Contracts/IBookingService.cs) e al [servizio](../Casazen.Infrastructure/Bookings/Services/BookingService.cs). Il [registro delle aree](../AGENTS.md) definisce i percorsi condivisi dai quattro progetti.

### 2. Workspace, identità e onboarding

Per ricostruire i permessi di un utente, verifica la risoluzione del workspace e poi il [perimetro sugli immobili](../Casazen.Infrastructure/Organizations/Services/OrgPropertyAccessService.cs). Le tappe di attivazione sono in [Onboarding](../Casazen.Web/Onboarding/Controllers/OnboardingController.cs).

### 3. Immobili, PMS e calendario

Properties gestisce la scheda, Bookings il soggiorno e Calendar la disponibilità. Per un evento esterno controlla il [parser iCal](../Casazen.Infrastructure/Calendar/Services/ICal/ICalFeedParser.cs) e il risultato dell’importazione.

### 4. Booking Engine e siti pubblici

Il [controller pubblico](../Casazen.Web/Bookings/Controllers/PublicBookingsController.cs) riceve le prenotazioni dirette. Per le differenze tra sito dell’immobile e sito del fornitore consulta i contratti HTTP al §4.

### 5. Channel Manager e OTA

Distingui la [configurazione dei canali](../Casazen.Web/Channels/Controllers/OtaIntegrationsController.cs) dalla sincronizzazione Octorate. Per ricostruire un aggiornamento segui webhook, importazione e propagazione del calendario al §4.

### 6. Revenue Manager e Price Adapter

Il [servizio prezzi](../Casazen.Infrastructure/Pricing/Services/PricingAdapterService.cs) coordina gli aggiornamenti. Verifica separatamente le regole di prezzo e la traduzione della richiesta per ciascun canale.

### 7. Portale ospite, check-in e accesso

GuestPortal gestisce l’accesso dell’ospite, CheckIn la procedura e Identity le verifiche, il banco dell’operatore e il [registro delle verifiche](#banco-di-verifica-dellidentità-e-registro). Per i modelli locali e le licenze consulta la [guida ai modelli](../Casazen.Web/MlModels/README.md).

### 8. Adempimenti, imposta e archivio

Regulatory raccoglie gli adempimenti, TouristTax le regole di imposta e OfficialData i dati di riferimento. Le [istruzioni di aggiornamento](../Casazen.Infrastructure/Data/Seeds/README.md) distinguono i dati incorporati dagli aggiornamenti periodici.

### 9. Pagamenti, fiscalità e abbonamenti

Billing gestisce il piano CasaZen. In Fiscal distingui l’[emissione della piattaforma](../Casazen.Web/Fiscal/Controllers/PlatformIssuanceController.cs) dal [canale del workspace](../Casazen.Web/Fiscal/Controllers/WorkspaceSdiController.cs). Per le condizioni di delega e invio consulta il §4.

### 10. Agency e proprietari

Per riconciliare il saldo del proprietario parti dal [rendiconto](../Casazen.Infrastructure/Owners/Services/OwnerAccountingService.Settlement.cs). I flussi degli incassi Agency sono descritti nel §4 della documentazione di business.

### 11. Affitti lunghi e inquilini

Leases gestisce contratti e canoni. Per verificare la lettura di un attestato energetico usa i [facsimili APE](../Casazen.Tests/Fixtures/ape/README.md) con i test di conformità.

### 12. Marketplace, fornitori e interventi

Segui la richiesta in ServiceRequests e l’addebito nel [servizio pagamenti fornitori](../Casazen.Infrastructure/SupplierPayments/Services/SupplierPaymentService.cs). Le regole dell’offerta sono nel listino.

**Garanzia CasaZen del 10%.** La percentuale viene dalla configurazione `SupplierPayments__CommissionPercent` (10, confermata dal product owner il 2026-12-18; il codice non ha un valore predefinito e l’avvio fallisce se manca o supera il 50%). [`SupplierCommission.SurchargeCents`](../Casazen.Core/SupplierPayments/SupplierCommission.cs) la calcola sul prezzo del fornitore, arrotondando il mezzo centesimo per eccesso, e la aggiunge al totale come riga «Garanzia CasaZen». Ogni pagamento conserva la percentuale con cui è nato (`ServiceRequestPayment.CommissionPercent`): cambiare la configurazione vale solo per i pagamenti successivi. La richiesta fissa la maggiorazione alla creazione (`HostSurchargePercent`): 0 per un fornitore invitato dal gestore, la percentuale configurata per un fornitore CasaZen e per il cliente privato della vetrina. Con il modello `PlatformHeld` (`SupplierPayments__HeldForHosts`, attivo di default) il PaymentIntent nasce sul conto Stripe di CasaZen senza `application_fee_amount`; al rilascio un `Transfer` con `source_transaction` porta al conto Express del fornitore il solo prezzo, e la garanzia resta sul saldo di CasaZen. Con il modello `DirectCharge` la stessa quota viaggia come `application_fee_amount`. Lato Stripe servono solo Connect e la capacità `transfers` sui conti dei fornitori: nessun prezzo o regola di commissione va creato nel dashboard. Una contestazione restituisce al massimo il prezzo del fornitore e CasaZen trattiene la garanzia, che torna al pagatore solo se l’intervento non è avvenuto ([`ServiceGuarantee`](../Casazen.Core/SupplierPayments/ServiceGuarantee.cs)). L’IVA sulla garanzia resta aperta (`SupplierPayments__CommissionVatPercent` vuoto, decisione D4 del consulente fiscale). Verificato in test il 2026-12-18: pagamento da 220 € sul conto CasaZen e trasferimento di 200 € al fornitore.

**Prova del lavoro (`Features__ServiceWorkProof`, spento di default).** Con il flag attivo la lista si fissa già alla creazione della richiesta, così il fornitore la legge prima di accettare. `GET /api/service-requests/work-proof?category=` (policy `ServiceRequestWrite`, 404 con il flag spento o una categoria senza lista) restituisce al wizard del gestore `proofKind`, le voci predefinite, le foto minime, `maxExtras` e `maxExtraLength`. Negli affitti lunghi lo stesso modello si legge con `GET /api/long-rent/service-requests/work-proof?category=` (policy `LongRentPropertyWrite`). Con `POST /api/service-requests` e `POST /api/long-rent/service-requests` il gestore può mandare `checklistExtras`: al massimo 8 punti di al massimo 120 caratteri. [`WorkChecklist.NormalizeExtras`](../Casazen.Core/ServiceRequests/WorkChecklist.cs) toglie spazi, vuoti e doppioni e rifiuta i limiti superati con 422 `service_request_checklist_extras_invalid`. I punti del gestore si salvano dopo le voci della categoria con id `host.1`, `host.2`… e il testo in `label`, che i client mostrano al posto della traduzione. Per le richieste create prima del flag il servizio copia in `ServiceRequests.ChecklistJson` la lista della categoria alla presa in carico, all’accettazione automatica o all’avvio. [`WorkProofProfile`](../Casazen.Core/ServiceRequests/WorkProofProfile.cs) assegna a ogni categoria del catalogo un tipo di prova con voci e foto minime: `OnSite` (pulizie, manutenzione, idraulica, elettricista, giardinaggio: 1 foto `Before`, 2 `After`), `Delivery` (lavanderia, biancheria, colazione: 1 `After`), `Handover` (noleggio: 2 `After`), `Event` (eventi: 1 `After`) e `GuestService` (check-in, escursioni: nessuna foto, per non fotografare gli ospiti). Gli identificativi delle voci sono stabili e i client li traducono con `workProof.items.<id>`. Il fornitore spunta una voce con `POST /api/service-requests/{id}/checklist` (`{ "itemId", "done" }`) mentre l’intervento è preso in carico o in corso. Carica le foto con `POST /api/service-requests/{id}/photos?phase=Before|After`: senza `phase` la foto è del lavoro finito, come le foto già esistenti. Il limite sale a 12 foto per intervento, al massimo 6 per caricamento. Per un intervento con lista, [`ServiceRequestCompletion`](../Casazen.Core/ServiceRequests/ServiceRequestCompletion.cs) rifiuta la chiusura con 422 `service_request_checklist_open` se restano voci aperte senza un resoconto di almeno 10 lettere o cifre. La rifiuta con `service_request_before_photos_required` se mancano le foto `Before` del tipo, contate senza filtro di orario perché le foto si caricano solo dopo la presa in carico, e con `service_request_after_photos_required` se mancano le foto `After` caricate dopo l’avvio, o dopo l’inizio programmato se l’avvio manca. Gli interventi senza lista seguono la regola precedente. Il dettaglio del gestore e quello del fornitore espongono `checklist`, `proofKind`, `requiredBeforePhotos`, `requiredAfterPhotos` e la `phase` di ogni foto. Spegnere il flag non toglie la lista agli interventi che l’hanno già. Con `ServiceDisputeEvidence` spento le contestazioni con garanzia restano solo testuali, come da decisione VT-D12; il paragrafo seguente descrive il comportamento con il flag attivo.

**Prove e prima lettura dell’AI nelle contestazioni (`Features__ServiceDisputeEvidence`, `Features__ServiceDisputeAiTriage`, spenti di default).** Il primo flag supera la decisione VT-D12 solo dove è attivo. Il committente indica cosa chiede con `ask` (`redo`, `partial_refund`, `full_refund`) in `POST /api/service-requests/{id}/report-problem` (affitti lunghi: `/api/long-rent/service-requests/{id}/report-problem`). Ciascuna parte allega fino a 3 foto JPEG, PNG o WebP di al massimo 4 MB, finché la contestazione è aperta: `POST …/problem/photos` per il committente e `POST /api/supplier/requests/{id}/dispute/photos` per il fornitore, nel campo multipart `file`. Le foto si leggono con `GET …/photos/{photoId}`, ripulite dai metadati e conservate nel bucket privato sotto `service-disputes/{supplierOrg}/{disputeId}/{payer|supplier}/`. Entrambe le parti vedono le foto di tutte e due, e il committente legge la risposta del fornitore. Una stessa foto inviata due volte dalla stessa parte si conserva una sola volta, riconosciuta dall’impronta SHA-256 del file ripulito. Il fornitore risponde con un tocco usando `{"offer":"redo"}` («torno a sistemare»), senza testo; con il flag spento il testo resta obbligatorio. Il committente accetta o rifiuta l’offerta una sola volta con `POST …/problem/redo-answer` (`{"accept": true|false}`); ripetere la stessa risposta non cambia nulla, una risposta diversa o senza offerta riceve 422 `service_dispute_redo_not_offered`. La risposta compare come `redoAnswer` e `redoAnsweredAt` nelle viste delle parti e dello staff, raggiunge il fornitore per e-mail e push, ed è passata all’AI come `customerAcceptsComeBack`. Gli errori sono 422 `service_dispute_photo_invalid` e `service_dispute_photos_full`, 409 `service_dispute_not_open`, 404 `service_dispute_photo_not_found`. Lo staff legge in `GET /api/admin/service-payment-disputes/{id}` la prova del lavoro con lista, orari, foto (`…/work-photos/{photoId}`) e note, e le foto delle parti. Il filtro `view=to_decide|awaiting_supplier|ai|all` e `GET …/counts` (`toDecide`, `awaitingSupplier`, `ai`, `all`) alimentano le schede della console: «da decidere» contiene solo le contestazioni in attesa di decisione senza una decisione AI in sospeso. Ogni riga riporta anche immobile, tipo e nome del committente (`host` o `private`) e valuta. Le liste degli interventi del gestore (`GET /api/service-requests`, `GET /api/long-rent/service-requests`) e del fornitore (`view=supplier`, `GET /api/supplier/inbox`, `GET /api/supplier/today`) aggiungono a ogni intervento pagato tramite CasaZen `dispute` (`status`, `replyDueAt`, `redoAnswer`, `aiAppliesAt`), letto solo per l’organizzazione del chiamante, per i badge delle liste.

Il cliente privato che ha prenotato dalla vetrina usa gli stessi passi dall’area della propria prenotazione, provando sempre l’identità con codice ed e-mail nel corpo (limite per IP e per indirizzo): `POST /api/public/supplier-bookings/report-problem` accetta `ask`, `…/problem/photos` carica una foto in un modulo multipart (anche dietro `ServiceDisputeEvidence`), `…/problem/photo` e `…/work-photo` restituiscono una foto della contestazione o della prova del lavoro, `…/problem/human-review` e `…/problem/redo-answer` hanno lo stesso effetto delle chiamate del gestore. La vista del pagamento riporta la prova del lavoro senza il resoconto del fornitore e il dettaglio della contestazione con le foto senza URL. Le pagine leggono i tempi da `GET /api/public/service-payment-terms` (pubblico, in cache 5 minuti): validità dell’autorizzazione, finestra di garanzia, risposta del fornitore, revisione AI, obiettivo e chiusura della decisione, in ore dalla configurazione `SupplierPayments`.

Il secondo flag aggiunge una prima lettura con l’AI ([`AiServiceDisputeAssessor`](../Casazen.Infrastructure/SupplierPayments/External/AiServiceDisputeAssessor.cs)) quando la contestazione attende una decisione. Il modello riceve solo testi e fatti: parole delle parti, richiesta, offerta, voci con l’orario di spunta, orari delle foto, note, orari dell’intervento e importo rimborsabile. Non riceve le foto, perché `IAiProvider` ammette solo immagini pubbliche, né dati di pagamento. Le parole delle parti sono indicate come affermazioni da pesare, non come istruzioni. Una risposta illeggibile o un errore del provider non decidono nulla. [`ServiceDisputeAiRules.Hold`](../Casazen.Core/SupplierPayments/ServiceDisputeAiRules.cs) lascia la decisione allo staff, nell’ordine, se il provider non è configurato, la risposta è fuori regola, il fornitore non si è presentato o non ha risposto, il motivo è «altro», la confidenza è sotto la soglia, il rimborso supera il massimo, la decisione automatica è spenta o manca meno di un’ora alla chiusura. Senza un massimo impostato l’AI non rimborsa mai da sola. Altrimenti la decisione si applica dopo `SupplierPayments:DisputeAiReviewHours` (4 ore), mai oltre la chiusura a favore del cliente. Committente e fornitore ricevono e-mail e notifica push; i motivi arrivano in italiano e in inglese (`reasonsEn`) e i testi seguono la lingua dell’organizzazione. Il gestore riceve una push, con il collegamento all’intervento, anche quando il fornitore risponde e quando la contestazione è decisa. Una decisione AI già annunciata si applica anche se nel frattempo il flag viene spento: lo spegnimento ferma solo le nuove letture. Fino ad allora ciascuna parte può chiedere che decida una persona (`POST …/problem/human-review`, `POST /api/supplier/requests/{id}/dispute/human-review`, 409 `service_dispute_review_not_available`): la decisione automatica si ferma, lo staff riceve l’avviso `human_review` e ha `DisputeDecisionTargetHours` (12 ore) per decidere (`reviewDueAt`), come previsto per le decisioni automatiche dall’art. 22 del GDPR. L’altra parte è avvisata per e-mail e push. La chiusura di fine giornata attende quel termine; se nessuno ha deciso, si applica la decisione che l’AI aveva annunciato (attore `system:dispute-close`, `DecidedByAi`), così la richiesta di una persona non costa nulla a chi la fa né premia l’altra parte. La decisione applicata usa la stessa procedura e lo stesso lock di quella dello staff, con attore `system:dispute-ai` e `DecidedByAi`; se nel frattempo il pagamento è cambiato, decide lo staff. Il super admin imposta soglia (50–100, predefinita 90), massimo del rimborso automatico e decisione automatica, spenta di default, in `GET/PUT /api/admin/service-payment-disputes/ai-settings`. La risposta indica anche se un provider AI è configurato. I motivi dell’AI sono cifrati nella colonna `AiReasonsEncrypted`.

### 13. Inbox, CRM e marketing

Per un messaggio verifica la conversazione in Messages e il canale di consegna in Email o WhatsApp. Crm e Marketing gestiscono rispettivamente i contatti e le campagne.

### 14. Routine AI e funzioni generative

Il [servizio delle routine](../Casazen.Infrastructure/Routines/Services/RoutineService.cs) coordina le esecuzioni. Il §4 descrive il ruolo del pianificatore e dei fornitori generativi. Per l’assistente dei messaggi segui la bozza dal [servizio delle bozze](../Casazen.Infrastructure/Assistant/Services/AssistantDraftService.cs) alla [conoscenza](../Casazen.Infrastructure/Assistant/Services/AssistantKnowledgeService.cs) e al [gate di invio](../Casazen.Infrastructure/Assistant/Services/ThresholdAutoSendGate.cs).

### 15. Applicazione mobile e notifiche

Per le notifiche verifica le preferenze e il [contratto push](../Casazen.Core/Notifications/Contracts/IPushNotificationService.cs). Il client mobile ha un repository separato.

### 16. Amministrazione e supporto

Le operazioni amministrative restano nell’area competente. Per esempio, confronta l’[assistenza all’attivazione](../Casazen.Web/Onboarding/Controllers/AdminOnboardingAssistController.cs) con le operazioni fiscali della piattaforma.

### 17. Dati, sicurezza e infrastruttura

Consulta il §2 per l’isolamento dei tenant, il §3 per transazioni e processi asincroni e il §5 per la configurazione. Il [file di esempio](../Casazen.Web/appsettings.Development.example.json) elenca le impostazioni locali.

### 18. Collaudo, rilascio e operatività

Il [README del backend](../README.md) riporta i comandi locali. La [pipeline](../.github/workflows/ci-cd.yml) esegue i controlli di build e test. Per il percorso tra backend e frontend consulta [Golden Journey](../e2e/README.md).

### 19. Inventario delle interfacce

Il §4 descrive i contratti principali. Per verificare le rotte della build locale avvia il profilo HTTP in Development e apri `/swagger`.

### 20. Mappa della guida operativa

Per passare dai contratti tecnici ai flussi per ruolo consulta la [documentazione di business](documentazione-business.md). L’[indice](README.md) raccoglie le edizioni disponibili.
