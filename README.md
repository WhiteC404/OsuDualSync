# OsuDualSync

A non-destructive bidirectional sync launcher for **osu!stable** and **osu!lazer** on Windows (x64) and Linux (x64).

## Platform Support

| Platform | osu!stable | osu!lazer | Interface | Distribution |
| :--- | :--- | :--- | :--- | :--- |
| **Windows (x64)** | Native `osu!.exe` | Native `osu!.exe` | Dark WPF dashboard, compact quick-launch card, desktop shortcuts & CLI | Prebuilt single-file `OsuDualSync.exe` or build from source |
| **Linux (x64)** | Wine (auto-detects `osu-winello`) | Native (AppImage, package, or wrapper script) | Native CLI & interactive terminal menu | Build from source with .NET 10 SDK (`setsid` from `util-linux` required to launch games) |

## What Gets Synced

| Item | Direction | Method | Space & Safety Notes |
| :--- | :--- | :--- | :--- |
| **Beatmaps** | Lazer → Stable | Configurable via `LazerToStableMode`:<br>1. `Hardlink` (default): Links files from Lazer `files/` into `Songs/` via `CreateHardLinkW` (Windows) or `link(2)` (Linux)<br>2. `Osz`: Exports uncompressed `.osz` archives into `Songs/` | `Hardlink`: Zero extra disk space on the same volume/filesystem (falls back to copying across volumes, filesystems, or Btrfs subvolumes). Hardlinks share file contents, so editing a linked beatmap in Stable also modifies Lazer's copy. Press `F5` in Song Select to refresh.<br>`Osz`: Independent copies (set `"LazerToStableMode": "Osz"` before editing maps in Stable) with automatic extraction on startup without pressing `F5`. |
| **Beatmaps** | Stable → Lazer | Packs missing beatmapsets as uncompressed `.osz` archives and passes them via CLI batches to `osu!lazer` | Handled by Lazer's official importer (`BeatmapImporter`); never mutates `BeatmapSet` or `Beatmap` tables directly. |
| **Local Scores** | Stable → Lazer | Cross-references `scores.db` with `Data/r/*.osr`, filters out non-local/watched replays and duplicates, and passes new `.osr` files to `osu!lazer` via CLI | Bundles replays for newly synced beatmaps into the same CLI batch as their `.osz` (so scores import on the first launch); deduplicates against `client.realm` by SHA-256, `Score.Hash`, and `BeatmapInfo.MD5Hash` signature, with automatic retry tracking instead of permanently masking failed imports. |
| **Collections** | Lazer ↔ Stable | Bidirectional union merge into Stable `collection.db` (atomic `.tmp` swap) and Lazer `BeatmapCollection` (Realm Dynamic API) | Preserves Lazer's on-disk `SchemaVersion` without triggering migrations; verifies `BeatmapCollection` properties and creates timestamped backups before writing. |

> **Note:** Online scores already sync automatically through official osu! servers when logged in. Lazer → Stable local score migration is intentionally unsupported due to incompatible mod/scoring models and `scores.db` reset risks.

## Quick Start

### Windows (Prebuilt Binary)

