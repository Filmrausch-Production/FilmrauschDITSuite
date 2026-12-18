# Changelog — Filmrausch DIT Suite

All notable changes to Filmrausch DIT Suite are documented in this file.
GitHub Actions automatically publishes the matching version section into the GitHub Release notes, which are shown inside the in-app Update Window before downloading or installing.

## [Unreleased]
### Added
- **Bundled Native Blackmagic RAW (`.braw`) Decoder**: Ships unmodified Blackmagic RAW SDK runtime DLLs directly inside the suite (zero external software required) — unlocking **real 4-frame `.braw` contact strips & full camera metadata in Daily PDF Reports** and **native `.braw` Proxy Transcoding** with PCM audio preservation!
- **Built-In Proxy Generator Tab**: Background transcoding with NVIDIA NVENC / Intel QSV / AMD AMF GPU auto-detect (and automatic CPU fallback), H.264 Editorial, H.265 Compact, Apple ProRes 422 Proxy, and Avid DNxHR LB presets, optional `.cube` 3D LUT and Timecode/Clip-Name burn-in, Watch Folders, Quick Drag-and-Drop, Extract Proxies, Delete Proxies, and Auto-Send to Cloud Delivery.
- **Upfront Proxy Output Location Modes**: Choose *Beside Originals (`\Proxy\`)* OR *Dedicated Proxy Location (Mirrored Folder Structure)* before generating proxies so proxies never live alongside camera originals.
- **One-Button Auto-Proxy in Offload Tab**: Enable *Automatically generate proxy media* directly on the Offload tab — choose whether proxies go to **All Backup Drives**, **Selected Backup Drives Only** (transcoded once and mirrored instantaneously!), or a **Custom Proxy Location**, with seamless **Auto-Upload to Cloud Delivery**. Proxy queue starts **paused by default** so card offloads stay at full speed.
- **Auto-Proxy & Seamless Cloud Delivery in Sync Profiles**: Configure per-profile post-sync Auto-Proxy (All Peers / Selected Peers / Custom Mirrored Location) and Auto-Cloud Delivery directly inside the Sync Profile editor, with `AUTO-PROXY` and `+ CLOUD` card badges.
- **Hardware Bay Drive Locking During Proxy Generation**: Active proxy jobs automatically lock all affected source, output, and mirror drives in the Hardware Bay against accidental Safe Eject or Fake-Format.
- **Expandable Hardware Bay Drive & Subfolder Browser**: Expand any mounted drive directly inside the left Hardware Bay sidebar to browse folders/subfolders and drag-and-drop any subfolder straight into Offload Media, Sync Profiles, Proxy Generator, or Cloud Delivery.
- **Per-Sync Cloud Target & Custom Cloud Subfolder Routing**: Assign specific Cloud Delivery Target(s) and a custom cloud subfolder per Sync Profile so separate syncs deliver to separate cloud folders.
- **Automatic Long-Term Self-Cleaning Housekeeping**: Silently prunes orphaned `%TEMP%` files, stale `.filmrausch-sync-undo\` and `.fr_proxy_tmp` leftovers, deleted-profile state/tombstone files, and enforces a 500 MB / 90-day LRU cap on `MediaCache` (plus a 1-click **Clean Cache & Temp** button in Settings).
- **Native 1-Click OAuth 2.0 + PKCE (Cloud Delivery)**: Built our own collision-free C# loopback OAuth 2.0 + PKCE flow for Google Drive, Dropbox, and OneDrive with branded Filmrausch browser confirmation and collapsed developer overrides so normal users just click **Sign in (Browser)**.
- **High-Throughput Pipelined Media Engine**: Upgraded `.braw` decoding with an 8-frame concurrent sliding window, `IBlackmagicRawReadJobHints` reduced-resolution disk reading, AVX2 SIMD, and `ArrayPool` buffer reuse for real-time+ proxy generation.
- **Instant Daily PDF Exports via Local NVMe MediaCache**: Single-pass 4-frame extraction, 4-way parallel report generation, and silent background still/metadata pre-warming right after every Offload and Sync.
- **In-App Feedback & Bug Reporting**: New `Feedback` button in the top header with Category selector, optional System Diagnostics, GitHub Issue submission, Email submission, Clipboard copy, and automatic local offline backup.
- **Pre-Download Update Changelog**: Software Updates now fetch and display the full release changelog **before** downloading or installing any update.
- **Pre-Release Preview Build Script**: `scripts/build-preview.ps1` produces `preview\FilmrauschDITSuite.exe` for rapid local testing before tagging a release.

### Fixed
- **Daily PDF Report Filmstrips**: Removed fixed 104pt height box so every 4-frame video filmstrip border hugs the exact natural aspect height with zero wasted whitespace underneath.
- **Velopack Update Safety**: Isolated `ffmpeg` and `ffprobe` working directories to `%TEMP%` so child processes never lock the app directory during auto-updates.

## [v1.0.2]
### Fixed
- **Cloud Delivery OAuth**: Fixed port `53682` collision, added optional custom Google Workspace OAuth Client ID / Client Secret fields to bypass Google `403: rate_limit_exceeded` on shared `rclone` credentials, and isolated `rclone` working directory to `%TEMP%` so auto-updates apply cleanly.

## [v1.0.1]
### Fixed
- Verified end-to-end Velopack delta auto-update pipeline via GitHub Actions and public `FilmrauschDITSuite-Releases` repository.

## [v1.0.0]
### Added
- Initial public Windows installer release of **Filmrausch DIT Suite** with 1→N Simultaneous Offload, Multi-Folder Delta Sync, Watchdog with Active-Write Protection, ASC-MHL v2.0 verification, Parashoot Fake-Format & Restore, Daily PDF Reports with 4-frame contact strips, Cloud Delivery, and Velopack Auto-Updater.
