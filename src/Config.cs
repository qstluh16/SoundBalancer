// Settings model: constants, defaults, validation, migration from older versions, registry storage.
// The registry layout is exactly the one the older Python build writes, so settings carry over both ways.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Web.Script.Serialization;
using Microsoft.Win32;

namespace SoundBalancer
{
    static class AppInfo
    {
        public const string Name = "사운드 밸런서";
        // Semantic Versioning (MAJOR.MINOR.PATCH), shown as "v1.2.3". For this app the "public API" is what a
        // user already has: saved settings and measurements, the features and options on screen, and what each
        // setting does. Versions only ever go up.
        //   MAJOR — breaks that: saved settings or measurements are lost or must be redone, a feature or option is
        //           removed, or a setting now means something different (same settings, different result).
        //   MINOR — adds something and keeps all of the above working: a new feature, option or readout.
        //   PATCH — fixes bugs (including wrong behaviour), speed-ups, wording; nothing new to learn.
        // A fix that corrects wrong measurements is still PATCH (nothing valid is lost); say so in the notes.
        public const string Version = "1.6.2b";      // while working on it: the last released number + b
        public static readonly string Title = Name + " v" + Version;
        public const string RunValueName = "SoundBalancer";
        public static readonly string[] LegacyRunValueNames = { "SoundDucker" };
        public const string MicName = "__mic__";          // trigger entry that means "my microphone"
        public const string SystemSounds = "#system";     // the Windows system-sounds session
        public static readonly HashSet<string> SystemProcesses = new HashSet<string> { "audiodg.exe", "system", SystemSounds };
        public const double MaxGrDb = 60.0;
        public const double DefaultTriggerThreshold = -40.0;
        public const double DefaultMicThreshold = -45.0;
        public const double MeterFloorDb = -60.0;
        public const int MinReleaseMs = 0, MaxReleaseMs = 15000, DefaultReleaseMs = 1500, DefaultAttackMs = 200;   // normalize: raising and turning down
        public static readonly int OwnPid = System.Diagnostics.Process.GetCurrentProcess().Id;
        // Any copy of this program (old or new build, Python or C#) counts as "this program".
        // Compared without spaces, dots, _ and -: GitHub turns the spaces of a file name into dots.
        public static readonly string[] SelfNamePrefixes = { "오디오더킹", "사운드밸런서", "audioducker", "soundbalancer" };
        public static readonly string[] Curves = { "linear", "fast", "slow", "smooth" };

        // Settings stay under the old key so existing configurations carry over.
        public static string RegPath
        {
            get
            {
                string env = Environment.GetEnvironmentVariable("SOUNDDUCKER_REG_PATH");
                return string.IsNullOrEmpty(env) ? @"Software\SoundDucker" : env;
            }
        }

        public static bool IsSelfApp(string ncf)
        {
            string plain = ncf.Replace(" ", "").Replace(".", "").Replace("_", "").Replace("-", "");
            foreach (string p in SelfNamePrefixes)
                if (plain.StartsWith(p, StringComparison.Ordinal)) return true;
            return false;
        }

        /// <summary>"Spotify.exe" is shown as "Spotify".</summary>
        public static string Show(string exe) { return exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? exe.Substring(0, exe.Length - 4) : exe; }

        public static string Fold(string s) { return (s ?? "").ToLowerInvariant(); }
    }

    /// <summary>A global shortcut as one number: the key code (or mouse button) plus the Shift/Ctrl/Alt bits of Windows.Forms.Keys
    /// and one for the Windows key. Modifiers alone: the last of them is the key code. 0: none.</summary>
    static class HotKey
    {
        public const int Shift = 0x10000, Ctrl = 0x20000, Alt = 0x40000, Win = 0x80000;
        static readonly int[] Modifier = { Ctrl, Alt, Shift, Win }, ModifierKey = { 0x11, 0x12, 0x10, 0x5B };
        static readonly string[] ModifierName = { "Ctrl", "Alt", "Shift", "Windows" };
        static readonly Dictionary<int, string> Names = new Dictionary<int, string> {
            { 3, "Break" }, { 4, "마우스 가운데" }, { 5, "마우스 뒤로" }, { 6, "마우스 앞으로" }, { 8, "Backspace" }, { 9, "Tab" }, { 0x0C, "숫자판 5" }, { 0x0D, "Enter" },
            { 0x13, "Pause" }, { 0x14, "Caps Lock" }, { 0x15, "한/영" }, { 0x19, "한자" }, { 0x1B, "Esc" }, { 0x20, "스페이스" }, { 0x21, "Page Up" }, { 0x22, "Page Down" },
            { 0x23, "End" }, { 0x24, "Home" }, { 0x25, "←" }, { 0x26, "↑" }, { 0x27, "→" }, { 0x28, "↓" }, { 0x2C, "Print Screen" }, { 0x2D, "Insert" }, { 0x2E, "Delete" },
            { 0x5D, "메뉴" }, { 0x5F, "절전" }, { 0x6A, "숫자판 *" }, { 0x6B, "숫자판 +" }, { 0x6D, "숫자판 −" }, { 0x6E, "숫자판 ." }, { 0x6F, "숫자판 /" }, { 0x90, "Num Lock" },
            { 0x91, "Scroll Lock" }, { 0xAD, "음소거" }, { 0xAE, "볼륨 작게" }, { 0xAF, "볼륨 크게" }, { 0xB0, "다음 곡" }, { 0xB1, "이전 곡" }, { 0xB2, "정지" }, { 0xB3, "재생/일시정지" },
            { 0xBA, ";" }, { 0xBB, "=" }, { 0xBC, "," }, { 0xBD, "-" }, { 0xBE, "." }, { 0xBF, "/" }, { 0xC0, "`" }, { 0xDB, "[" }, { 0xDC, "\\" }, { 0xDD, "]" }, { 0xDE, "'" } };

