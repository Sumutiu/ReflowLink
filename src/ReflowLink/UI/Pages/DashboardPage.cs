// ReflowLink
// Copyright (c) 2026 Marius Sumutiu. All rights reserved.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using ReflowLink.Model;
using ReflowLink.Protocol;
using ReflowLink.Services;
using ReflowLink.UI.Controls;

namespace ReflowLink.UI.Pages {
    [System.ComponentModel.DesignerCategory("Code")]
    public sealed class DashboardPage : PageBase {
        // Informative second inputs: in colours that no heater uses.
        private static readonly Color IrIn2Color = Theme.Blue;
        private static readonly Color BedIn2Color = Theme.Purple;

        private readonly FaceplateBand _band;
        private readonly HeaterPlate _ir, _bed;
        private readonly Faceplate _program;
        private readonly Faceplate.Line _irIn2Line, _bedIn2Line, _bedOut2Line, _stepLine, _leftLine, _plannedLine;
        private readonly ChartView _chart;
        private readonly ChartSeries _pv, _sp, _op, _plan, _bedPv, _bedSp, _bedOp, _bedPlan, _irIn2, _bedIn2;
        private readonly ModernDropDown _window, _slot;
        private readonly ModernButton _run, _hold, _stop;
        private readonly ToggleSwitch _record;
        private readonly CardHeader _chartHeader;

        private DateTime _sessionStart = DateTime.Now;
        // The run on the chart (chart seconds): kept after it has ended, until the next one or Clear.
        private double? _runStart, _runEnd;
        private PlannedCurve _runPlan, _runBedPlan;
        // How far the run is behind its plan (waits, holdback), and when each step reached so far really started.
        private double _delay;
        // Readings in a row that show an earlier step than the current one.
        private int _stepsBack;
        // The steps on the chart are the bed's: only its program runs on, or only it answers.
        private bool _stepsOfBed;
        // Keeps the time going while no readings come in.
        private readonly Timer _silentClock = new() { Interval = 1000 };
        private readonly List<double> _stepStarts = [];
        private int? _runPattern;
        private ProgramState _state = ProgramState.Unknown, _bedState = ProgramState.Unknown;
        private CsvRecorder _recorder;
        private bool _autoRecording, _settingToggle, _userStopped, _wasActive;
        private DateTime? _autoStopAt;
        private double _lastX;
        // Why ReflowLink stopped the run itself (a controller or the bed reading lost); null for a normal end or Stop.
        private string _abortReason;
        private const string IrNotAnswering = "the Top IR controller stopped answering";
        // Why the saved waits of the running pattern aren't used (as short as it has to be on the plate); null when they are.
        private string _waitsOff;
        // Shaded on the chart while Wait for Bed / Wait for IR holds a heater. The last band of each kind is kept, so waits
        // that follow each other closely (hold, resume, hold again) show as one band.
        private ChartBand _irWaitBand, _bedWaitBand;
        // The run holds a constant temperature until Stop (its pattern has 8 holds, about 22 hours in all).
        private bool _runConstant;
        private bool _irWaiting, _bedWaiting;
        /// <summary>Waits less than this apart (chart seconds) are drawn as one band.</summary>
        private const double WaitBandGap = 30;
        /// <summary>How long "Current run" keeps following the readings after the run has ended (the cooling; chart seconds).</summary>
        private const double AfterRun = 300;

        /// <summary>Raised when a program starts or ends (either controller running counts).</summary>
        public event Action<bool> ActiveChanged;

        private static readonly string[] WindowNames = ["Current run", "Last 2 min", "Last 5 min", "Last 15 min", "Whole session"];
        private static readonly double[] WindowSeconds = [0, 120, 300, 900, 0];

        public DashboardPage(AppState state) : base(state, "Dashboard") {
            // ---------------------------------------------------------------- program control, in the page header
            _slot = new ModernDropDown { Width = Theme.S(250) };
            _slot.SetItems(State.SlotLabels(), State.Settings.LastSlot);
            _slot.SelectedIndexChanged += (s, e) => { State.Settings.LastSlot = _slot.SelectedIndex; UpdateProgramInfo(); };
            _run = new ModernButton("Start program", Glyph.Play, ButtonKind.Primary);
            _run.Click += async (s, e) => await StartProgram();
            _hold = new ModernButton("Hold", Glyph.Pause);
            _hold.Click += async (s, e) => await HoldOrResume();
            _stop = new ModernButton("Stop", Glyph.Stop, ButtonKind.DangerQuiet);
            _stop.Click += async (s, e) => await StopProgram();
            AddHeaderTools(_slot, _run, _hold, _stop);

            // ---------------------------------------------------------------- read-outs
            var tip = Theme.CreateToolTip();
            _ir = new HeaterPlate("Top IR", Theme.SeriesPv, "Output", tip);
            _ir.Plate.GlowKey = true;
            _irIn2Line = _ir.Plate.Add("IN2");
            _bed = new HeaterPlate("Bed Heat", Theme.Bed, "Output", tip);
            _bedIn2Line = _bed.Plate.Add("IN2");
            _bedOut2Line = _bed.Plate.Add("OUT2");
            _program = new Faceplate("Program", "elapsed", Color.Empty);
            _stepLine = _program.Add("Step");
            _leftLine = _program.Add("Time left");
            _plannedLine = _program.Add("Planned");
            _band = new FaceplateBand(_ir.Plate, _bed.Plate, _program) { Dock = DockStyle.Top, Height = Faceplate.PlateHeight };

            // ---------------------------------------------------------------- chart
            _pv = new ChartSeries { Color = Theme.SeriesPv, Width = 2.4f, Glow = true };
            _sp = new ChartSeries { Color = Theme.SeriesSp, Width = 1.3f };
            _op = new ChartSeries { Color = Theme.SeriesOp, Width = 1.1f, FillArea = true, Secondary = true, Unit = "%", Format = "0" };
            _plan = new ChartSeries { Color = Theme.SeriesPlan, Width = 1.3f, Dashed = true };
            _bedPv = new ChartSeries { Color = Theme.Bed, Width = 2.2f };
            _bedSp = new ChartSeries { Name = "Bed setpoint", Color = Theme.SeriesBedSp, Width = 1.2f };
            _bedOp = new ChartSeries { Color = Theme.SeriesBedOp, Width = 1.1f, Secondary = true, Unit = "%", Format = "0" };
            _bedPlan = new ChartSeries { Name = "Planned bed", Color = Theme.WithAlpha(Theme.Bed, 130), Width = 1.2f, Dashed = true, ShowInLegend = false };
            // Informative second inputs: shown, never used for control.
            _irIn2 = new ChartSeries { Name = "IN2 (Top IR)", Color = IrIn2Color, Width = 1.5f };
            _bedIn2 = new ChartSeries { Name = "IN2 (Bed Heat)", Color = BedIn2Color, Width = 1.5f };
            _chart = new ChartView { Dock = DockStyle.Fill };
            // Drawn first to last; the legend lists them last to first (IR before bed).
            _chart.Series.AddRange([_bedOp, _op, _bedPlan, _plan, _bedSp, _sp, _bedIn2, _irIn2, _bedPv, _pv]);

            _record = new ToggleSwitch("Record to CSV");
            _record.CheckedChanged += (s, e) => { if (!_settingToggle) { if (_record.Checked) StartRecording(false); else StopRecording(); } };
            var logs = new ModernButton("", Glyph.Folder, ButtonKind.Ghost);
            logs.Click += (s, e) => OpenFolder(State.Settings.EffectiveLogFolder);
            _window = new ModernDropDown { Width = Theme.S(136) };
            _window.SetItems(WindowNames, 2);
            _window.SelectedIndexChanged += (s, e) => UpdateWindow();
            var export = new ModernButton("", Glyph.Image);
            export.Click += (s, e) => ExportPng();
            var clear = new ModernButton("", Glyph.Trash);
            clear.Click += (s, e) => ClearChart(true);

            _chartHeader = new CardHeader("Temperature", RecordingOff) { Height = Theme.S(48) };
            _record.Margin = Theme.Pad(0, 3, 4, 0);
            clear.Margin = Padding.Empty;
            logs.Margin = Theme.Pad(0, 0, 16, 0);
            _window.Margin = export.Margin = Theme.Pad(0, 0, 8, 0);
            _chartHeader.Tools.Controls.AddRange([_record, logs, _window, export, clear]);
            var chartCard = new CardPanel { Dock = DockStyle.Fill, Padding = Theme.Pad(18, 14, 18, 14) };
            chartCard.Controls.Add(_chart);
            chartCard.Controls.Add(_chartHeader);

            tip.SetToolTip(_run, "Start the selected pattern (F5)");
            tip.SetToolTip(_hold, "Hold or resume the program (F6)");
            tip.SetToolTip(_stop, "Stop the program (F12, from any page)");
            tip.SetToolTip(logs, "Open the folder with the recordings");
            tip.SetToolTip(export, "Export the chart as PNG");
            tip.SetToolTip(clear, "Clear the chart");

            Controls.Add(chartCard);
            Controls.Add(new Panel { Dock = DockStyle.Top, Height = Theme.S(12), BackColor = Theme.Window });
            Controls.Add(_band);

            // ---------------------------------------------------------------- events
            State.Device.TelemetryReceived += OnTelemetry;
            State.Device.StateChanged += (s, e) => OnLinkChanged();
            State.Device.ProgramStateChanged += OnProgramStateChanged;
            State.Bed.TelemetryReceived += t => { if (Dual) OnBedTelemetry(t); };
            State.BedSwitch.TelemetryReady += t => { if (State.SingleBed) OnBedTelemetry(t); };
            State.BedSwitch.Changed += () => { if (State.SingleBed) { ShowOut2(); UpdateProgramInfo(); } };
            State.BedSwitch.SensorLost += async () => await OnBedSensorLost();
            State.Bed.StateChanged += (s, e) => OnBedLinkChanged();
            State.Bed.ProgramStateChanged += OnBedProgramStateChanged;
            State.BedEnabledChanged += ApplyBedMode;
            State.Sync.Changed += () => { UpdateWaitBands(); UpdateProgramInfo(); UpdateButtons(); };
            State.Sync.CommandFailed += msg => State.SetStatus(msg, StatusKind.Error);
            State.Sync.BedLost += async irRuns => await OnBedLost(irRuns);
            State.Sync.WaitTimeout += async msg => await OnWaitTimeout(msg);
            State.Sync.IrLost += async () => await OnIrLost();
            State.SlotProfilesChanged += () => { _slot.SetItems(State.SlotLabels(), _slot.SelectedIndex); UpdateProgramInfo(); };
            State.PatternPrepared += slot => { if (!IsProgramActive) _slot.SelectedIndex = slot; };
            _silentClock.Tick += (s, e) => UpdateProgramInfo();
            State.BusyChanged += UpdateButtons;
            foreach (var channel in new[] { State.Ir, State.BedChannel }) channel.AutoTuneChanged += () => { UpdateProgramInfo(); UpdateButtons(); };
            ApplyBedMode();
            OnLinkChanged();
            UpdateWindow();
        }

