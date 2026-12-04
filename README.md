# FolderSyncEr

A cross-device file synchronization system built with .NET 8, featuring:
1. **[ASP.NET](http://asp.net) Core Web API Server**: Storage and metadata backend with SQLite (EF Core), JWT authentication, streaming file uploads/downloads, optimistic concurrency, and soft-delete tombstones.
2. **Avalonia Desktop Client**: Cross-platform MVVM client (Windows & Ubuntu) utilizing **Oire.SharpSync (1.0.4)** as the client-side synchronization engine, with OS-native credential storage (`ISecretStore`).
3. **Shared Contracts**: Common DTOs, route constants, and cross-platform path validation rules.

---

## Tech Stack & Architecture

- **Runtime**: .NET 8 (LTS)
- **Server**: ASP.NET Core Minimal APIs, Entity Framework Core 8, SQLite, Serilog, Swashbuckle (Swagger/OpenAPI).
- **Client**: Avalonia UI (CommunityToolkit.Mvvm), `sqlite-net-pcl`, OS credential managers (Windows Credential Manager / DPAPI, Linux Secret Service / libsecret).
- **Sync Engine**: `Oire.SharpSync` (pure .NET, Apache 2.0) running **strictly on the client**. The client speaks to the server via a custom REST adapter (`RestRemoteStorage : ISyncStorage`).

---

## Solution Layout

```
FolderSyncEr/
├── FolderSyncEr.sln
├── README.md                           # This document
├── build.version                       # Auto-incremented build counter for FolderSyncEr.Server
├── build.client.version                # Auto-incremented build counter for FolderSyncEr.Client.App
├── Directory.Build.targets             # Build settings (disables telemetry)
├── src/
│   ├── FolderSyncEr.Contracts/         # Shared DTOs, route/header constants, PathRules
│   ├── FolderSyncEr.Server/            # Web API backend, EF Core DB, blob store
│   ├── FolderSyncEr.Client.Platform/   # OS-native ISecretStore (Windows Credential Manager, Linux Secret Service, fallback)
│   ├── FolderSyncEr.Client.Api/        # Typed HTTP API client with auth token manager and auto-refresh handler
│   ├── FolderSyncEr.Client.Sync/       # SharpSync integration: RestRemoteStorage, SafeLocalStorage, GuardedSyncDatabase, PolicyConflictResolver, SyncCoordinator
│   └── FolderSyncEr.Client.App/        # Avalonia UI MVVM desktop application
└── tests/
    ├── FolderSyncEr.Server.IntegrationTests/ # End-to-end Web API integration tests
    ├── FolderSyncEr.Client.Tests/            # Client platform & API integration tests
    └── FolderSyncEr.Client.Sync.Tests/       # Sync engine, adapter, conflict resolver & decorator tests
```

---

## Getting Started: Running the Server

### 1. Prerequisites
- [.NET 8.0 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) or newer.
- SQLite is self-contained via `Microsoft.EntityFrameworkCore.Sqlite`.

### 2. Run the Web API Server
From the solution root directory:

```bash
dotnet run --project src/FolderSyncEr.Server
```

By default, the server will launch and listen on:
- `http://localhost:5000` (or `https://localhost:5001` if HTTPS is configured)
- **Web File Viewer**: [http://localhost:5000/](http://localhost:5000/) (built-in HTML/JS TreeView to sign in and inspect/download server files)
- **Interactive Swagger UI**: [http://localhost:5000/swagger](http://localhost:5000/swagger)

### 3. Default Credentials (Seeded on First Startup)
When the server starts up for the first time, it automatically creates the SQLite database (`foldersyncer.db`) and seeds an initial administrator account:

| Property | Default Value | Notes |
|---|---|---|
| **Username** | `admin` | Configurable in `appsettings.json` under `Bootstrap:AdminUsername` |
| **Password** | `AdminPassword123!` | Configurable in `appsettings.json` under `Bootstrap:AdminPassword` |
| **Role** | `Admin` | Has access to `/api/settings` and cross-user logs |

### 4. Configuration (`appsettings.json`) & Token Lifetimes
Key configuration sections in `src/FolderSyncEr.Server/appsettings.json`:
- `ConnectionStrings:DefaultConnection`: SQLite connection string (`Data Source=foldersyncer.db`).
- `Storage:Provider`: Blob storage backend — `"Local"` (default), `"Smb"` (alias `"Cifs"`), `"S3"`, `"Sftp"`, or `"Ftp"` (alias `"Ftps"`). See [Storage Providers (`Local`, `Smb`, `S3`, `Sftp`, `Ftp`)](#storage-providers-local-smb-s3-sftp-ftp) below.
- `Storage:RootPath`: Directory where file blobs are persisted when using the `Local` provider (defaults to `storage/`).
- `Storage:TempPath`: Optional local scratch directory used to stage in-flight uploads (SHA-256 hashing & conflict checks) before committing to `Smb` or `S3` (defaults to the OS temp folder).
- `Storage:MaxUploadBytes`: Maximum file upload size in bytes (defaults to `4294967296` = 4 GB).
- `Storage:VersionRetentionCount`: Number of previous file versions retained for recovery (defaults to `5`).
- `Jwt:Secret`: Secret key used for signing JWT access tokens (must be at least 256 bits).
- `Jwt:ExpiryMinutes`: Lifetime of short-lived JWT access tokens (defaults to `15` minutes).
- `Jwt:RefreshExpiryDays`: Lifetime of rotating refresh tokens (defaults to `30` days).

#### How Long Until a User Must Log In Again?
FolderSyncEr uses a two-token authentication model with **rolling refresh token rotation**:
1. **Access Token (`15 minutes` default)**: Sent as `Authorization: Bearer <token>` on API calls. When it expires, the user does **not** need to log in again.
2. **Refresh Token (`30 days` default, rolling)**: Whenever the 15-minute access token expires, the client (`AuthTokenManager`) automatically exchanges the refresh token in the background (`POST /api/auth/refresh`) for a new 15-minute access token **and** a brand-new 30-day refresh token.
3. **Effective Session Duration**: As long as the client connects to the server at least once every **30 days**, the user remains signed in indefinitely across app and machine restarts. A user only needs to sign in again if:
   - The client has been completely offline/inactive for more than 30 days,
   - The user explicitly clicks **Sign Out** (or the device is remotely signed out from the **Logged-In Devices** list), or
   - The server database is reset (e.g. via `./reset-server.sh`).

### 5. Automatic Build Version Incrementing (`v1.0.x`)
Every time the server or desktop client project is built (`dotnet build`, `dotnet run`, or `dotnet publish`), an MSBuild pre-compile target automatically increments the patch/build number (`1.0.0` -> `1.0.1` -> `1.0.2`, etc.):

- **How It Works**:
  - **Server (`src/FolderSyncEr.Server/FolderSyncEr.Server.csproj`)**: The `AutoIncrementBuildVersion` MSBuild target runs before `BeforeCompile;CoreCompile` (skipped during IDE design-time builds). It reads the integer counter in `build.version` at the repository root, increments it by `1`, writes the new value back to `build.version`, and generates `obj/.../AutoGeneratedBuildVersion.g.cs` with updated `[AssemblyVersion]`, `[AssemblyFileVersion]`, and `[AssemblyInformationalVersion]` attributes (`1.0.<BuildNumber>`).
  - **Desktop Client (`src/FolderSyncEr.Client.App/FolderSyncEr.Client.App.csproj`)**: The `AutoIncrementClientBuildVersion` target performs the same step using `build.client.version`.
  - **Changing Major/Minor Version or Resetting**: Update `<VersionMajor>` / `<VersionMinor>` in the `.csproj` file, or edit the integer in `build.version` / `build.client.version`.
- **Where the Version & Build Timestamp Are Displayed**:
  - **Build Console Output**: Prints `FolderSyncEr.Server build version incremented to v1.0.x` during compilation.
  - **Server Startup Log**: Logs `FolderSyncEr.Server starting — Version: v1.0.x, Compiled: yyyy-MM-dd HH:mm:ss UTC` to the console and `logs/server-*.log`.
  - **Status API (`GET /api/status`)**: Returns both `"version": "1.0.x"` and `"compiledUtc"`.
  - **Web File Viewer Header**: Displays `Online • v1.0.x • Built <timestamp>` in the top status badge.
  - **Desktop App**:
    - **Account & Connection Tab**: Displays `SERVER VERSION` (`v1.0.x`) and `SERVER COMPILED (UTC)` in the Server Connection Check card.
    - **Settings Tab**: Displays `Client Version` (`1.0.x`) and `Compiled DateTime` in the Application Information card at the bottom.

---

## Running the Desktop Client (Avalonia)

### 1. Run the Client Application
From the solution root directory:

```bash
dotnet run --project src/FolderSyncEr.Client.App
```

### 2. Client Features (Phase 2 & Phase 4 Full UI)
- **Status & Latency Checker**: Real-time roundtrip ping and server UTC time verification against `/api/status`.
- **Configurable Server URL & Port**: Enter any custom server URL and port (e.g. `http://localhost:5001`) and click **Save URL** to persist it to secure storage (`ISecretStore`) and apply it across the app.
- **Authentication & Active Devices**:
  - JWT login with automatic token refresh on expiry, session persistence across restarts, and secure logout.
  - Displays the current device name & ID (`Device: <Name> (<Id>)`) and lists all active logged-in devices (`GET /api/devices`), allowing users to remotely revoke/sign out any other device (`DELETE /api/devices/{id}`).
- **OS-Native Secret Storage (`ISecretStore`)**:
  - **Windows**: Windows Credential Manager (`advapi32.dll` CredWriteW/CredReadW/CredDeleteW) with fallback to DPAPI `ProtectedData`.
  - **Linux / Ubuntu**: FreeDesktop Secret Service via `libsecret-1.so.0` (SecretValue / secret_password_store_sync).
  - **Fallback**: Platform-independent AES-256-GCM encrypted file (`~/.config/foldersyncer/secrets.enc.bin` or `/tmp/foldersyncer/`) restricted to `0600` POSIX file permissions.
- **Synced Files View**:
  - Displays relative path, local size and UTC last-modified time, server version and SHA-256 prefix, server size and UTC last-modified time.
  - Colored sync status badges: **In sync** (green), **Local newer** (blue), **Server newer** (purple), **Conflict** (orange), **Error** (red).
  - Search box and quick filter dropdown ("All", "In sync", "Local newer", "Server newer", "Conflict", "Errors").
- **Deleted Files (Trash) View**:
  - Lists soft-deleted (tombstoned) files and folders from `/api/trash`, folding children into their deleted parent folder with item count and total size.
  - **Restore**: Restores a deleted file or folder (including contents deleted with the folder). If a file or folder now exists at the original path, restores it alongside as `name (restored yyyy-MM-dd).ext`.
  - **Delete Forever & Empty Trash**: Per-item permanent deletion and full trash purge with inline confirmation dialogs.
- **Activities View**:
  - A user-friendly 2-column activity feed: **Activity** and **When** (e.g. `You deleted readme.txt • 5min`, `Synced MyFile.doc • 8min`, `You created MyFile.doc • 1h`, `Connection lost • 2h`, `Connection re-established • 10min`, `Logged in as Admin • 1h 30m`).
  - Search box to filter events live by path, action, or keyword.
  - Persisted locally to disk (`activities.json` in the client configuration folder) with rolling retention (up to 1,000 entries) across application restarts.
  - Captures local file watcher events (`You created...`, `You modified...`, `You deleted...`, `You renamed...`), sync transfers (`Synced <file/folder>`), conflict warnings, connection lifecycle (`Connection lost` / `re-established`), OS network status (`Network offline` / `restored`), and auth session events (`Logged in as <User>`, `Logged out`).

####  Event Coverage:
Local File Actions:
 - You created <file>
 - You modified <file>
 - You deleted <file>
 - You renamed <old> to <new>
Sync Operations:
 - Synced <file> (when files are uploaded or downloaded by the sync engine)
 - Synced <folder> (when directories are created)
 - Conflict detected on <file>
Trash Actions:
 - Restored <file>
 - You deleted <file> forever
 - Trash emptied
Connection & Session Lifecycle:
 - Connection lost / Connection re-established
 - Network offline / Network restored
 - Logged in as <User> / Logged out
 - Sync paused / Sync resumed

- **Server Activity Logs Viewer**:
  - Paged server-side audit logs fetched directly from `/api/logs`.
  - Optional auto-refresh toggle (disabled by default to avoid unnecessary background polling; polls every 4 seconds when enabled).
  - Filter by action (`Upload`, `Download`, `Conflict`, `Delete`, `Move`, `Login`, `Error`) and result (`Success`, `Failure`, `Conflict`, `Rejected`).
- **Interactive Conflict Dialog**:
  - Modal overlay appearing when a conflict is encountered under the `Prompt` policy.
  - Side-by-side comparison cards (Size, Last Modified UTC, SHA-256 prefix, Originating Device).
  - Interactive decision actions: **Keep Local**, **Keep Server**, and **Keep Both (Rename Loser)**.
- **Settings, Administration & Diagnostics**:
  - **Change Synced Folder**: Path validation with an explicit warning dialog explaining how changing the sync directory affects the local sync state database.
  - **Conflict Policy Selection**: Choose between `KeepBoth` (automatic loser rename), `NewestWins` (UTC timestamp comparison), or `Prompt` (interactive modal).
  - **Allow Untrusted / Self-Signed SSL Certificates**: Configurable toggle in **Settings -> Server Connection URL** (`AllowUntrustedCertificates`, default `false`). Allows connecting to internal HTTPS servers (e.g. `https://foldersync.house.lan/` or self-signed homelab certificates) without triggering `The SSL connection could not be established`.
  - **Update Cooldown (Trailing-Edge Debouncing)**: Configurable quiet period in **Settings -> System Tray & Background Sync** (`UpdateCooldownSeconds`, default `30` seconds, range 1–300s). When a file is written or changed, a countdown begins; each new write event resets the countdown so rapid successive edits (e.g. text editors, IDEs, auto-saving office tools) are bundled into a single sync run and uploaded once quiet, preventing excessive server version increments and network churn.
  - **Max Wait Ceiling**: Configurable hard ceiling in **Settings -> System Tray & Background Sync** (`MaxWaitSeconds`, default `300` seconds / 5 minutes, range 10–3600s). Guards against infinite cooldown resets: if an application continuously writes without pause, sync is guaranteed to trigger once the max wait ceiling is reached. Tooltip explanations are available on hover in the UI.
  - **Sync Interval**: Configurable periodic background scan frequency (seconds).
  - **Start Minimized to Tray**: Configurable toggle (`StartMinimized`, default `false`) to launch the app directly into the system tray without showing the main window on startup.
  - **Close-to-Tray**: Configurable toggle to minimize to notification tray on window close.
  - **Admin Folder Archive**: One-click download of the user's remote files bundled as a compressed ZIP archive (`GET /api/files/export`).
  - **App Settings & Log File Links**: Clickable file path links at the bottom of the Settings tab to open `settings.json` and the current daily client log file (`Logs/app-yyyy-MM-dd.log`) in the system's default text editor / viewer.
- **Client Daily File Logging (`ClientFileLoggerProvider`)**:
  - **Location**: Stored inside a `Logs` subfolder of the app's configuration directory:
    - **Linux**: `~/.config/foldersyncer/Logs/app-yyyy-MM-dd.log`
    - **Windows**: `%LOCALAPPDATA%\FolderSyncEr\Logs\app-yyyy-MM-dd.log`
  - **Retention**: One log file per UTC day (`app-yyyy-MM-dd.log`), automatically pruning log files older than **30 days**.
  - **Logged Events**:
    - Every HTTP API request (`Method` + `Url`), HTTP response status code, and network/transport error (`AuthHeaderHandler`).
    - Server connection checks succeeding or failing (`FileSyncApiClient.CheckConnectionAsync`).
    - File uploads to the server (start, byte size, resulting server version, or 409 conflict), remote directory creation, remote deletions, moves/renames, and trash restores (`FileSyncApiClient`).
    - Local file and folder change-detection events (`Created`, `Changed`, `Deleted`, `Renamed`) from `FileSystemWatcher` (`SyncCoordinator`), as well as local file writes, directory creations, moves, and `.sync-trash` operations (`SafeLocalStorage`).
- **System Tray Integration (`TrayIcon`)**:
  - **Dynamic Tray Icon States**:
    - **Grey folder icon** (`icon-offline.png`): Disconnected / unable to reach the server.
    - **Blue folder icon with green tick** (`icon-synced.png`): Connected to the server and all files are in sync.
    - **Blue folder icon** (`icon.png`): Connected and syncing or local/remote changes pending.
  - Tray menu options: **Open FolderSyncEr**, **Sync Now**, **Pause / Resume Sync**, and **Quit**.
  - **Linux Desktop Environment Caveats**:
    - Default GNOME Shell on Ubuntu does not display system tray icons out of the box unless the AppIndicator / Ayatana extension (`gnome-shell-extension-appindicator`) is enabled:
      ```bash
      sudo apt install gnome-shell-extension-appindicator
      ```
    - In desktop environments with native notification area support (KDE Plasma, XFCE, Cinnamon, MATE) or when the GNOME extension is enabled, Avalonia's `TrayIcon` integrates into the top/bottom system panel.
    - If no tray notification area is present, the window close-to-tray behavior can be toggled off in the Settings tab, allowing standard window exit.

### 3. Sync Engine & Safety Decorators (Phase 3 Integration)
- **Engine**: Powered by `Oire.SharpSync (1.0.4)` running purely on the desktop client.
- **`RestRemoteStorage : ISyncStorage`**: Custom remote storage adapter translating SharpSync operations into REST calls (`IFileSyncApi`).
  - `ListItemsAsync`: Serves instantly from an in-memory `RemoteSnapshot` without per-directory HTTP network requests (Mitigating R2).
  - `ComputeHashAsync`: Serves Base64 SHA-256 directly from `RemoteSnapshot` without downloading file content (Mitigating R2/R9).
  - `WriteFileAsync`: Streams data to `PUT /api/files` with `If-Match: "<baseSha256>"` or `If-None-Match: *`. Intercepts HTTP 409 conflict responses, notifies `RunFailureRegistry`, and aborts erroneous sync states.
- **`SafeLocalStorage : ISyncStorage`**:
  - **Atomic Writes**: Writes incoming content to `.foldersyncer/tmp/<guid>.tmp` before atomic move/replace, ensuring no partial files are left on disk (Mitigating R3).
  - **Safe Trash Deletion**: Instead of destructive `File.Delete`, files and directories are safely preserved under `.foldersyncer/trash/<yyyyMMddTHHmmssZ>/...` (Mitigating R4).
  - **Hash Caching**: Caches file hashes by `(path, size, mtimeUtc)` to eliminate expensive SHA-256 recomputation across scans for unchanged local files (Mitigating R9).
- **`GuardedSyncDatabase : ISyncDatabase`**: Wraps `SqliteSyncDatabase`, intercepting `UpdateSyncStateAsync` to suppress false `SyncStatus.Synced` records when a file operation failed or conflicted during the run (Mitigating R1). Stamps remote server versions into `SyncState.ETag` for seamless UI display.
- **`PolicyConflictResolver : IConflictResolver`**: Configurable conflict resolution:
  - `KeepBoth`: Copies the local file to `name (conflict <device> <yyyyMMddTHHmmssZ>).ext` and downloads the server version as the primary file, preventing data loss.
  - `NewestWins`: Automatically compares local vs remote last modified UTC timestamps.
  - `Prompt`: Triggers `IConflictPromptHandler` to allow interactive decision (Keep Local / Keep Server / Keep Both).
- **`SyncCoordinator`**: Top-level coordinator managing `FileSystemWatcher` debounced change detection, periodic background scans, pre-sync untracked seeding (Mitigating R8), and pause/resume lifecycle controls.

### 4. Server Reconnection & Network Resilience (Exponential Backoff with Jitter)
FolderSyncEr features robust network disconnection handling and intelligent server reconnection coordination (`BackoffRetryPolicy` & `NetworkConnectivityService`):

#### Truncated Exponential Backoff with Jitter
When the server cannot be reached during periodic syncs, file change pushes, or background connection checks, the client uses **Truncated Exponential Backoff with Jitter** to progressively scale back retry attempts, preventing server thundering-herd spikes while remaining responsive.

- **Formula**:
  $$\text{Delay} = \min(\text{MaxInterval}, \text{BaseInterval} \times \text{Multiplier}^{(\text{attempt} - 1)}) \times (1 \pm \text{JitterRatio})$$
- **Parameters**:
  - `BaseInterval`: **1 minute** (60 seconds)
  - `Multiplier`: **2.0**
  - `MaxInterval (Cap)`: **60 minutes** (3,600 seconds)
  - `JitterRatio`: **±10%** (multiplied by a uniform random factor between $0.90$ and $1.10$)

#### Retry Schedule Timeline
| Attempt | Calculation | Scheduled Range (±10% Jitter) | Approx Delay | Cumulative Elapsed Time |
|---|---|---|---|---|
| **#1** | $1\text{m} \times 2^0 = 1\text{m}$ | $54\text{s} - 66\text{s}$ | $\sim 1\text{ min}$ | $\sim 1\text{ min}$ |
| **#2** | $1\text{m} \times 2^1 = 2\text{m}$ | $108\text{s} - 132\text{s}$ | $\sim 2\text{ min}$ | $\sim 3\text{ min}$ |
| **#3** | $1\text{m} \times 2^2 = 4\text{m}$ | $3.6\text{m} - 4.4\text{m}$ | $\sim 4\text{ min}$ | $\sim 7\text{ min}$ |
| **#4** | $1\text{m} \times 2^3 = 8\text{m}$ | $7.2\text{m} - 8.8\text{m}$ | $\sim 8\text{ min}$ | $\sim 15\text{ min}$ |
| **#5** | $1\text{m} \times 2^4 = 16\text{m}$ | $14.4\text{m} - 17.6\text{m}$ | $\sim 16\text{ min}$ | $\sim 31\text{ min}$ |
| **#6** | $1\text{m} \times 2^5 = 32\text{m}$ | $28.8\text{m} - 35.2\text{m}$ | $\sim 32\text{ min}$ | $\sim 1\text{ hr } 3\text{ min}$ |
| **#7** | $\min(60\text{m}, 64\text{m}) = 60\text{m}$ | $54\text{m} - 66\text{m}$ | $\sim 60\text{ min (Cap)}$ | $\sim 2\text{ hr } 3\text{ min}$ |
| **#8+** | $\min(60\text{m}, 128\text{m}) = 60\text{m}$ | $54\text{m} - 66\text{m}$ | $\sim 60\text{ min (Cap)}$ | $+60\text{ min}$ per attempt |

#### Multi-Port OS Network Detection (`INetworkConnectivityService`)
- **Native OS Event Listeners**: Hooks `NetworkChange.NetworkAvailabilityChanged` and `NetworkChange.NetworkAddressChanged` across Windows and Linux.
- **Multi-Port Awareness**: Supports systems with multiple network interfaces (e.g. Wi-Fi + Ethernet, dual 10GbE NICs, or VPNs). Inspects all non-loopback network adapters with `OperationalStatus.Up` and valid assigned unicast IP addresses.
- **Offline Pause**: If all network interfaces are disconnected or cables are unplugged, retries are paused immediately to prevent useless TCP socket exhaustion and CPU churn.

#### State Reset Conventions
The backoff policy resets to attempt 0 and restores normal scheduling under the following conditions:
1. **Successful Sync / Connection**: As soon as the server is reached and preflight or sync succeeds, failure counters reset.
2. **Network Restored**: When OS network connectivity returns (e.g., Ethernet plugged in or Wi-Fi reconnects), backoff is reset immediately and an immediate reconnection probe is executed.
3. **Manual Action**: Clicking **Sync Now** immediately resets the backoff policy and attempts a connection.

#### Front-End Countdown & Tooltips
- Under the title in the client's top bar:
  - **Server Unreachable**: Displays an amber indicator with a live countdown `• Next retry in 00:45` updating every second.
  - **Countdown Tooltip**: Displays the attempt count, approximate interval, and cause: `Attempt #2 • Backoff interval: ~2m (Server unreachable)`.
  - **Network Offline**: If the machine's physical network adapters are disconnected, displays a red indicator `• Network Offline` with tooltip `No active network adapters detected (Retries paused until network reconnects)`.
  - **Last Sync Indicator**: Displays exact UTC time when connected, or relative time (`5min ago`, `1hr 25min ago`) when disconnected, updated every 10 seconds.

---

## Running the Tests

Integration tests run against an in-process test server using `Microsoft.AspNetCore.Mvc.Testing` (`WebApplicationFactory`), with isolated temporary SQLite databases and storage directories created per test run.

Run all tests from the repository root:

```bash
dotnet test
```

To run without restoring (in offline/sandboxed environments):

```bash
dotnet test --no-restore
```

To run with detailed test log output:

```bash
dotnet test --logger "console;verbosity=normal"
```

### Test Suites (215 Tests Total)
- **`FolderSyncEr.Server.IntegrationTests` (23 tests)**: Full ASP.NET Core Web API server tests against SQLite EF Core, verifying JWT auth, immediate device token revocation in validation pipeline, token rotation, device management & revocation, streaming uploads/downloads, atomic writes, optimistic concurrency, soft delete tombstones, and admin ZIP export.
- **`FolderSyncEr.Client.Tests` (66 tests)**: Client platform and UI viewmodel tests verifying Activities feed persistence, deduplication, search filtering and relative time formatting (`ActivitiesViewModel`), Truncated Exponential Backoff with Jitter scheduling & formatting, multi-NIC network detection (`INetworkConnectivityService`), countdown UI indicators & state resets, OS secret stores (`ISecretStore`), daily rolling file logger (`ClientFileLoggerProvider`) with 30-day pruning, token management with 401 automatic single-flight token refresh and offline resilience, `FileListViewModel` (local/remote merge, badge logic, and descending local date sorting), `LogsViewModel` (filters & pagination), `ConflictPromptViewModel` (interactive resolution), `SettingsViewModel` (folder migration warning, URL persistence, `StartMinimized`, `settings.json` & log file links, and ZIP export), `ClientSettingsManager` (atomic JSON loading & saving), `LoginViewModel` (active devices list & remote device sign-out), and `ConnectionCheckViewModel` (explicit URL save & persistence).
- **`FolderSyncEr.Client.Sync.Tests` (87 tests)**: SharpSync integration and hardening tests verifying `RestRemoteStorage`, `SafeLocalStorage` (atomic writes + trash recovery + hash cache + sharing violation resilience), `GuardedSyncDatabase` (R1 failure suppression + version tagging), `PolicyConflictResolver` (keep-both, newest-wins, prompt), `SyncCoordinator` (cooldown debounce, max wait ceiling, single-flight sync), and exhaustive cross-platform path validation rules (`PathRules`).
- **`FolderSyncEr.EndToEndTests` (39 test cases across 36 scenarios)**: Full 2-client + 1-real-server end-to-end tests spinning up an in-process `FolderSyncEr.Server` (`WebApplicationFactory`) with two independent `SyncCoordinator` instances (`device-a`, `device-b`), per-client `FaultInjectionHandler` network fault simulation, and convergence assertions (SHA-256 integrity, folder tree parity, timestamps, server parity, and clean `.foldersyncer/tmp/`).

### End-to-End Tests (`FolderSyncEr.EndToEndTests`)

Run all End-to-End tests:

```bash
dotnet test tests/FolderSyncEr.EndToEndTests/FolderSyncEr.EndToEndTests.csproj
```

Run a specific category using `--filter "Category=<Name>"`:

```bash
dotnet test tests/FolderSyncEr.EndToEndTests/FolderSyncEr.EndToEndTests.csproj --filter "Category=NetworkFaults"
dotnet test tests/FolderSyncEr.EndToEndTests/FolderSyncEr.EndToEndTests.csproj --filter "Category=Conflicts"
```

#### Test Coverage by Category

| Category (`[Trait]`) | Test | Scenario |
|---|---|---|
| **`CoreSync`** | `T01_SingleFileCreate_AppearsOnClientB_WithIntegrityAndTimestamp` | Copy a file to Client A, sync A then B; verify SHA-256 integrity, size, and preserved timestamp on Client B. |
| **`CoreSync`** | `T02_BidirectionalSync_BothClientsConvergeWithZeroConflicts` | Create `a.txt` on A and `b.txt` on B simultaneously; verify both converge with zero conflicts. |
| **`CoreSync`** | `T03_FileModificationPropagation_LargerSmallerAndSameSizeEdits` | Edit a synced file on A (larger, smaller, and same-size different-content); verify updates propagate cleanly to B. |
| **`CoreSync`** | `T04_FileDeletionPropagation_RemovesFromClientBAndTombstonesOnServer` | Delete a synced file on A; verify removal on B, retention in B's `.foldersyncer/trash/`, and server tombstone. |
| **`CoreSync`** | `T05_FolderWithMultipleFiles_NestedTreeSyncsIntact` | Copy a 4-level nested folder tree with multiple files into A; verify exact directory structure and file integrity on B. |
| **`CoreSync`** | `T06_EmptyFolders_SyncToClientBAndSurviveSubsequentSyncs` | Create top-level and nested empty folders on A; verify they sync to B and survive subsequent syncs. |
| **`CoreSync`** | `T07_FileRenameAndMove_PropagatesCleanlyToClientB` | Rename a file in place and move a file across folders on A; verify old paths are removed and new paths appear intact on B. |
| **`CoreSync`** | `T08_IdempotentConsecutiveSyncs_ZeroUploadsDownloadsConflictsOrErrors` | Run 3 back-to-back syncs with no changes; verify zero uploads, zero downloads, zero conflicts, and zero errors. |
| **`FileTypesAndEdgeCases`** | `T09_DiverseFileTypes_AllSyncByteForByteIdentical` | Sync `.txt` (UTF-8 with/without BOM), `.json`, `.pdf`, `.png`, `.jpg`, `.docx`, `.xlsx`, `.zip`, `.sh`, extensionless `Makefile`, and dotfiles (`.env`, `.gitignore`); verify SHA-256 parity. |
| **`FileTypesAndEdgeCases`** | `T10_ZeroByteFiles_CreateExpandAndTruncateBackToZero` | Sync a 0-byte file, expand it to non-empty, then truncate back to 0 bytes across both clients. |
| **`FileTypesAndEdgeCases`** | `T11_LargeBinaryFile_StreamsWithProgressAndMatchesSha256` | Sync a 10 MB random binary file; verify streaming upload/download and SHA-256 integrity. |
| **`FileTypesAndEdgeCases`** | `T12_SpecialCharactersAndUnicodeFilenames_SyncCleanly` | Sync filenames with spaces, parentheses, `#`, `%`, `&`, `+`, quotes, accented characters, CJK, and emoji. |
| **`FileTypesAndEdgeCases`** | `T13_ExcludedAndTemporaryFiles_AreNotUploadedOrSynced` | Verify `.foldersyncer/**`, `*.tmp`, `*.swp`, `*.crswap`, `~*`, `.#*`, and `* (conflict *` are never uploaded or synced. |
| **`FileTypesAndEdgeCases`** | `T14_InvalidPathHandling_DoesNotBlockValidFilesInSameBatch` | Verify a cross-platform invalid filename (trailing space) fails gracefully without blocking valid files in the same batch. |
| **`NetworkFaults`** | `T15_MidUploadNetworkDrop_NoCorruptFileExposed_ResumesCleanlyOnReconnect` | Abort a 2 MB upload from Client A at ~30%; verify no partial/corrupt file is exposed to B and upload resumes intact on reconnect. |
| **`NetworkFaults`** | `T16_MidDownloadNetworkDrop_NoHalfWrittenFile_ResumesCleanlyOnReconnect` | Abort a 2 MB download on Client B at ~25%; verify no half-written file or lingering temp file is left and download resumes intact. |
| **`NetworkFaults`** | `T17_ServerUnavailableMidBatch_RemainingFilesRetryAndSucceedAfterReconnect` | Drop connection after 2 of 5 files upload; verify remaining 3 retry and converge after reconnect. |
| **`NetworkFaults`** | `T18_Transient503Error_UnaffectedFilesSyncAndFailedFileRetriesNextRun` | Inject a one-shot HTTP 503 on one file; verify unaffected files still sync and the failed file retries and succeeds on the next run. |
| **`NetworkFaults`** | `T19_AccessTokenExpiry_RefreshesSeamlesslyAndCompletesSync` | Force Client A's JWT access token to expire; verify `AuthHeaderHandler` refreshes transparently and sync completes. |
| **`OfflineAndReconnect`** | `T20_OfflineMixedOperationsOnClientA_ReconnectSyncsExactFinalState` | Disconnect A, perform creates, deletes, edits, and delete-then-recreate offline, reconnect and sync; verify B matches A's exact final state. |
| **`OfflineAndReconnect`** | `T21_OfflineOperationsOnBothClients_NonOverlappingPathsConvergeWithZeroConflicts` | Disconnect both A and B, mutate disjoint path sets on each, reconnect; verify full convergence with zero conflicts. |
| **`OfflineAndReconnect`** | `T22_OfflineDeleteThenRecreateSamePath_SyncsNewContentWithoutDeleting` | Delete and recreate `doc.txt` with new content while offline on A; verify B receives the new file instead of deleting it. |
| **`OfflineAndReconnect`** | `T23_OfflineFolderDeleteAndRecreate_ClientBConvergesToExactNewFiles` | Delete a 5-file folder and recreate it with 2 new files while offline on A; verify B converges to the exact 2 new files. |
| **`Conflicts`** | `T24_TrueEditVsEditConflict_KeepBoth_FiresConflictEventAndPreservesBothVersions` | Divergent edits to `notes.txt` on A and B under `KeepBoth`; verify `ConflictDetected` fires, server version is kept, and local version is saved as a conflict copy. |
| **`Conflicts`** | `T25_IdenticalConcurrentEdits_ProducesZeroConflictFiles` | Both A and B edit `same.txt` to identical content offline; verify SHA-256 comparison resolves as `Skip` with zero conflict files. |
| **`Conflicts`** | `T26_NewestWinsPolicy_NewerTimestampWinsCleanlyAcrossBothClients` | Divergent edits under `NewestWins`; verify the newer UTC timestamp wins cleanly across both clients with no conflict copy. |
| **`Conflicts`** | `T27_PromptPolicy_HonorsUserResolutionChoice` *(3 cases: `KeepLocal`, `KeepServer`, `KeepBoth`)* | Divergent edits under `Prompt`; verify `IConflictPromptHandler` is invoked and each resolution choice produces the expected state. |
| **`Conflicts`** | `T28_ModifyVsDeleteConflict_PreservesEditedDataWithoutSilentLoss` *(2 cases: delete-first & modify-first)* | Client A edits a file while Client B deletes it (tested in both sync orders); verify A's edited content is never silently lost. |
| **`Conflicts`** | `T29_ConcurrentFirstTimeCreation_SamePathDifferentContent_FiresConflictAndPreservesBoth` | Both A and B create `new.txt` for the first time with different content; verify conflict detection fires and both versions are preserved. |
| **`Conflicts`** | `T36_SharedDirectoryTimestampDrift_DoesNotTriggerFalseDirectoryConflict` | Both A and B have the same folder (`test/test2`) with differing directory mtimes; verify zero false directory conflicts and clean syncing of child files. |
| **`TimingAndTimestamps`** | `T30_TimestampPreservation_ClientBPreservesOriginalModifiedUtc` | Set a historical UTC modified timestamp on A; verify Client B preserves it within ±2s. |
| **`TimingAndTimestamps`** | `T31_RapidSameSizeEditWithinChangeDetectionWindow_DetectedByChecksumAndSynced` | Modify a synced file within 500ms keeping identical byte length (`aaaa` → `bbbb`); verify checksum detection catches and syncs it. |
| **`TimingAndTimestamps`** | `T32_FileSystemWatcherDebounce_CoalescesBurstAndSyncsWithinMaxWait` | Write a burst of 20 files with background watcher enabled; verify debounce coalesces them into 1–5 runs and all 20 sync to B. |
| **`TimingAndTimestamps`** | `T33_SingleFlightQueuing_FollowUpSyncRunsAutomaticallyAndPicksUpNewChange` | Trigger a second file write and sync while a sync is already in-flight; verify the queued follow-up pass runs automatically and syncs both files. |
| **`TrashAndRestore`** | `T34_LocalTrashRetention_DeletedFilePreservedInClientBTrashFolder` | Delete a synced file on A; verify Client B moves its local copy into `.foldersyncer/trash/` with intact original content. |
| **`TrashAndRestore`** | `T35_ServerTrashRestore_PropagatesRestoredFileToBothClients` | Delete a file on A, propagate to B, restore via `/api/trash/{id}/restore`; verify the next sync downloads the restored file intact to both A and B. |

### Integration Test Credentials
The test suite in `FolderSyncEr.Server.IntegrationTests` configures a dedicated test admin account per test fixture:
- **Username**: `testadmin`
- **Password**: `Admin12345!`
- **Device IDs**: `dev-1`, `dev-upload`, `dev-download`, `dev-cc-1`, etc.

---

## API Summary & SharpSync Mapping

All endpoints require a Bearer token (`Authorization: Bearer <token>`) except `/api/status`, `/api/auth/login`, and `/api/auth/refresh`.

| Method | Endpoint | Description | SharpSync Mapping |
|---|---|---|---|
| `GET` | `/api/status` | Anonymous health check, version, server UTC time, compile UTC datetime, DB reachability | `TestConnectionAsync` |
| `POST` | `/api/auth/login` | Login with username, password, and device info. Returns JWT + refresh token. Rate-limited (10 req/min per IP) | Client Authentication |
| `POST` | `/api/auth/refresh` | Refresh JWT with rotation & reuse revocation | Auth handler |
| `POST` | `/api/auth/logout` | Revoke active refresh tokens for the calling device | Client Logout |
| `GET` | `/api/auth/me` | Fetch profile of currently authenticated user | Connection verification |
| `GET` | `/api/files` | List file metadata. Supports `sinceSeq`, `since` (UTC), `includeDeleted`, `cursor`, and `limit` | Snapshot listing (`ListItemsAsync`, `GetItemAsync`) |
| `GET` | `/api/files/meta?path=` | Get single file metadata by relative path | `GetItemAsync` fallback |
| `GET` | `/api/files/{id}` | Get single file metadata by unique file ID | UI / Details |
| `GET` | `/api/files/{id}/content` | Stream file contents. Supports `Range` headers (HTTP 206) and returns `ETag: "<sha256>"` | `ReadFileAsync` |
| `PUT` | `/api/files?path=` | Stream file upload (atomic temp-then-move). Supports `If-Match`, `If-None-Match`, `X-Content-SHA256`, `X-Base-Version`. Returns 409 on conflict | `WriteFileAsync` |
| `POST` | `/api/directories` | Create directory metadata entry | `CreateDirectoryAsync` |
| `DELETE`| `/api/files/{id}` | Soft delete (tombstone) with `If-Match` precondition | `DeleteAsync` |
| `GET` | `/api/trash` | List top-level deleted (tombstoned) files and folders | Deleted Files tab |
| `POST` | `/api/trash/{id}/restore` | Restore a deleted file/folder (optionally at `targetPath` as a copy) | Deleted Files tab |
| `DELETE` | `/api/trash/{id}` | Permanently delete a tombstoned item and its stored version blobs | Deleted Files tab |
| `DELETE` | `/api/trash` | Empty trash: permanently delete all tombstoned items and blobs for the user | Deleted Files tab |
| `GET` | `/api/snapshots/folders` | List top-level folders with snapshot counts and total snapshot disk cost | Snapshots tab |
| `GET` | `/api/snapshots?folder=` | List linear snapshots for a top-level folder | Snapshots tab / Web Viewer |
| `POST` | `/api/snapshots` | Create a named snapshot for a top-level folder | Snapshots tab |
| `PATCH` | `/api/snapshots/{id}` | Rename an existing snapshot | Snapshots tab |
| `GET` | `/api/snapshots/{id}/restore-preview` | Preview affected files and newer snapshots that will be deleted on restore | Snapshots tab |
| `POST` | `/api/snapshots/{id}/restore` | Destructive VM-style rollback to a snapshot (deletes newer snapshots) | Snapshots tab |
| `DELETE` | `/api/snapshots/{id}` | Delete a single snapshot and garbage-collect unreferenced blobs | Snapshots tab |
| `DELETE` | `/api/snapshots?folder=` | Delete all snapshots for a top-level folder and reclaim space | Snapshots tab |
| `GET` | `/api/snapshots/{id}/export` | Stream snapshot contents as an on-demand ZIP archive | Snapshots tab |
| `POST` | `/api/files/move` | Rename or move file path | `MoveAsync` |
| `PATCH`| `/api/files/{id}` | Update last modified UTC timestamp | `SetLastModifiedAsync` |
| `GET` | `/api/storage` | Returns total disk space, used space, quota, and Active vs. Snapshots breakdown | `GetStorageInfoAsync` / Accounts tab |
| `GET` | `/api/logs` | Query paged server activity logs (scoped to user, filterable by action/result/date) | Log viewer |
| `POST` | `/api/logs/client` | Report client-side sync events and errors to the server log | Diagnostics |
| `GET/PUT`| `/api/settings` | Admin-only API key/value settings | Settings management |
| `GET/POST`| `/api/users` | Admin-only user list (with quota & usage summary) and new regular user creation | Web User Admin |
| `PATCH` | `/api/users/{id}/status` | Admin-only enable, disable, or mark/restore deleted user | Web User Admin |
| `PUT` | `/api/users/{id}/password` | Admin-only change a regular user's password | Web User Admin |
| `GET` | `/api/users/{id}/storage` | Admin-only per-user storage and quota breakdown | Web User Admin (Details) |
| `PUT` | `/api/users/{id}/quota` | Admin-only set or clear a user's storage quota limit | Web User Admin (Details) |
| `GET/DELETE`| `/api/devices`, `/api/devices/{id}` | List or revoke user devices | Device management |

---

## Server Data & Blob Storage Design

1. **Per-User Blob Layout**: File contents are stored under each user's sanitized username prefix, indexed by GUID to prevent path traversal and cross-platform filename conflicts:
   ```
   <username>/<fileId[0..2]>/<fileId>/<version>.blob
   ```
2. **Atomic Staged Writes**: Incoming uploads are streamed to a local temporary scratch file (`LocalTempUploadStager`) while computing SHA-256 incrementally and enforcing `Storage:MaxUploadBytes`. Only after hash and optimistic concurrency checks pass is the blob committed to the configured storage backend (`Local`, `Smb`, or `S3`). Rejected or conflicting uploads are discarded locally without writing to remote storage.
3. **Monotonic Change Sequence**: Changes increment a per-user sequence number (`ChangeSeq`), allowing clients to poll updates reliably without clock-skew issues.
4. **Optimistic Concurrency**:
   - `If-Match: "<baseSha256>"`: Verifies the client's base hash before updating. If changed on the server, responds with `409 Conflict` containing both `client` and `server` version metadata.
   - `If-None-Match: *`: Ensures file does not already exist when uploading a newly created local file.

### Storage Providers (`Local`, `Smb`, `S3`, `Sftp`, `Ftp`)

The server abstracts all blob I/O behind `IBlobStorageService` (`src/FolderSyncEr.Server/Storage/`), allowing you to choose the storage backend via `Storage:Provider` with zero client changes. On startup, the server logs the active provider: `FolderSyncEr.Server starting — Version: v..., Storage: <Provider>`.

| Provider (`Storage:Provider`) | Implementation | Best For | HTTP Range (206) | Capacity Reporting (`/api/storage`) |
|---|---|---|---|---|
| **`Local`** *(default)* | `LocalBlobStorageService` | Single-node servers, local SSD/HDD, or OS-mounted volumes | Yes | OS `DriveInfo` on `Storage:RootPath` |
| **`Smb`** *(alias: `Cifs`)* | `SmbBlobStorageService` (`SMBLibrary`, pure .NET SMB2) | NAS devices (TrueNAS, Synology, Samba, Windows shares) without needing OS mounts | Yes (seekable SMB stream) | Share capacity via `FileFsFullSizeInformation` |
| **`S3`** | `S3BlobStorageService` (`AWSSDK.S3`) | AWS S3, MinIO, Cloudflare R2, Backblaze B2, Garage, Ceph | No (non-seekable stream) | DB-tracked `FileVersions` usage vs. `Storage:UserQuotaBytes` |
| **`Sftp`** | `SftpBlobStorageService` (`SSH.NET`) | Linux/NAS SSH servers, Hetzner Storage Box, remote VPS storage | Yes (seekable SFTP stream) | DB-tracked `FileVersions` usage vs. `Storage:UserQuotaBytes` |
| **`Ftp`** *(alias: `Ftps`)* | `FtpBlobStorageService` (`FluentFTP`) | Legacy NAS/FTP servers and FTPS (Explicit/Implicit TLS) targets | No (forward-only stream) | DB-tracked `FileVersions` usage vs. `Storage:UserQuotaBytes` |

> [!NOTE]
> Switching `Storage:Provider` on an existing server does **not** automatically migrate blobs already written to the previous backend. Because all three providers use the same canonical `<username>/<prefix>/<fileId>/<version>.blob` layout, you can migrate by copying existing blob files to the new backend (matching `BasePath` / `KeyPrefix`) while the server is stopped, then updating `Storage:Provider`.

#### 1. Local Disk (`Local`)
```json
"Storage": {
  "Provider": "Local",
  "RootPath": "storage",
  "MaxUploadBytes": 4294967296,
  "VersionRetentionCount": 5
}
```
- `RootPath` can be relative (resolved against the server directory) or an absolute path (e.g. `/var/lib/foldersyncer/storage` or `D:\FolderSyncEr\storage`).

#### 2. SMB / CIFS Share (`Smb`)
Connects directly over SMB2 Direct TCP (port `445`) using `SMBLibrary` — no `mount.cifs`, `fstab`, or root privileges required.
```json
"Storage": {
  "Provider": "Smb",
  "TempPath": "/var/tmp/foldersyncer-staging",
  "Smb": {
    "Host": "192.168.1.100",
    "Port": 445,
    "ShareName": "foldersyncer",
    "BasePath": "blobs",
    "Domain": "",
    "Username": "svc-foldersyncer",
    "Password": ""
  }
}
```
- `Host` and `ShareName` are required.
- `BasePath` is an optional subfolder inside the share (nested directories are created automatically).
- `Domain` can be left blank for Samba / local NAS accounts, or set for Active Directory accounts.
- Leave `Username` and `Password` empty only if your share permits guest/anonymous access.

#### 3. S3-Compatible Object Storage (`S3`)
Works with **AWS S3** as well as S3-compatible services (**MinIO**, **Cloudflare R2**, **Backblaze B2**, **Garage**, **Ceph**). Files up to 64 MiB use `PutObject`; larger files automatically switch to multipart upload (`TransferUtility`). Trash restore uses server-side `CopyObject`.

**AWS S3 example** (leave `AccessKey`/`SecretKey` empty to use an EC2/ECS IAM role or AWS CLI profile):
```json
"Storage": {
  "Provider": "S3",
  "TempPath": "/var/tmp/foldersyncer-staging",
  "S3": {
    "BucketName": "my-foldersyncer-blobs",
    "Region": "us-east-1",
    "ServiceUrl": "",
    "ForcePathStyle": false,
    "KeyPrefix": "prod",
    "AccessKey": "",
    "SecretKey": ""
  }
}
```

**MinIO / Cloudflare R2 / Backblaze B2 example**:
```json
"Storage": {
  "Provider": "S3",
  "TempPath": "/var/tmp/foldersyncer-staging",
  "S3": {
    "BucketName": "foldersyncer",
    "Region": "auto",
    "ServiceUrl": "http://192.168.1.50:9000",
    "ForcePathStyle": true,
    "KeyPrefix": "blobs",
    "AccessKey": "",
    "SecretKey": ""
  }
}
```
- `BucketName` is required; create the bucket before starting the server.
- Set `ForcePathStyle: true` for MinIO and most self-hosted S3-compatible servers; set `false` for AWS S3 virtual-hosted-style URLs.

#### 4. SFTP (`Sftp`)
Connects over SSH/SFTP using `SSH.NET`, supporting password auth, SSH private keys (OpenSSH / ED25519 / RSA / ECDSA), and optional host-key fingerprint pinning.
```json
"Storage": {
  "Provider": "Sftp",
  "TempPath": "/var/tmp/foldersyncer-staging",
  "Sftp": {
    "Host": "storage.example.com",
    "Port": 22,
    "BasePath": "/srv/foldersyncer/blobs",
    "Username": "svc-foldersyncer",
    "Password": "",
    "PrivateKeyPath": "/etc/foldersyncer/id_ed25519",
    "PrivateKeyPassphrase": "",
    "HostKeyFingerprint": "SHA256:..."
  }
}
```
- `Host`, `Username`, and at least one of `Password` or `PrivateKeyPath` are required.
- Set `HostKeyFingerprint` (e.g. `SHA256:<base64>` from `ssh-keyscan` / `ssh-keygen -lf`) in production to verify the remote SSH host key.

#### 5. FTP / FTPS (`Ftp`)
Connects to FTP or FTPS servers using `FluentFTP`.
```json
"Storage": {
  "Provider": "Ftp",
  "TempPath": "/var/tmp/foldersyncer-staging",
  "Ftp": {
    "Host": "ftp.internal.lan",
    "Port": 21,
    "BasePath": "/foldersyncer/blobs",
    "Username": "svc-foldersyncer",
    "Password": "",
    "EncryptionMode": "Auto",
    "AllowInvalidCertificates": false,
    "DataConnectionType": "AutoPassive"
  }
}
```
- `EncryptionMode`: `"Auto"` (default — upgrades to Explicit FTPS if supported), `"Explicit"` (require FTPS on port 21), `"Implicit"` (typically port 990), or `"None"` (plain FTP, LAN-only).
- Set `AllowInvalidCertificates: true` only for self-signed FTPS certificates on a trusted private network.

---

### Configuring Storage for Development vs. Production

#### Development Setup
1. **Use `appsettings.Development.json` (or `dotnet user-secrets`)** so credentials are never committed to `appsettings.json`:
   - `src/FolderSyncEr.Server/appsettings.Development.json` already includes a ready-to-edit `Storage:Smb` template. Change `"Provider"` to `"Smb"` (or `"S3"`) and fill in your dev endpoint details.
   - To keep passwords completely out of the repository directory, store them with .NET User Secrets:
     ```bash
     cd src/FolderSyncEr.Server
     dotnet user-secrets init
     dotnet user-secrets set "Storage:Provider" "Smb"
     dotnet user-secrets set "Storage:Smb:Host" "192.168.1.100"
     dotnet user-secrets set "Storage:Smb:ShareName" "foldersyncer"
     dotnet user-secrets set "Storage:Smb:Username" "dev-user"
     dotnet user-secrets set "Storage:Smb:Password" "dev-password"
     ```
2. **Run the server** in Development mode:
   ```bash
   dotnet run --project src/FolderSyncEr.Server
   ```
   Verify the startup log prints `Storage: Smb` (or `Storage: S3` / `Storage: Local`).

#### Production Setup
Never store SMB passwords, S3 secret keys, or `Jwt:Secret` in plain `appsettings.json` in production. ASP.NET Core automatically overrides any JSON setting using environment variables with `__` (double underscore) as the section separator:

| Setting | Environment Variable |
|---|---|
| `Storage:Provider` | `Storage__Provider` (`Local`, `Smb`, or `S3`) |
| `Storage:TempPath` | `Storage__TempPath` |
| `Storage:Smb:Host` / `ShareName` / `BasePath` | `Storage__Smb__Host`, `Storage__Smb__ShareName`, `Storage__Smb__BasePath` |
| `Storage:Smb:Domain` / `Username` / `Password` | `Storage__Smb__Domain`, `Storage__Smb__Username`, `Storage__Smb__Password` |
| `Storage:S3:BucketName` / `Region` / `ServiceUrl` | `Storage__S3__BucketName`, `Storage__S3__Region`, `Storage__S3__ServiceUrl` |
| `Storage:S3:ForcePathStyle` / `KeyPrefix` | `Storage__S3__ForcePathStyle`, `Storage__S3__KeyPrefix` |
| `Storage:S3:AccessKey` / `SecretKey` | `Storage__S3__AccessKey`, `Storage__S3__SecretKey` |
| `Storage:Sftp:Host` / `Port` / `BasePath` | `Storage__Sftp__Host`, `Storage__Sftp__Port`, `Storage__Sftp__BasePath` |
| `Storage:Sftp:Username` / `Password` | `Storage__Sftp__Username`, `Storage__Sftp__Password` |
| `Storage:Sftp:PrivateKeyPath` / `PrivateKeyPassphrase` / `HostKeyFingerprint` | `Storage__Sftp__PrivateKeyPath`, `Storage__Sftp__PrivateKeyPassphrase`, `Storage__Sftp__HostKeyFingerprint` |
| `Storage:Ftp:Host` / `Port` / `BasePath` | `Storage__Ftp__Host`, `Storage__Ftp__Port`, `Storage__Ftp__BasePath` |
| `Storage:Ftp:Username` / `Password` / `EncryptionMode` | `Storage__Ftp__Username`, `Storage__Ftp__Password`, `Storage__Ftp__EncryptionMode` |

**Linux (`systemd`) example using a restricted `EnvironmentFile`**:
1. Create `/etc/foldersyncer/server.env` owned by root/service user with `chmod 600`:
   ```ini
   ASPNETCORE_ENVIRONMENT=Production
   ASPNETCORE_URLS=http://127.0.0.1:5000
   Jwt__Secret=<at-least-32-char-random-secret>

   # Example: SMB backend
   Storage__Provider=Smb
   Storage__TempPath=/var/lib/foldersyncer/staging
   Storage__Smb__Host=nas.internal.lan
   Storage__Smb__ShareName=foldersyncer
   Storage__Smb__BasePath=prod-blobs
   Storage__Smb__Username=svc-foldersyncer
   Storage__Smb__Password=<strong-password>

   # Or for S3 / MinIO / R2:
   # Storage__Provider=S3
   # Storage__TempPath=/var/lib/foldersyncer/staging
   # Storage__S3__BucketName=foldersyncer-prod
   # Storage__S3__Region=us-east-1
   # Storage__S3__ServiceUrl=https://s3.internal.lan
   # Storage__S3__ForcePathStyle=true
   # Storage__S3__AccessKey=<access-key>
   # Storage__S3__SecretKey=<secret-key>
   ```
2. Reference it from your `systemd` unit:
   ```ini
   [Service]
   User=foldersyncer
   EnvironmentFile=/etc/foldersyncer/server.env
   ExecStart=/opt/foldersyncer/FolderSyncEr.Server
   ```

**Production recommendations for remote storage (`Smb` / `S3`)**:
- **Size `Storage:TempPath` appropriately**: Point `Storage:TempPath` at a fast local disk (not a tiny `tmpfs` RAM disk) with enough free space for concurrent uploads up to `Storage:MaxUploadBytes`.
- **Keep SQLite on local disk**: Always keep `ConnectionStrings:DefaultConnection` (`foldersyncer.db`) on a local filesystem — never place a SQLite database file on an SMB share.
- **Least-privilege credentials**:
  - For **SMB**, create a dedicated service account with read/write/delete permissions restricted to only the target share/folder.
  - For **AWS S3**, prefer an IAM Role (instance profile / IRSA) with `s3:PutObject`, `s3:GetObject`, `s3:DeleteObject`, and `s3:ListBucket` scoped to the bucket/prefix instead of static keys.
  - For **S3-compatible** endpoints (MinIO/R2/B2), use an HTTPS `ServiceUrl` in production.

---

## Hierarchical Folder Snapshots & Storage Quota

FolderSyncEr supports **VM-style, linear hierarchical snapshots** for top-level folders, backed by server-side metadata manifests that pin immutable `FileVersions` blobs across all supported storage providers (`Local`, `Smb`, `S3`, `Sftp`, `Ftp`).

### How Snapshots Work
- **Top-level folder scope**: Snapshots can be taken on any top-level folder in your sync root. Creating a snapshot records the folder's entire recursive file and directory tree instantaneously with zero blob duplication.
- **Blob pinning & automatic GC**: Any historical file blob referenced by a snapshot is protected from `VersionRetentionCount` pruning and Trash purges. When a snapshot is deleted, any blobs no longer needed by active files or remaining snapshots are automatically garbage-collected.
- **Linear VM-style restore**: Snapshots form a single linear sequence per folder (`#1 → #2 → #3`). Restoring an earlier snapshot (e.g. `#1`) overwrites all current files in that folder to match `#1` (reverting modified files, restoring deleted files, and removing newer files) and **permanently deletes any newer snapshots** (`#2`, `#3`). Before restoring, the client displays a preview warning listing the exact newer snapshots that will be deleted and the number of files affected. Once restored on the server, all connected devices converge automatically on the next sync.
- **Sync-first guard**: Creating or restoring a snapshot requires the client to be online, signed in, and fully in sync with the server (the **Snapshots** tab is disabled when offline or when the account is disabled).
- **Rename & delete resilience**: Renaming a top-level folder automatically carries its snapshots over to the new name. Soft-deleting a top-level folder preserves its snapshots so restoring the folder (or restoring a snapshot) brings them back.
- **ZIP download & Web Viewer visibility**: Any snapshot can be downloaded on demand as a `.zip` archive from the desktop client to inspect its contents without restoring. In the Web File Viewer, selecting a top-level folder displays a read-only list of its snapshots in the **Item Metadata & Actions** panel.

### Understanding Snapshot Size Figures
Because snapshots deduplicate and share immutable file blobs, the client displays three distinct size metrics:

| Metric | Meaning |
|---|---|
| **Logical size** *(per snapshot)* | Full size of the folder at that point in time (what you get if you download it as a ZIP). |
| **Reclaimable space / Cost** *(per snapshot)* | Space freed immediately if you delete **only this snapshot** (old blobs unique to this snapshot and no longer live). |
| **Total disk space used by snapshots** *(folder header)* | Space freed if you click **Delete All** (all non-live blobs referenced by *any* snapshot of this folder). |

> [!NOTE]
> The sum of individual **Reclaimable space** values is normally **less than or equal to** the folder's **Total disk space used by snapshots**. The difference is **shared snapshot data** — old file versions that are no longer in the live folder but are still referenced by 2 or more snapshots. Deleting a single snapshot cannot free a shared blob until only one snapshot still references it (or until **Delete All** is used).

### Storage Quota & Usage Breakdown
- **Per-user quotas**: Administrators can view and edit per-user storage quota limits in the Web File Viewer under **User Admin → User Accounts → 📊 Details** (clearing a user's quota falls back to `Storage:UserQuotaBytes` or unlimited). Quotas are currently **informational/tracked only** and do not block uploads.
- **Desktop client display**: The **Accounts** tab includes a **Storage & Quota** card showing **Quota Limit**, **Disk Used (Active)**, and **Used by Snapshots** (blobs kept alive exclusively by snapshots, without double-counting active files). When total usage exceeds the quota limit, the progress bar turns red and displays an **Over quota** indicator.

---

## Phase 5: Hardening, Packaging, and Deployment

### 1. System Hardening & Resilience

#### A. Cross-Platform Path Rules & Security (`PathRules.cs`)
Files synced between Linux, Windows, and macOS encounter distinct filesystem constraints. FolderSyncEr enforces strict path validation both on the server and on the client before persisting any item:
- **Path Separators**: All backslashes (`\`) are normalized to forward slashes (`/`), and leading/trailing slashes are trimmed.
- **Unicode Normalization Form C**: Canonical composition (`FormC`) is enforced so visually identical filenames have identical byte encodings across OS platforms.
- **Directory Traversal Protection**: Any path segment equal to `.` or `..` is rejected.
- **Control Character Rejection**: ASCII control characters (`0x00`-`0x1F`, including `\0`, `\r`, `\n`, `\t`) are blocked.
- **Illegal Character Filtering**: Windows-disallowed characters (`<`, `>`, `:`, `"`, `|`, `?`, `*`) are blocked on all platforms.
- **Trailing Dots and Spaces**: Segments ending with a period or space (e.g. `file.` or `dir `) are rejected because they cause silent truncation or corruption on Windows.
- **Windows Reserved Device Names**: `CON`, `PRN`, `AUX`, `NUL`, `COM1`-`COM9`, `LPT1`-`LPT9`, `CONIN$`, and `CONOUT$` are rejected regardless of file extension (e.g., `aux.txt` or `nul.json`).
- **Path Length Guard**: Relative paths exceeding 1,024 characters are rejected upfront.

#### B. Locked File & Sharing Violation Resilience
When a local application (e.g. text editor, office suite, or torrent client) opens a file for writing or locks it exclusively:
- `SafeLocalStorage` opens files with `FileShare.ReadWrite` to allow computing hashes or reading content without conflicting with non-exclusive writers.
- If an exclusive lock or sharing violation occurs (`IOException` or `UnauthorizedAccessException`), the operation fails gracefully and registers the path in `RunFailureRegistry`.
- `GuardedSyncDatabase` intercepts database updates and suppresses committing sync state for any item recorded in `RunFailureRegistry`, ensuring SharpSync does not incorrectly stamp locked or partially-read files as "Synced".

#### C. Network Failure & Session Resilience
- **Automatic Token Refresh**: The HTTP pipeline (`AuthHeaderHandler`) intercepts `401 Unauthorized` responses and performs a synchronized, single-flight token exchange (`POST /api/auth/refresh`) using an asynchronous `SemaphoreSlim` mutex. Concurrent in-flight requests wait for the new access token before retrying.
- **Self-Signed / Private CA SSL Support**: For users running the server on home or enterprise LANs (`https://foldersync.house.lan`), the client includes an **Allow Untrusted SSL/TLS Certificates** toggle in **Settings -> Server Connection URL**.
- **Update Cooldown Debounce & Max Wait**: Prevents rapid successive sync runs on frequently updated files with trailing-edge debouncing (`UpdateCooldownSeconds`, 1-300s) and a hard ceiling guard (`MaxWaitSeconds`, 1-3600s).

#### D. Production Security Checklist
- **Enforce TLS**: Set `ASPNETCORE_URLS="https://+:5001;http://+:5000"` or run the server behind a reverse proxy (Caddy / Nginx) terminating TLS.
- **Secrets Protection**: Access and refresh tokens are stored in the platform's native keychain (`wincred.dll` on Windows, `libsecret` on Linux). Daily client file logs automatically omit sensitive auth tokens and passwords.
- **Least-Privilege Storage Permissions**: Ensure the server data directory (`storage/`) is owned by the dedicated `foldersyncer` service account with restrictive permissions (`chmod 700 storage`).
- **Non-Blocking SQLite Backups**: Perform live backups of the server SQLite database using the standard online backup API:
  ```bash
  sqlite3 foldersyncer.db "VACUUM INTO 'backup-$(date +%Y%m%d%H%M%S).db';"
  ```

---

### 2. Building for Various Platforms

All platform build scripts live in the `scripts/` directory (with a convenience wrapper `./create-release.sh` at the repository root). Run them from the repository root.

#### Build Scripts Overview

| Script | Target Platform(s) | Builds | Output Location |
|---|---|---|---|
| `./scripts/build-linux.sh` | Linux (`linux-x64` or custom RID) | Server + Desktop Client | `dist/FolderSyncEr-linux-x64.tar.gz` & `dist/linux-x64/package/` |
| `./scripts/build-macos.sh` | macOS (`osx-arm64`, `osx-x64`) | Desktop Client (`.app` bundle) | `dist/FolderSyncEr-Client-<rid>-<version>.tar.gz` & `dist/<rid>/FolderSyncEr.app` |
| `.\scripts\build-windows.ps1` | Windows (`win-x64`) | Server + Desktop Client | `dist\win-x64\package\` |
| `scripts\build-windows.bat` | Windows (`win-x64`) | Server + Desktop Client | `dist\win-x64\package\`yes |
| `./create-release.sh` | Linux (`linux-x64`) + Windows (`win-x64`) | Server + Desktop Client (both OSes) + Release Notes | `Releases/` |

---

#### Linux (`./scripts/build-linux.sh`)

```bash
./scripts/build-linux.sh [OPTIONS]
```

| Optional Argument | Default | Description |
|---|---|---|
| `--self-contained` | `false` (framework-dependent) | Bundles the .NET 8 runtime so the target machine does not need .NET installed. |
| `--rid=<rid>` | *(host default)* | Sets an explicit .NET Runtime Identifier (e.g. `--rid=linux-x64`, `--rid=linux-arm64`). |
| `--no-restore` | *(restore enabled)* | Skips `dotnet restore` (useful for offline builds when NuGet packages are already cached). |

**Output:**
- Archive: `dist/FolderSyncEr-linux-x64.tar.gz`
- Staging folder: `dist/linux-x64/package/` (`foldersyncer-client`, `foldersyncer-server`, `appsettings.json`, `foldersyncer.desktop`, `icon.png`, `install.sh`, `foldersyncer-server.service`)
- Intermediate publish folders: `dist/linux-x64/client-publish/` and `dist/linux-x64/server-publish/`

---

#### macOS (`./scripts/build-macos.sh`)

Builds the Avalonia desktop client as a macOS `.app` bundle. Works natively on macOS and via cross-compilation from Linux.

```bash
./scripts/build-macos.sh [OPTIONS]
```

| Optional Argument | Default | Description |
|---|---|---|
| `--rid=osx-arm64` | `osx-arm64` | Builds for Apple Silicon Macs (M1/M2/M3/M4). |
| `--rid=osx-x64` | `osx-arm64` | Builds for Intel Macs. |
| `--all` | *(single RID)* | Builds both `osx-arm64` and `osx-x64` in one run (without double-incrementing the client build version). |
| `--self-contained` | `true` | Bundles the .NET 8 runtime inside `FolderSyncEr.app`. |
| `--framework-dependent` | `false` | Omits the .NET runtime (requires .NET 8 installed on the target Mac). |
| `--no-restore` | *(restore enabled)* | Skips `dotnet restore` (only use after macOS runtime packs are already cached locally). |
| `-h`, `--help` | — | Prints usage instructions and exits. |

**Output (per RID):**
- Archive: `dist/FolderSyncEr-Client-<rid>-<version>.tar.gz`
- App bundle: `dist/<rid>/FolderSyncEr.app/` (`Contents/Info.plist`, `Contents/MacOS/FolderSyncEr.Client.App` + native `.dylib`s, `Contents/Resources/icon.png` and `AppIcon.icns` when built on macOS)
- Intermediate publish folder: `dist/<rid>/client-publish/`

**macOS Notes:**
- When run on macOS, the script automatically generates `AppIcon.icns` (via `sips`/`iconutil`) and applies an ad-hoc signature (`codesign --force --deep --sign -`).
- For unsigned / cross-compiled builds, extract the `.tar.gz`, drag `FolderSyncEr.app` to `/Applications`, and if Gatekeeper blocks first launch run:
  ```bash
  xattr -cr /Applications/FolderSyncEr.app
  ```
  *(or right-click `FolderSyncEr.app` → **Open**).*

---

#### Windows (`scripts\build-windows.ps1` & `scripts\build-windows.bat`)

**PowerShell:**
```powershell
.\scripts\build-windows.ps1 [-SelfContained[:$true|$false]]
```

| Optional Argument | Default | Description |
|---|---|---|
| `-SelfContained` | `$true` | Produces standalone single-file `.exe` binaries bundling the .NET 8 runtime. Pass `-SelfContained:$false` for framework-dependent builds. |

**Command Prompt (Batch):**
```cmd
scripts\build-windows.bat [--framework-dependent]
```

| Optional Argument | Default | Description |
|---|---|---|
| `--framework-dependent` | *(self-contained)* | Omits the .NET 8 runtime (requires .NET 8 installed on the target Windows machine). |

**Output:**
- Staging folder: `dist\win-x64\package\` (`FolderSyncEr.Client.exe`, `FolderSyncEr.Server.exe`, `appsettings.json`)
- Intermediate publish folders: `dist\win-x64\client-publish\` and `dist\win-x64\server-publish\`

---

#### Automated Multi-Platform Release Builder (`./create-release.sh`)

To generate clean, self-contained single-file release archives for both Linux (`linux-x64`) and Windows (`win-x64`) in a single step, run the release script from the repository root (wraps `./scripts/create-release.sh`, takes no arguments):

```bash
./create-release.sh
```

This produces 5 files in the `Releases/` directory:

| Filename | Description | Format |
|---|---|---|
| `FolderSyncEr-Client-linux-<version>.tar.gz` | Linux Desktop Client with launcher, icon, and installer | `.tar.gz` (preserves executable bits) |
| `FolderSyncEr-Server-linux-<version>.tar.gz` | Linux Web API Server with systemd unit and web file viewer | `.tar.gz` |
| `FolderSyncEr-Client-windows-<version>.zip` | Windows Desktop Client portable single-file executable | `.zip` |
| `FolderSyncEr-Server-windows-<version>.zip` | Windows Web API Server portable single-file executable | `.zip` |
| `RELEASE_NOTES.txt` | Dynamically generated release notes with version numbers and install steps | Text |

All intermediate build files and temporary staging directories are automatically cleaned up upon completion. The contents of `Releases/` can be directly attached to a GitHub release or committed to Git.

The release notes instructions are populated from the template in `packaging/templates/release-notes-template.txt`.

---

### 3. Deployment Details for Ubuntu / Linux (`linux-x64`)

#### System Requirements
- Ubuntu 20.04 LTS, 22.04 LTS, or 24.04 LTS (x86_64).
- Required desktop libraries:
  ```bash
  sudo apt update
  sudo apt install -y libsecret-1-0 libx11-6 libice6 libsm6 libfontconfig1
  ```
  *(Optional for GNOME system tray icon support: `gnome-shell-extension-appindicator`)*

#### Automated Linux Build
Run the Linux packaging script from the repository root:
```bash
./scripts/build-linux.sh
```
Or for a fully self-contained single-file bundle (including the .NET runtime):
```bash
./scripts/build-linux.sh --self-contained
```

This generates:
- Distribution archive: `dist/FolderSyncEr-linux-x64.tar.gz`
- Staging directory: `dist/linux-x64/package/` containing:
  - `foldersyncer-client` (Desktop UI launcher)
  - `foldersyncer-server` (Web API backend)
  - `foldersyncer.desktop` (XDG Desktop Entry)
  - `icon.png` (High-resolution application icon)
  - `install.sh` (One-click installer)
  - `foldersyncer-server.service` (Systemd service unit)

#### One-Click Installation
Extract and install the package on Ubuntu:
```bash
tar -xzf dist/FolderSyncEr-linux-x64.tar.gz -C /tmp/foldersyncer-pkg
cd /tmp/foldersyncer-pkg
./install.sh
```
- For standard users: Installs binaries to `~/.local/bin`, the desktop launcher to `~/.local/share/applications`, and the icon to `~/.local/share/icons/hicolor/256x256/apps`.
- For system-wide install (`sudo ./install.sh`): Installs to `/usr/local/bin` and `/usr/local/share/...`.

#### Running Server as a Headless Systemd Service
To run the server continuously in the background on Ubuntu Server:
```bash
# 1. Create a dedicated service user and directory
sudo useradd -r -s /bin/false foldersyncer || true
sudo mkdir -p /opt/foldersyncer-server
sudo cp -r dist/linux-x64/package/* /opt/foldersyncer-server/
sudo chown -R foldersyncer:foldersyncer /opt/foldersyncer-server

# 2. Install and enable the systemd service
sudo cp packaging/systemd/foldersyncer-server.service /etc/systemd/system/
sudo systemctl daemon-reload
sudo systemctl enable --now foldersyncer-server

# 3. Check server status and logs
sudo systemctl status foldersyncer-server
sudo journalctl -u foldersyncer-server -f
```

#### Reverse Proxy Configuration (HTTPS)
- **Caddy**: Copy `packaging/caddy/Caddyfile.example` to `/etc/caddy/Caddyfile` for automatic Let's Encrypt TLS.
- **Nginx**: Copy `packaging/nginx/nginx.conf.example` to `/etc/nginx/sites-available/foldersyncer.conf` and symlink to `sites-enabled`.

---

### 4. Deployment Details for Windows (`win-x64`)

#### System Requirements
- Windows 10 (version 1809 or higher), Windows 11, or Windows Server 2016+.
- Native credential storage via Windows Credential Manager (`wincred.dll`).

#### Automated Windows Build
Run the Windows build script from PowerShell or Command Prompt:

**Using PowerShell:**
```powershell
.\scripts\build-windows.ps1 -SelfContained
```

**Using Batch:**
```cmd
scripts\build-windows.bat
```

This compiles self-contained single-file executables into `dist\win-x64\package\`:
- `FolderSyncEr.Client.exe`: Standalone desktop client with Avalonia UI and system tray integration.
- `FolderSyncEr.Server.exe`: Standalone Web API server.
- `appsettings.json`: Server configuration file.

#### Running on Windows
1. **Desktop Client**: Double-click `FolderSyncEr.Client.exe`. The application can minimize to the system notification tray and optionally start minimized on Windows login.
2. **Server as a Windows Service**: Run using NSSM (Non-Sucking Service Manager) or Windows Task Scheduler:
   ```cmd
   nssm.exe install FolderSyncErServer "C:\FolderSyncEr\FolderSyncEr.Server.exe"
   nssm.exe set FolderSyncErServer AppDirectory "C:\FolderSyncEr"
   nssm.exe start FolderSyncErServer
   ```


