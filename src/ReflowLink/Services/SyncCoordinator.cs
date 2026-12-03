// ReflowLink
// Copyright (c) 2026 Marius Sumutiu. All rights reserved.

using System;
using ReflowLink.Model;
using ReflowLink.Protocol;

namespace ReflowLink.Services {
    /// <summary>What the coordinator needs to know about one controller.</summary>
    public readonly struct SyncSide(ProgramState state, double? pv, double? sp, int? step, double? target = null) {
        public ProgramState State { get; } = state;
        public double? Pv { get; } = pv;
        public double? Sp { get; } = sp;
        /// <summary>Current program step (1-based); null when the controller doesn't report it.</summary>
        public int? Step { get; } = step;
        /// <summary>Target of the current step (°C); null when not known (a pattern saved before version 2.1).</summary>
        public double? Target { get; } = target;

        public bool Active => State is ProgramState.Running or ProgramState.Hold;

        /// <summary>The step's ramp is done: the setpoint has reached the step's target (its hold time would start now).</summary>
        public bool AtTarget => Sp is double sp && Target is double t && Math.Abs(sp - t) <= 0.15;

        /// <summary>The heater is at the step's set temperature: ramp done, and the temperature within the holdback band.</summary>
        public bool Reached(double holdback) => AtTarget && Pv is double pv && Math.Abs(pv - Target.Value) <= holdback;
    }

    /// <summary>
    /// Keeps the top IR and bed heat programs in step. The two PC410s can't talk to each other, so ReflowLink holds
    /// whichever one is ahead:
    /// <list type="bullet">
    /// <item>Wait for Bed on a step: when the IR reaches the step's set temperature (its ramp is done), it's held before
    /// its hold time until the bed is at its set temperature too (ramp done, temperature within the bed holdback). Then
    /// both do the hold time together.</item>
    /// <item>Wait for IR on a step: the same for the bed, waiting for the IR (within the IR holdback).</item>
    /// <item>With no hold time (or a missed reading), the waiting heater can reach the next step before it's held: it's
    /// then held there until the other one has started that step too. With a single PC410 the bed's program doesn't
    /// even get there: it waits at the end of the step (<see cref="BedMayStartHold"/>).</item>
    /// <item>Without either toggle on a step, the heaters run it independently.</item>
    /// </list>
    /// While held, a controller keeps regulating at its set temperature, so a heater that's above it gets no power.
    /// So a toggle goes on the step where the heaters drift apart (Wait for Bed where the bed has the longer ramp). A
    /// program held by the user is never resumed automatically.
    /// <para>With a single PC410 (<see cref="VirtualBed"/>) the bed's program is run by ReflowLink, and Wait for IR holds
    /// it there (<see cref="HoldVirtualBed"/>). For a pattern written before the bed had its own ramps, the bed follows the
    /// IR program and only Wait for Bed applies: the IR is held while the bed lags its setpoint.</para>
    /// </summary>
    public sealed class SyncCoordinator {
        private sealed class Side(DeviceService device) {
            public readonly DeviceService Device = device;
            /// <summary>The coordinator put this controller on hold (as opposed to the user).</summary>
            public bool AutoHeld;
            public bool Pending;
            /// <summary>When the current automatic wait began (real time); null while not waiting.</summary>
            public DateTime? HeldSince;
            /// <summary>When a wait was last released; a wait that comes back soon after counts as the same wait.</summary>
            public DateTime? ReleasedAt;
            public bool TimeoutReported;
        }

        private readonly Side _ir, _bed;
        private bool _wasPairRun, _bedLostReported, _irLostReported;
        private int _pairedEvidence;
        // Step in which both heaters have reached their set temperature: they're doing its hold time, nobody waits again.
        private int _syncedStep;
        // Since when the polls have been incomplete (cut short for a command, or a reading missing); null while complete.
        private DateTime? _incompleteSince;
        // Read from the command threads: a stop, a user hold or a lost link must cancel commands already queued.
        private volatile bool _userHold, _latched;
        private volatile int _generation;

        public SyncCoordinator(DeviceService ir, DeviceService bed) {
            _ir = new Side(ir);
            _bed = new Side(bed);
            ir.TelemetryReceived += t => Evaluate();
            bed.TelemetryReceived += t => Evaluate();
            bed.StateChanged += (s, e) => OnLinkChanged(bed);
            ir.StateChanged += (s, e) => OnLinkChanged(ir);
        }

        /// <summary>Bed heat control is switched on in Settings.</summary>
        public bool Enabled { get; set; }

        /// <summary>Wait for Bed / Wait for IR choices of the running pattern; null when there are none.</summary>
        public PatternSync Sync { get; set; }