        public override void OnShown() {
            // The text follows the recording setting, which can change on the Settings page.
            if (_recorder == null && !_saved) SetRecordInfo(RecordingOff, false);
        }

        /// <summary>A bed heater is shown (second PC410 or single PC410).</summary>
        private bool Bed => State.BedEnabled;

        /// <summary>The bed is a second PC410 with a program of its own.</summary>
        private bool Dual => State.DualBed;

        /// <summary>Faceplate of a heater with the values that every heater has.</summary>
        private sealed class HeaterPlate {
            private readonly Faceplate.Line _setpoint, _deviation, _rate;
            private readonly ToolTip _tip;
            private int? _statusWord;

            public HeaterPlate(string name, Color key, string output, ToolTip tip) {
                Plate = new Faceplate(name, "°C", key);
                _tip = tip;
                Output = output;
                _setpoint = Plate.Add("Setpoint");
                _deviation = Plate.Add("Deviation");
                _rate = Plate.Add("Rate");
            }

            public Faceplate Plate { get; }
            /// <summary>What the bar shows: the heater output, or the demand of a bed that ReflowLink regulates.</summary>
            public string Output { get; set; }

            public void Show(Telemetry t, ProgramState state, double? rate) {
                Plate.Value = Format(t.Pv, "0.0");
                Plate.ValueColor = t.Pv is double pv ? Theme.Glow(pv) : Theme.TextDisabled;
                Plate.Bar = t.Op / 100.0;
                Plate.BarText = $"{Output} {Format(t.Op, "0")}{(t.Op.HasValue ? " %" : "")}";
                _setpoint.Value = Format(t.Sp, "0.0", " °C");
                // Without a program the setpoint is just the last one: how far away it is means nothing.
                _deviation.Value = state == ProgramState.Idle ? "—" : Format(t.Pv - t.Sp, "+0.0;−0.0;0.0", " °C");
                _rate.Value = Format(rate, "+0.00;−0.00;0.00", " °C/s");
                ShowStatusWord(t.StatusWord ?? _statusWord);
            }

            private void ShowStatusWord(int? sw) {
                if (sw == _statusWord) return;
                _statusWord = sw;
                _tip.SetToolTip(Plate, sw is int word ? $"Status word (SW) {Pc410Protocol.FormatHexWord(word)}" : null);
            }

            /// <summary>No readings: nothing on the plate may look like a current value.</summary>
            public void Clear() {
                Plate.Value = _setpoint.Value = _deviation.Value = _rate.Value = "—";
                Plate.ValueColor = Theme.TextDisabled;
                Plate.Bar = null;
                Plate.BarText = "";
                ShowStatusWord(null);
            }
        }

        private static string Format(double? value, string format, string unit = "") =>
            value is double v ? v.ToString(format, CultureInfo.InvariantCulture) + unit : "—";

        /// <summary>Shows or hides everything about the bed heat controller.</summary>
        private void ApplyBedMode() {
            bool bed = Bed, single = State.SingleBed, irIn2 = State.IrIn2Shown, bedIn2 = State.BedIn2Shown;
            foreach (var s in new[] { _bedPv, _bedSp, _bedOp, _bedPlan }) s.Visible = bed;
            _pv.Name = bed ? "IR temperature" : "Temperature";
            _sp.Name = bed ? "IR setpoint" : "Setpoint";
            _op.Name = bed ? "IR output" : "Output";
            _plan.Name = bed ? "Planned IR" : "Planned";
            // With a single PC410 the bed temperature is the Top IR controller's IN2; on a second PC410 it's its main input.
            _bedPv.Name = single ? "Bed temperature (IN2)" : "Bed temperature";
            _bedOp.Name = single ? "Bed demand" : "Bed output";
            _irIn2.Visible = irIn2;
            _bedIn2.Visible = bedIn2;
            if (!irIn2) _irIn2.Clear();
            if (!bedIn2) _bedIn2.Clear();
            _irIn2Line.Shown = irIn2;
            _bedIn2Line.Shown = bedIn2;
            _bedOut2Line.Shown = single;
            _bed.Output = single ? "Demand" : "Output";
            _band.Show(_bed.Plate, bed);
            if (!bed) _bedState = ProgramState.Unknown;
            OnBedLinkChanged();
            _chart.Invalidate();
        }

        // ==================================================================== link / telemetry

        private LinkStatus _lastLink = LinkStatus.Disconnected, _lastBedLink = LinkStatus.Disconnected;

        private void OnLinkChanged() {
            var ls = State.Device.State;
            if (ls == LinkStatus.Connected && (_lastLink == LinkStatus.Disconnected || _lastLink == LinkStatus.Connecting)) {
                ClearChart();
                if (State.Device.ActivePattern.HasValue) _slot.SelectedIndex = State.Device.ActivePattern.Value;
            }
            if (ls == LinkStatus.Disconnected) {
                _state = ProgramState.Unknown;
                _ir.Clear();
                _irIn2Line.Value = "—";
                if (_recorder != null) StopRecording();
                OnCombinedStateChanged(left: true);
            } else if (ls == LinkStatus.NoResponse) {
                if (_lastLink != ls) State.SetStatus("Top IR: " + State.Device.LastError, StatusKind.Error);
            } else if (ls == LinkStatus.Connected && _lastLink == LinkStatus.NoResponse) {
                if (_abortReason == IrNotAnswering) _abortReason = null; // the program carried on meanwhile
                State.SetStatus("The Top IR controller is answering again", StatusKind.Success);
            }
            _lastLink = ls;
            // The last reading stays on the plate, but not as if it were current. The curves have a gap until the next one.
            _ir.Plate.Stale = _silentClock.Enabled = ls == LinkStatus.NoResponse;
            if (ls != LinkStatus.Connected) {
                foreach (var s in new[] { _pv, _sp, _op, _irIn2 }) s.Interrupt();
            }
            _chart.EmptyText = ls == LinkStatus.Disconnected ? "Connect the Top IR controller to see its readings here" : "Waiting for the first reading…";
            _chart.Invalidate();
            // A single PC410's bed is read over the same link.
            if (State.SingleBed) OnBedLinkChanged();
            UpdateProgramInfo();
            UpdateButtons();
        }

