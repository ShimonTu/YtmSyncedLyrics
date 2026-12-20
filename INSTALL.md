# How to Install YTM Synced Lyrics

## Requirements
- **Macro Deck 3** on Windows, macOS (Apple silicon), or Linux ([installation guide](https://docs.macro-deck.app/guide/installation/))
- **.NET 10 runtime** (the plugin is packaged as framework-dependent for `net10.0`)
- **YouTube Music Desktop App 2.0.6 or newer** (v1 does not include the Companion Server)

---

## Step 1: Enable the Companion Server in YouTube Music Desktop App
1. Open **YouTube Music Desktop App**.
2. Go to **Settings → Integrations**.
3. Turn on **Companion Server** (leave the port at the default `9863`).
4. Turn on **Companion Authorization** so the plugin can pair on first launch. *(YTMDesktop automatically turns authorization back off once you approve the connection.)*

---

## Step 2: Install the Plugin in Macro Deck 3

### Option A: From the Macro Deck Store (Recommended once listed)
1. Open the **Macro Deck Store** (or search inside Macro Deck 3) for **YTM Synced Lyrics**.
2. Click **Install** and confirm in Macro Deck 3.

### Option B: Manual Install from GitHub Releases
1. Go to the [Releases page](https://github.com/ShimonTu/YtmSyncedLyrics/releases) and download the latest `.macroDeckPlugin` file.
2. Drag and drop the `.macroDeckPlugin` file into the **Macro Deck 3** window (or install it from Macro Deck's Extension Manager).
3. Because manually downloaded packages are unsigned (unlike Store-signed releases), Macro Deck displays a warning—confirm to finish installing.

> **Note on switching from manual to Store:** Once a Store-signed version is installed, Macro Deck blocks unsigned updates over it. Stick with Store updates once you switch.

---

## Step 3: Add the Widget & Pair
1. In Macro Deck 3, add the **YTM Synced Lyrics** widget tile to your deck.
2. Start playing a track in **YouTube Music Desktop App**.
3. When the authorization popup appears for **Macro Deck YTM Synced Lyrics**, click **Allow** within 30 seconds.
4. *(Optional)* Open the tile settings to adjust **Sync Offset (seconds)** if lyrics run slightly ahead or behind the audio.

---

## Output Variables
The plugin also publishes three variables you can reuse in your own buttons or layouts:
- `ytm_lyric_prev`
- `ytm_lyric_current`
- `ytm_lyric_next`

---

## Troubleshooting
- **Nothing shows on the tile:** Confirm YouTube Music Desktop App is version `2.0.6` or newer, is actively playing a song, and has **Companion Server** enabled on port `9863`.
- **No pairing popup appears:** Toggle **Companion Authorization** back on under **Settings → Integrations** in YouTube Music Desktop App, then restart Macro Deck 3 or wait for the next playback update.
- **Plugin won't start:** Confirm the **.NET 10 runtime** is installed on your computer.
- **Still not loading after an update:** Uninstall any older unsigned copy with a different package ID before installing a new release.

## Privacy & Network Access
- Connects only to `127.0.0.1:9863` (your own computer's loopback address) to read playback metadata.
- Stores your pairing token locally in your user app-data folder (`%APPDATA%\YtmSyncedLyrics\token.txt` on Windows).
- Sends only the track title and artist query to `lrclib.net` to look up synced lyrics.