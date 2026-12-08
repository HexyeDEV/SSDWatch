# SSDWatch

A Windows desktop monitor for tracking which applications and files are writing heavily to your SSDs, with **Windows Cache Manager (PID 4 / System) write attribution**, multi-timeframe analytics, abnormal write alerts, and background system-tray monitoring.

## Key Features

### 1. Accurate PID 4 (`System`) Cache Write Attribution
When applications write through standard Windows file APIs (`WriteFile`) or memory-mapped files (`MapViewOfFile`), Windows buffers dirty pages in RAM and flushes them later via **System (PID 4)** (`CcLazyWriter` / `MiMappedPageWriter`).

`SSDWatch` correlates kernel ETW events (`Process`, `Thread`, `FileIO`, `FileIOInit`, `DiskIO`, `DiskFileIO`, and `VAMap`) in `CacheWriteAttributor` to trace those delayed physical `DiskIOWrite` flushes back to the originating application using:
- Buffered `FileIOWrite` pending-byte tracking per `FileKey` and path
- `FileIOMapFile` / `FileIOMapFileDCStart` ownership for memory-mapped files
- `FileObject <-> FileKey` bridging across `FileIOCreate`, `FileIOFlush`, and paging `FileIOWrite`
- Post-`FileIOClose` retention so delayed Lazy Writer flushes still attribute properly
- Kernel device path resolution (`\Device\HarddiskVolumeX\...` → `C:\...`)

True OS kernel/metadata writes (such as `pagefile.sys`, `hiberfil.sys`, `$Mft`, `$LogFile`) remain accurately attributed to `System (PID 4)`.

### 2. Intuitive Dashboard & File Inspection
- **KPI Summary Cards + Live Write Rate Chart**: Real-time MB/s, ops/s, timeframe total, cache-attributed share, daily/session totals with daily projection, top writer, and active alert count.
- **Processes & Files Split View**: Sortable process table with application icons, live write rate heat-highlighting, `% Share`, and `Via Win Cache` breakdown; selecting any process lists every file it wrote to (double-click or right-click to open in Explorer).
- **Top Files (All Processes)**: System-wide view of the heaviest-written files across all processes.
- **Physical Drive Detection & Filtering**: Uses `DeviceIoControl` (`IOCTL_STORAGE_QUERY_PROPERTY` & `IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS`) to distinguish NVMe/SATA SSDs from HDDs/USB drives and filter by `All SSDs`, `All Drives`, or a specific physical drive.
- **CSV Export**: Export process and file write snapshots for the active timeframe and drive filter.

### 3. Multiple Timeframes & Daily History
- Instant switching across **10 sec**, **1 min**, **5 min**, **15 min**, **1 hour**, and **Session** using 1-second coalesced ring-buffer buckets.
- **Daily SSD Write History** persisted in `%AppData%\SSDWatch\daily_stats.json` (Today, Last 7 days, Last 30 days).

### 4. Background System Tray Mode
- Closing the window minimizes to the system tray (configurable in **Settings**) while ETW monitoring, anomaly detection, and daily write tracking keep running silently.
- Live tray tooltip displays current write rate and top writer; tray icon updates badge color on warnings/critical alerts or when paused.
- Single-instance mutex brings the background window back to the foreground if launched again.

### 5. Abnormal Write Activity Alerts
Configurable rules in `AbnormalWriteDetector` (with per-process cooldowns, installer burst suppression, and a mute list):
- **Sustained High Write Rate** (75 MB/s Warning / 200 MB/s Critical for 15s)
- **1-Minute Volume Burst** (2 GB Warning / 5 GB Critical)
- **Excessive Small-Write IOPS** (800 ops/s sustained)
- **Single-File Hammering** (1.5 GB/min)
- **Statistical Baseline Spike** (8x EWMA multiplier, min 35 MB/s)
- **Total SSD Write Rate** (250 MB/s sustained)

### 6. Modular Software SSD Issues & Fix Runner (`Advisories/`)
Detect known software versions with SSD wear/logging bugs and apply user-approved fixes via modular JSON rules (`%AppData%\SSDWatch\advisories\*.json`) or custom C# plugins (`ISoftwareAdvisoryModule`, `ISoftwareCheck`, `ISoftwareFixAction`):
- **Built-in Checks**: `RegistryUninstall`, `FileVersion`, `RegistryValue`, `FileExists`, `FileContains` (with semantic version range expressions like `>= 1.0.0 && < 1.4.2`).
- **Built-in Fix Actions**: `RunCommand`, `DownloadAndRun` (with optional SHA-256 verification), `SetRegistryValue`, `ReplaceInFile`, `WriteFile`, `KillProcess`, `OpenUrl`.
- Use **Software Issues & Fixes -> Create Sample Rule** in the UI to generate a ready-to-edit JSON template.

### 7. Light & Dark Mode
Toggle between Light and Dark Mode from the top toolbar or **Settings**, persisted in `settings.json`.

## Requirements
- Windows 10 / 11 with **.NET 10** (`net10.0-windows`)
- Administrator privileges (required for the NT Kernel ETW session, configured in `app.manifest`)

## Build & Test
```powershell
dotnet build SSDWatch.slnx
dotnet run --project SSDWatch.Tests\SSDWatch.Tests.csproj
```