        private void OnBedLinkChanged() {
            // A single PC410's bed is read over the Top IR link.
            var ls = Dual ? State.Bed.State : State.Device.State;
            if (ls == LinkStatus.Disconnected || !Bed) {
                _bedState = ProgramState.Unknown;
                _bed.Clear();
                _bedIn2Line.Value = _bedOut2Line.Value = "—";
                OnCombinedStateChanged(left: true);
            }
            _bed.Plate.Stale = ls == LinkStatus.NoResponse;
            if (ls != LinkStatus.Connected) {
                foreach (var s in new[] { _bedPv, _bedSp, _bedOp, _bedIn2 }) s.Interrupt();
            }
            if (Dual && ls != _lastBedLink) {
                if (ls == LinkStatus.NoResponse) State.SetStatus("Bed Heat: " + State.Bed.LastError, StatusKind.Error);
                else if (ls == LinkStatus.Connected && _lastBedLink == LinkStatus.NoResponse)
                    State.SetStatus("The Bed Heat controller is answering again", StatusKind.Success);
            }
            _lastBedLink = Dual ? ls : LinkStatus.Disconnected;
            UpdateProgramInfo();
            UpdateButtons();
        }

        /// <summary>
        /// Chart time of a reading: one time base for both controllers, so their curves line up even when two simulators
        /// run at different speeds (the Top IR's speed counts while it's connected).
        /// </summary>
        private double X(DateTime time) {
            double scale = State.Device.IsConnected ? State.Device.TimeScale : Dual && State.Bed.IsConnected ? State.Bed.TimeScale : 1;
            return (time - _sessionStart).TotalSeconds * scale;
        }

        private void OnTelemetry(Telemetry t) {
            double x = X(t.Time);
            // On hold the program stands still, and everything after it comes that much later.
            if (t.State == ProgramState.Hold && !State.Sync.IrHeldForBed && _runEnd == null) _delay += Math.Max(0, x - _lastX);
            _lastX = x;
            Plot(_pv, x, t.Pv);
            Plot(_sp, x, t.Sp);
            Plot(_op, x, t.Op);
            if (State.IrIn2Shown) {
                Plot(_irIn2, x, t.Pv2);
                _irIn2Line.Value = Format(t.Pv2, "0.0", " °C");
            }
            if (t.State != ProgramState.Unknown) _state = t.State;
            _ir.Show(t, _state, Rate(_pv, 10));

            if (IsActive(_state)) TrackSteps(t.Segment, x, bed: false);
            UpdateProgramInfo();
            UpdateWaitBands();
            Record(t);
            UpdateWindow();
            UpdateButtons();
        }

        private void ShowOut2() {
            var out2 = State.Device.IsConnected ? State.BedSwitch.Out2 : null;
            _bedOut2Line.Value = out2 switch { true => "On", false => "Off", _ => State.Device.IsConnected ? "Not known" : "—" };
            _bedOut2Line.Color = out2 == true ? Theme.Green : Theme.Text;
        }

        private void OnBedTelemetry(Telemetry t) {
            if (!Bed) return;
            double x = X(t.Time), before = _bedPv.Points.Count > 0 ? _bedPv.Points[_bedPv.Points.Count - 1].X : x;
            // With the Top IR offline the bed's readings move the chart on.
            if (!State.Device.IsConnected && x > _lastX) _lastX = x;
            UpdateWaitBands();
            Plot(_bedPv, x, t.Pv);
            Plot(_bedSp, x, t.Sp);
            Plot(_bedOp, x, t.Op);
            if (State.BedIn2Shown) {
                Plot(_bedIn2, x, t.Pv2);
                _bedIn2Line.Value = Format(t.Pv2, "0.0", " °C");
            }
            if (t.State != ProgramState.Unknown) _bedState = t.State;
            _bed.Show(t, _bedState, Rate(_bedPv, 10));
            if (State.SingleBed) ShowOut2();
            bool irAnswers = State.Device.State == LinkStatus.Connected;
            if (Dual && IsActive(_bedState) && !(irAnswers && IsActive(_state))) {
                // On hold everything comes later, as with the Top IR.
                if (_stepsOfBed && t.State == ProgramState.Hold && !State.Sync.BedHeldForIr) _delay += Math.Max(0, x - before);
                TrackSteps(t.Segment, Math.Max(x, _lastX), bed: true);
            }
            // The Top IR's next reading shows the rest; without one, the bed's do.
            if (irAnswers) return;
            UpdateProgramInfo();
            UpdateWindow();
        }

        private static void Plot(ChartSeries series, double x, double? value) {
            if (value is not double y) return;
            series.Points.Add(new PointD(x, y));
            Trim(series);
        }

        private void Record(Telemetry t) {
            if (_recorder == null) return;
            try {
                var bedReading = Dual ? State.Bed.Last : State.SingleBed ? State.BedSwitch.Last : null;
                _recorder.Write(t, bedReading, State.Sync.WaitingText, State.SingleBed ? State.BedSwitch.Out2 : null);
            } catch (Exception ex) {
                State.SetStatus("Recording stopped: " + ex.Message, StatusKind.Error);
                StopRecording();
                return;
            }
            if (_autoStopAt.HasValue && DateTime.Now >= _autoStopAt.Value) StopRecording();
            else ShowRecording();
        }

        private static void Trim(ChartSeries series) {
            const int cap = 250000;
            // Drop the oldest tenth at once rather than one point per poll, which would move the whole list every time.
            if (series.Points.Count > cap) series.Points.RemoveRange(0, series.Points.Count - cap + cap / 10);
        }

        private static double? Rate(ChartSeries series, double seconds) {
            var pts = series.Points;
            if (pts.Count < 3) return null;
            var last = pts[pts.Count - 1];
            int i = pts.Count - 1;
            // Not across an interruption, which can have taken any time.
            double lost = series.Gaps.Count > 0 ? series.Gaps[series.Gaps.Count - 1] : double.NegativeInfinity;
            while (i > 0 && last.X - pts[i].X < seconds && pts[i - 1].X > lost) i--;
            var first = pts[i];
            if (last.X - first.X < 2) return null;
            return (last.Y - first.Y) / (last.X - first.X);
        }

        /// <summary>
        /// Shades the chart where Wait for Bed held the IR, or Wait for IR held the bed, so you can see afterwards where a run
        /// lost time. A band grows while the wait lasts and stays when it ends.
        /// </summary>
        private void UpdateWaitBands() {
            TrackWait(ref _irWaitBand, ref _irWaiting, State.Sync.IrWaiting, "IR waiting for bed", Theme.Yellow);
            TrackWait(ref _bedWaitBand, ref _bedWaiting, State.Sync.BedWaiting, "Bed waiting for IR", Theme.Bed);
        }

        private void TrackWait(ref ChartBand band, ref bool wasWaiting, bool waiting, string label, Color color) {
            if (waiting) {
                // A new wait shortly after the last one carries on the same band.
                if (band == null || (!wasWaiting && _lastX - band.XTo > WaitBandGap)) {
                    // Named in the legend and at the cursor, not on the chart: waits can come back many times in a run.
                    band = new ChartBand { XFrom = _lastX, XTo = _lastX, Label = label, Color = color, InLegend = true };
                    _chart.Bands.Add(band);
                }
                band.XTo = Math.Max(band.XTo, _lastX);
                _chart.Invalidate();
            }
            wasWaiting = waiting;
        }

        private void ClearWaitBands() {
            _chart.Bands.Clear();
            _irWaitBand = _bedWaitBand = null;
            _irWaiting = _bedWaiting = false;
        }

        /// <param name="channel">For a heater: its controller, whose auto-tune drives it without a program.</param>
        private static (string Text, Color Color) Describe(ProgramState state, ControllerChannel channel = null) => state switch {
            ProgramState.Running => ("Running", Theme.Green),
            ProgramState.Hold => ("On hold", Theme.Yellow),
            ProgramState.Idle when channel?.AutoTuneRunning == true => ("Auto-tune", Theme.Yellow),
            ProgramState.Idle => ("Idle", Theme.TextDim),
            _ => ("Unknown", Theme.TextFaint),
        };

        private static bool IsActive(ProgramState state) => state is ProgramState.Running or ProgramState.Hold;

