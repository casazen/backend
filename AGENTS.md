# AGENTS.md — CasaZen backend

> Regole comuni per tutti gli agenti. Claude Code le importa da `CLAUDE.md`, Cursor da `.cursor/rules/backend-layout.mdc`.
> **Questo repository è PUBBLICO** (`casazen/backend`). Pubblica sotto `docs/` solo la documentazione approvata per il repository. Mantieni fuori segreti, dati personali o di clienti e materiale riservato privo di autorizzazione alla pubblicazione.

## Spirito critico sulle richieste

Vale per ogni richiesta dell'utente, anche quando è formulata come un ordine.

1. **Prima verifica, poi esegui.** Controlla le premesse della richiesta su codice, test, dati e documenti. Se una premessa è falsa, dillo subito con la prova (file, riga, risultato).
2. **Non dare ragione per cortesia.** Se la richiesta è sbagliata, rischiosa, inutile o già soddisfatta, oppure se esiste una strada più semplice, dillo prima di scrivere codice, con il motivo e una raccomandazione.
3. **Fermati solo quando serve.** Se il problema può causare danni, è difficile da annullare o cambia il risultato atteso, chiedi prima di procedere. Se è secondario, segnalalo in una riga e procedi.
4. **Non inventare obiezioni.** Se dopo la verifica la richiesta è corretta, eseguila senza riserve di circostanza. Se l'utente conferma dopo aver letto l'obiezione, la decisione è sua: non riaprirla senza fatti nuovi.
5. **Cambia parere solo davanti a fatti o argomenti**, non perché l'utente insiste. Distingui ciò che hai verificato da ciò che supponi.

## Il progetto in breve

API **.NET 10** + **PostgreSQL 16** per CasaZen: immobili, prenotazioni, ospiti, organizzazioni, affitti lunghi, adempimenti (Alloggiati, ISTAT, Svizzera), fatturazione, fornitori. Webapp e app mobile sono repository separati: `casazen/frontend` (pubblico) e `casazen/mobile` (privato).

| Progetto | Responsabilità |
|---|---|
| `Casazen.Core` | entità, regole di dominio, interfacce di servizio e repository, `Features/FeatureFlags.cs` |
| `Casazen.Infrastructure` | EF Core e migrazioni, repository, servizi, integrazioni esterne |
| `Casazen.Web` | controller, DTO, autenticazione e policy, middleware, DI, job Hangfire |
| `Casazen.Tests` | test unitari, di integrazione (PostgreSQL reale) e vincoli architetturali |

Il flusso delle dipendenze è Web → Core/Infrastructure; il dominio resta in Core. L'organizzazione (`OrgId`) e l'ambito sugli immobili sono controlli di accesso ai dati, non filtri opzionali: usa lo scope e le policy esistenti e non accettare un `OrgId` del client come autorità. Stack: Auth0 (JWT su ogni `/api`), Stripe (webhook con firma verificata), Resend (email in coda su Hangfire), Hangfire (uno schema per ambiente). Ogni funzione nuova va dietro un **feature flag** spento di default nella configurazione versionata (`Features:<Nome>`, variabile `Features__<Nome>`, dichiarate in `Casazen.Core/Features/FeatureFlags.cs`). Ogni rilascio sull'ambiente di test (merge in `develop`) accende sul backend di test, su Railway, i flag `Features__<Nome>` delle funzioni rilasciate, perché vanno provate. Restano spenti solo i flag dichiarati senza un flusso completo. In produzione i flag restano spenti finché l'utente non ne approva l'attivazione.

## Struttura obbligatoria per tutti gli agenti

Prima di creare un file, individua il caso d'uso e cerca il suo contratto, l'implementazione e i test in tutti e quattro i progetti. Il primo livello identifica l'area responsabile. Il secondo distingue il ruolo tecnico o un sottoambito già presente. Conserva lo stesso nome di area tra progetti e singolare/plurale come nel registro. Crea solo le cartelle che servono.

### Registro delle aree