        static string KeyName(int vk)
        {
            int m = Array.IndexOf(ModifierKey, vk);
            string name;
            if (m >= 0) return ModifierName[m];
            if ((vk >= 'A' && vk <= 'Z') || (vk >= '0' && vk <= '9')) return ((char)vk).ToString();
            if (vk >= 0x60 && vk <= 0x69) return "숫자판 " + (vk - 0x60);
            if (vk >= 0x70 && vk <= 0x87) return "F" + (vk - 0x6F);
            return Names.TryGetValue(vk, out name) ? name : "키 " + vk;
        }

        /// <summary>The left and right modifier keys are one key each.</summary>
        public static int Plain(int vk) { return vk >= 0xA0 && vk <= 0xA5 ? 0x10 + (vk - 0xA0) / 2 : vk == 0x5C ? 0x5B : vk; }

        public static int ModifierOf(int vk) { int m = Array.IndexOf(ModifierKey, vk); return m < 0 ? 0 : Modifier[m]; }

        /// <summary>The shortcut that is these modifiers and nothing else.</summary>
        public static int Alone(int modifiers)
        {
            for (int i = 3; i >= 0; i--) if ((modifiers & Modifier[i]) != 0) return (modifiers & ~Modifier[i]) | ModifierKey[i];
            return 0;
        }

        /// <summary>Any key there is, and the mouse buttons other than left and right (a click must stay a click).</summary>
        public static bool Valid(int key)
        {
            int vk = key & 0xFFFF;
            return key > 0 && key >> 16 <= 15 && vk > 2 && vk < 255 && Plain(vk) == vk && (ModifierOf(vk) == 0 || Alone((key & ~0xFFFF) | ModifierOf(vk)) == key);
        }

        /// <summary>May every other program lose this key? Then Windows gives it to us alone. Not a key people type, edit or play
        /// with (it goes on doing its own job, we only listen), and not F12 (Windows keeps it for debuggers) or Alt+F4.</summary>
        public static bool Exclusive(int key)
        {
            int vk = key & 0xFFFF, mods = key >> 16;
            if (vk == 0x7B || (vk == 0x73 && (key & Alt) != 0)) return false;
            if (vk >= 0x70 && vk <= 0x87) return true;
            bool plain = (vk >= 'A' && vk <= 'Z') || (vk >= '0' && vk <= '9') || (vk >= 0x60 && vk <= 0x69) || (vk >= 0x21 && vk <= 0x24) || vk == 0x2D;
            return plain && (mods & (mods - 1)) != 0;
        }

        /// <summary>A mouse button, or modifiers alone (Ctrl and a click is not Ctrl alone): the mouse has to be listened to as well.</summary>
        public static bool NeedsMouse(int key) { int vk = key & 0xFFFF; return (vk >= 4 && vk <= 6) || ModifierOf(vk) != 0; }

        public static string Name(int key)
        {
            if (key == 0) return "없음";
            return string.Concat(Enumerable.Range(0, 4).Where(i => (key & Modifier[i]) != 0).Select(i => ModifierName[i] + " + ")) + KeyName(key & 0xFFFF);
        }
    }

    /// <summary>Follows what is held down and tells when a shortcut was pressed: a key together with the modifiers held, or
    /// modifiers alone, pressed and let go with nothing in between.</summary>
    class KeyTracker
    {
        readonly HashSet<int> down = new HashSet<int>();
        int held, recent;           // modifiers down now; all of this press, also those already let go
        bool alone;
        double last = double.NegativeInfinity, letGo = double.NegativeInfinity;

        public void Sync(Func<int, bool> isDown, int except = 0)
        {
            down.Clear();
            alone = false;
            for (int vk = 1; vk < 255; vk++) if (HotKey.Plain(vk) != except && isDown(vk)) down.Add(HotKey.Plain(vk));
            held = recent = down.Aggregate(0, (m, vk) => m | HotKey.ModifierOf(vk));
        }

        /// <summary>The wheel was turned: modifiers held meanwhile are not alone.</summary>
        public void Spoil() { alone = false; }

