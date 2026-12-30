// ReflowLink
// Copyright (c) 2026 Marius Sumutiu. All rights reserved.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Windows.Forms;
using ReflowLink.Model;
using ReflowLink.Protocol;
using ReflowLink.Services;
using ReflowLink.UI.Controls;

namespace ReflowLink.UI.Pages {
    [System.ComponentModel.DesignerCategory("Code")]
    public sealed class SettingsPage : PageBase {
        /// <summary>One controller's connection (Top IR Connection / Bed Heat Connection), and how it's read.</summary>
        private sealed class ConnectionFields {
            public IConnectionSettings Settings;
            public ControllerChannel Channel;
            public Section Link, Reading;
            public ModernDropDown Port;
            /// <summary>Port of each entry in the drop-down.</summary>
            public List<string> Ports = [];
            public ThemedLabel Connected;
        }

        /// <summary>One controller's temperature limit (Top IR Profiles / Bed Heat Profiles).</summary>
        private sealed class LimitFields {
            public ControllerChannel Channel;
            public Section Section;
            public Stack Fields;
            public NumberBox MaxTemp;
            public FormRow MaxTempRow;
            public ThemedLabel ControllerLimit, Warning;
            public bool Committing;
        }

        private static readonly string[] TabNames = ["Station", "Connections", "Profiles", "Logging", "About"];
        private const int ConnectionsTab = 1;

        private static readonly string[] RampUnits = ["°C per second", "°C per minute"], HoldUnits = ["Seconds", "Minutes"];
        private static readonly double[] SimSpeeds = [1, 2, 5, 10, 20];

        private readonly ToolTip _tip = Theme.CreateToolTip();
        private readonly SegmentedControl _tabs;
        private readonly ScrollHost[] _views;
        private ModernDropDown _station, _rampUnit, _dwellUnit;
        private ThemedLabel _stationControls, _stationUnits, _stationNotes;
        private Section _stationSection;
        private Control[] _customUnits;
        private Control _fixedUnits;
        private ChoiceList _bedMode;
        private ToggleSwitch _irIn2;
        private ConnectionFields _irConn, _bedConn;
        private Stack _connections;
        private Columns _bedFields;
        private Section _noBedConnection;
        private ThemedLabel _noBedText;
        private LimitFields _irLimit, _bedLimit;
        private ThemedLabel _bedOff, _bedKept;
        private Control[] _bedWriting;
        private bool _loading;

        public SettingsPage(AppState state) : base(state, "Settings") {
            _loading = true;
            _views = [.. new[] { BuildStation(), BuildConnections(), BuildProfiles(), BuildLogging(), BuildAbout() }.Select(tab => new ScrollHost(tab))];
            _tabs = new SegmentedControl(TabNames);
            _tabs.SelectedIndexChanged += (o, e) => ShowTab();
            var bar = new Panel { Dock = DockStyle.Top, Height = _tabs.Height + Theme.S(12), BackColor = Theme.Window };
            bar.Controls.Add(_tabs);
            Controls.AddRange(_views);
            Controls.Add(bar);
            ShowTab();

            State.Device.StateChanged += (o, e) => { ShowConnected(_irConn); ShowControllerLimit(_irLimit); };
            State.Bed.StateChanged += (o, e) => { ShowConnected(_bedConn); ShowControllerLimit(_bedLimit); };
            State.StationChanged += ShowStation;
            State.BedEnabledChanged += ShowBedMode;
            RefreshPorts(_irConn);
            RefreshPorts(_bedConn);
            ShowStation();
            ShowBedMode();
            _loading = false;
        }

        /// <summary>Opens the Connections tab, for a message that sends the user here to set up a connection.</summary>
        public void ShowConnections() => _tabs.SelectedIndex = ConnectionsTab;

        private void ShowTab() {
            for (int i = 0; i < _views.Length; i++) _views[i].Visible = i == _tabs.SelectedIndex;
        }

        public override void OnShown() {
            if (!State.Device.IsConnected) RefreshPorts(_irConn);
            if (!State.Bed.IsConnected) RefreshPorts(_bedConn);
        }

        // ==================================================================== station