<!-- areas:start -->
| Ambito | Cartelle ammesse |
|---|---|
| Immobili e disponibilità | `Properties`, `Photos`, `Calendar`, `Pricing`, `Bookings`, `Channels`, `OTA`, `Octorate` |
| Soggiorno e ospiti | `Guests`, `GuestPortal`, `CheckIn`, `Identity`, `Regulatory`, `Ross1000`, `TouristTax`, `Reviews` |
| Gestione immobiliare | `Owners`, `Leases`, `Concordato`, `Condominium`, `Documents`, `Legal`, `OfficialData` |
| Fornitori e interventi | `Suppliers`, `Marketplace`, `ServiceRequests`, `SupplierPayments`, `Cleaning` |
| Contabilità | `Billing`, `Payments`, `Settlement`, `BankStatements`, `Fiscal` |
| Account e accessi | `Users`, `Authorization`, `Organizations`, `OrgTeam`, `HostInvites`, `Onboarding`, `Multitenancy` |
| Comunicazioni e acquisizione | `Messages`, `WhatsApp`, `Email`, `Notifications`, `Push`, `Crm`, `Marketing` |
| Siti e ricerca | `SiteConnections`, `SiteDocuments`, `SiteProfile`, `Branding`, `Seo`, `Search` |
| Operatività | `Dashboard`, `Operations`, `Scheduling`, `Approvals`, `Routines`, `Assistant`, `Demo` |
| Componenti tecnici condivisi | `Platform`, `Data`, `Features`, `HealthChecks`, `Http`, `Middleware`, `Resources`, `Storage`, `Exceptions`, `Utilities`, `Validation` |
<!-- areas:end -->

- L'area è quella che decide la regola di business. Per esempio, un addebito per un intervento appartiene a `SupplierPayments`, la richiesta a `ServiceRequests`, il profilo del fornitore a `Suppliers`. `Billing` gestisce l'abbonamento a CasaZen. In caso di dubbio confronta prima i casi d'uso adiacenti.
- Un componente tecnico condiviso deve servire più aree o l'avvio dell'applicazione. Evita contenitori generici come `Common`, `Misc` e `Helpers`. Se manca davvero un'area, aggiungila qui nella stessa PR e spiega quale responsabilità distinta ha.
- I modelli, le regole pure e i componenti specifici di un'area possono stare direttamente nell'area. Per famiglie estese usa un sottoambito esplicito, per esempio `Octorate/Inventory`. Non creare una seconda gerarchia per distinguere host, admin o fornitore quando cambia solo il chiamante.

### Percorsi per progetto

| Progetto | Posizione e responsabilità |
|---|---|
| Casazen.Core | `<Area>/Contracts` per contratti applicativi, `Entities`, `Enums`, `Events`, `Options`, `Repositories` per le relative definizioni. Regole pure senza dipendenze da EF, HTTP o provider. |
| Casazen.Infrastructure | `<Area>/Services` per implementazioni, `Repositories` e `Configurations` per persistenza e mapping EF, `External` per adattatori, `Jobs` per lavori asincroni. `Data` ospita il contesto, la cifratura e i seed condivisi. Le migrazioni e lo snapshot restano in `Migrations`. |
| Casazen.Web | `<Area>/Controllers`, `DTOs`, `Mapping`, `DependencyInjection`, `Configuration`, `HostedServices`, `Jobs` e `Hubs`. Controller sottili per autorizzazione, input e risposta. In `Program.cs` componi le registrazioni. |
| Casazen.Tests | `Unit/<Area>` e `Integration/<Area>`, con lo stesso sottoambito quando utile. Vincoli trasversali in `Unit/Architecture` e `Integration/Architecture`. Supporto condiviso in `Fixtures`, test di qualificazione in `Qualification`, infrastruttura di integrazione in `Integration/Postgres`, `Integration/Fakes` e `Integration/Acceptance`. |

Segui, ad esempio, il percorso di una prenotazione da `Casazen.Web/Bookings/Controllers/BookingController.cs` a `Casazen.Core/Bookings/Contracts/IBookingService.cs`, `Casazen.Infrastructure/Bookings/Services/BookingService.cs` e `Casazen.Tests/Unit/Bookings/Services/BookingServiceTests.cs`.

### Convenzioni e verifiche

