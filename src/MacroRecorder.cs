using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace FishMacro
{
    public sealed class RecordedResult
    {
        public List<MacroEvent> Events = new List<MacroEvent>();
        public int TailWaitMs;
    }

    public sealed class MacroRecorder : IDisposable
    {
        private readonly SynchronizationContext _uiContext;
        private readonly object _stateLock = new object();
        private Native.HookProc _proc;
        private IntPtr _hook = IntPtr.Zero;
        private IntPtr _ignoreWindowHandle = IntPtr.Zero;

        private readonly List<MacroEvent> _events = new List<MacroEvent>();
        private long _lastEventTick;
        private bool _hasFirstDown;
        private bool _buttonDown;
        private volatile bool _recording;
        private bool _disposed;

        public event Action<int> ClickCaptured; // current total clicks captured

        public bool IsRecording
        {
            get { return _recording; }
        }

        public MacroRecorder(SynchronizationContext uiContext)
        {
            _uiContext = uiContext;
        }

        public void StartRecording(IntPtr ignoreWindowHandle)
        {
            lock (_stateLock)
            {
                _events.Clear();
                _ignoreWindowHandle = ignoreWindowHandle;
                _lastEventTick = 0;
                _hasFirstDown = false;
                _buttonDown = false;
                _recording = true;
            }
            InstallHook();
        }

        public RecordedResult StopRecording()
        {
            _recording = false;
            RemoveHook();

            RecordedResult result = new RecordedResult();
            long stopTick = Stopwatch.GetTimestamp();

            lock (_stateLock)
            {
                if (_buttonDown)
                {
                    long holdMs = Math.Max(1L, TicksToMs(stopTick - _lastEventTick));
                    MacroEvent closeUp = new MacroEvent();
                    closeUp.DelayMs = holdMs;
                    closeUp.IsDown = false;
                    _events.Add(closeUp);
                    _buttonDown = false;
                    _lastEventTick = stopTick;
                }

                result.Events = new List<MacroEvent>(_events);
                if (_events.Count > 0 && _lastEventTick > 0)
                {
                    long tail = TicksToMs(stopTick - _lastEventTick);
                    if (tail < 0) tail = 0;
                    if (tail > 60000) tail = 60000;
                    result.TailWaitMs = (int)tail;
                }
                else
                {
                    result.TailWaitMs = 2000;
                }
            }

            return result;
        }

        internal bool ProcessMouseSample(bool isDown, long timestampTicks, IntPtr extraInfo, bool isOverOwnWindow)
        {
            if (!_recording) return false;
            if (extraInfo == Native.MACRO_TAG) return false;
            if (isOverOwnWindow) return false;

            int clickCountSnapshot = -1;
            lock (_stateLock)
            {
                if (!_recording) return false;

                if (isDown)
                {
                    if (_buttonDown) return false; // ignore duplicate down
                    long delay = 0;
                    if (_hasFirstDown)
                    {
                        delay = Math.Max(0L, TicksToMs(timestampTicks - _lastEventTick));
                    }
                    _hasFirstDown = true;
                    _buttonDown = true;
                    _lastEventTick = timestampTicks;

                    MacroEvent ev = new MacroEvent();
                    ev.DelayMs = delay;
                    ev.IsDown = true;
                    _events.Add(ev);

                    clickCountSnapshot = CountClicksLocked();
                }
                else
                {
                    // Ignore stray mouse-up before first down (e.g. releasing Record button click)
                    if (!_hasFirstDown || !_buttonDown) return false;

                    long holdMs = Math.Max(1L, TicksToMs(timestampTicks - _lastEventTick));
                    _buttonDown = false;
                    _lastEventTick = timestampTicks;

                    MacroEvent ev = new MacroEvent();
                    ev.DelayMs = holdMs;
                    ev.IsDown = false;
                    _events.Add(ev);
                }
            }

            if (clickCountSnapshot > 0)
            {
                PostClickCaptured(clickCountSnapshot);
            }
            return true;
        }

        private int CountClicksLocked()
        {
            int c = 0;
            for (int i = 0; i < _events.Count; i++)
            {
                if (_events[i].IsDown) c++;
            }
            return c;
        }

        private static long TicksToMs(long deltaTicks)
        {
            if (deltaTicks <= 0) return 0;
            return (long)Math.Round(deltaTicks * 1000.0 / Stopwatch.Frequency);
        }

        private void InstallHook()
        {
            if (_hook != IntPtr.Zero) return;
            _proc = new Native.HookProc(Callback);
            IntPtr hMod = IntPtr.Zero;
            try
            {
                using (Process proc = Process.GetCurrentProcess())
                using (ProcessModule mod = proc.MainModule)
                {
                    if (mod != null) hMod = Native.GetModuleHandle(mod.ModuleName);
                }
            }
            catch
            {
                hMod = IntPtr.Zero;
            }
            _hook = Native.SetWindowsHookEx(Native.WH_MOUSE_LL, _proc, hMod, 0);
        }

        private void RemoveHook()
        {
            if (_hook == IntPtr.Zero) return;
            Native.UnhookWindowsHookEx(_hook);
            _hook = IntPtr.Zero;
        }

        private IntPtr Callback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0 && _recording)
            {
                int msg = wParam.ToInt32();
                if (msg == Native.WM_LBUTTONDOWN || msg == Native.WM_LBUTTONUP)
                {
                    Native.MSLLHOOKSTRUCT ms = (Native.MSLLHOOKSTRUCT)Marshal.PtrToStructure(
                        lParam, typeof(Native.MSLLHOOKSTRUCT));

                    bool isOverSelf = false;
                    if (_ignoreWindowHandle != IntPtr.Zero)
                    {
                        IntPtr hit = Native.WindowFromPoint(ms.pt);
                        if (hit != IntPtr.Zero)
                        {
                            IntPtr root = Native.GetAncestor(hit, Native.GA_ROOT);
                            if (root == _ignoreWindowHandle || hit == _ignoreWindowHandle)
                            {
                                isOverSelf = true;
                            }
                        }
                    }

                    ProcessMouseSample(
                        msg == Native.WM_LBUTTONDOWN,
                        Stopwatch.GetTimestamp(),
                        ms.dwExtraInfo,
                        isOverSelf);
                }
            }
            return Native.CallNextHookEx(_hook, nCode, wParam, lParam);
        }

        private void PostClickCaptured(int count)
        {
            Action<int> h = ClickCaptured;
            if (h == null) return;
            if (_uiContext != null)
            {
                _uiContext.Post(delegate(object state)
                {
                    Action<int> cb = ClickCaptured;
                    if (cb != null) cb((int)state);
                }, count);
            }
            else
            {
                h(count);
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _recording = false;
            RemoveHook();
        }
    }
}
