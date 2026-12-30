<!-- prerelease -->
## MGU Plus 2.3.5 (beta, da provare in auto)

Root SSH e App Store (mgu-store) per le head unit BMW MGU iDrive 7, da un PC Windows. In italiano o in inglese, con la stessa grafica di NBT Companion.

**Da scaricare:** `MGU-Plus.exe` qui sotto (un solo file, niente da scompattare). Avvialo con "Esegui come amministratore". La guida è in `LEGGIMI.txt` nel repository.

SHA-256: `0000000000000000000000000000000000000000000000000000000000000000`

### Novità della 2.3.5
- Attivazione SSH: il registro riporta la tensione della batteria subito prima dell'attivazione e, se la MGU rifiuta la modalità debug (`A0 FD` = 01), anche subito dopo. Vale anche per "Apri SSH" da solo, che prima non la scriveva. Sono i dati che l'autore di idrive7-8-ssh-root chiede per capire il rifiuto (#105): non lo risolvono. È solo una lettura.
- README: la presentazione di MGU Plus non riporta più un vecchio numero di versione.

### Novità della 2.3.4
- Backup della codifica: un backup fatto dopo il flash, con la codifica già cancellata (CAFD FFFFFFFF), poteva risultare verificato e il ripristino lo sceglieva perché era il più recente. Ora non è mai verificato, il ripristino usa l'ultimo fatto con la codifica presente e il registro lo spiega. Vale anche per i backup già sul PC.
- Tolto l'avviso sul bootloader prima del flash: era sbagliato. Una X3 del 2023 con lo 030.016.006 ha prima rifiutato SSH e poi l'ha accettato, con lo stesso software (idrive7-8-ssh-root #105).
- Se la MGU rifiuta la modalità debug (`A0 FD` = 01) il registro dice di rifare "Flash + Apri SSH" completo: su quell'auto ha funzionato, ripetere solo "Apri SSH" no. È una sola auto e la causa non è nota.
- README: per backup e ripristino MGU Plus o E-Sys, non BimmerCode.
- Allineato a idrive7-8-ssh-root 1.4.1 e all'installer di mgu-store del 27/12.

### Novità della 2.3.3
- "Correggi chiave" usato come primo flash fa rifiutare SSH alla MGU e cancella la codifica per niente (idrive7-8-ssh-root #14): ora la finestra lo dice prima, e se succede il registro indica di fare "Flash + Apri SSH" invece di parlare del bootloader.
- Avviso sul bootloader più preciso: con 030.016.006 non esce sull'hardware 0000786B e 00005F31, dove il flash ha aperto SSH (#14, #6). Il testo dopo un rifiuto non indica più il downgrade con E-Sys come strada: non è provato.
- Riconosciuti da soli gli hardware 0000786B (X3 G01) e 00009537 (X3 M F98) con software 030.
- La finestra sta negli schermi dei portatili da 15.6 pollici (1366x768, e 1920x1080 con scala 150%) e il registro resta visibile. Con le scale 125% e 150% Windows ingrandisce la finestra intera, in proporzione.
- Il controllo delle versioni dello Store non chiede più i registri dei servizi, che non servono: è più veloce con il deploy tool 0.8.53 o successivo.
- Allineato all'installer di mgu-store del 26/12.

### Novità della 2.3.2
- MGU lente a rispondere: lettura della vettura (versioni, IP, batteria, errori), chiusura SSH e attivazione SSH aspettano la risposta vera. Prima, se la MGU diceva "attendi" (7F xx 78) o taceva per qualche decimo di secondo, il programma lo prendeva per un rifiuto o per una mancata risposta e poteva fermarsi. La sequenza del flash non cambia.
- Riconosciuto da solo l'hardware 0000786E con software 030 (iDrive 7, X3 G08 2023; idrive7-8-ssh-root #105).
- "Connetti vettura" segnala nel registro gli errori audio B7F87B (codifica audio non coerente) e B7F500 (microfono non calibrato) e dice cosa fare.
- Dopo il riavvio della MGU il registro dice "non letto" se gli errori non si leggono, invece di "assente".

### Novità della 2.3.1
- Backup della codifica: se la MGU rispondeva in ritardo, un blocco poteva mancare dal backup, che risultava comunque verificato. Ora il programma aspetta la risposta; se un blocco resta senza risposta il backup non è verificato e il registro dice quale. Consigliato rifare i backup fatti con le versioni precedenti, se la codifica è ancora quella originale.
- Ripristino della codifica: una risposta in ritardo a una richiesta precedente non viene più presa per quella successiva. Poteva fermare il ripristino con un errore falso.
- Il programma risponde al controllo di connessione del gateway ENET (alive check) invece di scambiarlo per una risposta della MGU.
- Prima del flash avvisa se il bootloader è uno di quelli che su altre auto hanno rifiutato la modalità debug dopo il flash (014.009.005, 030.016.006, 036.010.043; idrive7-8-ssh-root #97, #79, #62). È un avviso, non un blocco: su alcune auto con 030.016.006 SSH si è aperto.
- README: tolto il consiglio di aggiornare l'I-Step prima di iniziare, ritirato anche dall'autore di idrive7-8-ssh-root.

### Novità della 2.3.0
- Il controllo delle versioni installate ora legge soltanto (`status --read-only`). Prima usava `status` come root, che sulla head unit può anche riparare elenchi, servizi e app. Con un deploy tool più vecchio della 0.8.10 la sola lettura non esiste: il registro lo dice.
- Lo stesso controllo scrive nel registro anche: spazio libero sulla partizione di sistema (`/`) e su quella dei dati (`/var/opt`), con avviso se è poco; modalità sicura attiva; app sparite dalla head unit e motivo; su iDrive 7 la perdita dell'elenco che mostra le icone dello Store; su iDrive 8 lo stato della protezione delle app dopo i crash.

### Novità della 2.2.1
- "Nessun gateway ENET ha risposto": sotto il messaggio il programma scrive cosa vede Windows delle schede di rete via cavo (nessuna scheda, scheda scollegata, oppure collegata con il suo indirizzo) e cosa fare in ciascun caso. Nella issue #99 di idrive7-8-ssh-root la causa era l'adattatore USB del cavo, che Windows vedeva scollegato.
- Prima di installare lo Store il programma legge (solo lettura) lo spazio libero sulla partizione di sistema della MGU (`/`) e avvisa sotto circa 10 MB: lo Store ha bisogno di quello spazio e l'installazione può fermarsi (mgu-store #499). Non blocca nulla: decide l'installer.

### Novità della 2.2.0
- Ripristino automatico della codifica: se sulla MGU c'è già una CAFD diversa da quella del backup (identificativo o versione), non scrive nulla e indica di codificare HU_MGU da FA con E-Sys. Una CAFD `FFFFFFFF`, cancellata dal flash, non blocca (stesso controllo aggiunto da Bimmhacks).
- Ripristino a mano in RESTORE.txt e LEGGIMI con la procedura E-Sys indicata in idrive7-8-ssh-root #91: Read FA e Activate FA, lettura SVT, Detect CAF for SWE sulla CAFD di HU_MGU. Se c'è la CAFD del backup: Code, poi Code FDL col file `.ncd`. Se non c'è: l'ultima dell'elenco e Code (codifica da FA), poi le proprie modifiche a mano col `.ncd` come riferimento.
- Se la MGU rifiuta la modalità debug (`A0 FD` = 01), il registro riporta quanto emerso in idrive7-8-ssh-root #97: dipende dal bootloader (sullo stesso hardware 030.010.012 accetta, 030.016.006, 036.010.043 e 014.009.005 rifiutano), aggiornare l'I-Step non risolve; non ancora dimostrato.
- Il registro dell'installer di mgu-store (nuovo da mgu-store 031e0c0) finisce in `data\logs\mgu-store` accanto ai registri di MGU Plus, non più in `%LOCALAPPDATA%\mgu-store`.
- Controllato il codice dell'installer di mgu-store aggiornato (0c95f36): resta compatibile con MGU Plus (non chiede la chiave a mano, aspetta un'installazione già in corso sulla MGU fino a 60 minuti).

### Novità della 2.1.1
- Ripristino a mano allineato al README di idrive7-8-ssh-root: se dopo il flash la CAFD risulta `FFFFFFFF`, in E-Sys prima si inserisce la CAFD del backup, poi si scrive il file `.ncd` (il solo `.ncd` senza CAFD non si applica). Se E-Sys rifiuta la CAFD salvata (su iDrive 8 il software del flash può volerne un'altra versione), si codifica HU_MGU da FA e si rifanno a mano le proprie modifiche. Aggiornati RESTORE.txt, finestre, messaggio dello Store e LEGGIMI.
- Chiave SSH: con il VIN noto, se per quell'auto non c'è una chiave salvata, il programma non usa più quella di un'altra auto.
- Riconoscimento automatico anche dell'hardware iDrive 7 `0000786A` e `0000786C` con software 030 (visti su G30 LCI e G05 X5 45e nelle issue di idrive7-8-ssh-root). Con software 036 resta da confermare a mano.
- Ripristino della codifica: prima del riavvio legge la CAFD e la scrive nel registro (solo lettura, per capire subito se la MGU ha ripreso la codifica).
- Programmazione rifiutata (`7F 10 22`): il messaggio non dice più "quasi sempre tensione bassa". È una condizione dell'auto (succede anche a motore acceso): indica `CheckProgrammingPreConditions (31 01 02 03)` in E-Sys per sapere quale manca, e ISTA per cancellare la modalità trasporto (errore 026300) se compare dopo il tentativo.
- "Esci da programmazione": se la MGU resta sullo schermo blu, il flash si è fermato dopo aver cancellato il software e va riscritto con E-Sys; la funzione non cancella la modalità trasporto.

### Novità della 2.1.0
- Ripristino della codifica riscritto sulla sequenza che la MGU accetta, la stessa del motore di ripristino dell'app di riferimento (MGU Store Manager Installator 1.8.2) e della cattura ENET di una codifica HU_MGU pubblicata da Bimmhacks: sessione estesa `10 03`, sessione di codifica `10 41`, accesso `27 01` / `27 02` con la chiave M7F1 del flash, scrittura e rilettura di ogni blocco `0x3000-0x303F`, finalizzazione `31 01 0F 01`, abbinamento VIN `2E 37 FE`, riavvio `11 01`. Dopo il riavvio rilegge tutti i blocchi e li confronta col backup, poi cancella gli errori della MGU (`14 FF FF FF`). Tolti il `3E 80` prima di ogni scrittura e il ripiego con setCodingMode. Senza sessione di codifica o senza accesso non scrive nulla; al primo rifiuto o silenzio si ferma senza ripetere la scrittura. Resta sperimentale finché non è provato su un'auto.
- Il backup della codifica salva anche il file `CAFD_<id>_<v1>_<v2>_<v3>.ncd` (formato NCD, S-record), da caricare in E-Sys, BimmerUtility o Autel.
- Flash: se la MGU rifiuta la modalità di programmazione (`10 02`), il flash si ferma lì con un messaggio chiaro (quasi sempre tensione bassa) invece di arrivare a un errore `7F 27 7F` fuorviante (da idrive7-8-ssh-root).
- Nuovo pulsante "Esci da programmazione" (pagina Accesso SSH) per una MGU rimasta sullo schermo blu dopo un flash non riuscito: chiude la programmazione (`31 01 0F 0C 00`, `31 01 10 0F`) e la riavvia, senza scrivere nulla. Da riga di comando anche `enter-prog` / `exit-prog` (da idrive7-8-ssh-root).
- Il riavvio della head unit usa il comando attuale di mgu-store, che segna anche il riavvio richiesto: lo Store non resta su "Restart pending".
- Avviso prima del flash per le auto con impianto Harman Kardon o Bowers & Wilkins (errori `B7F87B` e `B7F500` se la codifica non torna completa).
- Testi: per il ripristino a mano E-Sys dal file `.ncd` al posto di BimmerCode.

### Novità della 2.0.0
- Riscritto in C# (.NET 8): un solo `MGU-Plus.exe`, senza Python e senza cartella `_internal`. Chiavi, certificati, immagini di flash e traduzioni sono dentro il programma.
- Stesse operazioni e stessi messaggi della 1.4.1. Prima dell'uscita il codice C# è stato confrontato con quello Python della 1.4.1: contratti di flash, chiavi di SecurityAccess, certificato di registrazione, chiavi SSH in tutti i formati, Store e codifica identici byte per byte; flash, registrazione, backup e ripristino della codifica e tutte le azioni rieseguiti contro una MGU simulata con gli stessi frame inviati e lo stesso registro (`tests/` e il workflow "Build, test and screenshots").
- I dati ora stanno in `%LOCALAPPDATA%\MGU-Plus\data` (log, backup della codifica, chiavi SSH per auto, diagnostica, impostazioni). Se `MGU-Plus.exe` parte dalla cartella della 1.x, backup e chiavi della 1.x vengono copiati lì da soli (mai spostati, mai sovrascritti).
- "Aggiornamenti" scarica il nuovo `MGU-Plus.exe`, ne controlla lo SHA-256 pubblicato da GitHub e la versione dentro l'exe, e riavvia il programma aggiornato. Le versioni beta (pre-release) restano segnalate con l'avviso.
- MGU Plus è anche un modulo di HU Suite Plus.

### Novità della 1.4.1
- Riconoscimento automatico esteso ai software più vecchi. La MGU iDrive 7 (hardware MGU18, HWEL 00005F3x) viene riconosciuta e impostata da sola per qualsiasi versione software (026, 030, ...), non più solo 030: il flash si basa sul bootloader (00003F36) e va su ogni I-Step, vecchio o nuovo. L'ID8 e gli hardware non ancora noti restano "da confermare" a mano (sul flash la variante sbagliata è pericolosa).

### Novità della 1.4.0
- Controllo della batteria. La tensione 12 V viene letta dalla centralina motore via ENET (OBD 01 42, sola lettura) e mostrata nella pastiglia "Batteria": verde ok, verde "caricabatterie" da 13,2 V, arancione sotto 12,4 V, rosso sotto 12,0 V, grigio se la centralina non risponde.
- Prima di Flash / Ripristino / Installa Store, se la tensione è sotto 13,0 V, un avviso ricorda di collegare un caricabatterie; puoi procedere comunque (scelta tua).
- Monitor dal vivo: a riposo e collegato la tensione si aggiorna ogni ~10 s. Durante il flash/codifica la legge l'operazione stessa sulla sua sessione (nessuna seconda connessione mentre si flasha).

### Novità della 1.3.8
- Un unico strumento `Diagnostica-e-Cattura-ESys.bat` nello zip: legge la vettura (sola lettura, come prima) e, se stai per ricodificare con E-Sys, registra il traffico ENET con pktmon (già in Windows 10/11, niente da installare) così si ricava la sequenza esatta della codifica. Report e registrazione finiscono nella stessa cartella data\diagnostica.

### Novità della 1.3.7
- Riconoscimento automatico della variante: a "Connetti vettura" la MGU ID7 viene impostata da sola dai dati (bootloader 00003F36, software 030); la ID8 viene segnalata ma BDC3/BCP lo confermi tu, perché sul flash la variante sbagliata è pericolosa.
- Nuovo "Diagnostica completa" (pagina Collegamento) e avvio da riga di comando `MGU-Plus.exe --diagnostica`: legge tutto in sola lettura (variante, VIN, IP, SVK completo, CAFD, seriale, identificativi 0xF100-0xF1FF, errori) e salva un report in data\diagnostica. Nessuna scrittura.
- Nello zip c'è `Diagnostica-Vettura.bat`: doppio clic, legge la vettura e apre il report da inviare.

### Novità della 1.3.6
- Pulsante "English" / "Italiano" nell'intestazione, come in NBT Companion: cambia la lingua di tutta la finestra (pagine, messaggi e log) senza perdere campi, pagina aperta e log. La scelta resta ai prossimi avvii.

### Novità della 1.3.5
- Grafica allineata a NBT Companion: stessi colori, intestazione con logo e "by DeathWalkeR", pastiglie di stato in alto (vettura, SSH, codifica, Store, operazione in corso), pagine a sinistra (Collegamento, Accesso SSH, Codifica, App Store), pulsanti arrotondati, log completo in basso.
- Backup e ripristino della codifica hanno una pagina tutta loro.

### Novità della 1.3.4
- Nuovo logo di MGU Plus, nell'intestazione e nell'icona del programma.
- Nell'intestazione la firma "by DeathWalkeR".

### Novità della 1.3.3
- Se la MGU riporta un bootloader diverso da quello del backup, il programma rilegge le versioni dopo 10 secondi prima di fermarsi (una lettura fatta mentre la MGU si sta ancora avviando può non essere quella definitiva). Se è ancora diverso si ferma senza mandare niente alla MGU, mostra le due versioni e non dà per scontato che sia stata aggiornata.

### Novità della 1.3.2
Correzioni del ripristino della codifica dopo la prima prova su una MGU ID7 vera:
- Accesso di sicurezza: usa subito il livello 0x01, l'unico che la MGU accetta (lo 0x11 viene rifiutato).
- Se la MGU non risponde a una scrittura, il programma rilegge il blocco: se è già scritto prosegue, altrimenti passa in modalità codifica come E-Sys (setCodingMode e riavvio) e riprova una volta. Attesa per ogni scrittura portata a 30 secondi.
- Controllo dell'unità anche sul numero di serie, oltre a VIN e hardware.
- Se la MGU è stata aggiornata a un'altra versione dopo il backup (bootloader diverso) il ripristino si ferma e lo spiega: in quel caso la codifica va rifatta da FA (VO) con E-Sys. Il modulo software riscritto dal flash di debug è atteso e non blocca.

### Novità della 1.3.1
- "Aggiornamenti MGU Plus" segnala anche le versioni beta (pre-release), con un avviso che non sono ancora provate in auto.

### Novità della 1.3.0
- **Ripristino della codifica senza E-Sys (SPERIMENTALE):** riscrive sulla MGU, via ENET, i blocchi del "Backup codifica" di quella stessa auto, li rilegge uno per uno e si ferma al primo rifiuto; alla fine controlla che la MGU riporti di nuovo la sua CAFD. Va provato con BimmerCode o E-Sys a portata di mano.
- Prima del flash, se manca il backup della codifica per quel VIN, il programma lo propone e lo fa da solo; dopo il flash propone il ripristino.
- Mentre legge le versioni di mgu-store da GitHub lo dice nel riquadro, e se non ci riesce spiega perché.

### Novità della 1.2.2
- Tolto il campo della chiave SSH: il programma usa da solo la chiave giusta, non c'è niente da scegliere.

### Novità della 1.2.1
- All'avvio legge subito da GitHub le ultime versioni di mgu-store e le mostra nella tabella, senza aspettare la vettura.
- iDrive 8 indicato come sperimentale (intestazione e tipo MGU): il root SSH lo supporta, lo Store è provato solo in emulatore.

### Cosa fa
- **Connessione vettura:** via cavo ENET o hotspot Wi-Fi dell'auto; legge VIN, IP, seriale e hardware della MGU.
- **Accesso SSH MGU:** Flash + Apri SSH, Apri SSH, Correggi chiave, Backup codifica (sola lettura), Disattiva SSH.
- **Applicazioni MGU:** versioni installate contro le ultime pubblicate, Installa / Aggiorna, Rimuovi Store, Riavvia MGU, Controlla aggiornamenti GitHub.

### Da sapere
- Il flash cancella la codifica della head unit: va ripristinata (dal programma, sperimentale, oppure con E-Sys: CAFD del backup, poi file `.ncd`) prima di installare lo Store.
- mgu-store non è incluso: il suo installer ufficiale viene scaricato e verificato (SHA256) a ogni installazione, quindi si installa sempre l'ultima versione.
- Basato su [idrive7-8-ssh-root](https://github.com/cauliflowermossgrape/idrive7-8-ssh-root) v1.4.0 (pubblico dominio) e [mgu-store](https://github.com/robertnisipeanu/mgu-store) (GPL-3.0).
