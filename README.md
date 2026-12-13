# FFOnline Co-op Mod

Mod multiplayer co-op LAN per Final Fantasy III (3D Remake) su **OpenFF**.

## Installazione e avvio rapido (per gli amici)

Non serve installare Git né scaricare manualmente nuovi `.zip` a ogni aggiornamento:

1. Scarica o copia il solo file [`Launch_FFOnline.cmd`](dist/Launch_FFOnline.cmd) sul tuo PC (ad esempio nella stessa cartella dove tieni `OpenFF` e `Final Fantasy III (3D Remake)`).
2. Fai doppio clic su `Launch_FFOnline.cmd`:
   - Al primo avvio, se non li trova automaticamente accanto a sé, ti chiederà una sola volta il percorso della cartella di `OpenFF` e della cartella del gioco base.
   - Ad ogni avvio controlla automaticamente se esiste una nuova versione su GitHub, aggiorna la mod in `OpenFF\mods\FFOnline\` (preservando il tuo eventuale `fellowship.json` personale), la abilita in `loadorder.json` e lancia il gioco.

### Configurazione nome e connessione
- **Nickname**: apri `OpenFF\mods\FFOnline\fellowship.json` e inserisci il tuo nome in `"name"` (la porta `47474` deve restare uguale per tutti).
- **Da remoto**: collegatevi alla stessa LAN virtuale (es. Radmin VPN, ZeroTier o Hamachi). L'Host avvia con **Host Game**, gli altri entrano con **Join Game**.

---

## Pubblicare un aggiornamento (Host)

Dopo una modifica alla mod in `FellowshipMod\`, esegui:

- **`Publish_Mod.cmd`** (doppio clic o da terminale, opzionalmente passando un messaggio di commit).

Lo script compila `FellowshipMod`, genera `dist/FFOnline.zip` + `dist/mod.json`, crea il commit e fa `push` su GitHub.
