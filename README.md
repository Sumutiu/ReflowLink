# ReflowLink

Control software for reflow and BGA rework stations that use the **ALTEC PC410** temperature controller.

© 2026 Marius Sumutiu. All rights reserved.

## Supported stations

| Station | What the PC410 controls | Controller units | Limit |
|---|---|---|---|
| **ACHI IR6500** | 400 W top IR heater (the bottom preheater has its own controller) | °C/s, seconds (confirmed) | 260 °C |
| **ACHI IR6000** | Upper IR heater (the bottom heater uses a CH6 controller) | °C/s, seconds (ACHI manual) | 260 °C |
| **ACHI IR-PRO-SC** | Upper heater (the bottom preheat module has its own controller) | °C/s, seconds (as other ACHI models; confirm with a test run) | 260 °C |
| **Other PC410 / AL808 station** | Whatever heater the controller drives | You choose: ramp per second or per minute, hold in seconds or minutes | 260 °C (editable) |

You pick the station the first time ReflowLink starts (if you close that window without choosing one, it asks again the next time), and can change it under **Settings → Station**. The choice sets the controller's units and the temperature limit. Profiles are always edited in °C per second and seconds; ReflowLink converts them to the controller's units when it reads or writes a pattern.

## Temperature limits

There are two limits, and a profile has to respect both:

- **ReflowLink's limit** (*Settings → Profiles → Maximum temperature*). It defaults to the controller's factory setpoint limit (SPH = 260 °C on all listed stations). You can raise it up to 400 °C; ReflowLink asks you to confirm, because it doesn't change the controller. With bed heat control on, the bed has a maximum temperature of its own there.
- **The controller's setpoint limit** (`HS`, plus `LS` as the lower limit), set in the PC410 by the station maker (260 °C from the factory) and adjustable on the front panel as SPH / SPL. ReflowLink reads it when connecting and shows it in the same place, as *Controller limit*.

When you write a profile, ReflowLink first checks every target against `HS`/`LS` and refuses the write if one is outside, without changing the pattern. The PC410 answers each written value with ACK (accepted) or NAK (rejected), and ReflowLink also reads the targets back in case a controller limits a value instead of rejecting it. If the controller rejects a value or changes a target during the write, ReflowLink stops, clears the pattern (ends it at step 1) so it can't run with partial settings, lists the rejected values, and won't start that pattern until a valid profile is written to it. Before every start, the pattern is read back and checked against both limits.

## Bed heat control

*Settings → Station → Bed heat* chooses how the bottom (bed) heater is wired:

- **Off (top IR only).**
- **Single PC410 (IN2 + OUT2):** the top PC410 reads the bed and ReflowLink switches it. See below.
- **Second PC410:** a controller of its own.

The sidebar groups the pages by heater and fades out the Bed Heat pages that don't apply: *Switching* is for a single PC410, *Control Tuning* and *Console* for a second PC410.

### IN2 readings (information only)

Each PC410 has a second input, IN2 (terminals 16 + / 17 −, read as `P2`). *Settings → Connections → Read IN2 (P2)* shows it on the Dashboard, the chart and the CSV log, without any effect on the program, for example a bed thermocouple bridged from the REX-C100 to see the bed temperature:

| Bed heat | IN2 (Top IR) | IN2 (Bed Heat) |
|---|---|---|
| Off | optional | not available |
| Single PC410 | always read: it's the bed temperature (*Bed temperature (IN2)*) | not available |
| Second PC410 | optional | optional |

On the Dashboard it's the line *IN2* on that controller's plate, and a curve of its own on the chart (*IN2 (Top IR)*, *IN2 (Bed Heat)*). A thermocouple shared with another controller can read a few degrees off: compare it once with that controller's display. With a single PC410 you can correct it, see *Bed offset* below.

### Single PC410 (IN2 + OUT2)

The bed keeps its own controller (for example the REX-C100), but its output reaches the bed SSR only through the top PC410's OUT2 relay, and the bed thermocouple is also wired to the PC410's second input:

