# Documentazione tecnica CasaZen

**Versione 1.5** · Baseline applicativa con backend `10cba42f2`, webapp `354aed6a`, app mobile `78f26a2` su `develop`.

## 1. Architettura e responsabilità

CasaZen è un **PMS (Property Management System)** multi-tenant per affitti brevi e lunghi. L’API .NET 10 gestisce inventario, disponibilità, prenotazioni, soggiorni, operatività e rendicontazione. I canali OTA sono integrati tramite **Channel Manager**. Il **Booking Engine** gestisce preventivi e prenotazioni dirette. Il **Revenue Manager** comprende regole tariffarie e suggerimenti di prezzo. Le **routine AI** operano sui flussi applicativi tramite azioni definite dal backend.

| Componente | Responsabilità |
|---|---|
| `Casazen.Core` | Entità, regole di dominio, contratti dei servizi e criteri di autorizzazione. |
| `Casazen.Infrastructure` | EF Core e PostgreSQL, storage compatibile S3, job Hangfire, servizi applicativi e adattatori esterni. |
| `Casazen.Web` | API ASP.NET Core, autenticazione Auth0, autorizzazione sulle risorse e ingressi webhook. |
| Webapp e app mobile | Webapp React, TypeScript e Vite. App React Native ed Expo. Entrambe consumano l’API nei limiti del loro perimetro funzionale. |