        /// <summary>
        /// Single PC410: the bed's temperature, setpoint and step come from here instead of a second controller (the bed's
        /// program run by ReflowLink). Null with a second PC410.
        /// </summary>
        public Func<VirtualBedState?> VirtualBed { get; set; }

        /// <summary>Single PC410: holds (true) or releases the bed's program run by ReflowLink, for Wait for IR.</summary>
        public Action<bool> HoldVirtualBed { get; set; }

        /// <summary>
        /// The user held or is stopping the program: leave both controllers alone until it's cleared. Setting it also
        /// cancels any hold or resume the coordinator has queued.
        /// </summary>
        public bool UserHold {
            get => _userHold;
            set {
                _userHold = value;
                _generation++;
                if (value) {
                    _ir.AutoHeld = false;
                    ReleaseVirtualBed();
                }
            }
        }

        public bool IrWaiting => _ir.AutoHeld;
        /// <summary>The IR is held, or about to be held or resumed, by the coordinator (not by the user).</summary>
        public bool IrHeldForBed => _ir.AutoHeld || _ir.Pending;
        public bool BedWaiting => _bed.AutoHeld;

        public string WaitingText => _ir.AutoHeld ? "IR waiting for bed" : _bed.AutoHeld ? "Bed waiting for IR" : "";

        /// <summary>Segments seem to count ramp and dwell separately (1..16), so a step is two segments.</summary>
        public bool PairedSegments { get; private set; }

        /// <summary>
        /// The controllers were seen counting ramp and dwell separately in an earlier run: assume it from the start of each
        /// run, rather than only once a segment above the number of steps has been seen.
        /// </summary>
        public bool PairedHint { get; set; }

        /// <summary>
        /// Raised when a run shows that the controllers count ramp and dwell as separate segments. Only for a run started
        /// from ReflowLink after its pattern was checked (<see cref="CheckedRun"/>), where the step count is certain.
        /// </summary>
        public event Action PairedDetected;

        /// <summary>The run was started from ReflowLink on a pattern it just read back; cleared by <see cref="Reset"/>.</summary>
        public bool CheckedRun { get; set; }

        /// <summary>
        /// Longest automatic wait, in minutes of process time, before <see cref="WaitTimeout"/> asks the user what to do;
        /// 0 = no limit.
        /// </summary>
        public double MaxWaitMinutes { get; set; } = 10;

        /// <summary>Raised once per wait when a controller has been held longer than <see cref="MaxWaitMinutes"/>.</summary>
        public event Action<string> WaitTimeout;

        /// <summary>The user chose to keep waiting after <see cref="WaitTimeout"/>: start the wait time again.</summary>
        public void KeepWaiting() {
            foreach (var side in new[] { _ir, _bed }) {
                if (side.HeldSince.HasValue) side.HeldSince = DateTime.Now;
                side.TimeoutReported = false;
            }
        }

        /// <summary>The controllers don't report their current step, so the per-step choices can't be applied.</summary>
        public bool StepUnknown { get; private set; }

        /// <summary>Raised on the UI thread when a controller is held or resumed by the coordinator.</summary>
        public event Action Changed;

        /// <summary>Raised once when the bed controller stops answering during a run with bed heat control.</summary>
        public event Action BedLost;

        /// <summary>Raised once when the top IR controller stops answering during a run with bed heat control.</summary>
        public event Action IrLost;

        /// <summary>Raised when a hold or resume command failed.</summary>
        public event Action<string> CommandFailed;

        /// <summary>Forgets automatic holds and re-arms the coordinator (before a new run, or after the program ended).</summary>
        public void Reset() {
            _generation++;
            _ir.AutoHeld = false;
            ReleaseVirtualBed();
            PairedSegments = PairedHint;
            _pairedEvidence = 0;
            _syncedStep = 0;
            _incompleteSince = null;
            CheckedRun = false;
            foreach (var side in new[] { _ir, _bed }) {
                side.HeldSince = side.ReleasedAt = null;
                side.TimeoutReported = false;
            }
            _bedLostReported = _irLostReported = false;
            _latched = false;
            _userHold = false;
            Changed?.Invoke();
        }

        /// <summary>
        /// Called when a new run starts (also from the front panel). Clears a latch or user hold left from the previous
        /// run, unless the coordinator still holds a controller.
        /// </summary>
        public void RunStarted() {
            if (_ir.AutoHeld || _bed.AutoHeld) return;
            _latched = false;
            _userHold = false;
            _bedLostReported = _irLostReported = false;
            PairedSegments = PairedHint;
            _pairedEvidence = 0;
            _syncedStep = 0;
        }

