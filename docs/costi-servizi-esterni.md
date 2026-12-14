# Costi dei servizi esterni CasaZen

**Edizione 2.1 · 14 dicembre 2026 · Uso interno**

**Oggi** registriamo fatture e proforma per periodo. **Al go-live** mettiamo a budget **590,89 €/mese**, di cui **60 € di infrastruttura**. **A fine anno 3** il costo operativo a budget è **1.295,52 €/mese**. Le licenze e i servizi mobile sono esclusi dal piano a 36 mesi. Gli importi futuri sono stime in euro, prima di IVA, imposte e spese societarie.

## Oggi e i prossimi tre anni

| Costo mensile | Oggi · pre-lancio | Go-live · M1 | Fine anno 1 · M12 | Fine anno 2 · M24 | Fine anno 3 · M36 |
|---|---|---:|---:|---:|---:|
| Appartamenti nello scenario | — | 260 | 310 | 385 | 485 |
| Infrastruttura | Railway Hobby: 17,62 USD IVA inclusa nell’ultima fattura disponibile. Gli altri piani restano quelli in uso. | 60,00 € | 85,00 € | 110,00 € | 145,00 € |
| Octorate, fisso e strutture | 130 € richiesti nella proforma. Periodo da verificare. | 390,00 € | 440,00 € | 515,00 € | 615,00 € |
| AI | 0 € per l’AI attualmente in uso | 20,00 € | 36,00 € | 60,00 € | 92,00 € |
| SDI e conservazione | Nessun costo documentato | 50,00 € | 100,00 € | 175,00 € | 275,00 € |
| Stripe sugli incassi CasaZen | Nessun costo documentato | 70,89 € | 92,59 € | 125,13 € | 168,52 € |
| Totale mensile a budget | Costi documentati su periodi diversi, non sommabili | **590,89 €** | **753,59 €** | **985,13 €** | **1.295,52 €** |

I quattro importi futuri fotografano il costo di un singolo mese, non l’intero anno. Octorate include **un solo fisso di 130 €/mese per tutta CasaZen e 1 € per struttura collegata**. Il modello assume una struttura collegata per appartamento. AI e SDI seguono le quote cui aderiscono le agenzie. Lo SDI è facoltativo e le agenzie possono mantenere il loro fornitore. Stripe riguarda le sole transazioni di CasaZen. I costi degli incassi di terzi sono a carico di chi incassa.

## Come leggere il budget

| Periodo | Infrastruttura nel piano essenziale | Totale piano essenziale | Scenario prudenziale precedente |
|---|---:|---:|---:|
| Anno 1 | 845,00 € | 7.628,79 € | 10.251,79 € |
| Anno 2 | 1.245,00 € | 10.300,76 € | 12.523,76 € |
| Anno 3 | 1.670,00 € | 13.686,21 € | 15.484,21 € |
| **Totale 36 mesi** | **3.760,00 €** | **31.615,77 €** | **38.259,77 €** |

I 220 €/mese del vecchio lancio erano un budget pieno, comprensivo di riserve per più servizi, Expo e Apple Developer. La nuova base infrastrutturale parte da **60 €/mese** e cresce per capacità fino a **145 €/mese**. Le fasce sono budget, non acquisti automatici. Il vecchio scenario da 289 €/mese di infrastruttura resta un confronto prudenziale.

