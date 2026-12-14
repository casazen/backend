# Listino prezzi CasaZen

**Edizione 3.1 · 14 dicembre 2026 · Uso interno**

Il listino separa **il canone pagato dal cliente** dai costi dei fornitori di CasaZen. Tutti gli importi sono IVA esclusa. Oggi il listino è il riferimento commerciale. Dal go-live si applica quando catalogo, checkout e moduli sono pronti. Il piano a 36 mesi usa gli stessi prezzi, senza aumenti automatici.

## Prezzi previsti nelle cinque fasi

| Prezzo | Oggi · riferimento | Go-live | Fine anno 1 | Fine anno 2 | Fine anno 3 |
|---|---|---:|---:|---:|---:|
| **Host Base** | 12 € per il primo immobile | 12 €/mese | 12 €/mese | 12 €/mese | 12 €/mese |
| **Host · ogni immobile in più** | 4 € per immobile | 4 €/mese | 4 €/mese | 4 €/mese | 4 €/mese |
| **Agency Base** | 14 € per appartamento attivo | 14 €/mese | 14 €/mese | 14 €/mese | 14 €/mese |
| **AI operativa · facoltativa** | 2 milioni di token al mese | 9 €/mese | 9 €/mese | 9 €/mese | 9 €/mese |
| **SDI e conservazione · facoltativo** | 50 fatture al mese per partita IVA | 14,90 €/mese | 14,90 €/mese | 14,90 €/mese | 14,90 €/mese |

Per Agency il prezzo è **per appartamento attivo**. I prezzi dei moduli sono per organizzazione nel caso AI e per partita IVA nel caso SDI. Le condizioni individuali del design partner sono trattate separatamente. La disponibilità dello SDI CasaZen dipende dalla verifica del ciclo completo. Il Base si può usare con la fatturazione elettronica già in uso.

## Cosa comprende il Base

| Piano | Comprende |
|---|---|
| **Host** | Calendario e iCal, Channel Manager, Booking Engine, check-in e identificazione locale, adempimenti supportati, operatività degli affitti brevi e lunghi. Include la preparazione dei documenti fiscali. |
| **Agency** | Le funzioni Base più gestione del team, portale proprietari e rendicontazione su più immobili. |

WhatsApp usa il numero del cliente e il relativo costo è pagato direttamente dal cliente a Meta o al suo fornitore. La pubblicazione diretta su Facebook e Instagram è inclusa dove supportata. Le funzioni legate a credenziali, deleghe e abilitazioni diventano disponibili quando questi requisiti sono soddisfatti.

## Extra e consumi

| Voce | Prezzo | Regola |
|---|---:|---|
| Ricarica AI | 3 € | Aggiunge 1 milione di token. Le funzioni base continuano anche a credito esaurito. |
| Blocco SDI | 8,90 € | Aggiunge 50 fatture. Per gli invii volontari oltre quota si attende la ricarica. Ricezione ed esiti dei documenti già presi in carico proseguono. |
| Registrazione RLI | A gettone, per pratica | Fuori dal canone e dalla previsione ricorrente. Imposte e bollo separati. |

Gli esempi di consumo SDI contano i documenti emessi e ricevuti. CasaZen misura a parte le operazioni fatturate dal provider, compresi i reinvii. Le condizioni delle eccedenze in ricezione e della conservazione vanno validate prima di vendere il modulo. Chi usa già un altro servizio può continuare a usarlo con CasaZen Base.

## Esempi di canone al mese

| Portafoglio | Base | AI | SDI | Totale al mese |
|---|---:|---:|---:|---:|
| 25 appartamenti, solo Base | 350 € | — | — | 350 € |
| 25 appartamenti, con 4 milioni di token e 100 fatture | 350 € | 15 € | 23,80 € | 388,80 € |
| 260 appartamenti, solo Base | 3.640 € | — | — | 3.640 € |
| 260 appartamenti, con 10 milioni di token e 300 fatture | 3.640 € | 33 € | 59,40 € | 3.732,40 € |

Gli esempi SDI assumono una sola partita IVA per agenzia.

## Pagamenti con Stripe

**Chi riceve il pagamento sostiene i costi Stripe e Connect del proprio conto.** La regola vale per host, agenzie, locatori e fornitori. CasaZen sostiene i costi del proprio conto e dei propri incassi, inclusi canoni, add-on e ricariche. CasaZen applica zero commissioni proprie sulle prenotazioni dirette. Eventuali corrispettivi autonomi per servizi ai fornitori richiedono condizioni e prezzi separati.

| Operazione | Riferimento pubblico Stripe Italia | Esempio di incasso netto |
|---|---:|---:|
| Carta standard SEE | 1,5% + 0,25 € | 98,25 € su 100 € |
| Carta del Regno Unito | 2,5% + 0,25 € | 97,25 € su 100 € |
| Addebito diretto SEPA | 0,35 € per operazione | 999,65 € su 1.000 € |

Le tariffe effettive dipendono dal conto, dal metodo, dalla valuta e dal contratto Stripe. Nel flusso SEPA attuale resta da rimuovere la commissione CasaZen di 1 € e da verificare che le commissioni del circuito e i costi Connect ricadano sul beneficiario. La regola commerciale si applica ai nuovi flussi dopo questa verifica. [Tariffe Stripe Italia](https://stripe.com/it/pricing) · [Stripe Connect](https://stripe.com/it/connect/pricing)

## Costi e criteri di attivazione

Il Channel Manager è compreso nel Base. CasaZen sostiene un solo fisso Octorate di **130 €/mese** e **1 € per struttura collegata**. Le stime dei costi dei moduli, la progressione mensile e il budget infrastrutturale sono nel [Prospetto costi](costi-servizi-esterni.md).

| Consumo | Costo fornitore usato nel modello |
|---|---|
| AI, 2 milioni di token | Con OpenRouter Business e Mistral Small 4, circa 0,53 € con mix 80% ingresso e 20% uscita, oppure circa 1,32 € se tutti i token sono in uscita. Include la commissione dell’8% sui crediti. Modelli diversi e ricerca hanno costi separati. |
| SDI, 50 fatture per partita IVA | 7,75–8,75 € come riferimento Openapi, incluse quota mensile di conservazione e chiamate da 0,105–0,125 €. Operazioni ulteriori da verificare. |
| RLI | 12,90 € + IVA per richiesta a listino Openapi. Imposte e bolli a parte. |

Fonti dei costi a consumo. [OpenRouter Business Europa](https://openrouter.ai/business/eu) · [Openapi SDI](https://openapi.it/prodotti/fatturazione-elettronica) · [Openapi RLI](https://openapi.com/products/lease-contract-services-italy)

Il catalogo backend deve rendere configurabili canone, quantità, funzioni incluse, crediti, scaglioni SDI e condizioni individuali. App, sito e checkout devono usare gli stessi valori. Nel codice esistono già versioni del catalogo e ricariche AI. Il contatore SDI attuale misura gli invii e va esteso alle fatture ricevute. Il nuovo prezzo Agency, le quote e il conteggio degli immobili richiedono allineamento con Stripe prima della vendita. [Catalogo backend](https://github.com/casazen/backend/blob/10cba42f2/Casazen.Core/Services/CommercialSignup.cs) · [Credito AI](https://github.com/casazen/backend/blob/10cba42f2/Casazen.Infrastructure/Services/OrgAiCreditService.cs) · [Contatore SDI](https://github.com/casazen/backend/blob/10cba42f2/Casazen.Infrastructure/Services/SdiSendUsage.cs)
