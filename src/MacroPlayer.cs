using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

namespace FishMacro
{
    public sealed class MacroPlayer : IDisposable
    {
        private readonly object _lock = new object();
        private readonly ManualResetEvent _stopEvt = new ManualResetEvent(false);
        private readonly ScreenScanner _scanner = new ScreenScanner();
        private readonly Native.INPUT[] _downBuf = new Native.INPUT[1];
        private readonly Native.INPUT[] _upBuf = new Native.INPUT[1];
        private readonly int _inSz;

        private Thread _thread;
        private volatile bool _stopReq;
        private volatile bool _running;
        private volatile bool _disposed;
        private IntPtr _ownWindowHandle = IntPtr.Zero;

        private long _loopCount;
        private long _clickCount;
        private long _currentStepIndex;
        private string _phaseStatus = "";
        private readonly object _statusLock = new object();

        public bool DryRun { get; set; }
        internal int BiteSettleMs { get; set; }
        internal int BitePollIntervalMs { get; set; }
        internal int MaxBiteWaitMs { get; set; }
        internal Func<BarScanState> ScanOverride { get; set; }

        public bool IsRunning { get { return _running; } }
        public long LoopCount { get { return Interlocked.Read(ref _loopCount); } }
        public long ClickCount { get { return Interlocked.Read(ref _clickCount); } }
        public long CurrentStepIndex { get { return Interlocked.Read(ref _currentStepIndex); } }

        public string PhaseStatus
        {
            get
            {
                lock (_statusLock) { return _phaseStatus; }
            }
        }

        public event Action<bool> RunningChanged;

        public MacroPlayer()
        {
            _inSz = System.Runtime.InteropServices.Marshal.SizeOf(typeof(Native.INPUT));
            _downBuf[0] = Native.MakeLmbDown();
            _upBuf[0] = Native.MakeLmbUp();
            BiteSettleMs = 600;
            BitePollIntervalMs = 35;
            MaxBiteWaitMs = 9500;
        }

        public void Start(MacroProfile profile, IntPtr ownWindowHandle)
        {
            if (_disposed || profile == null) return;
            MacroProfile snap = profile.Clone();
            snap.Sanitize();
            if (snap.Events == null || snap.Events.Count == 0) return;

            lock (_lock)
            {
                if (_running) return;
                _ownWindowHandle = ownWindowHandle;
                _stopReq = false;
                _stopEvt.Reset();
                Interlocked.Exchange(ref _loopCount, 0);
                Interlocked.Exchange(ref _clickCount, 0);
                Interlocked.Exchange(ref _currentStepIndex, 0);
                SetPhaseStatus("Starting...");

                _running = true;
                _thread = new Thread(delegate() { RunLoop(snap); });
                _thread.IsBackground = true;
                _thread.Priority = ThreadPriority.Highest;
                _thread.Name = "FishMacroPlayer";
                _thread.Start();
            }

            RaiseRunningChanged(true);
        }

        public void Stop()
        {
            Thread toJoin = null;
            lock (_lock)
            {
                if (!_running && _thread == null) return;
                _stopReq = true;
                _stopEvt.Set();
                toJoin = _thread;
            }

            if (toJoin != null && Thread.CurrentThread != toJoin)
            {
                toJoin.Join(250);
            }
        }