        private LayoutPanel BuildStation() {
            var s = State.Settings;
            _station = new ModernDropDown { Width = Theme.S(280) };
            _station.SetItems(StationCatalog.All.Select(st => st.Name), StationCatalog.IndexOf(s.StationId));
            _station.SelectedIndexChanged += (o, e) => {
                if (_loading || _station.SelectedIndex < 0) return;
                var next = StationCatalog.All[_station.SelectedIndex];
                State.ChangeStation(next.Id, KeepCustomLimit(next));
            };
            _rampUnit = DropDown(180, RampUnits, 0, i => {
                s.GenericRampUnit = i == 1 ? RampUnit.PerMinute : RampUnit.PerSecond;
                State.ApplyStation();
            });
            _dwellUnit = DropDown(180, HoldUnits, 0, i => {
                s.GenericDwellUnit = i == 1 ? DwellUnit.Minutes : DwellUnit.Seconds;
                State.ApplyStation();
            });
            var station = _stationSection = new Section("Station", "Which reflow or rework station the PC410 is in");
            station.AddRow("Station", _station);
            station.AddRow("Controller", _stationControls = new ThemedLabel(""));
            // The units come with the station; only for another one they're chosen here.
            _fixedUnits = station.AddRow("Controller units", _stationUnits = new ThemedLabel(""), "Profiles are always edited in °C/s and seconds.");
            _customUnits = [
                station.AddRow("Ramp rate unit", _rampUnit, "Profiles are always edited in °C/s."),
                station.AddRow("Hold time unit", _dwellUnit, "Profiles are always edited in seconds."),
            ];
            station.AddRow("Notes", _stationNotes = new ThemedLabel("", Theme.Body, Theme.TextDim));

            // The order of BedMode. The arrow keys only move through it: each choice asks something or takes effect at once.
            _bedMode = new ChoiceList(
                ("Off (top IR only)", "ReflowLink controls only the top IR heater."),
                ("Single PC410 (IN2 + OUT2)", "The bed thermocouple is on IN2 and the bed controller's output goes through OUT2; ReflowLink regulates the bed."),
                ("Second PC410", "A controller of its own for the bed, on its own serial port or on the same port at another address.")) {
                SelectWithArrows = false,
            };
            _bedMode.SelectedIndexChanged += (o, e) => {
                if (_loading) return;
                var mode = (BedMode)_bedMode.SelectedIndex;
                if (!ConfirmBedMode(mode) || !State.SetBedMode(mode, () => DarkDialog.Confirm(FindForm(), "Bed not confirmed off",
                        "The Top IR controller didn't confirm that OUT2 was switched off (A2 = 500). After this change ReflowLink no longer "
                        + "regulates the bed, so check it on the station.", "Change anyway", "Cancel", danger: true)))
                    ShowBedMode();
            };
            var bed = new Section("Bed heat", "How the bottom (bed) heater is controlled", 8);
            bed.Add(_bedMode, 4);
            return SideBySide(station, bed);
        }

        /// <summary>Shows the selected station's details, units and temperature limit.</summary>
        private void ShowStation() {
            var s = State.Settings;
            var station = s.Station;
            var units = s.Units;
            Display(() => {
                _station.SelectedIndex = StationCatalog.IndexOf(station.Id);
                _rampUnit.SelectedIndex = units.Ramp == RampUnit.PerMinute ? 1 : 0;
                _dwellUnit.SelectedIndex = units.Dwell == DwellUnit.Minutes ? 1 : 0;
                _irLimit.MaxTemp.Value = s.MaxTemperature;
                _bedLimit.MaxTemp.Value = s.Bed.MaxTemperature;
            });
            _stationControls.Text = station.Controls;
            _stationUnits.Text = units.Describe();
            _stationNotes.Text = station.Notes;
            _stationSection.SetShown(_fixedUnits, !station.CustomUnits);
            foreach (var row in _customUnits) _stationSection.SetShown(row, station.CustomUnits);
            ShowControllerLimit(_irLimit);
            ShowControllerLimit(_bedLimit);
        }

        /// <summary>
        /// A station change normally sets its default temperature limit. If the user had set a limit of their own, ask
        /// whether to keep it. True keeps the current limit (also when the question is closed without an answer).
        /// </summary>
        private bool KeepCustomLimit(StationModel next) {
            var s = State.Settings;
            if (!s.CustomLimit || Math.Abs(next.MaxTemperature - s.MaxTemperature) < 0.01) return false;
            return DarkDialog.Show(FindForm(), "Keep your temperature limit?",
                $"The Top IR limit is set to {s.MaxTemperature:0.#} °C (the {s.Station.Name} default is {s.Station.MaxTemperature:0.#} °C). "
                + $"The {next.Name} default is {next.MaxTemperature:0.#} °C.",
                DialogTone.Question, [$"Use {next.MaxTemperature:0.#} °C", $"Keep {s.MaxTemperature:0.#} °C"], 1) == 1;
        }

