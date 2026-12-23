# YTM Synced Lyrics

<a href="https://macro-deck.app/store/io.github.shimontu.ytm-synced-lyrics"><img alt="Open in the Macro Deck Store" src="https://assets.macro-deck.app/branding/Open%20in%20the%20Macro%20Deck%20Store%20Badge%20Dark.png" height="56"></a>

A Macro Deck 3 plugin that connects locally to YouTube Music Desktop App's Companion Server and displays real-time synced lyrics from [LRCLIB](https://lrclib.net/).

## Requirements
- **Macro Deck 3** (`>=3.0.0-0`)
- **.NET 10 runtime** (`FrameworkDependent`; entrypoints for `win-x64`, `osx-arm64`, and `linux-x64`)
- **YouTube Music Desktop App 2.0.6+** with **Companion Server** enabled (default port `9863`, configurable)

## Setup
1. Install the plugin in Macro Deck 3 and add the **YTM Synced Lyrics** widget tile to your deck.
2. In YouTube Music Desktop App, open **Settings → Integrations**, enable **Companion Server** (note the port if you changed it from `9863`), and toggle on **Companion Authorization** for initial pairing.
3. Start playing a song in YouTube Music Desktop App.
4. When the pairing prompt for **Macro Deck YTM Synced Lyrics** appears, click **Allow** within 30 seconds. (Companion Authorization automatically toggles off afterward.)
5. Optional: edit the tile configuration to adjust the port, sync offset, font sizes, or colors.

## Configuration
| Setting | Default | Range / Format | Description |
| :--- | :--- | :--- | :--- |
| **YTMDesktop Port** | `9863` | `1`–`65535` | Local Companion Server port on `127.0.0.1` (shared across active tiles). |
| **Sync Offset (seconds)** | `0` | `-15` to `15` (step `0.25`) | Shift lyrics later (negative) or earlier (positive). |
| **Active Lyric Size (% of tile)** | `13` | `6`–`30` | Current lyric line size relative to tile basis. |
| **Previous / Next Line Size (% of tile)** | `8` | `4`–`24` | Surrounding lyric lines size relative to tile basis. |
| **Active Lyric Color (hex)** | `#FF4E45` | Hex (`#RGB`, `#RRGGBB`, or `#RRGGBBAA`) | Color for the current lyric line. |
| **Previous / Next Line Color (hex)** | `#71717A` | Hex (`#RGB`, `#RRGGBB`, or `#RRGGBBAA`) | Color for the previous and next lyric lines. |

## Deck Actions
Assign any of these actions to standard deck buttons to fine-tune lyric timing during playback:

| Action | ID | Description |
| :--- | :--- | :--- |
| **Lyrics Offset -0.25s** | `ytm-offset-decrease` | Shift synced lyrics 0.25 seconds later across active tiles. |
| **Lyrics Offset +0.25s** | `ytm-offset-increase` | Shift synced lyrics 0.25 seconds earlier across active tiles. |
| **Lyrics Offset Reset** | `ytm-offset-reset` | Reset runtime synced lyrics offset to `0.00s`. |

The runtime offset is shared across active lyrics tiles and clamped between `-15.00s` and `+15.00s` (any per-tile **Sync Offset** configured in widget settings remains added on top, and the combined offset is clamped to the same range). Bind a button's label to `{ytm_lyric_offset}` to show the live shared runtime offset directly on the button.

## Output Variables
The plugin also publishes four text variables for your own layouts and actions:
- `ytm_lyric_prev`
- `ytm_lyric_current`
- `ytm_lyric_next`
- `ytm_lyric_offset`

## Privacy & Local Connection
This plugin connects only to `127.0.0.1:<port>` (your own machine's loopback address, default `9863`) for playback metadata and stores your pairing token locally inside Macro Deck's plugin data directory (`MACRO_DECK_PLUGIN_DATA_DIRECTORY\token.txt`). If that directory is unavailable, the token is kept in memory for the current session only. Track title, artist, and (when available) album and duration are sent only to `https://lrclib.net` (`/api/get` and `/api/search`) to retrieve synced lyrics.

## License
MIT — see [LICENSE](LICENSE).