**Alla firma con Quokka:** attivare un IP fisso in uscita sul servizio backend che chiama Octorate, far autorizzare l’indirizzo al partner e provare una chiamata prima del go-live. Railway Pro include la funzione standard di IP statico in uscita. Il suo minimo di 20 USD/mese è già compreso nei 60 € di infrastruttura. L’IP può essere condiviso e cambia se si cambia regione. Va confermato che Octorate lo accetti. [Railway Static Outbound IPs](https://docs.railway.com/networking/static-outbound-ips)

**Quando serve un costo aggiuntivo:** se le richieste devono partire da Vercel, il suo add-on con IP condivisi costa 100 USD/mese per progetto, circa 92,60 € al cambio del piano, più traffico. In tal caso il costo operativo del primo mese pieno salirebbe da 590,89 € a circa 683,49 €, prima del traffico. Se il partner richiede un IP dedicato, serve una quotazione specifica. Se la firma precede il go-live, imputare l’eventuale maggior costo del piano o dell’add-on al periodo di pre-lancio, senza contarlo di nuovo nel mese 1. [Vercel Static IPs](https://vercel.com/docs/networking/static-ips)

## Documenti di costo disponibili oggi

| Documento | Importo | Cosa resta da verificare |
|---|---|---|
| Railway Hobby, 4 dicembre 2026 | 14,45 USD prima dell’IVA, 17,62 USD totali | Memoria 13,57 USD, CPU 0,37 USD e rete 0,51 USD prima dell’IVA. Il piano da 5 USD è compensato dal credito riportato nella stessa fattura. |
| Proforma Octorate n. 941076 | 128 € di imponibile + 2 € di bollo, 130 € richiesti | Spesa in corso confermata dal founder. Il documento è una proforma. Verificare periodo coperto e fattura definitiva. Se copre M1, si conta una sola volta con il fisso del mese 1. |
| Fattura Vercel, 12 ottobre 2026 | 2,43 USD IVA inclusa | Acquisto di casazen.space a carico del founder, già registrato come spesa non mensile. Rinnovo e piano hosting restano da verificare. |

Gli importi di oggi non si sommano, perché valuta, IVA e periodi sono diversi. Per gli altri servizi gratuiti o non Pro, lo 0 € resta subordinato allo stato del piano e ai limiti d’uso. Il mese 0 resta fuori dalle previsioni dei 36 mesi.

## Decisioni e verifiche prima del go-live

- **Octorate** · Confermare il rapporto tra appartamenti e strutture fatturate, oltre al periodo della proforma.

- **Stripe** · Sul SEPA va rimosso l’euro CasaZen e verificato che Stripe fatturi i costi al beneficiario. I costi Connect degli incassi altrui sono fuori dal budget CasaZen. [Stripe Connect](https://stripe.com/it/connect/pricing)

- **SDI** · Verificare invio, ricezione, scarti e conservazione prima di offrire il modulo a chi lo sceglie. Openapi è il riferimento di costo, circa 7,75–8,75 € a 50 documenti per partita IVA, prima delle operazioni extra. La RLI resta a gettone e fuori dal ricorrente. [Openapi SDI](https://openapi.it/prodotti/fatturazione-elettronica) · [Openapi RLI](https://openapi.com/products/lease-contract-services-italy)

- **AI** · OpenRouter Business con crediti e Mistral Small 4 è il candidato del pilota. Prima dell’uso con dati reali servono collaudo per funzione, conferma dell’endpoint SEE e condizioni su conservazione e dati. Mistral Large 4 è il candidato per le funzioni in cui Small 4 non raggiunge la soglia. I budget restano 20 € per il design partner e 8 € per agenzia media. [OpenRouter](https://openrouter.ai/business/eu) · [Criteri di collaudo](documentazione-tecnica.md)

- **WhatsApp e social** · Il cliente sostiene direttamente i costi del proprio numero e account WhatsApp. Per le nuove connessioni social, Facebook e Instagram passano da Meta. Ayrshare è fuori dal budget.

## Dettaglio dei 36 mesi

Importi mensili in euro. I costi di costituzione, consulenza, imposte, compenso founder e personale non rientrano in questa tabella.

#### Anno 1

| Mese | App. | Infra | Octorate | AI | SDI | Stripe CasaZen | Totale |
|---:|---:|---:|---:|---:|---:|---:|---:|
| 1 | 260 | 60,00 | 390,00 | 20,00 | 50,00 | 70,89 | **590,89** |
| 2 | 260 | 60,00 | 390,00 | 20,00 | 50,00 | 70,89 | **590,89** |
| 3 | 260 | 60,00 | 390,00 | 20,00 | 50,00 | 70,89 | **590,89** |
| 4 | 260 | 60,00 | 390,00 | 20,00 | 50,00 | 70,89 | **590,89** |
| 5 | 260 | 60,00 | 390,00 | 20,00 | 50,00 | 70,89 | **590,89** |
| 6 | 260 | 60,00 | 390,00 | 20,00 | 50,00 | 70,89 | **590,89** |
| 7 | 260 | 60,00 | 390,00 | 20,00 | 50,00 | 70,89 | **590,89** |
| 8 | 285 | 85,00 | 415,00 | 28,00 | 75,00 | 81,74 | **684,74** |
| 9 | 285 | 85,00 | 415,00 | 28,00 | 75,00 | 81,74 | **684,74** |
| 10 | 285 | 85,00 | 415,00 | 28,00 | 75,00 | 81,74 | **684,74** |
| 11 | 285 | 85,00 | 415,00 | 28,00 | 75,00 | 81,74 | **684,74** |
| 12 | 310 | 85,00 | 440,00 | 36,00 | 100,00 | 92,59 | **753,59** |

#### Anno 2

| Mese | App. | Infra | Octorate | AI | SDI | Stripe CasaZen | Totale |
|---:|---:|---:|---:|---:|---:|---:|---:|
| 13 | 310 | 85,00 | 440,00 | 36,00 | 100,00 | 92,59 | **753,59** |
| 14 | 310 | 85,00 | 440,00 | 36,00 | 100,00 | 92,59 | **753,59** |
| 15 | 310 | 85,00 | 440,00 | 36,00 | 100,00 | 92,59 | **753,59** |
| 16 | 335 | 110,00 | 465,00 | 44,00 | 125,00 | 103,44 | **847,44** |
| 17 | 335 | 110,00 | 465,00 | 44,00 | 125,00 | 103,44 | **847,44** |
| 18 | 335 | 110,00 | 465,00 | 44,00 | 125,00 | 103,44 | **847,44** |
| 19 | 335 | 110,00 | 465,00 | 44,00 | 125,00 | 103,44 | **847,44** |
| 20 | 360 | 110,00 | 490,00 | 52,00 | 150,00 | 114,28 | **916,28** |
| 21 | 360 | 110,00 | 490,00 | 52,00 | 150,00 | 114,28 | **916,28** |
| 22 | 360 | 110,00 | 490,00 | 52,00 | 150,00 | 114,28 | **916,28** |
| 23 | 360 | 110,00 | 490,00 | 52,00 | 150,00 | 114,28 | **916,28** |
| 24 | 385 | 110,00 | 515,00 | 60,00 | 175,00 | 125,13 | **985,13** |

#### Anno 3

| Mese | App. | Infra | Octorate | AI | SDI | Stripe CasaZen | Totale |
|---:|---:|---:|---:|---:|---:|---:|---:|
| 25 | 385 | 110,00 | 515,00 | 60,00 | 175,00 | 125,13 | **985,13** |
| 26 | 385 | 110,00 | 515,00 | 60,00 | 175,00 | 125,13 | **985,13** |
| 27 | 410 | 145,00 | 540,00 | 68,00 | 200,00 | 135,98 | **1.088,98** |
| 28 | 410 | 145,00 | 540,00 | 68,00 | 200,00 | 135,98 | **1.088,98** |
| 29 | 410 | 145,00 | 540,00 | 68,00 | 200,00 | 135,98 | **1.088,98** |
| 30 | 435 | 145,00 | 565,00 | 76,00 | 225,00 | 146,83 | **1.157,83** |
| 31 | 435 | 145,00 | 565,00 | 76,00 | 225,00 | 146,83 | **1.157,83** |
| 32 | 435 | 145,00 | 565,00 | 76,00 | 225,00 | 146,83 | **1.157,83** |
| 33 | 460 | 145,00 | 590,00 | 84,00 | 250,00 | 157,67 | **1.226,67** |
| 34 | 460 | 145,00 | 590,00 | 84,00 | 250,00 | 157,67 | **1.226,67** |
| 35 | 460 | 145,00 | 590,00 | 84,00 | 250,00 | 157,67 | **1.226,67** |
| 36 | 485 | 145,00 | 615,00 | 92,00 | 275,00 | 168,52 | **1.295,52** |

### Infrastruttura, voce per voce

| Voce infrastrutturale | Go-live, incluso nel tetto da 60 € |
|---|---:|
| Railway Pro, minimo indicativo | 18,52 € |
| Vercel Pro, minimo indicativo | 18,52 € |
| Dominio, riserva di rinnovo | 3,01 € |
| Auth0, Resend e Supabase, sui piani attuali se compatibili | 0,00 € di nuovo canone |
| Expo EAS, Apple Developer e altre spese mobile | 0,00 € |
| GitHub CI | 0,00 € di nuovo canone, entro le quote attuali |
| Riserva per picchi o un primo upgrade | 19,95 € |
| **Tetto al go-live** | **60,00 €** |

Auth0 resta sul piano attuale. Resend resta gratuito finché gli invii reali rispettano **100 email al giorno e 3.000 al mese**. Verificare i picchi con le comunicazioni indispensabili prima del lancio. Supabase resta gratuito se carico e continuità sono adeguati, con limiti di **500 MB database e 1 GB file**, sospensione dopo una settimana di inattività e assenza di backup automatici sul Free. Per la produzione serve un backup con ripristino provato, anche se gestito separatamente. Se Resend e Supabase richiedessero entrambi Pro, aggiungerebbero circa **41,67 €/mese** ai minimi, portandoli a circa **81,72 €/mese**. Nessun passaggio di piano è automatico. [Auth0](https://auth0.com/pricing) · [Resend](https://resend.com/pricing) · [Supabase](https://supabase.com/pricing)

[Listino prezzi CasaZen](listino-prezzi.md) · [Business plan CasaZen](business-plan.md)