        /// <summary>State of the whole program: either controller running counts as running.</summary>
        private ProgramState Combined() {
            if (!Dual || !State.Bed.IsConnected) return _state;
            if (_state == ProgramState.Running || _bedState == ProgramState.Running) return ProgramState.Running;
            if (_state == ProgramState.Hold || _bedState == ProgramState.Hold) return ProgramState.Hold;
            if (_state == ProgramState.Idle && _bedState == ProgramState.Idle) return ProgramState.Idle;
            return _state != ProgramState.Unknown ? _state : _bedState;
        }

        /// <summary>Steps of the running pattern; 0 when they aren't known.</summary>
        private int StepCount => _runConstant ? 0 : _runPlan?.StepStarts.Count ?? 0;

        /// <summary>Step a controller is in (some count ramp and dwell separately, see <see cref="SyncCoordinator.StepOf"/>).</summary>
        private int? StepOf(int? segment) => SyncCoordinator.StepOf(segment, StepCount, State.Sync.PairedSegments);

        /// <summary>Updates the states of the heaters, and everything on the Program plate.</summary>
        private void UpdateProgramInfo() {
            var combined = Combined();
            bool active = IsActive(combined);
            var irLink = State.Device.State;
            var bedLink = Dual ? State.Bed.State : irLink;
            int steps = StepCount;
            // Only from a controller that answers: by now it can be in another step. A single PC410's bed without a plan stays off.
            int? irStep = active && irLink == LinkStatus.Connected ? StepOf(State.Device.Last?.Segment) : null;
            int? bedStep = !active || !Bed || bedLink != LinkStatus.Connected ? null
                : Dual ? StepOf(State.Bed.Last?.Segment)
                : State.BedSwitch.Plan is not BedPlan plan ? null
                : plan.OwnProgram ? plan.Step : irStep;

            // The heaters
            var (text, color) = LinkText(irLink) ?? (_state == ProgramState.Hold && State.Sync.IrHeldForBed ? ("Waiting for bed", Theme.Yellow) : Describe(_state, State.Ir));
            _ir.Plate.SetStatus(WithStep(text, _state, _runConstant ? null : irStep, steps), color);
            if (Bed) {
                (text, color) = LinkText(bedLink) ?? (State.Sync.BedWaiting ? ("Waiting for IR", Theme.Yellow) : Dual ? Describe(_bedState, State.BedChannel) : DescribeSwitch());
                _bed.Plate.SetStatus(WithStep(text, Dual ? _bedState : _state, _runConstant ? null : bedStep, steps), color);
            }

            // The program as a whole
            bool offline = !State.Device.IsConnected && !(Dual && State.Bed.IsConnected);
            bool silent = irLink == LinkStatus.NoResponse || (Dual && bedLink == LinkStatus.NoResponse);
            string waiting = Bed ? State.Sync.WaitingText : "";
            (text, color) = offline ? ("Offline", Theme.TextFaint)
                : silent ? ("No response", Theme.Red)
                : State.Sync.HeldByUser ? (combined == ProgramState.Hold ? "On hold" : State.Sync.IrHeldByUser ? "IR on hold" : "Bed on hold", Theme.Yellow)
                : waiting.Length > 0 ? (waiting, Theme.Yellow)
                : Describe(combined);
            _program.SetStatus(text, color);

            // The time stands still after the run: it then shows how long it took. While the controller doesn't answer it runs
            // on by the clock, like the program (which stays on hold if it was).
            double now = active && irLink == LinkStatus.NoResponse ? Math.Max(_lastX, X(DateTime.Now)) : _lastX;
            double? elapsed = _runStart is double start ? (_runEnd ?? now) - start : null;
            double delay = _delay + (_state == ProgramState.Hold && !_stepsOfBed ? now - _lastX : 0);
            double total = PlannedTotal();
            _program.Value = offline && elapsed == null ? "—" : ProfileMath.FormatDuration(elapsed ?? 0);
            _program.ValueColor = active ? Theme.Text : Theme.TextFaint;
            _program.Bar = elapsed is double el && total > 0 && !_runConstant ? el / (total + delay) : null;
            _stepLine.Value = !active ? "—" : _runConstant ? "Constant" : StepText(irStep, bedStep, steps);
            _leftLine.Value = active && elapsed is double e && total > 0 && !_runConstant ? "~" + ProfileMath.FormatDuration(Math.Max(0, total + delay - e)) : "—";
            _plannedLine.Value = PlannedText(active);
            if (active && (State.Sync.StepUnknown || _waitsOff != null)) {
                _program.BarText = "Waits off: " + (_waitsOff ?? "no steps");
                _program.BarTextColor = Theme.Yellow;
            } else {
                int? pattern = active ? _runPattern ?? State.Device.ActivePattern : _slot.SelectedIndex;
                _program.BarText = offline ? "Connect in the sidebar" : PatternName(pattern);
                _program.BarTextColor = Theme.TextFaint;
            }
        }

        /// <summary>Name of the profile in a pattern, or else the pattern's number.</summary>
        private string PatternName(int? pattern) =>
            pattern is not (>= 0 and <= 9) ? "Pattern not known"
            : State.SlotProfiles[pattern.Value]?.Name is string name && !string.IsNullOrWhiteSpace(name) ? name : $"Pattern {pattern}";

        /// <summary>State of a link that has no readings; null while it has.</summary>
        private static (string Text, Color Color)? LinkText(LinkStatus link) => link switch {
            LinkStatus.Connected => null,
            LinkStatus.NoResponse => ("No response", Theme.Red),
            LinkStatus.Connecting => ("Connecting…", Theme.Yellow),
            _ => ("Offline", Theme.TextFaint),
        };

        private static string WithStep(string text, ProgramState state, int? step, int steps) =>
            state is ProgramState.Running or ProgramState.Hold && step is int s ? $"{text}, step {s}{(steps > 0 ? $" of {steps}" : "")}" : text;

        /// <summary>The step on the Program plate; the heaters can be in different ones.</summary>
        private static string StepText(int? ir, int? bed, int steps) {
            if ((ir ?? bed) is not int step) return "—";
            if (ir.HasValue && bed.HasValue && ir != bed) return $"IR {ir}, bed {bed}";
            return steps > 0 ? $"{step} of {steps}" : step.ToString();
        }

        /// <summary>Planned duration: of the run, or of the selected pattern while nothing runs. "—" when it isn't known.</summary>
        private string PlannedText(bool active) {
            if (active) return _runConstant ? "Until Stop" : PlannedTotal() is > 0 and var total ? ProfileMath.FormatDuration(total) : "—";
            int slot = _slot.SelectedIndex;
            if (slot < 0 || State.SlotProfiles[slot] is not ReflowProfile p) return "—";
            if (p.ConstantTemperature) return "Until Stop";
            double start = State.Settings.PreviewStartTemperature;
            if (!Bed) return ProfileMath.FormatDuration(ProfileMath.BuildPlannedCurve(p, start).TotalSeconds);
            var (ir, bed) = ProfileMath.BuildRunCurves(p, start, start, BedFollowsIr(slot));
            return ProfileMath.FormatDuration(Math.Max(ir.TotalSeconds, bed.TotalSeconds));
        }

        /// <summary>What the single PC410 bed control is doing.</summary>
        private (string Text, Color Color) DescribeSwitch() {
            var b = State.BedSwitch;
            if (b.Reason is "Heating" or "Regulating") return (b.Reason, Theme.Green);
            bool problem = _state is ProgramState.Running or ProgramState.Hold && b.Reason != "Stopped";
            return (b.Reason, problem ? Theme.Yellow : Theme.TextDim);
        }

        /// <summary>
        /// Follows the steps of the run: marks the current one, and moves those still to come when the program gets to one
        /// later than planned (a wait, holdback) or earlier. Time left counts with it.
        /// </summary>
        /// <param name="now">Chart time of the reading.</param>
        /// <param name="bed">It's the bed's step: only its program runs on, or only it answers.</param>
        private void TrackSteps(int? segment, double now, bool bed) {
            int steps = StepCount;
            var plan = bed ? _runBedPlan : _runPlan;
            if (steps == 0 || plan == null || _runStart is not double start || _runEnd.HasValue) return;
            bool other = bed != _stepsOfBed;
            if (StepOf(segment) is int step && step >= 1 && step <= steps && (step != _chart.CurrentStep || other)) {
                // One reading of an earlier step says nothing: SE can go back to the start just before the program ends.
                if (step < _chart.CurrentStep) {
                    if (++_stepsBack < 2) return;
                    _stepStarts.Clear();
                }
                _stepsBack = 0;
                _stepsOfBed = bed;
                double late = now - start - plan.StepStarts[step - 1];
                // Step 1 starts with the run, even though the first reading of it comes a little later. The other controller
                // can have been in its step for a while: it's as late as this one was, unless that can't be.
                _delay = other ? Math.Min(_delay, late) : step == 1 ? 0 : late;
                // A step that was missed (shorter than the time between two readings) started at the latest now.
                for (int i = _stepStarts.Count; i < step; i++) _stepStarts.Add(Math.Min(now, start + plan.StepStarts[i] + _delay));
                _chart.CurrentStep = step;
            }
            if (bed != _stepsOfBed) return;
            // Still in a step that should be over by now: it's held up.
            if (_chart.CurrentStep is >= 1 and var current)
                _delay = Math.Max(_delay, now - start - (current < steps ? plan.StepStarts[current] : plan.TotalSeconds));
            ShowSteps(steps, start + plan.TotalSeconds + _delay);
        }

