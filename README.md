# OsuDualSync

Sync **osu!stable** and **osu!lazer** on Windows or Linux. Windows includes a WPF dashboard and desktop shortcuts. Linux has a native CLI and an interactive terminal menu for Stable under Wine and native Lazer.

## What Gets Synced

| Item | Direction | Method | Space & Safety Notes |
| :--- | :--- | :--- | :--- |
| **Beatmaps** | Lazer → Stable | Set `LazerToStableMode` to `Hardlink` (default) or `Osz` to export uncompressed archives into `Songs/`. | Hardlinks share file contents and fall back to copying when linking fails. Press `F5` in Song Select to refresh. Use `Osz` for independent copies and automatic extraction on startup. |
| **Beatmaps** | Stable → Lazer | Packs missing beatmapsets as uncompressed `.osz` archives and passes them via CLI batches to `osu!lazer` | Handled by Lazer's official importer (`BeatmapImporter`); never mutates `BeatmapSet` or `Beatmap` tables directly. |
| **Local Scores** | Stable → Lazer | Cross-references `scores.db` with `Data\r\*.osr`, filters out non-local/watched replays and duplicates, and passes new `.osr` files to `osu!lazer` via CLI | Bundles replays for newly synced beatmaps into the same CLI batch as their `.osz` (so scores import on the first launch); deduplicates against `client.realm` by SHA-256, `Score.Hash`, and `BeatmapInfo.MD5Hash` signature, with automatic retry tracking instead of permanently masking failed imports. |
| **Collections** | Lazer ↔ Stable | Bidirectional union merge into Stable `collection.db` (atomic `.tmp` swap) and Lazer `BeatmapCollection` (Realm Dynamic API) | Preserves Lazer's on-disk `SchemaVersion` without triggering migrations; verifies `BeatmapCollection` properties and creates timestamped backups before writing. |

> **Note:** Online scores already sync automatically through official osu! servers when logged in. Lazer → Stable local score migration is intentionally unsupported due to incompatible mod/scoring models and `scores.db` reset risks.

## Quick Start

### Linux x64

Build with the [.NET 10 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/10.0). The published executable uses the .NET 10 runtime. Launching games requires `setsid` from `util-linux` so they stay open when you close the terminal.

```bash
dotnet publish src/OsuDualSync/OsuDualSync.csproj -c Release -r linux-x64 \
  --self-contained false -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
  -o release/linux-x64
install -Dm755 release/linux-x64/OsuDualSync "$HOME/.local/bin/OsuDualSync"
"$HOME/.local/bin/OsuDualSync" --dry-run
```

Run `OsuDualSync` without arguments to open the menu and create `~/.config/OsuDualSync/config.json`. Choose **3** to preview. Close both games before choosing **1** (sync and launch Stable) or **2** (sync and launch Lazer). The same actions are available as `--launch stable` and `--launch lazer`.

| Setting | Linux default |
| :--- | :--- |
| `StableDir` | osu-winello's `~/.local/share/osuconfig/osupath`, falling back to `~/.local/share/osu-wine/osu!` |
| `LazerDataDir` | `~/.local/share/osu` or the location in its `storage.ini` |
| `StableExe` / `LazerExe` | `osu-wine` / `osu-lazer` from `PATH` or `~/.local/bin` |

The defaults respect `XDG_CONFIG_HOME` and `XDG_DATA_HOME`. For other setups, set absolute Linux paths in the config. Point `StableExe` at an executable launcher for the correct Wine prefix. `LazerExe` can be an executable AppImage or a script that forwards all arguments with `"$@"`. Hardlinks share edits between clients. Choose `Osz` before editing maps in Stable if you need separate files.

Linux resolves directory aliases before locking a sync. Both restore modes skip source files reached through symlinks inside the Lazer data directory. If a sanitized asset filename or directory name exceeds 255 UTF-8 bytes, the preview reports it and the sync skips the entire beatmapset to avoid a partial restore.

### Windows prebuilt binary

1. Ensure [.NET 10 Desktop Runtime (x64)](https://dotnet.microsoft.com/en-us/download/dotnet/10.0) is installed (Windows will prompt with a direct download link if missing).
2. Download `OsuDualSync.exe` from [GitHub Releases](../../releases) and place it in any permanent folder (a `config.json` file will be created beside it).
3. Double-click `OsuDualSync.exe` to open the dashboard and inspect detected paths and sync diffs.
4. Click **Create Desktop Shortcuts** inside the UI to place native-icon shortcuts for `OsuDualSync`, `osu!stable`, and `osu!lazer` on your Desktop.

### Windows CLI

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

# Clear sent replay cache so local replays are re-evaluated (can be combined with --launch / --sync / --dry-run)
.\OsuDualSync.exe --reset-sent-replays

# Specify a custom config.json path or display CLI usage help
.\OsuDualSync.exe --config path\to\config.json --dry-run
.\OsuDualSync.exe --help
```

## Windows build from source

Requirements: Windows 10/11 (x64) and [.NET 10 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/10.0).

```powershell
# Run Release unit tests and package single-file release\OsuDualSync.exe (~5.2 MB)
powershell -ExecutionPolicy Bypass -File .\scripts\Build-Publish.ps1

# Optional: build a self-contained single-file release\OsuDualSync-win-x64-standalone.exe (~68 MB, no .NET runtime required)
powershell -ExecutionPolicy Bypass -File .\scripts\Build-Publish.ps1 -SelfContained

# Build full solution (Core, GUI, Tests) and run unit tests
dotnet build OsuDualSync.sln --nologo
dotnet test OsuDualSync.sln --no-build --nologo
```

## Project Structure

```text
OsuDualSync/
├─ OsuDualSync.sln
├─ src/OsuDualSync/            # Core sync engine, binary DB parsers, Realm dynamic reader/writer, CLI
├─ src/OsuDualSync.Gui/        # Dark WPF launcher & compact quick-launch splash (packaged as release\OsuDualSync.exe)
├─ tests/OsuDualSync.Tests/    # xUnit unit tests
├─ scripts/
│  ├─ Build-Publish.ps1        # Runs Release tests and packages single-file release\OsuDualSync.exe
│  ├─ Install-Shortcuts.ps1    # Creates Desktop shortcuts with native osu! icons
│  ├─ DryRun.bat               # One-click read-only dry-run preview
│  ├─ Launch-Stable.bat        # Sync and launch osu!stable
│  └─ Launch-Lazer.bat         # Sync and launch osu!lazer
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