- **Wiring:** bed thermocouple to IN2, terminals 16 (+) and 17 (−) (read as `P2`); OUT2, terminals 6–7, in series with the bed controller's output to the bed SSR.
- **PC410 setup** (configuration menu, LOC 808): `0P2 = AL02`, `AL02 = HIAL`.
- **Switching:** ReflowLink writes alarm 2: `A2 = 001` makes the high alarm active, so OUT2 closes and the bed may heat; `A2 = 500` clears it, so OUT2 opens. It only writes when OUT2 has to change, and reads `A2` back to check.
- **Regulation:** ReflowLink runs the bed's program the way a second PC410 would. Each step ramps the bed setpoint to the step's bed target at its bed ramp, then holds it for the step's hold time; like the PC410, the program waits while the bed lags its setpoint by more than the bed holdback. That holdback isn't in the controller: ReflowLink keeps it for each pattern. A PI regulator turns the difference between setpoint and IN2 into an on/off share of each cycle (*Bed Heat → Switching*: proportional band, integral time, cycle time). For that, the controller is read at least once a second, even if the poll interval in Settings is longer. *Wait for Bed* and *Wait for IR* work as with a second PC410: the heater at its set temperature first waits there for the other, then both do the hold time. (A pattern written by an older version, without bed ramps, keeps the old behaviour until it's written again: the bed setpoint follows the IR program.)
- **Bed offset** (*Bed Heat → Switching*, up to 50 °C either way, 0 by default): added to the IN2 reading to give the bed temperature, for example −3 if IN2 reads 3 °C high. Everything uses the corrected value: regulation, *Wait for Bed*, the bed limit, the Dashboard and the CSV log.
- **Bed targets:** no controller stores them, so ReflowLink keeps them per pattern when the profile is written, with the bed ramps and holdback, and restores them when the pattern is read back (only if its IR targets, IR ramps and hold times still match; otherwise the editor shows the IR targets for the bed, with a warning). A pattern without saved bed targets, or changed since, can't be started. When a pattern is started on the front panel, the bed is only heated if ReflowLink has read or written that pattern since ReflowLink was started; otherwise it stays off and the Dashboard shows *Pattern not checked*.
- **Safety:** the bed is switched off on Stop, at the end of a run, when no bed reading arrives (the IR program is stopped too), above the bed limit, before disconnecting, when changing the bed setting and when closing ReflowLink; a bed left switched on is switched off while no program runs. The same happens when the current step (`SE`) or the program state (`OS`) stays unreadable; a reading missed for up to 5 seconds is bridged with the last good one, so a glitch on the cable doesn't switch OUT2 off and straight back on. After disconnecting and connecting again during a run, the bed stays off until the next run. If ReflowLink crashes or the USB cable is pulled while OUT2 is on, nothing in software can switch it off: keep the bed controller behind OUT2 at the highest bed temperature you allow, or fit a thermostat.
- **CSV logs** get the bed columns plus `bed_out2`. `bed_pv_c` includes the bed offset, and the lines above the columns name it.

### Second PC410

A second PC410 can control the bottom (bed) heater. Choose *Second PC410* under *Settings → Station → Bed heat*, then set up *Settings → Connections → Bed Heat Connection* (serial port, address and units; ramp per second and hold in seconds by default) and *Settings → Profiles → Bed Heat Profiles* (its own maximum temperature, and how its patterns are written). The sidebar gets a second connection box at the bottom, and there's a *Bed Heat Console* and *Bed Heat Control Tuning* page.

- **Port:** its own serial port, or the Top IR's port at another address (two PC410s on one RS485 bus, or one device that answers both addresses). On a shared port both connections must use the same baud rate; ReflowLink sends one request at a time and waits for its reply before the next, so each controller is polled about half as often.

- **Profiles:** each step has a *Ramp* and a *Target* under *Top IR* and under *Bed Heat*, and one *Hold* for both. Each controller has its own global holdback. Writing or reading pattern N does both controllers; both setpoint limits are checked first, and if the bed controller refuses part of its profile after the IR pattern was written, pattern N is blocked until it's written again.
- **Wait for Bed / Wait for IR (per step):** the two PC410s can't talk to each other, so ReflowLink holds whichever heater is ahead. Each step has two toggles for it: *Bed* and *IR*, under *Wait for*. With *Wait for Bed* on a step, when the IR reaches the step's set temperature first, it's put on hold there, before the hold time, until the bed has reached its set temperature of that step too (ramp done, temperature within the bed holdback), also when the bed is still in an earlier step. Then both do the hold time together and go on to the next step together. *Wait for IR* does the same the other way round. While waiting, a heater keeps regulating at its set temperature, so one that's above it gets no power (with a single PC410, OUT2 stays off). With a 0 s hold time the waiting heater waits before the next step instead: a single PC410's bed (run by ReflowLink) waits exactly at the end of the step; a PC410 that has already started the next step (it's only seen one reading later) is held there until the other one has started it too. A step with neither toggle on runs the two heaters independently. New profiles, and steps switched on in the editor, start with both toggles on; profile files that don't have them keep them off. The CSV recording keeps both steps: *segment* is the IR controller's, *bed_segment* the bed's (with a single PC410, the step of the bed program ReflowLink runs). Put the toggle on the step where the heaters drift apart: *Wait for Bed* where the bed reaches its target later than the IR, *Wait for IR* where the IR is later. The heaters then start every following step together, so a difference doesn't add up over the profile. The Profiles page warns about a step where one heater is more than 5 s later and its toggle is off. ReflowLink remembers these choices per pattern, because the controllers can't store them. On the Dashboard chart, a shaded band marks where the IR waited for the bed (yellow) or the bed waited for the IR (teal); waits less than 30 s apart show as one band. The bands aren't labelled on the chart: each kind is named once in the legend (click it to hide those bands), and hovering over a band shows what was waiting.
- **Started on the front panels:** a program only uses its waits if ReflowLink has read or written that pattern since ReflowLink was started; otherwise the Dashboard shows *Waits off: not read yet*.
- **Waits and the connection:** if the Top IR controller stops answering while it's on hold only to wait for the bed, it carries on from there once the connection is back. Before you disconnect, or close ReflowLink and let the program run, a heater that's only waiting is resumed (unless you've put the program on hold yourself), because nothing would end its hold after that. If a program was left on hold all the same (its controller didn't answer when you disconnected), press *Resume* after connecting again.
- **Dashboard:** each heater has its own plate with its temperature, setpoint and output; Start, Hold and Stop act on both. If one controller doesn't start, the other is stopped again. A pattern whose two halves don't match (another number of steps, or different hold times) can't be started; the ramps may differ. A pattern that was changed since ReflowLink wrote it can't be started either, until the profile is written to it again.
- **Safety:** a resume is only ever sent to a controller that's on hold (Run on an idle PC410 would restart its pattern). If the bed controller stops answering during a run, the IR program is stopped and you're alerted. If the Top IR controller stops answering, you're alerted and the bed carries on with its program (unless it's waiting for a Top IR that somebody has put on hold: then both stay on hold). CSV logs get the bed columns and a "waiting" column.
- **Step numbering:** the waits use each controller's current segment (`SE`). If a controller counts ramp and dwell as separate segments, ReflowLink switches to that once it has seen segment numbers above the step count a few times. It remembers this after a run started from ReflowLink, so the next runs count steps right from the start (changing the station forgets it).
- **Longest wait:** if a heater has been held for longer than *Settings → Profiles → Longest wait* (10 minutes by default; 0 = never ask), ReflowLink asks whether to keep waiting or stop the program. A heater that never catches up usually means its controller, SSR or thermocouple has a problem.