        /// <summary>The shortcut this event completes, or 0.</summary>
        public int Event(int vk, bool isDown, double now, Func<int, bool> state)
        {
            vk = HotKey.Plain(vk);
            // nothing is heard while a program with administrator rights has the focus: a release may have been missed
            if (now - last > 2.0) Sync(state, vk);
            last = now;
            int modifier = HotKey.ModifierOf(vk);
            if (isDown)
            {
                if (!down.Add(vk)) return 0;             // repeats while it is held
                alone = modifier != 0 && (held == 0 || alone);
                if (modifier == 0) return held | vk;
                recent = held == 0 ? modifier : recent | modifier;
                held |= modifier;
                return 0;
            }
            bool seen = down.Remove(vk);
            if (modifier == 0)
            {
                alone = false;
                // a key that another program took for itself: only its release arrives
                return seen ? 0 : (held != 0 || now - letGo < 0.5 ? recent : 0) | vk;
            }
            held &= ~modifier;
            letGo = now;
            if (!alone) return 0;
            alone = false;
            return HotKey.Alone(recent);
        }
    }

    class TargetCfg
    {
        public string Name;               // null for the default row
        public bool ActiveOn = true;
        public double ActiveThreshold = -30.0;
        public double ActiveRatio = 4.0;
        public int ActivePercent = 30;
        public int ActiveMinPercent = 0;  // size-proportional: never duck below this % (0 = no floor)
        public bool AgcOn = true;
        public double AgcTarget = -20.0;
        public int AgcReleaseMs = AppInfo.DefaultReleaseMs;   // normalize: time to raise a quieter app by about 4 dB
        public int AgcAttackMs = AppInfo.DefaultAttackMs;     // normalize: time to turn a louder app down by about 4 dB
        public bool InDuck = true, InAgc = true;   // which of the two lists show this app; the other one treats it like any unlisted app

        public TargetCfg Clone() { return (TargetCfg)MemberwiseClone(); }

        public Dictionary<string, object> ToJson()
        {
            var d = new Dictionary<string, object>();
            if (Name != null) d["name"] = Name;
            d["active_on"] = ActiveOn;
            d["active_threshold"] = ActiveThreshold;
            d["active_ratio"] = ActiveRatio;
            d["active_percent"] = ActivePercent;
            d["active_min_percent"] = ActiveMinPercent;
            d["agc_on"] = AgcOn;
            d["agc_target"] = AgcTarget;
            if (Name != null) d["agc_release_ms"] = AgcReleaseMs;      // the default row's is a setting of its own
            d["agc_attack_ms"] = AgcAttackMs;
            d["in_duck"] = InDuck;
            d["in_agc"] = InAgc;
            return d;
        }
    }

    class TriggerCfg
    {
        public string Name = "";
        public string Title = "";
        public double Threshold = AppInfo.DefaultTriggerThreshold;
        public bool On = true;            // only the microphone can be switched off

        public Dictionary<string, object> ToJson()
        {
            var d = new Dictionary<string, object>();
            d["name"] = Name;
            d["title"] = Title;
            d["threshold"] = Threshold;
            d["on"] = On;
            return d;
        }
    }

    class Settings
    {
        public string TriggerName = "", TriggerTitle = "";
        public bool StartupEnabled, BackgroundEnabled;
        public List<string> ExcludedProcessNames = new List<string>();
        public List<string> ProtectedAudioSessionIds = new List<string>();
        public List<TriggerCfg> TriggerApps = new List<TriggerCfg>();
        public int DuckFadeMs = 0, RestoreFadeMs = 500, ShortSoundIgnoreMs = 0, RestoreHoldMs = 0;
        public string RestoreMode = "original";
        public int RestoreVolume = 50;
        public string DuckAttackCurve = "fast", DuckReleaseCurve = "smooth";
        public int DuckTriggerBoostDb = 0;
        public bool AgcMasterBoost = false;
        public int AgcMasterBoostMaxDb = 20;
        public int DuckKneeDb = 6;
        public string MeasureMode = "lufs";
        public bool DarkMode = false;
        public bool SmoothVolume = true;
        public int LatencyMs = 0, LatencySamples = 0;
        // learned; entries are AudioEngine.FaderKey: "name.exe|folder", or the name alone (all of them up to 1.5.2)
        public List<string> PreFaderApps = new List<string>();   // apps whose sound is measured before their volume
        public List<string> FaderCheckedApps = new List<string>(); // apps checked by the volume wiggle and found to follow their volume
        public bool LoudnessCap = true;                           // ignore corrected readings louder than any app plays
        public bool AgcEnabled = false;
        public int AgcReleaseMs { get { return DefaultTarget.AgcReleaseMs; } set { DefaultTarget.AgcReleaseMs = value; } }   // of every app not listed
        public int AgcMinVolume = 5;
        public double AgcGateDb = -50.0;
        public bool ActiveEnabled = true;
        public string ActiveStyle = "duck";
        public List<TargetCfg> TargetApps = new List<TargetCfg>();
        public TargetCfg DefaultTarget = new TargetCfg();
        public int ActiveAttackMs = 30, ActiveReleaseMs = 500;
        public int[] HotKeys = new int[4];        // HotKey numbers, in the order of Config.HotKeyValues
    }

