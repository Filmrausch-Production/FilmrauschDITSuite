# Filmrausch DIT Suite

**Cinema-grade Windows DIT Offload, N-Way Multi-Folder Delta Sync, GPU Proxy Generator, Cloud Delivery & ASC-MHL v2.0 Reporting Suite** built with .NET 10 & Avalonia UI.

---

## Features

- **Simultaneous 1 → N Camera Card Offload**: Read-once / write-many ingest with `xxHash3-64`, `xxHash3-128`, `xxHash64`, `SHA-256`, `SHA-1`, or `MD5` verification (`At end of transfer` or `After each clip`), mandatory hashed Preflight preview, zero-overwrite collision protection, and strict **Verified → Parashoot Fake-Format → Auto-Eject** sequencing.
- **N-Way Multi-Folder Smart Mirror Sync**: Bidirectional delta sync across RAID, shuttle SSDs, NAS, and cloud mounts with offline tombstones, instant local rename detection, Watchdog auto-sync (safe-first, pauses on deletions), and **Multi-Peer Verify & Seal**.
- **Built-In GPU Proxy Generator**: Watch folders and quick-drop transcoding via NVENC / QuickSync / AMF / CPU with native Blackmagic RAW (`.braw`) decoding, `.cube` LUT burn-ins, and SMPTE timecode preservation.
- **Cloud Delivery**: Bandwidth-throttled background delivery of proxies, LUTs, sound reports, and Daily PDFs to Google Drive, Dropbox, OneDrive, and S3-compatible storage with 1:1 project folder mirroring.
- **ASC-MHL v2.0 & Daily PDF Reports**: Standalone cryptographic ASC-MHL v2.0 chain verifier, CSV export, and compact Light Editorial Daily PDF Reports with configurable `N`-still full-width video filmstrips or dense table mode.
- **End-to-End Encrypted Project Configuration Sharing**: Optional client-side **AES-256-GCM** (`#k=...` URL fragment never sent to the server) + **Ed25519** device signing for sharing production settings across DIT carts (configuration only — never footage).

---

## Building & Testing from Source

Requires **.NET 10 SDK** on Windows (`win-x64`):

```powershell
# Build UI (Release)
dotnet build FilmrauschDITSuite.UI\FilmrauschDITSuite.UI.csproj -c Release

# Run full automated verification suite (40 checks)
dotnet run --project FilmrauschDITSuite.TestRunner\FilmrauschDITSuite.TestRunner.csproj -c Release -- --ci
```

---

## Code Signing Policy

Free code signing provided by [SignPath.io](https://signpath.io), certificate by [SignPath Foundation](https://signpath.org).

### Team Roles
- **Committers & Reviewers**: Filmrausch Production maintainers (GitHub repository administrators).
- **Approvers**: Filmrausch Production release maintainers.

### Privacy Policy
This program will not transfer any information to other networked systems unless specifically requested by the user or the person installing or operating it.

Specifically:
- **Local transfers, offloads, syncs, proxy generation, ASC-MHL verification, and PDF reports** run 100% offline.
- **Update checks** query GitHub Releases (`Filmrausch-Production/FilmrauschDITSuite-Releases`) to notify of new versions.
- **Cloud Delivery, Encrypted Project Sharing, and Anonymous Feedback** only communicate over HTTPS when explicitly configured or triggered by the user.

---

## License

Licensed under the **GNU General Public License v3.0 (GPL-3.0)** — see [LICENSE](LICENSE) for full terms.
Third-party runtime libraries and open-source notices are listed in [THIRD_PARTY_NOTICES.txt](THIRD_PARTY_NOTICES.txt).
