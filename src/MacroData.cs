using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Windows.Forms;

namespace FishMacro
{
    [DataContract]
    public sealed class MacroEvent
    {
        [DataMember] public long DelayMs { get; set; }
        [DataMember] public bool IsDown { get; set; }
    }

    public sealed class ClickStepSummary
    {
        public int Index;
        public int DownEventIndex;
        public long WaitBeforeMs;
        public long HoldMs;
    }

    [DataContract]
    public sealed class MacroProfile
    {
        [DataMember] public List<MacroEvent> Events { get; set; }
        [DataMember] public int LoopTailMs { get; set; }
        [DataMember] public int SpeedPct { get; set; }
        [DataMember] public int JitterMs { get; set; }
        [DataMember] public int RepeatLoops { get; set; }
        [DataMember] public bool SmartBiteDetect { get; set; }

        [DataMember] public int RecordVk { get; set; }
        [DataMember] public int PlayVk { get; set; }
        [DataMember] public int PanicVk { get; set; }

        [DataMember] public bool AlwaysOnTop { get; set; }
        [DataMember] public int WindowX { get; set; }
        [DataMember] public int WindowY { get; set; }

        public MacroProfile()
        {
            ApplyDefaults();
        }

        [OnDeserializing]
        private void OnDeserializing(StreamingContext ctx)
        {
            ApplyDefaults();
        }

        private void ApplyDefaults()
        {
            Events = new List<MacroEvent>();
            LoopTailMs = 2500;
            SpeedPct = 100;
            JitterMs = 8;
            RepeatLoops = 0;
            SmartBiteDetect = true;
            RecordVk = (int)Keys.F6;
            PlayVk = (int)Keys.F5;
            PanicVk = (int)Keys.F8;
            AlwaysOnTop = true;
            WindowX = -1;
            WindowY = -1;
        }

        public MacroProfile Clone()
        {
            return FromJson(ToJson());
        }

        public void Sanitize()
        {
            if (Events == null) Events = new List<MacroEvent>();
            for (int i = 0; i < Events.Count; i++)
            {
                if (Events[i] == null)
                {
                    Events.RemoveAt(i);
                    i--;
                    continue;
                }
                if (Events[i].DelayMs < 0) Events[i].DelayMs = 0;
                if (Events[i].DelayMs > 600000) Events[i].DelayMs = 600000;
            }

            LoopTailMs = Clamp(LoopTailMs, 0, 60000);
            SpeedPct = Clamp(SpeedPct, 25, 300);
            JitterMs = Clamp(JitterMs, 0, 100);
            RepeatLoops = Clamp(RepeatLoops, 0, 100000);

            if (RecordVk <= 0) RecordVk = (int)Keys.F6;
            if (PlayVk <= 0) PlayVk = (int)Keys.F5;
            if (PanicVk <= 0) PanicVk = (int)Keys.F8;
        }

        public int ClickCount
        {
            get
            {
                if (Events == null) return 0;
                int count = 0;
                for (int i = 0; i < Events.Count; i++)
                {
                    if (Events[i].IsDown) count++;
                }
                return count;
            }
        }

        public long TotalCycleMs
        {
            get
            {
                long total = LoopTailMs;
                if (Events != null)
                {
                    for (int i = 0; i < Events.Count; i++)
                    {
                        total += Events[i].DelayMs;
                    }
                }
                if (SpeedPct > 0 && SpeedPct != 100)
                {
                    total = (long)(total * (100.0 / SpeedPct));
                }
                return total;
            }
        }

        /// <summary>
        /// Returns the event index of the first tap after the cast->bite pause (>= 700 ms), or -1 if none.
        /// </summary>
        public int FindBiteWaitEventIndex()
        {
            if (Events == null || Events.Count < 3) return -1;
            bool passedFirstClick = false;
            for (int i = 0; i < Events.Count; i++)
            {
                MacroEvent ev = Events[i];
                if (ev.IsDown)
                {
                    if (!passedFirstClick)
                    {
                        passedFirstClick = true;
                        continue;
                    }
                    if (ev.DelayMs >= 700)
                    {
                        return i;
                    }
                }
            }
            return -1;
        }