        private void RunLoop(MacroProfile snap)
        {
            uint timerRes = 1;
            uint mmIdx = 0;
            IntPtr mmHandle = IntPtr.Zero;
            bool buttonHeld = false;

            try
            {
                timerRes = Native.timeBeginPeriod(1);
                try
                {
                    mmHandle = Native.AvSetMmThreadCharacteristics("Games", out mmIdx);
                }
                catch
                {
                    mmHandle = IntPtr.Zero;
                }

                double speedMult = 100.0 / snap.SpeedPct;
                ulong rng = SeedRng();
                List<MacroEvent> events = snap.Events;
                int biteEventIdx = snap.SmartBiteDetect ? snap.FindBiteWaitEventIndex() : -1;

                while (!_stopReq)
                {
                    if (biteEventIdx > 0)
                    {
                        RunAdaptiveCycle(snap, events, biteEventIdx, speedMult, ref rng, ref buttonHeld);
                    }
                    else
                    {
                        RunRawCycle(snap, events, speedMult, ref rng, ref buttonHeld);
                    }

                    if (_stopReq) break;

                    long loops = Interlocked.Increment(ref _loopCount);
                    if (snap.RepeatLoops > 0 && loops >= snap.RepeatLoops)
                    {
                        break;
                    }

                    if (snap.LoopTailMs > 0)
                    {
                        double tailMs = ApplyJitter(snap.LoopTailMs * speedMult, snap.JitterMs, ref rng, 5.0);
                        SetPhaseStatus("Banner wait (" + (tailMs / 1000.0).ToString("F1") + "s)...");
                        if (!PrecisionSleepMs(tailMs)) break;
                    }
                }
            }
            finally
            {
                if (buttonHeld && !DryRun)
                {
                    try { Native.SendInput(1, _upBuf, _inSz); } catch { }
                }

                if (mmHandle != IntPtr.Zero)
                {
                    try { Native.AvRevertMmThreadCharacteristics(mmHandle); } catch { }
                }

                if (timerRes == 0)
                {
                    try { Native.timeEndPeriod(1); } catch { }
                }

                lock (_lock)
                {
                    _running = false;
                    _thread = null;
                }

                SetPhaseStatus("");
                RaiseRunningChanged(false);
            }
        }

        private void RunRawCycle(MacroProfile snap, List<MacroEvent> events, double speedMult, ref ulong rng, ref bool buttonHeld)
        {
            int stepNum = 0;
            for (int i = 0; i < events.Count && !_stopReq; i++)
            {
                MacroEvent ev = events[i];
                if (ev.IsDown)
                {
                    stepNum++;
                    Interlocked.Exchange(ref _currentStepIndex, stepNum);
                    SetPhaseStatus(stepNum == 1 ? "Casting..." : ("Tap #" + (stepNum - 1) + "..."));
                }

                double delayMs = ev.DelayMs * speedMult;
                if (delayMs > 0.0)
                {
                    double actualWaitMs = ApplyJitter(delayMs, snap.JitterMs, ref rng, ev.IsDown ? 1.0 : 2.0);
                    if (!PrecisionSleepMs(actualWaitMs)) break;
                }

                if (_stopReq) break;
                EmitMouse(ev.IsDown, ref buttonHeld);
            }

            if (buttonHeld)
            {
                EmitMouse(false, ref buttonHeld);
            }
        }