        /// <summary>Stops the coordinator from sending anything until <see cref="Reset"/> (used when the program is stopped).</summary>
        public void Halt() {
            _latched = true;
            _generation++;
            _ir.AutoHeld = false;
            ReleaseVirtualBed();
            Changed?.Invoke();
        }

        /// <summary>
        /// Maps a reported segment to a program step. Some controllers count ramp and dwell as separate segments
        /// (1..16); that's assumed once a segment above the number of steps has been seen.
        /// </summary>
        public static int? StepOf(int? segment, int steps, bool pairedSegments) {
            if (segment is not int s || s <= 0) return null;
            return pairedSegments || (steps > 0 && s > steps) ? (s + 1) / 2 : s;
        }

        /// <summary>
        /// Decides which controller should be held. Pure function, so it can be tested.
        /// </summary>
        /// <param name="syncedStep">Step in which both have already reached their set temperature (0: none).</param>
        public static (bool HoldIr, bool HoldBed) Decide(PatternSync sync, SyncSide ir, SyncSide bed, int syncedStep = 0) {
            if (sync == null || !sync.Any || !ir.Active || !bed.Active) return (false, false);
            if (ir.Step is not int irStep || bed.Step is not int bedStep) return (false, false);
            // In the same step, before its hold time: the one at its set temperature waits for the other.
            bool waiting = irStep == bedStep && irStep != syncedStep;
            bool holdIr = sync.WaitForBed(bedStep) && waiting && ir.AtTarget && !bed.Reached(sync.BedHoldback);
            bool holdBed = sync.WaitForIr(irStep) && waiting && bed.AtTarget && !ir.Reached(sync.IrHoldback);
            // Already in the next step (no hold time, or a missed reading): held there until the other has got there too.
            holdIr |= irStep > bedStep && sync.WaitForBed(bedStep);
            holdBed |= bedStep > irStep && sync.WaitForIr(irStep);
            return (holdIr, holdBed);
        }

        /// <summary>
        /// Single PC410: whether the bed's program may do the hold time of <paramref name="step"/> and go on to the next step.
        /// With Wait for IR on the step, not before the IR is at its set temperature in that step (or past it); so the bed
        /// waits exactly at the start of the hold time, or at the end of a step without one.
        /// </summary>
        public bool BedMayStartHold(int step) {
            var sync = Sync;
            if (!Enabled || _userHold || _latched || sync == null || !sync.WaitForIr(step) || step == _syncedStep) return true;
            var ir = _ir.Device.Last;
            if (ir == null || ir.State is not (ProgramState.Running or ProgramState.Hold)) return true; // nothing to wait for
            int? irStep = StepOf(ir.Segment, sync.Steps, PairedSegments);
            if (irStep.HasValue) {
                _lastIrStep = irStep;
                _lastIrStepAt = DateTime.Now;
            } else if ((DateTime.Now - _lastIrStepAt).TotalSeconds <= IncompleteSeconds) {
                irStep = _lastIrStep; // a missed SE reading: the IR is still in the step it last reported
            }
            if (irStep is not int s) return true; // steps not reported: the per-step choices can't be applied
            if (s != step) return s > step;
            double? target = sync.HasTargets ? sync.IrTargets[step - 1] : null;
            return target == null || new SyncSide(ir.State, ir.Pv, ir.Sp, s, target).Reached(sync.IrHoldback);
        }

        private int? _lastIrStep;
        private DateTime _lastIrStepAt = DateTime.MinValue;

        /// <summary>How long incomplete polls are waited out before deciding on them anyway (s).</summary>
        private const double IncompleteSeconds = 5;

        private static bool Incomplete(Telemetry t) =>
            t.Partial || t.Sp == null || t.Pv == null || (t.State is ProgramState.Running or ProgramState.Hold && t.Segment == null);

        /// <summary>Target of <paramref name="step"/> from a list saved with the pattern; null when unknown.</summary>
        private static double? TargetOf(System.Collections.Generic.IReadOnlyList<double> targets, int? step) =>
            step is int s && s >= 1 && s <= targets.Count ? targets[s - 1] : null;

