# Changelog — Filmrausch DIT Suite

All notable changes to Filmrausch DIT Suite are documented in this file.
GitHub Actions automatically publishes the matching version section into the GitHub Release notes, which are shown inside the in-app Update Window before downloading or installing.

## [v1.2.2] - 2026-12-20
### Fixed
- **Jobs Dock Progress Bar Layout**: Anchored the bottom Jobs Dock progress bar on the left (`MinWidth="40" HorizontalAlignment="Stretch"`) so it smoothly shrinks and grows as the right-side telemetry text changes instead of shifting left over the state chips.
- **ETA Stabilization Warm-Up**: Transfers now wait **7.5 seconds** for throughput to stabilize before displaying an ETA value (smoothing continues in the background so the first displayed ETA is accurate and jitter-free).

## [v1.2.1] - 2026-12-20
### Added
- **Configurable `N`-Still Full-Width PDF Filmstrips**: Daily PDF Reports now render full-width video contact strips with compact clip details underneath, plus a new **Stills** (`1–12`, default `4`) selector on the Reports toolbar (works for both `ffmpeg` and native Blackmagic RAW `.braw` clips). Strip height is capped to the exact 4-still full-width height (`74.1 pt`) so fewer stills never inflate page height.

### Fixed
- **Reports Page Button Styling**: Fixed button class names on the Reports toolbar (`Export daily PDF report`, `Verify ASC-MHL`, `Send PDF to cloud`, `Export CSV`, `Filters ▾`, `Select all`, `None`, `Archive Selected`) so they render in the Board 20 gold/outlined design system instead of default grey controls.

## [v1.2.0] - 2026-12-20
### Added
- **Complete UI/UX Redesign (Light, Dark, Follow Windows & Automatic By-Sun Themes)**: New 84 px Filmrausch navy Navigation Rail, collapsible Hardware Bay with compact 64 px tile rail, 64 px Top Bar with instant Light/Auto/Dark switch, NOAA solar sunrise/sunset theme engine, unified Inter + monospace typography, and left-sidebar Settings Hub.
- **Mandatory Offload & Sync Preflight Modals**: Every Offload and Multi-Folder Sync passes through a hashed execution plan preview with collision detection, offline-drive confirmation, deletions-first sorting, and Watchdog safe-first-then-pause deletion protection.
- **Unified Single Jobs Dock, Byte-Weighted Combined Progress & Monotonic ETA**: One bottom Jobs dock + upward drawer with 8 px combined byte-weighted progress bar, smoothed Windows-style monotonic ETA (`"about 2 h 10 min left"` + finish clock time), wrapped never-truncated filenames, and a structured **Transfer Config Review** dialog (`Copy as text` & `Export as JSON`).
- **Full-Width Stacked Rename Rules & Never-Truncate Live Preview**: Reworked **Project Settings → Offload & Naming** with wrapping `Find`/`Replace` patterns, partial-match hints, full-width never-truncated Before → After preview, Board 25 placeholders (`{project:2}`, `{date:YYMMDD}`), and self-explanatory Custom Autofill fields showing `"Used in: ..."`.
- **Phase-Aware Cancel Dialog & Honest Cancelled-Job Accounting**: Cancelling a running Offload or Sync offers phase- and verification-mode-aware choices (e.g. `"Stop copying, then verify what is already copied"`), records actual bytes written and cancellation phase, and never counts unverified clips as verified.
- **Compact Daily PDF Report & Compact Table Mode**: Added Destination Legend (`D1 = ...`, `D2 = ...`) in the running header, continuous Page-1 flow, and a **Compact table PDF** toggle (~40–45 clips per A4 page).
- **Universal Delete/Remove Confirmation Guards**: Every destructive action across Projects, Sync Profiles, Cloud Targets, Proxy Watch Folders, and Hardware Recognition requires explicit confirmation (typed project name required to delete a project).

### Fixed
- **Hardware Bay Deduplication**: Physical disks are strictly deduplicated by hardware serial/GUID across Active Project Drives and Other Mounted Drives.
- **False Partial-Selection Duplicate Prompts & Offload Preview Token Expansion**: Resolved false duplicate warnings when offloading non-overlapping clip selections into an existing roll folder, and fixed placeholder expansion in live Offload clip rename previews.