        /// <summary>Puts the steps on the chart: where they started, or are expected to.</summary>
        private void ShowSteps(int steps, double end) {
            var plan = _stepsOfBed ? _runBedPlan : _runPlan;
            double From(int i) => i < _stepStarts.Count ? _stepStarts[i] : _runStart.Value + plan.StepStarts[i] + _delay;
            _chart.Steps.Clear();
            for (int i = 0; i < steps; i++) _chart.Steps.Add(new ChartStep(From(i), i + 1 < steps ? From(i + 1) : end));
        }

        /// <summary>Planned duration of the run, ignoring waits (the longer of the two controllers).</summary>
        private double PlannedTotal() {
            double ir = _runPlan?.TotalSeconds ?? 0;
            double bed = Bed ? _runBedPlan?.TotalSeconds ?? 0 : 0;
            return Math.Max(ir, bed);
        }

        private void OnProgramStateChanged(ProgramState prev, ProgramState now) {
            if (IsActive(now) && !IsActive(prev)) {
                // Without a state before it, the run was already going on when the controller was connected, unless it was
                // started here (right after connecting, before the first complete reading).
                StartRun(now, joined: prev == ProgramState.Unknown && !State.Sync.CheckedRun);
            } else if (now == ProgramState.Idle && IsActive(prev)) {
                bool bedStillRunning = Dual && State.Bed.IsConnected && IsActive(_bedState) && !_userStopped;
                _chart.Markers.Add(new ChartMarker { X = _lastX, Label = bedStillRunning ? "IR end" : "End" });
                if (bedStillRunning && _abortReason == null) State.SetStatus("Top IR program finished; bed still running", StatusKind.Success);
            }
            OnCombinedStateChanged();
            UpdateProgramInfo();
            UpdateButtons();
        }

        private void OnBedProgramStateChanged(ProgramState prev, ProgramState now) {
            _bedState = now;
            if (Dual && IsActive(now) && !IsActive(prev) && !IsActive(_state)) {
                // The bed alone, from its front panel: a run of its own, not the rest of the last one. (Started on both, the
                // Top IR's next reading starts the run again.)
                ForgetRun();
                _runStart = _lastX;
            }
            OnCombinedStateChanged();
            UpdateProgramInfo();
            UpdateButtons();
        }

        /// <summary>The Top IR program runs, started here or on the front panel.</summary>
        /// <param name="joined">It was already going on when the controller was connected.</param>
        private void StartRun(ProgramState now, bool joined) {
            _userStopped = false;
            _abortReason = null;
            ForgetRun();
            _runStart = _lastX;
            _runPattern = State.Device.ActivePattern;
            // Started on the front panel, it can be another one than the one selected here.
            if (_runPattern is >= 0 and <= 9 and var running) _slot.SelectedIndex = running;
            var prof = _runPattern.HasValue ? State.SlotProfiles[_runPattern.Value] : null;
            _runConstant = prof?.ConstantTemperature == true;
            if (_runPattern.HasValue && Bed) {
                // Started here or on the front panel: use the choices last written to this pattern, if they still fit. (Two
                // controllers can have been changed on their front panels; a single PC410's pattern is checked for its bed.)
                var sync = State.Settings.SyncFor(_runPattern.Value);
                bool fits = sync != null && prof != null && sync.Steps == prof.Steps.Count && (!Dual || !sync.HasTargets || sync.MatchesPair(prof));
                State.Sync.Sync = fits ? sync : null;
                // With a single PC410 the bed says itself why it's off.
                _waitsOff = !Dual || sync?.Any != true || fits ? null : prof == null ? "not read yet" : "changed";
            }
            if (prof != null && !joined) PlanRun(prof);
            else _chart.Markers.Add(new ChartMarker { X = _runStart.Value, Label = joined ? "Run in progress" : "Start" });
            _window.SelectedIndex = 0;

            // Every run gets its own file, also when the time after the last one is still being recorded.
            if (_autoRecording) StopRecording();
            if (State.Settings.AutoRecordRuns && _recorder == null) StartRecording(true);

            string pattern = $"pattern {_runPattern?.ToString() ?? "?"}";
            if (now == ProgramState.Hold && !State.Sync.IrHeldForBed)
                State.SetStatus($"The program is on hold ({pattern}): Resume lets it go on", StatusKind.Warning);
            else if (joined && State.SingleBed && State.BedSwitch.Plan == null)
                State.SetStatus($"Connected during a run ({pattern}): the bed stays off until the next one", StatusKind.Warning);
            else if (State.SingleBed && State.BedSwitch.Plan == null)
                State.SetStatus($"Program started ({pattern}), but the bed stays off: {State.BedSwitch.Reason}", StatusKind.Warning);
            else if (_waitsOff != null)
                State.SetStatus($"Program started ({pattern}) without its Wait for Bed / Wait for IR: "
                    + (prof == null ? "read the pattern on the Profiles page before the next run" : "the pattern was changed, write the profile again"), StatusKind.Warning);
            else
                State.SetStatus($"{(joined ? "Connected during a run" : "Program started")} ({pattern})", StatusKind.Success);
        }

