<img src="src/BandwidthDesk.App/Resources/icon.png" width="80" height="80" alt="BandwidthDesk icon" />

# BandwidthDesk

A Windows app that caps how fast individual programs can upload and download. Think of it like a speed limit you can apply to just Chrome, or just a Steam download, without slowing anything else down.

> **Status:** v0.4.0. Works for IPv4 and IPv6 TCP/UDP traffic when the WinDivert driver files are present and the app is running as Administrator. See [Known limitations](#known-limitations).

---

## What it can do

* See every running program grouped by name, so all your Chrome windows show up as one row instead of fifteen.
* Watch live download and upload speeds for each program, updated every second.
* Follow total download and upload traffic on a shared 60-second graph. The dashboard also shows visible apps, their process count, and how many rules the engine can currently enforce. When the engine stops, live readings show a dash and enabled limits show **Ready**.
* Add a rule for any program (by name, full path, or a specific running instance) with separate download and upload caps. Set a cap to 0 to leave that direction unlimited; positive caps entered in the UI must be at least 1 KB/s.
* Editing a saved rule preserves its exact byte limits; values that cannot be shown exactly in compact units use B/s. Tiny positive inputs are rejected instead of becoming unlimited.
* Use a rule's switch to turn it on or off. Double-click a card to edit it, or choose **Delete** to remove it after confirmation.
* Move a rule up or down to set its priority. Select a running application or PID to see its first matching limit.
* Give a rule a duration in minutes. Its card shows when the limit ends, and its switch starts a fresh timer after expiry.
* Sort the process list by name, instance count, memory, or current traffic. Hide Microsoft system processes with one checkbox so the list isn't full of `svchost.exe`.
* Search filters the latest process snapshot immediately. Traffic sorting updates every second, and dashboard totals include tracked traffic even when apps are hidden by search or the Microsoft filter.
* Save the whole rule set as a named **profile**. Switch between profiles in a click (for example, a "Work" profile vs. a "Gaming" profile), or export them to a file and bring them to another PC.
* Schedule saved profiles to switch at a local time on the days you choose.
* Choose ivory Light, charcoal Dark, or true-black OLED. Across all three, teal marks downloads, burnt orange marks uploads, denim identifies app controls, plum identifies rules, and ochre identifies settings. The app icon carries the upload and download arrows. New installations open in Light. Existing installations use their saved theme.
* Adjustable refresh rate so the process list can poll faster on a fast PC or slower if you want to save CPU.
* Press **Ctrl+F** to search running apps, **Esc** to clear the search field, **F5** to refresh the list, or **Ctrl+N** to create a rule. With a rule selected, **Enter** edits it and **Delete** removes it after confirmation.

---

## Downloads

[Download BandwidthDesk for Windows x64](https://github.com/Mxlted/BandwidthDesk/releases/latest). Choose the installer for a Start menu shortcut, or extract the portable ZIP to a folder and run BandwidthDesk.exe. Both v0.4.0 packages include the .NET runtime and WinDivert. Run as Administrator to apply bandwidth limits.

## What you need

* Windows 11 (Windows 10 22H2 probably works but hasn't been tested).
* The .NET 9 SDK if you want to build it yourself.
* The WinDivert files listed below if you build from source.
* Administrator rights when you run the app, otherwise the limits can't be enforced.

### Getting WinDivert

BandwidthDesk uses [WinDivert](https://reqrypt.org/windivert.html), a small signed driver, to intercept and reinject network packets. For a source build, add its x64 files locally before building.

1. Grab the latest release from <https://reqrypt.org/windivert.html> or the [GitHub mirror](https://github.com/basil00/WinDivert/releases).
2. From the `x64/` folder of that release, copy these two files into `native/x64/` in this repo:
   * `WinDivert.dll`
   * `WinDivert64.sys`
3. When you build, they get copied next to the app automatically. The driver installs itself the first time the app starts capturing packets.

The v0.4.0 packages include the WinDivert 2.2.2 x64 runtime and its license in `WinDivert-LICENSE.txt`. The corresponding source and build scripts are available in the [WinDivert v2.2.2 source tree](https://github.com/basil00/WinDivert/tree/v2.2.2).

---

## Building

The easy way is `build.bat`:

```cmd
build.bat              :: Release build
build.bat debug        :: Debug build
build.bat run          :: Release build, then launch elevated
build.bat clean        :: clean every bin/ and obj/ and the build/ folder
build.bat publish      :: Self-contained x64 publish into build\publish\
build.bat portable     :: publish + zip into build\BandwidthDesk-<ver>-portable-x64.zip
build.bat installer    :: publish + Inno Setup into build\BandwidthDesk-<ver>-setup-x64.exe
build.bat dist         :: publish + portable + installer (the full distribution bundle)
```

The script will close any running copy of the app first so files aren't locked.

### Distribution

* **Portable** (`build.bat portable`) produces a self-contained zip in `build/`. No .NET runtime required on the target machine — just unzip and run `BandwidthDesk.exe` elevated. WinDivert.dll and WinDivert64.sys are bundled inside when they were present in `native/x64/` before publishing; the script warns separately if either file is missing.
* **Installer** (`build.bat installer`) needs [Inno Setup 6](https://jrsoftware.org/isdl.php) installed (the script looks for `iscc.exe` on PATH and in the usual Program Files locations). The script is `installer\BandwidthDesk.iss`. The installer writes to `%ProgramFiles%\BandwidthDesk`, adds Start Menu / optional desktop shortcut, and registers an uninstaller. During upgrades it closes a running or tray-resident BandwidthDesk instance, skips an identical WinDivert driver, and schedules a genuinely changed locked driver for replacement at reboot. Per-user data in `%LOCALAPPDATA%\BandwidthDesk` is preserved across reinstalls.
* Both outputs land in `build/` at the repo root.

Without the script:

```powershell
dotnet restore
dotnet build -c Release
```

The exe lands at:

```
src\BandwidthDesk.App\bin\Release\net9.0-windows10.0.22000.0\BandwidthDesk.exe
```

If you dropped the WinDivert files into `native/x64/` before building, they'll be sitting right next to it.

---

## Running it

The app has to run as Administrator to capture packets. The bundled manifest asks for this automatically, so double-clicking it from Explorer gives you a UAC prompt and that's it.

From a terminal:

```powershell
Start-Process -Verb RunAs "src\BandwidthDesk.App\bin\Release\net9.0-windows10.0.22000.0\BandwidthDesk.exe"
```

Or just `build.bat run`.

If you start it without elevation, the UI still works for editing rules but a banner tells you the limits aren't actually being applied. Relaunch as admin when you're ready.

If capture can't start, for example because a driver file is missing, a banner says why. Fix the cause and choose **Try again**.

Only one copy runs at a time. Starting BandwidthDesk again brings up the window that is already running, including from the tray.

### Limiting a program

1. Find the program in the **Running applications** panel. Use search, or untick "Hide Microsoft" if you're looking for something system-level. Expand a group to pick a specific instance.
2. Click **Limit selected**, or right-click and choose **Add bandwidth limit**.
3. Enter a download or upload cap. A value of 0 leaves that direction unlimited. Positive limits must be at least 1 KB/s. Selecting an app group fills in its name, which also covers future launches. Selecting an individual process fills in its PID. Choose **Executable path** to pick a file. The editor remembers the value for each match type while it is open.
4. Save. The rule appears on the right. An enabled rule with a cap shows **Active** when the engine is running and **Ready** while enforcement is paused. Windows can reuse a PID after a process exits.

You can also double-click a process to jump straight into the rule editor, or double-click an existing rule to edit it.

### Priority and temporary limits

Select a rule card and use **↑** or **↓** at the foot of the rules list. With the list focused, **Alt+Up** and **Alt+Down** do the same thing. Priority 1 is checked first. The first enabled, unexpired rule with a cap controls both directions. If its upload cap is 0, uploads stay unlimited even when a lower rule caps them. Select an instance to see its winning rule when different instances of one app have different limits.

In the rule editor, check **End automatically after** and enter whole minutes. The timer continues while BandwidthDesk is closed. Editing the name or cap keeps the deadline. Changing the duration or turning the rule back on starts a fresh timer. When it ends, the card shows **Expired** and the next eligible rule can take over.

### Settings and profiles

Open **Settings** and choose **Preferences**, **Profiles**, or **Schedules**.

* Switch theme.
* Change how often the process list refreshes.
* Pick the default unit (B/s, KB/s, MB/s) used when creating new rules.
* In **Profiles**, enter a name and press **Enter** to save the current rules, theme, and Microsoft filter. Select a profile to apply, delete, or export it, or use **Import** to load one from a file.
* In **Schedules**, choose **New schedule…**, select a saved profile, enter a local time in 24-hour format, and tick the days. Add another switch to end a workday or overnight setup. A manual change lasts until the next scheduled switch.
* Schedules run while the app is open, including in the tray. On startup or resume, the latest missed switch applies once. A skipped daylight-saving time moves to the first valid minute. A repeated time runs on its first occurrence. Deleting a profile also removes its switches.

Profiles live at `%LOCALAPPDATA%\BandwidthDesk\profiles\` and are plain JSON, so they're easy to back up or share. They preserve rule priority and restart enabled timers on application. A rule already expired when the profile is saved stays off. Profiles with temporary limits use schema 2. Ordinary profiles still use schema 1. Both formats can be imported.
Imported profiles are validated before they are stored: unsupported schemas, invalid process IDs, negative limits, empty match values, and duplicate match targets are rejected.
Duplicate imports receive unique names, including profiles with long names. Concurrent imports never overwrite an existing profile.

### Regression checks

Run `dotnet run --project tests/BandwidthDesk.RegressionTests -c Release` for the regression suite. It checks priority, timer expiry and renewal, queued deadlines, weekly scheduling, missed switches, daylight-saving transitions, profile compatibility, rule and settings storage, rate entry, and dashboard updates using temporary data folders. It also runs the engine on an in-memory stand-in for the driver to check packet order, backlogs, new connections, rule changes, and recovery from a failed capture.

For the live driver check, build Release and run `tests\BandwidthDesk.RegressionTests\bin\Release\net9.0-windows10.0.22000.0\BandwidthDesk.RegressionTests.exe --live-loopback` from an administrator terminal. It times 96 KiB loopback transfers through overlapping rules, expiry, and a scheduled switch, then stops capture. The default suite runs without starting the driver.

---

## How it works (the short version)

The app sits between Windows and your network card, looking at IPv4 and IPv6 TCP/UDP packets going in or out. For each packet it figures out which program owns it, checks if you have a rule for that program, and if so passes the packet through a "token bucket" that paces it to your chosen speed limit. Packets that need pacing are copied into a bounded delayed-send queue and reinjected when due, so unrelated packets can keep moving through the capture loop. A program's packets leave in the order they arrived, and about one second of traffic can wait per rule and direction. Anything beyond that is dropped, so the sending side notices and slows down. The live figures count packets that were successfully reinjected, so they reflect effective shaped traffic rather than queue intake.

A separate background thread measures real throughput per program once a second, which is what feeds the live numbers in the UI even when no rule is matching.

### Why WinDivert?

There are a few ways to do per-program bandwidth limiting on Windows. WinDivert is the practical pick:

| Approach | Why not |
|---|---|
| Custom WFP kernel driver | Best precision, but you have to write, sign, and ship a kernel driver. Way too much overhead for a project this size. |
| Group Policy / QoS Policy | Built into Windows, but only handles outbound traffic and can't cap inbound at all. |
| **WinDivert** | Runs in user mode on top of a small signed driver. Handles inbound and outbound, TCP and UDP, and lets us match each packet to a program. |

The trade-off: WinDivert installs a kernel driver (requires admin), and adds a small amount of overhead per packet. Fine for normal use, not what you want if you're trying to saturate a 10 Gbps link.

If the capture worker faults unexpectedly, BandwidthDesk closes its WinDivert handle and stops shaping so normal connectivity is restored instead of leaving a stalled capture session behind. **Try again** in the banner restarts it.

---

## Where files go

| File | Purpose |
|---|---|
| `%LOCALAPPDATA%\BandwidthDesk\rules.json` | Your bandwidth rules |
| `%LOCALAPPDATA%\BandwidthDesk\settings.json` | Preferences (theme, sort order, refresh rate, etc.) |
| `%LOCALAPPDATA%\BandwidthDesk\profiles\<name>.json` | Saved profiles |
| `%LOCALAPPDATA%\BandwidthDesk\schedules.json` | Weekly profile switches and the last applied occurrence |
| `%LOCALAPPDATA%\BandwidthDesk\logs\bandwidthdesk-YYYYMMDD.log` | Daily rolling log files (kept for 7 days) |

If `rules.json` contains invalid JSON, targets, or limits, BandwidthDesk preserves it as `rules.corrupt-<timestamp>.json`, starts with an empty rule set, and shows a warning. Duplicate rule IDs are repaired on load. File-access errors leave the original rules file in place and block saving until the problem is resolved and the app is restarted. Cancelled operations leave existing rules untouched. A corrupt `settings.json` is preserved as `settings.corrupt-<timestamp>.json`, with a warning and default settings. If another program only has the file locked, BandwidthDesk uses the settings it last read, or the defaults at startup, and doesn't save changes until it can read the file again.

If something's misbehaving, the log file is the first place to check. Every rule change and every error from the driver gets recorded there.

---

## Known limitations

* **No system / kernel traffic.** Anything owned by PID 0 or 4 (the kernel itself) can't be matched to a rule.
* **One rule per program wins.** The first matching rule is used. There's no chaining.
* **Best-effort PID matching.** A new connection is looked up when its first packet arrives. If many open at the same moment, a few packets may slip through before a rule catches them.
* **PID recycling.** Windows reuses process IDs. Match results are cached by PID for about 10 seconds, so restarted processes can be briefly mis-attributed.
* **Limited traffic can be dropped.** Each rule holds about one second of traffic per direction (at least 128 KiB, at most 8 MiB). Anything beyond that is dropped rather than allowed past the cap. TCP resends it and slows down; rate-limited UDP loses datagrams under sustained overload.
* **Needs admin.** Without elevation the UI is read-only as far as the engine is concerned. Limits aren't enforced.

---

## License

[MIT](./LICENSE). WinDivert is licensed separately by its authors. See <https://reqrypt.org/windivert.html>.