## [v1.1.4] - 2026-12-20
### Added
- **End-of-Transfer Verification Mode**: Switchable per project & per offload between **At end of transfer** (computes inline source hashes during copy, persists checkpoints to disk so verification survives restarts, holds `"Copied, not verified"` status until single-pass parallel destination read-back succeeds) and **After each clip**.
- **Per-Destination Skip-Existing & Conflict Resolver**: Evaluates every backup target independently, logs skip reasons in reports, and opens a per-file & bulk Conflict Resolver (`Overwrite`, `Keep both (rename existing)` to `_prev1`, `Skip`) — never silently overwriting any clip.
- **Hidden & System File Filtering**: Configurable ignore list (enabled by default for `Thumbs.db`, `.DS_Store`, `System Volume Information`, `$RECYCLE.BIN`, `._*`, dot-files) with Preflight count & sample preview.
- **Concurrent Multi-Job Execution & Collapsible Right-Hand Jobs Panel**: Run up to 4 non-overlapping Offloads, Multi-Folder Syncs, and Verifications simultaneously with independent progress, phase badges, per-job cancel, and full Hardware Bay drive locks.
- **Duplicate Project & Project Overview Panel**: Duplicate any existing project into a clean copy (fresh Project ID, fresh roll counters, detached share state) from Project Settings or the new `ⓘ` Project Overview panel.
- **Physical Disk Hardware-Serial Recognition & Shared Card-Reader Guard**: Queries physical disk serial via Win32 `IOCTL_STORAGE_QUERY_PROPERTY` (survives card reformatting!), detects unreliable shared card-reader serials automatically, adds **Hardware details...** & **Forget recognition** context menu items, and shows only ONE of Fake-Format / Restore Fake-Format depending on card state.
- **Renamer Placeholders Before Regex**: Both Search and Replace fields accept all project/offload placeholders (`{Project}`, `{ShootDay}`, `{Cam}`, `{Roll}`, etc.) resolved before regex execution, preserving `$1` backreferences and `\{` literal braces.
- **Live Anonymous In-App Feedback**: Posts directly to `https://dit.filmrausch-production.com/api/v1/feedback` with exact sanitized payload preview (zero usernames/paths/IPs, zero GitHub/email required) and failed-send `Retry` + `Copy to clipboard`.
- **End-to-End Encrypted Project Sharing, Protected Backup Slots & Live Delta Sync**: Live integration with `https://dit.filmrausch-production.com` using client-side **AES-256-GCM** (`#k=...` URL fragment never sent to server), **Ed25519** device signing, 35-second SSE reconnect loop, `filmrausch-dit://` deep-link import, deterministic 3-way delta merge, hardware-ID locked Backup Slots, and the owner-only **3-Step Change Shared Hardware ID** wizard.
- **Automatic Startup & Periodic Update Notifications**: Automatically checks GitHub Releases 3 seconds after startup and every 4 hours while running, notifying you both in-app and in the System Tray whenever a new version ships.

### Fixed
- **Blank New Project Isolation**: Creating a new project (`+`) now always starts with a 100% blank configuration (no inherited cameras, presets, or live-sync link from the previously opened project).
- **Stale Camera & Roll State After Offload**: Camera memory now saves the last-used roll reliably on the originating `ProjectId`, resets the draft cleanly on completion, increments known cameras (`last + 1`), and starts newly typed cameras at `001`.
- **Automatic Drive Arrival / Removal Without Refresh**: Replaced `HWND_MESSAGE` with a hidden top-level Win32 listener + `RegisterDeviceNotification` (`VOLUME` + `DISK`) + 350ms debouncing so plugged/unplugged drives update the Hardware Bay automatically.
- **Strict Auto Fake-Format → Auto-Eject Ordering**: Enforced via `PostOffloadActionCoordinator` (verified targets → Fake-Format → Eject); Eject never runs if Fake-Format was requested and failed or was blocked, and blocking reasons are always logged visibly.

## [v1.1.3] - 2026-12-19
### Added
- **Performed-Action Filter Checkboxes in Reports & History**: Added a dedicated **`FILTER ACTIONS:`** multi-select checkbox strip (with quick `All` / `None` buttons) to filter the transfer logbook by any combination of **Copied**, **Updated**, **Moved / Renamed**, **Deleted**, **Verified / Seal**, **Skipped / Locked**, **Errors / Mismatch**, and **No Changes**.

