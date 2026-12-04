using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Windows.Forms;

namespace FishMacro
{
    public struct BarScanState
    {
        public int GreenCount;
        public int RedCount;
        public bool Aligned;
        public bool IsStrongMatch;
        public bool HasBarPresence;
        public bool ScanFailed;
    }

    public sealed class ScreenScanner : IDisposable
    {
        private Bitmap _bmp;
        private int _bmpW;
        private int _bmpH;
        private int[] _greenRowHits = new int[256];
        private int[] _redRowHits = new int[256];
        private bool _disposed;

        private IntPtr _cachedRobloxHwnd = IntPtr.Zero;
        private long _lastProcessLookupTicks;

        public BarScanState ScanBottomBar(IntPtr ownFormHandle)
        {
            BarScanState res = new BarScanState();
            if (_disposed)
            {
                res.ScanFailed = true;
                return res;
            }

            try
            {
                Rectangle target = ResolveTargetBounds(ownFormHandle);
                int x0 = target.Left + (int)(target.Width * 0.08);
                int y0 = target.Top + (int)(target.Height * 0.65);
                int w = Math.Max(100, (int)(target.Width * 0.84));
                int h = Math.Max(60, target.Bottom - y0);

                EnsureBitmap(w, h);
                using (Graphics g = Graphics.FromImage(_bmp))
                {
                    g.CopyFromScreen(x0, y0, 0, 0, new Size(w, h), CopyPixelOperation.SourceCopy);
                }

                return AnalyzeBitmap(_bmp, w, h);
            }
            catch
            {
                res.ScanFailed = true;
                return res;
            }
        }

        internal static void ClassifyPixel(byte r, byte g, byte b, out bool isGreen, out bool isStopRed)
        {
            isGreen = (g >= 195 && (g - b) >= 95 && r >= 85 && r <= 225 && g > r);
            isStopRed = (r >= 165 && (r - g) >= 90 && (r - b) >= 85 && g <= 105 && b <= 105);
        }

        private unsafe BarScanState AnalyzeBitmap(Bitmap bmp, int w, int h)
        {
            BarScanState state = new BarScanState();
            int stepX = Math.Max(2, w / 400);
            int stepY = Math.Max(2, h / 120);
            int rowBuckets = (h + stepY - 1) / stepY;
            if (_greenRowHits.Length < rowBuckets)
            {
                _greenRowHits = new int[rowBuckets + 32];
                _redRowHits = new int[rowBuckets + 32];
            }
            Array.Clear(_greenRowHits, 0, rowBuckets);
            Array.Clear(_redRowHits, 0, rowBuckets);

            long greenSumX = 0;
            long redSumX = 0;
            int totalGreen = 0;
            int totalRed = 0;

            BitmapData bd = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
            try
            {
                byte* basePtr = (byte*)bd.Scan0.ToPointer();
                int stride = bd.Stride;

                int bucketIdx = 0;
                for (int y = 0; y < h; y += stepY)
                {
                    byte* rowPtr = basePtr + (y * stride);
                    int rowG = 0;
                    int rowR = 0;

                    for (int x = 0; x < w; x += stepX)
                    {
                        int off = x * 4;
                        byte b = rowPtr[off];
                        byte g = rowPtr[off + 1];
                        byte r = rowPtr[off + 2];

                        bool isGreen;
                        bool isStopRed;
                        ClassifyPixel(r, g, b, out isGreen, out isStopRed);

                        if (isGreen)
                        {
                            rowG++;
                            greenSumX += x;
                        }
                        if (isStopRed)
                        {
                            rowR++;
                            redSumX += x;
                        }
                    }

                    _greenRowHits[bucketIdx] = rowG;
                    _redRowHits[bucketIdx] = rowR;
                    totalGreen += rowG;
                    totalRed += rowR;
                    bucketIdx++;
                }
            }
            finally
            {
                bmp.UnlockBits(bd);
            }

            bool aligned = false;
            if (totalGreen >= 20 && totalRed >= 10)
            {
                double avgGreenX = greenSumX / (double)totalGreen;
                double avgRedX = redSumX / (double)totalRed;

                // STOP button is always to the right of the green progress bar.
                if (avgGreenX < avgRedX)
                {
                    int maxRowDelta = Math.Max(6, rowBuckets / 4);
                    for (int rIdx = 0; rIdx < rowBuckets && !aligned; rIdx++)
                    {
                        if (_redRowHits[rIdx] < 2) continue;
                        int lo = Math.Max(0, rIdx - maxRowDelta);
                        int hi = Math.Min(rowBuckets - 1, rIdx + maxRowDelta);
                        for (int gIdx = lo; gIdx <= hi; gIdx++)
                        {
                            if (_greenRowHits[gIdx] >= 3)
                            {
                                aligned = true;
                                break;
                            }
                        }
                    }
                }
            }

            state.GreenCount = totalGreen;
            state.RedCount = totalRed;
            state.Aligned = aligned;
            state.IsStrongMatch = (totalGreen >= 40 && totalRed >= 15 && aligned);
            state.HasBarPresence = state.IsStrongMatch || (totalGreen >= 25) || (totalRed >= 25);
            return state;
        }

