# Documentazione CasaZen

**Versione 1.7 · Indice della documentazione di progetto**

## Percorsi di lettura

- Per avviare l’API consulta il [README del backend](../README.md). Per trovare servizi, controller e test usa la [mappa del codice](documentazione-tecnica.md#appendice--mappa-del-codice-per-area).
- Per seguire una richiesta parti dalla [pipeline HTTP](documentazione-tecnica.md#2-pipeline-http-e-isolamento-dei-tenant) e dai [contratti applicativi](documentazione-tecnica.md#4-contratti-http-e-automi-principali).
- Per verificare i diritti del piano consulta l’[accesso commerciale del workspace](documentazione-tecnica.md#accesso-commerciale-del-workspace). Per la gestione dei comproprietari consulta [mandati e provvigioni per quota](documentazione-tecnica.md#mandati-agency-e-provvigioni-per-quota).
- Per la fatturazione distingui l’[emissione CasaZen](documentazione-tecnica.md#fatturazione-della-piattaforma-e-invio-allo-sdi) dall’[attivazione Openapi per partita IVA](documentazione-tecnica.md#openapi-per-host-property-manager-e-fornitori).
- Per i flussi di agenti parti dal [motore degli agenti](documentazione-tecnica.md#7-motore-degli-agenti). Se un incarico si ferma consulta [che cosa fare quando qualcosa non va](documentazione-tecnica.md#che-cosa-fare-quando-qualcosa-non-va). Per spiegarli a chi gestisce usa i [lavori affidati a CasaZen](documentazione-business.md#lavori-affidati-a-casazen).
- Per il rilascio verifica [ambienti e configurazione](documentazione-tecnica.md#5-infrastruttura-e-ambienti) e [deploy e recupero](documentazione-tecnica.md#6-deploy-osservabilità-e-recupero).

## Edizioni pubblicate

Il repository è pubblico. Il preaccordo di design partnership è un modello da compilare e sottoporre a revisione legale. Le condizioni individuali sono negli accordi delle parti.

| Documento | Sorgente | PDF |
|---|---|---|
| Documentazione di business CasaZen | [Markdown](documentazione-business.md) | [PDF](documentazione-business.pdf) |
| Business plan CasaZen | [Markdown](business-plan.md) | [PDF](business-plan.pdf) |
| Listino prezzi CasaZen | [Markdown](listino-prezzi.md) | [PDF](listino-prezzi.pdf) |
| Costi dei servizi esterni CasaZen | [Markdown](costi-servizi-esterni.md) | [PDF](costi-servizi-esterni.pdf) |
| Documentazione tecnica CasaZen | [Markdown](documentazione-tecnica.md) | [PDF](documentazione-tecnica.pdf) |
| Preaccordo di design partnership | [Markdown](partnership-design-partner.md) | [PDF](partnership-design-partner.pdf) |
| CasaZen Questionario per il commercialista | [Markdown](questionario-commercialista.md) | [PDF](questionario-commercialista.pdf) |
| CasaZen Questionario per l’avvocato | [Markdown](questionario-avvocato.md) | [PDF](questionario-avvocato.pdf) |

La documentazione di business descrive ruoli, regole e processi. Il Business plan presenta strategia e proiezioni aggregate. La documentazione tecnica descrive architettura, contratti applicativi, infrastruttura e operatività. Il prospetto dei costi distingue spese documentate e stime. I questionari raccolgono le verifiche da sottoporre ai professionisti.

Per i fornitori, il [listino](listino-prezzi.md) include in Free galleria fotografica, catalogo personalizzabile, vendita su CasaZen e richieste dirette dal sito. L’AI è opzionale da Smart. Il [flusso operativo](documentazione-business.md) e i [contratti tecnici](documentazione-tecnica.md) descrivono il sito autonomo e il Booking Engine integrabile da Smart in poi.

Per verificare le [routine AI](documentazione-tecnica.md#routine-ai-e-adapter-generativi) di pulizia, registra l’orario concordato sull’extra di late check-out pagato o già erogato. La routine mantiene la durata della pulizia e verifica la disponibilità del fornitore. Il controllo orario sollecita il fornitore dopo la fine prevista e avvisa il gestore se il lavoro è ancora aperto almeno un’ora dopo il sollecito. La chiusura resta al fornitore.

## Aggiornamenti

Modifica la sorgente Markdown indicizzata qui e aggiorna la relativa edizione PDF con la stessa versione. Segui le [istruzioni per la documentazione](../AGENTS.md#documentazione-di-progetto). Mantieni nei README locali solo le indicazioni specifiche del modulo e un rimando a questo indice.
