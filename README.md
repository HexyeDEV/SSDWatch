# SSDWatch

**Find out which app is actually writing to your SSD, and whether your GPU driver is one of them.**

SSDWatch is a free, open-source Windows monitor that shows which programs and files are writing to your drives, in real time. It also checks your system for software versions known to cause excessive SSD writes, and can switch you to an unaffected version with one click.

![SSDWatch dashboard](images/dashboard.png)

[**Download the latest release**](https://github.com/HexyeDEV/SSDWatch/releases/latest) · Windows 10/11 · MIT licensed

---

## Is your GPU driver wearing out your SSD?

In November 2026, both AMD and NVIDIA shipped drivers that caused heavy background writes to the system drive:

- **NVIDIA GeForce drivers 621.14 and 621.24**: `NVDisplay.Container.exe` writing continuously while the PC sat idle, reported at up to ~30 GB per hour. Fixed in later drivers (hotfix 621.35, then 621.40).
- **AMD Radeon drivers**: continuous writes from the AMD External Events Utility on RX 7000 / RX 9000 series, later also reported on RX 400/500 series. AMD has released fixes (Adrenalin 26.11.1 and 26.12.1).

SSDWatch ships with built-in checks for these two issues. If you're running an affected version, it tells you, and the **Software Issues & Fixes** page lets you download and install a non-affected version with one click.

![Software Issues & Fixes](images/advisories.png)

> Nothing runs without your approval. Fixes are only applied when you click the button, and the rules are plain JSON files you can read and are also explained before you can confirm running them (see [Advisories](#software-issue-advisories-and-fixes)).

These weren't the first apps to behave this way and won't be the last, which is why SSDWatch also works as a general-purpose write monitor.

---

## What it does

### See who is really writing

Task Manager and Resource Monitor often blame **System (PID 4)** for disk writes. That's because Windows buffers most application writes in RAM and flushes them later through the Cache Manager, so the flush looks like it came from the kernel, not the app that caused it.

SSDWatch uses kernel ETW events to trace those delayed flushes back to the process that originally wrote the data, so a misbehaving app can't hide behind "System". Genuine OS writes (`pagefile.sys`, `hiberfil.sys`, `$Mft`, `$LogFile`) are still attributed to System.

*Technical details are in [How attribution works](#how-attribution-works).*

### Live dashboard

- Live write rate chart, ops/s, totals for the selected timeframe, today and the session, plus a projected daily total
- Process table with icons, live write rate highlighting, percentage share, and how much of each process's writing went through the Windows cache
- Select a process to see every file it wrote to; double-click or right-click to open the file location
- System-wide **Top Files** view across all processes
- Detects NVMe/SATA SSDs vs HDDs/USB drives, with filters for *All SSDs*, *All Drives*, or a single physical drive
- CSV export of process and file snapshots

![Processes and files](images/processes.png)

### Timeframes and history

Switch instantly between **10 sec, 1 min, 5 min, 15 min, 1 hour** and **Session**. Daily totals are saved so you can see **Today, Last 7 days and Last 30 days** of SSD writes.

### Alerts for abnormal writing

SSDWatch can warn you when something starts hammering your drive. All thresholds are configurable, and there are per-process cooldowns, installer burst suppression and a mute list.

| Rule | Default |
| --- | --- |
| Sustained high write rate | 75 MB/s warning, 200 MB/s critical, for 15 s |
| One-minute volume burst | 2 GB warning, 5 GB critical |
| Excessive small-write IOPS | 800 ops/s sustained |
| Single-file hammering | 1.5 GB/min |
| Statistical spike vs. baseline | 8× moving average, minimum 35 MB/s |
| Total SSD write rate | 250 MB/s sustained |

### Runs quietly in the tray

Close the window and monitoring keeps going in the system tray (configurable). The tooltip shows the current write rate and top writer, and the icon changes color on warnings.

### Software issue advisories and fixes

Detection of known problematic software versions is driven by modular rules, so new issues can be added without a new release:

- Custom user rules are JSON files in `%AppData%\SSDWatch\advisories\*.json`, or C# plugins (`ISoftwareAdvisoryModule`, `ISoftwareCheck`, `ISoftwareFixAction`)
- Built-In rules are in the `BuiltInAdvisories` folder inside the release zip file
- **Checks:** `RegistryUninstall`, `FileVersion`, `RegistryValue`, `FileExists`, `FileContains`, with version ranges like `>= 1.0.0 && < 1.4.2`
- **Fix actions:** `RunCommand`, `DownloadAndRun` (with SHA-256 verification), `SetRegistryValue`, `ReplaceInFile`, `WriteFile`, `KillProcess`, `OpenUrl`
- Use **Software Issues & Fixes → Create Sample Rule** to generate a template

Know of an app or driver with a write-amplification bug? Rule contributions are very welcome, see [Contributing](#contributing).

### Light and dark mode

Toggle from the toolbar or Settings.

---

## Install

1. Download the latest build from the [Releases page](https://github.com/HexyeDEV/SSDWatch/releases/latest).
2. Run `SSDWatch.exe`. It needs **administrator rights**, because the kernel ETW session Windows uses for disk tracing requires them.

**Requirements:** Windows 10 or 11. <!-- If the release isn't self-contained, add: .NET 10 runtime -->

**Privacy:** SSDWatch runs entirely locally. Its data (settings, daily stats, advisory rules) is stored in `%AppData%\SSDWatch\`.

## Build from source

```
dotnet build SSDWatch.slnx
dotnet run --project SSDWatch.Tests\SSDWatch.Tests.csproj
```

Requires the .NET 10 SDK.

---

## How attribution works

When an app writes through `WriteFile` or a memory-mapped file (`MapViewOfFile`), Windows keeps the dirty pages in RAM and writes them out later via System (PID 4), using the Lazy Writer (`CcLazyWriter`) and Mapped Page Writer (`MiMappedPageWriter`). The disk-level write event therefore names the wrong process.

SSDWatch's `CacheWriteAttributor` correlates kernel ETW events (`Process`, `Thread`, `FileIO`, `FileIOInit`, `DiskIO`, `DiskFileIO`, `VAMap`) to trace each physical `DiskIOWrite` back to its source:

- Tracks buffered `FileIOWrite` bytes pending per `FileKey` and path
- Uses `FileIOMapFile` / `FileIOMapFileDCStart` to find the owner of memory-mapped files
- Bridges `FileObject` ↔ `FileKey` across `FileIOCreate`, `FileIOFlush` and paging writes
- Keeps ownership after `FileIOClose` so late flushes still attribute correctly
- Resolves kernel device paths (`\Device\HarddiskVolumeX\...`) to drive letters

## Contributing

Issues and pull requests are welcome, especially:

- **New advisory rules** for software with known excessive-write bugs
- Bug reports where attribution looks wrong (please include what the app was doing)
- Ideas for the dashboard and alerts

## License

[MIT](LICENSE.txt)