    static class Json
    {
        static JavaScriptSerializer Serializer()
        {
            return new JavaScriptSerializer { MaxJsonLength = int.MaxValue, RecursionLimit = 64 };
        }

        public static object Parse(string text)
        {
            try { return Serializer().DeserializeObject(text); }
            catch { return null; }
        }

        public static string Write(object value) { return Serializer().Serialize(value); }
    }

    static class Config
    {
        // keys the registry holds (same names as the Python build)
        public static readonly string[] Keys = {
            "trigger_name", "trigger_title", "startup_enabled", "background_enabled", "excluded_process_names",
            "protected_audio_session_ids", "trigger_apps", "duck_fade_ms", "restore_fade_ms", "short_sound_ignore_ms",
            "restore_hold_ms", "restore_mode", "restore_volume", "duck_attack_curve", "duck_release_curve",
            "duck_trigger_boost_db", "agc_master_boost", "agc_master_boost_max_db", "duck_knee_db", "measure_mode",
            "dark_mode", "smooth_volume", "latency_ms", "latency_samples", "agc_enabled", "agc_release", "agc_release_ms", "agc_min_volume",
            "agc_gate_db", "active_enabled", "active_style", "target_apps", "default_target",
            "active_attack_ms", "active_release_ms", "prefader_apps", "fader_checked_apps", "loudness_cap",
            "hotkey_power", "hotkey_duck", "hotkey_norm", "hotkey_pause" };
        static readonly string[] HotKeyValues = { "hotkey_power", "hotkey_duck", "hotkey_norm", "hotkey_pause" };    // on/off, each feature, break
        static readonly string[] LegacyKeys = { "duck_percent", "threshold_dbfs", "control_mode", "comp_source", "comp_apps",
            "comp_default_enabled", "comp_default_threshold", "comp_default_ratio", "comp_attack_ms", "comp_release_ms", "knee_db" };

        // ── loose value conversion (registry DWORD/SZ, JSON numbers) ──
        public static bool TryDouble(object v, out double d)
        {
            d = 0;
            if (v == null) return false;
            if (v is bool) { d = (bool)v ? 1 : 0; return true; }
            if (v is string) return double.TryParse(((string)v).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out d);
            if (v is IConvertible)
            {
                try { d = Convert.ToDouble(v, CultureInfo.InvariantCulture); return !double.IsNaN(d); }
                catch { return false; }
            }
            return false;
        }

        /// <summary>A number typed into a box. Where only negative values make sense (dB / LUFS levels, which are
        /// below 0 dBFS) a positive number means the negative one: "20" is −20.</summary>
        public static bool ParseTyped(string text, bool negativeOnly, CultureInfo culture, out double value)
        {
            if (!double.TryParse((text ?? "").Trim(), NumberStyles.Float, culture, out value) || double.IsNaN(value) || double.IsInfinity(value))
                return false;
            if (negativeOnly && value > 0) value = -value;
            return true;
        }

        public static double ClampD(object v, double lo, double hi, double? fallback = null)
        {
            double d;
            if (!TryDouble(v, out d)) return fallback ?? lo;
            return Math.Max(lo, Math.Min(hi, d));
        }

        public static int ClampI(object v, double lo, double hi, int? fallback = null)
        {
            double d;
            if (!TryDouble(v, out d)) return fallback ?? (int)lo;
            return (int)Math.Truncate(Math.Max(lo, Math.Min(hi, d)));
        }

        /// <summary>Python's bool(int(x)) for stored switches.</summary>
        static bool IntBool(object v, bool fallback)
        {
            if (v is bool) return (bool)v;
            double d;
            return TryDouble(v, out d) ? (int)d != 0 : fallback;
        }

        /// <summary>Python truthiness, for JSON fields.</summary>
        public static bool Truthy(object v)
        {
            if (v == null) return false;
            if (v is bool) return (bool)v;
            if (v is string) return ((string)v).Length > 0;
            double d;
            return TryDouble(v, out d) ? d != 0 : true;
        }

        static object Get(IDictionary<string, object> d, string key)
        {
            object v;
            return d != null && d.TryGetValue(key, out v) ? v : null;
        }

        static List<object> AsList(object v)
        {
            var list = new List<object>();
            if (v == null) return list;
            if (v is string) { if (((string)v).Length > 0) list.Add(v); return list; }
            if (v is IEnumerable) foreach (object o in (IEnumerable)v) list.Add(o);
            return list;
        }

        static List<Dictionary<string, object>> DictList(object v)
        {
            var output = new List<Dictionary<string, object>>();
            foreach (object raw in AsList(v))
            {
                object item = raw is string ? Json.Parse((string)raw) : raw;
                var d = item as Dictionary<string, object>;
                if (d != null && Truthy(Get(d, "name"))) output.Add(d);
            }
            return output;
        }

