# How to Install YTM Synced Lyrics

## Requirements
- **Macro Deck 3** (`>=3.0.0-0`) on Windows, macOS (Apple silicon), or Linux ([installation guide](https://docs.macro-deck.app/guide/installation/))
- **.NET 10 runtime** (the plugin is packaged as framework-dependent for `net10.0`)
- **YouTube Music Desktop App 2.0.6 or newer** (v1 does not include the Companion Server)

---

## Step 1: Enable the Companion Server in YouTube Music Desktop App
1. Open **YouTube Music Desktop App**.
2. Go to **Settings -> Integrations**.
3. Turn on **Companion Server** (default port `9863`; if you use a custom port, set the same port in the widget's settings).
4. Turn on **Companion Authorization** so the plugin can pair on first launch. *(YTMDesktop automatically turns authorization back off once you approve the connection.)*

---

## Step 2: Install the Plugin in Macro Deck 3

### Option A: From the Macro Deck Store (Recommended once listed)
1. Open the **Macro Deck Store** (or search inside Macro Deck 3) for **YTM Synced Lyrics**.
2. Click **Install** and confirm in Macro Deck 3.

### Option B: Manual Install from GitHub Releases
1. Go to the [Releases page](https://github.com/ShimonTu/YtmSyncedLyrics/releases) and download the latest `.macroDeckPlugin` file.
2. Drag and drop the `.macroDeckPlugin` file into the **Macro Deck 3** window (or install it from Macro Deck's Extension Manager).
3. Because manually downloaded packages are unsigned (unlike Store-signed releases), Macro Deck displays a warning; confirm to finish installing.

> **Note on switching from manual to Store:** Once a Store-signed version is installed, Macro Deck blocks unsigned updates over it. Stick with Store updates once you switch.

---

## Step 3: Add the Widget & Pair
1. In Macro Deck 3, add the **YTM Synced Lyrics** widget tile to your deck.
2. Start playing a track in **YouTube Music Desktop App**.
3. When the authorization popup appears for **Macro Deck YTM Synced Lyrics**, click **Allow** within 30 seconds.
4. *(Optional)* Open the tile settings to configure **YTMDesktop Port** (default `9863`, shared across active tiles), **Sync Offset (seconds)** (`-15` to `15`), **Active / Secondary Lyric Size (% of tile)**, **Active / Inactive Lyric Color**, **Compact Mode (Current Line Only)**, **Show Offset / Match Badge**, **Show Plain Lyrics Fallback** (off by default), and **Auto-Scroll Plain Lyrics**.

---

## Step 4: (Optional) Add Deck Control Buttons
Add deck buttons and assign these actions under **YTM Synced Lyrics** to control timing, matches, and plain lyrics on the fly:
- **Lyrics Offset -0.25s**: shift lyrics 0.25 seconds later and remember the offset for the current track.
- **Lyrics Offset +0.25s**: shift lyrics 0.25 seconds earlier and remember the offset for the current track.
- **Lyrics Offset Reset**: reset the runtime offset to `0.00s`, clear the saved offset for the current track, and reset any plain-lyrics scroll nudge (any per-tile **Sync Offset** set in widget configuration remains applied on top).
- **Lyrics: Next Match**: cycle to the next alternate LRCLIB synced or plain/cover match when multiple matches are available.
- **Lyrics: Scroll Up / Scroll Down**: nudge auto-scrolling plain lyrics up or down by one line (or scroll manually when **Auto-Scroll Plain Lyrics** is disabled).

Combined offsets stay clamped between `-15.00s` and `+15.00s` and are remembered per track inside `MACRO_DECK_PLUGIN_DATA_DIRECTORY\track-offsets.json`. You can set a button label to `{ytm_lyric_offset}` to display the live runtime offset.

---

## Local `.lrc` Overrides
1. Open the **YTM Synced Lyrics** widget settings and click **Copy** next to **Local .lrc Override Folder** (on Windows, this defaults to `%APPDATA%\MacroDeck\plugins\io.github.shimontu.ytm-synced-lyrics\data\lyrics\`).
2. Paste the path into File Explorer / Finder and drop UTF-8 `.lrc` files (up to `512 KB`) directly inside that folder named `Artist - Title.lrc`, `Title - Artist.lrc`, or `Title.lrc`.

Matching is case-insensitive, strips `(Cover)` / `(feat.)` suffixes, and tolerates minor typos. Valid local `.lrc` files persist across Macro Deck restarts and plugin updates, take precedence over LRCLIB, work offline, and are detected automatically without restarting Macro Deck.

---

## Output Variables
The plugin publishes nine text variables you can reuse in your own buttons or layouts:
- `ytm_lyric_prev`: previous lyric line
- `ytm_lyric_current`: active lyric line (or status message)
- `ytm_lyric_next`: upcoming lyric line
- `ytm_lyric_offset`: live runtime sync offset (e.g. `+0.50s`)
- `ytm_lyric_match`: active match index and count (e.g. `1/3`)
- `ytm_track_title`: current track title
- `ytm_track_artist`: current track artist
- `ytm_is_playing`: `"true"` or `"false"`
- `ytm_lyrics_status`: `idle`, `disconnected`, `loading`, `synced`, `plain`, `instrumental`, `not_found`, `rate_limited`, or `error`

---

## Troubleshooting
- **Tile shows "Cannot reach YTMDesktop":** Confirm YouTube Music Desktop App is version `2.0.6` or newer, is running with **Companion Server** enabled, and that the widget's **YTMDesktop Port** matches the port configured in YTMDesktop (default `9863`). The plugin retries automatically with backoff while YTMDesktop is closed.
- **No pairing popup appears or token is rejected:** Toggle **Companion Authorization** back on under **Settings -> Integrations** in YouTube Music Desktop App, start playing a track, and click **Allow** within 30 seconds.
- **Asks to pair again after restarting Macro Deck:** Token persistence uses the `MACRO_DECK_PLUGIN_DATA_DIRECTORY` folder provided by Macro Deck 3. If that folder is unavailable or not writable, the token is kept in memory for the current session only.
- **Tile shows `Plain ~X/Y` or `Plain? ~X/Y`:** No synced LRC was available for the playing artist (or cover), so the plugin is displaying duration-paced plain lyrics. Use **Lyrics: Scroll Up / Scroll Down** to nudge timing, **Lyrics: Next Match** to cycle alternates, or drop a custom `.lrc` file into your **Local .lrc Override Folder**.
- **Tile shows "No synced lyrics found", "♪ Instrumental", or "Lyrics unavailable - retrying...":** Some tracks and instrumentals do not have lyrics on LRCLIB. Temporary network or rate-limit errors back off and retry automatically.
- **Plugin won't start:** Confirm the **.NET 10 runtime** is installed on your computer.
- **Old settings appear or update doesn't load:** Uninstall any older copy (especially if it used a different package ID), turn off **Developer Mode** when testing a packaged build, install the latest `.macroDeckPlugin`, and fully restart Macro Deck 3.

## Privacy & Network Access
- Connects only to `127.0.0.1:<port>` (your own computer's loopback address, default `9863`) to read playback metadata; automatic HTTP redirects are disabled.
- Stores your pairing token (`token.txt`), optional per-track saved offsets (`track-offsets.json`), and optional user-provided `.lrc` files (`lyrics\`) inside Macro Deck's plugin data directory (`MACRO_DECK_PLUGIN_DATA_DIRECTORY`) using atomic file writes (and owner-only permissions on Linux/macOS where supported). No custom folder is created outside Macro Deck's provided storage directory.
- Track title, artist, and (when available) album and duration are sent only to `https://lrclib.net` (`/api/get` and `/api/search`) to retrieve lyrics (skipped completely when a local `.lrc` override matches).
