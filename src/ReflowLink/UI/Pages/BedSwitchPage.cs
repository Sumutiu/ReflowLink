// ReflowLink
// Copyright (c) 2026 Marius Sumutiu. All rights reserved.

using System;
using ReflowLink.Model;
using ReflowLink.Protocol;
using ReflowLink.UI.Controls;

namespace ReflowLink.UI.Pages {
    /// <summary>
    /// Bed Heat Switching: settings and live state of single PC410 bed control, where ReflowLink reads the bed on IN2 (P2)
    /// and switches it through OUT2 by writing alarm 2 (A2).
    /// </summary>
    [System.ComponentModel.DesignerCategory("Code")]
    public sealed class BedSwitchPage : PageBase {
        private readonly InfoRow _rowBed, _rowSp, _rowDemand, _rowOut2, _rowA2, _rowState, _rowWrites, _rowLastWrite;
        private readonly ThemedLabel _error;
        private readonly ModernButton _off;

        public BedSwitchPage(AppState state)
            : base(state, "Bed Heat Switching", "Single PC410: ReflowLink reads the bed on IN2 and switches it through OUT2") {
            var s = State.Settings.Bed.Switching;

            // ---------------------------------------------------------------- regulation
            var regulation = new Section("Regulation", "How ReflowLink turns the bed's setpoint into OUT2 on and off");
            regulation.AddRow("Proportional band", Num(1, 200, 1, 1, s.ProportionalBand, "°C", v => s.ProportionalBand = v),
                "Full power when the bed is this far below its setpoint, less as it gets closer. Wider is gentler.");
            regulation.AddRow("Integral time", Num(0, 3600, 0, 10, s.IntegralSeconds, "s", v => s.IntegralSeconds = v),
                "Removes the offset that's left at the setpoint. Shorter acts faster; 0 switches it off.");
            regulation.AddRow("Cycle time", Num(4, 120, 0, 1, s.CycleSeconds, "s", v => s.CycleSeconds = v),
                "OUT2 is on for the demanded share of each cycle (a 10 s cycle at 40 % is 4 s on, 6 s off). "
                + "Longer cycles switch less often, which spares a relay on OUT2.");
            regulation.AddRow("Bed offset", Num(-BedSwitchSettings.MaxOffset, BedSwitchSettings.MaxOffset, 1, 0.5, s.TemperatureOffset, "°C",
                    v => { s.TemperatureOffset = v; ShowLive(); }),
                "Added to the IN2 (P2) reading to give the bed temperature: −3 if P2 reads 3 °C high. "
                + "Regulation, Wait for Bed, the bed limit, the Dashboard and the log all use the corrected value.");
            regulation.Add(new ThemedLabel(
                "ReflowLink runs the bed's program the way a second PC410 would: each step ramps the bed setpoint to the Bed Heat target "
                + "at the step's bed ramp, then holds it for the step's hold time, and waits while the bed lags by more than the bed holdback. "
                + "With Wait for Bed / Wait for IR, the heater that reaches its set temperature first waits there (the bed with OUT2 off once "
                + "it's at or above it) until the other is there too; then both do the hold time.", Theme.Small, Theme.TextFaint), 4);

            // ---------------------------------------------------------------- wiring checklist
            var wiring = new Section("Wiring and controller setup", "What single PC410 bed control expects");
            wiring.AddRow("Bed thermocouple", new ThemedLabel("To the Top IR PC410's IN2: terminal 16 (+) and 17 (−). Read as P2."));
            wiring.AddRow("OUT2", new ThemedLabel("Terminals 6–7, in series with the bed controller's output to the bed SSR. A relay (R) or logic (L) output."));
            wiring.AddRow("PC410 setup", new ThemedLabel("Configuration menu (LOC 808): 0P2 = AL02, AL02 = HIAL. ReflowLink writes A2 = 001 to switch OUT2 on and A2 = 500 to switch it off."));
            wiring.AddRow("Hardware limit", new ThemedLabel("Keep the bed controller behind OUT2 (REX-C100) set to the highest bed temperature you allow, or fit a thermostat. "
                + "If ReflowLink closes or the USB cable is pulled while OUT2 is on, that's all that stops the bed.", Theme.Body, Theme.Yellow));

            // ---------------------------------------------------------------- live
            var live = new Section("Live", "Updated with every poll of the Top IR controller", 0);
            _rowBed = live.Add(new InfoRow("Bed temperature (P2 + offset)"), 10);
            _rowSp = live.Add(new InfoRow("Bed setpoint"));
            _rowDemand = live.Add(new InfoRow("Demand"));
            _rowOut2 = live.Add(new InfoRow("OUT2"));
            _rowA2 = live.Add(new InfoRow("Alarm 2 (A2)"));
            _rowState = live.Add(new InfoRow("State"));
            _rowWrites = live.Add(new InfoRow("A2 writes"));
            _rowLastWrite = live.Add(new InfoRow("Last write"));
            _error = live.Add(new ThemedLabel("", Theme.Small, Theme.Red), 8);
            _off = live.Natural(new ModernButton("Bed off for this run", Glyph.Stop), 14);
            _off.Click += (o, e) => {
                State.BedSwitch.Stop();
                State.SetStatus("Bed switched off (A2 = 500) until the next run");
            };
            live.Add(new ThemedLabel("Each switch is one A2 write. ReflowLink only writes when OUT2 has to change, "
                + "and switches the bed off on Stop, at the end of a run, when the bed reading is lost, above the bed limit, before disconnecting and when closing.",
                Theme.Small, Theme.TextFaint), 14);

            // ---------------------------------------------------------------- layout
            var left = new Stack(12);
            left.Add(regulation);
            left.Add(wiring);
            var columns = new Columns(12, 360, 1.35f, 1f);
            columns.Controls.AddRange([left, live]);
            Controls.Add(new ScrollHost(columns));

            State.BedSwitch.Changed += () => { if (Visible) ShowLive(); };
            State.Device.StateChanged += (o, e) => ShowLive();
            State.BedEnabledChanged += ShowLive;
            ShowLive();
        }