1. Riduci la duplicazione della logica. Prima di aggiungere un file cerca il comportamento nel dominio. Se più casi applicano la stessa regola, estraila in un componente e passa solo le differenze per composizione. Per esempio `OtaPricingBatch` gestisce i tentativi e ogni canale costruisce la propria richiesta. Copri con test la regola e le varianti. Evita astrazioni che si limitano a inoltrare chiamate.
   Mantieni i file focalizzati. Possono convivere enum correlati o DTO della stessa operazione (es. `CalendarChanges.cs`). Tieni separati servizi, entità e configurazioni che evolvono indipendentemente. Non accorpare codice per raggiungere un numero di file.
2. Usa PascalCase e il nome del tipo principale o del concetto condiviso. Evita file omnibus come `Enums.cs` e `Dtos.cs`. Il prefisso delle interfacce è `I`, il suffisso delle classi di test è `Tests`. Tieni in un unico file le registrazioni brevi di uno stesso modulo. Suddividi una classe parziale solo per aspetti autonomi e tieni `Tipo.Aspetto.cs` accanto a `Tipo.cs`.
3. Per i tipi nuovi usa il namespace del progetto seguito dal percorso della cartella. Per un tipo esistente conserva il namespace, anche se storico, e quello di tutte le sue parti. Cambiarlo può invalidare contratti pubblici, risorse localizzate, nomi EF e job Hangfire persistiti. Un cambio di identità richiede una migrazione verificata a parte.
4. Prima di spostare cerca i percorsi letterali nei test, nelle regole degli agenti, nei file di progetto e negli script. Preserva nomi logici di risorse, template e file pubblicati. Verifica che le scansioni architetturali trovino effettivamente i file attesi.
5. Separa gli spostamenti da modifiche funzionali. Dopo aver aggiunto i nuovi file all'indice Git esegui `python3 scripts/ci/check_layout.py`, poi i controlli di consegna sotto. La CI legge il registro qui sopra e verifica i percorsi versionati.

### Come scegliere un refactor

Prima scrivi o individua i test che descrivono il comportamento, inclusi errori e isolamento tra organizzazioni. Confronta i casi e separa le regole comuni dalle differenze. Usa il cambiamento più semplice che elimina la duplicazione.