        static string Str(object v) { return v == null ? "" : Convert.ToString(v, CultureInfo.InvariantCulture); }

        public static TargetCfg SanitizeTarget(IDictionary<string, object> item, TargetCfg b = null)
        {
            b = b ?? new TargetCfg();
            var t = new TargetCfg();
            t.ActiveOn = item.ContainsKey("active_on") ? Truthy(item["active_on"]) : b.ActiveOn;
            t.ActiveThreshold = ClampD(item.ContainsKey("active_threshold") ? item["active_threshold"] : b.ActiveThreshold, -60, 0);
            t.ActiveRatio = ClampD(item.ContainsKey("active_ratio") ? item["active_ratio"] : b.ActiveRatio, 1, 20);
            t.ActivePercent = ClampI(item.ContainsKey("active_percent") ? item["active_percent"] : b.ActivePercent, 0, 100);
            t.ActiveMinPercent = ClampI(item.ContainsKey("active_min_percent") ? item["active_min_percent"] : b.ActiveMinPercent, 0, 100);
            t.AgcOn = item.ContainsKey("agc_on") ? Truthy(item["agc_on"]) : b.AgcOn;
            t.AgcTarget = ClampD(item.ContainsKey("agc_target") ? item["agc_target"] : b.AgcTarget, -60, 0);
            t.AgcReleaseMs = ClampI(item.ContainsKey("agc_release_ms") ? item["agc_release_ms"] : b.AgcReleaseMs, AppInfo.MinReleaseMs, AppInfo.MaxReleaseMs, b.AgcReleaseMs);
            t.AgcAttackMs = ClampI(item.ContainsKey("agc_attack_ms") ? item["agc_attack_ms"] : b.AgcAttackMs, AppInfo.MinReleaseMs, AppInfo.MaxReleaseMs, b.AgcAttackMs);
            t.InDuck = !item.ContainsKey("in_duck") || Truthy(item["in_duck"]);
            t.InAgc = !item.ContainsKey("in_agc") || Truthy(item["in_agc"]);
            t.Name = item.ContainsKey("name") ? Str(item["name"]) : null;
            return t;
        }

        /// <summary>Puts an app on one of the two lists, starting from the default row's values. False: already there.</summary>
        public static bool AddTarget(Settings s, string name, bool duck)
        {
            var t = s.TargetApps.FirstOrDefault(a => AppInfo.Fold(a.Name) == AppInfo.Fold(name));
            if (t != null && (duck ? t.InDuck : t.InAgc)) return false;
            var d = s.DefaultTarget;
            if (t == null)
            {
                s.TargetApps.Add(t = NewTarget(name, d));
                t.InDuck = t.InAgc = false;
            }
            if (duck)
            {
                t.InDuck = t.ActiveOn = true;
                t.ActiveThreshold = d.ActiveThreshold;
                t.ActiveRatio = d.ActiveRatio;
                t.ActivePercent = d.ActivePercent;
                t.ActiveMinPercent = d.ActiveMinPercent;
            }
            else
            {
                t.InAgc = t.AgcOn = true;
                t.AgcTarget = d.AgcTarget;
                t.AgcReleaseMs = d.AgcReleaseMs;
                t.AgcAttackMs = d.AgcAttackMs;
            }
            return true;
        }

        /// <summary>Takes an app off one list only; the default row applies to it there from now on.</summary>
        public static void RemoveTarget(Settings s, TargetCfg t, bool duck)
        {
            if (duck) t.InDuck = false; else t.InAgc = false;
            if (!t.InDuck && !t.InAgc) s.TargetApps.Remove(t);
        }

        public static TargetCfg NewTarget(string name, TargetCfg from)
        {
            var t = from.Clone();
            t.Name = name;
            return t;
        }