L’organizzazione è il confine del tenant. L’accesso a una risorsa operativa dipende anche dal ruolo e dal perimetro dell’immobile. PostgreSQL conserva lo stato operativo. Job e webhook separano gli aggiornamenti applicativi dalle chiamate ai sistemi esterni. [Backend](https://github.com/casazen/backend/tree/10cba42f2) · [Webapp](https://github.com/casazen/frontend/tree/354aed6a) · [Mobile](https://github.com/casazen/mobile/tree/78f26a2)

## 2. PMS e Booking Engine

Il PMS associa immobili e unità vendibili al calendario, alle prenotazioni e ai blocchi operativi. La disponibilità pubblica usa lo stato di occupazione e le regole del calendario. La gestione delle prenotazioni comprende il ciclo del soggiorno, la comunicazione con l’ospite e i flussi di check-in e cancellazione.

Il Booking Engine espone le API pubbliche di disponibilità e preventivo. Il backend calcola l’importo sulle date richieste e verifica la prenotazione prima di produrre la sessione di pagamento. Stripe gestisce l’addebito sul conto collegato del beneficiario. Lo stato economico è riconciliato dal backend tramite gli eventi Stripe. Le modalità di incasso, inclusa la carta a garanzia dove abilitata, dipendono dalla configurazione del flusso.

| Interfaccia | Uso |
|---|---|
| `GET /api/booking/calendar` | Calendario prenotazioni nell’area operativa. |
| `GET /api/public/bookings/property/{propertyId}/availability` | Disponibilità pubblica dell’immobile. |
| `POST /api/public/bookings/quote` | Preventivo server-side per la prenotazione diretta. |
| `POST /api/public/bookings` | Creazione della prenotazione diretta. |
| `POST /api/public/bookings/{bookingId}/payment-session` | Sessione di pagamento per una prenotazione. |

[API PMS](../Casazen.Web/Controllers/BookingController.cs) · [API Booking Engine](../Casazen.Web/Controllers/PublicBookingsController.cs) · [BookingService](../Casazen.Infrastructure/Services/BookingService.cs) · [Occupazione pubblica](../Casazen.Infrastructure/Services/PublicOccupancyReader.cs)

## 3. Channel Manager e sincronizzazione OTA

L’adattatore **Octorate** collega l’inventario CasaZen alle unità o agli annunci mappati nel Channel Manager. In ingresso, i webhook e i job di importazione acquisiscono creazioni, conferme, modifiche e cancellazioni. Le prenotazioni importate conservano la provenienza Octorate, usata per instradare correttamente gli eventi ed evitare che una modifica importata venga rimandata al canale come nuova operazione.

In uscita, il servizio di pubblicazione del calendario compone i dati **ARI (Availability, Rates and Inventory)** e le restrizioni di soggiorno combinando prezzi effettivi, regole giornaliere, occupazione e blocchi. Le modifiche sono tracciate per stato di esecuzione. Il mapping con la struttura Octorate è un prerequisito. Per ogni immobile va definita una sola fonte di scrittura per prezzi e disponibilità. Il calendario **iCal** scambia blocchi di occupazione e date, mentre tariffe e restrizioni usano il connettore OTA.

Il backend Railway effettua le chiamate Octorate. Per il pilota, l’IP statico in uscita va attivato alla firma, autorizzato dal partner e verificato prima del go-live. Vercel ospita la webapp e richiede un IP statico solo per eventuali chiamate che partono dalle sue funzioni. [Import prenotazioni](../Casazen.Infrastructure/Octorate/BookingImportService.cs) · [Webhook prenotazioni](../Casazen.Infrastructure/Octorate/OctorateBookingWebhookHandler.cs) · [Pubblicazione ARI](../Casazen.Infrastructure/Octorate/CalendarPushService.cs) · [IP statico Railway](https://docs.railway.com/networking/static-outbound-ips)

## 4. Revenue Manager e Price Adapter

Il Revenue Manager è il dominio di configurazione e supporto tariffario. Il **Price Adapter** è un componente applicativo di quel dominio. Il componente `PricingAdapterService` calcola suggerimenti stagionali per immobile e notte a partire dalla tariffa base e dalle regole configurate. Stagioni, festività e frequenza di ricalcolo sono dati di configurazione. Il ricalcolo salva il suggerimento. L’operatore può confermarlo o correggerlo e applicarlo a date selezionate.

La risoluzione della tariffa effettiva dà precedenza al **prezzo impostato sulla singola data**, poi al **prezzo stagionale applicato**, quindi alla **tariffa base con l’eventuale supplemento weekend**. Il Booking Engine usa i prezzi effettivi per la quotazione. La pubblicazione Octorate li combina con il mapping di canale e con le altre regole ARI.

Il **suggerimento AI della tariffa iniziale** è un flusso distinto. Usa attributi dell’immobile e statistiche aggregate su annunci pubblici comparabili quando il campione è sufficiente. Il servizio valida il risultato e restituisce una proposta con eventuale prezzo per notte, intervallo, pulizie, supplemento weekend e soggiorno minimo. In assenza di una risposta valida, può restituire un riferimento statistico. Il salvataggio delle tariffe resta un’operazione autorizzata del gestionale.

| Interfaccia | Uso |
|---|---|
| `POST /api/pricing-adapter/config/{propertyId}` | Aggiornamento di regole, frequenza e abilitazione dei suggerimenti stagionali. |
| `GET /api/pricing-adapter/suggestions/{propertyId}` | Lettura di suggerimenti e prezzi applicati. |
| `POST /api/pricing-adapter/suggestions/{propertyId}/apply` | Applicazione esplicita dei prezzi selezionati. |
| `POST /api/properties/{propertyId}/price-suggestion` | Calcolo di una proposta di tariffa con AI e possibilità di riferimento statistico. |

[Price Adapter](../Casazen.Infrastructure/Services/PricingAdapterService.cs) · [Precedenza delle tariffe](../Casazen.Core/Services/DayRules.cs) · [Suggerimenti AI](../Casazen.Infrastructure/Services/ListingPriceSuggestionService.cs) · [API Price Adapter](../Casazen.Web/Controllers/PricingAdapterController.cs)

## 5. Routine AI e assistenza operativa

Una routine combina un evento, condizioni, azioni configurate ed eventuali attese. Il runtime registra le esecuzioni e può riprenderle dopo un ritardo. In modalità agente, il planner riceve i fatti del soggiorno, la cronologia dell’esecuzione e le azioni candidate. Il modello restituisce gli indici delle azioni da eseguire. Il backend valida l’ordine e gli indici ed esegue soltanto le azioni configurate, con i controlli previsti per ciascun comando. La simulazione è esposta dall’API delle routine.

Le funzioni generative includono anche bozze e traduzioni dei messaggi, testi per guide e annunci e suggerimenti operativi. Dove è attivo il credito AI, le chiamate instradate nello scope dell’organizzazione consumano la relativa quota. Le chiamate di piattaforma seguono il proprio budget. Un output senza dati sufficienti o con schema non valido va scartato o lasciato in bozza. Identità, accessi, prezzi applicati, fatture e incassi sono governati da dati verificati e regole applicative.

Per il pilota si prevede **OpenRouter Business** sull’endpoint regionale europeo, con **Mistral Small 4** (`mistralai/mistral-small-2603`) come candidato iniziale. Prima dell’uso con dati reali vanno verificati provider effettivo, regione SEE, DPA, retention e assenza di fallback fuori regione. OCR e biometria rimangono in locale. Nel pilota si esclude l’invio in cloud delle immagini tramite `CheckInAiDocumentReview`.

[Runtime routine](../Casazen.Infrastructure/Services/RoutineService.cs) · [Planner](../Casazen.Infrastructure/Services/RoutineAgentPlanner.cs) · [API routine](../Casazen.Web/Controllers/RoutinesController.cs) · [Routing regionale OpenRouter](https://openrouter.ai/docs/guides/features/in-region-routing)

### Collaudo dei modelli

| Flusso | Controllo di accettazione |
|---|---|
| Bozze e messaggi agli ospiti | Risposta coerente con stato del soggiorno, orari e importi disponibili. Informazioni mancanti richiedono revisione. |
| Traduzioni e guide | Date, importi, indirizzi e istruzioni operative preservati. L’originale resta disponibile. |
| Agenti e routine | Indici ammessi e schema valido. Permessi e prerequisiti verificati dal backend. Un piano invalido non produce modifiche. |
| Ricerca e assistenza nella navigazione | Risultato ricondotto a fonti o risorse accessibili al tenant. Dati mancanti richiedono chiarimenti. |
| Prezzi, annunci e contenuti | Proposta verificabile e mantenuta in bozza fino all’applicazione autorizzata. |

La soglia iniziale richiede **19 casi utilizzabili su 20 per gruppo, in due esecuzioni, con zero errori critici**. Misurare latenza p95, token, costo per risultato utilizzabile e interventi manuali. Per i gruppi che non passano, valutare Mistral Large 4 nello stesso perimetro regionale. Il collaudo con i prompt CasaZen resta da eseguire prima dell’attivazione. [Test delle bozze](../Casazen.Tests/Unit/Assistant/AssistantDraftPipelineTests.cs) · [Test dei messaggi automatici](../Casazen.Tests/Unit/Services/AutopilotMessageWriterTests.cs)

## 6. Flussi operativi e integrazioni

| Dominio | Servizi e dipendenze operative |
|---|---|
| Check-in e adempimenti | Portale ospite, raccolta dati, OCR e verifica locale, NFC dove supportato. Gli invii verso i portali pubblici dipendono da giurisdizione, deleghe, credenziali e abilitazione. |
| Affitti lunghi | Contratti, scadenzario, incassi, manutenzione e RLI a pratica. Il flusso RLI richiede configurazione del provider e delega. |
| Agency e proprietari | Mandati versionati, accessi per portafoglio, rendiconti, ripartizioni e documenti del portale proprietari. |
| Fornitori | Richieste, preventivi, agenda, avanzamento dell’intervento e pagamenti. |
| Documenti fiscali e SDI | Preparazione dei documenti nel gestionale e canale SDI facoltativo. Il backend integra Invoicetronic e un’interfaccia separata per la conservazione. Il ciclo di emissione, ricezione, scarto, ricevute ed esportazione va provato per il provider scelto. |
| WhatsApp e social | Connessione per organizzazione, con numero WhatsApp Business del cliente. Le nuove connessioni social usano Meta per Facebook e Instagram. Il mittente di piattaforma e le connessioni storiche richiedono una configurazione separata. |
| Stripe Connect e SEPA | Il Booking Engine usa l’addebito sul conto collegato. Il flusso SEPA esistente passa dalla piattaforma e applica 1 € CasaZen. Prima del go-live va rimosso e va provata l’attribuzione delle commissioni Stripe al beneficiario, preservando la riconciliazione degli addebiti già regolati. |

[API check-in](../Casazen.Web/Controllers/PublicGuestCheckInController.cs) · [Mandati proprietari](../Casazen.Web/Controllers/OwnerMandatesController.cs) · [Gateway SEPA](../Casazen.Infrastructure/External/StripeRentSepaGateway.cs) · [Gateway di conservazione](../Casazen.Infrastructure/External/Sdi/SdiPreservationClient.cs)

## 7. Catalogo, sicurezza e rilascio

Il catalogo commerciale governa piani, accesso ai moduli e quote. Il backend applica gli entitlement per organizzazione. Il checkout deve applicare gli stessi prezzi e limiti mostrati da webapp e app. Il flusso AI gestisce crediti e ricariche. Il contatore SDI attuale misura gli invii e va esteso alle passive per la quota di listino. L’attivazione del modulo fiscale è indipendente dal Base.

Le verifiche di rilascio coprono isolamento multi-tenant, ruoli e ambito immobiliare, validazione di firma e idempotenza dei webhook, concorrenza sulla disponibilità, precedenza tariffaria, riconciliazione Octorate e Stripe, ripristino di database e file e regressioni dei flussi AI. Produzione e test devono mantenere condizioni distinte per credenziali, callback, dati e feature flag. Le condizioni effettive di provider e regioni, conservazione dei dati e ripristino vanno controllate prima dell’avvio. Il piano di lancio è web-first. [Listino prezzi](listino-prezzi.md) · [Costi e infrastruttura](costi-servizi-esterni.md)