### Changed
- **Subfolder Fake-Format / Auto-Eject Enabled by Default**: **`Allow Fake-Format / Auto-Eject on subfolder offloads`** under **Project Settings → Offload & Naming** is now enabled by default for all new projects and offloads.

### Fixed
- **Sync-End File Move Race Condition**: Files moved, renamed, created, modified, or deleted during a running sync or at the exact moment a sync finishes are now reliably detected and mirrored without being dropped or resurrected — combining peer-consistent baseline preservation in `MultiFolderSyncEngine` with post-sync cooldown event queuing in `ProfileWatchdog` and a fast read-only Watchdog diff check to prevent empty echo runs.

## [v1.1.2] - 2026-12-19
### Added
- **Live Smoothed ETA Everywhere**: Exponentially-weighted moving average (`EtaEstimator`) displaying live remaining time across **Offload & Sync Transfers**, **Proxy Generator** (per-clip & total queue), **Cloud Delivery** (per-file & total queue), and **ASC-MHL / Multi-Peer Verify**.
- **Active Transfer Origin Badges**: The Active Transfer bar and Pipeline Queue now clearly show where every job comes from (e.g., `FeldbergFilm • SYNC: Dailies Mirror` or `FeldbergFilm • OFFLOAD: CamA_A001`).
- **1-Click `Cancel All` Queue Controls**: Cancel the entire **Proxy Generator** or **Cloud Delivery** queue at once with automatic temp-file cleanup.
- **Strict Project Isolation for Cloud Targets**: Project-linked Cloud Delivery folders only appear inside their own project; global cloud targets display a clear `[GLOBAL]` prefix everywhere.
- **Zero-Overwrite Offload & Full Destination Duplicate Check**: Pre-flight now scans all backup destinations for both identical duplicates and same-name filename collisions and prompts you before copying (`Skip Verified Duplicates & Keep Collisions Separate (_dup1)`, `+ Offload into New Roll (+1)`, or `Copy All & Keep Both (_dup1 — Never Overwrite)`). Existing clips are never overwritten.
- **Windows DPAPI Credential Encryption at Rest**: Saved S3 Secret Access Keys, custom OAuth Client Secrets, and `rclone.conf` OAuth refresh tokens are now automatically encrypted using Windows DPAPI (`CurrentUser`), with seamless migration of existing configs.
- **Persistent Proxy Queue & Full Exit/Update Safety Locks**: Queued/paused proxy jobs survive restarts and updates (`ProxyJobQueue.json`), and closing the app or installing updates warns/blocks whenever any transfer, MHL verification, Fake-Format, Sync Undo, report export, or pending Proxy/Cloud queue exists.
- **Subfolder Fake-Format Project Toggle**: Added **`Allow Fake-Format / Auto-Eject on subfolder offloads`** under **Project Settings → Offload & Naming** for workflows offloading camera subfolders like `PRIVATE\M4ROOT\CLIP`.

### Fixed & Hardened
- **Offload Tab Guard**: Automatically blocks **Offload Media** (and `Set as Offload Source`) whenever `No Project` is selected so offloads always belong to a project.
- **Hardware & Parashoot Fake-Format Safety**: Enforced kernel removable/exFAT/FAT32 + live serial checks even under UAC elevation, Sector 0 `BackupId` + capacity verification before restore, and dual-slot card reader protection in `SafeEjector`.
- **Sync, Offload & ASC-MHL Reliability**: Physical disk flush (`Flush(flushToDisk: true)`) before read-back verification, post-verification staging swap in `MultiFolderSyncEngine`, offline-shuttle deletion tombstones for moves/all-peer deletes, match-only ASC-MHL sealing in `MultiPeerVerifyEngine`, `E:\` drive-root fix, and strict `ascmhl/` path confinement.
- **Native `.braw`, FFmpeg & Proxy Guards**: Clean COM callback `FlushJobs()` / `ReleaseComObject` teardown, safe UTF-8 `drawtext` / `.cube` LUT filter staging, `DeleteProxies` camera-original protection, and Windows Job Object child-process cleanup.
- **Cloud, Reports & UI Responsiveness**: Enforced HTTPS + RFC 3986 S3 SigV4 signing, CSV formula injection neutralization, non-blocking async `rclone` status & settings persistence (eliminating UI button stalls), and resilient background worker loops.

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