        private Rectangle ResolveTargetBounds(IntPtr ownFormHandle)
        {
            long now = Stopwatch.GetTimestamp();
            if (_cachedRobloxHwnd == IntPtr.Zero || (now - _lastProcessLookupTicks) > Stopwatch.Frequency * 2)
            {
                _lastProcessLookupTicks = now;
                _cachedRobloxHwnd = FindRobloxWindow();
            }

            if (_cachedRobloxHwnd != IntPtr.Zero && !Native.IsIconic(_cachedRobloxHwnd))
            {
                Native.RECT r;
                if (Native.GetWindowRect(_cachedRobloxHwnd, out r))
                {
                    int rw = r.Right - r.Left;
                    int rh = r.Bottom - r.Top;
                    if (rw >= 400 && rh >= 300)
                    {
                        return new Rectangle(r.Left, r.Top, rw, rh);
                    }
                }
                _cachedRobloxHwnd = IntPtr.Zero;
            }

            IntPtr fg = Native.GetForegroundWindow();
            if (fg != IntPtr.Zero && fg != ownFormHandle && !Native.IsIconic(fg))
            {
                Native.RECT r;
                if (Native.GetWindowRect(fg, out r))
                {
                    int rw = r.Right - r.Left;
                    int rh = r.Bottom - r.Top;
                    if (rw >= 600 && rh >= 360)
                    {
                        return new Rectangle(r.Left, r.Top, rw, rh);
                    }
                }
            }

            return Screen.PrimaryScreen.Bounds;
        }

        private static IntPtr FindRobloxWindow()
        {
            try
            {
                string[] names = new string[] { "RobloxPlayerBeta", "Windows10Universal" };
                for (int n = 0; n < names.Length; n++)
                {
                    Process[] procs = Process.GetProcessesByName(names[n]);
                    for (int i = 0; i < procs.Length; i++)
                    {
                        try
                        {
                            IntPtr h = procs[i].MainWindowHandle;
                            if (h != IntPtr.Zero) return h;
                        }
                        finally
                        {
                            procs[i].Dispose();
                        }
                    }
                }
            }
            catch { }
            return IntPtr.Zero;
        }

        private void EnsureBitmap(int w, int h)
        {
            if (_bmp == null || _bmpW != w || _bmpH != h)
            {
                if (_bmp != null) _bmp.Dispose();
                _bmp = new Bitmap(w, h, PixelFormat.Format32bppRgb);
                _bmpW = w;
                _bmpH = h;
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_bmp != null)
            {
                _bmp.Dispose();
                _bmp = null;
            }
        }
    }
}

