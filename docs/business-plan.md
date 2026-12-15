# Business plan CasaZen

**Versione 3.9 · Orizzonte 36 mesi dal go-live · Scenario base autofinanziato**

## 1. Sintesi

CasaZen è una piattaforma per la gestione immobiliare di affitti brevi e lunghi. Riunisce in un solo prodotto il gestionale operativo (PMS), la distribuzione ai portali (Channel Manager), le prenotazioni dirette (Booking Engine) e il lavoro su soggiorni, immobili e proprietari. Il primo mercato sono le agenzie con un portafoglio già operativo. La prima verifica commerciale è il pilota con Quokka 360. L’avvio dello scenario base presuppone la firma del contratto e l’incasso del primo canone.

Il modello prevede **nove agenzie aggiuntive in tre anni** e chiude il mese 36 con **485 appartamenti** e **6.165,88 € di ricavi mensili ricorrenti**. Nel terzo anno i ricavi sono stimati in **63.725,76 €**. Nei 36 mesi, a fronte di **144.196,08 € di ricavi** e **31.636,34 € di costi dei servizi e dell’infrastruttura**, il contributo stimato è **112.559,74 €**, prima di imposte e delle altre spese effettive non incluse. Lo scenario non prevede assunzioni, compenso del founder o nuovi costi per l’app mobile.

Il risultato da dimostrare con il pilota è la capacità di avviare un portafoglio e gestirlo con meno lavoro manuale. L’obiettivo è **automatizzare fino all’80% delle operazioni ripetitive nei flussi selezionati**, come messaggi agli ospiti, coordinamento di check-in e interventi e preparazione dei rendiconti. La percentuale è un obiettivo di prova, da misurare sul perimetro concordato.

## 2. Problema, utenti e proposta di valore

Una prenotazione attraversa più ruoli e sistemi. L’agenzia deve aggiornare disponibilità e tariffe, rispondere all’ospite, verificare gli adempimenti, coordinare interventi, associare gli incassi e rendicontare al proprietario. Ogni passaggio manuale tra calendario, messaggistica, banca e fogli di lavoro richiede tempo e può lasciare informazioni discordanti. Nelle locazioni lunghe gli stessi operatori devono seguire contratti, scadenze, incassi e manutenzione.

| Segmento | Valore offerto | Ruolo nel piano |
|---|---|---|
| Agenzie e property manager | Un’unica vista per disponibilità, prenotazioni, team, operatività, incassi e rendiconti su più immobili. | Segmento prioritario e unica fonte di ricavi nel modello base. |
| Host professionali e singoli | Distribuzione sui canali, prenotazione diretta, calendario, check-in e operatività senza un’organizzazione complessa. | Canale di adozione. Ricavi pari a zero nel modello base. |
| Proprietari | Visibilità su soggiorni, documenti, rendiconti e interventi attraverso il portale dell’agenzia. | Utenti serviti tramite l’agenzia. |
| Fornitori | Sito vetrina, Booking Engine integrabile e AI opzionale da Smart. | Ricavi ricorrenti nello scenario aggiuntivo della rete. |
| Ospiti e conduttori | Flussi più chiari per prenotazione, richieste, pagamenti, check-in e stato degli interventi. | Partecipanti alla gestione dell’immobile. Nessun ricavo specifico modellato. |

Il perimetro commerciale iniziale è italiano. Le funzionalità tecniche per altri mercati si abilitano dopo verifica di adempimenti, fornitori e contratti. Il piano non dipende da una stima del mercato totale. Misura il mercato raggiungibile attraverso portafogli qualificati, immobili attivabili e capacità del founder di portarli in esercizio.

## 3. Perché la piattaforma può ridurre il lavoro operativo

| Flusso | Cosa cambia per l’operatore | Cosa verificare nel pilota |
|---|---|---|
| Distribuzione e Revenue Manager | Disponibilità, tariffe effettive e restrizioni vengono coordinate dal PMS. Il Price Adapter propone modifiche tariffarie che l’operatore può valutare. | Aggiornamenti senza doppio inserimento, anomalie di sincronizzazione e tempo di rettifica. |
| Prenotazioni dirette e soggiorno | Il Booking Engine gestisce preventivo e prenotazione. Il team segue ospite, check-in, messaggi e adempimenti dal flusso del soggiorno. | Tempo di gestione per prenotazione e interventi manuali per eccezione. |
| Interventi e fornitori | Richiesta, preventivo, agenda e stato dell’intervento sono consultabili nello stesso contesto operativo. | Tempo dal problema all’assegnazione e richieste che richiedono un sollecito del team. |
| Rendicontazione e portale proprietari | L’agenzia può preparare i rendiconti, associare le voci operative e rendere disponibili documenti e aggiornamenti. | Ore di lavoro per preparare il rendiconto e numero di rettifiche. |
| Affitti lunghi | Contratti, scadenze, richieste di manutenzione e incassi sono associati all’immobile e al contratto. | Scadenze seguite senza passaggi manuali e qualità della riconciliazione. |