## Control Tuning

The *Control Tuning* page shows the controller's PID and output settings, explains what each one does, and lets you change them. ReflowLink reads them every time it connects; until then it shows the factory values of an ACHI IR6500 (P 10, I 61, D 9, output limit 100 %, cycle time 3.0 s, sensor break power 0 %). After disconnecting it keeps showing the values it read last.

- **Explanations:** hovering a setting, or clicking its field, shows next to the list what it does and what a higher or lower value changes. A setting you've changed gets a dot, with the value that the controller has now next to it; *Discard changes* puts those values back.
- **PID graph** (*Simulated response*): a simulated heat-up on a generic IR heater model, comparing the controller's current P, I, D and output limit with your edits. Hovering a setting highlights the part of the curve it affects. It shows the direction and rough size of a change, not an exact prediction for your station.
- **Writing:** only changed settings are written, after a confirmation; each one is read back. Writing is locked while a program or auto-tune runs, and until the controller has been read on the current connection.
- **Auto-tune** (`XS`): starts the controller's own tune, with warnings. ReflowLink shows when it's running, blocks program starts meanwhile, and shows the new P, I and D when it ends. *Stop auto-tune* ends it early, and so do the Dashboard's *Stop* and F12. It saves the P, I and D from before the tune, and *Restore P, I, D from before auto-tune* writes them back.
- **Advanced:** cutback (`HB`/`LB`), alarms (`HA`/`LA`/`DA`), program repeat count (`Lc`) and ramp-to-setpoint rate (`SR`). ACHI hides these on the front panel; they're editable with an extra warning.

