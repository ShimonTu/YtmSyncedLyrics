# YTM Synced Lyrics

<a href="https://macro-deck.app/store/io.github.shimontu.ytm-synced-lyrics"><img alt="Open in the Macro Deck Store" src="https://assets.macro-deck.app/branding/Open%20in%20the%20Macro%20Deck%20Store%20Badge%20Dark.png" height="56"></a>

A Macro Deck 3 plugin that connects locally to YouTube Music Desktop App's Companion Server and displays real-time synced lyrics (plus auto-scrolling plain-lyrics fallback and local `.lrc` overrides) from [LRCLIB](https://lrclib.net/).

## Requirements
- **Macro Deck 3** (`>=3.0.0-0`)
- **.NET 10 runtime** (`FrameworkDependent`; entrypoints for `win-x64`, `osx-arm64`, and `linux-x64`)
- **YouTube Music Desktop App 2.0.6+** with **Companion Server** enabled (default port `9863`, configurable)

## Setup
1. Install the plugin in Macro Deck 3 and add the **YTM Synced Lyrics** widget tile to your deck.
2. In YouTube Music Desktop App, open **Settings -> Integrations**, enable **Companion Server** (note the port if you changed it from `9863`), and toggle on **Companion Authorization** for initial pairing.
3. Start playing a song in YouTube Music Desktop App.
4. When the pairing prompt for **Macro Deck YTM Synced Lyrics** appears, click **Allow** within 30 seconds. (Companion Authorization automatically toggles off afterward.)
5. Optional: open the tile configuration to adjust the port, sync offset, font sizes, colors, layout toggles (**Compact Mode**, **Show Offset / Match Badge**, **Auto-Scroll Plain Lyrics**), or copy your **Local .lrc Override Folder** path.