CasaZen applica un ciclo di sviluppo software strutturato (SDLC), dai requisiti al rilascio, con test sui flussi esistenti. Regole, configurazioni e routine sono pensate per riusare i flussi tra agenzie, limitando la necessità di sviluppi su misura. L’AI supporta messaggi, traduzioni, suggerimenti tariffari e routine. Dati di soggiorno, importi, autorizzazioni e applicazione delle modifiche restano governati dalle regole del prodotto. Le funzionalità soggette a feature flag, verifica contrattuale o collaudo operativo si attivano per perimetro. [Documentazione tecnica](documentazione-tecnica.md)

### Riscontro delle capacità nel codice

La baseline del prodotto è il backend `10cba42f2`. La tabella collega le capacità usate nel piano alle relative implementazioni. L’attivazione per cliente dipende da configurazione, abilitazioni e collaudo del perimetro.

| Capacità del prodotto | Riscontro tecnico |
|---|---|
| Preventivo e prenotazione diretta | [API pubblica del Booking Engine](../Casazen.Web/Bookings/Controllers/PublicBookingsController.cs). |
| Pubblicazione su OTA e gestione tariffe | [Pubblicazione ARI Octorate](../Casazen.Infrastructure/Octorate/Calendar/CalendarPushService.cs) e [Price Adapter](../Casazen.Infrastructure/Pricing/Services/PricingAdapterService.cs). |
| Automazione della gestione del soggiorno | [Runtime delle routine](../Casazen.Infrastructure/Routines/Services/RoutineService.cs). |
| Rendicontazione e affitti lunghi | [Liquidazioni proprietari](../Casazen.Infrastructure/Owners/Services/OwnerAccountingService.Settlement.cs) e [scadenzario e canoni](../Casazen.Web/Leases/Controllers/LongRentRentsController.cs). |
| Catalogo, moduli e pagamenti | [Catalogo applicativo](../Casazen.Web/Billing/Controllers/CommercialCatalogController.cs) e [gateway SEPA](../Casazen.Infrastructure/Payments/External/StripeRentSepaGateway.cs). Il listino di progetto e le condizioni Stripe previste dal piano richiedono l’allineamento della configurazione. |

### Misurazione del pilota

Per ogni flusso si definiscono unità osservata, operazioni ripetitive eleggibili e criteri di esito. Si registra la situazione di partenza e poi si raccolgono gli stessi dati durante il pilota, distinguendo operazioni completate senza intervento, eccezioni risolte a mano e correzioni di risultati automatici. Il rapporto tra operazioni eleggibili completate correttamente senza intervento e operazioni eleggibili totali misura il tasso di automazione. Il confronto dei tempi per operazione e dei volumi osservati misura le ore risparmiate. Esiti e motivi di errore vanno riportati insieme alla percentuale, per distinguere automazione utile e trasferimento del lavoro alla correzione.

## 4. Modello commerciale e struttura economica

La base del ricavo è l’abbonamento. Host è pensato per singoli gestori. Agency copre il lavoro su più immobili, con accessi al portafoglio, gestione del team e portale proprietari. **Channel Manager e Booking Engine rientrano nel piano base**. AI operativa e SDI con conservazione sono moduli facoltativi. Le agenzie possono mantenere il fornitore di fatturazione elettronica già in uso. Lo scenario base esclude ricavi Host, ricariche oltre il consumo previsto e ricavi da servizi transazionali. I prezzi standard sono nel [listino](listino-prezzi.md). Il [preaccordo di design partnership](partnership-design-partner.md) definisce gli impegni del pilota. Le condizioni individuali si formalizzano negli ordini sottoscritti dalle parti.