        /// <summary>Asks before changing the bed hardware when it matters. False keeps the current choice.</summary>
        private bool ConfirmBedMode(BedMode mode) {
            var form = FindForm();
            bool bedRunning = State.DualBed && State.Bed.IsConnected && State.Bed.Last?.State is ProgramState.Running or ProgramState.Hold;
            bool running = bedRunning || (State.Device.IsConnected && State.Device.Last?.State is ProgramState.Running or ProgramState.Hold);
            string what = State.Sync.BedStaysOnHold ? "The bed's program is on hold. Changing this disconnects its controller, and the program stays on hold: resume or stop it on the front panel."
                : bedRunning ? "The bed controller is running a program. Changing this disconnects it: it keeps running on its own, but ReflowLink can no longer keep the heaters in step or stop it."
                : State.SingleBed ? "ReflowLink regulates the bed during this run. Changing this switches the bed off (OUT2)."
                : "A program is running. The new bed setup applies from the next run.";
            if (running && !DarkDialog.Confirm(form, "Change the bed heat hardware during a run?", what, "Change", "Cancel", danger: true)) return false;
            if (mode != BedMode.SinglePc410) return true;
            return DarkDialog.Confirm(form, "Single PC410 bed control",
                "ReflowLink regulates the bed through the Top IR PC410:\n\n"
                + "• The bed thermocouple is wired to IN2 (terminals 16 + / 17 −) and read as P2.\n"
                + "• OUT2 (terminals 6–7) is wired in series with the bed controller's output to the bed SSR.\n"
                + "• On the PC410 (LOC 808): 0P2 = AL02 and AL02 = HIAL. ReflowLink then switches OUT2 by writing A2 = 001 (on) and A2 = 500 (off).\n\n"
                + "The bed controller behind OUT2 (or a thermostat) must stay as a hardware limit: if ReflowLink closes or the cable is pulled "
                + "while OUT2 is on, nothing else stops the bed.",
                "Use single PC410", "Cancel", danger: true);
        }

        /// <summary>Shows the bed hardware, and only those bed settings that apply to it.</summary>
        private void ShowBedMode() {
            bool on = State.BedEnabled, dual = State.DualBed;
            Display(() => {
                _bedMode.SelectedIndex = (int)State.BedMode;
                // Single PC410: IN2 is the bed temperature, so it's read whatever the setting says.
                _irIn2.Checked = State.SingleBed || State.Settings.ReadIn2;
            });
            _irIn2.Enabled = !State.SingleBed;
            _connections.SetShown(_bedFields, dual);
            _connections.SetShown(_noBedConnection, !dual);
            _noBedText.Text = State.SingleBed
                ? "With a single PC410 the bed is wired to the Top IR controller, so it needs no connection of its own."
                : "Only for a second PC410 on the bed. Choose it under Station → Bed heat.";
            _bedOff.Text = on ? "" : "Bed heat control is off. Choose the bed's hardware under Station → Bed heat.";
            _bedLimit.Section.SetShown(_bedLimit.Fields, on);
            _bedLimit.MaxTempRow.Hint = LimitHint(State.BedChannel);
            foreach (var row in _bedWriting) _bedLimit.Fields.SetShown(row, dual);
            _bedKept.Text = State.SingleBed ? "The bed targets and ramps are kept by ReflowLink, so no pattern is written for the bed." : "";
            ShowConnected(_bedConn);
            ShowControllerLimit(_bedLimit);
        }

        // ==================================================================== connections

        private LayoutPanel BuildConnections() {
            var s = State.Settings;
            _irConn = BuildConnection("Serial link to the PC410 that controls the top IR heater", s, State.Ir);
            _irIn2 = Toggle("Read IN2 (P2)", s.ReadIn2, v => State.SetIn2Reading(false, v));
            _irConn.Reading.AddRow("IN2 reading", _irIn2,
                "Shows this controller's second input (IN2, terminals 16 + / 17 −) as “IN2 (Top IR)” on the Dashboard, chart and CSV, "
                + "for information only. With single PC410 bed control IN2 is the bed temperature, so it's always read. A thermocouple shared with "
                + "another controller can read a few degrees off: compare it once with that controller's display. With a single PC410 you can "
                + "correct it with the bed offset, under Bed Heat → Switching.");

            _bedConn = BuildConnection("Serial link to the second PC410 that controls the bottom heater", s.Bed, State.BedChannel);
            _bedConn.Link.AddRow("Ramp rate unit", DropDown(180, RampUnits, s.Bed.RampUnit == RampUnit.PerMinute ? 1 : 0, i => {
                s.Bed.RampUnit = i == 1 ? RampUnit.PerMinute : RampUnit.PerSecond;
                State.ApplyStation();
            }), "How the bed PC410 reads ramp rates. ACHI-style controllers use °C per second.");
            _bedConn.Link.AddRow("Hold time unit", DropDown(180, HoldUnits, s.Bed.DwellUnit == DwellUnit.Minutes ? 1 : 0, i => {
                s.Bed.DwellUnit = i == 1 ? DwellUnit.Minutes : DwellUnit.Seconds;
                State.ApplyStation();
            }), "How the bed PC410 reads hold times.");
            _bedConn.Reading.AddRow("IN2 reading", Toggle("Read IN2 (P2)", s.Bed.ReadIn2, v => State.SetIn2Reading(true, v)),
                "Shows the second PC410's second input as “IN2 (Bed Heat)” on the Dashboard, chart and CSV, for information only.");

            _connections = new Stack(12);
            _connections.Add(SideBySide(_irConn.Link, _irConn.Reading));
            _bedFields = _connections.Add(SideBySide(_bedConn.Link, _bedConn.Reading));
            _noBedConnection = _connections.Add(new Section("Bed Heat Connection"));
            _noBedText = _noBedConnection.Add(new ThemedLabel("", Theme.Body, Theme.TextDim));
            return _connections;
        }