        /// <summary>Turn raw stored values (any version) into complete, valid settings.</summary>
        public static Settings Sanitize(Dictionary<string, object> values)
        {
            values = values ?? new Dictionary<string, object>();
            var s = new Settings();
            Func<string, object> V = k => Get(values, k);
            Func<string, bool> Has = k => values.ContainsKey(k);

            if (Has("restore_volume")) s.RestoreVolume = ClampI(V("restore_volume"), 0, 100, 50);
            if (Has("duck_fade_ms")) s.DuckFadeMs = ClampI(V("duck_fade_ms"), 0, 5000, 0);
            if (Has("restore_fade_ms")) s.RestoreFadeMs = ClampI(V("restore_fade_ms"), 0, 5000, 500);
            if (Has("short_sound_ignore_ms")) s.ShortSoundIgnoreMs = ClampI(V("short_sound_ignore_ms"), 0, 5000, 0);
            if (Has("restore_hold_ms")) s.RestoreHoldMs = ClampI(V("restore_hold_ms"), 0, 5000, 0);
            object knee = Has("duck_knee_db") ? V("duck_knee_db") : (Has("knee_db") ? V("knee_db") : null);  // 2.4 had one shared knee
            if (knee != null) s.DuckKneeDb = ClampI(knee, 0, 24, 6);
            s.MeasureMode = Str(V("measure_mode")) == "rms" ? "rms" : "lufs";
            if (Has("latency_ms")) s.LatencyMs = ClampI(V("latency_ms"), 0, 300, 0);
            if (Has("latency_samples")) s.LatencySamples = ClampI(V("latency_samples"), 0, 1000, 0);
            string ac = Str(V("duck_attack_curve")), rc = Str(V("duck_release_curve"));
            if (AppInfo.Curves.Contains(ac)) s.DuckAttackCurve = ac;
            if (AppInfo.Curves.Contains(rc)) s.DuckReleaseCurve = rc;
            if (Has("duck_trigger_boost_db")) s.DuckTriggerBoostDb = ClampI(V("duck_trigger_boost_db"), 0, 12, 0);
            if (Has("agc_master_boost_max_db")) s.AgcMasterBoostMaxDb = ClampI(V("agc_master_boost_max_db"), 0, 40, 20);
            if (Has("agc_release_ms")) s.AgcReleaseMs = ClampI(V("agc_release_ms"), AppInfo.MinReleaseMs, AppInfo.MaxReleaseMs, AppInfo.DefaultReleaseMs);
            // up to 1.3.3: Windows' scale 2 (375 ms) … 7 (12000 ms), each step twice as long
            else if (Has("agc_release")) s.AgcReleaseMs = 375 << (ClampI(V("agc_release"), 2, 7, 4) - 2);
            if (Has("agc_min_volume")) s.AgcMinVolume = ClampI(V("agc_min_volume"), 0, 100, 5);
            if (Has("agc_gate_db")) s.AgcGateDb = ClampD(V("agc_gate_db"), -60, -20, -50.0);
            if (Has("active_attack_ms")) s.ActiveAttackMs = ClampI(V("active_attack_ms"), 0, 2000, 30);
            if (Has("active_release_ms")) s.ActiveReleaseMs = ClampI(V("active_release_ms"), 0, 5000, 500);
            s.StartupEnabled = IntBool(V("startup_enabled"), false);
            s.BackgroundEnabled = IntBool(V("background_enabled"), false);
            s.ActiveEnabled = IntBool(V("active_enabled"), true);
            s.AgcEnabled = IntBool(V("agc_enabled"), false);
            s.DarkMode = IntBool(V("dark_mode"), false);
            s.SmoothVolume = IntBool(V("smooth_volume"), true);
            s.LoudnessCap = IntBool(V("loudness_cap"), true);
            s.AgcMasterBoost = IntBool(V("agc_master_boost"), false);
            s.RestoreMode = Str(V("restore_mode")) == "fixed" ? "fixed" : "original";
            // only a first start gets the size-proportional default: settings saved without a style meant volume %
            s.ActiveStyle = values.Count == 0 || Str(V("active_style")) == "comp" ? "comp" : "duck";
            s.TriggerName = Str(V("trigger_name"));
            s.TriggerTitle = Str(V("trigger_title"));
            s.ExcludedProcessNames = AsList(V("excluded_process_names")).Select(Str).Where(n => n.Length > 0)
                .Distinct().OrderBy(n => n.ToLowerInvariant(), StringComparer.Ordinal).ToList();
            s.ProtectedAudioSessionIds = AsList(V("protected_audio_session_ids")).Select(Str).Where(n => n.Length > 0)
                .Distinct().OrderBy(n => n, StringComparer.Ordinal).ToList();
            s.PreFaderApps = AsList(V("prefader_apps")).Select(Str).Where(n => n.Length > 0).Select(AppInfo.Fold).Distinct().ToList();
            s.FaderCheckedApps = AsList(V("fader_checked_apps")).Select(Str).Where(n => n.Length > 0).Select(AppInfo.Fold).Distinct().ToList();
            s.PreFaderApps.RemoveAll(s.FaderCheckedApps.Contains);   // in both: wrongly flagged after the wiggle passed (≤ 1.2.1)
            for (int i = 0; i < HotKeyValues.Length; i++)
            {
                int key = ClampI(V(HotKeyValues[i]), 0, int.MaxValue, 0);
                if (HotKey.Valid(key)) s.HotKeys[i] = key;
            }

            var triggers = new List<TriggerCfg>();
            var rawThresholds = new List<object>();
            foreach (var d in DictList(V("trigger_apps")))
            {
                triggers.Add(new TriggerCfg { Name = Str(d["name"]), Title = Str(Get(d, "title")), On = !d.ContainsKey("on") || Truthy(d["on"]) });
                rawThresholds.Add(Get(d, "threshold"));
            }
            // only settings from before the list existed: an empty saved list means the user removed them all
            if (triggers.Count == 0 && !Has("trigger_apps") && s.TriggerName.Length > 0)
            {
                triggers.Add(new TriggerCfg { Name = s.TriggerName, Title = s.TriggerTitle });
                rawThresholds.Add(null);
            }

            object dt = V("default_target");
            if (dt is string) dt = Json.Parse((string)dt);
            var defaultTarget = dt as Dictionary<string, object> ?? new Dictionary<string, object>();

            List<Dictionary<string, object>> targets;
            TargetCfg defaultBase;
            if (Has("target_apps"))
            {
                targets = DictList(V("target_apps"));
                defaultBase = new TargetCfg();
            }
            else
            {
                MigrateLegacy(values, s, out targets, out defaultTarget, out defaultBase);
            }
            int release = s.AgcReleaseMs;
            s.DefaultTarget = SanitizeTarget(defaultTarget, defaultBase);
            s.DefaultTarget.Name = null;
            s.AgcReleaseMs = release;
            // 5.0 replaced auto level (off for unlisted apps by default) with one-switch normalize, which covers every
            // app: settings from before (no release time saved yet) start with it on for the default row
            if (!Has("agc_release") && !Has("agc_release_ms")) s.DefaultTarget.AgcOn = true;
            var seen = new HashSet<string>();
            foreach (var item in targets)
            {
                string key = AppInfo.Fold(Str(item["name"]));
                if (!seen.Add(key)) continue;
                var t = SanitizeTarget(item, new TargetCfg { AgcReleaseMs = release });     // up to 1.5.2 one speed for every app
                if (t.InDuck || t.InAgc) s.TargetApps.Add(t);
            }
            // Before 2.4 the ducking threshold lived on the target rows and measured the trigger app.
            double fallback = s.DefaultTarget.ActiveThreshold;
            for (int i = 0; i < triggers.Count; i++)
                triggers[i].Threshold = ClampD(rawThresholds[i] ?? fallback, -60, 0, AppInfo.DefaultTriggerThreshold);
            s.TriggerApps = triggers;
            return s;
        }

