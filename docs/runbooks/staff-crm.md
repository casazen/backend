# CRM commerciale della console staff

La pagina `/app/admin/crm` usa il ruolo Admin e i dati di piattaforma. Le schede non appartengono alle organizzazioni clienti e non vengono importate nel CRM ospiti. Gli endpoint dei prospect sono sotto `/api/admin/staff-crm`.

## Prima attivazione

1. Applicare la migrazione EF `20261221130000_AddStaffProspects` allo schema dell'ambiente con la consueta procedura di rilascio. Il ruolo usato dall'API deve poter leggere e scrivere le tabelle protette da RLS. Non assegnare accesso ai ruoli client.
2. Distribuire API e frontend. Verificare che un utente non amministratore non abbia accesso. Aprire **Console staff → CRM commerciale → Importa** e scegliere il file privato `CasaZen-CRM-import.json`. Non pubblicarlo nel sito, nella cartella degli asset o nel repository. L'importazione conserva i record esistenti, scarta i duplicati per ID, email o WhatsApp e azzera le autorizzazioni in ingresso. Il foglio originale resta una fotografia, senza sincronizzazione automatica.
3. Controllare le schede pilota, annotare data, fonte e scopo della verifica per ciascun canale. L'autorizzazione per una singola risposta va tolta dopo l'uso. Il testo della prova è un'attestazione manuale dello staff. Non c'è verifica automatica dei registri di opposizione. Un numero pubblicato sul web non costituisce consenso.
4. Prima di abilitare l'invio verificare mittente, opt-out, gestione dei rifiuti, conservazione dati e modello su account di prova. Usare indirizzi e numeri propri, con messaggi singoli e poi con una piccola selezione. Non usare dati clienti per il collaudo.

## Configurazione solo sul server

- Per la coda servono PostgreSQL, Hangfire attivo e `StaffCrm__Enabled=true`. Il valore predefinito è falso. Sospendere la coda annullando le campagne in attesa prima di una manutenzione. Disabilitare la configurazione comporta l'esclusione dei messaggi che il job esamina mentre è disattivata.
- Per l'email configurare Resend con `Email__Provider=Resend`, `Email__ApiKey` e `Email__FromAddress` e `StaffCrm__ApiRoot` con l'origine HTTPS pubblica dell'API senza /api. Il mittente deve ricevere risposte. Il link di disiscrizione punta a `/api/staff-optout/{token}`. GET mostra la conferma, POST registra l'opposizione su tutti i canali. Non registrare il token nei log del proxy. Il messaggio viene inviato come testo con escape HTML, una copia per indirizzo. Inserire identità, firma e informativa nel testo.
- Per WhatsApp configurare `WhatsApp__Enabled`, `WhatsApp__PhoneNumberId`, `WhatsApp__AccessToken` e la versione Graph supportata. Impostare `StaffCrm__Template` e `StaffCrm__Language` con nome e lingua del template marketing approvato. In `StaffCrm__TemplateText` riportare esattamente il corpo approvato usando `{azienda}` per il parametro 1 e `{zona}` per il 2. Sono supportati modelli con due parametri testuali nel corpo, senza allegati o pulsanti dinamici. L'anteprima locale non verifica il catalogo Meta. Filtrare i destinatari per lingua. Gestire le risposte e gli STOP ricevuti dal numero aziendale, selezionando subito **Non contattare** nella scheda.
- La chiamata apre il gestore telefonico del dispositivo con `tel:` dopo il salvataggio della verifica. Registrare esito e prossima attività nella scheda.

## Coda e storico

Il job Hangfire `staff-crm-dispatch` esamina fino a 40 righe al minuto. Una campagna accetta al massimo 500 destinatari. La casella principale seleziona l'intero risultato filtrato, anche oltre la pagina visibile. Prima di confermare espandere le anteprime, verificare lingua, scopo e canale. L'ID di campagna evita ripetizioni del medesimo comando. Una nuova composizione crea una campagna distinta.

Una modifica alla scheda dopo la conferma esclude il messaggio ancora in attesa. Dallo storico si annullano solo i messaggi non ancora presi in carico. «Inviato» significa accettato dal provider e non garantisce la consegna. Per un esito incerto controllare il provider prima di riprovare. Nessuna ripetizione automatica di invii dubbi. Lo storico visualizza le 2.000 attività più recenti. Le tabelle contengono recapiti, note, testo dei messaggi e prove di autorizzazione. Limitare accessi e applicare i tempi di conservazione aziendali.

## Fornitori

In **CRM commerciale → Fornitori** creare le schede o importare un array JSON come quello seguente, sostituendo i dati di esempio. La scheda condivide con le agenzie il vincolo di unicità su email e WhatsApp. Le autorizzazioni vanno registrate dopo l'importazione. Nessuna migrazione ulteriore è necessaria.

```json
[
  {
    "id": "FOR-001",
    "supplier": true,
    "name": "TEST Pulizie Lago",
    "country": "IT",
    "area": "Como",
    "comuneCode": "013075",
    "segment": "cleaning",
    "email": "pulizie@example.org",
    "language": "IT"
  }
]
```

Per **Invito CasaZen** verificare l'autorizzazione email per lo scopo indicato. Selezionare un comune italiano dal catalogo ISTAT e una categoria da `/api/service-categories`. La nota personalizzata può occupare fino a 1.000 caratteri dopo le sostituzioni. Il servizio inviti della piattaforma genera il link personale e si occupa dell'email di registrazione. Lo stato «Invito creato» non prova la consegna. L'annullamento di una campagna riguarda le righe in coda, senza revocare link già generati. Aggiornare la pagina per vedere le adesioni. Lo stato mostra l'ultimo invito creato dal CRM per il recapito corrente. Per i contatti svizzeri restano disponibili i canali di primo contatto autorizzati.