Parameter codes: `XP` (P), `TI` (I), `TD` (D), `HO` (output limit), `CH` (heat cycle time), `BP` (sensor break power). Note that `HB` (high cutback) and `Hb` (holdback) are different parameters.

## What it does

The sidebar on the left has the pages and, at the bottom, a connection box for each controller. A page's main buttons are at its top right.

- **Dashboard**: at the top, a plate for each heater (*Top IR*, and *Bed Heat* with bed heat control on) with its temperature (PV), setpoint (SP), deviation, rate and output, and a *Program* plate with the elapsed time, step, time left and planned time. The chart below plots the readings with the planned profile drawn over them, and the strip above the chart shows the steps of the run. The legend shows the values at the cursor; click an entry to hide or show its curve. Shaded bands show where Wait for Bed or Wait for IR held a heater. While a controller doesn't answer, its last values are greyed out and its curves have a gap. Start, hold, resume and stop the program on the controller. Every run is recorded to CSV automatically. The title bar shows *ReflowLink: running* during a run.
- **Stop** is never greyed out by another operation: it cancels whatever ReflowLink is doing (reading or writing a pattern, checking one before a start) and sends Stop to each controller as soon as its serial line is free. Then it asks the controller whether the program has ended, and sends Stop again if it hasn't. It also ends an auto-tune. A write cut short this way leaves the pattern blocked, and cleared where it was half-written, unless nothing had been written yet.
- **Shortcuts**: **F12** stops the program from any page, also while one of ReflowLink's own dialogs is open (but not in Windows' open and save dialogs). On the Dashboard, **F5** starts the selected pattern and **F6** holds or resumes. On the Profiles page: Ctrl+S, Ctrl+Shift+S, Ctrl+O, Ctrl+N.
- **Profiles**: an 8-step editor (ramp °C/s → target °C → hold s) with a live preview, total time, peak temperature, time above 183 °C and 217 °C, and the steepest ramp (flagged above 3 °C/s). Profiles are saved as `.rlprofile` files (profiles saved by IR6500 Studio as `.ir6profile` still open), with notes of your own (*Add notes*). You can read or write any of the controller's 10 patterns (0–9) with read-back verification; the Dashboard then has that pattern selected. Ramps go to the controller in °C/s with 2 decimals, or in °C/min with 1. The editor keeps them more exactly than that, and shows 4 decimals when the controller counts per minute (1 °C/min is 0.0167 °C/s).
- **Constant temperature** (Profiles, the switch *Steps | Constant temperature* above the steps): holds one temperature until you press Stop instead of running the steps (150 °C by default; with bed heat control also a bed temperature), with a ramp rate to reach it (1 °C/s by default). The bed has its own ramp rate: a second PC410 runs it in its own pattern; with a single PC410, ReflowLink ramps the bed setpoint at that rate and switches OUT2 on the IN2 reading. The station only heats while a program runs, so it's written to the controller as a pattern: 8 steps at that temperature, the ramp and the longest hold each, about 22 hours in all. The steps are hidden but kept, and saved with the profile, so switching back to *Steps* brings them back. A pattern written this way is recognised when it's read back.
- **Patterns…** (Profiles): an overview of the 10 patterns. *Read all* reads every pattern (and puts the selected one back), then you can load one into the editor, compare one with the editor, or write a profile file to one. Blocked patterns are marked, and so are those where something's wrong with the bed's part.
- **Overlay run…** (Profiles preview): lays a recorded CSV run over the planned curve, so you can see how the station followed the profile.
- **Console**: the raw serial traffic (TX/RX, decoded and in hex), plus manual read or write of any parameter for troubleshooting. A value is sent exactly as you type it, without ReflowLink's limits and checks.
- **Settings**, on five tabs: *Station* (with the bed heat hardware), *Connections* (COM port, baud rate, address, timeouts, DTR/RTS, IN2), *Profiles* (temperature limits, how patterns are written, longest wait), *Logging* (recording, folder and CSV format) and *About*. *Connections* also has a **built-in simulator** so you can try everything without a station. *About → Copy diagnostics* copies the version, setup, connection state and recent events for a support request.

