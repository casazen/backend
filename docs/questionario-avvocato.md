# CasaZen · Mandato di revisione legale e questionario

**Versione 2.0 · Quesiti aperti e testi da validare**

CasaZen è un SaaS per host e agenzie che gestiscono affitti brevi e lunghi. I flussi possono coinvolgere proprietari, ospiti, inquilini, fornitori, OTA e prestatori di pagamento. Il mandato riguarda la vendita del software, gli accordi di pilota e la ripartizione delle responsabilità sui singoli flussi.

## 1. Contratti di vendita del prodotto

1. **Contraente e modello B2B.** Quale soggetto deve firmare ordini, termini SaaS e preaccordi prima dell’avvio? Come verificare che host individuali e agenzie acquistino per fini professionali? Serve un percorso distinto se il cliente è consumatore? Quali lingue, leggi e fori usare per Italia, altri Stati UE e Svizzera?
2. **Pacchetto contrattuale.** Predisporre moduli d’ordine per Host e Agency, condizioni SaaS, allegati funzionali, SLA e supporto, DPA e allegato sicurezza. Definire prevalenza dei documenti, accettazione elettronica, conservazione della prova e approvazioni specifiche eventualmente richieste dagli artt. 1341–1342 c.c.
3. **Corrispettivi e durata.** Come regolare perimetro del piano base, canone per immobile, attivazione degli add-on, quote, ricariche, crediti non consumati, rinnovo, aumenti, riduzione del portafoglio, ritardi di pagamento e sospensione? Quali avvisi e termini servono per modifiche unilaterali, rinnovo e cessazione?
4. **Livelli di servizio e uscita.** Quali obblighi minimi assumere per disponibilità, supporto, correzioni, backup e ripristino? Come disciplinare manutenzione, dipendenze esterne, indisponibilità e portabilità? Verificare anche l’applicabilità di norme UE sullo switching e sulla restituzione dei dati, con tempi, formati ed eventuali limiti.
5. **Esclusioni e massimali.** Quale massimale aggregato è difendibile e quale base usare? Esaminare danno indiretto, lucro cessante, manleve proporzionate e relativi carve-out, inclusi dolo, colpa grave e obblighi inderogabili. Distinguere il danno dovuto ai dati o alle scelte del cliente dal danno riconducibile a un errore imputabile al SaaS.
6. **Design partner e proprietà intellettuale.** Validare gli effetti del [preaccordo](partnership-design-partner.md), le condizioni di passaggio al contratto SaaS, titolarità di codice e materiali, licenze, uso del feedback e consenso separato per marchio o referenze. Come firmare prima della costituzione senza promettere prestazioni o rappresentanza che il firmatario non può assumere?

## 2. Matrice delle responsabilità e testi per i flussi

Per ogni riga chiediamo una clausola contrattuale, un testo breve nella schermata interessata e, quando serve, una conferma tracciabile. Indicare il soggetto responsabile, la prova da conservare, eventuali limiti inderogabili e il caso in cui l’attivazione va bloccata.