        private ConnectionFields BuildConnection(string subtitle, IConnectionSettings cs, ControllerChannel channel) {
            var c = new ConnectionFields {
                Settings = cs,
                Channel = channel,
                Link = new Section($"{channel.Name} Connection", subtitle),
                Reading = new Section($"Reading the {channel.Name} controller", "How often, and how long ReflowLink waits for an answer"),
            };
            c.Connected = c.Link.Add(new ThemedLabel("", Theme.Small, Theme.Yellow));

            c.Port = new ModernDropDown { Width = Theme.S(200) };
            c.Port.SelectedIndexChanged += (o, e) => {
                if (_loading || c.Port.SelectedIndex < 0 || c.Port.SelectedIndex >= c.Ports.Count) return;
                cs.PortName = c.Ports[c.Port.SelectedIndex];
                ConnectionChanged();
            };
            var refresh = new ModernButton("", Glyph.Refresh);
            refresh.Click += (o, e) => RefreshPorts(c);
            _tip.SetToolTip(refresh, "Refresh the list of serial ports");

            // A rate or speed set outside the list (an edited settings file) is shown as it is, not as the first entry.
            var bauds = Pc410Protocol.StandardBaudRates.ToList();
            if (!bauds.Contains(cs.BaudRate)) bauds.Add(cs.BaudRate);
            var baud = DropDown(200, bauds.Select(b => b + " baud"), bauds.IndexOf(cs.BaudRate), i => { cs.BaudRate = bauds[i]; ConnectionChanged(); });
            var speeds = SimSpeeds.ToList();
            if (!speeds.Contains(cs.SimulatorSpeed)) speeds.Add(cs.SimulatorSpeed);
            var speed = DropDown(108, speeds.Select(v => v + "× speed"), speeds.IndexOf(cs.SimulatorSpeed), i => { cs.SimulatorSpeed = speeds[i]; ConnectionChanged(); });
            speed.Enabled = cs.UseSimulator;
            var simulator = Toggle("Use simulator", cs.UseSimulator, v => { cs.UseSimulator = speed.Enabled = v; ConnectionChanged(); });

            c.Link.AddRow("Serial port", new Row(c.Port, refresh), "USB-to-RS232 adapters appear as COM ports. Two PC410s can share a port (RS485 bus) if their addresses differ.");
            c.Link.AddRow("Baud rate", baud, "Must match the controller's communication setting.");
            c.Link.AddRow("Data format", new ThemedLabel("7 data bits, even parity, 1 stop bit"), "Fixed: required by the PC410 protocol.");
            c.Link.AddRow("Control lines", new Row(20, Toggle("DTR on", cs.DtrEnable, v => cs.DtrEnable = v), Toggle("RTS on", cs.RtsEnable, v => cs.RtsEnable = v)),
                "Some isolated RS232 adapters are powered from DTR/RTS.");
            c.Link.AddRow("Device address", Num(0, 99, 1, cs.Address, "", v => { cs.Address = v; ConnectionChanged(); }),
                "Controller address 0–99 (often 1). On a shared port each PC410 needs its own address.");
            c.Link.AddRow("Simulator", new Row(simulator, speed), "Try the software without the station connected.");

            c.Reading.AddRow("Poll interval", Num(200, 10000, 100, cs.PollIntervalMs, "ms", v => cs.PollIntervalMs = channel.Device.PollIntervalMs = v),
                "How often PV / SP / output are read." + (channel.IsBed ? "" : " While it also regulates the bed (single PC410), at least once a second."));
            c.Reading.AddRow("Response timeout", Num(100, 5000, 50, cs.ResponseTimeoutMs, "ms", v => cs.ResponseTimeoutMs = v));
            c.Reading.AddRow("Retries", Num(0, 5, 1, cs.Retries, "", v => cs.Retries = v));
            return c;
        }

