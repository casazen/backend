# CasaZen — Backend API

API .NET 10 per la gestione di immobili, prenotazioni, ospiti, organizzazioni, affitti lunghi, adempimenti e servizi ai proprietari. La webapp e l’app mobile sono repository separati.

- [Webapp](https://github.com/casazen/frontend)
- [App mobile](https://github.com/casazen/mobile)

## Documentazione

La [documentazione di progetto](docs/README.md) si trova in `docs/` in questo repository. Parti dalla [descrizione tecnica](docs/documentazione-tecnica.md) per seguire i flussi applicativi e dall’[indice dei documenti](docs/README.md) per prezzi, costi e piano commerciale.

Core, Infrastructure e Web organizzano il codice per area. Per esempio, in `Bookings` trovi i contratti in Core, i servizi in Infrastructure e i controller in Web. I test seguono la stessa suddivisione sotto `Casazen.Tests/Unit` e `Casazen.Tests/Integration`. Le convenzioni sono in [AGENTS.md](AGENTS.md).

## Avvio rapido

Servono .NET 10 SDK, PostgreSQL 16 ed EF CLI coerente con i pacchetti del progetto (attualmente 10.0.12). I test di integrazione usano database dedicati.

```bash
git clone https://github.com/casazen/backend.git
cd backend
dotnet restore
```

Configurare la connessione locale tramite user secrets del progetto Web, senza salvare credenziali reali nel repository.

```bash
dotnet user-secrets set "ConnectionStrings:DefaultConnection" "Host=localhost;Port=5432;Database=casazen_dev;Username=postgres;Password=dev" --project Casazen.Web
dotnet ef database update --project Casazen.Infrastructure --startup-project Casazen.Web
dotnet run --project Casazen.Web
```

`postgres/dev` è solo un esempio per un database locale. Per autenticazione e servizi esterni usare i valori dell’ambiente di sviluppo.

- API locale: `http://localhost:5000/api`
- Swagger, in sviluppo: `http://localhost:5000/swagger`
- Liveness: `/api/health/live`
- Readiness: `/api/health/ready` (verificare anche il contenuto della risposta)

Il [Dockerfile](Dockerfile) descrive l’immagine dell’API. Per database, hosting e monitoraggio consulta [Dati, sicurezza e infrastruttura](docs/documentazione-tecnica.md#17-dati-sicurezza-e-infrastruttura).

## Build e test

```bash
python3 scripts/ci/check_layout.py
dotnet build --configuration Release
dotnet test --configuration Release --no-build
dotnet format --verify-no-changes
```

Per i test di integrazione imposta `TEST_POSTGRES_CONNECTION` verso un PostgreSQL locale dedicato. Le factory creano database temporanei. Consulta [Collaudo, rilascio e operatività](docs/documentazione-tecnica.md#18-collaudo-rilascio-e-operatività).

## Contribuire

Crea un branch da `develop` e apri una PR verso `develop`. Evita push diretti su `develop` e `main`. Aggiorna nella stessa PR i documenti interessati in `docs/` secondo le [regole di contribuzione](AGENTS.md#documentazione-di-progetto).