| Flusso | Ripartizione da validare | Testo candidato da adattare e verificare |
|---|---|---|
| Fatturazione e SDI | Emittente, delegato, intermediario, conservatore, destinatario degli scarti. Distinguere compilazione, emissione, trasmissione ed esito del provider. | «Verifica intestazione, imponibile, aliquote e dati fiscali prima dell’invio. Il contribuente gestisce correzioni e scarti nei termini applicabili. CasaZen mette a disposizione la compilazione e, se attivata, la trasmissione tecnica tramite il servizio indicato.» |
| Rendicontazione e liquidazioni | Mandato dell’agenzia, provenienza dei movimenti, imputazione, arrotondamenti e saldo effettivo. Chiarire chi approva rettifiche e dispone i bonifici. | «Il rendiconto riepiloga i movimenti disponibili per il periodo. Il gestore verifica accrediti, commissioni, imposte e rettifiche prima di approvarlo e disporre pagamenti.» |
| Prenotazioni, rimborsi e controversie | Individuare controparte dell’ospite, ruolo di OTA, condizioni di cancellazione e soggetto che decide il rimborso. Tenere distinto il reclamo sul software. | «Per contestazioni sul soggiorno, cancellazioni o rimborsi, contatta il gestore indicato nella conferma o il canale di prenotazione, secondo le condizioni applicabili. Per problemi tecnici della piattaforma usa il canale di assistenza CasaZen.» |
| Pagamenti e chargeback | Stabilire chi è il beneficiario e chi sostiene fee, rimborsi, dispute e saldi negativi. Verificare responsabilità residue della piattaforma nel contratto Stripe e nei diversi tipi di addebito. | «Il pagamento è elaborato dal prestatore indicato. Il beneficiario gestisce rimborsi e contestazioni con il prestatore secondo le condizioni applicabili.» |
| OTA, disponibilità e tariffe | Validare responsabilità su inventario, mapping, modifiche del provider, ritardi, overbooking e approvazione delle tariffe. | «Prima della pubblicazione conferma disponibilità, tariffe e corrispondenza delle unità sui canali. Verifica le segnalazioni di mancato allineamento e applica le correzioni sul canale interessato.» |
| Adempimenti e locazioni | Stabilire soggetti obbligati, deleghe e prova dell’invio per Alloggiati, statistiche, imposta, eventuali flussi Svizzera, RLI e firme. | «Controlla i dati e l’esito di ogni trasmissione. Il soggetto tenuto all’adempimento gestisce gli scarti e, ove previsto, usa il canale alternativo entro la scadenza.» |
| Marketplace e servizi in struttura | Qualificare CasaZen, agenzia e fornitore della prestazione. Verificare obblighi verso l’acquirente, recensioni, reclami, commissione, trasparenza del prezzo e possibili obblighi di marketplace. | «Il servizio è prestato dal fornitore indicato nell’ordine. Le condizioni della prestazione e i riferimenti per assistenza e reclami sono disponibili prima della conferma.» |
| AI e automazioni | Distinguere bozza, raccomandazione e azione automatica. Definire i casi con approvazione umana e chi risponde di una configurazione o di un’esecuzione errata. | «Rivedi la proposta prima di pubblicarla o applicarla. Le routine abilitate eseguono le azioni nei limiti configurati dal gestore.» |

Chiediamo una procedura per eccezioni e controversie con presa in carico, conservazione delle evidenze, instradamento al soggetto competente, comunicazioni a ospite e cliente, tempi di risposta ed escalation. Per i casi transfrontalieri e B2C verificare rimedi, foro e informazioni obbligatorie.

## 3. Dati, privacy, sicurezza e fornitori

- Definire titolare, responsabile o contitolare per credenziali, ospiti, documenti d’identità, pagamenti, marketing e telemetria. Predisporre DPA, subresponsabili, istruzioni documentate, retention, cancellazione e assistenza per diritti e incidenti.
- Verificare base giuridica, minimizzazione, accessi e tempi di conservazione per check-in, documenti ospite e adempimenti. Stabilire quando servono DPIA, deleghe o informativa separata.
- Validare trasferimenti e accessi extra SEE per hosting, supporto e AI, strumenti di trasferimento e modalità di verifica del trattamento e del riuso dei dati. Definire dati ammessi nei prompt, informativa e supervisione.
- Verificare consenso, opposizione e messaggistica di servizio per email, WhatsApp e campagne, incluse evidenze di consenso e responsabilità sull’account del cliente.
- Definire le condizioni di iscrizione alla rete fornitori e il significato pubblico di «Certificato CasaZen». Quali criteri, evidenze, rinnovi, sospensioni e limiti di portata rendono il badge comprensibile? Quali testi usare per dichiarare il ruolo di CasaZen e distinguere la verifica privata da abilitazioni e attestazioni professionali?
- Per la creazione di contratti a canone concordato e le pratiche RLI, indicare responsabilità su dati, calcolo, attestazione, delega e registrazione. Definire quali prestazioni siano riservate e quali testi e passaggi autorizzativi usare.
- Verificare licenze dei provider, uso commerciale, trattamento delle credenziali e condizioni in caso di disservizio o recesso del subfornitore.

## 4. Consegna attesa prima del pilota

Richiediamo versioni approvate del contratto SaaS, dell’ordine, del DPA e del preaccordo, una matrice con clausola e testo UI per ciascun flusso e una lista di condizioni bloccanti con responsabile. Priorità a incassi, fatturazione, rendicontazione, gestione controversie, deleghe e dati ospite. Le formulazioni nella tabella sono materiale di lavoro per la revisione del legale.