### Updates

When it starts, ReflowLink asks GitHub at most once a day whether a newer release of [ReflowLink](https://github.com/Sumutiu/ReflowLink/releases) is out. It never interrupts a run, and without internet it says nothing. If there is a newer release, it shows what's new and offers to open the download page, skip that version, or remind you later. Nothing is downloaded or installed automatically, and only GitHub's public release information is read. *Settings → About* has *Check for updates* and a switch to turn the start-up check off.

Releases are tagged `v<major>.<minor>.<patch>` (for example `v2.1.2`). The check compares the tag with the first three numbers of the exe's version (2.1.2.0), so set *Package version*, *Assembly version* and *File version* in the project to the release number before building it.

### Backup & Restore

*Backup & Restore* (under Settings in the sidebar) saves ReflowLink's setup in one `.rlbackup` file, or restores one:

- **Export** saves the settings (station, connections, temperature limits, bed heat setup, logging), what ReflowLink keeps for each controller pattern (bed targets and ramps, Wait for Bed / Wait for IR, blocked patterns), the P, I and D saved before an auto-tune, and, if switched on, every profile in `Documents\ReflowLink\Profiles` and its subfolders, also those saved as `.xml`. The log folder isn't included, so the file can be passed on.
- **Import** offers *Everything* (replaces the settings, adds the profiles and restarts ReflowLink; disconnect the controllers first) or *Profiles only* (adds the profiles and keeps the settings; use it for a backup from another station). This PC's log folder stays as it is, and patterns that are blocked here stay blocked. A profile that's already there is left alone; a different one with the same name is kept and the imported one is saved as "… (imported)". The settings that were replaced are kept as `settings-before-import-<date>.xml` in `%APPDATA%\ReflowLink`.

### Recordings (CSV)

Each run gets its own file (two runs started in the same second get a suffix, so nothing is overwritten). The recording goes on for a minute after the run to catch the cooling (*Settings → Logging → Keep recording after run*), unless the next run starts first. A recording that you switched on yourself (*Record to CSV* on the Dashboard) goes on through runs, until you switch it off or disconnect. The file starts with `# ` lines that describe the run (station, units, bed mode, pattern and its steps), followed by the column names and one row per reading. Every row is written straight away, so nothing is lost if ReflowLink crashes (after a power cut, the last few seconds can be missing). By default the file uses commas and decimal points; *Settings → Logging → CSV format → This PC's format* uses the PC's list separator and decimal mark instead, so Excel opens it in columns where the decimal mark is a comma.

## Requirements

- Windows 10 or 11 (.NET Framework 4.8 is already installed on both).
- A serial connection to the PC410. This is usually a USB-to-RS232 adapter on the station's communication port.

## Running

`ReflowLink.exe` is a single file with no installer and no extra DLLs. Copy it anywhere and run it.
The `ReflowLink.exe.config` that the build produces is optional.

Windows may show a SmartScreen prompt the first time, because the exe is not code-signed (*More info → Run anyway*).

**Upgrading from IR6500 Studio:** on first start ReflowLink imports your settings, selects the ACHI IR6500 and moves `Documents\IR6500 Studio` (profiles and logs) to `Documents\ReflowLink`.

## Building with Visual Studio 2026

1. Open `ReflowLink.slnx`.
2. Select **Release** and build (*Build → Build Solution*).
3. The exe is written to `src\ReflowLink\bin\Release\ReflowLink.exe`.

The project is SDK-style and targets `net48`. If the *.NET Framework 4.8 targeting pack* component is not installed, the build restores the reference assemblies from NuGet automatically.

`tests\ReflowLink.Tests` is a small console test runner with no dependencies (set it as the startup project and press F5). It checks the protocol framing and checksums against the documented examples, unit conversion for seconds- and minutes-based controllers, and does full profile uploads/downloads and program runs against the simulator.

### Project layout

```
src/ReflowLink/
  Protocol/   Pc410Protocol (frames, BCC), Pc410Client (transactions, retries),
              Pc410Device (telemetry, profiles, run/hold/stop), PatternPair (the same pattern on
              two controllers), SerialTransport, SimulatedPc410
  Model/      Stations (supported stations, controller units), ReflowProfile (+ file format,
              presets, planned curve), AppSettings, CsvRecorder, RecordedRun (CSV overlay),
              ControlTuning (settings, PID graph), SetupBackup (.rlbackup), SafeFile
  Services/   DeviceService (connection + background polling), SyncCoordinator (Wait for Bed / IR),
              BedSwitchController (single PC410 bed: IN2 + OUT2), UpdateChecker (GitHub releases),
              AppLog (event log, crash reports)
  UI/         Theme, main window, DialogBase (title bar and buttons of the dialogs),
              the dialogs (messages, notes, patterns, station picker)
    Controls/ BasicControls (buttons, switches, fields, menus), Layout (rows, columns and sections
              that fit the window's width), Faceplate (the Dashboard's plates, other read-outs),
              ChartView
    Pages/    one file per page
tests/ReflowLink.Tests/
```

### Adding a station

Add an entry to `StationCatalog.All` in `src/ReflowLink/Model/Stations.cs`: an id, the name, what the PC410 controls, notes, the temperature limit and the controller units (`ControllerUnits.SecondsBased` or `MinutesBased`). It then appears in the first-run picker and in Settings.

### Code style

`.editorconfig` holds the formatting rules (1TBS braces, 4-space indent, CRLF) and the modern C# syntax Visual Studio should suggest. Visual Studio applies them when you format a document (Ctrl+K, Ctrl+D) or on Code Cleanup, and `dotnet format` uses them too.

## Protocol notes (PC410 / AL808)

- **Serial format:** 7 data bits, even parity, 1 stop bit (**7E1**), 300–19200 baud.
- **Polling:** each poll reads PV (with retries), then the setpoint, program state, IN2 (when it's used), A2 (single PC410 bed), output, step and status, each asked once without retries, so a parameter that doesn't answer costs one timeout. The serial line is locked per request, and as soon as a command (Stop, a hold, an A2 write) is waiting, the poll leaves its remaining readings for the next poll; the Dashboard shows the last complete readings meanwhile. A Stop goes ahead of everything else, and so does switching off a single PC410's bed that mustn't heat: whatever uses the line gives way at its next request.
- **Read:** `EOT A A B B C1 C2 ENQ` → `STX C1 C2 DATA ETX BCC`. Each address digit is sent twice, so address 01 is sent as `0011`.
- **Write:** `EOT A A B B STX C1 C2 DATA ETX BCC` → `ACK` or `NAK`. A frame that was damaged on the way gets a `NAK` too, so ReflowLink tries again (*Retries* in Settings) before it takes the value as rejected.
- **BCC** is the XOR of every byte after STX, including ETX.
- **Parameters used:** `PV` `SP` `OP` (telemetry), `OS` (program: `>0000` stop, `>0002` run, `>0003` hold), `SW` (status), `SE` (segment), `ch` (pattern 0–9), `Hb` (holdback), `HS` / `LS` (setpoint limits), `P2` (IN2, when it's used), and `r1–r8` / `l1–l8` / `t1–t8` (ramp, target °C, hold, in the controller's units). With a single PC410 bed: `A2` (alarm 2: `001` on, `500` off). The ones of the Control Tuning page are listed above.
- **Unused steps:** by default they are written as `0/0/0`. You can choose to write `END` on the first unused ramp instead (*Settings → Profiles → Unused steps*).

## Troubleshooting

| Symptom | Check |
|---|---|
| "The controller did not answer" | COM port, baud rate (must match the controller), address, cable. The format must be 7E1. |
| Device Manager: "PL2303TA does not support Windows 11 or later" | Install an older Prolific driver (3.9.0.2 or 3.8.x) via *Update driver → Browse → Let me pick*, and stop Windows Update replacing it. An FTDI-based USB-RS232 adapter avoids the problem. |
| "The serial port is in use by another program" | Close any other station software or terminal program that has the COM port open. |
| "Serial port error" during a run | The USB adapter was unplugged or its driver failed. Plug it back in, then disconnect and connect again. The controller keeps running its program meanwhile. If the program is on hold after that, press *Resume*. With a single PC410, the bed stays off until the next run. |
| "Still waiting" | A Wait for Bed / Wait for IR hold has lasted longer than the *Longest wait* setting. Check the heater that's behind. |
| "Waits off: not read yet", "Pattern not checked" | The program was started on the front panel, and ReflowLink doesn't know what's in that pattern. Stop it and start it in ReflowLink, or read the pattern on the Profiles page before starting it on the front panel. |
| Works with other software but not here | Compare its baud rate and address. Try toggling DTR/RTS (some isolated adapters take power from them). |
| A profile runs 60× too fast or too slow | The station's units don't match the controller. Choose the right station, or for *Other PC410 / AL808 station* switch the ramp and hold units. |
| Values read back slightly different after writing | The controller rounds some values. The warning dialog lists each difference. |
| "Profile rejected by the controller" or a target "above the controller's setpoint limit" | The target is above the controller's `HS`. Lower it, or raise `HS` in the controller's configuration (and ReflowLink's limit in Settings). |

## Files and folders

- Settings: `%APPDATA%\ReflowLink\settings.xml`. Every save writes a new file and then swaps it in, keeping the previous one as `settings.xml.bak`. If the settings can't be read, the backup is used (or the defaults), and ReflowLink says so when it starts.
- Update check: asks `api.github.com` for the latest release (at most once a day, if switched on).
- Event log and crash reports: `%APPDATA%\ReflowLink\Logs` (one `events-<date>.log` per day, kept 30 days). If ReflowLink closes unexpectedly, the next start says where the crash report is.
- A pattern being written when ReflowLink closes, crashes or loses power is blocked at the next start, until a profile is written to it again.
- Profiles (default): `Documents\ReflowLink\Profiles`
- CSV logs (default): `Documents\ReflowLink\Logs`

## Safety

The station heats to soldering temperatures. The controller keeps running a program even if this software closes or loses the connection. Never leave a run unattended. Verify profiles with an external thermocouple before using them on valuable boards.