        /// <summary>
        /// Lists the serial ports that are there now. The chosen one stays chosen, also while its adapter isn't plugged in;
        /// without one, a port that the other controller doesn't use is suggested.
        /// </summary>
        private void RefreshPorts(ConnectionFields c) {
            var cs = c.Settings;
            c.Ports = [.. SerialTransport.GetPortNames()];
            int IndexOf(string port) => c.Ports.FindIndex(p => string.Equals(p, port, StringComparison.OrdinalIgnoreCase));
            if (string.IsNullOrEmpty(cs.PortName) && c.Ports.Count > 0) {
                int other = IndexOf(c.Channel.IsBed ? State.Settings.PortName : State.Settings.Bed.PortName);
                cs.PortName = c.Ports[other == 0 && c.Ports.Count > 1 ? 1 : 0];
                State.NoteConnectionSettings();
            }
            bool missing = !string.IsNullOrEmpty(cs.PortName) && IndexOf(cs.PortName) < 0;
            if (missing) c.Ports.Add(cs.PortName);
            var labels = c.Ports.Select((p, i) => missing && i == c.Ports.Count - 1 ? p + " (not present)" : p).DefaultIfEmpty("No serial ports found").ToList();
            Display(() => c.Port.SetItems(labels, Math.Max(0, IndexOf(cs.PortName))));
        }

        private void ConnectionChanged() {
            Changed();
            State.NoteConnectionSettings(); // shown in the sidebar
        }

        private static void ShowConnected(ConnectionFields c) {
            var device = c.Channel.Device;
            c.Connected.Text = !device.IsConnected ? ""
                : device.IsSimulator ? "Connected: changes to the connection, and to a simulator's units, take effect the next time you connect."
                : "Connected: changes to the connection take effect the next time you connect.";
        }

        // ==================================================================== profiles

        private LayoutPanel BuildProfiles() {
            var s = State.Settings;
            _irLimit = BuildLimit("Top IR Profiles", "Limits and how profiles are written", State.Ir, s.MaxTemperature);
            _irLimit.Fields.Add(UnusedSteps("How segments after the last step are cleared.", s.UnusedSteps, v => s.UnusedSteps = v));
            _irLimit.Fields.Add(new FormRow("Verify after write", Toggle("Read back and compare", s.VerifyAfterWrite, v => s.VerifyAfterWrite = v)));

            _bedLimit = BuildLimit("Bed Heat Profiles", "Bed limit, and how a second PC410's patterns are written", State.BedChannel, s.Bed.MaxTemperature);
            _bedOff = _bedLimit.Section.Add(new ThemedLabel("", Theme.Body, Theme.TextDim));
            _bedWriting = [
                _bedLimit.Fields.Add(UnusedSteps("How segments after the last step are cleared on the bed controller.", s.Bed.UnusedSteps, v => s.Bed.UnusedSteps = v)),
                _bedLimit.Fields.Add(new FormRow("Verify after write", Toggle("Read back and compare", s.Bed.VerifyAfterWrite, v => s.Bed.VerifyAfterWrite = v))),
            ];
            _bedLimit.Fields.Add(new FormRow("", _bedKept = new ThemedLabel("", Theme.Small, Theme.TextDim)));
            _bedLimit.Fields.Add(new FormRow("Longest wait", Num(0, 240, 1, (int)Math.Round(s.MaxWaitMinutes), "min", v => s.MaxWaitMinutes = State.Sync.MaxWaitMinutes = v),
                "Wait for Bed / Wait for IR: after this long ReflowLink asks whether to keep waiting or stop (0 = never ask)."));
            return SideBySide(_irLimit.Section, _bedLimit.Section);
        }

        private FormRow UnusedSteps(string hint, UnusedStepMode value, Action<UnusedStepMode> apply) =>
            new("Unused steps", DropDown(220, ["Write zeros (recommended)", "Write END marker"], value == UnusedStepMode.EndMarker ? 1 : 0, i => {
                apply(i == 1 ? UnusedStepMode.EndMarker : UnusedStepMode.Zeros);
                Changed();
            }), hint);

