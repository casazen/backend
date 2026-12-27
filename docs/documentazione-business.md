# CasaZen · Documentazione di business

**Versione 1.19 · Modello operativo, ruoli e flussi**

Verificato il 2026-12-15 su backend `develop@d1e29459c`, frontend `develop@81ace249` e sulle modifiche agli abbonamenti in corso di integrazione. Il paragrafo [Lavori affidati a CasaZen](#lavori-affidati-a-casazen) è stato confrontato il 2026-12-25 con il codice del motore degli agenti. La disponibilità dei servizi dipende dalla configurazione dell’ambiente.

CasaZen supporta il lavoro di chi gestisce immobili in affitto breve e lungo. La piattaforma coordina inventario, distribuzione, soggiorni, adempimenti, incassi, fornitori e rendicontazione. L’unità organizzativa è il workspace. Ogni pratica ha un referente operativo, un perimetro di accesso e un esito verificabile.

| Ruolo | Compito nel processo |
|---|---|
| Host o gestore | Configura immobile, regole, vendite, ingresso ospiti, incassi e adempimenti di competenza. |
| Agency | Gestisce un portafoglio, assegna ruoli al team e risponde ai proprietari secondo i mandati. |
| Proprietario | Consulta immobili, operazioni e rendiconti autorizzati. Interviene dove previsto dal mandato. |
| Ospite o inquilino | Usa il portale per le azioni relative al proprio soggiorno o contratto. |
| Fornitore | Presenta disponibilità e offerta, prende in carico interventi e documenta la prestazione. |
| CasaZen | Fornisce software, integrazioni e supporto tecnico. Il contratto determina obblighi e livelli di servizio. |
| Provider o soggetto delegato | Elabora l’operazione di competenza e rilascia gli esiti previsti dal proprio servizio. |

Il [Business plan](business-plan.md) contiene strategia e proiezioni. Il [listino](listino-prezzi.md) disciplina piano e add-on. La [documentazione tecnica](documentazione-tecnica.md) descrive i contratti applicativi, i dati e i controlli.

## 1. Dalla vendita all’avvio operativo

1. **Qualificazione.** Raccogliere portafoglio, tipi di gestione, canali OTA, mandato sui singoli immobili, strumenti da mantenere e problemi da risolvere. Identificare i soggetti che incassano e i responsabili degli adempimenti.
2. **Ordine e accessi.** Il titolare sceglie Host o Agency, indica tipo di affitto, immobili e moduli, accetta i consensi e completa il pagamento. L’agenzia indica anche la propria denominazione. Per un pilota, fissare obiettivi e referenti nel [preaccordo](partnership-design-partner.md).
3. **Migrazione controllata.** Importare immobili, prenotazioni e regole. Riconciliare disponibilità, anagrafiche necessarie, mapping OTA, estratti e saldi iniziali. Identificare fonte e responsabile per ogni dato pregresso.
4. **Attivazione.** Provare una prenotazione, una variazione, un check-in e, se coinvolti, incasso, invio ufficiale e rendiconto. Usare integrazioni verificate e mantenere una procedura manuale per i casi fuori copertura.
5. **Accettazione e supporto.** Il referente cliente valida la checklist e prende in carico le procedure. Segnalazioni su dati, provider o software seguono il canale competente con periodo, identificativo ed esito atteso.

### Abbonamento e accessi

**Attivazione.** Alla conferma dell’abbonamento il workspace riceve le funzioni Base del [listino](listino-prezzi.md#cosa-comprende-il-base). Per gli affitti brevi il Base comprende i prezzi suggeriti, il configuratore dei prezzi e gli sconti per i soggiorni lunghi, sia per Host sia per Agency. AI operativa e SDI si possono aggiungere anche in seguito e richiedono conferma separata dell’acquisto. I contratti precedenti conservano le condizioni concordate. Per i nuovi clienti le condizioni precedenti sono riservate ai soggetti autorizzati. Se l’accesso operativo è sospeso, chi gestisce l’abbonamento può ancora regolarizzarlo. Il rinnovo dei soli consensi lascia invariati piano, ruolo e tipo di affitto.

**Team.** Host Base prevede di norma due posti, compreso il titolare. Agency Base prevede posti illimitati, portale proprietari e rendicontazione. L’amministratore assegna ruolo e immobili. Un invito valido riserva un posto fino ad accettazione, revoca o scadenza. Chi accetta opera nell’abbonamento del workspace e nei limiti del proprio incarico.

**Immobili.** Contano gli immobili attivi, esclusi quelli in pausa, eliminati o di prova. La pausa libera capacità e lascia invariato il canone. Per modificarlo, con abbonamento attivo o in prova e acquisti abilitati, aprire **Amministrazione › Fatturazione e piano › Immobili in abbonamento**. Indicare almeno un immobile e coprire tutti quelli conteggiati. Verificare il nuovo canone Base e selezionare **Aggiorna immobili**. Stripe calcola il conguaglio. I moduli restano invariati. Per creare o riattivare altri immobili attendere la conferma dell’aumento.

## 2. Affitti brevi · Vendita e soggiorno

| Passaggio | Decisione o regola | Esito ed eccezioni |
|---|---|---|
| Inventario e calendario | Il gestore pubblica unità, periodi vendibili, blocchi, prezzi e restrizioni. Distingue unità, annuncio e mapping sul canale. | Disponibilità verificata nel PMS e sui canali connessi. Gli scarti di mapping richiedono correzione prima di ampliare il perimetro. |
| Revenue Management | Il gestore rivede stagionalità, tariffe giornaliere e proposte del Price Adapter. Applica le cifre approvate per le notti interessate. | Il nuovo prezzo entra nel preventivo e nella distribuzione secondo contratto del canale. Prenotazioni già concluse mantengono le proprie condizioni. |
| Prenotazione | La diretta nasce da disponibilità e preventivo aggiornati. Quella OTA si importa dal canale di origine. Manuale o iCal possono avere meno informazioni. | La prenotazione diventa operativa secondo pagamento o approvazione prevista. Per modifiche e cancellazioni, verificare fonte, policy e delega. |
| Preparazione arrivo | Il gestore configura guida e accesso, invia il link e controlla eventuali eccezioni su identità, pagamento o presenza. | L’ospite completa il proprio percorso. L’accesso si rilascia quando risultano soddisfatte le condizioni del soggiorno. |
| Soggiorno e chiusura | Messaggi, extra, interventi, late checkout e reclami seguono i canali di competenza. | A fine soggiorno verificare pagamenti aperti, pulizia, esiti di invio e documenti. Le controversie sul soggiorno passano a gestore o OTA, i problemi applicativi al supporto CasaZen. |

## 3. Adempimenti e fiscalità operativa

- **Presenze.** I dati del check-in alimentano il processo di adempimento. Il gestore verifica completezza, soggetto trasmittente e ricevute. Il flusso può essere diretto, in export o manuale secondo territorio e copertura. Uno scarto resta aperto fino a gestione e riscontro.
- **Imposta di soggiorno.** Rilevare regole territoriali, esenzioni e numero di notti. Verificare chi ha incassato l’imposta, le rettifiche e quanto versare. Tenere distinti incasso e versamento.
- **Documenti fiscali.** Definire chi emette, qual è l’operazione di origine e quale regime applicare. Verificare dati e importi prima dell’emissione. Il Base comprende la preparazione dei documenti. Chi usa un proprio fornitore può continuare a usarlo. Con il modulo SDI verificare esito, scarto, correzione e disponibilità del documento conservato. A quota esaurita gli invii volontari attendono la ricarica. Prosegue la verifica degli esiti. Per il canale Openapi dei workspace occorre verificare separatamente ricezione e conservazione esterna prima della vendita.
- **Archiviazione e accesso.** Conservare per categoria e periodo le evidenze necessarie. Concedere accesso al commercialista o al soggetto delegato secondo incarico e perimetro. Fare riferimento alle regole validate dagli incaricati.

### Conservazione delle fatture emesse da CasaZen

In **Console staff → Impostazioni → Fatturazione CasaZen**, il super admin può indicare un servizio esterno già attivo oppure scegliere **Openapi**, verificare la partita IVA e confermare costi e attivazione. Il [canone di Openapi](https://openapi.it/prodotti/fatturazione-elettronica) decorre dal 2027-01-01 ed è di **30 € + IVA all’anno per partita IVA**, con rinnovo automatico a gennaio. Si aggiunge il costo di ogni importazione. Cambiare modalità non disdice il servizio. Le offerte per host, gestori e fornitori restano separate.

Con Openapi il super admin apre il dettaglio di una fattura emessa, anche se non recapitata, e conferma il costo per conservare l’XML originale senza un nuovo invio allo SdI. In caso di dubbio verifica l’esito prima di riprovare. La sandbox non ha valore fiscale. Prima dell’uso reale occorre validare il servizio e verificare la ricevuta di conservazione.

## 4. Incassi e rendicontazione Agency

Ci sono tre percorsi economici distinti. CasaZen fattura l’abbonamento e i propri servizi al cliente. Il gestore o altro beneficiario incassa soggiorni e canoni attraverso il proprio flusso Stripe o con un pagamento esterno registrato. Il fornitore riceve il compenso della propria prestazione secondo ordine e configurazione. Il modello commerciale assegna al beneficiario i costi del proprio incasso. L’abilitazione di ogni flusso dipende dalla verifica sul tipo di addebito e sulle condizioni provider.

1. **Definire il mandato.** Registrare proprietà, quote, decorrenza, compenso, spese ammesse, ritenute, deleghe e permessi del proprietario. Usare la versione valida per il periodo.
2. **Raccogliere e riconciliare.** Associare prenotazioni, movimenti, commissioni OTA, spese e rettifiche al periodo e alla valuta corretti. Separare lordo, netto, imposte e depositi. I movimenti senza riscontro rimangono in eccezione.
3. **Controllare e pubblicare.** Preparare il rendiconto come bozza. L’operatore approva e rende consultabile la versione del periodo. Le rettifiche vanno tracciate.
4. **Regolare il saldo.** Emettere i documenti pertinenti secondo ruolo e delega. Disporre o registrare il pagamento autorizzato e riconciliare la prova. Rendiconto approvato, fattura emessa e saldo pagato sono evidenze distinte.

Per una contestazione, raccogliere ordine o prenotazione, politica applicabile, eventi del provider ed evidenze del movimento. Gestore o fornitore gestisce il merito della prestazione, il beneficiario segue dispute e rimborsi con il prestatore e CasaZen prende in carico eventuali problemi software secondo contratto. [Quesiti sulla ripartizione delle responsabilità](questionario-avvocato.md)

## 5. Affitti lunghi · Dal contratto alla chiusura

1. Il gestore prepara o importa il contratto con locatore, conduttori, scadenze, rate e regole. Concorda firma, documenti, garanzie e delega. Il contratto a canone concordato segue il percorso di preparazione, verifica territoriale e, quando applicabile, attestazione. La pratica RLI è un servizio a gettone su richiesta. Il gestore valida la delega e verifica l’esito di registrazione.
2. Il contratto alimenta le scadenze. Il gestore rileva pagamenti Stripe o bonifici e riconcilia canoni, arretrati, deposito e spese. Una rata fallita richiede verifica e sollecito secondo le regole del contratto.
3. L’inquilino vede contratto e scadenze autorizzati e può aprire richieste di manutenzione. Il gestore decide se convertire una richiesta in un intervento.
4. Rinnovo, proroga, disdetta e uscita richiedono controllo di date, adempimenti e importi finali. Al termine riconciliare conguagli, restituzione del deposito e accessi.

## 6. Community e rete di fornitori

Il fornitore entra con contatto diretto sul territorio, passaparola oppure invito da parte di host e agenzie che già ci lavorano. Si raccoglie una scheda con identità professionale, aree coperte, categorie e disponibilità. Il programma **Certificato CasaZen** prevede una verifica documentata definita dalla piattaforma per la specifica categoria. Un invito o lo stato di fornitore fidato di un workspace non comportano il rilascio del badge. Modalità, criteri pubblici e formulazione del badge vanno validati prima del lancio.

Il gestore crea una richiesta per immobile con finestra e ambito. Con il flag `ServiceRequestWithoutProperty` attivo può chiedere un intervento anche senza immobile né prenotazione, indicando a parole il luogo (obbligatorio per lavori sul posto, consegne e noleggi); questa richiesta è dell’organizzazione e la vedono solo i membri che hanno accesso a tutti gli immobili. Può rivolgersi ai propri fornitori, senza Garanzia CasaZen, o a quelli del marketplace: CasaZen non verifica la zona coperta dal fornitore, non coinvolge fornitori di riserva e avvisa titolare e amministratori dell’organizzazione. Il fornitore accetta o propone una variazione di importo o orario. L’operatore autorizza l’offerta, il fornitore esegue e documenta l’intervento, il committente controlla l’esito e viene riconciliato l’eventuale pagamento. Rifiuto, annullamento, ritardo e contestazione richiedono presa in carico e, quando possibile, riassegnazione. Se l’ordine è idoneo e pagato tramite il circuito CasaZen, l’eventuale commissione CasaZen è esposta prima della conferma e riconciliata separatamente dal compenso del fornitore, dai costi Stripe e dagli storni.

**Prova del lavoro.** Con il flag `ServiceWorkProof` attivo, quando il gestore chiede un servizio vede la lista predefinita della categoria e può aggiungere fino a 8 punti suoi. CasaZen fissa la lista all’invio della richiesta, così il fornitore sa cosa deve fare prima di accettare. Il fornitore spunta le voci dal telefono e scatta le foto richieste dal tipo di prestazione. Per chiudere servono tutte le voci spuntate oppure il motivo di quelle rimaste aperte, e le foto richieste: il resoconto scritto non le sostituisce.

| Tipo di prestazione | Categorie | Cosa serve per chiudere |
|---|---|---|
| Lavoro sul posto | pulizie, manutenzione, idraulica, elettricista, giardinaggio | almeno 1 foto di com’era all’arrivo, la lista, almeno 2 foto del lavoro finito scattate dopo l’inizio |
| Consegna | lavanderia, biancheria | la lista e almeno 1 foto della consegna |
| Noleggio | noleggio | la lista e almeno 2 foto del mezzo alla consegna |
| Evento | eventi | la lista e almeno 1 foto dell’allestimento |
| Servizio agli ospiti | check-in, escursioni | la sola lista, con l’orario di ogni voce: nessuna foto degli ospiti |

Il committente vede nella scheda dell’intervento le voci con l’orario e le foto divise tra prima e dopo. Gli interventi già avviati mantengono la lista con cui sono partiti. Colazioni e servizi di bar non sono una categoria del catalogo: prima di definirne la prova serve una decisione di prodotto.

**Contestazione e rimborso.** Quando il gestore sceglie un fornitore dal marketplace CasaZen, paga in app e aggiunge al prezzo del fornitore la Garanzia CasaZen del 10%; non la pagano i fornitori portati dal gestore né i clienti diretti della vetrina ([listino](listino-prezzi.md#pagamenti-con-stripe)). Con un pagamento tramite CasaZen il denaro resta trattenuto per la finestra di garanzia, 24 ore dalla prestazione nella configurazione predefinita. In questo periodo il committente conferma che è tutto a posto oppure segnala un problema. La segnalazione sospende il pagamento fino alla decisione della piattaforma, che valuta anche lista e foto e può disporre un rimborso. Il committente, gestore o cliente privato della vetrina, indica se chiede di rifare il lavoro o un rimborso e allega fino a tre foto; il fornitore può rispondere offrendo di tornare e il committente accetta o rifiuta l’offerta. Dove è attiva, una prima lettura dell’AI propone o applica la decisione dopo alcune ore; ciascuna parte può chiedere che decida una persona dello staff, e se lo staff non decide nel tempo previsto resta valida la decisione annunciata. Con un fornitore invitato dal gestore e pagato fuori da CasaZen la prova del lavoro resta visibile, ma contestazione e rimborso si concordano direttamente con il fornitore.

**Prove e prima lettura dell’AI.** Quando le funzioni sono attive, chi segnala un problema indica cosa chiede: un nuovo passaggio, un rimborso parziale o il rimborso totale. Ciascuna parte può allegare fino a tre foto. Il fornitore riceve la notifica sul telefono e può rispondere con un tocco, offrendo di tornare entro la giornata, oppure per iscritto. Lo staff di CasaZen vede in un unico pannello la segnalazione, la risposta, le foto di entrambe le parti e la prova del lavoro con gli orari. Un’AI propone una prima decisione leggendo solo testi e orari, senza le foto e senza i dati di pagamento. La decisione si applica da sola solo se lo staff ha attivato la decisione automatica, la confidenza raggiunge la soglia scelta, il fornitore ha risposto e l’eventuale rimborso rientra nel massimo fissato. In ogni caso prima diventa definitiva dopo alcune ore, e ciascuna parte può chiedere che la riveda una persona. Negli altri casi l’AI propone e decide lo staff.

L’obiettivo commerciale è **almeno 50 fornitori certificati attivi e distinti** nell’orizzonte del piano. Si monitora per zona e categoria la copertura effettiva, insieme a richieste accettate, tempi di risposta, completamenti e reclami. [Business plan](business-plan.md) · [Gestione fornitori fidati](../Casazen.Web/Suppliers/Controllers/TrustedSuppliersController.cs) · [Richieste di intervento](../Casazen.Web/ServiceRequests/Controllers/ServiceRequestsController.cs)

### Dalla vetrina alla prenotazione diretta del fornitore

Con Free il fornitore personalizza il profilo e la galleria fotografica, crea il catalogo e vende i servizi su CasaZen. Dalla pagina pubblica il cliente invia richieste dirette o domande di preventivo. Il fornitore può collegare questa pagina al proprio sito. Da **Smart**, anche in Business e Pro, il fornitore può usare il sito vetrina CasaZen, integrare il Booking Engine nel sito che possiede già oppure attivare entrambi. Le due superfici condividono catalogo, agenda e condizioni di prenotazione.

1. **Configurazione.** Il fornitore indica servizi, prezzi o modalità di preventivo, zone, durata, orari e regole di cancellazione. Personalizza immagini e testi, verifica l’anteprima e prova una richiesta dal sito.
2. **Richiesta.** Il cliente seleziona servizio, luogo e disponibilità. In tutti i piani può chiedere un preventivo e confermare l’email. Con il Booking Engine attivo può anche prenotare una fascia. La conferma del recapito e l’accettazione dell’intervento sono passaggi distinti.
3. **Esecuzione.** Il fornitore verifica la richiesta in agenda e gestisce proposte, modifiche o cancellazioni. Se una fascia è occupata, si offrono alternative. Prima del pagamento il cliente vede prezzi, fornitore e condizioni.
4. **Incasso.** L’acquisizione diretta, anche tramite la pagina Free, comporta zero commissioni CasaZen. I costi del circuito di pagamento restano al beneficiario. Un ordine originato nel marketplace mantiene le condizioni del circuito anche quando si conclude altrove.
5. **Chiusura.** Business e Pro includono rispettivamente 20 e 50 fatture mensili con conservazione. Il fornitore può mantenere il proprio gestionale fiscale. Al ritorno a Free si disattivano il sito autonomo e le nuove prenotazioni tramite Booking Engine. Restano galleria, catalogo, vendite, richieste dirette, pratiche aperte e accesso ai documenti dovuti.

**Pacchetto AI opzionale da Smart.** Il fornitore può preparare descrizioni, traduzioni, messaggi e preventivi partendo da catalogo e richiesta. Verifica e approva il contenuto prima di pubblicarlo o inviarlo. Il saldo è condiviso dall’organizzazione. A credito esaurito può ricaricare o continuare manualmente. [Piani e quote](listino-prezzi.md)

### Fatturazione dei fornitori

Il fornitore sceglie in fase di avvio se configurare la fatturazione elettronica o continuare con il proprio gestionale. Può cambiare scelta da Impostazioni. La registrazione non comporta addebiti per il modulo. Senza abbonamento attivo può esportare gli XML disponibili, compresi quelli delle prestazioni già fatturate.

Con Free e Smart il fornitore esporta gli XML. Business e Pro includono l’invio per una partita IVA, con quote e ricariche riportate nel [listino](listino-prezzi.md). In dev si collaudano le fatture in uscita. La conservazione resta esterna fino alla verifica del servizio a norma. Stripe conferma il pagamento prima dell’accesso al pannello. Per l’invio si richiedono anche un profilo italiano, una delega valida e il collegamento a Openapi. Il fornitore emette per il cliente della prestazione. CasaZen fattura separatamente i propri servizi al fornitore. Il fornitore può emettere una fattura libera e, quando necessario, una nota di credito collegata.

Con il servizio Openapi, Host e Agency acquistano il modulo SdI per singolo emittente dopo il pagamento del piano. Il checkout Base esclude la voce SdI e le sue ricariche. Chi gestisce più proprietari deve verificare titolo e autorizzazione per ciascuna partita IVA. Il credito di un altro emittente non è trasferibile. Il super admin gestisce il servizio da Impostazioni e può revocare il collegamento di una singola partita IVA.

## 7. Comunicazione, routine e continuità

Messaggi di servizio, campagne e recensioni hanno regole distinte. Per campagne e canali di marketing vanno controllati consenso, preferenze, opt-out e mittente. WhatsApp, dove abilitato, usa l’account del cliente. Il Base include la pubblicazione diretta su Facebook e Instagram dove supportata e con account collegato. Le routine configurano quando e come inviare promemoria, proporre azioni o aprire attività. Il gestore può lavorare manualmente quando la generazione AI non è attiva, il credito è esaurito o il caso richiede verifica.

**Automazioni di CasaZen.** Quando la funzione è attiva, chi gestisce tutta l’organizzazione può affidare a CasaZen la richiesta dei saldi delle prenotazioni dirette, il promemoria dei documenti agli ospiti e il rinnovo dei documenti dei proprietari. Con il modulo AI può far preparare anche la risposta alle richieste di prenotazione. Prima di attivarle vede che cosa avrebbero fatto nei casi passati. CasaZen può accettare una richiesta da sola solo se l’host lo sceglie e tutte le condizioni sono verificate; non rifiuta mai. Ciò che non riesce o non basta torna tra le attività dell’host.

Per monitorare l’operatività si usano ore per immobile e periodo, eccezioni e attese per processo, tempi di risposta e riconciliazioni aperte. Le modifiche commerciali passano attraverso simulazione e accettazione sul perimetro interessato, formazione e misurazione dopo l’avvio.

### Lavori affidati a CasaZen

Con il modulo AI, e quando la funzione è attiva, Host e Agency possono affidare a CasaZen un lavoro che si ripete. Il lavoro si chiama **flusso**. Per ogni caso, per esempio una pulizia tra due soggiorni, CasaZen apre un **incarico** e lo segue fino al risultato. [Listino](listino-prezzi.md) · [Come funziona](documentazione-tecnica.md#7-motore-degli-agenti)

1. **Scelta.** La persona scrive che cosa vuole con parole proprie, risponde a poche domande e vede la proposta prima di accettarla. Se un flusso fa già quel lavoro, CasaZen lo dice e propone di modificarlo.
2. **Prova.** Il flusso lavora sui casi recenti senza effetti e mostra che cosa avrebbe fatto. Poi si attiva.
3. **Lavoro.** CasaZen controlla i risultati sui dati, per esempio che il fornitore abbia accettato e che le foto ci siano. Non considera finito un lavoro solo perché qualcuno lo ha scritto.
4. **Conferma.** Le domande arrivano in **Da approvare**. Di partenza CasaZen chiede prima di spendere, scrivere a qualcuno o cambiare un prezzo. Chi gestisce può allargare i limiti, ma alcune azioni chiedono sempre un sì.
5. **Consegna.** Se manca un dato, il tempo finisce o qualcosa non torna, il caso passa a una persona con il motivo e i passi già fatti. La persona può rispondere, occuparsene o fermarlo.

I lavori già pronti coprono pulizie, soggiorni, adempimenti, prezzi, bonifici ai proprietari e nuove case.

| Lavoro | Che cosa fa CasaZen | Che cosa resta alla persona |
|---|---|---|
| Pulizie tra due soggiorni | Trova il fornitore abituale o un’alternativa, controlla accettazione e foto, avvisa l’ospite | Spese sopra il limite, casi a rischio, foto mancanti |
| Pagamento del fornitore | Quando il lavoro è finito controlla foto, lista e orario e prepara il pagamento con l’importo, senza usare credito AI | Sempre il pagamento |
| Notte in più | Legge la richiesta, verifica disponibilità e prezzo, prepara l’offerta | Il sì prima dell’offerta. Il soggiorno cambia solo se l’ospite accetta |
| Ricevute e ISTAT | Ogni sera confronta gli invii con le risposte di Questura e regione | Correzioni e nuovi invii |
| ISTAT del mese | Per ogni casa sceglie la strada possibile: invio diretto alla regione o attività per una persona. Poi controlla che cosa ha accettato la regione | La conferma prima dell’invio e i mesi che restano a mano. L’invio diretto è verificato solo per la provincia di Como |
| Prezzi con l’AI | Prepara la proposta notte per notte, con il prezzo di prima e di dopo | Sempre la conferma |
| Occupazione e soggiorno minimo | Dice come si vendono le prossime notti, trova i buchi che nessuno può prenotare e prepara notti minime, arrivi, partenze e sconti per soggiorni lunghi | Sempre la conferma |
| Campagne agli ospiti | Conta a chi si può scrivere e prepara una campagna, senza vedere nomi e indirizzi. Richiede il CRM | L’approvazione e l’invio |
| Bonifici ai proprietari | Prepara l’elenco dei bonifici e il file per la banca | Il pagamento |
| Nuova casa e guida | Chiede un dato alla volta e lo salva | Foto, documenti, credenziali e pubblicazione |

**Chi risponde.** Ogni flusso ha un responsabile e può fare solo ciò che quella persona può fare a mano. Se il responsabile lascia l’organizzazione il flusso passa a un amministratore, che riceve un avviso. L’host resta responsabile di prezzi, accordi con i fornitori e adempimenti.

**Strategia dei ricavi.** Il titolare e gli amministratori scrivono in Impostazioni come vogliono vendere: priorità tra riempire e difendere il prezzo, occupazione obiettivo, prezzo minimo e massimo di ogni casa, variazioni massime, limiti delle notti minime e periodi di domanda alta o bassa. Agenti e flussi restano dentro questi limiti e la conferma dice quante notti si sono fermate. Le modifiche fatte a mano non hanno limiti. La strategia non usa dati di mercato né dei concorrenti: decide sui dati dell’organizzazione.

**Prezzi.** I prezzi suggeriti e il configuratore sono nel Base e non consumano credito. I prezzi calcolati con l’AI e il flusso che li prepara richiedono il modulo AI e ne usano il credito.

**Richieste già viste.** Con il flag `AgentBuilderSkill` attivo CasaZen riconosce le automazioni più comuni e quelle che l’organizzazione ha già accettato. Una richiesta simile parte da lì: la proposta arriva prima e consuma meno credito. Conosce anche le situazioni tipiche di chi gestisce case e le richieste che CasaZen non può esaudire: in quel caso lo dice e propone un’alternativa. CasaZen impara anche dalle correzioni alla bozza, dalle risposte alle domande e dalle proposte rifiutate: la risposta dell’ultima volta torna come prima scelta, da confermare. Prova e conferma restano. La persona legge e cancella quanto imparato nella Memoria. Ciò che un’organizzazione accetta non serve mai a un’altra.

**Proposte più semplici.** Con il flag `AgentBuilderSkill` attivo CasaZen controlla ogni proposta prima di mostrarla. Usa l’AI solo dove serve capire un testo o decidere caso per caso. Riconosce gli errori di mestiere più comuni: preparare un pagamento prima di verificare il lavoro, avvisare che la casa è pronta prima della fine della pulizia, chiedere la pulizia quando è tardi per l’arrivo successivo. Permessi, limiti di spesa e conferme non cambiano.

**Memoria.** Con il flag `AgentMemory` attivo CasaZen ricorda ciò che la persona le dice, per esempio come lavora un fornitore o che cosa serve in una casa. Può anche notare un’abitudine e proporla: vale solo dopo un sì. Le voci si leggono, si correggono e si cancellano. Dati di salute, documenti, pagamenti e codici non si ricordano.

**Suggerimenti.** Con il flag `AutomationSuggestions` attivo, quando una persona ripete la stessa azione, CasaZen può proporre di occuparsene. Si può accettare, rimandare o rifiutare. Accettare apre la proposta e non attiva nulla da solo.

**Collegamenti ufficiali.** Per l’ISTAT, la Questura e gli altri servizi CasaZen usa i collegamenti ufficiali, con le credenziali che l’ente dà al cliente. Dove mancano, l’attività passa a una persona con i dati pronti.

**Siti collegati.** Con il flag `AgentBrowser` attivo un flusso può entrare in un sito che il cliente ha collegato, con la password del cliente o con la persona che completa l’accesso. Con il flag `AgentSpidAccess` attivo CasaZen può accedere con SPID solo con il consenso della persona titolare, che può toglierlo in ogni momento. Se quella persona lascia l’organizzazione il collegamento si chiude da solo. La prova dei consensi dati e tolti resta anche dopo l’eliminazione del collegamento. Un invio ufficiale chiede sempre la conferma. Un sito si può usare solo dopo una prova con un account reale. Questa funzione è in sospeso dal 2026-12-25 e spenta in ogni ambiente.

**Miglioramenti.** Con il flag `AgentImprovement` attivo, quando lo stesso errore si ripete CasaZen propone una versione migliore del flusso, provata sugli stessi casi. Non può cambiare importi, permessi o conferme.

**Meno AI.** Con il flag `AgentDistillation` attivo, quando un flusso fa sempre le stesse azioni CasaZen propone di farle da solo nei casi uguali ai precedenti, senza usare l’AI. La proposta mostra quanti token AI si usano per caso prima e dopo. Negli altri casi lavora l’AI come prima. Permessi, limiti e conferme restano gli stessi.

**Assistenti esterni.** Con il flag `AgentMcp` attivo chi usa già un proprio assistente AI può collegarlo a CasaZen, se un amministratore lo permette. L’assistente legge ciò che la persona può leggere e ogni azione aspetta un sì in **Da approvare**.

**Servizi esterni.** Con il flag `AgentWebhooks` attivo un flusso può avvisare un altro programma, per esempio il gestionale dell’agenzia. Solo un amministratore aggiunge e conferma l’indirizzo. I dati degli ospiti restano esclusi se l’amministratore non li include.

Dopo un aggiornamento di CasaZen i flussi continuano a lavorare. Se una modifica cambia ciò che il flusso fa o chiede, la decide il responsabile. Quando il credito AI finisce, il lavoro che lo richiede si ferma e lo si riprende dopo la ricarica.

### Punti da confermare sui lavori affidati

Stato al 2026-12-25.

- **Prove con servizi veri.** Finora i lavori sono stati provati solo con AI, siti e servizi simulati. Prima di proporli ai clienti serve una prova in un ambiente pubblicato, con un’AI vera. I siti delle regioni e gli assistenti esterni vanno provati con account reali.
- **Controllo tecnico dei flussi.** CasaZen può mandare a un servizio esterno i dati tecnici di funzionamento, senza contenuti di ospiti e fornitori. Grafana Cloud, nel piano gratuito, è solo una possibilità tecnica: l’invio non è mai stato provato e il fornitore non è fra i sub-responsabili dichiarati. Prima di usarlo con i dati dei clienti vanno confermati fornitore, regione dei dati e aggiornamento dell’elenco dei sub-responsabili.

### Verifica delle integrazioni

In **Console staff → Impostazioni → Integrazioni**, il super admin può aprire con un clic o da tastiera la descrizione di ogni voce di **Funzioni attive**. Le informazioni sono in sola lettura.

Quando lo stato di un servizio è **Da completare** o **Non funziona**, il super admin seleziona **Come risolvere** per aprire la finestra dei suggerimenti. CasaZen verifica di nuovo il servizio e consulta l’IA solo se il problema persiste. Se l’IA non è disponibile, appare un avviso. Il super admin decide come intervenire e può ripetere la verifica. CasaZen non applica modifiche automatiche e non consuma i crediti dei clienti.
