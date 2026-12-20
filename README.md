# YTM Synced Lyrics

A Macro Deck 3 plugin that connects locally to YouTube Music Desktop App's Companion Server and displays real-time synced lyrics from [LRCLIB](https://lrclib.net/).

## Requirements
- **Macro Deck 3**
- **.NET 10 runtime**
- **YouTube Music Desktop App** with its Companion Server enabled on the default port (`9863`)

## Setup
1. Install the plugin in Macro Deck 3 and add the **YTM Synced Lyrics** widget tile to your deck.
2. Start playing a song in YouTube Music Desktop App.
3. Click **Allow** once when YTMDesktop displays the pairing prompt for **Macro Deck YTM Synced Lyrics**.
4. Optional: edit the tile to adjust **Sync Offset (seconds)** if lyrics run slightly early or late.

## Output Variables
The plugin also publishes three text variables for your own layouts and actions:
- `ytm_lyric_prev`
- `ytm_lyric_current`
- `ytm_lyric_next`

## Privacy & Local Connection
This plugin connects only to `127.0.0.1:9863` (your own machine's loopback address) for playback metadata and stores your pairing token locally in your OS application-data folder (`%APPDATA%\YtmSyncedLyrics\token.txt` on Windows). Track title and artist queries are sent to `lrclib.net` to retrieve synced lyrics.