        /// <summary>Draws the planned curves of a run that starts now.</summary>
        private void PlanRun(ReflowProfile prof) {
            double x = _runStart.Value;
            double start = Latest(_pv) ?? State.Settings.PreviewStartTemperature;
            if (Bed) {
                // Both heaters with their own ramps, lined up by Wait for Bed / Wait for IR.
                (_runPlan, _runBedPlan) = ProfileMath.BuildRunCurves(prof, start, Latest(_bedPv) ?? start, BedFollowsIr(_runPattern));
                foreach (var p in _runBedPlan.Points) _bedPlan.Points.Add(new PointD(x + p.Time, p.Temp));
            } else {
                _runPlan = ProfileMath.BuildPlannedCurve(prof, start);
            }
            foreach (var p in _runPlan.Points) _plan.Points.Add(new PointD(x + p.Time, p.Temp));
            if (_runConstant) _chart.Markers.Add(new ChartMarker { X = x, Label = $"Constant {Format(prof.ConstantTarget, "0.#")} °C" });
            else ShowSteps(StepCount, x + _runPlan.TotalSeconds);
        }

        private static double? Latest(ChartSeries series) => series.Points.Count > 0 ? series.Points[series.Points.Count - 1].Y : null;

        /// <summary>Takes the previous run off the chart (its readings stay).</summary>
        private void ForgetRun() {
            _runStart = _runEnd = null;
            _runPlan = _runBedPlan = null;
            _runPattern = null;
            _runConstant = false;
            _waitsOff = null;
            _delay = 0;
            _stepsBack = 0;
            _stepsOfBed = false;
            _stepStarts.Clear();
            _plan.Clear();
            _bedPlan.Clear();
            _chart.Markers.Clear();
            _chart.Steps.Clear();
            _chart.CurrentStep = 0;
            ClearWaitBands();
        }

        /// <summary>When neither controller runs any more: report the end, forget the run's waits and finish recording.</summary>
        /// <param name="left">
        /// A controller was disconnected (or isn't used any more). Without one that runs, that ends the run here, although its
        /// program may go on.
        /// </param>
        private void OnCombinedStateChanged(bool left = false) {
            var combined = Combined();
            if (IsActive(combined)) {
                if (!_wasActive) {
                    State.Sync.RunStarted();
                    ActiveChanged?.Invoke(true);
                }
                _wasActive = true;
                return;
            }
            if (!_wasActive || (!left && combined != ProgramState.Idle)) return;
            _wasActive = false;
            ActiveChanged?.Invoke(false);
            if (left) _chart.Markers.Add(new ChartMarker { X = _lastX, Label = "Disconnected" });
            else if (_abortReason != null) State.SetStatus("Program aborted: " + _abortReason, StatusKind.Error);
            else State.SetStatus((Dual && !State.Device.IsConnected ? "Bed Heat program " : "Program ") + (_userStopped ? "stopped" : "finished"), StatusKind.Success);
            _userStopped = false;
            _waitsOff = null;
            _abortReason = null;
            State.Sync.Reset();
            State.Sync.Sync = null;
            if (_autoRecording && _recorder != null)
                _autoStopAt = DateTime.Now.AddSeconds(State.Settings.RecordAfterRunSeconds);
            _runPattern = null;
            EndRun();
        }

        /// <summary>Freezes the run on the chart: its length, and the steps it got to.</summary>
        private void EndRun() {
            if (_runStart == null || _runEnd.HasValue) return;
            _runEnd = _lastX;
            if (_chart.Steps.Count == 0 || _stepStarts.Count == 0) return;
            ShowSteps(_stepStarts.Count, _lastX);
            _chart.CurrentStep = 0;
        }

        // ==================================================================== chart window

        private void UpdateWindow() {
            int w = _window.SelectedIndex;
            // While the Top IR doesn't answer, the bed's readings move the chart on.
            double now = _bedPv.Points.Count > 0 ? Math.Max(_lastX, _bedPv.Points[_bedPv.Points.Count - 1].X) : _lastX;
            _chart.XOrigin = 0;
            if (w == 0) {
                if (_runStart is double start) {
                    double end = _runPlan != null ? start + PlannedTotal() + _delay + 30 : now;
                    // A constant temperature runs until Stop: show the way up and the last minutes, not the 22-hour pattern.
                    if (_runConstant && _runPlan != null)
                        end = Math.Max(now, start + Math.Max(Reached(_runPlan), Reached(_runBedPlan))) + 300;
                    // After the run, follow the cooling for a while, but don't squeeze the run into a corner of the chart.
                    if (_runEnd is double ended) (now, end) = (Math.Min(now, ended + AfterRun), ended + 30);
                    _chart.XMin = Math.Max(0, start - 10);
                    _chart.XMax = Math.Max(now + 5, end);
                    _chart.XOrigin = start;
                    _chart.MinXSpan = 60;
                } else { _chart.XMin = Math.Max(0, now - 300); _chart.XMax = Math.Max(now, 300); _chart.MinXSpan = 300; }
            } else if (w is >= 1 and <= 3) {
                double span = WindowSeconds[w];
                _chart.XMin = Math.Max(0, now - span);
                _chart.XMax = Math.Max(now, span);
                _chart.MinXSpan = span;
            } else {
                _chart.XMin = 0;
                _chart.XMax = Math.Max(now, 60);
                _chart.MinXSpan = 60;
            }
            _chart.LimitLine = State.Settings.MaxTemperature;
            _chart.LimitLabel = $"Limit {State.Settings.MaxTemperature:0} °C";
            _chart.Invalidate();
        }

        /// <param name="ask">From the Clear button: during a run, ask first.</param>
        private void ClearChart(bool ask = false) {
            if (IsProgramActive) {
                // Keep the run's time base, planned curves and step markers; only the readings so far go.
                if (ask && !DarkDialog.Confirm(FindForm(), "Clear the chart during a run?",
                        "The readings so far are removed from the chart (a CSV recording isn't affected). The planned curves and step markers stay.",
                        "Clear", "Cancel"))
                    return;
                foreach (var s in new[] { _pv, _sp, _op, _bedPv, _bedSp, _bedOp, _irIn2, _bedIn2 }) s.Clear();
                UpdateWindow();
                return;
            }
            _sessionStart = DateTime.Now;
            _lastX = 0;
            foreach (var s in _chart.Series) s.Clear();
            ForgetRun();
            UpdateWindow();
            UpdateProgramInfo();
        }

        private void ExportPng() {
            using var d = new SaveFileDialog { Filter = "PNG image (*.png)|*.png", FileName = $"ReflowLink_{DateTime.Now:yyyy-MM-dd_HHmmss}.png" };
            if (d.ShowDialog(this) != DialogResult.OK) return;
            try {
                using (var bmp = _chart.Snapshot()) bmp.Save(d.FileName, ImageFormat.Png);
                State.SetStatus("Chart exported to " + d.FileName, StatusKind.Success);
            } catch (Exception ex) { DarkDialog.Error(FindForm(), "Cannot export chart", ex.Message); }
        }

        // ==================================================================== program control

        private void UpdateButtons() {
            bool conn = State.Device.IsConnected && (!Dual || State.Bed.IsConnected);
            bool any = State.Device.IsConnected || (Dual && State.Bed.IsConnected);
            bool busy = State.Busy;
            bool active = IsActive(Combined());
            _run.Enabled = conn && !busy && !active && !State.AutoTuneRunning; // an auto-tune drives the heater itself
            _slot.Enabled = !busy && !active;
            // Stop is never blocked by another operation: it cancels it and is sent as soon as the bus is free.
            _stop.Enabled = any;
            // Solid red while there's something to stop.
            _stop.Kind = active || State.AutoTuneRunning ? ButtonKind.Danger : ButtonKind.DangerQuiet;
            _hold.Enabled = any && !busy && active;
            // What the controllers say counts: a hold may have been refused, or made or ended on a front panel.
            bool resume = active && State.Sync.HeldByUser;
            if (_hold.Text != (resume ? "Resume" : "Hold")) {
                _hold.Text = resume ? "Resume" : "Hold";
                _hold.Glyph = resume ? Glyph.Play : Glyph.Pause;
            }
        }

        private async Task StartProgram() {
            int slot = _slot.SelectedIndex;
            if (slot < 0) return;
            if (State.IsSlotBlocked(slot)) {
                DarkDialog.Error(FindForm(), $"Pattern {slot} can't be started",
                    $"A controller rejected part of the last profile written to pattern {slot}. Write a valid profile to it on the Profiles page before starting it.");
                return;
            }
            // Read the pattern back and check it against ReflowLink's limits and the controllers' setpoint limits right
            // before starting, so a pattern changed elsewhere (front panel, other software) can't run out of range.
            double limit = State.Settings.MaxTemperature, bedLimit = State.Settings.Bed.MaxTemperature;
            bool both = Dual, single = State.SingleBed;
            var sync = Bed ? State.Settings.SyncFor(slot) : null;
            if (single && !CanStartSingleBed(slot, sync)) return;
            if (!ConfirmStartTemperatures(slot, sync)) return;
            State.Sync.Reset();
            State.Sync.Sync = null; // set once the pattern has been checked
            int stops = State.StopCount, bedStops = State.BedSwitch.Stops;
            var (ok, prof) = await State.RunPairAsync(both ? $"Starting pattern {slot} on both controllers" : $"Starting pattern {slot}", (ir, bed, progress, ct) => {
                var p = PatternPair.Check(ir, bed, slot, limit, bedLimit, progress, ct);
                // The bed targets kept by ReflowLink must belong to the profile the pattern holds now.
                if (single && !sync.Matches(p))
                    throw new ProfileRejectedException(slot, [$"Pattern {slot} was changed since ReflowLink saved its bed targets. Write the profile to it again."], false, false);
                // Two controllers keep the program themselves, but one changed elsewhere (front panel, a settings import
                // on the controller, other software) must not run under the name of the profile ReflowLink wrote there.
                if (both && sync?.HasTargets == true && !sync.MatchesPair(p))
                    throw new ProfileRejectedException(slot, [$"Pattern {slot} on the controllers no longer holds the profile ReflowLink wrote to it. Write the profile to it again."], false, false);
                ct.ThrowIfCancellationRequested(); // Stop pressed while checking: don't start
                PatternPair.Start(ir, bed, slot);
                return p;
            });
            // Stop pressed while starting: the stop has gone out after the start, so don't set this run up.
            if (!ok || State.StopCount != stops) return;
            State.Sync.CheckedRun = true;
            if (single) {
                State.BedSwitch.Begin(BedPlan.From(sync, State.Device.Last?.Pv ?? sync.IrTargets[0], State.BedSwitch.BedTemperature ?? sync.BedTargets[0]), bedStops);
                sync.ApplyTo(prof, true);
            }
            // A pattern changed elsewhere (front panel, other software) mustn't run, or be recorded, under the old name.
            var known = State.SlotProfiles[slot];
            if (ProfileMath.SameProgram(known, prof, Bed)) {
                prof.Name = known.Name;
                prof.Notes = known.Notes;
            }
            _waitsOff = null;
            // The waits go by the holdbacks that the controllers use now: each has one for all its patterns.
            if (sync != null && prof.Holdback is double irHoldback) sync.IrHoldback = irHoldback;
            if (sync != null && both && prof.BedHoldback is double bedHoldback) sync.BedHoldback = bedHoldback;
            if (sync != null && sync.ApplyTo(prof)) {
                State.Sync.Sync = sync;
            } else if (sync != null) {
                State.SetStatus("The Wait for Bed / Wait for IR choices saved for this pattern don't match it any more, so they aren't used. Write the profile again.", StatusKind.Warning);
            }
            prof.MarkConstantIfItIs();
            State.SetSlotProfile(slot, prof);
            State.Device.NotePattern(slot);
            if (both) State.Bed.NotePattern(slot);
        }

        /// <summary>
        /// Warns when a heater is more than its holdback above step 1's set temperature: its program would pause until it
        /// has cooled down, and heat from the other heater can keep it there. Uses what's known about the pattern (written,
        /// read or started in this session, or saved bed targets); without that, nothing is checked. Returns false to cancel.
        /// </summary>
        private bool ConfirmStartTemperatures(int slot, PatternSync sync) {
            var known = State.SlotProfiles[slot];
            var first = known != null && known.Steps.Count > 0 ? known.Steps[0] : null;
            bool targets = sync?.HasTargets == true;
            double? irTarget = first?.Target ?? (targets ? sync.IrTargets[0] : null);
            double? bedTarget = !Bed ? null : first?.BedTarget ?? (targets ? sync.BedTargets[0] : null);
            double irHoldback = known?.Holdback ?? sync?.IrHoldback ?? ReflowProfile.HoldbackDefault;
            double bedHoldback = known?.BedHoldback ?? sync?.BedHoldback ?? ReflowProfile.HoldbackDefault;
            double? bedTemperature = Dual ? State.Bed.Last?.Pv : State.SingleBed ? State.BedSwitch.BedTemperature : null;
            var issues = new[] {
                ProfileMath.TooHotToStart("The Top IR", State.Device.Last?.Pv, irTarget, irHoldback),
                ProfileMath.TooHotToStart("The bed", bedTemperature, bedTarget, bedHoldback),
            }.Where(m => m != null).ToList();
            if (issues.Count == 0) return true;
            return DarkDialog.Show(FindForm(), "Above step 1's set temperature", string.Join("\n", issues)
                + "\n\nA program pauses while its temperature is further from the setpoint than the holdback, so step 1 waits until "
                + (issues.Count > 1 ? "they have" : "it has") + " cooled down, and heat from the other heater can keep it waiting. "
                + "Let it cool first, or start anyway.", DialogTone.Warning, ["Start anyway", "Cancel"], 1) == 0;
        }

        /// <summary>Single PC410: the pattern needs saved bed targets and the bed has to be readable before a start.</summary>
        private bool CanStartSingleBed(int slot, PatternSync sync) {
            if (sync == null || !sync.HasTargets) {
                DarkDialog.Error(FindForm(), $"No bed targets for pattern {slot}",
                    $"ReflowLink keeps the bed targets of each pattern, and has none for pattern {slot}. Write the profile to pattern {slot} on the Profiles page first.");
                return false;
            }
            double bedLimit = State.Settings.Bed.MaxTemperature;
            if (sync.BedTargets.Any(b => b > bedLimit)) {
                DarkDialog.Error(FindForm(), $"Bed target above the limit in pattern {slot}",
                    $"A bed target saved for pattern {slot} is above the {bedLimit:0} °C bed limit. Correct it and write the profile again.");
                return false;
            }
            if (State.Device.Program == ProgramState.Unknown) {
                State.SetStatus("Not started: the first complete reading isn't there yet. Try again in a moment.", StatusKind.Warning);
                return false;
            }
            if (State.BedSwitch.BedTemperature == null) {
                DarkDialog.Error(FindForm(), "No bed temperature",
                    "The Top IR controller doesn't report a bed temperature on IN2 (P2). Check the bed thermocouple wiring to terminals 16 (+) and 17 (−).");
                return false;
            }
            return true;
        }

        private async Task HoldOrResume() {
            bool resume = State.Sync.HeldByUser;
            string verb = resume ? "Resuming" : "Holding";
            // Stop the coordinator first, so it can't resume anything meanwhile. If the hold only partly worked, the user hold
            // stays on, so Resume puts back whatever was held.
            if (Bed && !resume) State.Sync.UserHold = true;
            // Every command asks the controller for its own state first: the program may have ended since the last reading.
            bool ok;
            if (Dual && State.Device.IsConnected && State.Bed.IsConnected) {
                (ok, _) = await State.RunPairAsync(verb + " both programs", (ir, bed, p, ct) => {
                    if (resume) PatternPair.Resume(ir, bed);
                    else PatternPair.Hold(ir, bed);
                    return true;
                });
            } else {
                (ok, _) = await State.RunOnAsync(State.Device.IsConnected ? State.Ir : State.BedChannel, verb + " program", d => {
                    if (resume) d.ResumeIfHeld();
                    else d.HoldIfRunning();
                });
            }
            if (Bed && resume && ok) State.Sync.UserHold = false;
            else if (Bed && !resume && !ok) State.Sync.UserHoldRefused();
            UpdateButtons();
        }

        /// <summary>
        /// Stops the program on every connected controller (Stop button and F12). Works while another operation runs: that
        /// operation is cancelled and the stop goes out as soon as the bus is free.
        /// </summary>
        public async Task StopProgram() {
            if (!State.Device.IsConnected && !(Dual && State.Bed.IsConnected)) {
                State.EnsureConnected();
                return;
            }
            _userStopped = true;
            if (State.SingleBed) State.BedSwitch.Stop(); // the bed goes off first, whatever happens to the stop
            // Cancels queued holds and resumes. It stays halted if the stop fails: nothing is resumed by itself then.
            if (Bed) State.Sync.Halt();
            if (!await State.StopAllAsync()) _userStopped = false;
            UpdateButtons();
        }

        /// <summary>F12 from any page. Never throws: a failure is reported by the stop itself.</summary>
        public async void StopFromShortcut() {
            if (State.Stopping) return; // on its way already
            try {
                await StopProgram();
            } catch (Exception ex) {
                State.SetStatus("Stop failed: " + ex.Message, StatusKind.Error);
            }
        }

        /// <summary>F5 on the Dashboard: starts the selected pattern when Start is available.</summary>
        public void StartFromShortcut() {
            if (_run.Enabled) _run.PerformClick();
        }

        /// <summary>F6 on the Dashboard: holds or resumes when that's available.</summary>
        public void HoldFromShortcut() {
            if (_hold.Enabled) _hold.PerformClick();
        }

        /// <summary>A Wait for Bed / Wait for IR hold has lasted longer than the limit in Settings: ask what to do.</summary>
        private async Task OnWaitTimeout(string message) {
            // Raised while a reading is being handed out: let that finish before a dialog opens (readings keep arriving
            // while it's open, and must not be overtaken by the one that raised it).
            await Task.Yield();
            int r = DarkDialog.Show(FindForm(), "Still waiting", message
                + "\n\nThe other heater isn't reaching its setpoint. Check that it's heating (its controller, the bed SSR, the thermocouple), "
                + "or stop the program.", DialogTone.Warning, ["Keep waiting", "Stop program"], 0, cancelIndex: 0);
            if (r == 1) {
                await StopProgram();
            } else {
                State.Sync.KeepWaiting();
            }
        }

        /// <summary>The Top IR controller stopped answering during a run: tell the user what still runs.</summary>
        private async Task OnIrLost() {
            _abortReason = IrNotAnswering;
            State.SetStatus("Top IR controller stopped answering", StatusKind.Error);
            string program = State.Sync.IrLeftOnHold ? "Its program is on hold, waiting for the bed, and stays on hold until the controller answers again."
                : State.Sync.IrHeldByUser ? "Its program is on hold, and stays on hold."
                : "It keeps running its program on its own.";
            string bed = State.Sync.BedStaysOnHold ? " The bed's program stays on hold." : " The bed carries on with its program.";
            // Raised while the link's change is being handed out: the rest of the window has to show it before a dialog opens.
            await Task.Yield();
            DarkDialog.Error(FindForm(), "Top IR controller not answering", "The Top IR controller stopped answering during the run. " + program + (State.SingleBed
                ? " ReflowLink can't switch the bed meanwhile: OUT2 stays as it was, and only the bed controller behind it (or the thermostat) limits the bed. "
                    + "Check the cable, or stop the program on the front panel and switch the station off."
                : bed + " Check the cable, or stop both programs on the station's front panels."));
        }

        /// <summary>The bed controller stopped answering during a run: stop the IR and tell the user.</summary>
        /// <param name="irRuns">False when the Top IR program had already ended: there's nothing left to stop from here.</param>
        private async Task OnBedLost(bool irRuns) {
            State.SetStatus("Bed Heat controller stopped answering", StatusKind.Error);
            // On hold it stays at its temperature until somebody does something about it.
            bool held = State.Bed.Program == ProgramState.Hold;
            if (!irRuns) {
                await Task.Yield();
                DarkDialog.Error(FindForm(), "Bed Heat controller not answering", (held
                    ? "The Bed Heat controller stopped answering while its program was on hold. It stays on hold, and keeps the bed at its temperature. "
                    : "The Bed Heat controller stopped answering while its program was still running. It carries on with it on its own. ")
                    + "Check the cable, or stop the program on its front panel.");
                return;
            }
            _abortReason = "the Bed Heat controller stopped answering";
            string result;
            try {
                await State.Device.RunStopAsync(d => d.Stop());
                result = "The Top IR program was stopped. " + (held
                    ? "The bed's program stays on hold and keeps the bed at its temperature: stop it on its front panel."
                    : "The bed controller keeps running its own program: stop it on its front panel if it's still heating.");
                State.SetStatus("Bed Heat controller stopped answering: Top IR program stopped", StatusKind.Error);
            } catch (Exception ex) {
                result = $"The Top IR program couldn't be stopped ({ex.Message}). Stop both programs on the station's front panels.";
            }
            DarkDialog.Error(FindForm(), "Bed Heat controller not answering", "The Bed Heat controller stopped answering during the run.\n\n" + result);
        }

        /// <summary>Single PC410: the bed reading (P2) was lost during the run. The bed is already off; stop the IR too.</summary>
        private async Task OnBedSensorLost() {
            _abortReason = "the bed temperature (IN2) was lost";
            string result;
            try {
                await State.Device.RunStopAsync(d => d.Stop());
                result = "The bed was switched off (OUT2) and the Top IR program was stopped.";
            } catch (Exception ex) {
                result = $"The bed was switched off (OUT2), but the Top IR program couldn't be stopped ({ex.Message}). Stop it on the front panel.";
            }
            State.SetStatus("Bed temperature lost: program stopped", StatusKind.Error);
            DarkDialog.Error(FindForm(), "Bed temperature lost",
                "The Top IR controller stopped reporting the bed temperature on IN2 (P2) during the run.\n\n" + result
                + "\n\nCheck the bed thermocouple wiring to terminals 16 (+) and 17 (−).");
        }

        // ==================================================================== recording

        // The header still names the last recording that was saved.
        private bool _saved;

        private string RecordingOff => State.Settings.AutoRecordRuns ? "Runs are recorded automatically" : "Recording is off";

        private void SetRecordInfo(string text, bool recording) {
            _chartHeader.Subtitle = text;
            _chartHeader.SubtitleColor = recording ? Theme.Red : Theme.TextFaint;
        }

        private void ShowRecording() => SetRecordInfo($"Recording {_recorder.Rows} rows to {Path.GetFileName(_recorder.FilePath)}", true);

        /// <param name="auto">Started by a run (see Settings), not with the switch.</param>
        private void StartRecording(bool auto) {
            if (_recorder != null) return;
            try {
                int? pattern = _runPattern ?? State.Device.ActivePattern;
                var prof = pattern.HasValue ? State.SlotProfiles[pattern.Value] : null;
                string label = prof != null && !string.IsNullOrWhiteSpace(prof.Name) ? prof.Name
                    : pattern.HasValue ? "pattern" + pattern.Value : "session";
                _recorder = new CsvRecorder(State.Settings.EffectiveLogFolder, label, Bed, State.SingleBed, State.IrIn2Shown, State.BedIn2Shown,
                    State.Settings.CsvLocalFormat, RunMetadata(pattern, prof), State.Device.TimeScale);
                _autoRecording = auto;
                _autoStopAt = null;
                _saved = false;
                ShowRecording();
                SetToggle(true);
                State.SetStatus("Recording to " + _recorder.FilePath);
            } catch (Exception ex) {
                _recorder = null;
                SetToggle(false);
                if (auto) {
                    // A run has just started, and starting to watch over it mustn't wait for an answer to this.
                    State.SetStatus("This run isn't recorded: " + ex.Message, StatusKind.Error);
                    BeginInvoke(new Action(() => DarkDialog.Error(FindForm(), "This run isn't recorded", ex.Message)));
                } else {
                    DarkDialog.Error(FindForm(), "Cannot start recording", ex.Message);
                }
            }
        }

        /// <summary>
        /// A single PC410's bed follows the IR program only for a pattern written before the bed had its own ramps;
        /// otherwise ReflowLink runs the bed's own program.
        /// </summary>
        private bool BedFollowsIr(int? slot) => State.SingleBed && slot is int s && State.Settings.SyncFor(s)?.HasBedProgram != true;

        /// <summary>When a curve first reaches its target (the end of its first ramp); 0 without a curve.</summary>
        private static double Reached(PlannedCurve curve) => curve != null && curve.Points.Count > 1 ? curve.Points[1].Time : 0;

        /// <summary>Describes the run at the top of the CSV file, so a recording can be understood (and overlaid) later.</summary>
        private List<string> RunMetadata(int? pattern, ReflowProfile prof) {
            var s = State.Settings;
            var units = s.Units;
            var lines = new List<string> {
                $"ReflowLink {typeof(DashboardPage).Assembly.GetName().Version.ToString(3)} recording",
                "Started: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                $"Station: {s.Station.Name}",
                $"Controller units: ramp {(units.Ramp == RampUnit.PerMinute ? "°C/min" : "°C/s")}, hold {(units.Dwell == DwellUnit.Minutes ? "min" : "s")}",
                "Bed heat: " + State.BedMode switch { BedMode.SinglePc410 => "single PC410 (IN2 + OUT2)", BedMode.SecondPc410 => "second PC410", _ => "off" },
                "Pattern: " + (pattern?.ToString() ?? "unknown"),
            };
            var c = CultureInfo.InvariantCulture;
            double offset = s.Bed.Switching.TemperatureOffset;
            if (State.SingleBed && offset != 0) lines.Add($"Bed offset: {offset.ToString("+0.#;-0.#", c)} °C, included in bed_pv_c");
            if (prof != null) {
                if (!string.IsNullOrWhiteSpace(prof.Name)) lines.Add("Profile: " + prof.Name);
                if (prof.ConstantTemperature) {
                    string bedPart = !Bed ? "" : $", bed {prof.ConstantBedTarget.ToString("0.#", c)} °C at {prof.ConstantBedRamp.ToString("0.####", c)} °C/s";
                    lines.Add($"Constant temperature: {prof.ConstantTarget.ToString("0.#", c)} °C at {prof.ConstantRamp.ToString("0.####", c)} °C/s{bedPart}, until Stop");
                    return lines;
                }
                for (int i = 0; i < prof.Steps.Count; i++) {
                    var st = prof.Steps[i];
                    string bed = Bed ? $", bed {st.BedRampRate.ToString("0.####", c)} °C/s to {st.BedTarget.ToString("0.#", c)} °C" : "";
                    string waits = (st.WaitForBed ? ", wait for bed" : "") + (st.WaitForIr ? ", wait for IR" : "");
                    lines.Add($"Step {i + 1}: {st.RampRate.ToString("0.####", c)} °C/s to {st.Target.ToString("0.#", c)} °C, hold {st.HoldSeconds.ToString("0", c)} s{bed}{waits}");
                }
            }
            return lines;
        }

        private void StopRecording() {
            if (_recorder == null) { SetToggle(false); return; }
            var r = _recorder;
            _recorder = null;
            r.Dispose();
            _autoRecording = false;
            _autoStopAt = null;
            _saved = true;
            SetRecordInfo($"Saved {r.Rows} rows to {Path.GetFileName(r.FilePath)}", false);
            SetToggle(false);
            State.SetStatus("Recording saved: " + r.FilePath, StatusKind.Success);
        }

        private void SetToggle(bool on) {
            _settingToggle = true;
            _record.Checked = on;
            _settingToggle = false;
        }

        public static void OpenFolder(string folder) {
            try {
                Directory.CreateDirectory(folder);
                Process.Start(new ProcessStartInfo { FileName = folder, UseShellExecute = true });
            } catch { }
        }

        public bool IsProgramActive => IsActive(Combined());

        public void Shutdown() {
            if (_recorder != null) StopRecording();
        }
    }
}
