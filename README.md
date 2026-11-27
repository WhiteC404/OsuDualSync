# OsuDualSync

A safe, zero-redundancy bidirectional sync launcher between **osu!stable** and **osu!lazer** for Windows (NTFS), packaged as a single lightweight executable (`OsuDualSync.exe`) with a dark WPF GUI and native desktop shortcuts.

## Highlights

- **Single Executable, Zero Console Windows**: Download `OsuDualSync.exe` (~5.2 MB) and run it directly. No ugly `.bat` windows.
- **Automatic Path Detection**: Automatically detects `osu!stable` via the Windows `osu://` protocol registry key and `osu!lazer` via `%APPDATA%\osu\storage.ini`, with a one-click folder picker fallback inside the UI.
- **Native Desktop Shortcuts**: One-click button creates three Desktop shortcuts (`OsuDualSync`, `osu!stable`, and `osu!lazer`) using the official osu! icons. Clicking a game shortcut displays a compact dark progress card, syncs automatically, and launches the game.
- **Per-Monitor V2 High-DPI Rendering**: Crisp native ClearType vector UI on 1080p, 1440p, 4K, and multi-monitor scaling setups.
- **Database Safety First**: Never directly writes to `osu!.db`, `scores.db`, or Lazer's beatmap/score Realm tables. Enforces process-lock checks, automatic rotating backups, and Realm schema pre-flight validation before any write.

## What Gets Synced

| Item | Direction | Method | Space & Safety Notes |
| :--- | :--- | :--- | :--- |
| **Beatmaps** | Lazer → Stable | Switchable in UI:<br>1. **NTFS Hardlink (Default)**: Restores files from Lazer `files/` directly into `Songs/` via `CreateHardLinkW`<br>2. **`.osz` Auto-Import**: Exports uncompressed `.osz` directly into `Songs/` | **Hardlink**: Zero extra disk space on the same NTFS volume; press `F5` once in Song Select when new maps arrive.<br>**`.osz` mode**: Stable extracts silently on startup without any toast or `F5`, at the cost of extra disk space for newly synced maps. |
| **Beatmaps** | Stable → Lazer | Packs missing beatmapsets as uncompressed `.osz` archives and passes them via CLI batches to `osu!lazer` | Handled by Lazer's official importer (`BeatmapImporter`); never mutates `BeatmapSet` or `Beatmap` tables directly. |
| **Local Scores** | Stable → Lazer | Cross-references `scores.db` with `Data\r\*.osr`, filters out non-local/watched replays and duplicates, and passes new `.osr` files to `osu!lazer` via CLI | Only imports replays whose beatmap already exists in Lazer to prevent orphan import failures; deduplicates by SHA-256, replay MD5, state history, and score signature. |
| **Collections** | Lazer ↔ Stable | Bidirectional union merge into Stable `collection.db` (atomic `.tmp` swap) and Lazer `BeatmapCollection` (Realm Dynamic API) | Preserves Lazer's on-disk `SchemaVersion` without triggering migrations; verifies `BeatmapCollection` properties and creates timestamped backups before writing. |

> **Note:** Online scores already sync automatically through official osu! servers when logged in. Lazer → Stable local score migration is intentionally unsupported due to incompatible mod/scoring models and `scores.db` reset risks.

## Quick Start

### Option 1: Download Prebuilt Binary (Recommended)

1. Ensure [.NET 6 Desktop Runtime (x64)](https://dotnet.microsoft.com/en-us/download/dotnet/6.0) is installed (Windows will prompt with a direct download link if missing).
2. Download `OsuDualSync.exe` from [GitHub Releases](../../releases) and place it in any permanent folder (a `config.json` file will be created beside it).
3. Double-click `OsuDualSync.exe` to open the dashboard and inspect detected paths and sync diffs.
4. Click **Create Desktop Shortcuts** inside the UI to place native-icon shortcuts for `OsuDualSync`, `osu!stable`, and `osu!lazer` on your Desktop.

### Option 2: CLI Usage

The single `OsuDualSync.exe` binary also supports command-line switches directly from PowerShell or Command Prompt:

```powershell
# Preview sync diffs in read-only mode (modifies nothing)
.\OsuDualSync.exe --dry-run

# Verify dynamic Realm collection write & SchemaVersion preservation on an isolated temp copy
.\OsuDualSync.exe --test-realm-write-copy

# Sync and launch with compact floating progress card
.\OsuDualSync.exe --launch stable
.\OsuDualSync.exe --launch lazer

# Sync only without launching a game
.\OsuDualSync.exe --sync

# Clear sent replay cache so local replays are re-evaluated
.\OsuDualSync.exe --reset-sent-replays
```

## Build from Source

Requirements: Windows 10/11 (x64) and [.NET 6 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/6.0).

```powershell
# Run unit tests, clean publish/, and build release\OsuDualSync.exe (~5.2 MB)
powershell -ExecutionPolicy Bypass -File .\scripts\Build-Publish.ps1

# Optional: build a fully self-contained single-file exe (~68 MB, no .NET runtime required)
powershell -ExecutionPolicy Bypass -File .\scripts\Build-Publish.ps1 -SelfContained

# Run unit tests only
dotnet test OsuDualSync.sln --nologo
```

## Project Structure

```text
OsuDualSync/
├─ OsuDualSync.sln
├─ src/OsuDualSync/            # Core sync engine, binary DB parsers, Realm dynamic reader/writer, CLI
├─ src/OsuDualSync.Gui/        # Dark WPF launcher & compact quick-launch splash (builds OsuDualSync.exe)
├─ tests/OsuDualSync.Tests/    # xUnit unit tests
├─ scripts/
│  ├─ Build-Publish.ps1        # Runs Release tests and packages release\OsuDualSync.exe
│  └─ Install-Shortcuts.ps1    # Creates Desktop shortcuts with native osu! icons
├─ docs/sync-spec.md           # Detailed technical & binary format specification
└─ CHANGELOG.md
```

## Safety Mechanisms

1. **Process Lock Guard**: Refuses to perform any non-dry-run write while `osu!` (Stable or Lazer) is running.
2. **Automatic Rotating Backups**: Creates timestamped backups of `collection.db` and `client.realm` before modifying them (keeps the latest 5 by default).
3. **Non-Destructive Union Sync**: Never propagates deletions across clients; beatmapsets deduplicate by both positive `OnlineID` (`BeatmapSetID > 0`) and difficulty MD5 hashes to prevent multi-version overwrite loops.
4. **Path Traversal Protection**: Validates all extracted/hardlinked relative file paths stay strictly inside their target beatmap directory or `.osz` archive root.

## License

Licensed under the [MIT License](LICENSE).