        private void RunAdaptiveCycle(MacroProfile snap, List<MacroEvent> events, int biteEventIdx, double speedMult, ref ulong rng, ref bool buttonHeld)
        {
            // 1. Cast phase (everything before the bite-wait event)
            SetPhaseStatus("Casting...");
            int stepNum = 0;
            for (int i = 0; i < biteEventIdx && !_stopReq; i++)
            {
                MacroEvent ev = events[i];
                if (ev.IsDown)
                {
                    stepNum++;
                    Interlocked.Exchange(ref _currentStepIndex, stepNum);
                }

                double delayMs = ev.DelayMs * speedMult;
                if (delayMs > 0.0)
                {
                    double actualWaitMs = ApplyJitter(delayMs, snap.JitterMs, ref rng, ev.IsDown ? 1.0 : 2.0);
                    if (!PrecisionSleepMs(actualWaitMs)) break;
                }
                if (_stopReq) break;
                EmitMouse(ev.IsDown, ref buttonHeld);
            }

            if (buttonHeld)
            {
                EmitMouse(false, ref buttonHeld);
            }
            if (_stopReq) return;

            // 2. Smart Bite Wait (auto-react when "Click Fast!" bar appears)
            int baselineRed = 0;
            bool detected = WaitForBiteBar(out baselineRed);
            if (_stopReq) return;

            if (!detected)
            {
                SetPhaseStatus("No bite detected -- re-casting...");
                PrecisionSleepMs(300.0);
                return;
            }

            // 3. Adaptive Rapid Tapping (replays recorded taps, stops early or extends until bar clears)
            SetPhaseStatus("Bar detected! Tapping...");
            double medianGapMs;
            double medianHoldMs;
            snap.ComputeTapRhythm(biteEventIdx, out medianGapMs, out medianHoldMs);

            int tapsSent = 0;
            int absentStreak = 0;
            bool stoppedEarly = false;

            for (int i = biteEventIdx; i < events.Count && !_stopReq; i++)
            {
                MacroEvent ev = events[i];
                if (ev.IsDown)
                {
                    stepNum++;
                    Interlocked.Exchange(ref _currentStepIndex, stepNum);
                }

                // Skip the long recorded bite wait on the first tap since we already waited for the bar!
                double delayMs = (i == biteEventIdx) ? 0.0 : (ev.DelayMs * speedMult);
                if (delayMs > 0.0)
                {
                    double actualWaitMs = ApplyJitter(delayMs, snap.JitterMs, ref rng, ev.IsDown ? 1.0 : 2.0);
                    if (!PrecisionSleepMs(actualWaitMs)) break;
                }
                if (_stopReq) break;

                EmitMouse(ev.IsDown, ref buttonHeld);

                if (!ev.IsDown)
                {
                    tapsSent++;
                    if (tapsSent >= 6 && (tapsSent % 2 == 0))
                    {
                        BarScanState check = DoScan();
                        if (!check.ScanFailed)
                        {
                            if (!IsBarActive(check, baselineRed))
                            {
                                absentStreak++;
                                if (absentStreak >= 2)
                                {
                                    stoppedEarly = true;
                                    break;
                                }
                            }
                            else
                            {
                                absentStreak = 0;
                            }
                        }
                    }
                }
            }

            if (buttonHeld)
            {
                EmitMouse(false, ref buttonHeld);
            }

            // If fish needed more taps than recorded, continue tapping at recorded cadence until bar clears!
            if (!_stopReq && !stoppedEarly)
            {
                int extraTaps = 0;
                BarScanState tailCheck = DoScan();
                while (!_stopReq && extraTaps < 20 && !tailCheck.ScanFailed && IsBarActive(tailCheck, baselineRed))
                {
                    double gapMs = ApplyJitter(medianGapMs * speedMult, snap.JitterMs, ref rng, 15.0);
                    if (!PrecisionSleepMs(gapMs)) break;

                    stepNum++;
                    Interlocked.Exchange(ref _currentStepIndex, stepNum);
                    SetPhaseStatus("Extra tap (" + (tapsSent + 1) + ")...");

                    EmitMouse(true, ref buttonHeld);
                    double holdMs = ApplyJitter(medianHoldMs * speedMult, snap.JitterMs, ref rng, 10.0);
                    PrecisionSleepMs(holdMs);
                    EmitMouse(false, ref buttonHeld);

                    tapsSent++;
                    extraTaps++;
                    tailCheck = DoScan();
                    if (!tailCheck.ScanFailed && !IsBarActive(tailCheck, baselineRed))
                    {
                        absentStreak++;
                        if (absentStreak >= 2) break;
                    }
                    else
                    {
                        absentStreak = 0;
                    }
                }
            }
        }

        private bool WaitForBiteBar(out int baselineRed)
        {
            baselineRed = 0;
            if (BiteSettleMs > 0)
            {
                SetPhaseStatus("Cast out -- waiting for fish...");
                if (!PrecisionSleepMs(BiteSettleMs)) return false;
            }

            BarScanState baseScan = DoScan();
            if (!baseScan.ScanFailed)
            {
                if (baseScan.IsStrongMatch) return true;
                baselineRed = baseScan.RedCount;
            }

            long startTicks = Stopwatch.GetTimestamp();
            long maxTicks = (long)(MaxBiteWaitMs * (Stopwatch.Frequency / 1000.0));
            int redDeltaStreak = 0;

            while (!_stopReq)
            {
                long elapsedTicks = Stopwatch.GetTimestamp() - startTicks;
                if (elapsedTicks >= maxTicks)
                {
                    return false;
                }

                double elapsedSec = (BiteSettleMs / 1000.0) + (elapsedTicks / (double)Stopwatch.Frequency);
                SetPhaseStatus("Waiting for Click Fast! (" + elapsedSec.ToString("F1") + "s)");

                BarScanState s = DoScan();
                if (!s.ScanFailed)
                {
                    if (s.IsStrongMatch)
                    {
                        return true;
                    }
                    if (s.RedCount >= baselineRed + 45)
                    {
                        redDeltaStreak++;
                        if (redDeltaStreak >= 2) return true;
                    }
                    else
                    {
                        redDeltaStreak = 0;
                    }
                }

                if (_stopEvt.WaitOne(BitePollIntervalMs))
                {
                    return false;
                }
            }
            return false;
        }

