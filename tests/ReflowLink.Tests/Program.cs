// ReflowLink — self tests
// Copyright (c) 2026 Marius Sumutiu. All rights reserved.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using ReflowLink.Model;
using ReflowLink.Protocol;
using ReflowLink.Services;

namespace ReflowLink.Tests {
    internal static class Program {
        private static int _pass, _fail;

        private static int Main() {
            AppLog.Disabled = true; // keep the tests out of the real event log
            Run("Address encoding doubles each digit", () => {
                Eq("5533", Ascii(Pc410Protocol.EncodeAddress(53)));
                Eq("0011", Ascii(Pc410Protocol.EncodeAddress(1)));
            });

            Run("Read frame matches documented example (PV @ 53)", () =>
                Eq("04 35 35 33 33 50 56 05", Hex(Pc410Protocol.BuildReadFrame(53, "PV"))));

            Run("Read response + BCC match documented example", () => {
                var r = Pc410Protocol.BuildReadResponse("PV", "24.");
                Eq("02 50 56 32 34 2E 03 2D", Hex(r));
                string data = Pc410Protocol.ParseReadResponse(r, 0, r.Length, "PV");
                Eq("24.", data);
                True(Pc410Protocol.TryParseNumber(data, out double v) && Math.Abs(v - 24.0) < 1e-9, "24. parses as 24.0");
            });

            Run("Corrupted checksum is rejected", () => {
                var r = Pc410Protocol.BuildReadResponse("PV", "24.");
                r[r.Length - 1] ^= 0x01;
                Throws<Pc410ChecksumException>(() => Pc410Protocol.ParseReadResponse(r, 0, r.Length, "PV"));
            });

            Run("Write frame layout and checksum", () => {
                var f = Pc410Protocol.BuildWriteFrame(1, "OS", ">0002");
                Eq("<EOT>0011<STX>OS>0002<ETX>[" + f[f.Length - 1].ToString("X2") + "]", Pc410Protocol.Describe(f, 0, f.Length));
                byte bcc = 0;
                for (int i = 6; i < f.Length - 1; i++) bcc ^= f[i];
                Eq(bcc, f[f.Length - 1]);
            });

            Run("Frame finder skips garbage and waits for BCC", () => {
                var resp = Pc410Protocol.BuildReadResponse("SP", "150.0");
                var buf = new byte[64];
                buf[0] = 0x7F; buf[1] = 0x00;
                Array.Copy(resp, 0, buf, 2, resp.Length);
                Eq(-1, Pc410Protocol.FindCompleteReadResponse(buf, 2 + resp.Length - 1, out _));
                Eq(resp.Length, Pc410Protocol.FindCompleteReadResponse(buf, 2 + resp.Length, out int skip));
                Eq(2, skip);
            });

            Run("Number formatting", () => {
                Eq("1.5", Pc410Protocol.FormatNumber(1.5));
                Eq("150", Pc410Protocol.FormatNumber(150.0));
                Eq("1.25", Pc410Protocol.FormatNumber(1.25));
                Eq("0.33", Pc410Protocol.FormatNumber(0.3333));
                Eq("217.5", Pc410Protocol.FormatNumber(217.46, 1));
                Eq("-5", Pc410Protocol.FormatNumber(-5));
                Eq(">0002", Pc410Protocol.FormatHexWord(2));
                Eq(">ABCD", Pc410Protocol.FormatHexWord(0xABCD));
                True(Pc410Protocol.TryParseHexWord(">00ff", out int w) && w == 255, "hex word parse");
                True(Pc410Protocol.IsEnd(" end "), "END detection");
            });

            Run("OS word decoding", () => {
                Eq(ProgramState.Idle, Pc410Device.DecodeOs(0));
                Eq(ProgramState.Running, Pc410Device.DecodeOs(2));
                Eq(ProgramState.Hold, Pc410Device.DecodeOs(3));
                Eq(ProgramState.Hold, Pc410Device.DecodeOs(4));
            });

            Run("Client reads PV from simulator", () => {
                using var c = NewSim(out _);
                double pv = c.ReadNumber("PV");
                True(pv is > 15 and < 35, "ambient PV " + pv);
            });

            Run("Wrong address gives a timeout (silence)", () => {
                var sim = new SimulatedPc410(5);
                sim.Open();
                using var c = new Pc410Client(sim, 6) { ResponseTimeoutMs = 60, Retries = 0 };
                Throws<Pc410TimeoutException>(() => c.Read("PV"));
            });

            Run("Writing a read-only parameter is NAKed", () => {
                using var c = NewSim(out _);
                Throws<Pc410NakException>(() => c.Write("PV", "100"));
            });

            Run("Two controllers on one serial port share the port and its lock", () => {
                // Constructing a SerialPort doesn't open it, so no COM port is needed.
                var a = SharedSerialTransport.Acquire(new SerialSettings { PortName = "COM250" });
                var b = SharedSerialTransport.Acquire(new SerialSettings { PortName = "com250" });
                True(ReferenceEquals(a.BusLock, b.BusLock), "same bus lock");
                var ca = new Pc410Client(a, 1);
                var cb = new Pc410Client(b, 2);
                True(ReferenceEquals(ca.SyncRoot, cb.SyncRoot), "clients share SyncRoot");
                // A command for one controller (a Stop for the bed, say) makes the other's poll give way too.
                False(cb.CommandWaiting, "nothing waiting");
                using (ca.WaitingForBus()) True(cb.CommandWaiting && ca.CommandWaiting, "a command for either one is seen by both");
                False(cb.CommandWaiting, "done");
                Throws<InvalidOperationException>(() => SharedSerialTransport.Acquire(new SerialSettings { PortName = "COM250", BaudRate = 19200 }));
                a.Dispose();
                True(SharedSerialTransport.InUse("COM250"), "still held by the second handle");
                b.Dispose();
                True(!SharedSerialTransport.InUse("COM250"), "released with the last handle");
                var c = SharedSerialTransport.Acquire(new SerialSettings { PortName = "COM251" });
                var d = SharedSerialTransport.Acquire(new SerialSettings { PortName = "COM252" });
                True(!ReferenceEquals(c.BusLock, d.BusLock), "different ports, different locks");
                using (new Pc410Client(c, 1).WaitingForBus()) False(new Pc410Client(d, 1).CommandWaiting, "and their own waiting commands");
                c.Dispose();
                d.Dispose();
            });

            Run("RS485 echo is ignored", () => {
                var sim = new SimulatedPc410(1);
                var echo = new EchoTransport(sim);
                echo.Open();
                using var c = new Pc410Client(echo, 1) { ResponseTimeoutMs = 200, Retries = 0 };
                True(c.ReadNumber("PV") > 0, "read through echo");
                c.WriteNumber("SL", 50);
                Eq(50.0, c.ReadNumber("SL"));
            });

            Run("NAK reply to a read fails fast without retries", () => {
                var t = new ScriptedTransport(Pc410Protocol.NAK);
                t.Open();
                using var c = new Pc410Client(t, 1) { ResponseTimeoutMs = 400, Retries = 3 };
                var sw = System.Diagnostics.Stopwatch.StartNew();
                Throws<Pc410NakException>(() => c.Read("XX"));
                True(sw.ElapsedMilliseconds < 300, "took " + sw.ElapsedMilliseconds + " ms");
                Eq(1, t.Writes);
            });

            Run("Optional SE survives a single glitch", () => {
                using var c = NewSim(out var sim);
                var dev = new Pc410Device(c);
                dev.Start(0);
                Thread.Sleep(50);
                True(dev.ReadTelemetry().Segment.HasValue, "segment read");
                sim.Address = 2;                       // controller goes silent for one cycle
                try { dev.ReadTelemetry(); } catch (Pc410Exception) { }
                sim.Address = 1;
                True(dev.ReadTelemetry().Segment.HasValue, "segment still polled after glitch");
                dev.Stop();
            });

            Run("Profile upload / download round trip with verify", () => {
                using var c = NewSim(out _);
                var dev = new Pc410Device(c);
                var p = new ReflowProfile { Holdback = 5 };
                p.Steps.Add(new ProfileStep(1.25, 120, 30));
                p.Steps.Add(new ProfileStep(0.8, 183.5, 45));
                p.Steps.Add(new ProfileStep(2, 215, 10));
                var res = dev.UploadProfile(p, 4, UnusedStepMode.Zeros, true, null, CancellationToken.None);
                Eq(0, res.Warnings.Count);
                Eq(4, dev.ReadPattern());

                dev.SelectPattern(0);
                var back = dev.DownloadProfile(4, null, CancellationToken.None);
                Eq(3, back.Steps.Count);
                Eq(1.25, back.Steps[0].RampRate);
                Eq(183.5, back.Steps[1].Target);
                Eq(10, back.Steps[2].HoldSeconds);
                Eq(5.0, back.Holdback);
            });

            Run("Holdback is one setting for all patterns", () => {
                using var c = NewSim(out _);
                var dev = new Pc410Device(c);
                var p = new ReflowProfile { Holdback = 10 };
                p.Steps.Add(new ProfileStep(1, 100, 5));
                dev.UploadProfile(p, 0, UnusedStepMode.Zeros, true, null, CancellationToken.None);
                p.Holdback = 15;
                dev.UploadProfile(p, 1, UnusedStepMode.Zeros, true, null, CancellationToken.None);
                dev.SelectPattern(0);
                Eq(15.0, dev.ReadHoldback());
                Eq(20.0, dev.WriteHoldback(20));
                Eq(20.0, dev.ReadHoldback());
            });

            Run("A holdback the controller refuses leaves the pattern untouched", () => {
                using var c = NewSim(out var sim);
                var dev = new Pc410Device(c);
                var good = new ReflowProfile { Holdback = 5 };
                good.Steps.Add(new ProfileStep(1, 100, 5));
                dev.UploadProfile(good, 3, UnusedStepMode.Zeros, true, null, CancellationToken.None);

                Catch<ArgumentOutOfRangeException>(() => dev.WriteHoldback(0));
                sim.HoldbackMin = 3; // a controller with a higher minimum than ReflowLink's
                Catch<HoldbackRejectedException>(() => dev.WriteHoldback(2));
                var bad = new ReflowProfile { Holdback = 2 };
                bad.Steps.Add(new ProfileStep(2, 150, 30));
                var ex = Catch<ProfileRejectedException>(() => dev.UploadProfile(bad, 3, UnusedStepMode.Zeros, true, null, CancellationToken.None));
                True(!ex.PatternChanged, "pattern must not count as changed");
                Eq(5.0, dev.ReadHoldback());
                Eq(100.0, dev.DownloadProfile(3, null, CancellationToken.None).Steps[0].Target);
            });

            Run("Control settings: catalog is consistent", () => {
                Eq(TuningCatalog.All.Length, TuningCatalog.All.Select(p => p.Mnemonic).Distinct(StringComparer.Ordinal).Count());
                foreach (var p in TuningCatalog.All) True(p.InRange(p.Factory), p.Mnemonic + " factory value in range");
                True(TuningCatalog.Find("HB") != TuningCatalog.Find("Hb"), "HB (cutback) is not Hb (holdback)");
                Eq(null, TuningCatalog.Find("Hb"));
            });

            Run("Control settings are read, written and checked", () => {
                using var c = NewSim(out var sim);
                var dev = new Pc410Device(c);
                var snap = dev.ReadTuning(null, CancellationToken.None);
                Eq(10.0, snap[TuningCatalog.Proportional]);
                Eq(61.0, snap[TuningCatalog.Integral]);
                Eq(9.0, snap[TuningCatalog.Derivative]);
                Eq(3.0, snap[TuningCatalog.CycleTime]);
                Eq(false, snap.AutoTune == true);
                Eq(12.0, dev.WriteSetting(TuningCatalog.Proportional, 12));
                Eq(13.0, dev.WriteSetting(TuningCatalog.Proportional, 12.6)); // rounded to whole degrees, like the controller
                Eq(13.0, dev.ReadTuning(null, CancellationToken.None)[TuningCatalog.Proportional]);
                Catch<ArgumentOutOfRangeException>(() => dev.WriteSetting(TuningCatalog.SensorBreakPower, 150));
                sim.RefusedWrites.Add("TD");
                var ex = Catch<SettingRejectedException>(() => dev.WriteSetting(TuningCatalog.Derivative, 20));
                True(ex.Message.Contains("refused"), ex.Message);
                Eq(9.0, dev.ReadTuning(null, CancellationToken.None)[TuningCatalog.Derivative]);
                dev.Start(0);
                Catch<Pc410Exception>(() => dev.WriteSetting(TuningCatalog.Integral, 80));
                dev.Stop();
            });

            Run("Control settings a controller doesn't have cost one timeout only", () => {
                using var c = NewSim(out var sim);
                sim.MissingParameters.Add("SR");
                sim.MissingParameters.Add(TuningCatalog.AutoTune);
                var dev = new Pc410Device(c);
                var first = dev.ReadTuning(null, CancellationToken.None);
                Eq(null, first[TuningCatalog.SetpointRate]);
                Eq(null, first.AutoTune);
                Eq(10.0, first[TuningCatalog.Proportional]);
                var sw = System.Diagnostics.Stopwatch.StartNew();
                dev.ReadTuning(null, CancellationToken.None);
                True(sw.ElapsedMilliseconds < 250, "second read skips the missing parameters: " + sw.ElapsedMilliseconds + " ms");
                dev.Start(0); // no auto-tune parameter: starting isn't blocked
                dev.Stop();
            });

            Run("Auto-tune starts, blocks programs and finishes", () => {
                using var c = NewSim(out var sim);
                sim.AutoTuneSeconds = 0.3;
                var dev = new Pc410Device(c);
                Eq(false, dev.ReadAutoTune() == true);
                dev.SetAutoTune(true);
                Eq(true, dev.ReadAutoTune() == true);
                var ex = Catch<Pc410Exception>(() => dev.Start(0));
                True(ex.Message.Contains("Auto-tune"), ex.Message);
                ex = Catch<Pc410Exception>(() => dev.WriteSetting(TuningCatalog.Derivative, 12));
                True(ex.Message.Contains("Auto-tune"), ex.Message);
                Thread.Sleep(600);
                Eq(false, dev.ReadAutoTune() == true);
                Eq(12.0, dev.ReadTuning(null, CancellationToken.None)[TuningCatalog.Proportional]);
                dev.Start(0);
                Catch<Pc410Exception>(() => dev.SetAutoTune(true));
                dev.Stop();
            });

            Run("PID simulation reacts to P, I, D and the output limit", () => {
                var factory = PidSimulator.Run(10, 61, 9, 100, 1, 150);
                True(factory.SettleSeconds.HasValue, "factory values settle");
                True(factory.Overshoot < 10, "factory overshoot is moderate: " + factory.Overshoot);
                var tightP = PidSimulator.Run(2, 61, 9, 100, 1, 150);
                True(tightP.Swings > factory.Swings, "small P swings more");
                var wideP = PidSimulator.Run(40, 61, 9, 100, 1, 150);
                True(wideP.RampLag > factory.RampLag, "large P lags more");
                var longI = PidSimulator.Run(10, 600, 9, 100, 1, 150);
                True(longI.SettleSeconds == null || longI.SettleSeconds > factory.SettleSeconds, "long I settles later");
                var noD = PidSimulator.Run(10, 61, 1, 100, 1, 150);
                True(noD.Overshoot > factory.Overshoot, "less D overshoots more");
                var limited = PidSimulator.Run(10, 61, 9, 40, 1, 150);
                True(limited.RampLag > factory.RampLag + 5, "a low output limit can't follow the ramp");
            });

            Run("Bed heat: old profiles read the bed target as the IR target", () => {
                string path = Path.Combine(Path.GetTempPath(), "reflowlink_old" + ReflowProfile.FileExtension);
                File.WriteAllText(path, "<?xml version=\"1.0\"?><ReflowProfile version=\"1\"><Name>Old</Name><Holdback>5</Holdback>"
                    + "<Steps><Step ramp=\"1\" target=\"150\" hold=\"30\" /><Step ramp=\"0.5\" target=\"230\" hold=\"20\" /></Steps></ReflowProfile>");
                var p = ReflowProfile.Load(path);
                File.Delete(path);
                Eq(150.0, p.Steps[0].BedTarget);
                Eq(230.0, p.Steps[1].BedTarget);
                False(p.Steps[0].WaitForBed || p.Steps[0].WaitForIr, "no waits in old files");
                Eq(null, p.BedHoldback);
            });

            Run("Bed heat: profile fields round-trip and the bed copy uses bed targets", () => {
                var p = new ReflowProfile { Name = "Pair", Holdback = 5, BedHoldback = 8 };
                p.Steps.Add(new ProfileStep(1, 150, 30) { BedTarget = 120, WaitForBed = true });
                p.Steps.Add(new ProfileStep(0.5, 230, 20) { BedTarget = 180, WaitForIr = true });
                string path = Path.Combine(Path.GetTempPath(), "reflowlink_pair" + ReflowProfile.FileExtension);
                p.Save(path);
                var q = ReflowProfile.Load(path);
                File.Delete(path);
                Eq(120.0, q.Steps[0].BedTarget);
                Eq(180.0, q.Steps[1].BedTarget);
                True(q.Steps[0].WaitForBed && !q.Steps[0].WaitForIr, "step 1 waits for bed");
                True(q.Steps[1].WaitForIr && !q.Steps[1].WaitForBed, "step 2 waits for IR");
                Eq(8.0, q.BedHoldback);
                var bed = q.ForBed();
                Eq(180.0, bed.Steps[1].Target);
                Eq(0.5, bed.Steps[1].RampRate);
                Eq(20, bed.Steps[1].HoldSeconds);
                Eq(8.0, bed.Holdback);
                var errors = q.Validate(260, 150).ToList();
                True(errors.Any(e => e.Contains("bed target 180")), "bed limit checked: " + string.Join(" | ", errors));
            });

            Run("Bed heat: Wait for Bed / Wait for IR choices are remembered per pattern", () => {
                var p = new ReflowProfile { Holdback = 5, BedHoldback = 7 };
                p.Steps.Add(new ProfileStep(1, 150, 30) { WaitForBed = true });
                p.Steps.Add(new ProfileStep(1, 200, 30) { WaitForIr = true });
                p.Steps.Add(new ProfileStep(1, 230, 30) { WaitForBed = true, WaitForIr = true });
                var sync = PatternSync.From(4, p);
                True(sync.WaitForBed(1) && !sync.WaitForBed(2) && sync.WaitForBed(3), "wait for bed mask");
                True(!sync.WaitForIr(1) && sync.WaitForIr(2) && sync.WaitForIr(3), "wait for IR mask");
                Eq(7.0, sync.BedHoldback);
                var s = new AppSettings();
                s.SetSync(4, p);
                s.SetSync(4, p);
                Eq(1, s.PatternSyncs.Count);
                var read = new ReflowProfile();
                for (int i = 0; i < 3; i++) read.Steps.Add(new ProfileStep(1, 100, 10));
                s.SyncFor(4).ApplyTo(read);
                True(read.Steps[2].WaitForBed && read.Steps[2].WaitForIr && read.Steps[0].WaitForBed && !read.Steps[0].WaitForIr, "applied to a read profile");
            });

            Run("Bed heat: the heater at its set temperature first waits for the other, before the hold time", () => {
                var p = new ReflowProfile { Holdback = 5, BedHoldback = 5 };
                p.Steps.Add(new ProfileStep(1, 150, 30) { BedTarget = 120, WaitForBed = true });
                p.Steps.Add(new ProfileStep(1, 200, 30) { BedTarget = 160, WaitForIr = true });
                p.Steps.Add(new ProfileStep(1, 230, 30) { BedTarget = 180 });
                p.Steps.Add(new ProfileStep(1, 230, 30) { BedTarget = 180, WaitForBed = true, WaitForIr = true });
                var sync = PatternSync.From(0, p);
                double?[] irT = [150, 200, 230, 230], bedT = [120, 160, 180, 180];
                SyncSide Ir(ProgramState st, double pv, double sp, int? step) => new(st, pv, sp, step, step is int s ? irT[s - 1] : null);
                SyncSide Bed(ProgramState st, double pv, double sp, int? step) => new(st, pv, sp, step, step is int s ? bedT[s - 1] : null);
                var run = ProgramState.Running;
                // Step 1, Wait for Bed. The IR still ramping isn't held, however far the bed is behind.
                Eq((false, false), SyncCoordinator.Decide(sync, Ir(run, 140, 140, 1), Bed(run, 60, 80, 1)));
                // The IR at its set temperature (ramp done): held before its hold time while the bed is still ramping...
                Eq((true, false), SyncCoordinator.Decide(sync, Ir(run, 150, 150, 1), Bed(run, 100, 110, 1)));
                // ... or has finished its ramp but isn't within the bed holdback yet.
                Eq((true, false), SyncCoordinator.Decide(sync, Ir(run, 150, 150, 1), Bed(run, 110, 120, 1)));
                // An IR that went above its set temperature while waiting still waits.
                Eq((true, false), SyncCoordinator.Decide(sync, Ir(run, 158, 150, 1), Bed(run, 110, 120, 1)));
                // The bed is at its set temperature: the IR goes on, and both do the hold time.
                Eq((false, false), SyncCoordinator.Decide(sync, Ir(run, 150, 150, 1), Bed(run, 116, 120, 1)));
                // Once both were there, the step's hold time isn't interrupted again.
                Eq((false, false), SyncCoordinator.Decide(sync, Ir(run, 150, 150, 1), Bed(run, 110, 120, 1), syncedStep: 1));
                // Safety net: the IR already in step 2 while the bed is still in step 1.
                Eq((true, false), SyncCoordinator.Decide(sync, Ir(run, 150, 152, 2), Bed(run, 120, 120, 1)));
                // Step 1 has no Wait for IR: a bed that's there first doesn't wait...
                Eq((false, false), SyncCoordinator.Decide(sync, Ir(run, 140, 140, 1), Bed(run, 120, 120, 1)));
                // ... and with only Wait for Bed on the step, a bed that's ahead runs on independently.
                Eq((false, false), SyncCoordinator.Decide(sync, Ir(run, 140, 140, 1), Bed(run, 120, 121, 2)));
                // Step 2, Wait for IR: the bed at its set temperature waits for the IR, then goes on.
                Eq((false, true), SyncCoordinator.Decide(sync, Ir(run, 180, 180, 2), Bed(run, 160, 160, 2)));
                Eq((false, true), SyncCoordinator.Decide(sync, Ir(run, 190, 200, 2), Bed(run, 160, 160, 2)));
                Eq((false, false), SyncCoordinator.Decide(sync, Ir(run, 197, 200, 2), Bed(run, 160, 160, 2)));
                // The bed already in step 3 while the IR is in step 2.
                Eq((false, true), SyncCoordinator.Decide(sync, Ir(run, 190, 190, 2), Bed(run, 160, 162, 3)));
                // Step 3 has no waits.
                Eq((false, false), SyncCoordinator.Decide(sync, Ir(run, 230, 230, 3), Bed(run, 100, 150, 3)));
                // Step 4 has both: whichever is there first waits.
                Eq((true, false), SyncCoordinator.Decide(sync, Ir(run, 230, 230, 4), Bed(run, 170, 175, 4)));
                Eq((false, true), SyncCoordinator.Decide(sync, Ir(run, 225, 228, 4), Bed(run, 180, 180, 4)));
                Eq((false, false), SyncCoordinator.Decide(sync, Ir(run, 229, 230, 4), Bed(run, 179, 180, 4)));
                // The other one doesn't have to be in the same step yet: it's waited for until it has been there.
                Eq((true, false), SyncCoordinator.Decide(sync, Ir(run, 230, 230, 4), Bed(run, 180, 180, 3)));
                Eq((false, false), SyncCoordinator.Decide(sync, Ir(run, 228, 228, 4), Bed(run, 180, 180, 3)));
                Eq((false, true), SyncCoordinator.Decide(sync, Ir(run, 140, 140, 1), Bed(run, 160, 160, 2)));
                // Two steps ahead, past one it should have waited in.
                Eq((false, true), SyncCoordinator.Decide(sync, Ir(run, 140, 140, 1), Bed(run, 170, 172, 3)));
                // One controller finished or stopped: never hold the other.
                Eq((false, false), SyncCoordinator.Decide(sync, Ir(run, 150, 152, 2), Bed(ProgramState.Idle, 120, 120, null)));
                // Steps not reported: can't apply per-step choices.
                Eq((false, false), SyncCoordinator.Decide(sync, Ir(run, 150, 150, null), Bed(run, 100, 110, null)));
                // A pattern saved without targets (before 2.1): only the safety net.
                Eq((false, false), SyncCoordinator.Decide(sync, new SyncSide(run, 150, 150, 1), new SyncSide(run, 100, 110, 1)));
                Eq((true, false), SyncCoordinator.Decide(sync, new SyncSide(run, 150, 152, 2), new SyncSide(run, 100, 110, 1)));
            });

            Run("Bed heat: a pattern is written to and read from both controllers", () => {
                using var ci = NewSim(out _);
                using var cb = NewSim(out _);
                var ir = new Pc410Device(ci);
                var bed = new Pc410Device(cb);
                var p = new ReflowProfile { Holdback = 5, BedHoldback = 9 };
                p.Steps.Add(new ProfileStep(1, 150, 30) { BedTarget = 120 });
                p.Steps.Add(new ProfileStep(0.5, 230, 20) { BedTarget = 180 });
                PatternPair.Write(ir, bed, p, 3, UnusedStepMode.Zeros, true, null, CancellationToken.None);
                Eq("230.0", ci.Read("l2"));
                Eq("180.0", cb.Read("l2"));
                Eq(9.0, bed.ReadHoldback());
                var read = PatternPair.Read(ir, bed, 3, null, CancellationToken.None);
                Eq(0, read.Warnings.Count);
                Eq(120.0, read.Profile.Steps[0].BedTarget);
                Eq(230.0, read.Profile.Steps[1].Target);
                Eq(9.0, read.Profile.BedHoldback);
                // A bed pattern with different timing is reported.
                cb.Write("ch", "3");
                cb.Write("t1", "45");
                read = PatternPair.Read(ir, bed, 3, null, CancellationToken.None);
                True(read.Warnings.Count == 1 && read.Warnings[0].Contains("Step 1"), string.Join(" | ", read.Warnings));
            });

            Run("Bed heat: limits of both controllers are checked before anything is written", () => {
                using var ci = NewSim(out _);
                var simBed = new SimulatedPc410(1, 1, null, 150);
                simBed.Open();
                using var cb = new Pc410Client(simBed, 1) { ResponseTimeoutMs = 150, Retries = 1 };
                var ir = new Pc410Device(ci);
                var bed = new Pc410Device(cb);
                var p = new ReflowProfile();
                p.Steps.Add(new ProfileStep(1, 200, 10) { BedTarget = 180 });
                var ex = Catch<ProfileRejectedException>(() => PatternPair.Write(ir, bed, p, 2, UnusedStepMode.Zeros, true, null, CancellationToken.None));
                False(ex.PatternChanged, "nothing written");
                True(ex.Issues[0].StartsWith(PatternPair.BedPrefix), ex.Issues[0]);
                ci.Write("ch", "2");
                Eq("0.0", ci.Read("l1")); // the IR pattern wasn't touched either
            });

            Run("Bed heat: a bed refusal after the IR was written blocks the pattern", () => {
                using var ci = NewSim(out _);
                using var cb = NewSim(out var simBed);
                var ir = new Pc410Device(ci);
                var bed = new Pc410Device(cb);
                simBed.RefusedWrites.Add("l2");
                var p = new ReflowProfile();
                p.Steps.Add(new ProfileStep(1, 150, 10));
                p.Steps.Add(new ProfileStep(1, 200, 10));
                var ex = Catch<ProfileRejectedException>(() => PatternPair.Write(ir, bed, p, 5, UnusedStepMode.Zeros, true, null, CancellationToken.None));
                True(ex.PatternChanged, "the pair no longer matches");
                True(ex.Issues[0].StartsWith(PatternPair.BedPrefix), ex.Issues[0]);
            });

            Run("Bed heat: both start together, and the IR is stopped if the bed can't start", () => {
                using var ci = NewSim(out _);
                using var cb = NewSim(out var simBed);
                var ir = new Pc410Device(ci);
                var bed = new Pc410Device(cb);
                var p = new ReflowProfile();
                p.Steps.Add(new ProfileStep(1, 150, 600));
                PatternPair.Write(ir, bed, p, 1, UnusedStepMode.Zeros, true, null, CancellationToken.None);
                PatternPair.Check(ir, bed, 1, 260, 260, null, CancellationToken.None);
                PatternPair.Start(ir, bed, 1);
                Eq(ProgramState.Running, ir.ReadState());
                Eq(ProgramState.Running, bed.ReadState());
                PatternPair.Hold(ir, bed);
                Eq(ProgramState.Hold, bed.ReadState());
                PatternPair.Stop(ir, bed);
                Eq(ProgramState.Idle, ir.ReadState());
                Eq(ProgramState.Idle, bed.ReadState());

                simBed.RefusedWrites.Add("OS");
                var ex = Catch<Pc410Exception>(() => PatternPair.Start(ir, bed, 1));
                True(ex.Message.Contains("stopped again"), ex.Message);
                Eq(ProgramState.Idle, ir.ReadState());
            });

            Run("Bed heat: resume never restarts an idle controller, and hold skips idle ones", () => {
                using var ci = NewSim(out _);
                using var cb = NewSim(out _);
                var ir = new Pc410Device(ci);
                var bed = new Pc410Device(cb);
                False(ir.ResumeIfHeld(), "nothing to resume");
                Eq(ProgramState.Idle, ir.ReadState());
                bed.Start(0);
                PatternPair.Hold(ir, bed); // the IR is idle: only the bed is held, without an error
                Eq(ProgramState.Idle, ir.ReadState());
                Eq(ProgramState.Hold, bed.ReadState());
                PatternPair.Resume(ir, bed);
                Eq(ProgramState.Idle, ir.ReadState());
                Eq(ProgramState.Running, bed.ReadState());
                bed.Stop();
            });

            Run("Bed heat: a start is refused when the two patterns differ", () => {
                using var ci = NewSim(out _);
                using var cb = NewSim(out _);
                var ir = new Pc410Device(ci);
                var bed = new Pc410Device(cb);
                var p = new ReflowProfile();
                p.Steps.Add(new ProfileStep(1, 150, 30));
                p.Steps.Add(new ProfileStep(1, 180, 30));
                ir.UploadProfile(p, 4, UnusedStepMode.Zeros, true, null, CancellationToken.None); // written with bed heat off
                var one = new ReflowProfile();
                one.Steps.Add(new ProfileStep(1, 150, 30));
                bed.UploadProfile(one, 4, UnusedStepMode.Zeros, true, null, CancellationToken.None);
                var ex = Catch<ProfileRejectedException>(() => PatternPair.Check(ir, bed, 4, 260, 260, null, CancellationToken.None));
                False(ex.PatternChanged, "nothing changed");
                True(ex.Issues.Any(i => i.Contains(" in this pattern and the IR controller ")), string.Join(" | ", ex.Issues));
            });

            Run("Bed heat: nothing is written while either controller runs a program", () => {
                using var ci = NewSim(out _);
                using var cb = NewSim(out _);
                var ir = new Pc410Device(ci);
                var bed = new Pc410Device(cb);
                bed.Start(0);
                var p = new ReflowProfile();
                p.Steps.Add(new ProfileStep(1, 150, 30));
                Catch<Pc410Exception>(() => PatternPair.Write(ir, bed, p, 6, UnusedStepMode.Zeros, true, null, CancellationToken.None));
                ci.Write("ch", "6");
                Eq("0.0", ci.Read("l1"));
                bed.Stop();
            });

            Run("Bed heat: a failed IR start stops both again", () => {
                using var ci = NewSim(out var simIr);
                using var cb = NewSim(out _);
                var ir = new Pc410Device(ci);
                var bed = new Pc410Device(cb);
                simIr.RefusedWrites.Add("OS");
                var ex = Catch<Pc410Exception>(() => PatternPair.Start(ir, bed, 0));
                True(ex.Message.Contains("Top IR"), ex.Message);
                Eq(ProgramState.Idle, bed.ReadState());
            });

            Run("Bed heat: operations on both connected controllers don't deadlock", () => {
                var ir = new DeviceService();
                var bed = new DeviceService();
                try {
                    var options = new ConnectionOptions { UseSimulator = true, Address = 1, PollIntervalMs = 200 };
                    True(ir.ConnectAsync(options).Wait(10000), "IR connected");
                    True(bed.ConnectAsync(options).Wait(10000), "bed connected");
                    var p = new ReflowProfile { Holdback = 5, BedHoldback = 6 };
                    p.Steps.Add(new ProfileStep(1, 150, 30) { BedTarget = 120 });
                    for (int i = 0; i < 5; i++) {
                        var write = DeviceService.RunBothAsync(ir, bed, (a, b) => PatternPair.Write(a, b, p, 2, UnusedStepMode.Zeros, true, null, CancellationToken.None));
                        True(write.Wait(15000), "pair write finished (attempt " + (i + 1) + ")");
                        var read = DeviceService.RunBothAsync(ir, bed, (a, b) => PatternPair.Read(a, b, 2, null, CancellationToken.None));
                        True(read.Wait(15000), "pair read finished");
                        Eq(120.0, read.Result.Profile.Steps[0].BedTarget);
                    }
                } finally {
                    ir.Dispose();
                    bed.Dispose();
                }
            });

            Run("Bed heat: bed settings are sanitised and give their own connection", () => {
                var s = new AppSettings();
                s.Bed.Address = 300;
                s.Bed.MaxTemperature = -5;
                s.Bed.PortName = "COM7";
                s.Bed.RampUnit = RampUnit.PerMinute;
                s.Sanitize();
                Eq(1, s.Bed.Address);
                Eq(260.0, s.Bed.MaxTemperature);
                var o = s.Bed.Connection();
                Eq("COM7", o.PortName);
                Eq(RampUnit.PerMinute, o.Units.Ramp);
                Eq(DwellUnit.Seconds, o.Units.Dwell);
                False(s.Bed.Enabled, "off by default");
            });

            Run("Single PC410: A2 and P2 frames are byte for byte as expected", () => {
                // EOT "0011" STX "A2001" ETX 'A' switches the bed on, and "A2500" ETX 'E' switches it off.
                Eq("04 30 30 31 31 02 41 32 30 30 31 03 41", Hex(Pc410Protocol.BuildWriteFrame(1, Pc410Device.BedAlarm, Pc410Device.BedOnValue)));
                Eq("04 30 30 31 31 02 41 32 35 30 30 03 45", Hex(Pc410Protocol.BuildWriteFrame(1, Pc410Device.BedAlarm, Pc410Device.BedOffValue)));
                Eq("04 30 30 31 31 50 32 05", Hex(Pc410Protocol.BuildReadFrame(1, Pc410Device.BedInput)));
            });

            Run("Single PC410: bed settings migrate from 2.0.0 and keep the old flag in step", () => {
                var s = new AppSettings();
                s.Bed.Enabled = true; // a 2.0.0 file with "Use Bed Heat Control" on
                s.Sanitize();
                Eq(BedMode.SecondPc410, s.Bed.Mode);
                var t = new AppSettings();
                t.Bed.Mode = BedMode.SinglePc410;
                t.Bed.Switching.CycleSeconds = 1;
                t.Sanitize();
                Eq(BedMode.SinglePc410, t.Bed.Mode);
                False(t.Bed.Enabled, "2.0.0 must not mistake a single PC410 for a second one");
                Eq(4.0, t.Bed.Switching.CycleSeconds);
                Eq(BedMode.None, new AppSettings().Sanitize().Bed.Mode);
            });

            Run("Single PC410: bed targets are kept per pattern and only restored onto the same profile", () => {
                var p = new ReflowProfile { BedHoldback = 7 };
                p.Steps.Add(new ProfileStep(1.0, 120, 30) { BedTarget = 100, WaitForBed = true });
                p.Steps.Add(new ProfileStep(0.5, 160, 40) { BedTarget = 135.5 });
                var sync = PatternSync.From(3, p);
                True(sync.HasTargets, "targets saved");
                Eq("120;160", sync.IrTargetList);
                Eq("100;135.5", sync.BedTargetList);
                // Read back from the controller: no bed targets there.
                var read = new ReflowProfile();
                read.Steps.Add(new ProfileStep(1.0, 120, 30));
                read.Steps.Add(new ProfileStep(0.5, 160, 40));
                True(sync.ApplyTo(read, true), "restored");
                Eq(135.5, read.Steps[1].BedTarget);
                Eq(7.0, read.BedHoldback);
                True(read.Steps[0].WaitForBed, "wait restored");
                // Pattern changed on the front panel: the bed targets don't belong to it any more.
                read.Steps[1].Target = 170;
                False(sync.Matches(read), "changed pattern");
                False(sync.ApplyTo(read, true), "not restored onto a changed pattern");
                False(new PatternSync { Steps = 2 }.HasTargets, "saved before 2.1: no targets");
            });

            Run("Two PC410s: a pattern changed on the controllers is not started under the profile's name", () => {
                var p = new ReflowProfile();
                p.Steps.Add(new ProfileStep(1.0, 30, 0) { BedTarget = 30 });
                p.Steps.Add(new ProfileStep(0.8, 35, 0) { BedTarget = 35 });
                var sync = PatternSync.From(0, p);
                var read = new ReflowProfile();
                read.Steps.Add(new ProfileStep(1.0, 30, 0) { BedTarget = 30 });
                read.Steps.Add(new ProfileStep(0.8, 35.4, 0) { BedTarget = 35 });
                True(sync.MatchesPair(read), "same profile, whole degrees");
                // 2026-12-08: a settings import on the IR controller replaced its pattern 0; same ramps and holds.
                read.Steps[0].Target = 100;
                False(sync.MatchesPair(read), "IR targets changed");
                read.Steps[0].Target = 30;
                read.Steps[1].BedTarget = 55;
                False(sync.MatchesPair(read), "bed targets changed");
                False(new PatternSync { Steps = 2 }.MatchesPair(read), "nothing saved: no match");
            });

            Run("Single PC410: the bed setpoint follows the IR program step by step", () => {
                var plan = new BedPlan([120, 160, 205], [100, 130, 150], irStart: 25, bedStart: 25);
                Eq(25.0, plan.SetpointAt(1, 25));
                Eq(62.5, plan.SetpointAt(1, 72.5));   // halfway up the IR ramp, halfway to the bed target
                Eq(100.0, plan.SetpointAt(1, 120));   // IR holding: bed holds its target
                Eq(115.0, plan.SetpointAt(2, 140));
                Eq(150.0, plan.SetpointAt(3, null));  // no IR setpoint reported: the step's bed target
                Eq(100.0, plan.SetpointAt(1, 400));   // never beyond the step's target
                var flat = new BedPlan([120, 120], [100, 140], 25, 25);
                Eq(140.0, flat.SetpointAt(2, 120));   // IR doesn't move in step 2: the bed goes straight to its target
            });

            Run("Single PC410: ReflowLink runs the bed's own program (ramps, holds, holdback, hold)", () => {
                var plan = new BedPlan([150, 200], [100, 140], irStart: 25, bedStart: 30, bedRamps: [0.5, 2], holds: [20, 10], holdback: 5);
                True(plan.OwnProgram, "own program");
                Eq(30.0, plan.Setpoint);
                plan.Advance(40, 30, false);
                Eq(50.0, plan.Setpoint);              // 0.5 °C/s, whatever the IR does
                plan.Advance(10, 40, false);
                Eq(50.0, plan.Setpoint);              // the bed is 10 °C behind: holdback, like the PC410
                plan.Advance(2, 60, false);
                Eq(51.0, plan.Setpoint);              // a bed ahead of the ramp doesn't stop it
                plan.Advance(-2, 50, false);          // (no time: nothing moves)
                Eq(51.0, plan.Setpoint);
                plan.Advance(10, 51, true);
                Eq(51.0, plan.Setpoint);              // held (Hold, or Wait for IR)
                plan.Advance(98, 51, false);
                Eq(100.0, plan.Setpoint);
                True(plan.Step == 1 && plan.Holding, "reached step 1's target, holding");
                Eq(100.0, plan.SetpointAt(1, 150));
                plan.Advance(25, 100, false);         // 20 s hold, then 5 s of step 2 at 2 °C/s
                Eq(2, plan.Step);
                Eq(110.0, plan.Setpoint);
                plan.Advance(15, 110, false);
                True(plan.Holding && Math.Abs(plan.Setpoint - 140) < 1e-9, "step 2 reached");
                plan.Advance(10, 140, false);
                True(plan.Finished, "last hold done");
                Eq(140.0, plan.SetpointAt(2, 200));
                // Wait for IR: at its set temperature the bed waits before the hold time, and with no hold time before the next step.
                var gated = new BedPlan([150, 160], [100, 110], 25, 90, [1.0, 1.0], [0.0, 10.0]);
                bool irThere = false;
                gated.Advance(30, 90, false, s => irThere);
                True(gated.Step == 1 && gated.Holding && Math.Abs(gated.Setpoint - 100) < 1e-9, "waits at the end of step 1");
                gated.Advance(30, 100, false, s => irThere);
                Eq(1, gated.Step);
                irThere = true;
                gated.Advance(2, 100, false, s => irThere);
                True(gated.Step == 2 && Math.Abs(gated.Setpoint - 102) < 1e-9, "goes on once the IR is there");
                gated.Advance(8, 102, false, s => false);
                True(gated.Holding && Math.Abs(gated.Setpoint - 110) < 1e-9, "step 2's set temperature");
                gated.Advance(20, 110, false, s => false);
                False(gated.Finished, "its hold time doesn't start while waiting");
                gated.Advance(20, 110, false, s => true);
                True(gated.Finished, "then the hold time");
                var down = new BedPlan([150], [60], 25, 100, [1.0], [0.0]);
                down.Advance(20, 100, false);
                Eq(80.0, down.Setpoint);              // down to a lower temperature too
                False(new BedPlan([150], [120], 25, 25).OwnProgram, "without ramps the bed follows the IR");

                // No controller stores the bed's ramps with a single PC410: they're kept per pattern, with the holds.
                var settings = new AppSettings();
                var p = new ReflowProfile();
                p.Steps.Add(new ProfileStep(1, 150, 30) { BedTarget = 120, BedRampRate = 0.0167 });
                p.Steps.Add(new ProfileStep(2, 200, 0) { BedTarget = 130, BedRampRate = 0.5 });
                settings.SetSync(3, p);
                var sync = settings.SyncFor(3);
                True(sync.HasBedProgram, "bed program saved");
                Eq(0.0167, sync.BedRamps[0]);
                Eq(30.0, sync.Holds[0]);
                True(BedPlan.From(sync, 25, 25).OwnProgram, "used for the run");
                var read = p.Clone();
                foreach (var s in read.Steps) s.BedRampRate = s.RampRate;
                True(sync.ApplyTo(read, true), "applied");
                Eq(0.0167, read.Steps[0].BedRampRate);
                Eq(0.5, read.Steps[1].BedRampRate);
                // Written by an older version: no ramps saved, so the bed follows the IR program as before.
                var old = new PatternSync { Steps = 1, IrTargetList = "150", BedTargetList = "120" };
                True(old.HasTargets && !old.HasBedProgram, "older pattern");
                False(BedPlan.From(old, 25, 25).OwnProgram, "follows the IR");
            });

            Run("Planned paths: each heater has its own ramps, and the waits line the steps up", () => {
                var p = new ReflowProfile();
                p.Steps.Add(new ProfileStep(1, 125, 10) { BedTarget = 75, BedRampRate = 0.25 }); // IR 100 s, bed 200 s
                p.Steps.Add(new ProfileStep(1, 135, 0) { BedTarget = 85, BedRampRate = 1 });     // both 10 s
                var (ir, bed) = ProfileMath.BuildPairedCurves(p, 25, 25);
                Eq(120.0, ir.TotalSeconds);   // without waits each runs on its own: the bed ends 100 s later
                Eq(220.0, bed.TotalSeconds);
                Eq(110.0, ir.StepStarts[1]);
                Eq(210.0, bed.StepStarts[1]);
                p.Steps[0].WaitForBed = true;
                (ir, bed) = ProfileMath.BuildPairedCurves(p, 25, 25);
                Eq(210.0, ir.Points[2].Time); // the IR stays at 125 °C until the bed is at 75 °C (200 s), then the 10 s hold time
                Eq(210.0, ir.StepStarts[1]);
                Eq(210.0, bed.StepStarts[1]);
                Eq(220.0, ir.TotalSeconds);
                Eq(220.0, bed.TotalSeconds);
                var times = ProfileMath.RampTimes(p, 25, 25);
                Eq(100.0, times[0].Ir);
                Eq(200.0, times[0].Bed);
                // The other way round: the bed waits for a slower IR.
                var q = new ReflowProfile();
                q.Steps.Add(new ProfileStep(0.5, 75, 0) { BedTarget = 75, BedRampRate = 2, WaitForIr = true });
                q.Steps.Add(new ProfileStep(1, 85, 0) { BedTarget = 85, BedRampRate = 1 });
                (ir, bed) = ProfileMath.BuildPairedCurves(q, 25, 25);
                Eq(100.0, bed.StepStarts[1]);
                Eq(110.0, bed.TotalSeconds);
                // A single PC410 pattern from an older version: the bed follows the IR.
                var (_, follows) = ProfileMath.BuildRunCurves(p, 25, 25, true);
                Eq(100.0, follows.Points[1].Time); // reaches 75 °C when the IR reaches 125 °C
            });

            Run("Single PC410: regulator and time proportioning", () => {
                var r = new BedRegulator { Band = 10, IntegralSeconds = 0 };
                Eq(50.0, r.Update(100, 95, 1));
                Eq(0.0, r.Update(100, 101, 1));
                Eq(100.0, r.Update(100, 70, 1));
                var pi = new BedRegulator { Band = 10, IntegralSeconds = 100 };
                double first = pi.Update(100, 99, 10), later = 0;
                for (int i = 0; i < 20; i++) later = pi.Update(100, 99, 10);
                True(later > first, "the integral builds up a remaining offset");
                var tp = new TimeProportioner { CycleSeconds = 10, MinSwitchSeconds = 1 };
                True(tp.On(0, 40) && tp.On(3.9, 40), "on for the first 40 % of the cycle");
                False(tp.On(4.1, 40) || tp.On(9.9, 40), "off for the rest");
                True(tp.On(10.2, 40), "next cycle starts on");
                var tp2 = new TimeProportioner { CycleSeconds = 10, MinSwitchSeconds = 1 };
                False(tp2.On(0, 5), "a pulse shorter than the minimum is dropped");
                var tp3 = new TimeProportioner { CycleSeconds = 10, MinSwitchSeconds = 1 };
                True(tp3.On(0, 95) && tp3.On(9.6, 95), "a gap shorter than the minimum is filled");
            });

            Run("Single PC410: the bed stays off whenever it can't be regulated", () => {
                var plan = new BedPlan([150], [120], 25, 25);
                Eq("Not connected", BedSwitchController.Decide(false, true, false, plan, 1, 80, 260));
                Eq("Stopped", BedSwitchController.Decide(true, true, true, plan, 1, 80, 260));
                Eq("Idle", BedSwitchController.Decide(true, false, false, plan, 1, 80, 260));
                Eq("No bed targets", BedSwitchController.Decide(true, true, false, null, 1, 80, 260));
                Eq("No bed reading (P2)", BedSwitchController.Decide(true, true, false, plan, 1, null, 260));
                Eq("Step not reported", BedSwitchController.Decide(true, true, false, plan, null, 80, 260));
                Eq("Above 260 °C limit", BedSwitchController.Decide(true, true, false, plan, 1, 261, 260));
                Eq(null, BedSwitchController.Decide(true, true, false, plan, 1, 80, 260));
            });

            Run("Single PC410: simulator gates the bed through OUT2 like a high alarm", () => {
                using var c = NewSim(out var sim);
                sim.BedCeiling = 150;
                False(sim.Out2, "A2 = 500 at power-up: OUT2 open");
                double start = sim.BedTemperature;
                sim.Advance(60);
                True(Math.Abs(sim.BedTemperature - start) < 0.5, "no heat while OUT2 is open");
                c.Write(Pc410Device.BedAlarm, Pc410Device.BedOnValue);
                True(sim.Out2, "A2 = 001: PV above the alarm, OUT2 closed");
                sim.Advance(120);
                True(sim.BedTemperature > start + 40, "bed heats through OUT2");
                sim.Advance(1200);
                True(sim.BedTemperature < 152, "the bed controller behind OUT2 still limits it");
                c.Write(Pc410Device.BedAlarm, Pc410Device.BedOffValue);
                False(sim.Out2, "A2 = 500: OUT2 open again");
                Eq(500.0, c.ReadNumber(Pc410Device.BedAlarm));
                True(c.ReadNumber(Pc410Device.BedInput) > 100, "P2 reads the bed");
            });

            Run("Single PC410: P2 and A2 are polled, and a missing IN2 stops costing time", () => {
                using var c = NewSim(out var sim);
                var dev = new Pc410Device(c);
                var t0 = dev.ReadTelemetry(in2: true, alarm2: true);
                True(t0.Pv2.HasValue && t0.Alarm2 == 500, "P2 and A2 on the first poll");
                var t1 = dev.ReadTelemetry(in2: true, alarm2: true);
                True(t1.Pv2.HasValue && !t1.Alarm2.HasValue, "A2 only every other poll");
                False(dev.ReadTelemetry().Pv2.HasValue, "not read unless asked for");
                sim.HideBedInput = true;
                for (int i = 0; i < 4; i++) dev.ReadTelemetry(in2: true, alarm2: true);
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var t = dev.ReadTelemetry(in2: true, alarm2: true);
                False(t.Pv2.HasValue, "no bed reading");
                True(sw.ElapsedMilliseconds < 150, "given up after repeated misses");
            });

            Run("Single PC410: ReflowLink switches the bed through OUT2 during a run and off at the end", () => {
                var settings = new AppSettings();
                settings.Bed.Mode = BedMode.SinglePc410;
                settings.Bed.Switching.CycleSeconds = 4;
                var prof = new ReflowProfile();
                prof.Steps.Add(new ProfileStep(1.5, 120, 20) { BedTarget = 110 });
                prof.Steps.Add(new ProfileStep(0.8, 160, 40) { BedTarget = 120 });
                prof.Steps.Add(new ProfileStep(1.0, 205, 20) { BedTarget = 130 });
                settings.SetSync(0, prof); // the simulator's demo pattern 0 has the same IR steps
                var device = new DeviceService();
                try {
                    device.ConnectAsync(new ConnectionOptions { UseSimulator = true, SimulatorSpeed = 10, PollIntervalMs = 200 }).Wait();
                    var sim = (SimulatedPc410)device.RunAsync(d => d.Client.Transport).Result;
                    device.ReadIn2 = device.ReadAlarm2 = true;
                    // A bed left switched on (another program, a crash) is switched off while no program runs.
                    device.RunAsync(d => d.SetBedSwitch(true)).Wait();
                    True(sim.Out2, "left on");
                    var ctl = new BedSwitchController(device, settings) { Enabled = true, KnownPattern = slot => slot == 0 ? prof : null };
                    True(WaitFor(() => !sim.Out2, 5000), "switched off while idle");
                    int writesIdle = ctl.SessionWrites;

                    device.RunAsync(d => d.Start(0)).Wait();
                    True(WaitFor(() => ctl.Plan != null, 5000), "the plan saved with pattern 0 is used for a front-panel style start of a checked pattern");
                    True(WaitFor(() => sim.Out2, 8000), "bed switched on while it's below its setpoint");
                    True(WaitFor(() => ctl.Setpoint.HasValue && ctl.BedTemperature.HasValue, 2000), "regulating");
                    Thread.Sleep(1500);
                    True(ctl.SessionWrites - writesIdle < 30, "only state changes are written");

                    ctl.Stop();
                    device.RunAsync(d => d.Stop()).Wait();
                    True(WaitFor(() => !sim.Out2, 5000), "Stop switches the bed off");
                    Thread.Sleep(800);
                    False(sim.Out2, "and it stays off");
                    True(ctl.Reason is "Stopped" or "Idle", "reason: " + ctl.Reason);
                } finally {
                    device.Dispose();
                }
            });

            Run("Single PC410: the bed offset is added to the IN2 (P2) reading", () => {
                var settings = new AppSettings();
                settings.Bed.Mode = BedMode.SinglePc410;
                settings.Bed.Switching.TemperatureOffset = -7.5;
                var device = new DeviceService();
                try {
                    device.ConnectAsync(new ConnectionOptions { UseSimulator = true, PollIntervalMs = 200 }).Wait();
                    device.ReadIn2 = device.ReadAlarm2 = true;
                    var ctl = new BedSwitchController(device, settings) { Enabled = true };
                    True(WaitFor(() => ctl.BedTemperature.HasValue && device.Last?.Pv2 != null, 5000), "bed read");
                    double raw = device.Last.Pv2.Value;
                    True(WaitFor(() => Math.Abs(ctl.BedTemperature.Value - (device.Last.Pv2.Value - 7.5)) < 0.05, 3000),
                        $"P2 {raw:0.0} gives bed {ctl.BedTemperature:0.0}");
                    True(WaitFor(() => ctl.Last?.Pv is double pv && Math.Abs(pv - (device.Last.Pv2.Value - 7.5)) < 0.05, 3000),
                        "the bed telemetry (Dashboard, log) carries the corrected value");

                    // The bed limit goes by the corrected temperature: here IN2 is below the limit, the bed above it.
                    settings.Bed.MaxTemperature = raw + 10;
                    settings.Bed.Switching.TemperatureOffset = 15;
                    settings.SetSync(0, SlowBed());
                    device.RunAsync(d => d.Start(0)).Wait();
                    ctl.Begin(BedPlan.From(settings.SyncFor(0), 25, 25));
                    True(WaitFor(() => ctl.Reason.StartsWith("Above"), 5000), "above the limit: " + ctl.Reason);
                    False(ctl.WantOn, "OUT2 stays off");
                } finally {
                    device.Dispose();
                }
            });

            Run("Single PC410: an unchecked front-panel start and a run already going don't heat the bed", () => {
                var settings = new AppSettings();
                settings.Bed.Mode = BedMode.SinglePc410;
                var prof = new ReflowProfile();
                prof.Steps.Add(new ProfileStep(1.5, 120, 20) { BedTarget = 110 });
                prof.Steps.Add(new ProfileStep(0.8, 160, 40) { BedTarget = 120 });
                prof.Steps.Add(new ProfileStep(1.0, 205, 20) { BedTarget = 130 });
                settings.SetSync(0, prof);
                var device = new DeviceService();
                try {
                    device.ConnectAsync(new ConnectionOptions { UseSimulator = true, SimulatorSpeed = 10, PollIntervalMs = 200 }).Wait();
                    var sim = (SimulatedPc410)device.RunAsync(d => d.Client.Transport).Result;
                    device.ReadIn2 = device.ReadAlarm2 = true;
                    // The pattern wasn't read or written this session: its saved bed targets can't be trusted.
                    var ctl = new BedSwitchController(device, settings) { Enabled = true, KnownPattern = slot => null };
                    Thread.Sleep(600);
                    device.RunAsync(d => d.Start(0)).Wait();
                    True(WaitFor(() => ctl.Reason == "Pattern not checked", 5000), "reason: " + ctl.Reason);
                    Thread.Sleep(1000);
                    False(sim.Out2, "bed stays off");
                    Eq(null, ctl.Plan);
                    // Bed control switched on while that run goes on: it waits for the next run.
                    ctl.Enabled = false;
                    ctl.KnownPattern = slot => prof;
                    ctl.Enabled = true;
                    True(WaitFor(() => ctl.Reason == "From the next run", 5000), "reason: " + ctl.Reason);
                    False(sim.Out2, "still off");
                    True(ctl.SwitchOffAsync().Result, "switch-off confirmed by reading A2 back");
                    False(sim.Out2, "off");
                    device.RunAsync(d => d.Stop()).Wait();
                } finally {
                    device.Dispose();
                }
            });

            Run("IN2 readings: polled only where they apply, and logged as information", () => {
                var s = new AppSettings();
                var ir = new DeviceService();
                var bed = new DeviceService();
                var st = new ReflowLink.UI.AppState(s, ir, bed);
                False(ir.ReadIn2 || ir.ReadAlarm2 || bed.ReadIn2, "nothing extra by default");
                s.ReadIn2 = true;
                s.Bed.ReadIn2 = true;
                st.ApplyBedMode();
                True(st.IrIn2Shown && ir.ReadIn2 && !ir.ReadAlarm2, "Top IR only: IN2 (Top IR) is read, A2 isn't");
                False(st.BedIn2Shown || bed.ReadIn2, "no second PC410: IN2 (Bed Heat) can't be on");
                s.Bed.Mode = BedMode.SinglePc410;
                s.ReadIn2 = false;
                st.ApplyBedMode();
                True(ir.ReadIn2 && ir.ReadAlarm2, "single PC410: IN2 and A2 always read, whatever the setting");
                False(st.IrIn2Shown || st.BedIn2Shown, "single PC410: IN2 is the bed temperature, not an extra line");
                s.Bed.Mode = BedMode.SecondPc410;
                st.ApplyBedMode();
                True(st.BedIn2Shown && bed.ReadIn2 && !ir.ReadIn2, "second PC410: its IN2 can be shown");

                string folder = Path.Combine(Path.GetTempPath(), "reflowlink_in2_test");
                using var rec = new CsvRecorder(folder, "in2", withIrIn2: true);
                rec.Write(new Telemetry { Time = DateTime.Now, Pv = 150, Pv2 = 98.25, State = ProgramState.Running });
                string path = rec.FilePath;
                rec.Dispose();
                var lines = File.ReadAllLines(path);
                True(lines[0].EndsWith(",in2_top_ir_c"), "header: " + lines[0]);
                True(lines[1].EndsWith(",98.3") || lines[1].EndsWith(",98.2"), "row: " + lines[1]);
                File.Delete(path);
            });

            Run("A failing serial port is a controller error, without retries", () => {
                var port = new BrokenTransport();
                using var c = new Pc410Client(port, 1) { ResponseTimeoutMs = 60, Retries = 3 };
                var ex = Catch<Pc410PortException>(() => c.Read("PV"));
                True(ex is Pc410Exception, "handled like any controller error");
                Eq(1, port.Writes);
                Throws<Pc410PortException>(() => c.Write("SP", "100"));
                // Stop on both controllers still reports the failure instead of escaping as an IOException.
                var dev = new Pc410Device(c);
                Throws<Pc410Exception>(() => PatternPair.Stop(dev, null));
            });

            Run("Stop cancels a profile write and blocks the half-written pattern", () => {
                using var c = NewSim(out _);
                var dev = new Pc410Device(c);
                var p = new ReflowProfile();
                p.Steps.Add(new ProfileStep(1, 150, 10));
                p.Steps.Add(new ProfileStep(1, 200, 10));
                using var cts = new CancellationTokenSource();
                var progress = new SyncProgress(op => { if (op.Text.StartsWith("Writing step 2")) cts.Cancel(); });
                var ex = Catch<ProfileRejectedException>(() => dev.UploadProfile(p, 5, UnusedStepMode.Zeros, true, progress, cts.Token));
                True(ex.Interrupted && ex.PatternChanged && ex.PatternCleared, "cancelled, cleared and to be blocked");
                True(ex.Issues[0].Contains("cancelled"), ex.Issues[0]);
                Eq(0, dev.DownloadProfile(5, null, CancellationToken.None).Steps.Count);
            });

            Run("Stop never waits behind another operation and cancels it", () => {
                var s = new AppSettings();
                var ir = new DeviceService();
                var bed = new DeviceService();
                try {
                    ir.ConnectAsync(new ConnectionOptions { UseSimulator = true, PollIntervalMs = 200 }).Wait();
                    var st = new ReflowLink.UI.AppState(s, ir, bed);
                    ir.RunAsync(d => d.Start(0)).Wait();
                    var slow = st.RunOnAsync(st.Ir, "Slow read", (d, p, ct) => {
                        for (int i = 0; i < 400; i++) {
                            ct.ThrowIfCancellationRequested();
                            d.Client.Read("PV");
                        }
                        return true;
                    });
                    Thread.Sleep(150);
                    True(st.Busy, "busy with the slow read");
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    True(st.StopAllAsync().Result, "stop sent while busy");
                    True(sw.ElapsedMilliseconds < 2000, "no waiting for the slow read: " + sw.ElapsedMilliseconds + " ms");
                    False(slow.Result.ok, "the slow read was cancelled");
                    Eq(ProgramState.Idle, ir.RunAsync(d => d.ReadState()).Result);
                    Eq(1, st.StopCount);
                    False(st.Busy, "idle again");
                } finally {
                    ir.Dispose();
                    bed.Dispose();
                }
            });

            Run("The running pattern can be read; another one only when idle", () => {
                using var c = NewSim(out _);
                var dev = new Pc410Device(c);
                dev.Start(0);
                Eq(3, dev.DownloadProfile(0, null, CancellationToken.None).Steps.Count);
                var ex = Catch<Pc410Exception>(() => dev.DownloadProfile(4, null, CancellationToken.None));
                True(ex.Message.Contains("is running"), ex.Message);
                Eq(ProgramState.Running, dev.ReadState());
                dev.Stop();
                dev.DownloadProfile(4, null, CancellationToken.None);
                // Program state unknown: no pattern switch on a guess.
                c.Transport.Dispose();
                var sim2 = new SimulatedPc410(1);
                sim2.Open();
                using var c2 = new Pc410Client(sim2, 1) { ResponseTimeoutMs = 60, Retries = 0 };
                var dev2 = new Pc410Device(c2);
                sim2.MissingParameters.Add("OS");
                ex = Catch<Pc410Exception>(() => dev2.DownloadProfile(4, null, CancellationToken.None));
                True(ex.Message.Contains("didn't report"), ex.Message);
            });

            Run("A write cut short by closing or a crash blocks the pattern at the next start", () => {
                string folder = Path.Combine(Path.GetTempPath(), "reflowlink_writing_test_" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(folder);
                try {
                    string path = Path.Combine(folder, "settings.xml");
                    new AppSettings { StationId = StationCatalog.DefaultId, WritingPattern = 4 }.SaveTo(path);
                    var s = AppSettings.LoadFrom(path);
                    Eq(4, s.InterruptedWrite);
                    True(s.BlockedPatterns.Contains(4), "blocked");
                    Eq(-1, s.WritingPattern);
                    new AppSettings { StationId = StationCatalog.DefaultId }.SaveTo(path);
                    Eq(null, AppSettings.LoadFrom(path).InterruptedWrite);
                } finally {
                    Directory.Delete(folder, true);
                }
            });

            Run("The step (SE) comes back after the controller stopped reporting it", () => {
                using var c = NewSim(out var sim);
                var dev = new Pc410Device(c);
                dev.Start(0);
                True(dev.ReadTelemetry().Segment.HasValue, "reported at first");
                sim.MissingParameters.Add("SE");
                for (int i = 0; i < 4; i++) dev.ReadTelemetry();
                var sw = System.Diagnostics.Stopwatch.StartNew();
                False(dev.ReadTelemetry().Segment.HasValue, "not reported");
                True(sw.ElapsedMilliseconds < 120, "and no longer asked for every poll");
                sim.MissingParameters.Remove("SE");
                True(WaitFor(() => dev.ReadTelemetry().Segment.HasValue, 3000), "SE read again");
                True(dev.ReadTelemetry().Segment.HasValue, "and every poll after that");
                dev.Stop();
            });

            Run("A dead link on the first HS read doesn't switch the limit check off", () => {
                var sim = new SimulatedPc410(1);
                var flaky = new FlakyTransport(sim);
                flaky.Open();
                using var c = new Pc410Client(flaky, 1) { ResponseTimeoutMs = 60, Retries = 0 };
                var dev = new Pc410Device(c);
                flaky.SilentAfterWrites = 0;
                Throws<Pc410TimeoutException>(() => dev.ReadSetpointLimits());
                flaky.SilentAfterWrites = int.MaxValue;
                Eq(260.0, dev.ReadSetpointLimits().High);
            });

            Run("Settings are saved atomically and a damaged file falls back to the backup", () => {
                string folder = Path.Combine(Path.GetTempPath(), "reflowlink_settings_test_" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(folder);
                try {
                    string path = Path.Combine(folder, "settings.xml");
                    var s = new AppSettings { StationId = StationCatalog.DefaultId, BlockedPatterns = [3] };
                    s.SaveTo(path);
                    s.BlockedPatterns = [3, 7];
                    s.SaveTo(path);
                    True(File.Exists(path + ".bak"), "previous file kept");
                    Eq(2, AppSettings.LoadFrom(path).BlockedPatterns.Count);
                    Eq(null, AppSettings.LoadFrom(path).LoadWarning);

                    File.WriteAllText(path, "<AppSettings><Broken");
                    var fromBackup = AppSettings.LoadFrom(path);
                    True(fromBackup.LoadWarning != null, "the user is told");
                    Eq(1, fromBackup.BlockedPatterns.Count); // the save before
                    False(File.Exists(path), "the damaged file is set aside");
                    True(Directory.GetFiles(folder, "settings.unreadable-*").Length == 1, "and kept for inspection");

                    File.WriteAllText(path + ".bak", "not xml");
                    File.WriteAllText(path, "not xml either");
                    var defaults = AppSettings.LoadFrom(path);
                    True(defaults.LoadWarning != null && defaults.LoadWarning.Contains("default"), "defaults, and the user is told");

                    // A failing write leaves the old file untouched.
                    File.WriteAllText(path, "keep me");
                    Throws<InvalidOperationException>(() => SafeFile.Write(path, st => {
                        st.WriteByte(1);
                        throw new InvalidOperationException("disk full");
                    }));
                    Eq("keep me", File.ReadAllText(path));
                    False(File.Exists(path + ".tmp"), "temporary file removed");
                } finally {
                    Directory.Delete(folder, true);
                }
            });

            Run("CSV recordings: unique names, this PC's format, run details and overlay", () => {
                string folder = Path.Combine(Path.GetTempPath(), "reflowlink_csv_test_" + Guid.NewGuid().ToString("N"));
                var culture = Thread.CurrentThread.CurrentCulture;
                try {
                    var t0 = DateTime.Now;
                    using var a = new CsvRecorder(folder, "run", withBed: true, metadata: ["Station: test", "Pattern: 2"]);
                    using var b = new CsvRecorder(folder, "run", withBed: true);
                    True(a.FilePath != b.FilePath, "two recordings never share a file");
                    a.Write(new Telemetry { Time = t0, Pv = 25, State = ProgramState.Idle }, new Telemetry { Pv = 24 });
                    a.Write(new Telemetry { Time = t0.AddSeconds(2), Pv = 30, State = ProgramState.Running }, new Telemetry { Pv = 26 });
                    a.Write(new Telemetry { Time = t0.AddSeconds(4), Pv = 40.5, State = ProgramState.Running }, new Telemetry { Pv = 28 });
                    a.Dispose();
                    var lines = File.ReadAllLines(a.FilePath);
                    Eq("# Station: test", lines[0]);
                    True(lines[2].StartsWith("timestamp,"), lines[2]);
                    var run = RecordedRun.Load(a.FilePath);
                    Eq(3, run.Ir.Count);
                    Eq(0.0, run.Ir[1].Time); // time 0 is where the program started
                    Eq(40.5, run.Ir[2].Temp);
                    Eq(28.0, run.Bed[2].Temp);

                    Thread.CurrentThread.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
                    using var c = new CsvRecorder(folder, "local", localFormat: true);
                    c.Write(new Telemetry { Time = t0, Pv = 98.25, State = ProgramState.Running });
                    c.Dispose();
                    var local = File.ReadAllLines(c.FilePath);
                    True(local[0].StartsWith("timestamp;elapsed_s;"), local[0]);
                    True(local[1].Contains(";98,3;") || local[1].Contains(";98,2;"), local[1]);
                    Thread.CurrentThread.CurrentCulture = culture;
                    Eq(98.25, RecordedRun.Load(c.FilePath).Ir[0].Temp, 0.06);
                } finally {
                    Thread.CurrentThread.CurrentCulture = culture;
                    if (Directory.Exists(folder)) Directory.Delete(folder, true);
                }
            });

            Run("Profile statistics: time above liquidus and steepest ramp", () => {
                var p = new ReflowProfile();
                p.Steps.Add(new ProfileStep(1, 200, 0));   // 25 → 200 in 175 s
                p.Steps.Add(new ProfileStep(1, 230, 20));  // 200 → 230 in 30 s, hold 20 s
                p.Steps.Add(new ProfileStep(4, 150, 0));   // 230 → 150 in 20 s
                var curve = ProfileMath.BuildPlannedCurve(p, 25);
                // Above 217: 13 s rising, 20 s hold, 3.25 s falling.
                Eq(36.25, ProfileMath.TimeAbove(curve, 217), 0.01);
                Eq(4.0, ProfileMath.SteepestRamp(p));
                Eq(0.0, ProfileMath.TimeAbove(curve, 300));
            });

            Run("Profile files: too many steps and no steps are reported", () => {
                string path = Path.Combine(Path.GetTempPath(), "reflowlink_steps_test.rlp");
                try {
                    var p = new ReflowProfile { Name = "Ten" };
                    for (int i = 0; i < 10; i++) p.Steps.Add(new ProfileStep(1, 100 + i, 5));
                    p.Save(path);
                    var loaded = ReflowProfile.Load(path);
                    Eq(8, loaded.Steps.Count);
                    True(loaded.LoadNote != null && loaded.LoadNote.Contains("10 steps"), loaded.LoadNote ?? "no note");
                    new ReflowProfile { Name = "Empty" }.Save(path);
                    True(ReflowProfile.Load(path).LoadNote != null, "empty file noted");
                    p.Steps.RemoveRange(2, 8);
                    p.Save(path);
                    Eq(null, ReflowProfile.Load(path).LoadNote);
                } finally {
                    File.Delete(path);
                }
            });

            Run("Paired segments are remembered for the next run", () => {
                var ir = new DeviceService();
                var bed = new DeviceService();
                var sync = new SyncCoordinator(ir, bed);
                sync.Reset();
                False(sync.PairedSegments, "unknown at first");
                sync.PairedHint = true;
                sync.Reset();
                True(sync.PairedSegments, "learned earlier: assumed from the start");
                sync.RunStarted();
                True(sync.PairedSegments, "kept for a new run");
                Eq(2, SyncCoordinator.StepOf(3, 5, sync.PairedSegments)); // segment 3 = ramp of step 2

                var s = new AppSettings { StationId = StationCatalog.DefaultId };
                var st = new ReflowLink.UI.AppState(s, ir, bed);
                False(st.Sync.PairedHint, "nothing learned yet");
                s.SegmentsPaired = true;
                s.SelectStation(StationCatalog.GenericId);
                False(s.SegmentsPaired, "forgotten when the station changes");
            });

            Run("Single PC410: switching the bed off before a disconnect keeps the run until it's confirmed", () => {
                var settings = new AppSettings();
                settings.Bed.Mode = BedMode.SinglePc410;
                settings.Bed.Switching.CycleSeconds = 4;
                var prof = new ReflowProfile();
                prof.Steps.Add(new ProfileStep(1.5, 120, 20) { BedTarget = 110 });
                prof.Steps.Add(new ProfileStep(0.8, 160, 40) { BedTarget = 120 });
                prof.Steps.Add(new ProfileStep(1.0, 205, 20) { BedTarget = 130 });
                settings.SetSync(0, prof);
                var device = new DeviceService();
                try {
                    device.ConnectAsync(new ConnectionOptions { UseSimulator = true, SimulatorSpeed = 10, PollIntervalMs = 200 }).Wait();
                    var sim = (SimulatedPc410)device.RunAsync(d => d.Client.Transport).Result;
                    device.ReadIn2 = device.ReadAlarm2 = true;
                    var ctl = new BedSwitchController(device, settings) { Enabled = true, KnownPattern = slot => slot == 0 ? prof : null };
                    Thread.Sleep(600);
                    device.RunAsync(d => d.Start(0)).Wait();
                    True(WaitFor(() => sim.Out2, 8000), "heating");
                    True(ctl.SwitchOffAsync().Result, "confirmed off");
                    False(sim.Out2, "OUT2 off");
                    True(ctl.Plan != null, "the run is kept, in case the user cancels");
                    True(WaitFor(() => ctl.Reason == "Switched off", 2000), "reason: " + ctl.Reason);
                    Thread.Sleep(800);
                    False(sim.Out2, "held off while the user decides");
                    ctl.ResumeAfterSwitchOff();
                    True(WaitFor(() => sim.Out2, 8000), "cancelled: regulating again");
                    device.RunAsync(d => d.Stop()).Wait();
                } finally {
                    device.Dispose();
                }
            });

            Run("Single PC410: a constant temperature run ramps the bed setpoint at the bed's rate", () => {
                var settings = new AppSettings();
                settings.Bed.Mode = BedMode.SinglePc410;
                var prof = new ReflowProfile { ConstantTemperature = true, ConstantTarget = 150, ConstantRamp = 3, ConstantBedTarget = 120, ConstantBedRamp = 0.5 }.ForController();
                settings.SetSync(0, prof);
                var device = new DeviceService();
                try {
                    device.ConnectAsync(new ConnectionOptions { UseSimulator = true, SimulatorSpeed = 10, PollIntervalMs = 200 }).Wait();
                    device.ReadIn2 = device.ReadAlarm2 = true;
                    device.RunAsync(d => d.UploadProfile(prof, 0, UnusedStepMode.Zeros, true, null, CancellationToken.None)).Wait();
                    var ctl = new BedSwitchController(device, settings) { Enabled = true, KnownPattern = slot => slot == 0 ? prof : null };
                    Thread.Sleep(600);
                    device.RunAsync(d => d.Start(0)).Wait();
                    True(WaitFor(() => ctl.Plan != null && ctl.Setpoint.HasValue, 3000), "regulating: " + ctl.Reason);
                    double bedStart = ctl.Plan.BedStart;
                    Thread.Sleep(2500); // about 25 s of process time
                    double bedSp = ctl.Setpoint.Value - bedStart, irSp = device.Last.Sp.Value;
                    True(bedSp is > 3 and < 25, $"the bed climbs at about 0.5 °C/s ({bedSp:0.0} °C so far)");
                    True(irSp > 70, $"while the IR climbs at 3 °C/s ({irSp:0} °C)");
                    device.RunAsync(d => d.Hold()).Wait();
                    Thread.Sleep(600);
                    double held = ctl.Setpoint.Value;
                    Thread.Sleep(1500);
                    True(Math.Abs(ctl.Setpoint.Value - held) < 0.6, "on hold the bed ramp waits too");
                    device.RunAsync(d => d.Stop()).Wait();
                } finally {
                    device.Dispose();
                }
            });

            Run("Single PC410: Wait for Bed keeps the IR in step with a slower bed ramp", () => {
                var s = new AppSettings { StationId = StationCatalog.DefaultId };
                s.Bed.Mode = BedMode.SinglePc410;
                s.Bed.Switching.CycleSeconds = 4;
                var prof = new ReflowProfile { Holdback = 5, BedHoldback = 5 };
                prof.Steps.Add(new ProfileStep(3, 100, 5) { BedTarget = 60, BedRampRate = 0.3, WaitForBed = true });
                prof.Steps.Add(new ProfileStep(3, 120, 60) { BedTarget = 70, BedRampRate = 0.3 });
                s.SetSync(0, prof);
                var ir = new DeviceService();
                var bed = new DeviceService();
                try {
                    var st = new ReflowLink.UI.AppState(s, ir, bed);
                    ir.ConnectAsync(new ConnectionOptions { UseSimulator = true, SimulatorSpeed = 10, PollIntervalMs = 200 }).Wait();
                    ir.RunAsync(d => d.UploadProfile(prof, 0, UnusedStepMode.Zeros, true, null, CancellationToken.None)).Wait();
                    st.SetSlotProfile(0, prof);
                    Thread.Sleep(600);
                    st.Sync.Sync = s.SyncFor(0);
                    ir.RunAsync(d => d.Start(0)).Wait();
                    int IrStep() => SyncCoordinator.StepOf(ir.Last?.Segment, 2, st.Sync.PairedSegments) ?? 0;
                    True(WaitFor(() => st.Sync.IrWaiting, 10000), "the IR waits for the bed");
                    Eq(1, IrStep());
                    Eq(100.0, ir.Last.Sp);         // at its set temperature, before its hold time
                    Eq(1, st.BedSwitch.Plan.Step); // the bed is still on its way to 60 °C
                    Eq(1, st.BedSwitch.Last.Segment); // recorded as the bed's own step
                    True(st.BedSwitch.Setpoint < 60, $"bed setpoint {st.BedSwitch.Setpoint:0.0} °C");
                    Thread.Sleep(1000);
                    True(st.Sync.IrWaiting, "still waiting");
                    // A setpoint the controller doesn't answer for a while says nothing: the IR keeps waiting.
                    var sim = (SimulatedPc410)ir.RunAsync(d => d.Client.Transport).Result;
                    sim.MissingParameters.Add("SP");
                    for (int i = 0; i < 8; i++) {
                        Thread.Sleep(200);
                        True(st.Sync.IrWaiting && ir.Last.State == ProgramState.Hold, $"still held without SP ({ir.Last.State})");
                    }
                    sim.MissingParameters.Remove("SP");
                    True(WaitFor(() => !st.Sync.IrWaiting, 25000), "released once the bed is at its set temperature");
                    True(IrStep() == 1 && st.BedSwitch.Plan.Step == 1, "both do step 1's hold time");
                    True(WaitFor(() => IrStep() == 2, 5000), "the IR goes on to step 2");
                    True(WaitFor(() => st.BedSwitch.Plan.Step == 2, 1500), "and the bed with it");
                    True(WaitFor(() => st.BedSwitch.Last.Segment == 2, 1500), "recorded as step 2");
                    ir.RunAsync(d => d.Stop()).Wait();
                } finally {
                    ir.Dispose();
                    bed.Dispose();
                }
            });

            Run("Single PC410: Wait for IR holds the bed's program while the IR is slower", () => {
                var s = new AppSettings { StationId = StationCatalog.DefaultId };
                s.Bed.Mode = BedMode.SinglePc410;
                s.Bed.Switching.CycleSeconds = 4;
                var prof = new ReflowProfile { Holdback = 5, BedHoldback = 5 };
                prof.Steps.Add(new ProfileStep(0.3, 60, 5) { BedTarget = 50, BedRampRate = 2, WaitForIr = true });
                prof.Steps.Add(new ProfileStep(0.3, 70, 60) { BedTarget = 60, BedRampRate = 2 });
                s.SetSync(0, prof);
                var ir = new DeviceService();
                var bed = new DeviceService();
                try {
                    var st = new ReflowLink.UI.AppState(s, ir, bed);
                    ir.ConnectAsync(new ConnectionOptions { UseSimulator = true, SimulatorSpeed = 10, PollIntervalMs = 200 }).Wait();
                    ir.RunAsync(d => d.UploadProfile(prof, 0, UnusedStepMode.Zeros, true, null, CancellationToken.None)).Wait();
                    st.SetSlotProfile(0, prof);
                    Thread.Sleep(600);
                    st.Sync.Sync = s.SyncFor(0);
                    ir.RunAsync(d => d.Start(0)).Wait();
                    int IrStep() => SyncCoordinator.StepOf(ir.Last?.Segment, 2, st.Sync.PairedSegments) ?? 0;
                    True(WaitFor(() => st.Sync.BedWaiting, 10000), "the bed waits for the IR");
                    True(st.BedSwitch.VirtualHold, "its program is held");
                    True(st.BedSwitch.Plan.Step == 1 && st.BedSwitch.Plan.Holding, "at its set temperature, before its hold time");
                    Eq(50.0, st.BedSwitch.Setpoint);
                    Eq(1, IrStep());
                    for (int i = 0; i < 6; i++) {
                        Thread.Sleep(250);
                        var b = st.BedSwitch;
                        True(!b.VirtualHold || b.BedTemperature < b.Setpoint || b.Demand == 0, $"no power above the set temperature while waiting ({b.BedTemperature:0.0} °C, {b.Demand:0} %)");
                    }
                    True(st.BedSwitch.Plan.Step == 1 && Math.Abs(st.BedSwitch.Setpoint.Value - 50) < 0.01, "still there");
                    True(WaitFor(() => !st.Sync.BedWaiting, 25000), "released once the IR is at its set temperature");
                    False(st.BedSwitch.VirtualHold, "its program runs again");
                    True(IrStep() == 1 && st.BedSwitch.Plan.Step == 1, "both do step 1's hold time");
                    True(WaitFor(() => st.BedSwitch.Plan.Step == 2, 5000), "the bed goes on to step 2");
                    True(WaitFor(() => IrStep() == 2, 1500), "and the IR with it");
                    ir.RunAsync(d => d.Stop()).Wait();
                } finally {
                    ir.Dispose();
                    bed.Dispose();
                }
            });

            Run("Single PC410: with Wait for IR and no hold time, the bed waits at the end of the step", () => {
                var s = new AppSettings { StationId = StationCatalog.DefaultId };
                s.Bed.Mode = BedMode.SinglePc410;
                s.Bed.Switching.CycleSeconds = 4;
                var prof = new ReflowProfile { Holdback = 5, BedHoldback = 5 };
                prof.Steps.Add(new ProfileStep(0.3, 60, 0) { BedTarget = 50, BedRampRate = 2, WaitForIr = true });
                prof.Steps.Add(new ProfileStep(0.3, 70, 60) { BedTarget = 60, BedRampRate = 2 });
                s.SetSync(0, prof);
                var ir = new DeviceService();
                var bed = new DeviceService();
                try {
                    var st = new ReflowLink.UI.AppState(s, ir, bed);
                    ir.ConnectAsync(new ConnectionOptions { UseSimulator = true, SimulatorSpeed = 10, PollIntervalMs = 200 }).Wait();
                    ir.RunAsync(d => d.UploadProfile(prof, 0, UnusedStepMode.Zeros, true, null, CancellationToken.None)).Wait();
                    st.SetSlotProfile(0, prof);
                    Thread.Sleep(600);
                    st.Sync.Sync = s.SyncFor(0);
                    ir.RunAsync(d => d.Start(0)).Wait();
                    int IrStep() => SyncCoordinator.StepOf(ir.Last?.Segment, 2, st.Sync.PairedSegments) ?? 0;
                    True(WaitFor(() => st.BedSwitch.Plan?.Holding == true, 10000), "the bed is at 50 °C");
                    for (int i = 0; i < 6; i++) {
                        Thread.Sleep(250);
                        True(st.BedSwitch.Plan.Step == 1 && Math.Abs(st.BedSwitch.Setpoint.Value - 50) < 0.01, $"waits at the end of step 1 ({st.BedSwitch.Setpoint:0.0} °C)");
                    }
                    Eq(1, IrStep());
                    True(WaitFor(() => st.BedSwitch.Plan.Step == 2, 25000), "goes on once the IR is at its set temperature");
                    True(IrStep() == 2 || Math.Abs(ir.Last.Sp.Value - 60) < 0.2, "the IR is there too");
                    ir.RunAsync(d => d.Stop()).Wait();
                } finally {
                    ir.Dispose();
                    bed.Dispose();
                }
            });

            Run("Second PC410: Wait for IR keeps the bed in step with a slower IR ramp", () => {
                var s = new AppSettings { StationId = StationCatalog.DefaultId };
                s.Bed.Mode = BedMode.SecondPc410;
                s.Bed.Enabled = true;
                var prof = new ReflowProfile { Holdback = 5, BedHoldback = 5 };
                prof.Steps.Add(new ProfileStep(0.3, 60, 5) { BedTarget = 100, BedRampRate = 3, WaitForIr = true });
                prof.Steps.Add(new ProfileStep(0.3, 70, 60) { BedTarget = 120, BedRampRate = 3 });
                s.SetSync(0, prof);
                var ir = new DeviceService();
                var bed = new DeviceService();
                try {
                    var st = new ReflowLink.UI.AppState(s, ir, bed);
                    var options = new ConnectionOptions { UseSimulator = true, SimulatorSpeed = 10, PollIntervalMs = 200 };
                    ir.ConnectAsync(options).Wait();
                    bed.ConnectAsync(options).Wait();
                    DeviceService.RunBothAsync(ir, bed, (a, b) => PatternPair.Write(a, b, prof, 0, UnusedStepMode.Zeros, true, null, CancellationToken.None)).Wait();
                    DeviceService.RunBothAsync(ir, bed, (a, b) => PatternPair.Check(a, b, 0, 260, 260, null, CancellationToken.None)).Wait(); // different ramps are fine
                    Thread.Sleep(600);
                    st.Sync.Sync = s.SyncFor(0);
                    DeviceService.RunBothAsync(ir, bed, (a, b) => { PatternPair.Start(a, b, 0); return true; }).Wait();
                    int IrStep() => SyncCoordinator.StepOf(ir.Last?.Segment, 2, st.Sync.PairedSegments) ?? 0;
                    int BedStep() => SyncCoordinator.StepOf(bed.Last?.Segment, 2, st.Sync.PairedSegments) ?? 0;
                    True(WaitFor(() => st.Sync.BedWaiting, 10000), "the bed waits for the IR");
                    Eq(1, IrStep()); // the IR is still on its way to 60 °C
                    Eq(1, BedStep());
                    Eq(100.0, bed.Last.Sp); // at its set temperature, before its hold time
                    Thread.Sleep(1000);
                    True(st.Sync.BedWaiting, "still waiting");
                    True(WaitFor(() => !st.Sync.BedWaiting, 25000), "released once the IR is at its set temperature");
                    True(IrStep() == 1 && BedStep() == 1, "both do step 1's hold time");
                    True(WaitFor(() => IrStep() == 2, 5000), "the IR goes on to step 2");
                    True(WaitFor(() => BedStep() == 2, 1500), "and the bed with it");
                    DeviceService.RunBothAsync(ir, bed, (a, b) => { PatternPair.Stop(a, b); return true; }).Wait();
                } finally {
                    ir.Dispose();
                    bed.Dispose();
                }
            });

            foreach (var mode in new[] { BedMode.SinglePc410, BedMode.SecondPc410 }) {
                string rig = mode == BedMode.SinglePc410 ? "Single PC410" : "Second PC410";

                Run($"{rig}: a wait goes on after the Top IR's connection dropped out", () => {
                    using var r = new Rig(mode, SlowBed());
                    bool lost = false;
                    r.Sync.IrLost += () => lost = r.Sync.IrLeftOnHold;
                    r.RunToWait();
                    r.IrSim.Address = 99;
                    True(WaitFor(() => r.Ir.State == LinkStatus.NoResponse, 5000), "link lost");
                    True(WaitFor(() => lost, 2000), "reported as left on hold");
                    r.IrSim.Address = 1;
                    True(WaitFor(() => r.Ir.State == LinkStatus.Connected && r.Sync.IrWaiting, 5000), "back, and still waiting for the bed");
                    Eq(ProgramState.Hold, r.IrState());
                    r.HeatBed();
                    True(WaitFor(() => !r.Sync.IrWaiting && r.IrState() == ProgramState.Running, 8000), "goes on once the bed is there");
                });

                Run($"{rig}: a program that only waits is resumed before the connection is closed", () => {
                    using var r = new Rig(mode, SlowBed());
                    r.RunToWait();
                    True(r.Sync.HoldsAnything, "it would stay on hold");
                    True(r.Sync.LetGoAsync().Result, "confirmed");
                    Eq(ProgramState.Running, r.IrState());
                    Thread.Sleep(700);
                    Eq(ProgramState.Running, r.IrState()); // and isn't held again while the connection is being closed
                    r.Ir.Disconnect();
                    Eq(ProgramState.Running, r.IrState());
                });

                Run($"{rig}: a program held by the user is left alone, also after connecting again", () => {
                    using var r = new Rig(mode, SlowBed());
                    r.RunToWait();
                    // The connection goes while the IR waits. What's on hold when it's back may be somebody else's hold.
                    r.Ir.Disconnect();
                    False(r.Sync.IrHeldForBed, "forgotten with the connection");
                    r.ConnectAgain();
                    Thread.Sleep(1200);
                    Eq(ProgramState.Hold, r.IrState());
                    r.Sync.UserHold = true;
                    False(r.Sync.HoldsAnything, "the user's hold, not a wait");
                    True(r.Sync.LetGoAsync().Result, "nothing to resume");
                    Eq(ProgramState.Hold, r.IrState());
                });

                Run($"{rig}: a hold made at the station while the connection was down is left alone", () => {
                    using var r = new Rig(mode, SlowBed());
                    r.RunToWait();
                    r.IrSim.Address = 99;
                    True(WaitFor(() => r.Ir.State == LinkStatus.NoResponse, 5000), "link lost");
                    r.AtStation(r.IrSim, d => d.ResumeIfHeld());
                    r.IrSim.Advance(60); // on to step 2
                    r.AtStation(r.IrSim, d => d.HoldIfRunning());
                    r.IrSim.Address = 1;
                    True(WaitFor(() => r.Ir.State == LinkStatus.Connected && r.Ir.Last?.Segment == 2, 5000), "back, in step 2");
                    Thread.Sleep(500);
                    True(r.Sync.IrHeldByUser && !r.Sync.IrWaiting, "somebody else's hold");
                    r.HeatBed();
                    Thread.Sleep(1000);
                    Eq(ProgramState.Hold, r.IrState());
                });

                Run($"{rig}: held here and resumed on the front panel, the waits apply again", () => {
                    using var r = new Rig(mode, SlowBed());
                    r.Start();
                    r.Sync.UserHold = true;
                    r.Both(d => d.Hold());
                    True(WaitFor(() => r.Ir.Last?.State == ProgramState.Hold, 2000), "on hold");
                    Thread.Sleep(600);
                    True(r.Sync.UserHold, "for as long as the controllers are on hold");
                    r.OnPanel(r.IrSim, d => d.ResumeIfHeld());
                    if (mode == BedMode.SecondPc410) r.OnPanel(r.BedSim, d => d.ResumeIfHeld());
                    True(WaitFor(() => !r.Sync.UserHold, 3000), "over when they run again");
                    True(WaitFor(() => r.Sync.IrWaiting, 10000), "and the IR waits for the bed");
                });
            }

            Run("Second PC410: the IR that waits for a bed held on its front panel stays on hold when ReflowLink leaves", () => {
                using var r = new Rig(BedMode.SecondPc410, SlowBed());
                r.RunToWait();
                r.OnPanel(r.BedSim, d => d.HoldIfRunning());
                True(WaitFor(() => r.Sync.HeldByUser, 3000), "the bed is on hold");
                True(r.Sync.BedHeldByUser && !r.Sync.IrHeldByUser, "and the IR only waits");
                r.State.LetGo(); // before disconnecting or exiting
                r.Bed.Disconnect();
                Thread.Sleep(800);
                Eq(ProgramState.Hold, r.IrState()); // it mustn't go on heating alone
                True(r.Sync.HeldByUser, "Resume is offered for it");
            });

            Run("Second PC410: the Top IR stops answering while the bed waits for it", () => {
                var prof = new ReflowProfile { Name = "Slow IR", Holdback = 5, BedHoldback = 5 };
                prof.Steps.Add(new ProfileStep(0.5, 60, 5) { BedTarget = 80, BedRampRate = 3, WaitForIr = true });
                prof.Steps.Add(new ProfileStep(0.5, 70, 600) { BedTarget = 90, BedRampRate = 3 });
                foreach (var (held, bedResumed) in new[] { (false, false), (true, false), (true, true) }) {
                    using var r = new Rig(BedMode.SecondPc410, prof);
                    (bool IrHeld, bool BedStays)? told = null;
                    r.Sync.IrLost += () => told = (r.Sync.IrHeldByUser, r.Sync.BedStaysOnHold);
                    r.Start();
                    True(WaitFor(() => r.Sync.BedWaiting && r.Bed.Last.State == ProgramState.Hold, 10000), "the bed waits for the IR");
                    False(r.Sync.BedStaysOnHold, "it's resumed before its connection is closed");
                    if (held) {
                        r.OnPanel(r.IrSim, d => d.HoldIfRunning());
                        True(WaitFor(() => r.Sync.IrStaysOnHold && r.Sync.BedStaysOnHold, 3000), "somebody has put the IR on hold: the bed doesn't go on alone");
                    }
                    r.IrSim.Address = 99;
                    True(WaitFor(() => told != null, 5000), "link lost");
                    Eq((held, held), told.Value); // what the user is told
                    if (!held) {
                        True(WaitFor(() => r.Bed.Last.State == ProgramState.Running, 3000), "the IR runs on, and so does the bed");
                        False(r.Sync.HeldByUser, "nobody has put anything on hold");
                        continue;
                    }
                    Thread.Sleep(1000);
                    Eq(ProgramState.Hold, r.Bed.Last.State);
                    if (bedResumed) {
                        True(r.Sync.BedWaiting, "still waiting for the IR");
                        r.OnPanel(r.BedSim, d => d.ResumeIfHeld());
                        True(WaitFor(() => r.Bed.Last.State == ProgramState.Running && !r.Sync.BedWaiting, 3000), "resumed at the station: it isn't waiting any more");
                        continue;
                    }
                    r.IrSim.Address = 1;
                    True(WaitFor(() => r.Ir.State == LinkStatus.Connected, 5000), "back");
                    Thread.Sleep(600);
                    True(r.Sync.BedWaiting && r.Bed.Last.State == ProgramState.Hold, "still waiting");
                    r.OnPanel(r.IrSim, d => d.ResumeIfHeld());
                    True(WaitFor(() => !r.Sync.BedWaiting && r.Bed.Last.State == ProgramState.Running, 20000), "goes on once the IR is at its set temperature");
                }
            });

            Run("Stop: each of two controllers is told once before making sure of it", () => {
                using var c = NewFaulty(out var line, out var sim, retries: 3);
                c.ResponseTimeoutMs = 2000;
                var dev = new Pc410Device(c);
                dev.Start(0);
                line.OnFrame = f => Fault.LoseReply;
                var sw = System.Diagnostics.Stopwatch.StartNew();
                dev.StopOnce(); // never throws
                True(sw.ElapsedMilliseconds < 1000, $"a silent controller only holds up the other one briefly ({sw.ElapsedMilliseconds} ms)");
                Eq(1, line.Sent("OS=>0000"));
                line.OnFrame = null;
                Eq(ProgramState.Idle, dev.ReadState());

                using var r = new Rig(BedMode.SecondPc410, SlowBed());
                r.Start();
                r.BedSim.Address = 99;
                var failed = ReflowLink.UI.AppState.StopHeatingAsync([r.State.Ir, r.State.BedChannel]).Result;
                Eq(ProgramState.Idle, r.IrState());
                True(failed.Count == 1 && failed[0].StartsWith("Bed Heat: "), "the one that didn't confirm it is named: " + string.Join(" | ", failed));
            });

            Run("A hold the controllers refuse doesn't switch the waits off", () => {
                using var r = new Rig(BedMode.SecondPc410, SlowBed());
                r.Start();
                r.IrSim.RefusedWrites.Add("OS");
                r.BedSim.RefusedWrites.Add("OS");
                r.Sync.UserHold = true;
                try { r.Both(d => d.HoldIfRunning()); } catch (AggregateException) { }
                r.IrSim.RefusedWrites.Remove("OS");
                r.BedSim.RefusedWrites.Remove("OS");
                Thread.Sleep(600);
                True(r.Sync.UserHold, "not known yet");
                r.Sync.UserHoldRefused();
                True(WaitFor(() => !r.Sync.UserHold, 2000), "both still run: there's no hold");
                True(WaitFor(() => r.Sync.IrWaiting, 10000), "the IR waits for the bed");
            });

            Run("Single PC410: connecting again during a run doesn't start the bed's program over", () => {
                using var r = new Rig(BedMode.SinglePc410, SlowBed());
                r.Start();
                True(WaitFor(() => r.State.BedSwitch.Plan != null, 3000), "regulating");
                r.Ir.Disconnect();
                r.ConnectAgain();
                True(WaitFor(() => r.Ir.Last?.State == ProgramState.Running && r.State.BedSwitch.Reason != "Not connected", 3000), "the run goes on");
                Thread.Sleep(600);
                Eq(null, r.State.BedSwitch.Plan);
                Eq("From the next run", r.State.BedSwitch.Reason);
                False(r.IrSim.Out2, "bed off");
                True(r.IrState() == ProgramState.Running && !r.Sync.IrWaiting, "and the IR isn't held up for it");
                r.Both(d => d.Stop());
                True(WaitFor(() => r.Ir.Last?.State == ProgramState.Idle, 3000), "stopped");
                Thread.Sleep(300);
                r.Start();
                True(WaitFor(() => r.State.BedSwitch.Plan != null, 3000), "the next run heats the bed again: " + r.State.BedSwitch.Reason);
            });

            Run("Single PC410: a run stopped on the front panel before its first reading leaves no bed program behind", () => {
                var settings = new AppSettings();
                settings.Bed.Mode = BedMode.SinglePc410;
                var prof = SlowBed();
                settings.SetSync(0, prof);
                var device = new DeviceService();
                try {
                    device.ConnectAsync(new ConnectionOptions { UseSimulator = true, SimulatorSpeed = 10, PollIntervalMs = 200 }).Wait();
                    device.ReadIn2 = device.ReadAlarm2 = true;
                    var ctl = new BedSwitchController(device, settings) { Enabled = true, KnownPattern = _ => null };
                    True(WaitFor(() => ctl.Reason == "Idle", 3000), "idle: " + ctl.Reason);
                    ctl.Begin(BedPlan.From(settings.SyncFor(0), 25, 25)); // started here, and stopped there at once
                    True(WaitFor(() => ctl.Plan == null, 3000), "gone after two idle readings");
                    device.RunAsync(d => d.Start(0)).Wait(); // later, from the front panel
                    Thread.Sleep(800);
                    Eq(null, ctl.Plan);
                    Eq("Pattern not checked", ctl.Reason);
                } finally {
                    device.Dispose();
                }
            });

            Run("Single PC410: after failed writes, off is tried again with every reading", () => {
                using var r = new Rig(BedMode.SinglePc410, SlowBed());
                r.Start();
                True(WaitFor(() => r.IrSim.Out2, 8000), "heating");
                r.IrSim.RefusedWrites.Add("A2");
                r.State.BedSwitch.Stop();
                Thread.Sleep(3000); // many failed writes: switching on would be put off by up to 30 s now
                True(r.IrSim.Out2, "still on");
                r.IrSim.RefusedWrites.Remove("A2");
                True(WaitFor(() => !r.IrSim.Out2, 1000), "off as soon as the controller takes it");
            });

            Run("Lost connections: an alarm only when that controller's program was running", () => {
                using (var r = new Rig(BedMode.SinglePc410, SlowBed())) {
                    int lost = 0;
                    r.Sync.IrLost += () => lost++;
                    r.Start();
                    Thread.Sleep(600);
                    r.Both(d => d.Stop());
                    True(WaitFor(() => r.Ir.Last?.State == ProgramState.Idle, 3000), "stopped");
                    r.Sync.Reset(); // as at the end of every run
                    r.IrSim.Address = 99; // the station is switched off
                    True(WaitFor(() => r.Ir.State == LinkStatus.NoResponse, 5000), "gone");
                    Thread.Sleep(300);
                    Eq(0, lost);
                }
                using (var r = new Rig(BedMode.SecondPc410, SlowBed())) {
                    var lost = new List<bool>();
                    r.Sync.BedLost += irRan => lost.Add(irRan);
                    r.Start();
                    r.OnPanel(r.IrSim, d => d.Stop()); // only the bed's program is left
                    True(WaitFor(() => r.Ir.Last?.State == ProgramState.Idle && r.Bed.Last?.State == ProgramState.Running, 3000), "the bed runs alone");
                    Thread.Sleep(500);
                    r.BedSim.Address = 99;
                    True(WaitFor(() => lost.Count > 0, 5000), "still worth an alarm");
                    Eq(false, lost[0]); // but there's no Top IR program to stop
                    Eq(1, lost.Count);
                }
            });

            Run("Longest wait: asked about without the other's program state too, and the user's hold doesn't count", () => {
                using var r = new Rig(BedMode.SecondPc410, SlowBed());
                r.Sync.MaxWaitMinutes = 1; // 6 s here
                int asked = 0;
                r.Sync.WaitTimeout += what => asked++;
                r.RunToWait();
                r.Sync.UserHold = true;
                r.Both(d => d.HoldIfRunning());
                Thread.Sleep(7000);
                Eq(0, asked);
                r.Both(d => d.ResumeIfHeld());
                r.Sync.UserHold = false;
                True(WaitFor(() => r.Sync.IrWaiting, 3000), "waiting again");
                Thread.Sleep(1500);
                Eq(0, asked); // the 70 s on hold were the user's
                r.BedSim.MissingParameters.Add("OS");
                True(WaitFor(() => asked > 0, 8000), "asked after a minute of waiting");
            });

            Run("While ReflowLink regulates the bed, it reads at least once a second", () => {
                var settings = new AppSettings { StationId = StationCatalog.DefaultId, PollIntervalMs = 10000 };
                settings.Bed.Mode = BedMode.SinglePc410;
                var ir = new DeviceService();
                var bed = new DeviceService();
                try {
                    var st = new ReflowLink.UI.AppState(settings, ir, bed);
                    int readings = 0;
                    ir.TelemetryReceived += t => readings++;
                    ir.ConnectAsync(new ConnectionOptions { UseSimulator = true, PollIntervalMs = 10000 }).Wait();
                    Thread.Sleep(3500);
                    True(readings is >= 3 and <= 6, $"{readings} readings in 3.5 s");
                    settings.Bed.Mode = BedMode.None;
                    st.ApplyBedMode();
                    Eq(int.MaxValue, ir.LongestPollIntervalMs);
                } finally {
                    ir.Dispose();
                    bed.Dispose();
                }
            });

            Run("The waits go by the holdback that's in the controllers now", () => {
                var settings = new AppSettings { StationId = StationCatalog.DefaultId };
                settings.Bed.Mode = BedMode.SecondPc410;
                settings.SetSync(2, SlowBed());
                settings.SetSync(5, SlowBed());
                var st = new ReflowLink.UI.AppState(settings, new DeviceService(), new DeviceService());
                st.NoteHoldback(false, 12);
                st.NoteHoldback(true, 20);
                foreach (int slot in new[] { 2, 5 }) {
                    Eq(12.0, settings.SyncFor(slot).IrHoldback);
                    Eq(20.0, settings.SyncFor(slot).BedHoldback);
                }
            });

            Run("Single PC410: a start that overtakes Stop doesn't switch the bed back on", () => {
                var settings = new AppSettings();
                settings.Bed.Mode = BedMode.SinglePc410;
                settings.Bed.Switching.CycleSeconds = 4;
                var prof = new ReflowProfile();
                prof.Steps.Add(new ProfileStep(1.5, 120, 20) { BedTarget = 110 });
                prof.Steps.Add(new ProfileStep(0.8, 160, 40) { BedTarget = 120 });
                prof.Steps.Add(new ProfileStep(1.0, 205, 20) { BedTarget = 130 });
                settings.SetSync(0, prof);
                var device = new DeviceService();
                try {
                    device.ConnectAsync(new ConnectionOptions { UseSimulator = true, SimulatorSpeed = 10, PollIntervalMs = 200 }).Wait();
                    var sim = (SimulatedPc410)device.RunAsync(d => d.Client.Transport).Result;
                    device.ReadIn2 = device.ReadAlarm2 = true;
                    var ctl = new BedSwitchController(device, settings) { Enabled = true, KnownPattern = slot => slot == 0 ? prof : null };
                    Thread.Sleep(600);
                    device.RunAsync(d => d.Start(0)).Wait();
                    ctl.Stop(); // pressed before the controller took the Stop: the polls still show the run
                    ctl.Begin(BedPlan.From(settings.SyncFor(0), 25, 25));
                    Eq(null, ctl.Plan);
                    Thread.Sleep(1500);
                    False(sim.Out2, "bed stays off");
                    Eq("Stopped", ctl.Reason);
                    device.RunAsync(d => d.Stop()).Wait();
                    True(WaitFor(() => ctl.Reason == "Idle", 3000), "idle: " + ctl.Reason);
                    ctl.Stop(); // a Stop from before the start is over with it, even without a reading in between
                    ctl.Begin(BedPlan.From(settings.SyncFor(0), 25, 25), ctl.Stops);
                    True(ctl.Plan != null, "begun");
                    // The bed's off is still on its way and goes first: a start that's in its way gives up.
                    True(WaitFor(() => {
                        try {
                            device.RunAsync(d => d.Start(0)).Wait();
                            return true;
                        } catch (AggregateException ex) when (ex.GetBaseException() is OperationCanceledException) {
                            return false;
                        }
                    }, 2000), "started");
                    True(WaitFor(() => sim.Out2, 8000), "the next run heats again");
                    device.RunAsync(d => d.Stop()).Wait();
                } finally {
                    device.Dispose();
                }
            });

            Run("Updates: release tags compare with the program's version", () => {
                Eq(new Version(2, 1, 1), UpdateChecker.ParseTag("v2.1.1"));
                Eq(new Version(2, 1, 1), UpdateChecker.ParseTag("2.1.1"));
                Eq(new Version(2, 2, 0), UpdateChecker.ParseTag("v2.2"));
                Eq(new Version(3, 0, 0), UpdateChecker.ParseTag("V3.0.0-beta"));
                Eq(null, UpdateChecker.ParseTag("latest"));
                // 2.1.1.0 (assembly version) and v2.1.1 (tag) are the same release.
                Eq(UpdateChecker.Normalize(new Version(2, 1, 1, 0)), UpdateChecker.ParseTag("v2.1.1"));
                True(UpdateChecker.ParseTag("v2.1.2") > UpdateChecker.Normalize(new Version(2, 1, 1, 0)), "newer");
                False(UpdateChecker.ParseTag("v2.1.0") > UpdateChecker.Normalize(new Version(2, 1, 1, 0)), "older");
                True(UpdateChecker.ParseTag("v2.10.0") > UpdateChecker.ParseTag("v2.9.0"), "compared as numbers, not text");
            });

            Run("Updates: GitHub's release reply is read, and only this repository's pages are opened", () => {
                string json = "{\"url\":\"https://api.github.com/repos/Sumutiu/ReflowLink/releases/1\",\"html_url\":\"https://github.com/Sumutiu/ReflowLink/releases/tag/v2.1.2\","
                    + "\"id\":1,\"author\":{\"login\":\"Sumutiu\",\"id\":7},\"tag_name\":\"v2.1.2\",\"name\":\"ReflowLink v2.1.2\",\"draft\":false,\"prerelease\":false,"
                    + "\"assets\":[{\"name\":\"ReflowLink.exe\",\"size\":123}],\"body\":\"## ReflowLink v2.1.2\\r\\n\\r\\n### Fixes\\r\\n- **Stop** works\\r\\n- `F12` too\"}";
                var info = UpdateChecker.Parse(json);
                Eq(new Version(2, 1, 2), info.Version);
                Eq("v2.1.2", info.Tag);
                Eq("https://github.com/Sumutiu/ReflowLink/releases/tag/v2.1.2", info.Url);
                Eq("Fixes\r\n• Stop works\r\n• F12 too", UpdateChecker.Summary(info.Notes).Replace(Environment.NewLine, "\r\n"));

                var foreign = UpdateChecker.Parse(json.Replace("https://github.com/Sumutiu/ReflowLink/releases/tag", "https://example.com/x"));
                Eq(UpdateChecker.ReleasesPage, foreign.Url);
                Eq(null, UpdateChecker.Parse(json.Replace("\"prerelease\":false", "\"prerelease\":true")));
                Eq(null, UpdateChecker.Parse(json.Replace("v2.1.2\",\"name", "nightly\",\"name")));
                string many = string.Join("\n", Enumerable.Range(1, 20).Select(i => "- item " + i));
                True(UpdateChecker.Summary(many).EndsWith("…"), "long notes are cut short");
            });

            Run("Single PC410: a missed step reading doesn't switch the bed off and on again", () => {
                var settings = new AppSettings();
                settings.Bed.Mode = BedMode.SinglePc410;
                settings.Bed.Switching.CycleSeconds = 4;
                var prof = new ReflowProfile();
                prof.Steps.Add(new ProfileStep(1.5, 120, 20) { BedTarget = 110 });
                prof.Steps.Add(new ProfileStep(0.8, 160, 40) { BedTarget = 120 });
                prof.Steps.Add(new ProfileStep(1.0, 205, 20) { BedTarget = 130 });
                settings.SetSync(0, prof);
                var device = new DeviceService();
                try {
                    device.ConnectAsync(new ConnectionOptions { UseSimulator = true, SimulatorSpeed = 10, PollIntervalMs = 200, ResponseTimeoutMs = 100, Retries = 0 }).Wait();
                    var sim = (SimulatedPc410)device.RunAsync(d => d.Client.Transport).Result;
                    device.ReadIn2 = device.ReadAlarm2 = true;
                    var ctl = new BedSwitchController(device, settings) { Enabled = true, KnownPattern = slot => slot == 0 ? prof : null };
                    var reasons = new System.Collections.Concurrent.ConcurrentQueue<string>();
                    ctl.Changed += () => reasons.Enqueue(ctl.Reason);
                    Thread.Sleep(600);
                    device.RunAsync(d => d.Start(0)).Wait();
                    True(WaitFor(() => ctl.Reason is "Heating" or "Regulating", 5000), "regulating: " + ctl.Reason);
                    while (reasons.TryDequeue(out _)) { }
                    // One or two polls without a step (a glitch on the cable).
                    sim.MissingParameters.Add("SE");
                    Thread.Sleep(350);
                    sim.MissingParameters.Remove("SE");
                    Thread.Sleep(600);
                    False(reasons.Contains("Step not reported"), "bridged: " + string.Join(", ", reasons.Distinct()));
                    // A step that stays missing does switch the bed off.
                    sim.MissingParameters.Add("SE");
                    True(WaitFor(() => ctl.Reason == "Step not reported", 9000), "lost: " + ctl.Reason);
                    True(WaitFor(() => !sim.Out2, 3000), "and the bed is off");
                    sim.MissingParameters.Remove("SE");
                    device.RunAsync(d => d.Stop()).Wait();
                } finally {
                    device.Dispose();
                }
            });

            Run("Polling: a missing optional reading costs one timeout, and a waiting command cuts the poll short", () => {
                var sim = new SimulatedPc410(1);
                sim.Open();
                using var c = new Pc410Client(sim, 1) { ResponseTimeoutMs = 100, Retries = 2 };
                var dev = new Pc410Device(c);
                dev.Start(0);
                sim.MissingParameters.Add("SP");
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var t = dev.ReadTelemetry();
                Eq(null, t.Sp);
                True(sw.ElapsedMilliseconds < 250, "asked once, not three times: " + sw.ElapsedMilliseconds + " ms");
                True(t.Segment.HasValue && t.State == ProgramState.Running, "the rest is still read");
                True(Throws(() => c.Read("SP")) >= 290, "a normal read still retries");

                // A command waiting for the bus: the poll stops after PV.
                sim.MissingParameters.Remove("SP");
                sim.MissingParameters.UnionWith(["OS", "OP", "SE"]);
                var poll = System.Threading.Tasks.Task.Run(() => dev.ReadTelemetry());
                Thread.Sleep(30);
                sw.Restart();
                using (c.WaitingForBus()) {
                    lock (c.SyncRoot) { }
                }
                long waited = sw.ElapsedMilliseconds;
                var partial = poll.Result;
                True(waited < 180, "the command waited " + waited + " ms");
                True(partial.Partial && partial.Pv.HasValue, "partial poll with PV");
                dev.Stop();

                static long Throws(Action a) {
                    var w = System.Diagnostics.Stopwatch.StartNew();
                    try { a(); } catch (Pc410Exception) { }
                    return w.ElapsedMilliseconds;
                }
            });

            Run("Polling: a poll cut short shows the last complete readings", () => {
                var device = new DeviceService();
                try {
                    device.ConnectAsync(new ConnectionOptions { UseSimulator = true, PollIntervalMs = 200 }).Wait();
                    device.RunAsync(d => d.Start(0)).Wait();
                    True(WaitFor(() => device.Last?.State == ProgramState.Running && device.Last.Sp.HasValue, 3000), "running");
                    var seen = new System.Collections.Concurrent.ConcurrentQueue<Telemetry>();
                    device.TelemetryReceived += t => seen.Enqueue(t);
                    // Commands one after the other, so polls get cut short.
                    for (int i = 0; i < 15; i++) device.RunAsync(d => d.ReadState()).Wait();
                    Thread.Sleep(600);
                    True(seen.Count > 0, "polls arrived");
                    True(seen.All(t => t.State != ProgramState.Unknown && t.Sp.HasValue), "no gaps shown");
                    device.RunAsync(d => d.Stop()).Wait();
                } finally {
                    device.Dispose();
                }
            });

            Run("Backup & Restore: settings and profiles in one file, restored without overwriting", () => {
                string root = Path.Combine(Path.GetTempPath(), "reflowlink_backup_test_" + Guid.NewGuid().ToString("N"));
                string source = Path.Combine(root, "source"), target = Path.Combine(root, "target");
                Directory.CreateDirectory(source);
                try {
                    var a = new ReflowProfile { Name = "Leaded" };
                    a.Steps.Add(new ProfileStep(1, 150, 60));
                    a.Save(Path.Combine(source, "Leaded.rlprofile"));
                    var b = new ReflowProfile { Name = "Lead-free", Notes = "SAC305" };
                    b.Steps.Add(new ProfileStep(0.8, 217, 30));
                    b.Save(Path.Combine(source, "Lead-free.rlprofile"));
                    File.WriteAllText(Path.Combine(source, "notes.txt"), "not a profile");
                    File.WriteAllText(Path.Combine(source, "broken.rlprofile"), "<oops");

                    var s = new AppSettings {
                        StationId = StationCatalog.DefaultId,
                        MaxTemperature = 240,
                        LogFolder = @"C:\Users\someone\Logs",
                        LastProfilePath = @"C:\Users\someone\Documents\ReflowLink\Profiles\Leaded.rlprofile",
                        BlockedPatterns = [2]
                    };
                    s.Bed.Mode = BedMode.SinglePc410;
                    s.SetSync(1, b);
                    var backup = SetupBackup.Create(s, source);
                    Eq(2, backup.Profiles.Count);
                    Eq(1, backup.Unreadable.Count);
                    string file = Path.Combine(root, "setup.rlbackup");
                    backup.Save(file);
                    False(File.ReadAllText(file).Contains("someone"), "no paths of this PC in the file");

                    var loaded = SetupBackup.Load(file);
                    Eq(240.0, loaded.Settings.MaxTemperature);
                    Eq(BedMode.SinglePc410, loaded.Settings.Bed.Mode);
                    True(loaded.Settings.SyncFor(1)?.HasTargets == true, "pattern data kept");
                    Eq("SAC305", loaded.Profiles.Single(p => p.FileName == "Lead-free.rlprofile").Profile.Notes);

                    var r1 = loaded.RestoreProfiles(target);
                    Eq(2, r1.Added);
                    var r2 = loaded.RestoreProfiles(target);
                    Eq(2, r2.AlreadyThere);
                    var changed = new ReflowProfile { Name = "Leaded" };
                    changed.Steps.Add(new ProfileStep(2, 160, 10));
                    changed.Save(Path.Combine(target, "Leaded.rlprofile"));
                    var r3 = loaded.RestoreProfiles(target);
                    Eq(1, r3.Renamed);
                    Eq(160.0, ReflowProfile.Load(Path.Combine(target, "Leaded.rlprofile")).Steps[0].Target); // the user's own file is kept
                    True(File.Exists(Path.Combine(target, "Leaded (imported).rlprofile")), "the imported one gets a new name");

                    var r4 = loaded.RestoreProfiles(target);
                    Eq(2, r4.AlreadyThere); // importing it again doesn't add more copies
                    Eq(3, Directory.GetFiles(target).Length);

                    var here = new AppSettings { WindowX = 50, WindowWidth = 1500, LogFolder = @"D:\Logs", BlockedPatterns = [7] };
                    var installed = loaded.SettingsForThisPc(here, target);
                    Eq(50, installed.WindowX);
                    Eq(1500, installed.WindowWidth);
                    Eq(Path.Combine(target, "Leaded (imported).rlprofile"), installed.LastProfilePath);
                    Eq(@"D:\Logs", installed.LogFolder);
                    Eq("2,7", string.Join(",", installed.BlockedPatterns)); // blocked here stays blocked
                    Throws<InvalidDataException>(() => SetupBackup.Load(Path.Combine(source, "broken.rlprofile")));
                } finally {
                    Directory.Delete(root, true);
                }
            });

            Run("Backup & Restore: profiles saved as .xml and in folders are included, and stay inside the profile folder", () => {
                string root = Path.Combine(Path.GetTempPath(), "reflowlink_backup_test_" + Guid.NewGuid().ToString("N"));
                string source = Path.Combine(root, "source"), target = Path.Combine(root, "target");
                Directory.CreateDirectory(Path.Combine(source, "Xbox"));
                try {
                    var a = new ReflowProfile { Name = "A" };
                    a.Steps.Add(new ProfileStep(1, 150, 60));
                    a.Save(Path.Combine(source, "A.xml"));
                    a.Save(Path.Combine(source, "Xbox", "A.rlprofile"));
                    File.WriteAllText(Path.Combine(source, "other.xml"), "<something/>");
                    Eq(2, SetupBackup.CountProfiles(source));
                    var backup = SetupBackup.Create(new AppSettings { LastProfilePath = Path.Combine(source, "Xbox", "A.rlprofile") }, source);
                    Eq(2, backup.Profiles.Count);
                    Eq(0, backup.Unreadable.Count); // another program's .xml isn't a profile that got left out
                    backup.Profiles.Add(new BackupProfile { FileName = @"..\..\outside.rlprofile", Profile = a });
                    Eq(3, backup.RestoreProfiles(target).Added);
                    True(File.Exists(Path.Combine(target, "A.xml")) && File.Exists(Path.Combine(target, "Xbox", "A.rlprofile")), "same folders");
                    Eq(3, Directory.GetFiles(target, "*", SearchOption.AllDirectories).Length);
                    Eq(Path.Combine(target, "Xbox", "A.rlprofile"), backup.SettingsForThisPc(new AppSettings(), target).LastProfilePath);
                } finally {
                    Directory.Delete(root, true);
                }
            });

            Run("Stop: a damaged frame is sent again, and the controller is asked whether it stopped", () => {
                using var c = NewFaulty(out var line, out var sim, retries: 1);
                var dev = new Pc410Device(c);
                dev.Start(0);
                line.OnFrame = f => f == "OS=>0000" && line.Sent(f) == 1 ? Fault.Damage : Fault.None;
                dev.Stop();
                Eq(2, line.Sent("OS=>0000"));
                Eq(ProgramState.Idle, dev.ReadState());
                // A real refusal still ends as one.
                sim.RefusedWrites.Add("SL");
                Throws<Pc410NakException>(() => c.Write("SL", "50"));
            });

            Run("Stop: a program that keeps running is reported, not called stopped", () => {
                using var c = NewFaulty(out var line, out _);
                var dev = new Pc410Device(c);
                dev.Start(0);
                line.OnFrame = f => f == "OS=>0000" ? Fault.AckOnly : Fault.None;
                True(Catch<Pc410Exception>(dev.Stop).Message.Contains("still running"), "says so");
                Eq(3, line.Sent("OS=>0000"));
                line.OnFrame = null;
                dev.Stop();
            });

            Run("Stop goes ahead of requests that aren't answered, between their retries too", () => {
                var device = new DeviceService();
                try {
                    device.ConnectAsync(new ConnectionOptions { UseSimulator = true, PollIntervalMs = 5000, ResponseTimeoutMs = 300, Retries = 5 }).Wait();
                    device.RunAsync(d => d.Start(0)).Wait();
                    // Six attempts of 300 ms each, for one parameter after the other.
                    var slow = device.RunAsync(d => {
                        for (int i = 0; i < 5; i++) d.Client.Read("zz");
                    });
                    Thread.Sleep(100);
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    device.RunStopAsync(d => d.Stop()).Wait();
                    True(sw.ElapsedMilliseconds < 900, $"stopped after {sw.ElapsedMilliseconds} ms");
                    True(Catch<AggregateException>(slow.Wait).InnerException is OperationCanceledException, "the other operation gave way");
                    Eq(ProgramState.Idle, device.RunAsync(d => d.ReadState()).Result);
                } finally {
                    device.Dispose();
                }
            });

            Run("Stop for one controller cuts short an operation on both that waits for the other", () => {
                DeviceService ir = new(), bed = new();
                try {
                    var options = new ConnectionOptions { UseSimulator = true, PollIntervalMs = 5000, ResponseTimeoutMs = 300, Retries = 5 };
                    ir.ConnectAsync(options).Wait();
                    bed.ConnectAsync(options).Wait();
                    var both = DeviceService.RunBothAsync(ir, bed, (a, b) => b.Client.Read("zz"));
                    Thread.Sleep(100);
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    ir.RunStopAsync(d => d.Stop()).Wait();
                    True(sw.ElapsedMilliseconds < 900, $"stopped after {sw.ElapsedMilliseconds} ms");
                    True(Catch<AggregateException>(() => both.Wait()).InnerException is OperationCanceledException, "gave way");
                } finally {
                    ir.Dispose();
                    bed.Dispose();
                }
            });

            Run("Stop ends an auto-tune as well, even if the program's own Stop gets lost", () => {
                using var c = NewFaulty(out var line, out _, retries: 0);
                var dev = new Pc410Device(c);
                dev.SetAutoTune(true);
                dev.Stop();
                Eq(true, dev.ReadAutoTune()); // the program's Stop alone doesn't
                line.OnFrame = f => f.StartsWith("OS=") ? Fault.LoseRequest : Fault.None;
                dev.StopHeating(); // no program runs, so its lost Stop doesn't matter
                Eq(false, dev.ReadAutoTune());
            });

            Run("Stop is reported as failed when the controller doesn't answer any more", () => {
                using var c = NewFaulty(out var line, out _, retries: 0);
                var dev = new Pc410Device(c);
                dev.Start(0);
                line.OnFrame = f => Fault.LoseRequest;
                Throws<Pc410TimeoutException>(dev.StopHeating);
                line.OnFrame = null;
                dev.StopHeating();
                Eq(ProgramState.Idle, dev.ReadState());
            });

            Run("A start whose reply got lost is stopped again, with one controller too", () => {
                using var c = NewFaulty(out var line, out _);
                var dev = new Pc410Device(c);
                line.OnFrame = f => f == "OS=>0002" ? Fault.LoseReply : Fault.None;
                True(Catch<Pc410Exception>(() => PatternPair.Start(dev, null, 0)).Message.Contains("stopped again"), "says so");
                Eq(ProgramState.Idle, dev.ReadState());
            });

            Run("A failed pair start stops the IR first, without waiting for a bed that doesn't answer", () => {
                using var ci = NewFaulty(out var irLine, out _);
                using var cb = NewFaulty(out var bedLine, out _);
                Pc410Device ir = new(ci), bed = new(cb);
                bedLine.OnFrame = f => bedLine.Sent("OS=>0002") > 0 ? Fault.LoseRequest : Fault.None; // goes silent with the start
                var ex = Catch<Pc410Exception>(() => PatternPair.Start(ir, bed, 0));
                True(ex.Message.Contains("every program stopped: Bed Heat"), ex.Message);
                Eq(ProgramState.Idle, ir.ReadState());
                True(irLine.When("OS=>0000") < bedLine.When("OS=>0000"), "the IR's Stop went out first");
            });

            Run("A start is refused while a program is on hold: Run would carry on with that one", () => {
                using var c = NewSim(out _);
                var dev = new Pc410Device(c);
                dev.Start(0);
                dev.Hold();
                True(Catch<Pc410Exception>(() => PatternPair.Start(dev, null, 0)).Message.Contains("on hold"), "says why");
                Eq(ProgramState.Hold, dev.ReadState());
                dev.Stop();
            });

            Run("An error on one of two controllers says which one", () => {
                using var ci = NewSim(out _);
                using var cb = NewFaulty(out var bedLine, out _);
                Pc410Device ir = new(ci), bed = new(cb);
                bedLine.OnFrame = f => Fault.LoseRequest;
                var ex = Catch<NamedControllerException>(() => PatternPair.Read(ir, bed, 0, null, CancellationToken.None));
                Eq("Bed Heat", ex.ControllerName);
                True(DeviceService.Describe(ex).StartsWith("Bed Heat: The controller did not answer"), DeviceService.Describe(ex));
            });

            Run("Stop before the first step is written leaves the pattern as it was", () => {
                using var c = NewSim(out _);
                var dev = new Pc410Device(c);
                var p = new ReflowProfile { Holdback = 5 };
                p.Steps.Add(new ProfileStep(1, 100, 10));
                using var cts = new CancellationTokenSource();
                Throws<OperationCanceledException>(() => dev.UploadProfile(p, 0, UnusedStepMode.Zeros, true,
                    new SyncProgress(o => { if (o.Text.Contains("holdback")) cts.Cancel(); }), cts.Token));
                Eq(3, dev.DownloadProfile(0, null, CancellationToken.None).Steps.Count); // the simulator's demo pattern
            });

            Run("Verifying compares each value to the decimals it was written with", () => {
                False(Pc410Device.ValuesMatch("0.05", "0", 2), "a ramp that was rounded away");
                False(Pc410Device.ValuesMatch("0.25", "0.2", 2), "a ramp cut to one decimal");
                True(Pc410Device.ValuesMatch("0.25", "0.25", 2), "same");
                True(Pc410Device.ValuesMatch("160.5", "160.50", 1), "a target in another format");
                False(Pc410Device.ValuesMatch("0.05", "0", ControllerUnits.MinutesBased.DwellDecimals), "a hold of 3 s in minutes");
            });

            Run("A reading that's missed a few times is asked for again within 2 s once it has answered", () => {
                using var c = NewSim(out var sim);
                c.ResponseTimeoutMs = 60;
                var dev = new Pc410Device(c);
                True(dev.ReadTelemetry(in2: true).Pv2.HasValue, "answered");
                sim.HideBedInput = true;
                for (int i = 0; i < 4; i++) dev.ReadTelemetry(in2: true);
                sim.HideBedInput = false;
                var sw = System.Diagnostics.Stopwatch.StartNew();
                True(WaitFor(() => dev.ReadTelemetry(in2: true).Pv2.HasValue, 4000), "comes back");
                True(sw.ElapsedMilliseconds < 2600, $"after {sw.ElapsedMilliseconds} ms (the bed control bridges 5 s)");
            });

            Run("The end of a program isn't taken for its first step", () => {
                using var c = NewFaulty(out var line, out var sim);
                var dev = new Pc410Device(c);
                var p = new ReflowProfile();
                p.Steps.Add(new ProfileStep(2, 100, 10));
                p.Steps.Add(new ProfileStep(1, 150, 10));
                dev.UploadProfile(p, 1, UnusedStepMode.Zeros, false, null, CancellationToken.None);
                dev.Start(1);
                sim.Advance(60);
                Eq(2, dev.ReadTelemetry().Segment);
                // It ends just after the program state was read: SE says 0, which is also the first segment of one that runs.
                line.OnFrame = f => {
                    if (f != "SE?") return Fault.None;
                    line.OnFrame = null;
                    sim.Advance(5000);
                    return Fault.None;
                };
                var t = dev.ReadTelemetry();
                Eq(ProgramState.Idle, t.State);
                Eq(0, t.Segment);
            });

            Run("One lost reply doesn't make a limit, a setting or auto-tune look missing", () => {
                using var c = NewFaulty(out var line, out var sim, retries: 0);
                var dev = new Pc410Device(c);
                line.OnFrame = f => f is "HS?" or "XP?" or "XS?" && line.Sent(f) == 1 ? Fault.LoseReply : Fault.None;
                Eq(260.0, dev.ReadSetpointLimits().High);
                Eq(10.0, dev.ReadSetting(TuningCatalog.Proportional));
                Eq(false, dev.ReadAutoTune());
                sim.MissingParameters.Add("TD");
                Eq(null, dev.ReadSetting(TuningCatalog.Derivative));
                int asked = line.Sent("TD?");
                dev.ReadSetting(TuningCatalog.Derivative);
                Eq(asked, line.Sent("TD?")); // found out once
            });

            Run("A late answer isn't taken for the one to the next command", () => {
                using var c = NewFaulty(out var line, out _, retries: 1);
                c.ResponseTimeoutMs = 120;
                // Both attempts are answered, but too late for the first one: its answer comes in during the second, and the
                // second's while the next command would be waiting for its own.
                line.OnFrame = f => f == "SP?" ? Fault.Late : Fault.None;
                line.LateMs = 220;
                c.ReadNumber("SP");
                line.OnFrame = null;
                for (int i = 0; i < 3; i++) True(c.ReadNumber("PV") > 0, "the right parameter, at once");
                Eq(3, line.Sent("PV?"));
            });

            Run("Units changed while connecting are the ones that are used", () => {
                var device = new DeviceService();
                try {
                    var connecting = device.ConnectAsync(new ConnectionOptions { UseSimulator = true });
                    device.SetUnits(ControllerUnits.MinutesBased);
                    connecting.Wait();
                    Eq(RampUnit.PerMinute, device.RunAsync(d => d.Units.Ramp).Result);
                } finally {
                    device.Dispose();
                }
            });

            Run("Disconnecting doesn't wait for a controller that doesn't answer", () => {
                var device = new DeviceService();
                device.ConnectAsync(new ConnectionOptions { UseSimulator = true, ResponseTimeoutMs = 300, Retries = 5 }).Wait();
                var slow = device.RunAsync(d => {
                    for (int i = 0; i < 5; i++) d.Client.Read("zz");
                });
                Thread.Sleep(100);
                var sw = System.Diagnostics.Stopwatch.StartNew();
                device.Dispose();
                True(sw.ElapsedMilliseconds < 800, $"took {sw.ElapsedMilliseconds} ms");
                Throws<AggregateException>(slow.Wait);
            });

            Run("Console: a checksum that equals a control code is shown as a number", () => {
                var f = Pc410Protocol.BuildReadResponse("SP", "81.2");
                Eq(Pc410Protocol.NAK, f[f.Length - 1]);
                Eq("<STX>SP81.2<ETX>[15]", Pc410Protocol.Describe(f, 0, f.Length));
            });

            Run("RS485 echo without an answer is a missing answer", () => {
                var echo = new EchoTransport(new ScriptedTransport());
                echo.Open();
                using var c = new Pc410Client(echo, 1) { ResponseTimeoutMs = 60, Retries = 0 };
                Throws<Pc410TimeoutException>(() => c.Write("SL", "50"));
                Throws<Pc410TimeoutException>(() => c.Read("PV"));
            });

            Run("A pattern whose holds or ramps were changed elsewhere isn't the saved one any more", () => {
                var p = ProfilePresets.All[0].Create();
                var saved = PatternSync.From(1, p);
                True(saved.Matches(p) && saved.MatchesPair(p), "unchanged");
                p.Steps[0].HoldSeconds += 2;
                p.Steps[0].RampRate += 0.004;
                True(saved.Matches(p) && saved.MatchesPair(p), "rounded by the controller");
                p.Steps[0].HoldSeconds = 900;
                False(saved.Matches(p) || saved.MatchesPair(p), "another hold");
                p = ProfilePresets.All[0].Create();
                p.Steps[1].RampRate = 3;
                False(saved.Matches(p) || saved.MatchesPair(p), "another ramp");
                p = ProfilePresets.All[0].Create();
                p.Steps[1].BedRampRate = 3;
                True(saved.Matches(p), "a single PC410 doesn't hold the bed's ramps");
                False(saved.MatchesPair(p), "a second one does");
                saved.HoldList = saved.IrRampList = "";
                p.Steps[1].HoldSeconds = 500;
                True(saved.Matches(p), "written by an older version: only what it saved is compared");
            });

            Run("The same program: what counts, and what a controller's rounding explains", () => {
                ReflowProfile a = ProfilePresets.All[0].Create(), b = ProfilePresets.All[0].Create();
                b.Name = "Other name";
                b.Steps[0].RampRate += 0.004;
                True(ProfileMath.SameProgram(a, b, true), "a name and a rounded ramp don't matter");
                b.Steps[0].BedTarget += 40;
                b.Steps[0].BedRampRate += 1;
                True(ProfileMath.SameProgram(a, b, false), "the bed doesn't count without a bed heater");
                False(ProfileMath.SameProgram(a, b, true), "but it does with one");
                False(ProfileMath.SameProgram(a, null, false), "nothing known");
                b = ProfilePresets.All[0].Create();
                b.Steps[2].Target += 5;
                False(ProfileMath.SameProgram(a, b, false), "another target");
            });

            Run("Pattern comparison includes the waits and the bed holdback with a bed heater", () => {
                ReflowProfile a = ProfilePresets.All[0].Create(), b = ProfilePresets.All[0].Create();
                b.Steps[1].WaitForBed = b.Steps[1].WaitForIr = false;
                b.BedHoldback = 30;
                (b.Steps[0].BedRampRate, b.Steps[0].RampRate) = (a.Steps[0].BedRampRate, a.Steps[0].RampRate + 0.01);
                Eq(1, ProfileMath.Differences(a, b, false).Count);
                var with = ProfileMath.Differences(a, b, true);
                Eq(3, with.Count);
                True(with.Any(d => d.Contains("waits: editor for bed and IR, pattern none")), string.Join(" | ", with));
                True(with.Any(d => d.Contains("1.01 °C/s")), string.Join(" | ", with));
            });

            Run("Values that aren't numbers, or can't be, don't get through", () => {
                var s = new AppSettings { MaxTemperature = double.NaN, PreviewStartTemperature = double.NaN, SimulatorSpeed = double.NaN, SettingsVersion = 2 };
                s.Bed.MaxTemperature = double.NaN;
                s.Bed.Switching.ProportionalBand = double.NaN;
                s.Bed.Switching.TemperatureOffset = double.NaN;
                s.Sanitize();
                Eq(0.0, s.Bed.Switching.TemperatureOffset);
                Eq(-BedSwitchSettings.MaxOffset, new BedSwitchSettings { TemperatureOffset = -500 }.Sanitize().TemperatureOffset);
                Eq(BedSwitchSettings.MaxOffset, new BedSwitchSettings { TemperatureOffset = 500 }.Sanitize().TemperatureOffset);
                Eq(-3.5, new BedSwitchSettings { TemperatureOffset = -3.5 }.Sanitize().TemperatureOffset);
                Eq(260.0, s.MaxTemperature);
                Eq(260.0, s.Bed.MaxTemperature);
                Eq(25.0, s.PreviewStartTemperature);
                Eq(1.0, s.SimulatorSpeed);
                Eq(15.0, s.Bed.Switching.ProportionalBand);
                var p = new ReflowProfile();
                p.Steps.Add(new ProfileStep(1, double.NaN, 10));
                True(p.Validate(260).Any(), "a target that isn't a number");
                Eq("999:00:00", ProfileMath.FormatDuration(1e13));
            });

            Run("Notes pasted from another program can be saved", () => {
                var p = ProfilePresets.All[0].Create();
                p.Notes = "First line\vsecond line\u0001 \U0001F525";
                string path = Path.Combine(Path.GetTempPath(), "reflowlink_test_" + Guid.NewGuid().ToString("N") + ReflowProfile.FileExtension);
                try {
                    p.Save(path);
                    Eq("First line\nsecond line \U0001F525", ReflowProfile.Load(path).Notes);
                } finally {
                    File.Delete(path);
                }
            });

            Run("A file that can't be replaced stays as it was", () => {
                string folder = Path.Combine(Path.GetTempPath(), "reflowlink_test_" + Guid.NewGuid().ToString("N"));
                string path = Path.Combine(folder, "a.txt");
                try {
                    SafeFile.Write(path, f => f.WriteByte((byte)'1'));
                    // No such folder for the backup: neither the swap nor the copy can work.
                    Throws<DirectoryNotFoundException>(() => SafeFile.Write(path, f => f.WriteByte((byte)'2'), Path.Combine(folder, "missing", "a.bak")));
                    Eq("1", File.ReadAllText(path));
                    Eq(1, Directory.GetFiles(folder).Length);
                    SafeFile.Write(path, f => f.WriteByte((byte)'3'), path + ".bak");
                    Eq("3", File.ReadAllText(path));
                    Eq("1", File.ReadAllText(path + ".bak"));
                } finally {
                    Directory.Delete(folder, true);
                }
            });

            Run("CSV recordings of a fast simulator count its process time, and can be read while they're written", () => {
                string folder = Path.Combine(Path.GetTempPath(), "reflowlink_test_" + Guid.NewGuid().ToString("N"));
                try {
                    using var r = new CsvRecorder(folder, "fast", timeScale: 10);
                    var start = DateTime.Now;
                    r.Write(new Telemetry { Time = start, Pv = 25, State = ProgramState.Running });
                    r.Write(new Telemetry { Time = start.AddSeconds(3), Pv = 60, State = ProgramState.Running });
                    var run = RecordedRun.Load(r.FilePath); // still being recorded to
                    Eq(30.0, run.Ir[1].Time, 0.11);
                } finally {
                    Directory.Delete(folder, true);
                }
            });

            Run("Updates: a long paragraph in the release notes is cut, not left out", () => {
                string text = UpdateChecker.Summary(string.Join(" ", Enumerable.Repeat("word", 300)));
                True(text.Length is > 400 and < 510 && text.EndsWith("word …"), text);
            });

            Run("Constant temperature: written as 8 holds, saved with the profile's own steps", () => {
                var p = new ReflowProfile { Name = "Dry board" };
                p.Steps.Add(new ProfileStep(1, 120, 60) { WaitForBed = true });
                Eq(false, p.ConstantTemperature);
                Eq(150.0, p.ConstantTarget);
                True(ReferenceEquals(p, p.ForController()), "off: the steps are written");

                p.ConstantTemperature = true;
                p.ConstantTarget = 125;
                p.ConstantBedTarget = 100;
                Eq(1.0, p.ConstantRamp);
                Eq(1.0, p.ConstantBedRamp);
                p.ConstantRamp = 2;
                p.ConstantBedRamp = 0.5;
                var written = p.ForController();
                Eq(8, written.Steps.Count);
                True(written.Steps.All(s => s.Target == 125 && s.BedTarget == 100 && s.HoldSeconds == ReflowProfile.ConstantHoldSeconds && !s.WaitForBed),
                    "8 steps at the temperature with the longest hold");
                True(written.Steps.All(s => s.RampRate == 2), "the IR ramp");
                var bed = written.ForBed();
                True(bed.Steps.Count == 8 && bed.Steps.All(s => s.RampRate == 0.5 && s.Target == 100 && s.HoldSeconds == ReflowProfile.ConstantHoldSeconds),
                    "the bed ramps at its own rate");
                Eq(150.0, ProfileMath.BuildBedCurve(written, 25, 25, false).Points[1].Time); // 75 °C at 0.5 °C/s
                Eq(50.0, ProfileMath.BuildPlannedCurve(written, 25).Points[1].Time); // 100 °C at 2 °C/s
                Eq(1, p.Steps.Count); // the profile's own steps are left alone
                True(ProfileMath.BuildPlannedCurve(written, 25).TotalSeconds > 22 * 3600, "about 22 hours");
                Eq(0, written.Validate(260, 260).Count());

                string path = Path.Combine(Path.GetTempPath(), "reflowlink_constant_test.rlprofile");
                try {
                    p.Save(path);
                    var loaded = ReflowProfile.Load(path);
                    True(loaded.ConstantTemperature, "mode saved");
                    Eq(125.0, loaded.ConstantTarget);
                    Eq(100.0, loaded.ConstantBedTarget);
                    Eq(2.0, loaded.ConstantRamp);
                    Eq(0.5, loaded.ConstantBedRamp);
                    Eq(1, loaded.Steps.Count);
                    Eq(120.0, loaded.Steps[0].Target);
                    // A file from an older version has none of it: off, at the default temperature.
                    File.WriteAllText(path, "<ReflowProfile><Name>Old</Name><Steps><Step ramp=\"1\" target=\"150\" hold=\"30\" /></Steps></ReflowProfile>");
                    var old = ReflowProfile.Load(path);
                    False(old.ConstantTemperature, "off in old files");
                    Eq(150.0, old.ConstantTarget);
                    Eq(1.0, old.ConstantRamp);
                } finally {
                    File.Delete(path);
                }
            });

            Run("Constant temperature: a pattern read back from the controller is recognised", () => {
                foreach (var units in new[] { ControllerUnits.SecondsBased, ControllerUnits.MinutesBased }) {
                    var sim = new SimulatedPc410(1, 1, units);
                    sim.Open();
                    using var c = new Pc410Client(sim, 1) { ResponseTimeoutMs = 150, Retries = 1 };
                    var dev = new Pc410Device(c) { Units = units };
                    var p = new ReflowProfile { ConstantTemperature = true, ConstantTarget = 180 };
                    var res = dev.UploadProfile(p.ForController(), 6, UnusedStepMode.Zeros, true, null, CancellationToken.None);
                    Eq(0, res.Warnings.Count);
                    var back = dev.DownloadProfile(6, null, CancellationToken.None);
                    False(back.ConstantTemperature, "not marked until checked");
                    back.MarkConstantIfItIs();
                    True(back.ConstantTemperature, "recognised (" + units.Dwell + ")");
                    Eq(180.0, back.ConstantTarget);
                    Eq(1.0, back.ConstantRamp);
                }
                var normal = new ReflowProfile();
                for (int i = 0; i < 8; i++) normal.Steps.Add(new ProfileStep(1, 150, 60));
                normal.MarkConstantIfItIs();
                False(normal.ConstantTemperature, "short holds: an ordinary profile");
            });

            Run("Constant temperature: a second PC410 may ramp at its own rate", () => {
                using var ci = NewSim(out _);
                using var cb = NewSim(out _);
                var ir = new Pc410Device(ci);
                var bed = new Pc410Device(cb);
                var p = new ReflowProfile { ConstantTemperature = true, ConstantTarget = 160, ConstantBedTarget = 120, ConstantRamp = 1.5, ConstantBedRamp = 0.3 };
                PatternPair.Write(ir, bed, p.ForController(), 7, UnusedStepMode.Zeros, true, null, CancellationToken.None);
                var checkedPair = PatternPair.Check(ir, bed, 7, 260, 260, null, CancellationToken.None); // not refused as a mismatch
                checkedPair.MarkConstantIfItIs();
                True(checkedPair.ConstantTemperature, "recognised");
                Eq(1.5, checkedPair.ConstantRamp);
                Eq(0.3, checkedPair.ConstantBedRamp);
                Eq(120.0, checkedPair.ConstantBedTarget);
                var read = PatternPair.Read(ir, bed, 7, null, CancellationToken.None);
                Eq(0, read.Warnings.Count);

                // Each heater has its own ramps; the holds must match.
                var a = new ReflowProfile();
                a.Steps.Add(new ProfileStep(1, 150, 30));
                var b = a.Clone();
                b.Steps[0].RampRate = 2;
                var warnings = new List<string>();
                var both = ReflowProfile.Combine(a, b, warnings);
                Eq(0, warnings.Count);
                Eq(2.0, both.Steps[0].BedRampRate);
                Eq(1.0, both.Steps[0].RampRate);
                b.Steps[0].HoldSeconds = 40;
                ReflowProfile.Combine(a, b, warnings);
                Eq(1, warnings.Count);
            });

            Run("SE: a plain step, or \"0.0NN\" (zero-based segment, ramp and dwell counted separately)", () => {
                var run = ProgramState.Running;
                Eq((int?)3, Pc410Device.DecodeSegment(3, run));                   // plain step number
                Eq((int?)1, Pc410Device.DecodeSegment(0.000, run));               // step 1 ramp
                Eq((int?)1, Pc410Device.DecodeSegment(0.001, run));               // step 1 dwell
                Eq((int?)6, Pc410Device.DecodeSegment(0.011, ProgramState.Hold)); // step 6 dwell, on hold
                Eq((int?)7, Pc410Device.DecodeSegment(0.012, run));               // step 7 ramp
                Eq((int?)8, Pc410Device.DecodeSegment(0.015, run));               // step 8 dwell
                Eq((int?)0, Pc410Device.DecodeSegment(0.000, ProgramState.Idle)); // idle: no step
                Eq((int?)null, Pc410Device.DecodeSegment(0.004, ProgramState.Unknown));
                Eq((int?)1, Pc410Device.DecodeSegment(1, ProgramState.Unknown));  // a plain step needs no state
            });

            Run("Start warning: a heater more than its holdback above step 1's set temperature", () => {
                Eq("The Top IR is at 169 °C, more than its 5 °C holdback above step 1's set temperature (153 °C).",
                    ProfileMath.TooHotToStart("The Top IR", 169, 153, 5));
                Eq(null, ProfileMath.TooHotToStart("The Top IR", 158, 153, 5));   // within the holdback
                Eq(null, ProfileMath.TooHotToStart("The Top IR", 25, 153, 5));    // below: it simply heats up
                Eq(null, ProfileMath.TooHotToStart("The bed", null, 153, 5));     // no reading
                Eq(null, ProfileMath.TooHotToStart("The bed", 200, null, 5));     // pattern not known
            });

            Run("Pattern comparison lists what differs", () => {
                var a = new ReflowProfile { Holdback = 5 };
                a.Steps.Add(new ProfileStep(1, 150, 30) { BedTarget = 140 });
                a.Steps.Add(new ProfileStep(1, 200, 10));
                var b = a.Clone();
                Eq(0, ProfileMath.Differences(a, b, true).Count);
                b.Steps[0].Target = 155;
                b.Steps[0].BedTarget = 120;
                b.Steps.RemoveAt(1);
                var d = ProfileMath.Differences(a, b, true);
                Eq(3, d.Count);
                Eq(2, ProfileMath.Differences(a, b, false).Count);
            });

            Run("END marker mode terminates the program", () => {
                using var c = NewSim(out _);
                var dev = new Pc410Device(c);
                var p = new ReflowProfile();
                p.Steps.Add(new ProfileStep(1, 100, 5));
                dev.UploadProfile(p, 7, UnusedStepMode.EndMarker, true, null, CancellationToken.None);
                Eq("END", c.Read("r2"));
                Eq(1, dev.DownloadProfile(7, null, CancellationToken.None).Steps.Count);
            });

            Run("Pattern cannot change while a program runs", () => {
                using var c = NewSim(out _);
                var dev = new Pc410Device(c);
                dev.Start(0);
                Eq(ProgramState.Running, dev.ReadState());
                Throws<Pc410Exception>(() => dev.SelectPattern(3));
                dev.Hold();
                Eq(ProgramState.Hold, dev.ReadState());
                dev.Resume();
                Eq(ProgramState.Running, dev.ReadState());
                dev.Stop();
                Eq(ProgramState.Idle, dev.ReadState());
            });

            Run("Simulated run follows the profile and finishes", () => {
                using var c = NewSim(out var sim);
                sim.Speed = 50;
                var dev = new Pc410Device(c);
                var p = new ReflowProfile();
                p.Steps.Add(new ProfileStep(2, 100, 10));
                p.Steps.Add(new ProfileStep(1, 150, 10));
                dev.UploadProfile(p, 1, UnusedStepMode.Zeros, false, null, CancellationToken.None);
                dev.Start(1);
                double maxPv = 0, maxSp = 0;
                var seenSeg = new HashSet<int>();
                var deadline = DateTime.Now.AddSeconds(15);
                ProgramState st = ProgramState.Running;
                while (DateTime.Now < deadline) {
                    var t = dev.ReadTelemetry();
                    maxPv = Math.Max(maxPv, t.Pv ?? 0);
                    maxSp = Math.Max(maxSp, t.Sp ?? 0);
                    if (t.Segment.HasValue) seenSeg.Add(t.Segment.Value);
                    st = t.State;
                    if (st == ProgramState.Idle) break;
                    Thread.Sleep(50);
                }
                Eq(ProgramState.Idle, st);
                True(maxSp >= 149.9, "setpoint reached 150, got " + maxSp);
                True(maxPv > 140, "PV followed, max " + maxPv);
                True(seenSeg.Contains(1) && seenSeg.Contains(2), "segments 1 and 2 reported");
            });

            Run("Unit conversion: per-minute ramp, minute dwell", () => {
                var u = ControllerUnits.MinutesBased;
                Eq(36.0, u.RampToNative(0.6));
                Eq(0.6, u.RampFromNative(36));
                Eq(0.5, u.DwellToNative(30));
                Eq(90, u.DwellFromNative(1.5));
                var sec = ControllerUnits.SecondsBased;
                Eq(0.6, sec.RampToNative(0.6));
                Eq(45, sec.DwellFromNative(45));
            });

            Run("Profile round trip on a minutes-based controller", () => {
                var sim = new SimulatedPc410(1, 1, ControllerUnits.MinutesBased);
                sim.Open();
                using var c = new Pc410Client(sim, 1) { ResponseTimeoutMs = 150, Retries = 1 };
                var dev = new Pc410Device(c) { Units = ControllerUnits.MinutesBased };
                var p = new ReflowProfile();
                p.Steps.Add(new ProfileStep(0.6, 150, 30));
                p.Steps.Add(new ProfileStep(1.25, 200, 90));
                var res = dev.UploadProfile(p, 2, UnusedStepMode.Zeros, true, null, CancellationToken.None);
                Eq(0, res.Warnings.Count);
                Eq("36", c.Read("r1"));
                Eq("0.5", c.Read("t1"));
                Eq("75", c.Read("r2"));
                Eq("1.5", c.Read("t2"));
                var back = dev.DownloadProfile(2, null, CancellationToken.None);
                Eq(2, back.Steps.Count);
                Eq(0.6, back.Steps[0].RampRate);
                Eq(30, back.Steps[0].HoldSeconds);
                Eq(1.25, back.Steps[1].RampRate);
                Eq(90, back.Steps[1].HoldSeconds);
            });

            Run("Minutes-based simulator runs a profile at the right speed", () => {
                var sim = new SimulatedPc410(1, 50, ControllerUnits.MinutesBased);
                sim.Open();
                using var c = new Pc410Client(sim, 1) { ResponseTimeoutMs = 150, Retries = 1 };
                var dev = new Pc410Device(c) { Units = ControllerUnits.MinutesBased };
                var p = new ReflowProfile();
                p.Steps.Add(new ProfileStep(2, 100, 10));
                dev.UploadProfile(p, 1, UnusedStepMode.Zeros, false, null, CancellationToken.None);
                dev.Start(1);
                var sw = System.Diagnostics.Stopwatch.StartNew();
                ProgramState st = ProgramState.Running;
                double maxSp = 0;
                while (sw.ElapsedMilliseconds < 10000) {
                    var t = dev.ReadTelemetry();
                    maxSp = Math.Max(maxSp, t.Sp ?? 0);
                    st = t.State;
                    if (st == ProgramState.Idle) break;
                    Thread.Sleep(40);
                }
                Eq(ProgramState.Idle, st);
                True(maxSp >= 99.9, "setpoint reached 100, got " + maxSp);
                // ~38 s of process time at 50x speed: well under 10 s of wall time, but not instant.
                True(sw.ElapsedMilliseconds > 300, "program finished suspiciously fast");
            });

            Run("An old default temperature limit moves to 260 °C once", () => {
                var old = new AppSettings { StationId = "achi-ir6500", MaxTemperature = 230 };
                Eq(260.0, old.Sanitize().MaxTemperature);
                Eq(AppSettings.CurrentVersion, old.SettingsVersion);
                var custom = new AppSettings { StationId = "achi-ir6500", MaxTemperature = 240 };
                Eq(240.0, custom.Sanitize().MaxTemperature);
                var current = new AppSettings { StationId = "achi-ir6500", MaxTemperature = 230, SettingsVersion = AppSettings.CurrentVersion };
                Eq(230.0, current.Sanitize().MaxTemperature); // chosen after the change: kept
            });

            Run("Station catalog and settings", () => {
                Eq("achi-ir6500", StationCatalog.Find("unknown-id").Id);
                Eq(260.0, StationCatalog.Find("achi-ir6000").MaxTemperature);
                var s = new AppSettings();
                False(s.StationChosen, "no station before first run");
                s.SelectStation(StationCatalog.GenericId);
                Eq(260.0, s.MaxTemperature);
                s.GenericRampUnit = RampUnit.PerSecond;
                s.GenericDwellUnit = DwellUnit.Minutes;
                Eq(RampUnit.PerSecond, s.Units.Ramp);
                Eq(DwellUnit.Minutes, s.Units.Dwell);
                s.SelectStation("achi-ir-pro-sc");
                Eq(DwellUnit.Seconds, s.Units.Dwell);
                Eq(260.0, s.MaxTemperature);
            });

            Run("Targets above the controller limit are refused before writing", () => {
                using var c = NewSim(out _);
                var dev = new Pc410Device(c);
                var ok = new ReflowProfile();
                ok.Steps.Add(new ProfileStep(1, 150, 10));
                dev.UploadProfile(ok, 3, UnusedStepMode.Zeros, false, null, CancellationToken.None);
                var limits = dev.ReadSetpointLimits();
                Eq(260.0, limits.High);
                var hot = new ReflowProfile();
                hot.Steps.Add(new ProfileStep(1, 200, 10));
                hot.Steps.Add(new ProfileStep(1, 270, 10));
                var ex = Catch<ProfileRejectedException>(() => dev.UploadProfile(hot, 3, UnusedStepMode.Zeros, true, null, CancellationToken.None));
                False(ex.PatternChanged, "nothing written");
                True(ex.Issues[0].Contains("HS = 260"), ex.Issues[0]);
                Eq("150.0", c.Read("l1"));
            });

            Run("A target the controller rejects stops the write and clears the pattern", () => {
                using var c = NewSim(out var sim);
                sim.HideSetpointLimits = true;
                var dev = new Pc410Device(c);
                var hot = new ReflowProfile();
                hot.Steps.Add(new ProfileStep(1, 200, 10));
                hot.Steps.Add(new ProfileStep(1, 270, 10));
                hot.Steps.Add(new ProfileStep(1, 180, 10));
                var ex = Catch<ProfileRejectedException>(() => dev.UploadProfile(hot, 5, UnusedStepMode.Zeros, false, null, CancellationToken.None));
                True(ex.PatternChanged && ex.PatternCleared, "pattern cleared");
                True(ex.Issues.Count == 1 && ex.Issues[0].StartsWith("Step 2"), ex.Issues[0]);
                Eq("END", c.Read("r1"));
                Eq(0, dev.DownloadProfile(5, null, CancellationToken.None).Steps.Count);
            });

            Run("A target the controller silently limits is caught even without verify", () => {
                using var c = NewSim(out var sim);
                sim.HideSetpointLimits = true;
                sim.ClampTargets = true;
                var dev = new Pc410Device(c);
                var hot = new ReflowProfile();
                hot.Steps.Add(new ProfileStep(1, 275, 10));
                var ex = Catch<ProfileRejectedException>(() => dev.UploadProfile(hot, 6, UnusedStepMode.Zeros, false, null, CancellationToken.None));
                True(ex.PatternCleared, "pattern cleared");
                True(ex.Issues[0].Contains("changed to 260"), ex.Issues[0]);
            });

            Run("A communication failure mid-write blocks the pattern", () => {
                var sim = new SimulatedPc410(1);
                var flaky = new FlakyTransport(sim);
                flaky.Open();
                using var c = new Pc410Client(flaky, 1) { ResponseTimeoutMs = 60, Retries = 0 };
                var dev = new Pc410Device(c);
                var p = new ReflowProfile();
                p.Steps.Add(new ProfileStep(1, 150, 10));
                p.Steps.Add(new ProfileStep(1, 200, 10));
                flaky.SilentAfterWrites = 12; // limits, pattern, holdback and part of the steps get through
                var ex = Catch<ProfileRejectedException>(() => dev.UploadProfile(p, 4, UnusedStepMode.Zeros, false, null, CancellationToken.None));
                True(ex.Interrupted && ex.PatternChanged, "interrupted while writing");
                False(ex.PatternCleared, "controller silent, so the pattern couldn't be cleared");
                True(ex.Issues[0].StartsWith("Communication failed"), ex.Issues[0]);
            });

            Run("A glitch on HS never switches the limit check off", () => {
                var sim = new SimulatedPc410(1);
                var flaky = new FlakyTransport(sim);
                flaky.Open();
                using var c = new Pc410Client(flaky, 1) { ResponseTimeoutMs = 60, Retries = 0 };
                var dev = new Pc410Device(c);
                Eq(260.0, dev.ReadSetpointLimits().High);
                flaky.SilentAfterWrites = 0;
                Throws<Pc410TimeoutException>(() => dev.ReadSetpointLimits());
                flaky.SilentAfterWrites = int.MaxValue;
                Eq(260.0, dev.ReadSetpointLimits().High);
            });

            Run("Start check refuses a pattern outside the limits", () => {
                var sim = new SimulatedPc410(1, 1, null, 260);
                sim.Open();
                using var c = new Pc410Client(sim, 1) { ResponseTimeoutMs = 150, Retries = 1 };
                var dev = new Pc410Device(c);
                var p = new ReflowProfile();
                p.Steps.Add(new ProfileStep(1, 245, 10));
                dev.UploadProfile(p, 2, UnusedStepMode.Zeros, true, null, CancellationToken.None);
                Eq(1, dev.CheckPattern(2, 250, null, CancellationToken.None).Steps.Count);
                var ex = Catch<ProfileRejectedException>(() => dev.CheckPattern(2, 230, null, CancellationToken.None));
                True(ex.Issues[0].Contains("ReflowLink's limit"), ex.Issues[0]);
                c.Write("HS", "240");
                ex = Catch<ProfileRejectedException>(() => dev.CheckPattern(2, 250, null, CancellationToken.None));
                True(ex.Issues[0].Contains("HS = 240"), ex.Issues[0]);
            });

            Run("Planned curve timing", () => {
                var p = new ReflowProfile();
                p.Steps.Add(new ProfileStep(1, 125, 30));  // 100 s ramp + 30 s
                p.Steps.Add(new ProfileStep(0.5, 150, 0)); // 50 s ramp
                var c = ProfileMath.BuildPlannedCurve(p, 25);
                Eq(180.0, c.TotalSeconds);
                Eq(150.0, c.PeakTemp);
                Eq(2, c.StepStarts.Count);
                Eq("3:00", ProfileMath.FormatDuration(180));
            });

            Run("Profile validation", () => {
                var p = new ReflowProfile();
                p.Steps.Add(new ProfileStep(0, 250, 10));
                var errors = p.Validate(230).ToList();
                True(errors.Any(e => e.Contains("ramp")), "ramp error");
                True(errors.Any(e => e.Contains("230")), "limit error");
            });

            Run("Profile file save / load", () => {
                var p = ProfilePresets.All[1].Create();
                p.Holdback = 3.5;
                string path = Path.Combine(Path.GetTempPath(), "ir6500studio_test" + ReflowProfile.FileExtension);
                p.Save(path);
                var q = ReflowProfile.Load(path);
                File.Delete(path);
                Eq(p.Name, q.Name);
                Eq(p.Steps.Count, q.Steps.Count);
                Eq(3.5, q.Holdback);
                Eq(p.Steps[3].Target, q.Steps[3].Target);
                True(q.Steps.All(s => s.WaitForBed && s.WaitForIr), "new profiles have both waits on, and they're saved");
                File.WriteAllText(path, "<ReflowProfile><Name>Old</Name><Steps><Step ramp=\"1\" target=\"150\" hold=\"30\" /></Steps></ReflowProfile>");
                var old = ReflowProfile.Load(path);
                File.Delete(path);
                False(old.Steps[0].WaitForBed || old.Steps[0].WaitForIr, "a file without them keeps them off");
            });

            Console.WriteLine();
            Console.WriteLine($"{_pass} passed, {_fail} failed");
            return _fail == 0 ? 0 : 1;
        }

        // ------------------------------------------------------------------ helpers

        /// <summary>The IR heats quickly and the bed slowly: with Wait for Bed on step 1, the IR soon waits for the bed.</summary>
        private static ReflowProfile SlowBed() {
            var p = new ReflowProfile { Name = "Slow bed", Holdback = 5, BedHoldback = 5 };
            p.Steps.Add(new ProfileStep(5, 100, 5) { BedTarget = 60, BedRampRate = 0.2, WaitForBed = true, WaitForIr = true });
            p.Steps.Add(new ProfileStep(3, 120, 600) { BedTarget = 70, BedRampRate = 0.5 });
            return p;
        }

        /// <summary>
        /// The connections, coordinator and bed switch as the app sets them up, with simulators at 10x speed that have a
        /// profile in pattern 0. The simulators keep running when a connection is closed.
        /// </summary>
        private sealed class Rig : IDisposable {
            private readonly ConnectionOptions _options = new() { UseSimulator = true, SimulatorSpeed = 10, PollIntervalMs = 200, ResponseTimeoutMs = 100, Retries = 1 };
            private readonly bool _dual;
            private readonly ReflowProfile _profile;

            public Rig(BedMode mode, ReflowProfile profile) {
                _dual = mode == BedMode.SecondPc410;
                _profile = profile;
                var settings = new AppSettings { StationId = StationCatalog.DefaultId };
                settings.Bed.Mode = mode;
                settings.Bed.Switching.CycleSeconds = 4;
                settings.SetSync(0, profile);
                State = new ReflowLink.UI.AppState(settings, Ir, Bed);
                Ir.NewSimulator = _ => IrSim;
                Bed.NewSimulator = _ => BedSim;
                Ir.ConnectAsync(_options).Wait();
                if (_dual) Bed.ConnectAsync(_options).Wait();
                DeviceService.RunBothAsync(Ir, _dual ? Bed : Ir, (a, b) =>
                    PatternPair.Write(a, _dual ? b : null, profile, 0, UnusedStepMode.Zeros, true, null, CancellationToken.None)).Wait();
                State.SetSlotProfile(0, profile);
                Thread.Sleep(500);
            }

            public DeviceService Ir { get; } = new();
            public DeviceService Bed { get; } = new();
            public SimulatedPc410 IrSim { get; } = new(1, 10);
            public SimulatedPc410 BedSim { get; } = new(1, 10);
            public ReflowLink.UI.AppState State { get; }
            public SyncCoordinator Sync => State.Sync;

            public void Both(Action<Pc410Device> action) {
                Ir.RunAsync(d => { action(d); return true; }).Wait();
                if (_dual) Bed.RunAsync(d => { action(d); return true; }).Wait();
            }

            public void Start() {
                Sync.Reset();
                Sync.Sync = State.Settings.SyncFor(0);
                Both(d => d.Start(0));
                True(WaitFor(() => Ir.Last?.State == ProgramState.Running && (!_dual || Bed.Last?.State == ProgramState.Running), 3000), "running");
                Sync.RunStarted();
            }

            public void RunToWait() {
                Start();
                True(WaitFor(() => Sync.IrWaiting && Ir.Last.State == ProgramState.Hold, 10000), "the IR waits for the bed");
            }

            /// <summary>Lets the bed reach step 1's set temperature at once.</summary>
            public void HeatBed() {
                if (_dual) BedSim.Advance(400);
                else State.BedSwitch.Plan.Advance(400, IrSim.BedTemperature = _profile.Steps[0].BedTarget, false, _ => false);
            }

            public void ConnectAgain() => Ir.ConnectAsync(_options).Wait();

            /// <summary>What somebody does at the station itself: nothing in the app knows about it.</summary>
            public void OnPanel(SimulatedPc410 sim, Action<Pc410Device> press) => (sim == IrSim ? Ir : Bed).RunAsync(d => { press(d); return true; }).Wait();

            /// <summary>The same while the connection is down.</summary>
            public void AtStation(SimulatedPc410 sim, Action<Pc410Device> press) =>
                press(new Pc410Device(new Pc410Client(sim, sim.Address) { ResponseTimeoutMs = 150, Retries = 8 }));

            /// <summary>What the Top IR's program does, also while it isn't connected.</summary>
            public ProgramState IrState() {
                if (Ir.State == LinkStatus.Connected) return Ir.RunAsync(d => d.ReadState()).Result;
                IrSim.Open();
                try {
                    return new Pc410Device(new Pc410Client(IrSim, IrSim.Address) { ResponseTimeoutMs = 150, Retries = 1 }).ReadState();
                } finally {
                    IrSim.Close();
                }
            }

            public void Dispose() {
                Ir.Dispose();
                Bed.Dispose();
            }
        }

        private static Pc410Client NewSim(out SimulatedPc410 sim) {
            sim = new SimulatedPc410(1);
            sim.Open();
            return new Pc410Client(sim, 1) { ResponseTimeoutMs = 150, Retries = 1 };
        }

        /// <summary>What happens to one frame on its way.</summary>
        private enum Fault {
            None,
            /// <summary>Arrives with a wrong checksum.</summary>
            Damage,
            /// <summary>Never arrives.</summary>
            LoseRequest,
            /// <summary>Arrives, but the reply doesn't.</summary>
            LoseReply,
            /// <summary>Confirmed, without having any effect.</summary>
            AckOnly,
            /// <summary>The reply takes <see cref="FaultyTransport.LateMs"/>.</summary>
            Late,
        }

        /// <summary>A line that does something to chosen frames ("PV?" is a read, "OS=>0000" a write), and remembers them.</summary>
        private sealed class FaultyTransport(ITransport inner) : ITransport {
            private readonly List<(string Frame, DateTime Time)> _frames = [];
            private readonly Queue<(DateTime Due, byte Value)> _replies = new();
            public Func<string, Fault> OnFrame { get; set; }
            public int LateMs { get; set; }

            public int Sent(string frame) { lock (_frames) return _frames.Count(f => f.Frame == frame); }
            public DateTime When(string frame) { lock (_frames) return _frames.First(f => f.Frame == frame).Time; }

            public string Name => "faulty";
            public bool IsOpen => inner.IsOpen;
            public void Open() => inner.Open();
            public void Close() => inner.Close();
            /// <summary>Clears what has arrived; what's still under way comes in later.</summary>
            public void DiscardInput() { while (_replies.Count > 0 && _replies.Peek().Due <= DateTime.Now) _replies.Dequeue(); }

            public void Write(byte[] data) {
                string f = Ascii(data);
                f = data[5] == Pc410Protocol.STX ? $"{f.Substring(6, 2)}={f.Substring(8, f.Length - 10)}" : f.Substring(5, 2) + "?";
                lock (_frames) _frames.Add((f, DateTime.Now));
                var fault = OnFrame?.Invoke(f) ?? Fault.None;
                if (fault == Fault.LoseRequest) return;
                var due = DateTime.Now.AddMilliseconds(fault == Fault.Late ? LateMs : 0);
                if (fault == Fault.AckOnly) {
                    _replies.Enqueue((due, Pc410Protocol.ACK));
                    return;
                }
                if (fault == Fault.Damage) (data = [.. data])[data.Length - 1] ^= 0x03;
                inner.DiscardInput();
                inner.Write(data);
                for (int b; (b = inner.ReadByte(1)) >= 0;)
                    if (fault != Fault.LoseReply) _replies.Enqueue((due, (byte)b));
            }

            public int ReadByte(int timeoutMs) {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                while (true) {
                    if (_replies.Count > 0 && _replies.Peek().Due <= DateTime.Now) return _replies.Dequeue().Value;
                    if (sw.ElapsedMilliseconds >= timeoutMs) return -1;
                    Thread.Sleep(2);
                }
            }

            public void Dispose() => inner.Dispose();
        }

        private static Pc410Client NewFaulty(out FaultyTransport line, out SimulatedPc410 sim, int retries = 1) {
            sim = new SimulatedPc410(1);
            line = new FaultyTransport(sim);
            line.Open();
            return new Pc410Client(line, 1) { ResponseTimeoutMs = 100, Retries = retries };
        }

        /// <summary>Answers every request with the same fixed bytes.</summary>
        private sealed class ScriptedTransport(params byte[] reply) : ITransport {
            private readonly byte[] _reply = reply;
            private readonly Queue<byte> _q = new();
            public int Writes;

            public string Name => "scripted";
            public bool IsOpen { get; private set; }
            public void Open() => IsOpen = true;
            public void Close() => IsOpen = false;
            public void DiscardInput() => _q.Clear();
            public void Write(byte[] data) { Writes++; foreach (var b in _reply) _q.Enqueue(b); }
            public int ReadByte(int t) { if (_q.Count > 0) return _q.Dequeue(); Thread.Sleep(t); return -1; }
            public void Dispose() { }
        }

        /// <summary>Passes traffic through until a number of writes, then stays silent (unplugged cable).</summary>
        private sealed class FlakyTransport(ITransport inner) : ITransport {
            private int _writes;
            public int SilentAfterWrites { get; set; } = int.MaxValue;
            public string Name => "flaky";
            public bool IsOpen => inner.IsOpen;
            public void Open() => inner.Open();
            public void Close() => inner.Close();
            public void DiscardInput() => inner.DiscardInput();
            public void Write(byte[] data) {
                if (_writes++ >= SilentAfterWrites) return;
                inner.Write(data);
            }
            public int ReadByte(int timeoutMs) => inner.ReadByte(timeoutMs);
            public void Dispose() => inner.Dispose();
        }

        private sealed class EchoTransport(ITransport inner) : ITransport {
            private readonly ITransport _inner = inner;
            private readonly Queue<byte> _echo = new();

            public string Name => "echo";
            public bool IsOpen => _inner.IsOpen;
            public void Open() => _inner.Open();
            public void Close() => _inner.Close();
            public void DiscardInput() { _echo.Clear(); _inner.DiscardInput(); }
            public void Write(byte[] data) { foreach (var b in data) _echo.Enqueue(b); _inner.Write(data); }
            public int ReadByte(int t) => _echo.Count > 0 ? _echo.Dequeue() : _inner.ReadByte(t);
            public void Dispose() => _inner.Dispose();
        }

        private static void Run(string name, Action test) {
            try {
                test();
                _pass++;
                Console.WriteLine("PASS  " + name);
            } catch (Exception ex) {
                _fail++;
                Console.WriteLine("FAIL  " + name + " — " + ex.Message);
            }
        }

        private static void Eq<T>(T expected, T actual) {
            if (!EqualityComparer<T>.Default.Equals(expected, actual))
                throw new Exception($"expected <{expected}> but got <{actual}>");
        }

        private static void Eq(double expected, double? actual) {
            if (!actual.HasValue || Math.Abs(expected - actual.Value) > 1e-6)
                throw new Exception($"expected <{expected}> but got <{actual}>");
        }

        private static void False(bool cond, string what) => True(!cond, what);

        private static void Eq(double expected, double actual, double tolerance) {
            if (Math.Abs(expected - actual) > tolerance)
                throw new Exception($"expected <{expected}> ± {tolerance} but got <{actual}>");
        }

        /// <summary>Reports progress on the calling thread (Progress&lt;T&gt; would post it elsewhere).</summary>
        private sealed class SyncProgress(Action<OperationProgress> report) : IProgress<OperationProgress> {
            public void Report(OperationProgress value) => report(value);
        }

        /// <summary>A serial port that fails like an unplugged USB adapter.</summary>
        private sealed class BrokenTransport : ITransport {
            public int Writes;
            public string Name => "COM9";
            public bool IsOpen => true;
            public void Open() { }
            public void Close() { }
            public void DiscardInput() { }
            public void Write(byte[] data) {
                Writes++;
                throw new IOException("The device is not connected.");
            }
            public int ReadByte(int timeoutMs) => -1;
            public void Dispose() { }
        }

        private static bool WaitFor(Func<bool> cond, int timeoutMs) {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs) {
                if (cond()) return true;
                Thread.Sleep(50);
            }
            return cond();
        }

        private static void True(bool cond, string what) {
            if (!cond) throw new Exception("assertion failed: " + what);
        }

        private static TEx Catch<TEx>(Action a) where TEx : Exception {
            try { a(); } catch (TEx ex) { return ex; } catch (Exception ex) { throw new Exception($"expected {typeof(TEx).Name}, got {ex.GetType().Name}: {ex.Message}"); }
            throw new Exception($"expected {typeof(TEx).Name}, nothing thrown");
        }

        private static void Throws<TEx>(Action a) where TEx : Exception {
            try { a(); } catch (TEx) { return; } catch (Exception ex) { throw new Exception($"expected {typeof(TEx).Name}, got {ex.GetType().Name}: {ex.Message}"); }
            throw new Exception($"expected {typeof(TEx).Name}, nothing thrown");
        }

        private static string Ascii(byte[] b) => System.Text.Encoding.ASCII.GetString(b);
        private static string Hex(byte[] b) => Pc410Protocol.ToHex(b, 0, b.Length);
    }
}