        private void Evaluate() {
            if (_latched) return;
            var ir = _ir.Device.Last;
            var virtualBed = VirtualBed;
            bool single = virtualBed != null;
            var bed = single ? null : _bed.Device.Last;
            var virt = single ? virtualBed() : null;
            bool linked = Enabled && _ir.Device.State == LinkStatus.Connected && ir != null
                && (single ? virt.HasValue : _bed.Device.State == LinkStatus.Connected && bed != null);
            // A poll whose program state couldn't be read says nothing: decide on the next one. (Acting on it would forget
            // a hold the coordinator made, and the held controller would never be resumed.)
            if (linked && (ir.State == ProgramState.Unknown || (!single && bed.State == ProgramState.Unknown))) return;
            if (linked) _wasPairRun = (ir.State is ProgramState.Running or ProgramState.Hold) && (single || bed.State is ProgramState.Running or ProgramState.Hold);
            if (!linked || _userHold || Sync == null) {
                StepUnknown = false;
                // Bed heat switched off, a controller disconnected on purpose, or no waits: let anything we held carry on.
                // (A controller that stopped answering latches the coordinator instead, see OnLinkChanged.)
                if (!_userHold) ReleaseAll();
                return;
            }

            // A poll cut short for a command (its program state and setpoint may then be up to 3 s old) or with a reading
            // missing says too little: acting on it could resume a waiting heater. Decide on the next complete one; only
            // after a few seconds without one, decide on what there is.
            if (Incomplete(ir) || (!single && Incomplete(bed))) {
                _incompleteSince ??= DateTime.Now;
                if ((DateTime.Now - _incompleteSince.Value).TotalSeconds < IncompleteSeconds) return;
            } else {
                _incompleteSince = null;
            }

            int steps = Sync.Steps;
            // A segment above the step count (up to twice as many) in a few readings means ramp and dwell are counted
            // separately; one bad reading isn't enough.
            static bool Beyond(int? segment, int n) => segment > n && segment <= 2 * n;
            if (!PairedSegments && (Beyond(ir.Segment, steps) || (!single && Beyond(bed.Segment, steps))) && ++_pairedEvidence >= 3) {
                PairedSegments = true;
                if (!PairedHint && CheckedRun) PairedDetected?.Invoke();
            }
            var irTargets = Sync.HasTargets ? Sync.IrTargets : [];
            var bedTargets = Sync.HasTargets ? Sync.BedTargets : [];
            int? irStep = StepOf(ir.Segment, steps, PairedSegments);
            var irSide = new SyncSide(ir.State, ir.Pv, ir.Sp, irStep, TargetOf(irTargets, irStep));
            // A single PC410's bed "runs" exactly when the IR program does; in its own step, or in the IR's when it follows it.
            int? bedStep = single ? virt.Value.Step ?? irStep : StepOf(bed.Segment, steps, PairedSegments);
            var bedSide = single
                ? new SyncSide(ir.State, virt.Value.Pv, virt.Value.Sp, bedStep, TargetOf(bedTargets, bedStep))
                : new SyncSide(bed.State, bed.Pv, bed.Sp, bedStep, TargetOf(bedTargets, bedStep));
            StepUnknown = Sync.Any && irSide.Active && bedSide.Active && (irSide.Step == null || bedSide.Step == null);
            // Both at their set temperature in the same step: they do its hold time together, without waiting again.
            if (irStep is int both && both == bedStep && irSide.Reached(Sync.IrHoldback) && bedSide.Reached(Sync.BedHoldback))
                _syncedStep = both;

            var (holdIr, holdBed) = Decide(Sync, irSide, bedSide, _syncedStep);
            Apply(_ir, holdIr, ir.State);
            if (!single) Apply(_bed, holdBed, bed.State);
            else if (virt.Value.Step.HasValue) ApplyVirtual(holdBed);
            CheckWaitTime(_ir, "The Top IR program has been waiting for the bed", _ir.Device.TimeScale);
            CheckWaitTime(_bed, "The bed program has been waiting for the Top IR", (single ? _ir : _bed).Device.TimeScale);
        }

        /// <summary>Single PC410: holds or releases the bed's program run by ReflowLink (it has no controller to send it to).</summary>
        private void ApplyVirtual(bool hold) {
            if (hold == _bed.AutoHeld || _userHold || _latched) return;
            _bed.AutoHeld = hold;
            HoldVirtualBed?.Invoke(hold);
            Changed?.Invoke();
        }

        /// <summary>Forgets a hold of the bed (and releases the bed's program run by ReflowLink).</summary>
        private void ReleaseVirtualBed() {
            _bed.AutoHeld = false;
            if (VirtualBed != null) HoldVirtualBed?.Invoke(false);
        }

