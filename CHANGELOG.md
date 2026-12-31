# Changelog

All notable changes to **YTM Synced Lyrics** are documented in this file.

## [1.0.5] - 2026-12-31

### Added
- **Cycle Lyric Match (`ytm-lyrics-next-match`):** Switch between up to 5 retained LRCLIB synced or plain/cover matches for the current track, with live badge indicator (`0.00s · 2/3`) and `ytm_lyric_match` variable.
- **Per-track saved offsets:** Adjustments made with `Lyrics Offset -0.25s` / `+0.25s` are remembered per track in `MACRO_DECK_PLUGIN_DATA_DIRECTORY\track-offsets.json` (up to 500 tracks, LRU pruned) and automatically restored when replaying the song; `Lyrics Offset Reset` clears the saved offset for the current track.
- **Optional unsynced (plain) lyrics fallback with dynamic auto-scroll:** Added a per-tile **Show Plain Lyrics Fallback** toggle (off by default). When enabled, tracks without synced LRC fall back to duration-paced plain lyrics (with intro/outro margins and stanza/word-weighted virtual timestamps, shown as `Plain ~X/Y`), nudgeable live via new **Lyrics: Scroll Up** (`ytm-lyrics-scroll-up`) and **Lyrics: Scroll Down** (`ytm-lyrics-scroll-down`) actions, plus an **Auto-Scroll Plain Lyrics** toggle.
- **3-tier cover support:** Always checks the cover artist's own synced lyrics first (including same-artist `(Cover)` titles such as *Boyce Avenue*), then artist-matched plain lyrics, and finally falls back to auto-scrolling plain lyrics for labeled (`(Artist Cover)`) and distinctive unlabeled covers (`Plain? ~X/Y`).
- **Local `.lrc` override folder with live hot-reload:** Drop `.lrc` files (`Artist - Title.lrc`, `Title - Artist.lrc`, or `Title.lrc`, typo-tolerant and case-insensitive) into the persistent `lyrics\` folder shown via the new one-click copy box in widget settings. Works offline and reloads automatically without restarting Macro Deck.
- **New tile layout toggles & output variables:** Added **Compact Mode (Current Line Only)** for 1x1 keys, **Show Offset / Match Badge**, and five new output variables (`ytm_lyric_match`, `ytm_track_title`, `ytm_track_artist`, `ytm_is_playing`, `ytm_lyrics_status`).

### Improved
- **Upgraded 5-call LRCLIB search:** Strips `(with <Artist>)` and soundtrack/producer parentheticals (`(From "...")`, `(OST)`, `(Prod. by ...)`), extracts dual-singer collaborators from titles so single-credited LRCLIB entries match, prioritizes `Artist - Title` splits on Call #1, cleans `- Single` / `- EP` / `(Deluxe Edition)` album wrappers, escalates borderline Step 1 `/api/get` matches, and adds structured `track_name`-only and accent-folded Latin fallbacks.
- **Enhanced LRC & interlude support:** Strips inline `<mm:ss.xx>` Enhanced LRC word tags and preserves intentional blank interlude/outro markers so tiles clear to `♪` during instrumental solos.
- **Localization & hosting quality:** Migrated all action, widget, and configuration labels/descriptions into `Localization/Strings.resx`, removed unused template files, adopted `IHttpClientFactory` DI, pre-normalized static matcher tables, switched lyric lookup to binary search and cache eviction to O(1) LRU, generalized `"<Artist> & The <BackingBand>"` protection, and split `LyricsEngine` into focused modules under `Services/Lyrics/`.

### Fixed
- Fixed a `TrackLoadCoordinator` bug where an unexpected load exception could leave a track stuck on `"Loading lyrics..."` instead of retrying after cooldown.
- Fixed late-arriving duration reconciliation in `LyricsEngine` cache buckets so `null -> duration` transitions enrich cleanly without creating duplicate buckets or redundant reloads.
- Hardened shutdown and variable publishing by tracking and awaiting `DrainPublishQueueAsync`, deferring lock disposal until workers exit, pre-empting stale variable writes when a newer lyric arrives, and syncing connection/cleared-playback status to output variables.
- Guarded WebSocket send calls (`TrySendTextAsync`) in `YtmDesktopClient` so transient send failures cleanly enter REST fallback, clamped progress extrapolation to track duration and a 15 s ceiling, honored `Retry-After` / `x-ratelimit-reset` on REST `429`, and bounded HTTP response body reads.

## [1.0.4] - 2026-12-26

### Improved
- Hardened multilingual LRCLIB matching with 3-tier Unicode/script normalization, trailing remaster stripping, word-boundary instrumental handling, protected band names, and loose multi-artist split gates.
- Published `ytm_lyric_current` ahead of surrounding variables to cut perceived latency on variable-bound buttons.
- Moved pairing token storage into `MACRO_DECK_PLUGIN_DATA_DIRECTORY\token.txt` with atomic writes and owner-only permissions on Unix.
- Added assembly `<Version>` alignment for YTMDesktop pairing metadata and LRCLIB `User-Agent`.

### Fixed
- Fixed `TrackLoadCoordinator` linked `CancellationTokenSource` disposal order and transient missing duration/album wobble guards.
- Prioritized transient network/HTTP errors over low-confidence instrumental hits so temporary outages retry with backoff.
- Removed trailing 6-second sleep after the final REST fallback attempt.

## [1.0.3] - 2026-12-24

### Improved
- Replaced naive LRCLIB lookup with an adaptive 5-call query planner, strict/broad candidate scoring, global `429`/`503` circuit breaker, and 400-entry duration-tolerance cache.
- Updated documentation to disclose track album and duration metadata sent to LRCLIB `/api/get` and `/api/search`.

## [1.0.2] - 2026-12-20

### Added
- Added standalone live sync offset deck actions (`ytm-offset-decrease`, `ytm-offset-increase`, `ytm-offset-reset`) and `ytm_lyric_offset` output variable.
