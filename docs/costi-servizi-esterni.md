# CasaZen · Costi di esercizio

**Versione 3.0 · Importi mensili in euro, salvo diversa indicazione**

## Quanto spendiamo

Oggi la spesa ricorrente stimata è **143,38 € al mese** al netto dell’IVA. Al go-live con 260 appartamenti e tutti i moduli previsti servono **567,93 €** ai consumi ipotizzati. Il budget di **590,89 €** comprende anche 22,96 € per rinnovo del dominio e imprevisti. Con tutte le licenze professionali il budget sale a **858,50 €**.

| Voce mensile | Oggi | Go-live | Aumento |
|---|---:|---:|---:|
| Octorate, fisso unico di piattaforma | 130,00 | 130,00 | 0,00 |
| Octorate, 260 strutture a 1 € | 0,00 | 260,00 | 260,00 |
| Railway con IP fisso alla firma | 13,38 | 18,52 | 5,14 |
| Vercel, un utente Pro | 0,00 | 18,52 | 18,52 |
| Auth0, Resend, Supabase e GitHub | 0,00 | 0,00 | 0,00 |
| AI a consumo | 0,00 | 20,00 | 20,00 |
| SDI e conservazione | 0,00 | 50,00 | 50,00 |
| Stripe sui canoni CasaZen | 0,00 | 70,89 | 70,89 |
| **Spesa stimata** | **143,38** | **567,93** | **424,55** |
| Accantonamento per rinnovo dominio | — | 3,01 | 3,01 |
| Riserva per consumi extra | — | 19,95 | 19,95 |
| **Budget complessivo** | **143,38** | **590,89** | **447,51** |

**Spesa documentata oggi.** Octorate 130 € al mese, bollo incluso, secondo la proforma 941076 e la periodicità confermata. Railway Hobby ha fatturato 14,45 USD netti, 17,62 USD IVA inclusa, per il ciclo chiuso il 4 dicembre 2026. Al cambio di piano di 0,926 €/USD l’esborso ricorrente lordo equivalente è **146,32 €**. Il dominio casazen.space è costato 2,43 USD IVA inclusa una tantum. Il prezzo di rinnovo è da confermare. Gli zeri indicano piani gratuiti o nessun costo aggiuntivo dichiarato.

**Alla firma.** Con Railway Pro e Vercel Pro attivi, prima di collegare le strutture, i costi fissi stimati sono **167,04 €/mese**. Al go-live si aggiungono 260 € per le strutture e 140,89 € per AI, SDI e Stripe. Se il primo cliente mantiene il proprio SDI, la relativa voce di 50 € si può escludere soltanto se il fornitore non la addebita.

## Cosa attivare e quando

