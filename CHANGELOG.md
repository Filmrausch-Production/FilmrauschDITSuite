# Changelog — Filmrausch DIT Suite

All notable changes to Filmrausch DIT Suite are documented in this file.
GitHub Actions automatically publishes the matching version section into the GitHub Release notes, which are shown inside the in-app Update Window before downloading or installing.

## [v1.1.1] - 2026-12-18
### Added
- **Standalone ASC-MHL v2.0 Seal Verifier**: Cryptographically verify any backup drive or shuttle folder against its `ascmhl/` chain (`xxh3`, `xxh64`, `xxh128`, `sha256`, `sha1`, `md5`), catching 1-byte corruption, missing files, and unlisted extra files — accessible via **`✓ Verify ASC-MHL`** in **Reports & History** or right-clicking any folder in the Hardware Bay, with automatic logbook recording.
- **Multi-Peer `✓ Verify & Seal` for Sync Profiles**: Pure read-only forensic verification across all online peers of any Sync Profile — hashes every file on every drive, verifies 100% byte-for-byte equality, writes fresh ASC-MHL v2.0 receipts to every drive, pre-warms 4-frame video stills (including native `.braw`), and logs a complete run for **Daily PDF & CSV** certification.

### Fixed
- **Critical Drive-Letter Remapping Fix**: `VolumeManager.GetSerialForPath` now always inspects the live mounted drive first before falling back to the saved volume database — preventing a drive letter previously used by another drive (e.g. `E:\` → `F:\`) from being mis-remapped onto the wrong drive during Dry Run or Sync.
- **ASC-MHL Creator Version**: Replaced the legacy hardcoded `v6.0.0` creator string in generated `.mhl` receipts with the live suite version.

## [v1.1.0] - 2026-12-18
### Added
- **Bundled Native Blackmagic RAW (`.braw`) Decoder**: Ships unmodified Blackmagic RAW SDK runtime DLLs directly inside the suite (zero external software required) — unlocking **real 4-frame `.braw` contact strips & full camera metadata in Daily PDF Reports** and **real-time+ native `.braw` Proxy Transcoding** (8-frame pipelined AVX2 decoder with PCM audio).
- **Built-In Proxy Generator**: Background transcoding with NVIDIA NVENC / Intel QSV / AMD AMF GPU auto-detect (and automatic CPU fallback), H.264 Editorial, H.265 Compact, Apple ProRes 422 Proxy, and Avid DNxHR LB presets, optional `.cube` 3D LUT and Timecode/Clip-Name burn-in, Watch Folders, Quick Drag-and-Drop, Extract Proxies, Safe Delete, and Hardware Bay Drive Locking during active renders.
- **Project-Centric Tabbed Settings & 3-Column Shooting Days Table**: Reorganized Project Settings into **4 clean tabs** (*Production & Schedule*, *Offload & Naming*, *Auto-Proxy & Cloud*, *Sync & Excludes*) and Global Settings into **3 tabs**, with a structured 3-column Shooting Days schedule table (`Day #` | `Title / Location` | `Date`).
- **1:1 Local-to-Cloud Project Folder Structure**: Project folder templates, renaming conventions, and Auto-Proxy defaults now live directly on the Project, and Cloud Delivery mirrors your exact local project folder tree 1:1 online (for Offload → Auto-Proxy, Watch Folders, and Sync → Cloud).
- **Multi-Location Auto-Proxy & Guarded Cloud Target Picker**: Select multiple additional/custom proxy locations (standalone OR alongside All/Selected Backup Drives — transcoded once, mirrored instantly) and pick exact Cloud Delivery folder(s) for Auto-Upload.
- **Native 1-Click OAuth 2.0 + PKCE & Cloud Access Sidebar**: Built-in browser sign-in for Google Drive, Dropbox, and OneDrive with a dedicated **CLOUD ACCESS** panel in the Hardware Bay (including 1-click account sign-out/removal).
- **Expandable Hardware Bay Drive & Subfolder Browser**: Left-side expand arrows on every drive, click-to-expand folder trees, and drag-and-drop any subfolder straight into Offload, Sync, Proxy, or Cloud.
- **Auto-Proxy & Per-Sync Cloud Routing in Sync Profiles**: Configure post-sync Auto-Proxy and per-profile Cloud Delivery targets & custom cloud subfolders.
- **Instant Daily PDF Exports via Local NVMe MediaCache**: Single-pass 4-frame extraction, 4-way parallel report generation, and silent background pre-warming after Offload and Sync.
- **Automatic Self-Cleaning Housekeeping**: Automatically prunes stale `%TEMP%` files, `.filmrausch-sync-undo\` / `.fr_proxy_tmp` leftovers, orphaned state files, and caps `MediaCache` at 500 MB / 90 days (plus 1-click **Clean Cache & Temp** in Settings).
- **In-App Feedback & Pre-Download Update Changelog**: New `Feedback` button in the header and full release changelog preview before downloading or installing updates.
- **Branded Filmrausch Windows Installer**: Custom dark-and-gold Filmrausch splash screen & gold progress bar during Setup.exe installation.

### Fixed
- **Chronological DIT Tab Order & Spacious Modals**: Reordered workspace tabs to *Offload Media → Sync Profiles → Proxy Generator → Cloud Delivery → Reports & History* and moved editors into spacious centered modals.
- **Clean Shutdown & `.braw` Finalization**: Bounded exit cleanup, clean System Tray teardown, `.braw` cancel temp-file cleanup, and non-blocking read-only viewer checks.
- **Daily PDF Report Filmstrips**: Removed fixed height whitespace so every 4-frame filmstrip hugs its exact aspect ratio.
- **Velopack Update Safety**: Isolated `ffmpeg`, `ffprobe`, and `rclone` working directories to `%TEMP%`.

## [v1.0.2]
### Fixed
- **Cloud Delivery OAuth**: Fixed port `53682` collision, added optional custom Google Workspace OAuth Client ID / Client Secret fields to bypass Google `403: rate_limit_exceeded` on shared `rclone` credentials, and isolated `rclone` working directory to `%TEMP%` so auto-updates apply cleanly.

## [v1.0.1]
### Fixed
- Verified end-to-end Velopack delta auto-update pipeline via GitHub Actions and public `FilmrauschDITSuite-Releases` repository.

## [v1.0.0]
### Added
- Initial public Windows installer release of **Filmrausch DIT Suite** with 1→N Simultaneous Offload, Multi-Folder Delta Sync, Watchdog with Active-Write Protection, ASC-MHL v2.0 verification, Parashoot Fake-Format & Restore, Daily PDF Reports with 4-frame contact strips, Cloud Delivery, and Velopack Auto-Updater.