        public override void OnShown() => ShowLive();

        private void ShowLive() {
            var b = State.BedSwitch;
            bool on = State.SingleBed, conn = State.Device.IsConnected;
            _rowBed.Value = b.BedTemperature is double t ? $"{t:0.0} °C" : "—";
            _rowSp.Value = b.Setpoint is double sp ? $"{sp:0.0} °C" : "—";
            _rowDemand.Value = b.Setpoint.HasValue ? $"{b.Demand:0} %" : "—";
            (_rowOut2.Value, _rowOut2.ValueColor) = b.Out2 switch {
                true => ("On", Theme.Green),
                false => ("Off", Theme.TextDim),
                _ => (conn && on ? "Unknown" : "—", conn && on ? Theme.Yellow : Theme.TextDim),
            };
            _rowA2.Value = b.Alarm2 is double a ? Pc410Protocol.FormatNumber(a, 1) : "—";
            _rowState.Value = on ? b.Reason : "Not in use";
            _rowState.ValueColor = b.Reason == "Heating" ? Theme.Green : Theme.Text;
            _rowWrites.Value = $"{b.SessionWrites} this session, {State.Settings.Bed.Switching.TotalWrites} in all";
            _rowLastWrite.Value = b.LastWrite?.ToString("HH:mm:ss") ?? "—";
            _error.Text = string.IsNullOrEmpty(b.LastError) ? "" : "Last A2 write failed: " + b.LastError;
            _off.Enabled = on && conn;
        }

        /// <summary>
        /// A setting's field. Applied on Enter or when leaving it, never halfway through typing: "12" on the way to "120" s
        /// would already change the regulation of a running bed.
        /// </summary>
        private NumberBox Num(double min, double max, int decimals, double step, double value, string suffix, Action<double> apply) {
            var n = new NumberBox(min, max, decimals, step) { Suffix = suffix, Width = Theme.S(130), Value = value };
            n.ApplyOnCommit(v => {
                apply(v);
                State.Settings.Save();
            });
            return n;
        }
    }
}
