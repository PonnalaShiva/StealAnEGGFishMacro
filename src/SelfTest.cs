using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace FishMacro
{
    internal static class SelfTest
    {
        public static int RunAll(string reportPath)
        {
            List<string> log = new List<string>();
            int failures = 0;

            try
            {
                Assert(Marshal.SizeOf(typeof(Native.INPUT)) == 40,
                    "x64 INPUT struct size must be 40 bytes (actual=" + Marshal.SizeOf(typeof(Native.INPUT)) + ")",
                    log, ref failures);

                TestRecorderStateMachine(log, ref failures);
                TestProfileRoundTripAndSummary(log, ref failures);
                TestJitterBounds(log, ref failures);
                TestPixelClassifier(log, ref failures);
                TestDryRunPlaybackTiming(log, ref failures);
                TestAdaptivePlayback(log, ref failures);
                TestMainFormLifecycle(log, ref failures);
            }
            catch (Exception ex)
            {
                failures++;
                log.Add("FAIL: Unhandled exception: " + ex);
            }

            log.Add(failures == 0 ? "ALL SELF-TESTS PASSED." : ("SELF-TEST FAILED (" + failures + " failures)."));
            string text = string.Join(Environment.NewLine, log.ToArray()) + Environment.NewLine;

            if (!string.IsNullOrEmpty(reportPath))
            {
                File.WriteAllText(reportPath, text);
            }

            return failures == 0 ? 0 : 1;
        }

        private static void TestRecorderStateMachine(List<string> log, ref int failures)
        {
            long freq = Stopwatch.Frequency;
            long ms = freq / 1000;

            using (MacroRecorder rec = new MacroRecorder(null))
            {
                rec.StartRecording(IntPtr.Zero);

                long t0 = 10000000;
                // Stray mouse-up before first down must be ignored
                Assert(!rec.ProcessMouseSample(false, t0, IntPtr.Zero, false),
                    "Recorder should ignore stray Up before first Down", log, ref failures);

                // Synthetic event tagged with MACRO_TAG must be ignored
                Assert(!rec.ProcessMouseSample(true, t0 + 10 * ms, Native.MACRO_TAG, false),
                    "Recorder should ignore MACRO_TAG synthetic clicks", log, ref failures);

                // Click over own window must be ignored
                Assert(!rec.ProcessMouseSample(true, t0 + 20 * ms, IntPtr.Zero, true),
                    "Recorder should ignore clicks over own GUI window", log, ref failures);

                // Real cast: down -> 250ms -> up
                Assert(rec.ProcessMouseSample(true, t0 + 500 * ms, IntPtr.Zero, false),
                    "Recorder should accept first Down", log, ref failures);
                Assert(rec.ProcessMouseSample(false, t0 + 750 * ms, IntPtr.Zero, false),
                    "Recorder should accept matching Up", log, ref failures);

                // Wait 2000ms, then fast tap 80ms hold
                Assert(rec.ProcessMouseSample(true, t0 + 2750 * ms, IntPtr.Zero, false),
                    "Recorder should accept second Down", log, ref failures);
                Assert(rec.ProcessMouseSample(false, t0 + 2830 * ms, IntPtr.Zero, false),
                    "Recorder should accept second Up", log, ref failures);

                RecordedResult res = rec.StopRecording();
                Assert(res.Events.Count == 4, "Expected 4 events, got " + res.Events.Count, log, ref failures);
                Assert(res.Events[0].IsDown && res.Events[0].DelayMs == 0,
                    "First event must be Down with 0ms leading delay", log, ref failures);
                Assert(!res.Events[1].IsDown && res.Events[1].DelayMs == 250,
                    "Cast hold must be 250ms (got " + res.Events[1].DelayMs + ")", log, ref failures);
                Assert(res.Events[2].IsDown && res.Events[2].DelayMs == 2000,
                    "Bite wait must be 2000ms (got " + res.Events[2].DelayMs + ")", log, ref failures);
                Assert(!res.Events[3].IsDown && res.Events[3].DelayMs == 80,
                    "Tap hold must be 80ms (got " + res.Events[3].DelayMs + ")", log, ref failures);
            }

            // Dangling mouse down must be auto-closed on StopRecording
            using (MacroRecorder rec2 = new MacroRecorder(null))
            {
                rec2.StartRecording(IntPtr.Zero);
                long now = Stopwatch.GetTimestamp();
                rec2.ProcessMouseSample(true, now, IntPtr.Zero, false);
                Thread.Sleep(25);
                RecordedResult res2 = rec2.StopRecording();
                Assert(res2.Events.Count == 2 && !res2.Events[1].IsDown,
                    "Dangling Down must be closed with Up on StopRecording", log, ref failures);
            }

            log.Add("PASS: MacroRecorder state machine");
        }

        private static void TestProfileRoundTripAndSummary(List<string> log, ref int failures)
        {
            MacroProfile p = new MacroProfile();
            p.LoopTailMs = 2400;
            p.SpeedPct = 100;
            p.JitterMs = 8;
            p.RepeatLoops = 5;
            p.Events.Add(new MacroEvent { DelayMs = 0, IsDown = true });
            p.Events.Add(new MacroEvent { DelayMs = 240, IsDown = false });
            p.Events.Add(new MacroEvent { DelayMs = 2100, IsDown = true });
            p.Events.Add(new MacroEvent { DelayMs = 45, IsDown = false });

            string json = p.ToJson();
            MacroProfile p2 = MacroProfile.FromJson(json);

            Assert(p2.ClickCount == 2, "ClickCount should be 2", log, ref failures);
            Assert(p2.LoopTailMs == 2400, "LoopTailMs round-trip mismatch", log, ref failures);
            Assert(p2.TotalCycleMs == (240 + 2100 + 45 + 2400),
                "TotalCycleMs mismatch: " + p2.TotalCycleMs, log, ref failures);

            List<ClickStepSummary> steps = p2.BuildStepSummaries();
            Assert(steps.Count == 2 && steps[0].HoldMs == 240 && steps[1].WaitBeforeMs == 2100 && steps[1].HoldMs == 45,
                "BuildStepSummaries mismatch", log, ref failures);

            log.Add("PASS: MacroProfile JSON round-trip and step summaries");
        }

        private static void TestJitterBounds(List<string> log, ref int failures)
        {
            ulong rng = 123456789UL;
            for (int i = 0; i < 1000; i++)
            {
                double fast = MacroPlayer.ApplyJitter(40.0, 20, ref rng, 2.0);
                // 25% of 40 = 10 -> [30, 50]
                if (fast < 30.0 || fast > 50.0)
                {
                    failures++;
                    log.Add("FAIL: Fast tap jitter out of bounds: " + fast);
                    break;
                }

                double slow = MacroPlayer.ApplyJitter(2000.0, 15, ref rng, 5.0);
                if (slow < 1985.0 || slow > 2015.0)
                {
                    failures++;
                    log.Add("FAIL: Slow wait jitter out of bounds: " + slow);
                    break;
                }
            }
            log.Add("PASS: Jitter bounds respected");
        }

        private static void TestPixelClassifier(List<string> log, ref int failures)
        {
            bool g, r;
            // Exact RGB values sampled from Click Fast! neon green bar & STOP button
            ScreenScanner.ClassifyPixel(162, 251, 73, out g, out r);
            Assert(g && !r, "Neon green bar middle pixel must classify as green", log, ref failures);

            ScreenScanner.ClassifyPixel(122, 229, 73, out g, out r);
            Assert(g && !r, "Neon green bar lower pixel must classify as green", log, ref failures);

            ScreenScanner.ClassifyPixel(207, 42, 46, out g, out r);
            Assert(r && !g, "STOP button pixel must classify as red", log, ref failures);

            ScreenScanner.ClassifyPixel(186, 45, 61, out g, out r);
            Assert(r && !g, "STOP button edge pixel must classify as red", log, ref failures);

            // Dark purple pond / UI dark slate should NOT trigger either
            ScreenScanner.ClassifyPixel(65, 24, 36, out g, out r);
            Assert(!g && !r, "Dark purple background must not trigger green or red", log, ref failures);

            // Macro emerald PLAY button (G=207, R=62, B=112 -> R < 85 and G-B = 95) should not trigger green bar
            ScreenScanner.ClassifyPixel(62, 207, 112, out g, out r);
            Assert(!g && !r, "Macro PLAY button emerald must not falsely classify as neon lime bar", log, ref failures);

            log.Add("PASS: Pixel classifier matches Click Fast! bar and rejects background/UI");
        }

        private static void TestDryRunPlaybackTiming(List<string> log, ref int failures)
        {
            MacroProfile p = new MacroProfile();
            p.SmartBiteDetect = false;
            p.LoopTailMs = 30;
            p.SpeedPct = 100;
            p.JitterMs = 0;
            p.RepeatLoops = 3;

            // 3 rapid 20ms clicks per loop (each click: 10ms wait + 10ms hold)
            for (int c = 0; c < 3; c++)
            {
                p.Events.Add(new MacroEvent { DelayMs = (c == 0 ? 0 : 10), IsDown = true });
                p.Events.Add(new MacroEvent { DelayMs = 10, IsDown = false });
            }

            using (MacroPlayer player = new MacroPlayer())
            {
                player.DryRun = true;
                ManualResetEvent done = new ManualResetEvent(false);
                player.RunningChanged += delegate(bool running)
                {
                    if (!running) done.Set();
                };

                Stopwatch sw = Stopwatch.StartNew();
                player.Start(p, IntPtr.Zero);
                bool finished = done.WaitOne(3000);
                sw.Stop();

                Assert(finished, "DryRun playback did not finish within timeout", log, ref failures);
                Assert(player.LoopCount == 3, "Expected 3 loops, got " + player.LoopCount, log, ref failures);
                Assert(player.ClickCount == 9, "Expected 9 clicks, got " + player.ClickCount, log, ref failures);
                Assert(sw.ElapsedMilliseconds >= 185 && sw.ElapsedMilliseconds <= 320,
                    "Timing outside expected ~210ms range: " + sw.ElapsedMilliseconds + "ms", log, ref failures);

                log.Add("PASS: DryRun playback completed 3 loops / 9 clicks in " + sw.ElapsedMilliseconds + " ms");
            }
        }

        private static void TestAdaptivePlayback(List<string> log, ref int failures)
        {
            // Recorded profile: 1 cast (30ms hold), fixed 4000ms wait, then 5 taps (20ms hold, 20ms gap)
            MacroProfile p = new MacroProfile();
            p.SmartBiteDetect = true;
            p.LoopTailMs = 10;
            p.SpeedPct = 100;
            p.JitterMs = 0;
            p.RepeatLoops = 1;

            p.Events.Add(new MacroEvent { DelayMs = 0, IsDown = true });
            p.Events.Add(new MacroEvent { DelayMs = 30, IsDown = false });
            for (int t = 0; t < 5; t++)
            {
                p.Events.Add(new MacroEvent { DelayMs = (t == 0 ? 4000 : 20), IsDown = true });
                p.Events.Add(new MacroEvent { DelayMs = 20, IsDown = false });
            }

            Assert(p.FindBiteWaitEventIndex() == 2, "FindBiteWaitEventIndex must locate tap #1 at index 2", log, ref failures);

            // Scenario: Bar appears on 3rd poll (replacing 4000ms wait!), stays visible past 5 recorded taps,
            // then disappears so player auto-extends by 2 extra taps (total = 1 cast + 7 taps = 8 clicks).
            int scanCalls = 0;
            using (MacroPlayer player = new MacroPlayer())
            {
                player.DryRun = true;
                player.BiteSettleMs = 5;
                player.BitePollIntervalMs = 10;
                player.MaxBiteWaitMs = 2000;

                player.ScanOverride = delegate()
                {
                    scanCalls++;
                    BarScanState s = new BarScanState();
                    // Call 1 = baseline (absent), Call 2 = waiting (absent), Call 3 = bar appears!
                    // Keep bar active for calls 3..5 (while taps 1..5 run + 2 extra taps), then vanish.
                    if (scanCalls >= 3 && scanCalls <= 5)
                    {
                        s.GreenCount = 200;
                        s.RedCount = 80;
                        s.Aligned = true;
                        s.IsStrongMatch = true;
                        s.HasBarPresence = true;
                    }
                    return s;
                };

                ManualResetEvent done = new ManualResetEvent(false);
                player.RunningChanged += delegate(bool running)
                {
                    if (!running) done.Set();
                };

                Stopwatch sw = Stopwatch.StartNew();
                player.Start(p, IntPtr.Zero);
                bool finished = done.WaitOne(3000);
                sw.Stop();

                Assert(finished, "Adaptive playback did not finish within timeout", log, ref failures);
                Assert(sw.ElapsedMilliseconds < 1500,
                    "Adaptive wait should trigger immediately on bar instead of waiting 4000ms (took " + sw.ElapsedMilliseconds + "ms)",
                    log, ref failures);
                Assert(player.ClickCount >= 7,
                    "Adaptive tapping should auto-extend when bar remains present (clicks=" + player.ClickCount + ")",
                    log, ref failures);

                log.Add("PASS: Adaptive playback replaced 4000ms wait and auto-extended taps (" + player.ClickCount + " clicks in " + sw.ElapsedMilliseconds + " ms)");
            }
        }

        private static void TestMainFormLifecycle(List<string> log, ref int failures)
        {
            string tempProfile = Path.Combine(Path.GetTempPath(), "selftest_macro_" + Guid.NewGuid().ToString("N") + ".json");
            try
            {
                System.Windows.Forms.Application.EnableVisualStyles();
                using (MainForm form = new MainForm(tempProfile))
                {
                    form.ShowInTaskbar = false;
                    form.Opacity = 0.0;
                    form.Show();
                    System.Windows.Forms.Application.DoEvents();
                    Assert(form.IsHandleCreated && form.Handle != IntPtr.Zero,
                        "MainForm failed to create Win32 window handle", log, ref failures);
                    Assert(!string.IsNullOrEmpty(form.Text),
                        "MainForm title should be non-empty", log, ref failures);
                    form.Close();
                    System.Windows.Forms.Application.DoEvents();
                }
                log.Add("PASS: MainForm UI initialization, handle creation, and clean close");
            }
            finally
            {
                try { if (File.Exists(tempProfile)) File.Delete(tempProfile); } catch { }
            }
        }

        private static void Assert(bool cond, string msg, List<string> log, ref int failures)
        {
            if (!cond)
            {
                failures++;
                log.Add("FAIL: " + msg);
            }
        }
    }
}
