# AGENTS.md — CasaZen backend

> Verificato il 2026-11-27 su `develop@232b21fb`. Letto da tutti gli agenti (Claude Code tramite `CLAUDE.md`, Cursor, Codex).
> **Questo repository è PUBBLICO** (`casazen/backend`). Pubblica sotto `docs/` solo la documentazione approvata per il repository. Mantieni fuori segreti, dati personali o di clienti e materiale riservato privo di autorizzazione alla pubblicazione.

## Console staff e fatturazione CasaZen

- La console staff è riservata al super admin della piattaforma. Separa i documenti emessi da CasaZen dalle attività e dalle fatture dei workspace cliente.
- Per le fatture elettroniche di CasaZen usa **Openapi Invoice Italia**. Verifica il contratto su [Openapi](https://console.openapi.com/oas/it/invoice.openapi.json). In dev usa esclusivamente la sandbox. Tieni dati di prova e destinatari fiscali reali separati.
- Per la conservazione delle fatture emesse da CasaZen usa l’[API SDI di Openapi](https://console.openapi.com/oas/it/sdi.openapi.json) se selezionata in **Impostazioni → Fatturazione CasaZen**. Il token dell’emittente deve avere anche i permessi SDI. Verifica e attiva il servizio per partita IVA su conferma esplicita. Per un XML già emesso usa solo l’importazione in conservazione, senza un nuovo invio fiscale. Attendi una ricevuta con identificativo e data prima di registrare la conservazione a norma. La sandbox non produce evidenza fiscale.
- Per Host, PM e fornitori usa il canale separato **Openapi Invoice Italia** in **Impostazioni staff → Servizio fatturazione elettronica**. Mantieni credenziali cifrate e separate da quelle per le fatture di CasaZen. Verifica modulo pagato, delega e attivazione per ciascuna partita IVA. L’onboarding fornitore consente di proseguire senza acquistare. Free e Smart includono l’export XML. Business e Pro includono il pannello nel canone, senza addebitare in aggiunta il modulo di Host e PM. Senza modulo attivo lascia l’esportazione degli XML disponibili e proteggi le azioni a pagamento anche nelle API. Verifica il listino aggiornato e distingui il deposito a norma dall’archivio dei file.
- **Tutte le configurazioni applicative si gestiscono da Impostazioni** dell’area competente. Nella pagina operativa mostra lo stato e un collegamento. Per la piattaforma usa **Impostazioni → Fatturazione CasaZen** per emittente, serie, IVA, credenziali, verifiche del canale, interruttore degli invii e conservazione. Mantieni credenziali cifrate sul server, senza mai restituire il valore salvato.
- Quando intervieni su pannelli e moduli, usa UI UX Pro Max in continuità con i componenti CasaZen. Verifica tastiera, schermi stretti, errori inline e conferma delle operazioni fiscali. Aggiorna guida, documentazione tecnica e test insieme al codice.

## Il progetto in breve

API **.NET 10** + **PostgreSQL 16** per CasaZen: immobili, prenotazioni, ospiti, organizzazioni, affitti lunghi, adempimenti (Alloggiati, ISTAT, Svizzera), fatturazione, fornitori. Webapp e app mobile sono repository separati: `casazen/frontend` (pubblico) e `casazen/mobile` (privato).

| Progetto | Responsabilità |
|---|---|
| `Casazen.Core` | entità, regole di dominio, interfacce di servizio e repository, `Features/FeatureFlags.cs` |
| `Casazen.Infrastructure` | EF Core e migrazioni, repository, servizi, integrazioni esterne |
| `Casazen.Web` | controller, DTO, autenticazione e policy, middleware, DI, job Hangfire |
| `Casazen.Tests` | test unitari, di integrazione (PostgreSQL reale) e vincoli architetturali |

Il flusso delle dipendenze è Web → Core/Infrastructure; il dominio resta in Core. L'organizzazione (`OrgId`) e l'ambito sugli immobili sono controlli di accesso ai dati, non filtri opzionali: usa lo scope e le policy esistenti e non accettare un `OrgId` del client come autorità. Stack: Auth0 (JWT su ogni `/api`), Stripe (webhook con firma verificata), Resend (email in coda su Hangfire), Hangfire (uno schema per ambiente). Ogni funzione nuova va dietro un **feature flag** spento di default (`Features:<Nome>`, variabile `Features__<Nome>`; elenco e regole in `docs/03-documenti-ai/runbook/backend/feature-flags.md`).

## Ambiente locale (e Cursor Cloud)

| Servizio | Note |
|---|---|
| PostgreSQL 16 | database locale `casazen_dev` sulla porta 5432; stringa d'esempio in `Casazen.Web/appsettings.Development.example.json` (il file `appsettings.Development.json` non si committa) |
| API `Casazen.Web` | `http://localhost:5000`, `https://localhost:5001`; Swagger solo in sviluppo su `/swagger` |
| Hangfire | incluso; schema `Hangfire:Schema` o `hangfire_<SearchPath>` (`docs/03-documenti-ai/runbook/backend/hangfire.md`) |

Su una VM Cursor Cloud .NET sta in `~/.dotnet` (`export DOTNET_ROOT="$HOME/.dotnet"; export PATH="$HOME/.dotnet:$HOME/.dotnet/tools:$PATH"`) e PostgreSQL può non partire da solo: `sudo pg_ctlcluster 16 main start`.

```bash
dotnet restore
dotnet build --configuration Release
dotnet user-secrets set "ConnectionStrings:DefaultConnection" "Host=localhost;Port=5432;Database=casazen_dev;Username=postgres;Password=<password locale>" --project Casazen.Web
dotnet ef database update --project Casazen.Infrastructure --startup-project Casazen.Web   # dotnet-ef 10.0.12, come i pacchetti EF
dotnet run --project Casazen.Web
```

- Health: `GET /api/health/live` → 200; `/api/health/ready` e `/api/health` → 200 `degraded` se Stripe, email o Auth0 M2M non sono configurati in locale, 503 se database o Hangfire sono giù (`docs/03-documenti-ai/runbook/backend/health-checks.md`). `GET /api/properties` senza bearer → 401.
- Non esiste un `docker-compose.yml` alla radice (solo `observability/docker-compose.yml`). Database e hosting: `docs/03-documenti-ai/runbook/backend/INFRA.md` (da rivedere, vedi `docs/README.md`).
- Le chiavi Auth0/Stripe/Resend dell'esempio sono segnaposto: i servizi esterni sono opzionali per gli smoke test locali.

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

## Flusso di consegna

- Branch `feature/<nome>`, `fix/<nome>` o `hotfix/<nome>` **da `develop`**; commit in Conventional Commits (`feat:`, `fix:`, `docs:`, `refactor:`, `test:`), **senza** riga `Co-Authored-By`.
- **Mai push o merge diretto su `develop` o `main`.** Apri una PR verso `develop` (`gh pr create --base develop`): corpo con Riepilogo, Piano di prova e `Closes #N`; si ferma lì. `main` solo con una PR di rilascio e solo su richiesta esplicita dell'utente. Non si fa force-push su rami condivisi.
- Le regole dettagliate per zona stanno in `.claude/rules/*.md` (stile del codice, conformità italiana e CIN, demo, git, GitHub Flow, infrastruttura, integrazioni, sicurezza, insidie): leggi quelle della zona che tocchi. Non contraddicono questo file; se lo fanno, vale il più restrittivo e va segnalato.

## Documentazione: tienila pulita e aggiornata

Le edizioni approvate per il repository sono indicizzate in [`docs/README.md`](docs/README.md). Nel workspace CasaZen, accanto a `backend/`, `frontend/` e `mobile/`, `docs/01-documenti-ufficiali/` raccoglie il materiale approvato dall'utente o dai professionisti e `docs/03-documenti-ai/` raccoglie requisiti, punti aperti, decisioni, revisioni, integrazioni, ADR e consegne.

1. **Usa le cartelle documentali.** Tieni analisi, requisiti, punti aperti, decisioni, revisioni legali e fiscali, ADR, specifiche e report nelle rispettive cartelle del workspace. I runbook, `TECHNICAL.md` e le guide di infrastruttura stanno in `docs/03-documenti-ai/runbook/backend/` del workspace. Tieni fuori da Git log, JSON di stato, cartelle «attempt» e appunti di sessione.
2. **Aggiorna i documenti nella stessa PR della modifica che li riguarda.** Verifica i flussi, l'architettura, le API, le integrazioni e la sicurezza in [`docs/documentazione-tecnica.md`](docs/documentazione-tecnica.md). Verifica ruoli, regole operative e flussi nella [documentazione di business](docs/documentazione-business.md). Verifica il perimetro dell'offerta, il modello commerciale, i costi e le proiezioni in [`docs/business-plan.md`](docs/business-plan.md) e negli altri documenti pertinenti indicizzati in `docs/README.md`. Per ogni documento aggiornato, incrementa il numero di versione esposto nel Markdown, rigenera il PDF dalla stessa sorgente e committa entrambi con la stessa versione. Per modifiche al comportamento, aggiorna anche i requisiti, i punti aperti, i runbook e la guida utente interessati. La guida utente comprende `frontend/guida/**`, le pagine generate in `frontend/public/guida/**` con `npm run guida:build` e i testi `productGuide` in `frontend/src/i18n/locales/{it,en}.json`.
3. **Una sola fonte per argomento**: collega, non copiare. Se trovi due versioni dello stesso documento, tieni la corrente e togli l'altra.
4. **Date assolute** (AAAA-MM-GG) e, in testa a ogni documento vivo, l'ultima verifica: `Verificato il AAAA-MM-GG su develop@<sha>` solo se hai davvero controllato i fatti contro codice o `gh`; altrimenti `Stato: NON verificato — fonte: <file>`. Non scrivere «consegnato» ciò che è specifica o placeholder.
5. **A fine lavoro rimuovi i file temporanei** che hai creato (script, log, patch, bozze).
6. **Verifica il perimetro della pubblicazione.** L'approvazione del pacchetto indicizzato in `docs/README.md` riguarda quei documenti. Mantieni i nuovi allegati e i dettagli riservati nel workspace fino all'autorizzazione alla pubblicazione.
7. Richiedi l'indicazione dell'utente per riscrivere gli altri **documenti ufficiali** del workspace (`01-documenti-ufficiali/`). Applica la regola 2 alle edizioni approvate presenti in questo repository.
8. Se una regola di questa sezione confligge con quanto trovi nel repository, **segnalalo** (nella PR o nel report) invece di scegliere in silenzio.

Senza accesso al workspace (per esempio in una sandbox cloud) non inventare né ricreare documenti qui: scrivi nella PR cosa andrebbe aggiornato in `docs/`.