        /// <summary>Convert 1.15 (duck) and 2.0 (compressor mode) settings into the layered model.</summary>
        static void MigrateLegacy(Dictionary<string, object> values, Settings s, out List<Dictionary<string, object>> targets,
                                  out Dictionary<string, object> defaultTarget, out TargetCfg defaultBase)
        {
            int duckPercent = ClampI(Get(values, "duck_percent") ?? 30, 0, 100, 30);
            double threshold = ClampD(Get(values, "threshold_dbfs") ?? -30.0, -60, 0, -30.0);
            var def = new TargetCfg { ActivePercent = duckPercent, ActiveThreshold = threshold };
            defaultTarget = def.ToJson();
            targets = new List<Dictionary<string, object>>();
            if (Str(Get(values, "control_mode")) == "compressor")
            {
                bool byTrigger = Str(Get(values, "comp_source") ?? "self") == "trigger";
                double dThr = ClampD(Get(values, "comp_default_threshold") ?? -20.0, -60, 0, -20.0);
                double dRatio = ClampD(Get(values, "comp_default_ratio") ?? 4.0, 1, 20, 4.0);
                bool dOn = IntBool(Get(values, "comp_default_enabled") ?? 0, false);
                foreach (var item in DictList(Get(values, "comp_apps")))
                {
                    var t = new TargetCfg { Name = Str(item["name"]) };
                    if (byTrigger)
                    {
                        t.ActiveOn = item.ContainsKey("enabled") ? Truthy(item["enabled"]) : true;
                        t.ActiveThreshold = ClampD(Get(item, "threshold") ?? -20, -60, 0, -20.0);
                        t.ActiveRatio = ClampD(Get(item, "ratio") ?? 4, 1, 20, 4.0);
                    }
                    else
                    {
                        t.ActiveThreshold = threshold;
                        t.ActivePercent = duckPercent;
                    }
                    targets.Add(t.ToJson());
                }
                if (byTrigger)
                {
                    s.ActiveStyle = "comp";
                    s.ActiveEnabled = true;
                    def.ActiveOn = dOn;
                    def.ActiveThreshold = dThr;
                    def.ActiveRatio = dRatio;
                    defaultTarget = def.ToJson();
                    if (Get(values, "comp_attack_ms") != null) s.ActiveAttackMs = ClampI(values["comp_attack_ms"], 1, 2000, 30);
                    if (Get(values, "comp_release_ms") != null) s.ActiveReleaseMs = ClampI(values["comp_release_ms"], 10, 5000, 500);
                }
                else
                {
                    s.ActiveEnabled = Get(values, "trigger_apps") != null || Str(Get(values, "trigger_name")).Length > 0;
                }
            }
            defaultBase = new TargetCfg();
        }

        // ── registry storage ──
        public static Dictionary<string, object> ReadRaw(string regPath = null)
        {
            using (var key = Registry.CurrentUser.OpenSubKey(regPath ?? AppInfo.RegPath))
            {
                if (key == null) return null;
                var values = new Dictionary<string, object>();
                foreach (string name in Keys.Concat(LegacyKeys))
                {
                    object v = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                    if (v != null) values[name] = v;
                }
                return values;
            }
        }