        private LimitFields BuildLimit(string title, string subtitle, ControllerChannel channel, double value) {
            var l = new LimitFields { Channel = channel, Section = new Section(title, subtitle), Fields = new Stack(14) };
            l.Section.Add(l.Fields);
            l.MaxTemp = new NumberBox(50, StationModel.HighestLimit, 0, 5) { Suffix = "°C", Width = Theme.S(130), Value = value };
            l.MaxTemp.Committed += (o, e) => CommitMaxTemperature(l);
            l.MaxTempRow = l.Fields.Add(new FormRow("Maximum temperature", l.MaxTemp, LimitHint(channel)));
            l.Fields.Add(new FormRow("Controller limit", l.ControllerLimit = new ThemedLabel("")));
            l.Fields.Add(new FormRow("", l.Warning = new ThemedLabel("", Theme.Small, Theme.Yellow)));
            return l;
        }

        private string LimitHint(ControllerChannel channel) => (channel.IsBed ? "Highest bed target allowed." : "Highest IR target allowed.")
            // A single PC410 has no setpoint for the bed, and so no limit for it either.
            + (channel.IsBed && State.SingleBed ? "" : " Defaults to the controller's factory setpoint limit (SPH). Raising it here doesn't change the controller.");

        private double GetMax(LimitFields l) => l.Channel.IsBed ? State.Settings.Bed.MaxTemperature : State.Settings.MaxTemperature;

        private void SetMax(LimitFields l, double value) {
            if (l.Channel.IsBed) State.Settings.Bed.MaxTemperature = value;
            else State.Settings.MaxTemperature = value;
        }

        /// <summary>
        /// Applies a new maximum temperature. Raising it above the factory setpoint limit asks for confirmation, because the
        /// controller's own setpoint limit (HS) still applies.
        /// </summary>
        private void CommitMaxTemperature(LimitFields l) {
            if (_loading || l.Committing) return;
            double current = GetMax(l);
            if (l.MaxTemp.ValidValue is not double value) {
                Display(() => l.MaxTemp.Value = current);
                return;
            }
            if (Math.Abs(value - current) < 0.01) return;

            double factory = l.Channel.IsBed ? StationModel.DefaultMaxTemperature : State.Settings.Station.MaxTemperature;
            // With a single PC410 the bed limit is only ReflowLink's own cut-off: no controller setpoint limit applies to it.
            if (value > factory && value > current && !(l.Channel.IsBed && State.SingleBed)) {
                string hs = l.Channel.Device.ControllerLimits.High is double h
                    ? $"\n\nThis controller currently reports HS = {h:0.#} °C."
                    : "";
                string who = l.Channel.IsBed ? "A PC410" : $"The {State.Settings.Station.Name}'s controller";
                string message =
                    $"{who} ships with its setpoint limit (SPH) at {factory:0.#} °C.\n\n" +
                    $"Raising the limit in ReflowLink doesn't change the {l.Channel.Name} controller. Unless you also raise its own " +
                    "setpoint limit (HS), it will reject targets above it, and ReflowLink will refuse to write or start those profiles." + hs;
                l.Committing = true; // the dialog takes focus, which would commit again
                bool raise = DarkDialog.Confirm(FindForm(), $"Raise the {l.Channel.Name} limit to {value:0.#} °C?", message, "Raise limit", "Cancel", danger: true);
                l.Committing = false;
                if (!raise) {
                    Display(() => l.MaxTemp.Value = current);
                    return;
                }
            }
            // The other pages read the limit when they're shown.
            SetMax(l, value);
            Changed();
            ShowControllerLimit(l);
        }