| Situazione | Tecnica di riferimento (Refactoring.Guru) | Esempio locale |
|---|---|---|
| Dati e operazioni ricorrono insieme in più servizi | [Extract Class](https://refactoring.guru/extract-class) | `EmailDeliverySlot` limita le scritture a organizzazione, destinatario e chiave |
| L'ordine dei passi è fisso e cambia un passaggio | [Template Method](https://refactoring.guru/design-patterns/template-method) | `PartitionRateLimitFilter` chiede al filtro la chiave e gestisce la risposta 429. `OctorateBookingPushHandler` verifica gli eventi prima dell'invio |
| Cambia l'algoritmo da eseguire nello stesso processo | [Strategy](https://refactoring.guru/design-patterns/strategy) | `OtaPricingBatch` riceve un delegato per l'invio della richiesta al canale |
| Un fornitore espone un contratto diverso da quello del dominio | [Adapter](https://refactoring.guru/design-patterns/adapter) | `AirbnbAdapter` traduce le richieste di `IChannelAdapter` nel formato del fornitore |

Se basta un [metodo estratto](https://refactoring.guru/extract-method), evita nuove gerarchie. Nella PR cita i punti di utilizzo, le differenze preservate e i test delle varianti.

## Ambiente locale (e Cursor Cloud)

| Servizio | Note |
|---|---|
| PostgreSQL 16 | database locale `casazen_dev` sulla porta 5432; stringa d'esempio in `Casazen.Web/appsettings.Development.example.json` (il file `appsettings.Development.json` non si committa) |
| API `Casazen.Web` | `http://localhost:5000`, `https://localhost:5001`; Swagger solo in sviluppo su `/swagger` |
| Hangfire | incluso; schema `Hangfire:Schema` o `hangfire_<SearchPath>` |

Su una VM Cursor Cloud .NET sta in `~/.dotnet` (`export DOTNET_ROOT="$HOME/.dotnet"; export PATH="$HOME/.dotnet:$HOME/.dotnet/tools:$PATH"`) e PostgreSQL può non partire da solo: `sudo pg_ctlcluster 16 main start`.

```bash
dotnet restore
dotnet build --configuration Release
dotnet user-secrets set "ConnectionStrings:DefaultConnection" "Host=localhost;Port=5432;Database=casazen_dev;Username=postgres;Password=<password locale>" --project Casazen.Web
dotnet ef database update --project Casazen.Infrastructure --startup-project Casazen.Web   # dotnet-ef 10.0.12, come i pacchetti EF
dotnet run --project Casazen.Web
```

- Health: `GET /api/health/live` → 200; `/api/health/ready` e `/api/health` → 200 `degraded` se Stripe, email o Auth0 M2M non sono configurati in locale, 503 se database o Hangfire sono giù. `GET /api/properties` senza bearer → 401.
- Non esiste un `docker-compose.yml` alla radice (solo `observability/docker-compose.yml`). Vedi [dati e infrastruttura](docs/documentazione-tecnica.md#17-dati-sicurezza-e-infrastruttura).
- Le chiavi Auth0/Stripe/Resend dell'esempio sono segnaposto: i servizi esterni sono opzionali per gli smoke test locali.

- Per la conservazione delle fatture emesse da CasaZen usa l’[API SDI di Openapi](https://console.openapi.com/oas/it/sdi.openapi.json) se selezionata in **Impostazioni → Fatturazione CasaZen**. Il token dell’emittente deve avere anche i permessi SDI. Verifica e attiva il servizio per partita IVA su conferma esplicita. Per un XML già emesso usa solo l’importazione in conservazione, senza un nuovo invio fiscale. Attendi una ricevuta con identificativo e data prima di registrare la conservazione a norma. La sandbox non produce evidenza fiscale.

## Prima di consegnare

```bash
dotnet build --configuration Release
dotnet test --configuration Release --no-build        # in locale si può filtrare con --filter e dirlo nel resoconto
dotnet format --verify-no-changes
```

- La CI (`.github/workflows/ci-cd.yml`) esegue **la suite completa** in 6 shard su `postgres:16`, più il controllo dei pacchetti vulnerabili e `dotnet format`. Nessuna esclusione di classi: se un test è rosso, si ripara.
- I test di integrazione usano PostgreSQL reale: esporta `TEST_POSTGRES_CONNECTION="Host=localhost;Port=5432;Username=postgres;Password=<password locale>"` (ogni factory crea, migra e cancella un database `it_<guid>`). Senza la variabile si usa Testcontainers (serve Docker); l'ultimo ripiego, EF InMemory, vale solo in locale e non verifica i vincoli di PostgreSQL.
- Ogni cambio di schema ha una migrazione EF (`dotnet ef migrations add <Nome> --project Casazen.Infrastructure`), provata in locale.
- Ogni stringa visibile ha le sue chiavi in italiano e inglese (backend: `IStringLocalizer<T>` + `.resx`; frontend: `t()`), e ogni funzione visibile a host, ospite, fornitore o staff aggiorna la **demo** (`DemoShowcaseCatalog`).
- Insidie ricorrenti (altre in `.claude/rules/gotchas.md`): `DateTime.UtcNow` internamente; fuso dell'immobile come stringa IANA (`Europe/Rome` di default) e conversioni con `TimezoneHelper`; tutti gli endpoint `/api` richiedono il JWT Auth0 salvo quelli esplicitamente pubblici (health, prenotazione e pagine pubbliche, testi legali, webhook); i webhook rispondono entro 3 secondi e delegano a Hangfire; la firma dei webhook Stripe si verifica sempre; le aliquote dell'imposta di soggiorno stanno nelle entità `TaxRate`, mai nel codice.

## Commenti nel codice

Il codice funge da commento: nomi chiari, funzioni piccole. Un commento che non spiega un **perché** si toglie.

- **Non si scrivono**: commenti che ripetono il nome, i parametri o ciò che il codice dice già; `///` descrittivi (`<summary>`, `<param>`, `<returns>` che parafrasano la firma); «Arrange / Act / Assert»; intestazioni e separatori di sezione; sigle di ticket o di requisiti (`US-004`, `NF-66`, `#123`); codice commentato.
- **Resta** solo il commento che spiega il **perché** di una logica applicativa non ovvia: regola di business, legale, fiscale o di conformità; invariante; vincolo di concorrenza o di ordine; stranezza di un sistema esterno; ragione di sicurezza. Breve, nel punto in cui serve.
- **Restano sempre** i commenti funzionali (direttive per gli strumenti, `#pragma`, riferimenti) e i `TODO`/`FIXME`.

## Design: il mockup è la fonte di verità

Il mockup CasaZen è la **Bibbia del design**, obbligatoria per tutti gli agenti. Copre stile, navigazione e menu, pagine, testi, stati ed errori di ogni area, su desktop (1440 px) e telefono (390 px). È diviso in tre canvas Claude privati, che si leggono dall'account del titolare con gli strumenti degli artefatti:

| Canvas | Aree | Indirizzo |
|---|---|---|
| Mockup principale | affitti brevi, Amministrazione, affitti lunghi, portale fornitori, portale proprietari, portale ospiti, componenti | <https://claude.ai/artifact/EYahAEEgz7hC3pobX9h4vr> (slug `6daf9f85-52f4-4954-8d87-a280cdb5c19f`) |
| Pannello staff | console della piattaforma | <https://claude.ai/artifact/Py4nZTWEX8NtnyQBx1N49K> (slug `b9fd08d7-d675-44f4-b8c5-8314545a91f6`) |
| Mockup (seguito) | tavole aggiunte quando il mockup principale ha raggiunto il limite di file: report e chiusura mensile, consensi, viste salvate, riga «Intervento» della distinta | <https://claude.ai/artifact/HvgMtDH53Gm2jFpiuC8stH> (slug `8910e515-bfc8-464b-b7f2-5d4afa4cbbae`) |

1. **Prima il mockup, poi il codice.** Ogni domanda o modifica di design, UX o UI parte dal mockup, per esempio una pagina, un menu, un testo, un colore o uno stato. Leggi la tavola, aggiornala o aggiungine una (desktop e 390 px), e solo dopo cambia il codice.
2. **Il codice si allinea al mockup, mai il contrario.** Una differenza tra app e mockup è un difetto dell'app. Fanno eccezione gli elementi segnati «Proposta» o «Serve backend», che sono approvati ma ancora da sviluppare.
3. **Nessuna funzione persa.** Un cambiamento al mockup non nasconde né toglie funzioni che l'app ha oggi. Se l'app mostra qualcosa che il mockup non ha, prima aggiungilo al mockup.
4. **Senza accesso al mockup non inventare il design.** Dichiaralo nella PR e chiedi all'utente.
5. **Solo dati di prova nel mockup**: nomi `@example.com`, CIN con `TEST`, «DOCUMENTO DI TEST». Niente dati reali, credenziali o schermate di altri prodotti.

## Flusso di consegna

- Branch `feature/<nome>`, `fix/<nome>` o `hotfix/<nome>` **da `develop`**; commit in Conventional Commits (`feat:`, `fix:`, `docs:`, `refactor:`, `test:`), **senza** riga `Co-Authored-By`.
- **Mai push o merge diretto su `develop` o `main`**: ci si arriva solo con una PR. Apri una PR verso `develop` (`gh pr create --base develop`): corpo con Riepilogo, Piano di prova e `Closes #N`; poi uniscila secondo le regole qui sotto. `main` solo con una PR di rilascio e solo su richiesta esplicita dell'utente. Non si fa force-push su rami condivisi.
- Le regole dettagliate per zona stanno in `.claude/rules/*.md` (stile del codice, conformità italiana e CIN, demo, git, GitHub Flow, infrastruttura, integrazioni, sicurezza, insidie): leggi quelle della zona che tocchi. Non contraddicono questo file; se lo fanno, vale il più restrittivo e va segnalato.

### PR e merge in `develop` senza chiederlo ogni volta

L'utente ha autorizzato in modo permanente gli agenti ad aprire e unire in `develop` le PR del proprio lavoro. In ogni sessione di sviluppo, a lavoro finito e provato:

1. Apri la PR verso `develop`.
2. Se ci sono conflitti, unisci `develop` nel tuo ramo e risolvili conservando entrambe le modifiche. Non riscrivere la storia dei rami condivisi.
3. Se la CI è rossa, trova la causa e correggila. Non saltare, disattivare o indebolire i test, e non rilanciare finché passa senza aver capito l'errore.
4. Unisci quando tutti i controlli sull'ultimo commit sono conclusi e verdi (quelli saltati di proposito dal workflow non bloccano) e non ci sono conflitti né commenti di revisione aperti. Verifica poi che il rilascio sull'ambiente di test sia riuscito. Se una funzione tocca backend e frontend, unisci prima il backend.
5. Nel resoconto indica le PR unite, i conflitti risolti, le correzioni alla CI e ciò che non hai verificato.

Fermati con la PR aperta e chiedi all'utente se:

- l'utente ha chiesto di non unire, oppure resta aperta una sua decisione o un'obiezione importante;
- la modifica cancella o trasforma dati in modo irreversibile;
- la CI resta rossa per una causa che non puoi correggere, o un conflitto richiede di scegliere tra due comportamenti;
- la PR appartiene a un'altra sessione o a un'altra persona.

L'autorizzazione non vale per `main`, per la produzione e per i suoi flag, che richiedono sempre una conferma esplicita. Una richiesta di sola analisi o una domanda non produce una PR.

## Documentazione di progetto

Per tutti gli agenti, l’unica fonte di documentazione di progetto è la cartella `docs/` alla radice di questo repository. Parti dall’[indice](docs/README.md) e consulta solo i documenti pertinenti elencati lì.

1. Per architettura, flussi, API, integrazioni, sicurezza e rilascio usa la [documentazione tecnica](docs/documentazione-tecnica.md). Per ruoli e processi consulta la [documentazione di business](docs/documentazione-business.md). Per le decisioni commerciali usa il [business plan](docs/business-plan.md), il [listino](docs/listino-prezzi.md) e i documenti pertinenti dell’indice.
2. Aggiorna il Markdown esistente nella stessa PR della modifica. Per i documenti con edizione PDF incrementa la versione e rigenera il PDF corrispondente dalla stessa sorgente. Verifica contenuto e collegamenti. Per gli indici e i README aggiorna il solo Markdown.
3. I README spiegano come usare la cartella in cui si trovano. Collega l’indice o una sezione esistente con un percorso relativo. Evita copie e raccolte parallele, anche fuori dal repository. Se manca un’informazione, verificala sul codice e nei test. Segnala nella PR i punti che restano da confermare.
4. Usa date assolute e distingui il comportamento verificato dalle ipotesi. Prima di pubblicare nuovi documenti o allegati verifica l’autorizzazione. Mantieni fuori dal repository segreti, dati personali, materiali riservati, log e appunti di sessione. Rimuovi i file temporanei creati durante il lavoro.
5. Esegui `python3 scripts/ci/check_layout.py` e verifica i rimandi interessati anche quando sposti o rinomini codice. Se un’istruzione contraddice questa regola documentale, applica questa regola e segnala il conflitto.

## CasaZen — Listino ufficiale

Prima di rispondere o intervenire su prezzi, piani, moduli inclusi, extra, checkout o fatturazione, verifica su GitHub il [listino ufficiale di CasaZen](https://github.com/casazen/backend/blob/develop/docs/listino-prezzi.md) nella versione corrente di `casazen/backend` su `develop`. Cita versione e sezione pertinente. Se il checkout locale è precedente, segnala la divergenza e usa il documento aggiornato. Il vecchio listino del business plan ha solo valore storico.

- Distingui Host, Agency e fornitori secondo le sezioni del listino vigente. Verifica piano, unità di addebito, periodicità e IVA. Distingui l’inclusione nel piano dall’attivazione tecnica.
- Confronta schermate, codice, configurazioni e Stripe con il listino. Segnala le discrepanze senza dedurre da queste fonti nuovi prezzi o condizioni.
- Se il documento manca nel checkout, cercalo nel repository backend. Se resta inaccessibile o una voce è assente o ambigua, dichiaralo e lascia la tariffa da confermare.