        public static Settings Load(string regPath = null)
        {
            Dictionary<string, object> values = null;
            try { values = ReadRaw(regPath); } catch { }
            bool hasKey = values != null;
            values = values ?? new Dictionary<string, object>();
            Settings s = Sanitize(values);
            if (values.Count > 0 && (!values.ContainsKey("target_apps") || !hasKey))
            {
                try { Write(s, regPath); } catch { }
            }
            return s;
        }

        static string Py(double v)
        {
            // like Python's str(float): always a decimal point
            string t = v.ToString("R", CultureInfo.InvariantCulture);
            return t.Contains(".") || t.Contains("E") ? t : t + ".0";
        }

        public static void Write(Settings s, string regPath = null)
        {
            using (var key = Registry.CurrentUser.CreateSubKey(regPath ?? AppInfo.RegPath))
            {
                Action<string, bool> B = (n, v) => key.SetValue(n, v ? 1 : 0, RegistryValueKind.DWord);
                Action<string, int> I = (n, v) => key.SetValue(n, Math.Max(0, v), RegistryValueKind.DWord);
                Action<string, string> S = (n, v) => key.SetValue(n, v ?? "", RegistryValueKind.String);
                S("trigger_name", s.TriggerName);
                S("trigger_title", s.TriggerTitle);
                B("startup_enabled", s.StartupEnabled);
                B("background_enabled", s.BackgroundEnabled);
                key.SetValue("excluded_process_names", s.ExcludedProcessNames.ToArray(), RegistryValueKind.MultiString);
                key.SetValue("protected_audio_session_ids", s.ProtectedAudioSessionIds.ToArray(), RegistryValueKind.MultiString);
                key.SetValue("prefader_apps", s.PreFaderApps.ToArray(), RegistryValueKind.MultiString);
                key.SetValue("fader_checked_apps", s.FaderCheckedApps.ToArray(), RegistryValueKind.MultiString);
                key.SetValue("trigger_apps", s.TriggerApps.Select(t => Json.Write(t.ToJson())).ToArray(), RegistryValueKind.MultiString);
                I("duck_fade_ms", s.DuckFadeMs);
                I("restore_fade_ms", s.RestoreFadeMs);
                I("short_sound_ignore_ms", s.ShortSoundIgnoreMs);
                I("restore_hold_ms", s.RestoreHoldMs);
                S("restore_mode", s.RestoreMode);
                I("restore_volume", s.RestoreVolume);
                S("duck_attack_curve", s.DuckAttackCurve);
                S("duck_release_curve", s.DuckReleaseCurve);
                I("duck_trigger_boost_db", s.DuckTriggerBoostDb);
                B("agc_master_boost", s.AgcMasterBoost);
                I("agc_master_boost_max_db", s.AgcMasterBoostMaxDb);
                I("duck_knee_db", s.DuckKneeDb);
                S("measure_mode", s.MeasureMode);
                B("dark_mode", s.DarkMode);
                B("smooth_volume", s.SmoothVolume);
                B("loudness_cap", s.LoudnessCap);
                I("latency_ms", s.LatencyMs);
                I("latency_samples", s.LatencySamples);
                B("agc_enabled", s.AgcEnabled);
                I("agc_release_ms", s.AgcReleaseMs);     // (agc_release is left as it was, for an older build)
                I("agc_min_volume", s.AgcMinVolume);
                S("agc_gate_db", Py(s.AgcGateDb));
                B("active_enabled", s.ActiveEnabled);
                S("active_style", s.ActiveStyle);
                key.SetValue("target_apps", s.TargetApps.Select(t => Json.Write(t.ToJson())).ToArray(), RegistryValueKind.MultiString);
                var def = s.DefaultTarget.Clone();
                def.Name = null;
                S("default_target", Json.Write(def.ToJson()));
                I("active_attack_ms", s.ActiveAttackMs);
                I("active_release_ms", s.ActiveReleaseMs);
                for (int i = 0; i < HotKeyValues.Length; i++) I(HotKeyValues[i], s.HotKeys[i]);
            }
        }

        public static List<Dictionary<string, object>> LoadJournal(string regPath = null)
        {
            var output = new List<Dictionary<string, object>>();
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(regPath ?? AppInfo.RegPath))
                {
                    if (key == null) return output;
                    var raw = key.GetValue("recovery_journal") as string;
                    if (raw == null) return output;
                    var list = Json.Parse(raw) as object[];
                    if (list == null) return output;
                    foreach (object o in list)
                    {
                        var d = o as Dictionary<string, object>;
                        if (d != null) output.Add(d);
                    }
                }
            }
            catch { }
            return output;
        }

        public static void WriteJournal(List<Dictionary<string, object>> journal, string regPath = null)
        {
            try
            {
                using (var key = Registry.CurrentUser.CreateSubKey(regPath ?? AppInfo.RegPath))
                    key.SetValue("recovery_journal", Json.Write(journal), RegistryValueKind.String);
            }
            catch { }
        }
    }
}