1. Ensure [.NET 10 Desktop Runtime (x64)](https://dotnet.microsoft.com/en-us/download/dotnet/10.0) is installed (Windows will prompt with a direct download link if missing).
2. Download `OsuDualSync.exe` from [GitHub Releases](../../releases) and place it in any permanent folder (`config.json` will be created beside it).
3. Double-click `OsuDualSync.exe` to open the WPF dashboard and inspect detected paths and sync diffs.
4. Click **Create Desktop Shortcuts** inside the UI to place native-icon shortcuts for `OsuDualSync`, `osu!stable`, and `osu!lazer` on your Desktop.

### Linux x64

Requirements: [.NET 10 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/10.0) to build (the framework-dependent binary below uses the .NET 10 Runtime) and `setsid` from `util-linux` so launched games stay open when you close the terminal.

```bash
dotnet publish src/OsuDualSync/OsuDualSync.csproj -c Release -r linux-x64 \
  --self-contained false -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
  -o release/linux-x64
install -Dm755 release/linux-x64/OsuDualSync "$HOME/.local/bin/OsuDualSync"
"$HOME/.local/bin/OsuDualSync" --dry-run
```

- Read-only commands (`--dry-run` and `--test-realm-write-copy`) do **not** create a config file on Linux.
- Run `OsuDualSync` without arguments to open the interactive terminal menu and create `$XDG_CONFIG_HOME/OsuDualSync/config.json` (`~/.config/OsuDualSync/config.json`).
- Choose **3** to preview diffs. Close both games before choosing **1** (sync and launch Stable), **2** (sync and launch Lazer), or **4** (sync only).

## CLI Usage (Windows & Linux)

All CLI flags are shared across Windows (`.\OsuDualSync.exe`) and Linux (`OsuDualSync`):

```bash
# Preview sync diffs in read-only mode (modifies nothing)
OsuDualSync --dry-run

# Verify dynamic Realm collection write & SchemaVersion preservation on an isolated temp copy
OsuDualSync --test-realm-write-copy

# Sync and launch a game (compact floating progress card on Windows GUI; detached via setsid on Linux)
OsuDualSync --launch stable
OsuDualSync --launch lazer

# Sync only without launching a game (Stable -> Lazer items still require --launch lazer to import)
OsuDualSync --sync

# Clear sent replay cache so local replays are re-evaluated (combinable with --launch / --sync / --dry-run / --test-realm-write-copy)
OsuDualSync --reset-sent-replays

# Specify a custom config.json path or display CLI usage help
OsuDualSync --config /path/to/config.json --dry-run
OsuDualSync --help
```

> Exit codes: `0` success, `1` runtime error, `2` invalid or conflicting CLI arguments.

## Configuration & Path Auto-Detection

Paths are auto-detected on first run and saved in `config.json`. You can override any field manually (see [docs/sync-spec.md](docs/sync-spec.md) for the full schema).

| Setting | Windows Default | Linux Default |
| :--- | :--- | :--- |
| `config.json` location | Beside `OsuDualSync.exe` | `$XDG_CONFIG_HOME/OsuDualSync/config.json` (`~/.config/OsuDualSync/config.json`) |
| `StableDir` | `osu://` registry keys, falling back to `%LOCALAPPDATA%\osu!` (and `C:\` / `D:\` / `E:\osu!`) | osu-winello's `$XDG_DATA_HOME/osuconfig/osupath`, falling back to `$XDG_DATA_HOME/osu-wine/osu!` |
| `LazerDataDir` | `%APPDATA%\osu\storage.ini` (`FullPath`), falling back to `%APPDATA%\osu` | `$XDG_DATA_HOME/osu/storage.ini` (`FullPath`), falling back to `$XDG_DATA_HOME/osu` |
| `StableExe` | `<StableDir>\osu!.exe` | `osu-wine` from `PATH` or `~/.local/bin` |
| `LazerExe` | `%LOCALAPPDATA%\osulazer\current\osu!.exe` (or `osulazer\osu!.exe`) | `osu-lazer` from `PATH` or `~/.local/bin` |
| `BackupDir` / `StagingDir` / `StateFile` | Parent of custom `LazerDataDir`, or `%LOCALAPPDATA%\OsuDualSync\` | Parent of custom `LazerDataDir`, or `$XDG_DATA_HOME/OsuDualSync/` |

### Linux Notes

- Respects `XDG_CONFIG_HOME` (default `~/.config`) and `XDG_DATA_HOME` (default `~/.local/share`).
- For custom setups, set absolute Linux paths in `config.json`. Point `StableExe` at an executable launcher for the matching Wine prefix (not a `.exe` file). Point `LazerExe` at an executable AppImage or a wrapper script that forwards all arguments with `"$@"`.
- Both restore modes skip source files reached through symlinks inside the Lazer `files/` directory, and Stable → Lazer skips beatmap folders containing symlinks. If a sanitized asset filename or directory segment exceeds 255 UTF-8 bytes, `--dry-run` reports it and sync skips the entire beatmapset to avoid a partial restore.

## Building from Source

Requirements: [.NET 10 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/10.0).

### Build & Test (Windows & Linux)

```bash
dotnet build OsuDualSync.sln --nologo
dotnet test OsuDualSync.sln --no-build --nologo
```

> On Linux, `OsuDualSync.Gui` compiles via `EnableWindowsTargeting` to verify the build, while running the WPF GUI requires Windows.

### Windows Release Package

```powershell
# Run Release unit tests and package single-file release\OsuDualSync.exe (~5.2 MB)
powershell -ExecutionPolicy Bypass -File .\scripts\Build-Publish.ps1

# Optional: build a self-contained single-file release\OsuDualSync-win-x64-standalone.exe (~68 MB, no .NET runtime required)
powershell -ExecutionPolicy Bypass -File .\scripts\Build-Publish.ps1 -SelfContained
```

For Linux release publishing, see [Linux x64](#linux-x64) above.

## Project Structure

```text
OsuDualSync/
├─ OsuDualSync.sln
├─ src/OsuDualSync/            # Cross-platform core sync engine, binary DB parsers, Realm dynamic reader/writer, CLI & interactive menu
├─ src/OsuDualSync.Gui/        # Windows-only dark WPF launcher & compact quick-launch splash (packaged as release\OsuDualSync.exe)
├─ tests/OsuDualSync.Tests/    # xUnit unit tests (Windows & Linux)
├─ scripts/                    # Windows build/publish & convenience scripts
│  ├─ Build-Publish.ps1        # Runs Release tests and packages single-file release\OsuDualSync.exe
│  ├─ Install-Shortcuts.ps1    # Creates Desktop shortcuts with native osu! icons
│  ├─ DryRun.bat               # One-click read-only dry-run preview
│  ├─ Launch-Stable.bat        # Sync and launch osu!stable
│  └─ Launch-Lazer.bat         # Sync and launch osu!lazer
├─ docs/sync-spec.md           # Detailed technical & binary format specification
└─ CHANGELOG.md
```

## Safety Mechanisms

1. **Process Lock Guard**: Refuses any non-dry-run write while `osu!` (Stable or Lazer) is running, including configured custom launcher names and, on Linux, Wine `osu!.exe`, `osu.AppImage`, `osu-wine`, and `osu-lazer`.
2. **Cross-Process Sync Mutex**: Prevents concurrent sync runs against the same game directories (on Linux, resolves directory aliases/symlinks via `realpath(3)` before computing the lock name).
3. **Automatic Rotating Backups**: Creates timestamped backups of `collection.db` and `client.realm` before modifying them (keeps the latest 5 by default).
4. **Non-Destructive Union Sync**: Never propagates deletions across clients; beatmapsets deduplicate by both positive `OnlineID` (`BeatmapSetID > 0`) and difficulty MD5 hashes to prevent multi-version overwrite loops.
5. **Path Traversal, Symlink & Filename Guards**: Validates all extracted/hardlinked relative paths stay inside their target beatmap directory or `.osz` archive root, sanitizes Wine/Windows-incompatible characters and reserved names, and enforces Linux symlink and 255-byte component limits.

## License

Licensed under the [MIT License](LICENSE).
