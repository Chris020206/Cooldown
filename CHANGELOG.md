# Changelog

All notable changes to this project will be documented in this file.  
The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/) and the project adheres to [Semantic Versioning](https://semver.org/).

---

## [Unreleased]
### Added
- A website with draft privacy, terms and refund pages (`website/`). It is not published yet.
- An account window: sign up, sign in, reset the password, subscribe, manage the subscription and delete the account. Builds without a server do not show it, and need no account.
- A backend for accounts, computers and subscriptions (`backend/`).
- An installer with both the desktop app and the service. It upgrades in place and does not need .NET on the computer.
- The Windows service now closes blocked apps itself, so a lock keeps working when the desktop app is closed.
- System processes can never be terminated, even if they are added to the blocked list.
- VALORANT and the League of Legends match process are blocked along with the Riot Client.
- Service tests, and a CI build on Windows that also installs and tests the real service.

- Emergency unlock for hard locks: a 60 second wait and a written reason, logged locally as a relapse.
- Tray icon, settings (start with Windows, close to tray, notifications, default duration) and an app icon.
- Tests that open the real desktop window against the real service.

### Fixed
- **D2-02** — Presets and custom duration can no longer be active at the same time.
- **D2-03** — The activity list shows when locks start, end, are canceled or are ended by emergency unlock.
- **D2-04** — Replacing an active lock or starting a hard lock asks for confirmation.
- **D2-01** — Locks are restored after a restart, also when running as a Windows service.
- **D2-05**, **D2-06** — Selecting only League of Legends blocks the game, client and launcher.
- Hard locks can no longer be canceled, replaced by a weaker lock, or emptied by unticking apps.
- The desktop app reconnects to the service, and no longer hangs when the service is not running.
- Signed-in users without administrator rights can connect to the service.

### Changed
- Moved from .NET 8, which is no longer supported, to .NET 10.
- **D2-07** — During a hard lock apps can be added but not removed until the lock ends.
- The desktop app needs the service to create locks and no longer closes apps itself.

### Removed
- The old MSIX project and its build output, replaced by the installer. This also closes **D2-08**.

---

# Phase 2 (v0.3.x) — Planned Items from DX-ID System
These items originate from Phase 1 testing and are REQUIRED for the next release.

### Planned Fixes (DX-ID Resolutions)
- **D2-01** — Implement lock state persistence across restarts/crashes.
- **D2-02** — Redesign duration selection model (preset vs custom).
- **D2-03** — Add missing ActivityFeed entries (lock canceled / lock expired).
- **D2-04** — Add confirmation dialog when starting a new lock during an active lock.
- **D2-05** — Resolve Riot/League multi-process mapping inconsistencies.
- **D2-06** — Ensure pre-existing League processes terminate correctly even when only “League” is selected.
- **D2-07** — Add explicit UX rule for app toggling during active locks.
- **D2-08** — Update MSIX package identity from GUID to branded product identifier.

> These DX-ID requirements are formalized in the RTM (v1.0).  
> Each resolution will appear under `Fixed` in the next release (v0.3.0+).

---

## [0.2.1] - 2025-12-01
### Added
- Automatic closure of any already-running blocked apps when a soft or hard lock begins, with logging and soft-lock toasts (`BlockerEngine`, `ProcessMonitor`, `MainViewModel`, `BlockerPoC`).
- VS Code launch profile enabling debugging of the WPF desktop app without manual setup.

### Fixed
- Alignment of `Cooldown.Desktop` and MSIX packaging to `net8.0-windows` with `win-x64` runtime identifiers for consistent build output.
- Packaging project now restores WPF entry project so `project.assets.json` is generated; MSIX builds no longer fail due to missing assets.

### Known Issues (Deferred)
- See **DX-ID System** & **Phase 1 Test Report** (D2-01 → D2-08).

---

## [0.2.0] - 2025-11-02
### Added
- Shared blocking engine (`Cooldown.Blocker.Core`) with:
  - Real-time process monitoring
  - Soft and hard locks
  - Process-tree termination with WMI fallback
  - Normalization & migration of blocked app names
- Full WPF desktop experience:
  - Lock creation (soft/hard)
  - Live countdowns/end times
  - Cancel soft locks
  - Activity logging for terminated processes
  - Pre-existing process closure reporting
- Blocked app management with persistence to `%AppData%\CooldownGG\blocker-config.json`.
- Toast notifications on soft lock activation.
- Console PoC integrated with shared engine.

---

## [0.1.0] - 2025-11-01
### Added
- Initial console proof of concept demonstrating:
  - Soft vs. hard locks
  - Basic process termination functionality

---

## Link References

[Unreleased]: https://github.com/Chris020206/Cooldown/compare/v0.2.1...HEAD  
[0.2.1]: https://github.com/Chris020206/Cooldown/compare/v0.2.0...v0.2.1  
[0.2.0]: https://github.com/Chris020206/Cooldown/compare/v0.1.0...v0.2.0  
[0.1.0]: https://github.com/Chris020206/Cooldown/releases/tag/v0.1.0