        /// <summary>Asks the user once per wait when a hold lasts longer than <see cref="MaxWaitMinutes"/>.</summary>
        private void CheckWaitTime(Side side, string what, double timeScale) {
            double scale = Math.Max(1, timeScale);
            if (!side.AutoHeld) {
                // Released: a wait that comes back within a minute is the same wait (a heater hovering at the holdback edge).
                if (side.HeldSince == null) return;
                side.ReleasedAt ??= DateTime.Now;
                if ((DateTime.Now - side.ReleasedAt.Value).TotalSeconds * scale > 60) {
                    side.HeldSince = side.ReleasedAt = null;
                    side.TimeoutReported = false;
                }
                return;
            }
            side.ReleasedAt = null;
            side.HeldSince ??= DateTime.Now;
            if (MaxWaitMinutes <= 0 || side.TimeoutReported) return;
            double minutes = (DateTime.Now - side.HeldSince.Value).TotalMinutes * scale;
            if (minutes < MaxWaitMinutes) return;
            side.TimeoutReported = true;
            WaitTimeout?.Invoke($"{what} for {minutes:0} minutes.");
        }

        private void ReleaseAll() {
            if (_ir.AutoHeld) Apply(_ir, false, _ir.Device.Last?.State ?? ProgramState.Unknown);
            if (_bed.AutoHeld && VirtualBed != null) {
                ReleaseVirtualBed();
                Changed?.Invoke();
            } else if (_bed.AutoHeld) {
                Apply(_bed, false, _bed.Device.Last?.State ?? ProgramState.Unknown);
            }
        }

        private async void Apply(Side side, bool hold, ProgramState state) {
            if (side.Pending || _latched || _userHold) return;
            // Hold again if someone else resumed a controller the coordinator was holding.
            bool start = hold && state == ProgramState.Running;
            bool resume = !hold && side.AutoHeld;
            if (!start && !resume) return;
            // A resume is always checked with the controller itself (ResumeIfHeld reads its state first): the reading
            // passed in here can be from a poll that started before the hold went out. Trusting its "Running" forgot a
            // hold that had landed, and the controller was never resumed (both heaters entering step 5 together, the IR
            // held for the bed's stale step 4, SAC305 2026-12-02).
            if (side.Device.State != LinkStatus.Connected) {
                // Can't be resumed from here any more; stop showing it as waiting.
                if (resume) {
                    side.AutoHeld = false;
                    Changed?.Invoke();
                }
                return;
            }
            int generation = _generation;
            side.Pending = true;
            try {
                // Re-check inside the controller's lock: a Stop, a user hold or a lost link may have happened since this
                // decision, and Run sent to an idle controller would restart its pattern.
                bool sent = await side.Device.RunAsync(d => {
                    if (generation != _generation || _latched || _userHold) return false;
                    return start ? d.HoldIfRunning() : d.ResumeIfHeld();
                });
                if (generation == _generation) {
                    if (start) side.AutoHeld = sent || side.AutoHeld;
                    else side.AutoHeld = false;
                }
                side.Device.PollNow();
            } catch (Exception ex) {
                // A hold whose reply was lost may still have reached the controller. Count it as ours: if the controller
                // is in fact still running, the next decision sees that and forgets it; left uncounted, a hold that did
                // land is never resumed and both programs wait on each other for ever.
                if (start && generation == _generation) side.AutoHeld = true;
                CommandFailed?.Invoke((start ? "Couldn't hold " : "Couldn't resume ") + (side == _ir ? "the IR program: " : "the bed program: ") + ex.Message);
            } finally {
                side.Pending = false;
                Changed?.Invoke();
            }
        }

        private void OnLinkChanged(DeviceService device) {
            bool isBed = device == _bed.Device;
            var st = device.State;
            if (st == LinkStatus.Connected) {
                if (isBed) _bedLostReported = false;
                else _irLostReported = false;
                return;
            }
            if (st != LinkStatus.NoResponse || !Enabled || !_wasPairRun) return;
            if (isBed && !_bedLostReported) {
                _bedLostReported = true;
                Halt(); // never resume anything after this; the IR gets stopped by the handler
                BedLost?.Invoke();
            } else if (!isBed && !_irLostReported) {
                _irLostReported = true;
                // The IR keeps running on its own; let the bed carry on too rather than leaving it held.
                bool bedHeld = _bed.AutoHeld;
                Halt();
                if (bedHeld && _bed.Device.State == LinkStatus.Connected) {
                    int generation = _generation;
                    _bed.Device.RunAsync(d => generation == _generation && !_userHold && d.ResumeIfHeld())
                        .ContinueWith(t => CommandFailed?.Invoke("Couldn't resume the bed program: " + t.Exception?.GetBaseException().Message),
                            System.Threading.CancellationToken.None, System.Threading.Tasks.TaskContinuationOptions.OnlyOnFaulted,
                            System.Threading.Tasks.TaskScheduler.FromCurrentSynchronizationContext());
                }
                IrLost?.Invoke();
            }
        }
    }
}