        /// <summary>Shows the controller's setpoint limits and warns when ReflowLink's limit is above HS.</summary>
        private void ShowControllerLimit(LimitFields l) {
            var device = l.Channel.Device;
            var limits = device.ControllerLimits;
            l.ControllerLimit.Text = l.Channel.IsBed && State.SingleBed ? "None: ReflowLink switches the bed off above the maximum temperature."
                : !device.IsConnected ? "Read from the controller when you connect."
                : limits.High is double high ? $"HS {high:0.#} °C{(limits.Low is double low ? $", LS {low:0.#} °C" : "")} (read from the controller)"
                : "Not reported by this controller.";
            l.Warning.Text = device.IsConnected && limits.High is double hs && GetMax(l) > hs + 0.05
                ? $"ReflowLink's limit is above the controller's HS: targets above {hs:0.#} °C will be refused."
                : "";
        }

        // ==================================================================== logging

        private LayoutPanel BuildLogging() {
            var s = State.Settings;
            var recording = new Section("Recording", "Which runs are written to a CSV file");
            recording.AddRow("Auto-record", Toggle("Record every run automatically", s.AutoRecordRuns, v => s.AutoRecordRuns = v));
            recording.AddRow("Keep recording after run", Num(0, 3600, 10, s.RecordAfterRunSeconds, "s", v => s.RecordAfterRunSeconds = v),
                "Captures the cool-down after the program ends.");

            // As wide as there's room for: it's a path.
            var folder = new ModernTextBox { Width = Theme.S(2000), ReadOnly = true, Text = s.EffectiveLogFolder };
            var browse = new ModernButton("Browse…");
            browse.Click += (o, e) => {
                using var d = new FolderBrowserDialog { SelectedPath = s.EffectiveLogFolder, Description = "Folder for CSV recordings" };
                if (d.ShowDialog(this) != DialogResult.OK) return;
                s.LogFolder = folder.Text = d.SelectedPath;
                Changed();
            };
            var open = new ModernButton("Open folder", Glyph.Folder);
            open.Click += (o, e) => DashboardPage.OpenFolder(s.EffectiveLogFolder);
            var files = new Section("CSV files", "Timestamp, temperatures, setpoints, output and state, in a file for each run");
            files.AddRow("Log folder", folder);
            files.Add(new FormRow("", new Row(browse, open)), -6);
            files.AddRow("CSV format", DropDown(220, ["Standard (commas, points)", "This PC's format (for Excel)"], s.CsvLocalFormat ? 1 : 0, i => { s.CsvLocalFormat = i == 1; Changed(); }),
                "This PC's format uses its list separator and decimal mark, so Excel opens the file in columns where the decimal mark is a comma.");
            return SideBySide(recording, files);
        }

        // ==================================================================== about

        private LayoutPanel BuildAbout() {
            var about = new Stack(12) { BackColor = Theme.Surface, Padding = Theme.Pad(18) };
            about.Add(new Brand());
            about.Add(new ThemedLabel("Control software for reflow and BGA rework stations with the ALTEC PC410 temperature controller "
                + "(AL808 / PC900 serial protocol): ACHI IR6500, IR6000, IR-PRO-SC and other PC410 stations.", Theme.Body, Theme.TextDim), 4);
            about.Add(new ThemedLabel("The station heats to soldering temperatures: never leave a running program unattended."));

            var updates = new Section("Updates", "New releases of ReflowLink on GitHub", 10);
            updates.Natural(Toggle("Check for updates at start-up", State.Settings.CheckForUpdates, v => State.Settings.CheckForUpdates = v), 4);
            updates.Add(new ThemedLabel("At most once a day. Only GitHub's public release information is read; nothing is downloaded or installed.", Theme.Small, Theme.TextFaint));
            var check = updates.Natural(new ModernButton("Check for updates", Glyph.Download), 4);
            check.Click += async (o, e) => await State.Updates.CheckNowAsync();

            var support = new Section("Support", "For a question or a bug report", 10);
            support.Add(new ThemedLabel("The diagnostics hold the version, setup, connection state and recent events, to paste into a support request. "
                + "The event log folder also has the crash reports.", Theme.Small, Theme.TextFaint), 4);
            var copy = new ModernButton("Copy diagnostics", Glyph.Copy);
            copy.Click += (o, e) => CopyDiagnostics();
            var events = new ModernButton("Event log", Glyph.Folder);
            events.Click += (o, e) => DashboardPage.OpenFolder(AppLog.Folder);
            support.Add(new Row(copy, events), 4);

            var right = new Stack(12);
            right.Add(updates);
            right.Add(support);
            return SideBySide(about, right);
        }

        /// <summary>Logo, version and copyright.</summary>
        [System.ComponentModel.DesignerCategory("Code")]
        private sealed class Brand : ThemedControl {
            public Brand() => Height = Theme.S(56);

            protected override void OnPaint(PaintEventArgs e) {
                var g = e.Graphics;
                Theme.HighQuality(g);
                LogoPainter.Draw(g, new RectangleF(0, 0, Height, Height));
                var v = UpdateChecker.Current;
                int x = Height + Theme.S(16), w = Width - x, y = (Height - Theme.Heading.Height - Theme.Small.Height * 2) / 2;
                TextRenderer.DrawText(g, "ReflowLink", Theme.Heading, new Rectangle(x, y, w, Theme.Heading.Height), Theme.Text, Theme.LeftMiddle);
                y += Theme.Heading.Height;
                TextRenderer.DrawText(g, $"Version {v}, .NET Framework 4.8", Theme.Small, new Rectangle(x, y, w, Theme.Small.Height), Theme.TextDim, Theme.LeftMiddle);
                TextRenderer.DrawText(g, "© 2026 Marius Sumutiu. All rights reserved.", Theme.Small, new Rectangle(x, y + Theme.Small.Height, w, Theme.Small.Height), Theme.TextDim, Theme.LeftMiddle);
            }
        }

        /// <summary>Copies what helps with a support request: version, setup, connections, limits and recent events.</summary>
        private void CopyDiagnostics() {
            var s = State.Settings;
            var sb = new StringBuilder();
            sb.AppendLine($"ReflowLink {Assembly.GetExecutingAssembly().GetName().Version}, Windows {Environment.OSVersion.Version}, .NET {Environment.Version}");
            sb.AppendLine($"Station: {s.Station.Name}; units: ramp {s.Units.Ramp}, hold {s.Units.Dwell}; limit {s.MaxTemperature:0.#} °C");
            sb.AppendLine($"Bed heat: {State.BedMode}; bed limit {s.Bed.MaxTemperature:0.#} °C; IN2 readings: Top IR {s.ReadIn2}, Bed {s.Bed.ReadIn2}");
            if (State.SingleBed) {
                var w = s.Bed.Switching;
                sb.AppendLine($"Bed switching: band {w.ProportionalBand:0.#} °C, integral {w.IntegralSeconds:0} s, cycle {w.CycleSeconds:0} s, offset {w.TemperatureOffset:+0.0;-0.0;0} °C, A2 writes {w.TotalWrites}");
            }
            foreach (var ch in new[] { State.Ir, State.BedChannel }) {
                var d = ch.Device;
                IConnectionSettings cs = ch.IsBed ? s.Bed : s;
                string link = d.IsConnected ? $"{d.State}, {d.LinkName}, address {d.Address:00}" : "not connected";
                string limits = d.ControllerLimits.Known ? $", HS {d.ControllerLimits.High?.ToString("0.#") ?? "?"} / LS {d.ControllerLimits.Low?.ToString("0.#") ?? "?"}" : "";
                sb.AppendLine($"{ch.Name}: {link}{limits}; settings: {(cs.UseSimulator ? "simulator" : cs.PortName)}, {cs.BaudRate} baud, address {cs.Address:00}, "
                    + $"timeout {cs.ResponseTimeoutMs} ms, retries {cs.Retries}, poll {cs.PollIntervalMs} ms");
                if (!string.IsNullOrEmpty(d.LastError)) sb.AppendLine($"  last error: {d.LastError}");
            }
            sb.AppendLine($"Blocked patterns: {(s.BlockedPatterns.Count == 0 ? "none" : string.Join(", ", s.BlockedPatterns))}; segments paired: {s.SegmentsPaired}");
            sb.AppendLine();
            sb.AppendLine("Recent events:");
            sb.AppendLine(AppLog.Tail(80));
            try {
                Clipboard.SetText(sb.ToString());
                State.SetStatus("Diagnostics copied to the clipboard", StatusKind.Success);
            } catch (Exception ex) {
                DarkDialog.Error(FindForm(), "Couldn't copy", ex.Message);
            }
        }

        // ==================================================================== helpers

        private static Columns SideBySide(Control left, Control right) {
            var c = new Columns(12, 380, 1, 1);
            c.Controls.AddRange([left, right]);
            return c;
        }

        private void Changed() => State.Settings.Save();

        /// <summary>Shows values in the fields without applying them as changes.</summary>
        private void Display(Action show) {
            bool was = _loading;
            _loading = true;
            show();
            _loading = was;
        }

        private ModernDropDown DropDown(int width, IEnumerable<string> items, int index, Action<int> apply) {
            var d = new ModernDropDown { Width = Theme.S(width) };
            d.SetItems(items, index);
            d.SelectedIndexChanged += (o, e) => { if (!_loading && d.SelectedIndex >= 0) apply(d.SelectedIndex); };
            return d;
        }

        /// <summary>A whole number. Applied when it's complete (Enter, or leaving the field), never halfway through typing.</summary>
        private NumberBox Num(int min, int max, int step, int value, string suffix, Action<int> apply) {
            var n = new NumberBox(min, max, 0, step) { Suffix = suffix, Width = Theme.S(130), Value = value };
            n.ApplyOnCommit(v => {
                apply((int)Math.Round(v));
                Changed();
            });
            return n;
        }

        private ToggleSwitch Toggle(string text, bool value, Action<bool> apply) {
            var t = new ToggleSwitch(text) { Checked = value };
            t.CheckedChanged += (o, e) => {
                if (_loading) return;
                apply(t.Checked);
                Changed();
            };
            return t;
        }
    }
}