## Configuration
| Setting | Default | Range / Format | Description |
| :--- | :--- | :--- | :--- |
| **YTMDesktop Port** | `9863` | `1`-`65535` | Local Companion Server port on `127.0.0.1` (shared across active tiles). |
| **Sync Offset (seconds)** | `0` | `-15` to `15` (step `0.25`) | Shift lyrics later (negative) or earlier (positive). |
| **Active Lyric Size (% of tile)** | `13` | `6`-`30` | Current lyric line size relative to tile basis. |
| **Previous / Next Line Size (% of tile)** | `8` | `4`-`24` | Surrounding lyric lines size relative to tile basis. |
| **Active Lyric Color (hex)** | `#FF4E45` | Hex (`#RGB`, `#RRGGBB`, or `#RRGGBBAA`) | Color for the current lyric line. |
| **Previous / Next Line Color (hex)** | `#71717A` | Hex (`#RGB`, `#RRGGBB`, or `#RRGGBBAA`) | Color for the previous and next lyric lines. |
| **Compact Mode (Current Line Only)** | `false` | Boolean | Hide previous and next lines for small 1x1 deck keys. |
| **Show Offset / Match Badge** | `true` | Boolean | Show or hide the bottom sync offset / alternate match badge. |
| **Show Plain Lyrics Fallback** | `false` | Boolean | Opt-in toggle to show unsynced plain lyrics (and unindexed cover fallbacks) when no synced lyrics exist. |
| **Auto-Scroll Plain Lyrics** | `true` | Boolean | Automatically pace unsynced plain lyrics and cover fallbacks when plain lyrics fallback is enabled (still nudgeable via Scroll Up/Down). |
| **Local .lrc Override Folder** | *(read-only copy box)* | Path | One-click copyable path to your persistent `lyrics\` folder for local `.lrc` files. |

## Deck Actions
Assign any of these actions to standard deck buttons to control lyrics during playback:

| Action | ID | Description |
| :--- | :--- | :--- |
| **Lyrics Offset -0.25s** | `ytm-offset-decrease` | Shift lyrics 0.25 seconds later and remember the offset for the current track. |
| **Lyrics Offset +0.25s** | `ytm-offset-increase` | Shift lyrics 0.25 seconds earlier and remember the offset for the current track. |
| **Lyrics Offset Reset** | `ytm-offset-reset` | Reset runtime offset to `0.00s`, clear the track's saved offset, and reset any plain-lyrics scroll nudge. |
| **Lyrics: Next Match** | `ytm-lyrics-next-match` | Cycle to the next alternate LRCLIB synced or plain/cover match when multiple matches are available. |
| **Lyrics: Scroll Up** | `ytm-lyrics-scroll-up` | Nudge unsynced (plain) fallback lyrics up by one line (or scroll manually when auto-scroll is off). |
| **Lyrics: Scroll Down** | `ytm-lyrics-scroll-down` | Nudge unsynced (plain) fallback lyrics down by one line (or scroll manually when auto-scroll is off). |

Runtime offsets are clamped between `-15.00s` and `+15.00s`, automatically remembered per track in `MACRO_DECK_PLUGIN_DATA_DIRECTORY\track-offsets.json` (up to 500 tracks), and combined with any per-tile **Sync Offset**. Bind a button's label to `{ytm_lyric_offset}` to show the live runtime offset directly on the button.

## Synced, Plain & Cover Matching
- **Synced lyrics first:** Checks local `.lrc` overrides first, then queries LRCLIB (capped at 5 API calls per track) with Enhanced LRC `<mm:ss.xx>` tag stripping, blank interlude clearing, dual-singer extraction (`(feat./with ...)` and multi-artist credits), soundtrack/edition cleaning, and same-artist cover matching.
- **Plain lyrics & cover fallback (optional):** Enable **Show Plain Lyrics Fallback** in widget settings to display duration-paced plain lyrics (`Plain ~X/Y`, or `Plain? ~X/Y` for distinctive title-only unlabeled cover matches) when no synced lyrics exist under the playing artist. You can nudge timing with `Scroll Up` / `Scroll Down` or cycle alternates with `Lyrics: Next Match`.

## Local `.lrc` Overrides
To use custom or offline synced lyrics for specific tracks:
1. Open the **YTM Synced Lyrics** widget settings and click **Copy** next to **Local .lrc Override Folder** (on Windows, this defaults to `%APPDATA%\MacroDeck\plugins\io.github.shimontu.ytm-synced-lyrics\data\lyrics\`).
2. Drop UTF-8 `.lrc` files (up to `512 KB`) directly inside that folder named `Artist - Title.lrc`, `Title - Artist.lrc`, or `Title.lrc` (matching is case-insensitive, ignores `(Cover)` / `(feat.)` suffixes, and tolerates minor typos).

Local `.lrc` files persist across Macro Deck restarts and plugin updates, take precedence over LRCLIB, work offline, and hot-reload automatically without restarting Macro Deck.

## Output Variables
The plugin publishes nine text variables for your own layouts and actions:
- `ytm_lyric_prev`: previous lyric line
- `ytm_lyric_current`: active lyric line (or status message)
- `ytm_lyric_next`: upcoming lyric line
- `ytm_lyric_offset`: live runtime sync offset (e.g. `+0.50s`)
- `ytm_lyric_match`: active match index and count (e.g. `1/3`)
- `ytm_track_title`: current track title
- `ytm_track_artist`: current track artist
- `ytm_is_playing`: `"true"` or `"false"`
- `ytm_lyrics_status`: `idle`, `disconnected`, `loading`, `synced`, `plain`, `instrumental`, `not_found`, `rate_limited`, or `error`

## Privacy & Local Connection
This plugin connects only to `127.0.0.1:<port>` (your own machine's loopback address, default `9863`) for playback metadata and stores your pairing token, optional per-track offsets, and optional local `.lrc` files inside Macro Deck's plugin data directory (`MACRO_DECK_PLUGIN_DATA_DIRECTORY\token.txt`, `track-offsets.json`, and `lyrics\`). If that directory is unavailable, state is kept in memory for the current session only. Track title, artist, and (when available) album and duration are sent only to `https://lrclib.net` (`/api/get` and `/api/search`) to retrieve lyrics (skipped completely when a local `.lrc` override matches).

## License
MIT - see [LICENSE](LICENSE).