| Servizio | Decisione al lancio |
|---|---|
| Vercel | **Obbligo contrattuale per uso commerciale su Vercel.** Hobby è riservato all’uso personale o non commerciale. Attivare Pro da 20 USD/mese prima del primo uso commerciale, anche se il pilota precede il lancio. [Termini § 4](https://vercel.com/legal/terms) · [Prezzi](https://vercel.com/pricing) |
| Railway | **Requisito tecnico alla firma.** Pro da 20 USD/mese comprende il credito di utilizzo e consente l’IP fisso in uscita. Verificare che Octorate accetti l’IP condiviso della regione. Se la firma anticipa il lancio, il costo ricorrente netto con solo questo passaggio sale a 148,52 €. [Piani](https://docs.railway.com/pricing/plans) · [IP](https://docs.railway.com/networking/static-outbound-ips) |
| Auth0 | Mantenere Free se bastano le funzioni del tenant, fino a 25.000 utenti attivi mensili e 5 Organizations Auth0. Controllare se i workspace impiegano effettivamente queste Organizations e quali funzioni B2B sono richieste. [Piani](https://auth0.com/pricing) |
| Resend | Mantenere Free entro 100 email transazionali al giorno e 3.000 al mese. Verificare i picchi di arrivi, inviti e solleciti. [Piani](https://resend.com/pricing) |
| Supabase | Mantenere Free entro 500 MB di database, 1 GB di file e quote di traffico, con backup separato e ripristino provato. Considerare la pausa dopo una settimana di inattività. Passare a Pro se continuità, backup o capacità lo richiedono. [Piani](https://supabase.com/pricing) |
| GitHub | Mantenere il piano attuale entro le quote CI e i requisiti di collaborazione. [Piani](https://github.com/pricing) |

Il passaggio a un piano a pagamento copre le funzionalità indicate. Contratti sul trattamento dati, sicurezza e localizzazione dei dati vanno verificati separatamente. Per l’IP basta il backend Railway se è il punto di uscita verso Octorate. Un IP aggiuntivo su Vercel costerebbe **92,60 €/mese per progetto** più traffico. [IP Vercel](https://vercel.com/pricing)

## Quanto costa crescere

Ogni agenzia media in più porta **25 appartamenti**. L’incremento mensile stimato è **68,85 €** tra strutture (25 €), AI (8 €), SDI (25 €) e Stripe (circa 10,85 €). Si aggiunge l’eventuale incremento di capacità condivisa. La tabella raggruppa i mesi con la stessa spesa. La variazione è rispetto alla fascia precedente, rispetto a oggi per il primo mese.

| Mesi | Appartamenti | Infrastruttura | Budget base | Aumento | Tutti Pro |
|---|---:|---:|---:|---:|---:|
| 1–7 | 260 | 60,00 | 590,89 | +447,51 | 858,50 |
| 8–11 | 285 | 85,00 | 684,74 | +93,85 | 952,35 |
| 12–15 | 310 | 85,00 | 753,59 | +68,85 | 1.021,20 |
| 16–19 | 335 | 110,00 | 847,44 | +93,85 | 1.115,05 |
| 20–23 | 360 | 110,00 | 916,28 | +68,84 | 1.183,89 |
| 24–26 | 385 | 110,00 | 985,13 | +68,85 | 1.252,74 |
| 27–29 | 410 | 145,00 | 1.088,98 | +103,85 | 1.356,59 |
| 30–32 | 435 | 145,00 | 1.157,83 | +68,85 | 1.425,44 |
| 33–35 | 460 | 145,00 | 1.226,67 | +68,84 | 1.494,28 |
| 36 | 485 | 145,00 | 1.295,52 | +68,85 | 1.563,13 |

Le fasce di infrastruttura comprendono Railway, Vercel, dominio e riserva. I passaggi a 85 €, 110 € e 145 € sono stanziamenti per capacità e consumi da confermare sulle misure reali. Lo scenario Pro mantiene la stessa riserva per confrontare i due casi a parità di carico.

### Tutti i servizi web a pagamento

| Licenza mensile | USD | EUR | Extra rispetto alla base |
|---|---:|---:|---:|
| Railway Pro | 20 | 18,52 | 0,00 |
| Vercel Pro, un utente | 20 | 18,52 | 0,00 |
| Auth0 Professional, tariffa iniziale B2C fino a 500 utenti attivi | 240 | 222,24 | 222,24 |
| Resend Pro, 50.000 email | 20 | 18,52 | 18,52 |
| Supabase Pro, un progetto Micro | 25 | 23,15 | 23,15 |
| GitHub Team, un utente | 4 | 3,70 | 3,70 |
| **Totale licenze** | **329** | **304,65** | **267,61** |

Auth0 è la voce più sensibile. Il prezzo Professional è un riferimento pubblico da quotare sul profilo effettivo B2B e sul numero di utenti. Con Essentials da 35 USD e gli altri upgrade, il budget iniziale sarebbe **668,67 €/mese**. Con tutti i Pro e anche l’IP Vercel si arriverebbe a **951,10 € al lancio** e **1.655,73 € al mese 36**, prima di traffico extra. I consumi superiori alle quote, altri progetti e utenti possono aumentare la spesa. Mobile escluso.

| Periodo | Budget base | Tutti Pro | Differenza |
|---|---:|---:|---:|
| Anno 1 | 7.628,79 | 10.840,11 | 3.211,32 |
| Anno 2 | 10.300,76 | 13.512,08 | 3.211,32 |
| Anno 3 | 13.686,21 | 16.897,53 | 3.211,32 |
| 36 mesi | 31.615,77 | 41.249,73 | 9.633,96 |

### Ipotesi per i servizi a consumo

- **AI.** Oggi gratuita. Dal lancio il budget copre crediti OpenRouter Business con commissione dell’8% e senza minimo mensile. Verificare il modello e il trattamento dei dati in Europa. [OpenRouter](https://openrouter.ai/business/eu)
- **SDI.** Modulo facoltativo. Il budget copre invii, ricezioni e conservazione, con riserva per operazioni extra. Il riferimento per 50 documenti è 7,75–8,75 € per partita IVA. Verificare il ciclo con il provider prima della vendita. [Openapi](https://openapi.it/prodotti/fatturazione-elettronica)
- **Stripe.** Stima prudenziale sui soli ricavi CasaZen del 2,7% più 0,35 € per organizzazione al mese. Verificare le tariffe effettive e l’addebito dei costi Connect ai beneficiari. WhatsApp è a carico del cliente. [Listino e condizioni](listino-prezzi.md)

I totali annuali sono calcolati prima dell’arrotondamento mensile. Il [Business plan](business-plan.md) riporta i margini e il ROI. Le proiezioni escludono IVA, imposte, costituzione, consulenze e compensi.