        private static bool IsBarActive(BarScanState s, int baselineRed)
        {
            if (s.IsStrongMatch) return true;
            if (s.GreenCount >= 25) return true;
            if (s.RedCount >= Math.Max(25, baselineRed + 30)) return true;
            return false;
        }

        private BarScanState DoScan()
        {
            Func<BarScanState> ov = ScanOverride;
            if (ov != null) return ov();
            return _scanner.ScanBottomBar(_ownWindowHandle);
        }

        private void EmitMouse(bool isDown, ref bool buttonHeld)
        {
            if (isDown)
            {
                if (!DryRun) Native.SendInput(1, _downBuf, _inSz);
                buttonHeld = true;
            }
            else
            {
                if (!DryRun) Native.SendInput(1, _upBuf, _inSz);
                buttonHeld = false;
                Interlocked.Increment(ref _clickCount);
            }
        }

        internal static double ApplyJitter(double baseMs, int maxJitterMs, ref ulong rng, double floorMs)
        {
            if (baseMs <= 0.0) return 0.0;
            if (maxJitterMs <= 0 || baseMs <= floorMs) return baseMs;

            double cappedJitter = Math.Min((double)maxJitterMs, baseMs * 0.25);
            double u = NextUnitDouble(ref rng) * 2.0 - 1.0;
            double val = baseMs + (u * cappedJitter);
            if (val < floorMs) val = floorMs;
            return val;
        }

        private bool PrecisionSleepMs(double ms)
        {
            if (ms <= 0.0) return !_stopReq;

            double freq = Stopwatch.Frequency;
            long targetTicks = Stopwatch.GetTimestamp() + (long)Math.Round(ms * (freq / 1000.0));
            double ticksToMs = 1000.0 / freq;

            while (!_stopReq)
            {
                long remTicks = targetTicks - Stopwatch.GetTimestamp();
                if (remTicks <= 0) return true;

                double remMs = remTicks * ticksToMs;
                if (remMs > 2.2)
                {
                    int sleepMs = (int)(remMs - 1.8);
                    if (sleepMs > 25) sleepMs = 25;
                    if (sleepMs >= 1)
                    {
                        if (_stopEvt.WaitOne(sleepMs)) return false;
                    }
                }
                else
                {
                    Thread.SpinWait(16);
                }
            }
            return false;
        }

        private static ulong SeedRng()
        {
            ulong s = (ulong)Stopwatch.GetTimestamp()
                    ^ ((ulong)Thread.CurrentThread.ManagedThreadId << 32)
                    ^ 0x9E3779B97F4A7C15UL;
            return s == 0 ? 1UL : s;
        }

        private static double NextUnitDouble(ref ulong state)
        {
            ulong x = state;
            x ^= x << 13;
            x ^= x >> 7;
            x ^= x << 17;
            state = x;
            return (x >> 11) * (1.0 / 9007199254740992.0);
        }

        private void SetPhaseStatus(string status)
        {
            lock (_statusLock)
            {
                _phaseStatus = status ?? "";
            }
        }

        private void RaiseRunningChanged(bool running)
        {
            Action<bool> h = RunningChanged;
            if (h != null) h(running);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Stop();
            _stopEvt.Dispose();
            _scanner.Dispose();
        }
    }
}