Il Booking Engine prevede zero commissioni proprie sulle prenotazioni dirette. Il beneficiario sostiene i costi Stripe e Connect relativi ai propri incassi. CasaZen sostiene le commissioni sugli abbonamenti e sugli acquisti di servizi CasaZen. L’allineamento del flusso SEPA a questa regola è una condizione operativa per abilitarlo. [Stripe](https://stripe.com/it/pricing) · [Stripe Connect](https://stripe.com/it/connect/pricing)

Per ogni agenzia, il contributo incrementale è dato dal canone e dai moduli acquistati, meno il costo delle strutture collegate, il consumo attribuibile dei moduli, le commissioni sui canoni e ogni eventuale aumento di capacità. Il fisso Octorate è un costo unico di piattaforma. Si attribuisce una sola volta nel conto aggregato. Infrastruttura, AI e SDI vanno rivisti confrontando i budget con i consumi effettivi. Per quotare un portafoglio servono inoltre il mapping tra appartamenti e strutture fatturabili e il numero di partite IVA da gestire. [Costi e assunzioni](costi-servizi-esterni.md)

### Fornitori e fatturazione elettronica

I piani Business e Pro includono la fatturazione elettronica per una partita IVA. Il canone del piano assorbe la quota fiscale. Conteggiare una sola volta il ricavo dell’abbonamento. Il [listino](listino-prezzi.md#offerta-per-i-fornitori) distingue i documenti inclusi dalle ricariche. Durante l’iscrizione il fornitore può configurare il servizio e conferma l’acquisto separatamente. Chi mantiene il proprio gestionale può scaricare gli XML disponibili con tutti i piani.

I ricavi incrementali dipendono da partite IVA paganti, rinnovi e ricariche. Il costo variabile comprende attivazione, operazioni dell’intermediario, eventuali reinvii, conservazione esterna e commissioni d’incasso. Misurare separatamente richiesta di attivazione, pagamento confermato, delega, primo invio ed esito. Lo scenario di base a 36 mesi rimane invariato in attesa di dati osservati sulle adesioni dei fornitori.

### Marginalità e sostenibilità degli abbonamenti

La sostenibilità del piano dipende dai canoni. Per ogni incasso mensile il modello stima Stripe al 2,7% più 0,35 €. I contributi sotto riportati precedono il fisso Octorate, la capacità condivisa e il lavoro di assistenza.

| Abbonamento mensile | Ricavo | Costi incrementali | Contributo | Margine |
|---|---:|---:|---:|---:|
| Host, un immobile | 12,00 € | 1,67 € | 10,33 € | 86,1% |
| Agency Base, 25 appartamenti | 350,00 € | 34,80 € | 315,20 € | 90,1% |
| Agency con AI e SDI, 25 appartamenti | 394,80 € | 69,01 € | 325,79 € | 82,5% |

Per un Host singolo bastano 10,33 € al mese di assistenza per assorbire il contributo. Conviene privilegiare configurazione autonoma e supporto riutilizzabile. L’Agency completa aggiunge 10,59 € di contributo mensile rispetto alla Base con le riserve di consumo del piano. Le quote AI e SDI proteggono il margine solo se reinvii, ricezioni e costi effettivi vengono misurati. Con 100 fatture a 29,80 €, il modulo SDI raggiunge il 43% sul canone aggregato fino a 16,18 € di costo diretto. Se si spendono tutti i 25 € a budget, il margine del modulo scende al 13,4%.

**Pareggio senza il design partner.** Ai costi condivisi di lancio, 130 € di Octorate più 60 € di infrastruttura, una sola Agency completa copre i 190 € mensili. Due permettono di superare il 43%. Con tutte le licenze Pro, i costi condivisi salgono a 457,61 € e occorrono due Agency per il pareggio e tre per il 43%. La simulazione mantiene costante la capacità di lancio e considera solo i servizi esterni.

**Tenuta a fine primo anno.** Se il pilota cessasse e le due agenzie medie restassero, su 789,60 € mensili rimarrebbero 436,58 € (55,3%) con infrastruttura da 85 € e 168,97 € (21,4%) con tutti i Pro. La perdita del pilota renderebbe prioritario rinviare gli upgrade facoltativi. Il costo del lavoro e le spese societarie riducono ulteriormente questi importi. [Listino e margini per modulo](listino-prezzi.md)

### Abbonamenti fornitori e pacchetto AI

Con Free ogni fornitore personalizza la galleria fotografica, crea il catalogo, vende su CasaZen e riceve richieste dirette dal sito. Queste attività alimentano la rete senza generare canoni. Da **Smart** il professionista può acquisire clienti con un sito vetrina CasaZen oppure incorporare il Booking Engine nel sito esistente, anche usando entrambi. La vendita diretta è esente da commissioni CasaZen. Il modello remunera il sito autonomo e la prenotazione integrata con il canone e riserva le commissioni agli ordini idonei del circuito. Business e Pro aggiungono fatturazione e conservazione. L’AI opzionale assiste il fornitore nella scrittura di schede, risposte, traduzioni e preventivi.

| Piano | Canone mensile | Contributo diretto | Margine |
|---|---:|---:|---:|
| Smart | 6,90 € | 5,86 € | 85,0% |
| Business, 20 fatture | 12,90 € | 6,70 € | 52,0% |
| Pro, 50 fatture | 18,90 € | 8,79 € | 46,5% |
| AI opzionale da Smart, 2 milioni di token | 9,00 € | 7,44 € | 82,6% |

**Scenario a regime.** Su 50 fornitori ipotizziamo 20 Free, 10 Smart, 15 Business e 5 Pro. Se 6 dei 30 paganti acquistano anche l’AI, i canoni generano 357 € e l’AI 54 € al mese. Su **411 € di ricavi mensili**, dopo 163,27 € di costi incrementali, restano **247,73 € al mese (60,3%)**. A composizione costante per dodici mesi sono 4.932 € di ricavi e 2.972,80 € di contributo, prima di assistenza e costi comuni. L’esempio esclude ricariche, certificazioni e commissioni sugli interventi. La proiezione base a 36 mesi resta finanziata dagli abbonamenti Agency.

**Sostenibilità.** Per conservare il 43% sul portafoglio dell’esempio restano circa 71 € al mese per ulteriori costi attribuibili alla rete. Sul singolo Pro bastano circa 0,66 € di costo aggiuntivo per scendere sotto la soglia. Monitorare ore di supporto, consumo SDI, costo del sito e conversione da Free a pagamento prima di aumentare la spesa commerciale. [Ipotesi di costo](costi-servizi-esterni.md) · [Listino fornitori](listino-prezzi.md)

### Ricavi transazionali aggiuntivi

| Fonte di ricavo | Cosa paga il cliente | Come entra nel modello | Condizione per contabilizzarla |
|---|---|---|---|
| Creazione di contratti a canone concordato | Servizio a pratica. Il processo può includere preparazione del contratto ed eventuale percorso esterno. | Contratti acquistati × corrispettivo CasaZen per contratto, oppure quota CasaZen riconosciuta dal partner. Il contributo deduce fornitore, eventuale attestazione a carico di CasaZen, assistenza e costi sulle proprie transazioni. | Validare prezzo, perimetro del servizio, ruolo di CasaZen, fatturazione e remunerazione con il partner. L’attestazione, ove richiesta, ha un proprio soggetto competente. |
| Registrazione RLI | Pratica a gettone su richiesta. | Pratiche a pagamento × corrispettivo CasaZen. Il contributo deduce costo del provider e supporto. Tributi e bolli di spettanza del cliente vanno separati. | Validare deleghe, costo unitario, scarti, rimborsi e momento di fatturazione. RLI resta fuori dal canone e dal listino pubblico per ora. |
| Commissioni circuito fornitori CasaZen | Commissione CasaZen sugli interventi o ordini idonei pagati tramite il circuito, esposta prima della conferma. | Valore delle prestazioni idonee × aliquota contrattuale, al netto delle commissioni stornate. Il pagamento della prestazione spetta al fornitore. Il contributo deduce costi direttamente a carico di CasaZen e gestione di assistenza e contestazioni. | Definire base e aliquota, pagatore, trattamento IVA, ruoli e configurazione Stripe effettiva. Distinguere commissione CasaZen e costi del prestatore di pagamento. |

### Margine e sostenibilità dei servizi aggiuntivi

Per valutare ogni servizio usiamo il **43% di margine sul ricavo di competenza CasaZen** come soglia di confronto. Gli esempi sono simulazioni economiche, IVA esclusa. Prima di introdurre un prezzo occorre verificare la quota trattenuta, i costi del partner, le commissioni di pagamento, il tempo di assistenza e gli storni. Le proiezioni di base attribuiscono zero ricavi aggiuntivi a queste attività.

| Servizio | Esempio per operazione | Condizione per raggiungere il 43% |
|---|---|---|
| Canone concordato | Se il partner riconoscesse 30 € netti a CasaZen per contratto e le spese residue fossero 12 €, resterebbero 18 € (60%). | Su 30 € di ricavo, spesa massima 17,10 €. Verificare chi sostiene attestazione, assistenza e pratiche respinte. Se CasaZen vende direttamente, rifare il calcolo sul prezzo fatturato e sul costo del partner. |
| RLI a gettone | Con 12,90 € per richiesta al provider e un incasso separato al 2,7% più 0,35 €, servono almeno 24,41 € per pratica prima di assistenza e reinvii. | Con altri 3 € di costo medio per pratica, la soglia sale a 29,93 €. Verificare gli scarti a pagamento. Imposte e bolli a carico del cliente restano fuori dal calcolo. |
| Commissioni fornitori | Su 100 € di prestazione, un’aliquota ipotetica del 10% produce 10 € per CasaZen. Con 4 € di costi attribuibili restano 6 € (60%). | Restare entro 5,70 € di costi per ordine, compresi rimborsi di commissione, gestione reclami e oneri di pagamento a carico della piattaforma. Se il costo sale a 7 €, il margine scende al 30%. |
| Controllo a pagamento dei fornitori | È una prestazione distinta dalla commissione. Con 15 € di verifiche e lavoro per controllo, e lo stesso costo di incasso della RLI, servono almeno 28,27 € di ricavo unitario. | Includere il riesame delle prove e le eventuali ripetizioni. Confermare con il legale oggetto, durata e responsabilità prima di vendere il controllo. |

Per un incasso separato la soglia di prezzo si ottiene dividendo il costo diretto più 0,35 € per 0,543 e arrotondando al centesimo superiore. Per il circuito fornitori il costo dell’incasso dipende dal tipo di addebito e dal beneficiario. [Riferimento RLI](https://openapi.com/products/lease-contract-services-italy) · [Regole di commissione](../Casazen.Core/SupplierPayments/SupplierCommission.cs)

**Quanti ordini rendono sostenibile la rete?** Con 50 fornitori certificati, il 40% attivo e due ordini idonei al mese per fornitore attivo si ottengono 40 ordini. Nell’esempio sopra, su 4.000 € di prestazioni CasaZen ricava 400 € e trattiene 240 € prima dei costi fissi della rete. Con 150 € mensili di gestione dedicata, il pareggio richiede 25 ordini e il margine residuo su 40 ordini scende al 22,5%. Per mantenere il 43% dopo quei costi servono almeno 89 ordini al mese. Queste ipotesi vanno verificate nel pilota.

Ogni mese misurare pratiche pagate e concluse, costo per esito utile, quota di ordini pagati nel circuito, minuti di assistenza e storni. Per ciascuna linea, dividere i costi fissi dedicati per il contributo unitario positivo e arrotondare in alto per ottenere il volume di pareggio. Se il contributo è nullo o negativo, occorre rivedere prezzo o costo prima di aumentare i volumi.

Il codice contiene il percorso contratto e pratica per ConcordatoFacile, il servizio di registrazione RLI e il calcolo della commissione fornitori. Le decisioni su disponibilità commerciale e condizioni economiche vanno formalizzate prima di aprire ciascun servizio. [Canone concordato](../Casazen.Web/Concordato/Controllers/ConcordatoFacileController.cs) · [Registrazione RLI](../Casazen.Infrastructure/Leases/Services/RliRegistrationService.cs) · [Pagamenti del circuito fornitori](../Casazen.Infrastructure/SupplierPayments/Services/SupplierPaymentService.cs)

## 5. Acquisizione, onboarding e capacità operativa

L’acquisizione iniziale è guidata dal founder. La priorità sono agenzie che possono avviare un gruppo di immobili reali e hanno un referente per dati, processi e riconciliazione. La dimostrazione parte dai loro flussi operativi e dal tempo oggi dedicato a completarli. A chiusura del pilota, risultati misurati, configurazione riusabile e checklist di avvio sostengono le successive trattative.

| Fase | Attività | Condizione per avanzare |
|---|---|---|
| Qualificazione | Rilevare numero di immobili, sistemi in uso, eventuali moduli richiesti, attività manuali e referente operativo. | Un perimetro che si può avviare con i flussi supportati e un referente autorizzato. |
| Pilota e configurazione | Importare e riconciliare inventario e prenotazioni, verificare i mapping OTA, configurare ruoli, pagamenti e adempimenti richiesti. | Dati riconciliati, connettori verificati e scenari di errore gestibili dall’operatore. |
| Avvio del cliente | Formare il team sui flussi essenziali, verificare il primo ciclo di prenotazione e raccogliere le richieste di assistenza. | Il portafoglio può operare senza supervisione continua del founder. |
| Consolidamento | Confrontare tempi, uso dei moduli e costi effettivi. Riutilizzare la configurazione nei clienti compatibili. | Carico di onboarding e supporto compatibile con le ore disponibili. |

Il founder segue vendite, importazione, formazione e assistenza. Si misurano le ore di onboarding per portafoglio, il tempo di ripristino delle integrazioni, i ticket nei primi trenta giorni, il volume di eccezioni e la capacità residua settimanale. Se il supporto assorbe la capacità prevista, si ritardano gli avvii o si restringe il perimetro. L’eventuale supporto esterno deve essere approvato a budget. Il modello non considera come già disponibili ore di personale futuro.

### Community di fornitori CasaZen

CasaZen punta ad avere **almeno 50 fornitori certificati attivi e distinti in piattaforma entro la fine del terzo anno**. L’acquisizione parte nei territori in cui host e agenzie generano richieste di pulizia, manutenzione e altri interventi ricorrenti. Il founder si occupa del porta a porta presso operatori locali, raccoglie referenze tramite passaparola e abilita host e agenzie a invitare i fornitori con cui già lavorano. I primi portafogli aiutano a individuare categorie e zone dove la domanda può sostenere la rete.

Per il programma «Certificato CasaZen» il fornitore dovrà avere una scheda verificata, copertura e disponibilità dichiarate, requisiti documentali pertinenti alla categoria e un esito di onboarding registrato. La definizione e l’uso pubblico del badge sono soggetti a validazione legale. Il conteggio esclude profili duplicati, inattivi, sospesi e in verifica. Il funnel misura contatti per canale, inviti accettati, iscrizioni, verifiche concluse, fornitori attivi, richieste accettate e completate e ore dedicate dal founder.

Le tappe indicative sono **10 fornitori a fine anno 1**, **25 a fine anno 2** e **almeno 50 a fine anno 3**. Si privilegiano il riuso dei contatti esistenti, l’onboarding per gruppi locali e le referenze dei clienti. Il caso base non attribuisce commissioni o ricavi a questa attività e non prevede campagne a pagamento o personale dedicato. Le ore di reclutamento e verifica rientrano nella capacità del founder. Eventuali nuovi costi o ricavi richiederanno dati osservati e un aggiornamento del piano. [Flusso di business della rete fornitori](documentazione-business.md#6-community-e-rete-di-fornitori)

### Roadmap dei 36 mesi

| Anno | Avvii a modello | Portafoglio a fine anno | Priorità |
|---|---|---:|---|
| 1 | Design partner al mese 1. Due agenzie ai mesi 8 e 12. | 310 appartamenti | Firma e attivazione, verifica IP e mapping Octorate, primi cicli operativi e misurazione del pilota. |
| 2 | Tre agenzie ai mesi 16, 20 e 24. | 385 appartamenti | Rendere l’onboarding ripetibile, consolidare la riconciliazione e misurare uso e costi dei moduli. |
| 3 | Quattro agenzie ai mesi 27, 30, 33 e 36. | 485 appartamenti | Controllare capacità, continuità, costo per struttura e redditività del portafoglio. |

Il lancio è **web-first**. Nuovi costi per infrastruttura o distribuzione mobile sono fuori dal piano base. L’agenda di prodotto segue i risultati del pilota e i vincoli di attivazione, con priorità ai flussi che consentono di erogare e riconciliare il servizio venduto.

## 6. Piano finanziario

### Ipotesi

- Il mese 1 decorre dal go-live. La proiezione non ha una data di calendario indipendente dalla firma e dall’avvio del design partner.
- Ogni agenzia aggiuntiva porta in media **25 appartamenti** e rimane attiva. Le date della roadmap sono ipotesi e non un portafoglio già contrattualizzato. I ricavi decorrono dal mese di avvio.
- Lo scenario centrale assume che le nuove agenzie acquistino entrambi i moduli facoltativi nelle quote modellate. Ogni nuova agenzia acquista 4 milioni di token e 100 fatture mensili per una partita IVA. Il modulo SDI costa 16,90 € per 50 fatture più 12,90 € per il blocco successivo. Il pilota mantiene il canone fisso individuale per 36 mesi. Lo sconto del 30% sul listino aggiornato nel modello di preaccordo riguarda le nuove offerte. Stripe è stimato al 2,7% più 0,35 € per organizzazione al mese. Gli incassi di terzi e le rispettive commissioni restano fuori dal modello.
- Il costo Octorate usa un collegamento per appartamento e un solo fisso di piattaforma. Lo SDI assume una partita IVA per agenzia. Il budget infrastrutturale essenziale cresce da **60 a 145 €/mese**, con fasce intermedie da **85 e 110 €/mese**.
- L’IP fisso in uscita si prevede alla firma con Quokka, sul backend Railway. La configurazione Railway Pro è a budget. L’add-on Vercel non è incluso. Il piano resta sui servizi essenziali e passa a piani più capaci solo per necessità di consumo, affidabilità o ripristino verificata.
- OpenRouter Business con Mistral Small 4 è il percorso AI previsto per il pilota, subordinato alla prova dei flussi, alla verifica del perimetro dati e alle condizioni del fornitore. I costi AI inclusi nel piano sono budget, da aggiornare a consumo osservato.

### Conto economico aggregato

| Periodo | Ricavi | Costi dei servizi e infrastruttura | Contributo prima di imposte e altre spese | Contributo sui ricavi |
|---|---:|---:|---:|---:|
| Anno 1 | 33.720,96 € | 7.629,77 € | 26.091,19 € | 77,4% |
| Anno 2 | 46.749,36 € | 10.307,08 € | 36.442,28 € | 78,0% |
| Anno 3 | 63.725,76 € | 13.699,50 € | 50.026,26 € | 78,5% |
| **36 mesi** | **144.196,08 €** | **31.636,34 €** | **112.559,74 €** | **78,1%** |

![Ricavi e costi del piano essenziale nei primi tre anni](assets/ricavi-costi.svg)

| Voce di costo | Anno 1 | Anno 2 | Anno 3 | Totale 36 mesi |
|---|---:|---:|---:|---:|
| Octorate, fisso unico | 1.560,00 € | 1.560,00 € | 1.560,00 € | 4.680,00 € |
| Octorate, strutture collegate | 3.270,00 € | 4.095,00 € | 5.170,00 € | 12.535,00 € |
| Infrastruttura e servizi condivisi | 845,00 € | 1.245,00 € | 1.670,00 € | 3.760,00 € |
| AI | 288,00 € | 552,00 € | 896,00 € | 1.736,00 € |
| SDI e conservazione | 750,00 € | 1.575,00 € | 2.650,00 € | 4.975,00 € |
| Stripe sugli incassi CasaZen | 916,77 € | 1.280,08 € | 1.753,50 € | 3.950,34 € |

Gli importi annuali e cumulati sono arrotondati separatamente. Il dettaglio delle fasce di consumo e delle spese documentate è nel [prospetto dei costi](costi-servizi-esterni.md). Il dettaglio economico della singola partnership resta nel modello finanziario interno.

### Marginalità e ROI a 36 mesi

Il **margine di contribuzione** è il contributo diviso per i ricavi. Il **ritorno sulla spesa operativa** è il contributo diviso per i costi dei servizi e dell’infrastruttura. Per esempio, un ritorno del 100% significa che per ogni euro di spesa coperto dai ricavi resta un altro euro prima delle spese escluse.

| Periodo | Margine base | Margine Pro | Ritorno sulla spesa base | Ritorno sulla spesa Pro |
|---|---:|---:|---:|---:|
| Anno 1 | 77,4% | 67,9% | 342,0% | 211,0% |
| Anno 2 | 78,0% | 71,1% | 353,6% | 245,8% |
| Anno 3 | 78,5% | 73,5% | 365,2% | 276,8% |
| 36 mesi | 78,1% | 71,4% | 355,8% | 249,4% |

Con tutte le licenze professionali, i costi a 36 mesi salgono a **41.270,30 €** e il contributo scende a **102.925,78 €** a ricavi invariati. Ogni nuova agenzia media a regime genera 394,80 € al mese. Dopo circa 69,01 € di costi incrementali restano circa 325,79 € al mese, pari all’82,5%, prima degli eventuali aumenti di capacità condivisa. [Composizione dei costi](costi-servizi-esterni.md)

**ROI del progetto.** Per stimare il rendimento dell’investimento iniziale usiamo la formula (contributo cumulato − altre spese − investimento iniziale) / investimento iniziale. Il capitale iniziale effettivo è ancora da definire. Le simulazioni seguenti assumono un esborso iniziale una tantum, senza valore residuo e senza sovrapposizione con i costi operativi. Escludono imposte, compenso del fondatore e altre spese non quantificate. Con investimento nullo il ROI è indefinito.

| Investimento ipotetico | ROI base a 36 mesi | ROI Pro a 36 mesi |
|---|---:|---:|
| 5.000,00 € | 2151,2% | 1958,5% |
| 10.000,00 € | 1025,6% | 929,3% |
| 20.000,00 € | 462,8% | 414,6% |

Con 10.000 € investiti, ogni ulteriore spesa di 1.000 € nel triennio riduce il ROI di 10 punti percentuali. Aggiornare la simulazione con i costi di avvio e gestione confermati dal commercialista.

### Progressione dei costi operativi

| Fase | Appartamenti | Infrastruttura al mese | Costi operativi stimati al mese |
|---|---:|---:|---:|
| Go-live | 260 | 60,00 € | 590,89 € |
| Fine anno 1 | 310 | 85,00 € | 753,91 € |
| Fine anno 2 | 385 | 110,00 € | 985,94 € |
| Fine anno 3 | 485 | 145,00 € | 1.296,98 € |

La tabella fotografa i costi del mese indicato. Non rappresenta il totale annuale. La crescita dei costi segue strutture collegate e consumo previsto. Le fasce infrastrutturali sono tetti di budget e non passaggi di piano automatici. [Dettaglio mensile](costi-servizi-esterni.md)

### Sensitività e cassa

| Fattore | Effetto previsto | Decisione operativa |
|---|---|---|
| Adozione dei moduli inferiore al piano | Se solo le nove nuove agenzie tengono il proprio SDI e acquistano Base e AI, ricavi anno 3 **61.282,16 €**. Se acquistano soltanto il Base, **60.052,16 €**. | Misurare separatamente adozione, ricavo incrementale e costo realmente evitato. Le cifre indicate riguardano il ricavo e lasciano invariato il perimetro del pilota. |
| Infrastruttura più costosa | Con tutte le licenze professionali, **9.633,96 €** aggiuntivi nei 36 mesi, a parità di consumi e riserva. | Adeguare il budget a CPU, storage, backup, posta e livelli di servizio osservati. |
| Firma o incasso del design partner in ritardo | Slitta l’avvio del piano. Il primo anno ha una forte concentrazione sul design partner. | Evitare nuovi impegni ricorrenti prima della firma, salvo quelli indispensabili per la verifica. Confermare la fatturazione anticipata e la data di incasso. |
| Volumi inferiori o tempi di avvio più lunghi | I ricavi slittano mentre i costi comuni possono essere già attivi. Le attività di onboarding competono con assistenza e sviluppo per le ore del founder. | Ripianificare gli avvii e aggiornare mensilmente ricavi, ore di onboarding e costi impegnati. |

A fine mese 36 il portafoglio esprime **73.990,56 € annualizzati** alle condizioni del modello. Superare **100.000 € annualizzati** richiederebbe, a parità di design partner, altre sei agenzie medie e una maggiore capacità commerciale o operativa. I ricavi incassabili in un anno dipendono dalle effettive date di ingresso e incasso. I 100.000 € sono quindi uno scenario di crescita condizionato, distinto dal caso base.

Il contributo operativo aggregato non rappresenta utile netto o disponibilità sul conto. Il prospetto di cassa deve partire da saldo iniziale e impegni prima del go-live e distinguere date di emissione fattura, incasso, accredito Stripe e pagamento dei fornitori. Include inoltre imposte, spese societarie e consulenze, eventuali anticipi e spese del founder da documentare. Fino a quando questi dati e la prima fattura non sono confermati, il capitale iniziale richiesto resta da determinare.

## 7. Rischi e condizioni del lancio

| Rischio | Verifica e risposta |
|---|---|
| Dipendenza dal design partner | Firma, incasso e perimetro di attivazione precedono l’estensione dei costi. Il pilota produce evidenze riusabili nelle nuove trattative. |
| Mapping Octorate e sincronizzazione | Verificare che gli immobili corrispondano alle strutture fatturate e provare aggiornamenti, import e riconciliazione con IP autorizzato. |
| Pagamenti e SEPA | Confermare con Stripe costi e responsabilità di Connect. Rimuovere la commissione CasaZen esistente sul SEPA prima di abilitarlo secondo il nuovo modello. |
| Fatturazione elettronica | Verificare ciclo di trasmissione, ricezione, scarti, esportazione e conservazione prima di attivare il modulo SDI. Il cliente può mantenere il proprio fornitore. |
| AI e dati personali | Provare qualità, costi e segregazione dei dati per funzione. Verificare instradamento SEE, DPA e retention prima dell’impiego di dati reali. |
| Adempimenti fiscali, legali e operativi | Formalizzare responsabilità contrattuali, deleghe, trattamento dei dati degli ospiti, condizioni di servizio, IVA e gestione delle ricariche con i professionisti. |
| Copertura e qualità della rete fornitori | Monitorare fornitori certificati e attivi per categoria e territorio, tempi di risposta, completamenti e reclami. Aprire nuove zone in funzione della domanda e della capacità di verifica. |
| Continuità del founder | Misurare il carico per cliente, mantenere procedure ripetibili e contenere il numero di attivazioni simultanee. Il caso base presuppone sostenibilità personale senza compenso per 36 mesi. |

Prima di passare dal pilota alla vendita ripetibile servono quattro evidenze. Il design partner deve essere contrattualizzato e operativo sul perimetro concordato. La catena prenotazione, operatività e rendiconto deve essere riconciliabile. I flussi ad alto impatto devono rispettare i criteri tecnici e di conformità. Infine il founder deve poter sostenere le ore richieste dagli avvii e dal supporto, con costi e consumi rilevati. [Questionario per il commercialista](questionario-commercialista.md) · [Questionario per l’avvocato](questionario-avvocato.md)

## Fonti e lettura delle cifre

Le stime commerciali arrivano dal calendario di acquisizione del piano. Le ipotesi di spesa arrivano dal [prospetto dei costi](costi-servizi-esterni.md). Il [listino](listino-prezzi.md) documenta l’offerta standard, il [preaccordo](partnership-design-partner.md) il percorso di pilota, la [documentazione di business](documentazione-business.md) il modello operativo e la [documentazione tecnica](documentazione-tecnica.md) l’architettura e le condizioni di attivazione. I risultati qui riportati sono una proiezione a 36 mesi, distinta da contratti firmati e consuntivi.