        public void ComputeTapRhythm(int startEventIdx, out double medianGapMs, out double medianHoldMs)
        {
            List<long> gaps = new List<long>();
            List<long> holds = new List<long>();

            if (Events != null && startEventIdx >= 0)
            {
                for (int i = startEventIdx; i < Events.Count; i++)
                {
                    if (Events[i].IsDown)
                    {
                        if (i > startEventIdx)
                        {
                            gaps.Add(Events[i].DelayMs);
                        }
                        if (i + 1 < Events.Count && !Events[i + 1].IsDown)
                        {
                            holds.Add(Events[i + 1].DelayMs);
                        }
                    }
                }
            }

            gaps.Sort();
            holds.Sort();

            medianGapMs = (gaps.Count > 0) ? gaps[gaps.Count / 2] : 50.0;
            medianHoldMs = (holds.Count > 0) ? holds[holds.Count / 2] : 40.0;
            if (medianGapMs < 20.0) medianGapMs = 20.0;
            if (medianGapMs > 300.0) medianGapMs = 300.0;
            if (medianHoldMs < 15.0) medianHoldMs = 15.0;
            if (medianHoldMs > 150.0) medianHoldMs = 150.0;
        }

        public List<ClickStepSummary> BuildStepSummaries()
        {
            List<ClickStepSummary> list = new List<ClickStepSummary>();
            if (Events == null) return list;

            int idx = 1;
            int i = 0;
            while (i < Events.Count)
            {
                MacroEvent ev = Events[i];
                if (ev.IsDown)
                {
                    ClickStepSummary step = new ClickStepSummary();
                    step.Index = idx++;
                    step.DownEventIndex = i;
                    step.WaitBeforeMs = ev.DelayMs;
                    if (i + 1 < Events.Count && !Events[i + 1].IsDown)
                    {
                        step.HoldMs = Events[i + 1].DelayMs;
                        i += 2;
                    }
                    else
                    {
                        step.HoldMs = 0;
                        i += 1;
                    }
                    list.Add(step);
                }
                else
                {
                    i += 1;
                }
            }
            return list;
        }

        private static int Clamp(int v, int lo, int hi)
        {
            if (v < lo) return lo;
            if (v > hi) return hi;
            return v;
        }

        public static string FormatKey(int vk)
        {
            if (vk <= 0) return "None";
            Keys k = (Keys)vk;
            switch (k)
            {
                case Keys.Oem3: return "~";
                case Keys.Capital: return "CapsLock";
                case Keys.LControlKey: return "LCtrl";
                case Keys.RControlKey: return "RCtrl";
                case Keys.LShiftKey: return "LShift";
                case Keys.RShiftKey: return "RShift";
                default: return k.ToString();
            }
        }

        public static string DefaultPath()
        {
            string exeDir = AppDomain.CurrentDomain.BaseDirectory;
            try
            {
                string probe = Path.Combine(exeDir, ".probe_" + Guid.NewGuid().ToString("N") + ".tmp");
                File.WriteAllText(probe, "");
                File.Delete(probe);
                return Path.Combine(exeDir, "saved_macro.json");
            }
            catch
            {
                string dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "StealAnEggFishMacro");
                return Path.Combine(dir, "saved_macro.json");
            }
        }

        public string ToJson()
        {
            DataContractJsonSerializer ser = new DataContractJsonSerializer(typeof(MacroProfile));
            using (MemoryStream ms = new MemoryStream())
            {
                ser.WriteObject(ms, this);
                return Encoding.UTF8.GetString(ms.ToArray());
            }
        }

        public static MacroProfile FromJson(string json)
        {
            if (string.IsNullOrEmpty(json)) return new MacroProfile();
            byte[] bytes = Encoding.UTF8.GetBytes(json);
            DataContractJsonSerializer ser = new DataContractJsonSerializer(typeof(MacroProfile));
            using (MemoryStream ms = new MemoryStream(bytes))
            {
                MacroProfile p = ser.ReadObject(ms) as MacroProfile;
                if (p == null) p = new MacroProfile();
                p.Sanitize();
                return p;
            }
        }

        public bool Save(string path)
        {
            try
            {
                Sanitize();
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }
                File.WriteAllText(path, ToJson(), Encoding.UTF8);
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static MacroProfile Load(string path)
        {
            try
            {
                if (!string.IsNullOrEmpty(path) && File.Exists(path))
                {
                    return FromJson(File.ReadAllText(path, Encoding.UTF8));
                }
            }
            catch { }
            return new MacroProfile();
        }
    }
}
