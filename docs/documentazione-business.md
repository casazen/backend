# CasaZen · Documentazione di business

**Versione 1.1 · Modello operativo, ruoli e flussi**

Verificato il 2026-12-15 su develop@fa8e624bf e sulle modifiche agli abbonamenti in corso di integrazione. La vendita della nuova offerta richiede la verifica del catalogo, del pagamento e dei moduli disponibili.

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

**Attivazione.** Alla conferma dell’abbonamento il workspace riceve le funzioni Base del [listino](listino-prezzi.md). AI operativa e SDI si possono aggiungere anche in seguito e richiedono conferma separata dell’acquisto. I contratti precedenti conservano le condizioni concordate. Per i nuovi clienti le condizioni precedenti sono riservate ai soggetti autorizzati. Se l’accesso operativo è sospeso, chi gestisce l’abbonamento può ancora regolarizzarlo. Il rinnovo dei soli consensi lascia invariati piano, ruolo e tipo di affitto.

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
- **Documenti fiscali.** Definire chi emette, qual è l’operazione di origine e quale regime applicare. Verificare dati e importi prima dell’emissione. Il Base comprende la preparazione dei documenti. Chi usa un proprio fornitore può continuare a usarlo. Con il modulo SDI verificare esito, scarto, correzione e disponibilità del documento conservato. A quota esaurita gli invii volontari attendono la ricarica. Ricezione ed esiti proseguono.
- **Archiviazione e accesso.** Conservare per categoria e periodo le evidenze necessarie. Concedere accesso al commercialista o al soggetto delegato secondo incarico e perimetro. Fare riferimento alle regole validate dagli incaricati.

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

Il gestore crea una richiesta per immobile con finestra e ambito. Il fornitore accetta o propone una variazione di importo o orario. L’operatore autorizza l’offerta, il fornitore esegue e documenta l’intervento, il committente controlla l’esito e viene riconciliato l’eventuale pagamento. Rifiuto, annullamento, ritardo e contestazione richiedono presa in carico e, quando possibile, riassegnazione. Se l’ordine è idoneo e pagato tramite il circuito CasaZen, l’eventuale commissione CasaZen è esposta prima della conferma e riconciliata separatamente dal compenso del fornitore, dai costi Stripe e dagli storni.

L’obiettivo commerciale è **almeno 50 fornitori certificati attivi e distinti** nell’orizzonte del piano. Si monitora per zona e categoria la copertura effettiva, insieme a richieste accettate, tempi di risposta, completamenti e reclami. [Business plan](business-plan.md) · [Gestione fornitori fidati](../Casazen.Web/Controllers/TrustedSuppliersController.cs) · [Richieste di intervento](../Casazen.Web/Controllers/ServiceRequestsController.cs)

## 7. Comunicazione, routine e continuità

Messaggi di servizio, campagne e recensioni hanno regole distinte. Per campagne e canali di marketing vanno controllati consenso, preferenze, opt-out e mittente. WhatsApp, dove abilitato, usa l’account del cliente. Il Base include la pubblicazione diretta su Facebook e Instagram dove supportata e con account collegato. Le routine configurano quando e come inviare promemoria, proporre azioni o aprire attività. Il gestore può lavorare manualmente quando la generazione AI non è attiva, il credito è esaurito o il caso richiede verifica.

Per monitorare l’operatività si usano ore per immobile e periodo, eccezioni e attese per processo, tempi di risposta e riconciliazioni aperte. Le modifiche commerciali passano attraverso simulazione e accettazione sul perimetro interessato, formazione e misurazione dopo l’avvio.
