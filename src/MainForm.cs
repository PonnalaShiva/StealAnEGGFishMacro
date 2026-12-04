using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace FishMacro
{
    public sealed class MainForm : Form
    {
        private MacroRecorder _recorder;
        private readonly MacroPlayer _player = new MacroPlayer();
        private readonly string _profilePath;
        private MacroProfile _profile;

        // Global keyboard hook for hotkeys
        private Native.HookProc _kbdProc;
        private IntPtr _kbdHook = IntPtr.Zero;
        private readonly HashSet<int> _heldVks = new HashSet<int>();
        private int _rebindingTarget = 0; // 0=none, 1=Record, 2=Play, 3=Panic

        // Theme palette
        private static readonly Color ColBg = Color.FromArgb(16, 17, 23);
        private static readonly Color ColCard = Color.FromArgb(24, 26, 35);
        private static readonly Color ColInputBg = Color.FromArgb(32, 35, 47);
        private static readonly Color ColBorder = Color.FromArgb(48, 52, 70);
        private static readonly Color ColText = Color.FromArgb(232, 235, 245);
        private static readonly Color ColSub = Color.FromArgb(145, 152, 175);
        private static readonly Color ColGreen = Color.FromArgb(62, 207, 112);
        private static readonly Color ColGreenDark = Color.FromArgb(33, 138, 72);
        private static readonly Color ColRed = Color.FromArgb(224, 72, 82);
        private static readonly Color ColRedDark = Color.FromArgb(168, 42, 52);
        private static readonly Color ColSlate = Color.FromArgb(110, 118, 140);

        private static readonly Font FontTitle = new Font("Segoe UI", 14.5f, FontStyle.Bold);
        private static readonly Font FontBold = new Font("Segoe UI", 9.5f, FontStyle.Bold);
        private static readonly Font FontUi = new Font("Segoe UI", 9f);
        private static readonly Font FontSmall = new Font("Segoe UI", 8.2f);
        private static readonly Font FontMono = new Font("Consolas", 8.8f);

        // Controls
        private Panel _statusStripe;
        private Label _lblState;
        private Label _lblSummary;
        private Label _lblLiveStats;
        private Button _btnRecord;
        private Button _btnPlay;
        private Button _btnClear;

        private NumericUpDown _numTailMs;
        private NumericUpDown _numSpeedPct;
        private NumericUpDown _numJitterMs;
        private NumericUpDown _numRepeats;
        private CheckBox _chkSmartBite;
        private CheckBox _chkTopMost;

        private Button _btnKeyRec;
        private Button _btnKeyPlay;
        private Button _btnKeyPanic;

        private ListBox _lstSteps;
        private Label _lblTip;
        private System.Windows.Forms.Timer _uiTimer;
        private bool _loadingUi;

        public MainForm() : this(null)
        {
        }

        internal MainForm(string profilePathOverride)
        {
            _profilePath = string.IsNullOrEmpty(profilePathOverride)
                ? MacroProfile.DefaultPath()
                : profilePathOverride;
            _profile = MacroProfile.Load(_profilePath);

            InitUi();
            SynchronizationContext ctx = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
            _recorder = new MacroRecorder(ctx);

            WireEvents();
            InstallKeyboardHook();
            SyncProfileToUi();

            _uiTimer = new System.Windows.Forms.Timer();
            _uiTimer.Interval = 120;
            _uiTimer.Tick += new EventHandler(UiTimer_Tick);
            _uiTimer.Start();
        }

        private void InitUi()
        {
            SuspendLayout();
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;

            Text = "Steal An Egg -- Macro Recorder";
            BackColor = ColBg;
            ForeColor = ColText;
            Font = FontUi;
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            ClientSize = new Size(512, 622);
            StartPosition = FormStartPosition.Manual;
            TopMost = _profile.AlwaysOnTop;

            if (_profile.WindowX >= 0 && _profile.WindowY >= 0 && IsPointOnScreen(_profile.WindowX, _profile.WindowY))
            {
                Location = new Point(_profile.WindowX, _profile.WindowY);
            }
            else
            {
                StartPosition = FormStartPosition.CenterScreen;
            }

            // 1. Status Card
            Panel statusCard = CreateCard(14, 14, 484, 92);
            _statusStripe = new Panel();
            _statusStripe.BackColor = ColSlate;
            _statusStripe.Dock = DockStyle.Left;
            _statusStripe.Width = 6;
            statusCard.Controls.Add(_statusStripe);

            _lblState = new Label();
            _lblState.Text = "IDLE";
            _lblState.Font = FontTitle;
            _lblState.ForeColor = ColText;
            _lblState.Location = new Point(18, 12);
            _lblState.Size = new Size(452, 28);
            statusCard.Controls.Add(_lblState);

            _lblSummary = new Label();
            _lblSummary.Text = "No recording yet.";
            _lblSummary.Font = FontUi;
            _lblSummary.ForeColor = ColSub;
            _lblSummary.Location = new Point(18, 42);
            _lblSummary.Size = new Size(452, 20);
            statusCard.Controls.Add(_lblSummary);

            _lblLiveStats = new Label();
            _lblLiveStats.Text = "";
            _lblLiveStats.Font = FontSmall;
            _lblLiveStats.ForeColor = ColGreen;
            _lblLiveStats.Location = new Point(18, 64);
            _lblLiveStats.Size = new Size(452, 18);
            statusCard.Controls.Add(_lblLiveStats);

            Controls.Add(statusCard);

            // 2. Primary Action Buttons
            _btnRecord = CreateActionButton("RECORD (F6)", ColRedDark, ColRed, 14, 118, 198, 44);
            _btnRecord.Click += new EventHandler(BtnRecord_Click);
            Controls.Add(_btnRecord);

            _btnPlay = CreateActionButton("PLAY (F5)", ColGreenDark, ColGreen, 220, 118, 198, 44);
            _btnPlay.Click += new EventHandler(BtnPlay_Click);
            Controls.Add(_btnPlay);

            _btnClear = CreateActionButton("Clear", ColInputBg, ColBorder, 426, 118, 72, 44);
            _btnClear.Font = FontUi;
            _btnClear.Click += new EventHandler(BtnClear_Click);
            Controls.Add(_btnClear);

            // 3. Minimal Adjustments Card
            Panel adjustCard = CreateCard(14, 174, 484, 210);

            Label lblAdjHdr = new Label();
            lblAdjHdr.Text = "SIMPLE ADJUSTMENTS";
            lblAdjHdr.Font = FontSmall;
            lblAdjHdr.ForeColor = ColSub;
            lblAdjHdr.Location = new Point(14, 10);
            lblAdjHdr.Size = new Size(200, 16);
            adjustCard.Controls.Add(lblAdjHdr);

            _chkTopMost = new CheckBox();
            _chkTopMost.Text = "Always on Top";
            _chkTopMost.Font = FontSmall;
            _chkTopMost.ForeColor = ColText;
            _chkTopMost.Location = new Point(360, 8);
            _chkTopMost.Size = new Size(116, 20);
            _chkTopMost.CheckedChanged += new EventHandler(SettingChanged);
            adjustCard.Controls.Add(_chkTopMost);

            _chkSmartBite = new CheckBox();
            _chkSmartBite.Text = "Auto-Detect \"Click Fast!\" Bar  (adapts to 3.5s - 5.5s bites & tap count)";
            _chkSmartBite.Font = FontUi;
            _chkSmartBite.ForeColor = ColGreen;
            _chkSmartBite.Location = new Point(14, 32);
            _chkSmartBite.Size = new Size(458, 22);
            _chkSmartBite.CheckedChanged += new EventHandler(SettingChanged);
            adjustCard.Controls.Add(_chkSmartBite);

            _numTailMs = CreateNumericRow(adjustCard, "End-of-Loop Wait (ms)", "Pause after catch (banner)", 64, 0, 60000, 100);
            _numSpeedPct = CreateNumericRow(adjustCard, "Playback Speed (%)", "100% = recorded speed", 94, 25, 300, 5);
            _numJitterMs = CreateNumericRow(adjustCard, "Humanize Jitter (+/- ms)", "Natural random timing variance", 124, 0, 100, 1);
            _numRepeats = CreateNumericRow(adjustCard, "Repeat Count (0 = Loop)", "Auto-stop after N catches", 154, 0, 10000, 1);

            // Hotkey bind pills row inside adjustments card
            Label lblHotkeys = new Label();
            lblHotkeys.Text = "Hotkeys:";
            lblHotkeys.Font = FontSmall;
            lblHotkeys.ForeColor = ColSub;
            lblHotkeys.Location = new Point(14, 184);
            lblHotkeys.Size = new Size(56, 18);
            adjustCard.Controls.Add(lblHotkeys);

            _btnKeyRec = CreateHotkeyPill(74, 180, 128);
            _btnKeyRec.Click += delegate { BeginRebind(1); };
            adjustCard.Controls.Add(_btnKeyRec);

            _btnKeyPlay = CreateHotkeyPill(208, 180, 128);
            _btnKeyPlay.Click += delegate { BeginRebind(2); };
            adjustCard.Controls.Add(_btnKeyPlay);

            _btnKeyPanic = CreateHotkeyPill(342, 180, 128);
            _btnKeyPanic.Click += delegate { BeginRebind(3); };
            adjustCard.Controls.Add(_btnKeyPanic);

            Controls.Add(adjustCard);

            // 4. Recorded Steps Preview Card
            Panel stepsCard = CreateCard(14, 396, 484, 184);

            Label lblStepsHdr = new Label();
            lblStepsHdr.Text = "RECORDED SEQUENCE";
            lblStepsHdr.Font = FontSmall;
            lblStepsHdr.ForeColor = ColSub;
            lblStepsHdr.Location = new Point(14, 10);
            lblStepsHdr.Size = new Size(260, 16);
            stepsCard.Controls.Add(lblStepsHdr);

            _lstSteps = new ListBox();
            _lstSteps.BackColor = Color.FromArgb(14, 15, 20);
            _lstSteps.ForeColor = ColText;
            _lstSteps.BorderStyle = BorderStyle.None;
            _lstSteps.Font = FontMono;
            _lstSteps.IntegralHeight = false;
            _lstSteps.SelectionMode = SelectionMode.None;
            _lstSteps.Bounds = new Rectangle(14, 30, 456, 142);
            stepsCard.Controls.Add(_lstSteps);

            Controls.Add(stepsCard);

            // 5. Bottom Hint Line
            _lblTip = new Label();
            _lblTip.Text = "Tip: Stand at the pond, press F6 -> cast, tap ~13x on Click Fast!, wait for banner -> F6 to stop -> F5 to loop.";
            _lblTip.Font = FontSmall;
            _lblTip.ForeColor = ColSub;
            _lblTip.Location = new Point(14, 588);
            _lblTip.Size = new Size(484, 28);
            Controls.Add(_lblTip);

            ResumeLayout(false);
            PerformLayout();
        }

        private Panel CreateCard(int x, int y, int w, int h)
        {
            Panel p = new Panel();
            p.BackColor = ColCard;
            p.Bounds = new Rectangle(x, y, w, h);
            p.Paint += delegate(object sender, PaintEventArgs e)
            {
                using (Pen pen = new Pen(ColBorder, 1))
                {
                    e.Graphics.DrawRectangle(pen, 0, 0, p.Width - 1, p.Height - 1);
                }
            };
            return p;
        }

        private Button CreateActionButton(string text, Color bg, Color hover, int x, int y, int w, int h)
        {
            Button b = new Button();
            b.Text = text;
            b.BackColor = bg;
            b.ForeColor = Color.White;
            b.FlatStyle = FlatStyle.Flat;
            b.Font = FontBold;
            b.Bounds = new Rectangle(x, y, w, h);
            b.Cursor = Cursors.Hand;
            b.FlatAppearance.BorderSize = 0;
            b.FlatAppearance.MouseOverBackColor = hover;
            return b;
        }

        private NumericUpDown CreateNumericRow(Panel parent, string label, string hint, int y, int min, int max, int inc)
        {
            Label l = new Label();
            l.Text = label;
            l.Font = FontUi;
            l.ForeColor = ColText;
            l.Location = new Point(14, y + 3);
            l.Size = new Size(165, 20);
            parent.Controls.Add(l);

            Label h = new Label();
            h.Text = hint;
            h.Font = FontSmall;
            h.ForeColor = ColSub;
            h.Location = new Point(270, y + 4);
            h.Size = new Size(204, 18);
            parent.Controls.Add(h);

            NumericUpDown nud = new NumericUpDown();
            nud.Minimum = min;
            nud.Maximum = max;
            nud.Increment = inc;
            nud.BackColor = ColInputBg;
            nud.ForeColor = ColText;
            nud.BorderStyle = BorderStyle.FixedSingle;
            nud.Font = FontUi;
            nud.Bounds = new Rectangle(182, y, 78, 24);
            nud.ValueChanged += new EventHandler(SettingChanged);
            parent.Controls.Add(nud);
            return nud;
        }

        private Button CreateHotkeyPill(int x, int y, int w)
        {
            Button b = new Button();
            b.BackColor = ColInputBg;
            b.ForeColor = ColText;
            b.FlatStyle = FlatStyle.Flat;
            b.Font = FontSmall;
            b.Bounds = new Rectangle(x, y, w, 22);
            b.Cursor = Cursors.Hand;
            b.FlatAppearance.BorderColor = ColBorder;
            b.FlatAppearance.BorderSize = 1;
            return b;
        }

        private void WireEvents()
        {
            _recorder.ClickCaptured += delegate(int clicks)
            {
                if (_recorder.IsRecording)
                {
                    _lblSummary.Text = "Captured " + clicks + " click" + (clicks == 1 ? "" : "s") + " so far -- finish catch + banner, then press " + MacroProfile.FormatKey(_profile.RecordVk);
                }
            };

            _player.RunningChanged += delegate(bool running)
            {
                SafeInvoke(delegate
                {
                    UpdateButtonAndHeaderState();
                    if (!running)
                    {
                        _lblLiveStats.Text = "Finished. Total clicks sent: " + _player.ClickCount + "  |  Loops: " + _player.LoopCount;
                    }
                });
            };
        }

        private void SyncProfileToUi()
        {
            _loadingUi = true;
            try
            {
                SetNumeric(_numTailMs, _profile.LoopTailMs);
                SetNumeric(_numSpeedPct, _profile.SpeedPct);
                SetNumeric(_numJitterMs, _profile.JitterMs);
                SetNumeric(_numRepeats, _profile.RepeatLoops);
                _chkSmartBite.Checked = _profile.SmartBiteDetect;
                _chkTopMost.Checked = _profile.AlwaysOnTop;
                TopMost = _profile.AlwaysOnTop;

                UpdateHotkeyLabels();
                RefreshStepsList();
                UpdateButtonAndHeaderState();
            }
            finally
            {
                _loadingUi = false;
            }
        }

        private void ReadUiToProfile()
        {
            if (_loadingUi) return;
            _profile.LoopTailMs = (int)_numTailMs.Value;
            _profile.SpeedPct = (int)_numSpeedPct.Value;
            _profile.JitterMs = (int)_numJitterMs.Value;
            _profile.RepeatLoops = (int)_numRepeats.Value;
            _profile.SmartBiteDetect = _chkSmartBite.Checked;
            _profile.AlwaysOnTop = _chkTopMost.Checked;
            _profile.WindowX = Location.X;
            _profile.WindowY = Location.Y;
            _profile.Sanitize();
            TopMost = _profile.AlwaysOnTop;
        }

        private void SettingChanged(object sender, EventArgs e)
        {
            if (_loadingUi) return;
            ReadUiToProfile();
            _profile.Save(_profilePath);
            RefreshStepsList();
        }

        private void RefreshStepsList()
        {
            _lstSteps.BeginUpdate();
            _lstSteps.Items.Clear();

            List<ClickStepSummary> steps = _profile.BuildStepSummaries();
            if (steps.Count == 0)
            {
                _lstSteps.Items.Add("  (No clicks recorded yet)");
                _lstSteps.Items.Add("");
                _lstSteps.Items.Add("  How to use:");
                _lstSteps.Items.Add("  1. Stand at the fishing pond in Roblox.");
                _lstSteps.Items.Add("  2. Press " + MacroProfile.FormatKey(_profile.RecordVk) + " (or click RECORD).");
                _lstSteps.Items.Add("  3. Do ONE full catch: cast -> wait -> click fast -> wait banner.");
                _lstSteps.Items.Add("  4. Press " + MacroProfile.FormatKey(_profile.RecordVk) + " to stop recording.");
                _lstSteps.Items.Add("  5. Press " + MacroProfile.FormatKey(_profile.PlayVk) + " anytime to loop!");
            }
            else
            {
                int biteIdx = _profile.SmartBiteDetect ? _profile.FindBiteWaitEventIndex() : -1;
                for (int i = 0; i < steps.Count; i++)
                {
                    ClickStepSummary s = steps[i];
                    string label = (i == 0) ? "Cast/Start" : "Tap #" + i;
                    string waitText = (biteIdx > 0 && s.DownEventIndex == biteIdx)
                        ? " [AUTO BITE] "
                        : string.Format("Wait {0,5} ms", s.WaitBeforeMs);
                    string line = string.Format(
                        "  #{0,-2}  {1,-10}  {2,-13} ->  Hold {3,4} ms",
                        s.Index, label, waitText, s.HoldMs);
                    _lstSteps.Items.Add(line);
                }
                _lstSteps.Items.Add(string.Format("  END  Loop Wait  {0,5} ms  (before repeat)", _profile.LoopTailMs));
            }
            _lstSteps.EndUpdate();
            UpdateSummaryLine();
        }

        private void UpdateSummaryLine()
        {
            if (_recorder.IsRecording) return;
            int clicks = _profile.ClickCount;
            if (clicks == 0)
            {
                _lblSummary.Text = "No recording yet -- press " + MacroProfile.FormatKey(_profile.RecordVk) + " to record 1 catch.";
            }
            else
            {
                double cycleSec = _profile.TotalCycleMs / 1000.0;
                _lblSummary.Text = clicks + " click" + (clicks == 1 ? "" : "s") + " ready  |  ~" + cycleSec.ToString("F2") + "s per loop";
            }
        }

        private void UpdateHotkeyLabels()
        {
            string recKey = MacroProfile.FormatKey(_profile.RecordVk);
            string playKey = MacroProfile.FormatKey(_profile.PlayVk);
            string panicKey = MacroProfile.FormatKey(_profile.PanicVk);

            _btnKeyRec.Text = (_rebindingTarget == 1) ? "Rec: [Press Key]" : "Rec: [" + recKey + "]";
            _btnKeyPlay.Text = (_rebindingTarget == 2) ? "Play: [Press Key]" : "Play: [" + playKey + "]";
            _btnKeyPanic.Text = (_rebindingTarget == 3) ? "Panic: [Press Key]" : "Panic: [" + panicKey + "]";

            if (!_recorder.IsRecording)
            {
                _btnRecord.Text = "RECORD (" + recKey + ")";
            }
            else
            {
                _btnRecord.Text = "STOP REC (" + recKey + ")";
            }

            if (!_player.IsRunning)
            {
                _btnPlay.Text = "PLAY (" + playKey + ")";
            }
            else
            {
                _btnPlay.Text = "STOP (" + playKey + ")";
            }

            _lblTip.Text = "Tip: Stand at the pond, press " + recKey + " -> cast, tap ~13x on Click Fast!, wait for banner -> " + recKey + " to stop -> " + playKey + " to loop.";
        }

        private void UpdateButtonAndHeaderState()
        {
            bool rec = _recorder.IsRecording;
            bool play = _player.IsRunning;
            bool hasEvents = (_profile.ClickCount > 0);

            _btnRecord.Enabled = !play;
            _btnPlay.Enabled = !rec && (hasEvents || play);
            _btnClear.Enabled = !rec && !play && hasEvents;

            _numTailMs.Enabled = !rec && !play;
            _numSpeedPct.Enabled = !rec && !play;
            _numJitterMs.Enabled = !rec && !play;
            _numRepeats.Enabled = !rec && !play;
            _chkSmartBite.Enabled = !rec && !play;

            if (rec)
            {
                _statusStripe.BackColor = ColRed;
                _lblState.Text = "RECORDING...";
                _lblState.ForeColor = ColRed;
                _lblLiveStats.Text = "Do 1 catch + wait for banner, then press " + MacroProfile.FormatKey(_profile.RecordVk);
                _lblLiveStats.ForeColor = ColRed;
            }
            else if (play)
            {
                _statusStripe.BackColor = ColGreen;
                _lblState.Text = "PLAYING";
                _lblState.ForeColor = ColGreen;
                _lblLiveStats.ForeColor = ColGreen;
            }
            else
            {
                _statusStripe.BackColor = ColSlate;
                _lblState.Text = "IDLE";
                _lblState.ForeColor = ColText;
                UpdateSummaryLine();
            }

            UpdateHotkeyLabels();
        }

        private void UiTimer_Tick(object sender, EventArgs e)
        {
            if (_player.IsRunning)
            {
                long loop = _player.LoopCount + 1;
                string cap = (_profile.RepeatLoops > 0) ? (" / " + _profile.RepeatLoops) : "";
                string phase = _player.PhaseStatus;
                _lblSummary.Text = "Loop #" + loop + cap + (string.IsNullOrEmpty(phase) ? "" : ("  |  " + phase));
                _lblLiveStats.Text = "Clicks sent: " + _player.ClickCount + "  |  Panic Stop: " + MacroProfile.FormatKey(_profile.PanicVk);
            }
        }

        // ================================================================
        //  RECORD & PLAY CONTROLS
        // ================================================================
        private void BtnRecord_Click(object sender, EventArgs e)
        {
            ToggleRecord();
        }

        private void BtnPlay_Click(object sender, EventArgs e)
        {
            TogglePlay();
        }

        private void BtnClear_Click(object sender, EventArgs e)
        {
            if (_recorder.IsRecording || _player.IsRunning) return;
            _profile.Events.Clear();
            _profile.Save(_profilePath);
            _lblLiveStats.Text = "";
            RefreshStepsList();
            UpdateButtonAndHeaderState();
        }

        private void ToggleRecord()
        {
            if (_player.IsRunning) return;

            if (!_recorder.IsRecording)
            {
                _lblLiveStats.Text = "";
                _lblSummary.Text = "Waiting for your first click in game...";
                _recorder.StartRecording(Handle);
                UpdateButtonAndHeaderState();
            }
            else
            {
                RecordedResult res = _recorder.StopRecording();
                if (res.Events.Count > 0)
                {
                    _profile.Events = res.Events;
                    _profile.LoopTailMs = res.TailWaitMs;
                    _profile.Sanitize();
                    _profile.Save(_profilePath);
                    _lblLiveStats.Text = "Saved " + _profile.ClickCount + " clicks + " + _profile.LoopTailMs + " ms end wait!";
                    _lblLiveStats.ForeColor = ColGreen;
                }
                else
                {
                    _lblLiveStats.Text = "No clicks captured.";
                    _lblLiveStats.ForeColor = ColSub;
                }
                SyncProfileToUi();
            }
        }

        private void TogglePlay()
        {
            if (_recorder.IsRecording) return;

            if (_player.IsRunning)
            {
                _player.Stop();
            }
            else
            {
                ReadUiToProfile();
                if (_profile.ClickCount == 0) return;
                _profile.Save(_profilePath);
                _player.Start(_profile, Handle);
                UpdateButtonAndHeaderState();
            }
        }

        private void PanicStopAll()
        {
            if (_recorder.IsRecording)
            {
                ToggleRecord();
            }
            if (_player.IsRunning)
            {
                _player.Stop();
            }
        }

        private void BeginRebind(int target)
        {
            if (_recorder.IsRecording || _player.IsRunning) return;
            _rebindingTarget = target;
            UpdateHotkeyLabels();
            _lblLiveStats.Text = "Press any keyboard key to bind (ESC to cancel)...";
            _lblLiveStats.ForeColor = ColSub;
        }

        // ================================================================
        //  GLOBAL KEYBOARD HOOK
        // ================================================================
        private void InstallKeyboardHook()
        {
            _kbdProc = new Native.HookProc(KbdHookCallback);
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
            _kbdHook = Native.SetWindowsHookEx(Native.WH_KEYBOARD_LL, _kbdProc, hMod, 0);
        }

        private IntPtr KbdHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0)
            {
                int msg = wParam.ToInt32();
                bool isDown = (msg == Native.WM_KEYDOWN || msg == Native.WM_SYSKEYDOWN);
                bool isUp = (msg == Native.WM_KEYUP || msg == Native.WM_SYSKEYUP);

                if (isDown || isUp)
                {
                    Native.KBDLLHOOKSTRUCT ks = (Native.KBDLLHOOKSTRUCT)Marshal.PtrToStructure(
                        lParam, typeof(Native.KBDLLHOOKSTRUCT));
                    int vk = (int)ks.vkCode;

                    if (_rebindingTarget != 0)
                    {
                        if (isDown)
                        {
                            int target = _rebindingTarget;
                            _rebindingTarget = 0;
                            SafeInvoke(delegate { CompleteRebind(target, vk); });
                            return new IntPtr(1);
                        }
                        return Native.CallNextHookEx(_kbdHook, nCode, wParam, lParam);
                    }

                    if (isDown)
                    {
                        if (_heldVks.Add(vk))
                        {
                            if (vk == _profile.RecordVk)
                            {
                                SafeInvoke(new MethodInvoker(ToggleRecord));
                            }
                            else if (vk == _profile.PlayVk)
                            {
                                SafeInvoke(new MethodInvoker(TogglePlay));
                            }
                            else if (vk == _profile.PanicVk)
                            {
                                SafeInvoke(new MethodInvoker(PanicStopAll));
                            }
                        }
                    }
                    else
                    {
                        _heldVks.Remove(vk);
                    }
                }
            }
            return Native.CallNextHookEx(_kbdHook, nCode, wParam, lParam);
        }

        private void CompleteRebind(int target, int vk)
        {
            if (vk != Native.VK_ESCAPE)
            {
                bool conflict = false;
                if (target != 1 && vk == _profile.RecordVk) conflict = true;
                if (target != 2 && vk == _profile.PlayVk) conflict = true;
                if (target != 3 && vk == _profile.PanicVk) conflict = true;

                if (conflict)
                {
                    _lblLiveStats.Text = MacroProfile.FormatKey(vk) + " is already assigned to another hotkey!";
                    _lblLiveStats.ForeColor = ColRed;
                    UpdateHotkeyLabels();
                    return;
                }

                if (target == 1) _profile.RecordVk = vk;
                else if (target == 2) _profile.PlayVk = vk;
                else if (target == 3) _profile.PanicVk = vk;
                _profile.Sanitize();
                _profile.Save(_profilePath);
                _lblLiveStats.Text = "Hotkey updated to " + MacroProfile.FormatKey(vk);
                _lblLiveStats.ForeColor = ColGreen;
            }
            else
            {
                _lblLiveStats.Text = "Rebind cancelled.";
                _lblLiveStats.ForeColor = ColSub;
            }
            UpdateHotkeyLabels();
        }

        private static void SetNumeric(NumericUpDown nud, int val)
        {
            if (val < (int)nud.Minimum) val = (int)nud.Minimum;
            if (val > (int)nud.Maximum) val = (int)nud.Maximum;
            nud.Value = val;
        }

        private static bool IsPointOnScreen(int x, int y)
        {
            Rectangle vs = SystemInformation.VirtualScreen;
            return x >= vs.Left - 50 && x <= vs.Right - 80 && y >= vs.Top - 20 && y <= vs.Bottom - 80;
        }

        private void SafeInvoke(MethodInvoker mi)
        {
            if (IsDisposed || !IsHandleCreated) return;
            if (InvokeRequired) BeginInvoke(mi);
            else mi();
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Native.EnableDarkTitleBar(Handle);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (_recorder.IsRecording) _recorder.StopRecording();
            _player.Stop();

            if (_kbdHook != IntPtr.Zero)
            {
                Native.UnhookWindowsHookEx(_kbdHook);
                _kbdHook = IntPtr.Zero;
            }

            ReadUiToProfile();
            _profile.Save(_profilePath);
            if (_uiTimer != null) _uiTimer.Stop();
            base.OnFormClosing(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _recorder.Dispose();
                _player.Dispose();
                if (_uiTimer != null) _uiTimer.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
