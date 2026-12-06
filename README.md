# LogBackup

**English** | [繁體中文](./README.zh-TW.md)

A cross-platform (Windows / Linux / macOS) log backup, encryption, integrity-verification, and restoration tool, implemented in .NET 8 (C#).

Securely archive application/system logs while preserving their integrity, and let authorized personnel restore them back to readable plaintext when needed. Usable either as a scriptable CLI (`logbackup <command> [options]`) or, for anyone who'd rather not learn the command syntax, as an arrow-key interactive menu that opens automatically when you double-click the executable (see "Interactive menu" below).

## Core design principle

The tool strictly separates two concerns that must never be confused:

- **Encryption**: protects the confidentiality of the backup artifact using AES-256-GCM (authenticated encryption). It is reversible by an authorized party holding the key.
- **Hash**: only ever used to verify whether a backup artifact has been tampered with or corrupted (SHA-256). It is one-way — it **must never** be used to reconstruct plaintext, and it is not an encryption mechanism.

```
Original log ──┬──► SHA-256    ──► Integrity check
               └──► AES-256-GCM ──► Encrypted backup ──► Authorized restore ──► Plaintext log
```

## Features

- **Backup**: full backup / incremental backup (compares file size and modification time; only backs up what changed)
- **Safe file handling**: detects and skips locked/unreadable files, retries, and records any remaining failures to the audit log without aborting the whole run
- **Compress + encrypt + hash**: tar → gzip → AES-256-GCM encryption → SHA-256 hash
- **Atomic backup**: writes to `*.tmp` first, re-reads and re-verifies the hash, and only then renames it to the final artifact name; a backup that fails verification is never marked `VERIFIED`
- **Verify before restore**: restore always hash-verifies first; a mismatch blocks the restore by default (override with `--force`, which always produces a high-priority audit record)
- **Never overwrites production by default**: restore goes to a separate directory by default; overwriting an existing file requires an explicit `--overwrite`
- **Retention policy**: supports time-based (`keep_days`) and/or count-based (`keep_count`) cleanup of expired backups; locked backups are never deleted
- **Audit logging**: every key operation (start/complete/fail, hash verification, restore, delete…) is recorded
- **Crash recovery**: `repair` finds and cleans up incomplete backup artifacts (`*.tmp`) left behind by an interruption
- **Multi-language UI**: CLI help text and command output can switch between English and Traditional Chinese at runtime via `--lang`, an environment variable, or the config file (see "Switching the UI language" below)
- **Interactive menu**: double-click the executable (or run it with no arguments from a terminal) to get an arrow-key, highlighted-selection menu instead of the raw `--help` text — no command syntax required (see "Interactive menu" below)
- **Standalone executables**: publish a single self-contained file for Windows or Linux directly from a Windows machine — no target-OS build machine or Docker needed (see "Building standalone executables" below)
- **Windows GUI** (`logbackup-gui.exe`): a WinForms click-and-go front end with tabs for backup, restore, retention, audit, and config — no command syntax needed (see "Windows GUI" below)

## Requirements

- [.NET 8 SDK](https://dotnet.microsoft.com/) or later (developed with the .NET 10 SDK, which builds the net8.0 target without issue)

## Project layout

```
LogBackup/
├── src/
│   ├── LogBackup.Core/            # domain logic: backup, restore, retention, encryption, hashing, tar/gzip packing
│   ├── LogBackup.Infrastructure/  # concrete adapters: local storage, key store, SQLite index, audit files, YAML config
│   └── LogBackup.CLI/             # command-line interface (logbackup), incl. UI localization
├── tests/LogBackup.Tests/         # automated tests (xUnit)
├── scripts/publish.ps1            # publishes self-contained single-file executables (Windows + Linux)
├── config/                        # configuration file location
├── docs/
└── LogBackup.slnx                 # solution file
```

## Quick start

Run all commands below from the repository root (where `LogBackup.slnx` lives). During development, invoke the CLI via `dotnet run`:

```bash
dotnet run --project src/LogBackup.CLI -- <command> [options]
```

Once built as a release binary, run `logbackup <command> [options]` directly.

### Building standalone executables (Windows & Linux)

#### From Windows (PowerShell)

```powershell
./scripts/publish.ps1
```

#### From macOS or Linux (bash)

```bash
chmod +x ./scripts/publish.sh
./scripts/publish.sh
```

Both scripts produce the same output:

```
publish/
├── win-x64/
│   ├── logbackup.exe       # CLI (Windows)
│   └── logbackup-gui.exe   # WinForms GUI (Windows only)
└── linux-x64/
    └── logbackup           # CLI (Linux)
```

Each executable bundles the .NET runtime — the target machine does not need the .NET SDK or runtime installed. On Linux, mark it executable once after copying it over:

```bash
chmod +x ./logbackup
./logbackup config init
```

To publish additional runtime identifiers (e.g. `linux-arm64`, `osx-arm64`):

```powershell
# PowerShell
./scripts/publish.ps1 -RuntimeIdentifiers linux-arm64,osx-arm64
# bash
./scripts/publish.sh linux-arm64,osx-arm64
```

Under the hood this runs `dotnet publish -r <rid> --self-contained true -p:PublishSingleFile=true`; see `LogBackup.CLI.csproj` for the full set of publish properties. Published binaries are not committed to source control (`/publish/` is gitignored) — rebuild them from source as needed.

### Windows GUI

Double-click `logbackup-gui.exe` (or run it from a terminal) to open a full WinForms window. Everything you can do from the CLI is available here as buttons and checkboxes — no command syntax required.

The window has six tabs:

| Tab | What it does |
| --- | --- |
| **Backup** | Choose a source (all configured sources or a custom folder), check "Incremental", click **Start backup** |
| **Manage backups** | Browse all backups in a grid; select a row and click **Details**, **Verify integrity**, **Restore…**, or **Delete…** |
| **Retention** | Apply or preview (dry-run) the retention policy |
| **Audit log** | Filter and browse audit records |
| **Repair** | Scan for and optionally delete incomplete `*.tmp` artifacts |
| **Settings** | Edit backup source list, destination folder, restore folder, and retention limits; click **Save settings** |

#### How to restore in the GUI

1. Go to the **Manage backups** tab.
2. Click the row of the backup you want to restore.
3. Click **Restore…** — a dialog appears.
4. Leave **Restore destination** empty to use the default restore folder (from Settings → Restore folder), or click **Browse folder…** to pick a custom path.
5. Tick **Overwrite existing files** only if you want to replace files already in the destination.
6. Leave **Force restore even if hash verification fails** unchecked unless you have a specific reason.
7. Click **Start restore**.

After a successful restore, a dialog shows you exactly which folder the files were written to. The status bar at the bottom also records the path, file count, and integrity result.

> **Note:** Restored files appear inside a subfolder named after the backup ID (e.g. `restore/20260903-153917-277/`). Open that folder to find your plaintext log files.

### Interactive menu

Running `logbackup.exe` with no arguments from a real terminal — or simply double-clicking it in Explorer — opens a menu instead of printing `--help` and exiting:

```
LogBackup - Interactive Menu
============================
You can also close this window and run logbackup.exe with command-line arguments instead.
↑↓ move   Enter select   Esc exit

 Back up configured log sources
 List known backups
 Show details for one backup
 Verify a backup's integrity
 Restore a backup
 Delete a backup
 Apply retention policy
 Show current configuration
 Initialize configuration file
 Read audit records
 Repair (clean up incomplete backups)
 Language: English
 Exit
```

- **`↑` / `↓`** moves the highlighted row, **`Enter`** selects it, **`Esc`** exits.
- Selecting a command prompts for whatever it needs (backup ID, output directory, yes/no flags, ...) and then runs the exact same code path as the equivalent CLI invocation — the menu is just an input layer on top of it, not a separate implementation.
- The **`Language`** row toggles the whole menu between English and 繁體中文 immediately, without needing `--lang` or an environment variable. This only affects the current session's display — see "Switching the UI language" below to make a language the permanent default.
- Piped/redirected invocations (scripts, CI, `logbackup.exe --help > out.txt`) are unaffected and always go straight through the normal CLI parser, never the menu.
- On Windows, if the executable is launched by double-click (its own freshly-spawned console, not one you already had open), the window also pauses on `Press any key to close this window...` after the menu session or a single-shot command finishes, so output never flashes and disappears.

### Switching the UI language

Both the `--help` text and every command's output support switching between English (`en`, default) and Traditional Chinese (`zh-TW`) at runtime. Resolution order, highest priority first:

1. **`--lang` / `-l` option** (per-invocation override, highest priority)
2. **`LOGBACKUP_LANG` environment variable** (good for a personal/machine-wide default)
3. **`ui.language` in the config file** (good for a team/project-wide default)
4. Falls back to English if none of the above are set

```bash
# One-off override to Traditional Chinese
dotnet run --project src/LogBackup.CLI -- --lang zh-TW list
dotnet run --project src/LogBackup.CLI -- -l zh-TW backup

# Set a default for the current shell session via an environment variable
# PowerShell
$env:LOGBACKUP_LANG = "zh-TW"
# bash
export LOGBACKUP_LANG=zh-TW

# Or bake it into the config file so the whole project defaults to Chinese
```

```yaml
ui:
  language: zh-TW
```

`--lang` overrides both the environment variable and the config file. Even `--help` reflects the resolved language, including command descriptions and option help text.

### 1. Build and test

```bash
dotnet build LogBackup.slnx
dotnet test LogBackup.slnx
```

### 2. Initialize the config file

```bash
dotnet run --project src/LogBackup.CLI -- config init
```

Writes a default config to `./config/logbackup.yaml` (does nothing if one already exists):

```yaml
backup:
  sources:
    - path: "./logs"
      recursive: true
  destination: "./backup"
  compression:
    enabled: true
    algorithm: "gzip"
  encryption:
    enabled: true
    algorithm: "AES-256-GCM"
    key_id: "default"
  hash:
    algorithm: "SHA-256"
retention:
  keep_days: 30
restore:
  default_directory: "./restore"
audit:
  enabled: true
  directory: "./audit"
ui:
  language: "en"
```

Edit `backup.sources` (the log directories to back up), `backup.destination` (where backups are stored), `retention` (retention policy), etc. as needed. Use `--config <path>` to point at a different config file.

```bash
# Show the currently effective configuration
dotnet run --project src/LogBackup.CLI -- config show
```

### 3. Set up an encryption key (development)

Backups are encrypted with AES-256-GCM; the key is resolved by `key_id` (`backup.encryption.key_id` in the config, `default` unless changed):

- **Development**: set the environment variable `LOGBACKUP_KEY_<KEY_ID_UPPERCASE>` to a base64-encoded 256-bit (32-byte) key. If unset, the tool **automatically** generates and persists a key on first use (Windows: DPAPI-encrypted under `%LocalAppData%\LogBackup\keys`; Linux/macOS: an owner-only-readable key file) — no manual setup required to just start using it.
- The key itself is never written to source code, Git, or backup metadata (`metadata.json` only ever records `key_id`, never the key material).

PowerShell example (supplying your own key):

```powershell
$env:LOGBACKUP_KEY_DEFAULT = [Convert]::ToBase64String((1..32 | ForEach-Object { Get-Random -Max 256 }))
```

### 4. Run a backup

```bash
# Full backup (per backup.sources in the config)
dotnet run --project src/LogBackup.CLI -- backup

# Incremental backup: only files changed since the last verified backup
dotnet run --project src/LogBackup.CLI -- backup --incremental

# Override the source directory for this run
dotnet run --project src/LogBackup.CLI -- backup --source ./logs
```

Example output:

```
Backup ID:        20260903-153917-277
Source:            C:\App\logs
Mode:              full
Files backed up:   2
Original size:     73 bytes
Encrypted size:    315 bytes
Encryption:        AES-256-GCM
Hash (SHA-256): ae89cda3bbb3d3c6dadb2590e7909c88c73a9365b07e3b5872ac05cc7f97210f
Status:            Verified
```

### 5. List backups and view details

```bash
dotnet run --project src/LogBackup.CLI -- list
dotnet run --project src/LogBackup.CLI -- info --id <backup-id>
```

### 6. Verify backup integrity

Recomputes the hash of a stored backup artifact and compares it against the recorded value:

```bash
dotnet run --project src/LogBackup.CLI -- verify --id <backup-id>
```

### 7. Restore a backup

```bash
# Restore to the default directory restore/<backup-id>/
dotnet run --project src/LogBackup.CLI -- restore --id <backup-id>

# Restore to a custom destination
dotnet run --project src/LogBackup.CLI -- restore --id <backup-id> --output ./my-restore

# Allow overwriting existing files at the destination
dotnet run --project src/LogBackup.CLI -- restore --id <backup-id> --overwrite

# Emergency override when hash verification fails (audited at high priority — avoid unless necessary)
dotnet run --project src/LogBackup.CLI -- restore --id <backup-id> --force
```

Restore flow: hash is verified first → on mismatch, the restore is aborted by default with a non-zero exit code → only on success does the tool decrypt, decompress, and write out plaintext files.

### 8. Retention policy (clean up old backups)

```bash
# Apply the retention policy from the config
dotnet run --project src/LogBackup.CLI -- retention

# Preview what would be deleted without deleting anything
dotnet run --project src/LogBackup.CLI -- retention --dry-run
```

### 9. Delete a single backup

```bash
dotnet run --project src/LogBackup.CLI -- delete --id <backup-id>
```

Prompts for confirmation by default; `--yes` skips the prompt (for scripted/automated use), and `--force` deletes even a locked backup.

### 10. View audit records

```bash
dotnet run --project src/LogBackup.CLI -- audit
dotnet run --project src/LogBackup.CLI -- audit --id <backup-id>
```

### 11. Crash recovery

If a backup is interrupted (power loss, crash, etc.), it may leave behind an incomplete `*.tmp` artifact. These are **never** treated as valid backups. Find and clean them up with:

```bash
dotnet run --project src/LogBackup.CLI -- repair          # list only
dotnet run --project src/LogBackup.CLI -- repair --delete # list and delete
```

## Command reference

| Command | Description |
| --- | --- |
| `config init` / `config show` | Initialize / inspect the config file |
| `backup [--source] [--incremental]` | Run a backup |
| `list` | List all backups |
| `info --id <id>` | Show detailed metadata for one backup |
| `verify --id <id>` | Re-verify backup integrity |
| `restore --id <id> [--output] [--overwrite] [--force]` | Restore a backup |
| `delete --id <id> [--yes] [--force]` | Delete a backup |
| `retention [--dry-run]` | Apply the retention policy |
| `audit [--id <id>]` | View audit records |
| `repair [--delete]` | Detect and clean up incomplete backups |

Every command also accepts the global options `--config <path>` / `-c <path>` to select a config file, and `--lang <en|zh-TW>` / `-l <en|zh-TW>` to select the UI language (see "Switching the UI language" above).

## Exit codes

The CLI returns meaningful exit codes so it integrates cleanly with scheduled jobs (cron, Task Scheduler) or CI/CD:

| Code | Meaning |
| --- | --- |
| 0 | Success |
| 1 | General error |
| 2 | Invalid arguments |
| 3 | File not found |
| 4 | Permission denied |
| 5 | Encryption error |
| 6 | Decryption error |
| 7 | Integrity verification failed |
| 8 | Backup not found |
| 9 | Retention error |
| 10 | Authorization failed |

## Security notes

- Encryption keys are never written to source code, Git, or backup metadata.
- By default, the original log is preserved **without any sanitization**, since it may be raw evidence needed for later forensics; the `sanitization` section in the config is currently a reserved field only — the masking logic itself is not implemented yet.
- Restore defaults to a separate directory and never overwrites production logs.
- For the full list of security requirements and what's not implemented yet, see the "Known gaps" section in [`CLAUDE.md`](./CLAUDE.md).


### Hardening (security review + penetration test)

| Area | Behaviour |
|---|---|
| Encryption format | `AES-256-GCM-CHUNKED`: 64 KiB authenticated chunks, per-file subkey via HKDF-SHA256, header bound into every chunk's AAD, final-chunk flag. Truncation, reordering, appended data, header edits and swapping artifacts between backups all fail authentication. Backups made by older versions (`AES-256-GCM`) still restore. |
| Restore | Streams decrypt → gunzip → untar in constant memory. Path traversal / rooted / ADS names, symlink/hardlink/device entries and writes through symlinked directories are refused; output is capped at the size recorded in the backup (decompression-bomb guard); a failed restore removes the files it created. |
| Storage | Every path is confined to the storage root, so a tampered index row cannot make `retention`/`delete`/`restore` touch files elsewhere. |
| Keys | Linux/macOS key files are created `0600` in a `0700` directory (no chmod race); creation is atomic. A malformed `LOGBACKUP_KEY_*` is an error, never a silent fallback to a different key. Restore never mints a new key. |
| Source scan | Symlinks/junctions in the log directory are skipped. |
| Dependencies | `dotnet list package --vulnerable --include-transitive` is clean; CA security analyzers report nothing. |

Known limits: audit logs are append-only by convention, not tamper-evident (no hash chain / external sink); Linux key files are not encrypted at rest (rely on file permissions); restoring an incremental backup yields only that run's changed files.

### Stress testing

```bash
dotnet build tests/LogBackup.Stress -c Release
dotnet tests/LogBackup.Stress/bin/Release/net8.0/LogBackup.Stress.dll <big|many|chain|meta|concurrent|retention> [size]
```

Each scenario runs in its own process and prints its peak working set. Reference results (this repo, Windows, 20-core):

| Scenario | Before | After |
|---|---|---|
| 256 MB log, backup + restore | peak **2062 MB**, 0.72 s + 0.36 s | peak **44 MB**, 0.27 s + 0.13 s |
| 2 GB log | would need ~16 GB RAM | peak **49 MB**, 1.7 s + 1.0 s |
| 20 000 files, incremental (1 % changed) | 1.28 s, peak 439 MB | 0.33 s, peak 123 MB |
| 12 incrementals, 10 files changed each | 10, 1990, 20, 1980 … files (bug) | 10, 10, 10 … |
| 40 concurrent backups | 39 unique IDs (data loss) | 40 unique IDs |
| List 150 backups × 2000 files | 0.76 s, grows with history | < 0.01 s |
| Incremental vs 150-backup history | 0.56 s | 0.04 s |
| Retention over 1000 backups | 1.96 s | 0.67 s |
