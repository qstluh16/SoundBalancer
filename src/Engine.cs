// The audio engine: measures apps, decides how much to duck/level them, sets volumes.
// No UI code lives here. The window (MainForm) owns an AudioEngine subclass that supplies the hooks
// (SetStatus, RequestSave, Schedule/Cancel). Tests drive the engine directly with fake sessions and meters.
// Internally the ducking layer is called "active" and normalize "agc" (same names as the Python build, where it was
// called auto level).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace SoundBalancer
{
    class AppState
    {
        public string Name;
        public string FaderKey;                                       // what this app's verdict is remembered under
        public double ActiveGr, Gr, Input = AppInfo.MeterFloorDb;
        public Ring History = new Ring(80), Trace = new Ring(40), Recent = new Ring(16);
        public double DuckFactor = 1, FadeFrom = 1, FadeTo = 1, FadeStart, FadeDur, HeldGr;
        public string FadeCurve = "linear";
        public double AgcGain, Headroom, AgcFloor = -AppInfo.MaxGrDb, AgcCeiling;
        public double? AgcLevel, LatEvent;                            // AgcLevel: normalize's loudness estimate (as at 100 %)
        public double NormEnergy;                                     // the same estimate as energy (0: nothing heard yet)
        public bool HeadroomKnown, OnMaster;
        public double LatCooldown;
        public double CompLevel = AppInfo.MeterFloorDb, CompOver;   // size-proportional: level judged and how far over
        public double LastSeen;
        public double SteadyLevel = AppInfo.MeterFloorDb;            // last level read while our gain was steady
        public double DuckedAt = -1e9;                                // last time this app was ducked (normalize waits)
        public int FaderVotes;                                        // impossible loud readings in a row
        public double FaderCheckAt;
        public double ProbeDb;                                        // our wiggle dip in force now (0 or −ProbeDipDb)
        public double ProbePairAt = -1, ProbeBaseLo, ProbeBaseHi;     // current pair of wiggle steps (−1: none)
        public bool ProbeDipFirst, ProbeDone;
        public List<TimedValue> ProbeReadings = new List<TimedValue>();   // readings with our other moves taken off
        public Ring ProbeBase = new Ring(40);                         // our gain without the wiggle, for that
        public List<double> ProbeDiffs = new List<double>();

        /// <summary>Is it measured before or after its volume? Ask again from the start.</summary>
        public void ResetProbe()
        {
            ProbeDone = false;
            ProbeDiffs.Clear();
            ProbeReadings.Clear();
            ProbePairAt = -1;
            ProbeDb = 0.0;
            FaderVotes = 0;
        }
    }

    /// <summary>One stretch of talking that turned apps down, for "왜 줄었나요?".</summary>
    class DuckRecord
    {
        public DateTime At;
        public double Start, End;                                      // engine clock
        public readonly List<string> By = new List<string>();          // the trigger apps that were heard
        public readonly Dictionary<string, double> Most = new Dictionary<string, double>();     // per app: the most it was reduced (dB)
    }

    class OriginalVolume
    {
        public IVolume Vol;
        public double Base;
        public bool Muted;         // the user pulled the slider to 0: leave it there (Base keeps the volume from before)
        public double Volume { get { return Muted ? 0.0 : Base; } }     // what to put back
        // The volumes we set in the last 6 to 12 s: Windows stores one of them, late, and opens the app with it next time.
        double lo = 1, hi = 0, oldLo = 1, oldHi = 0, since = double.NegativeInfinity;
        public double Low { get { return Math.Min(lo, oldLo); } }
        public double High { get { return Math.Max(hi, oldHi); } }
        public void Note(double volume, double now)
        {
            if (now - since > 6.0) { oldLo = lo; oldHi = hi; lo = 1; hi = 0; since = now; }
            lo = Math.Min(lo, volume);
            hi = Math.Max(hi, volume);
        }
        public string Name, Persistent;
        public int Pid;
    }

    class Settled { public double Volume, Low, High, Until; }

    class Ramp
    {
        public IVolume Vol;
        public double Start, Target, T0, Dur, Written;
        public bool Restore;
    }

    class TriggerTarget
    {
        public TriggerCfg Cfg;
        public int Pid;            // 0 for the microphone
        public ILevelSource Cap;
        public TriggerTarget(TriggerCfg cfg, int pid, ILevelSource cap) { Cfg = cfg; Pid = pid; Cap = cap; }
    }

    class CfgEntry
    {
        public TargetCfg Duck, Norm;      // the row each feature takes its values from (null: feature not allowed)
        public bool Active, Agc;
    }

    class AudioEngine
    {
        public const int TickMs = 50;
        const double ScanS = 0.3;            // look for new audio sessions this often
        const double RampS = 0.045;          // smooth mode: glide to each tick's volume over this time
        const double MaxRampS = 0.15;        // the longest glide (a big cut)
        const int RampStepMs = 10;
        const double DefaultLatencyS = 0.07;
        const double RecheckS = 0.25;        // unchanged adjusted sessions: re-read the mixer this often
        const double AppsRefreshS = 10.0, AppsRetryS = 3.0, FamilyRefreshS = 10.0;
        const double PendingKeepS = 365 * 24 * 3600.0;     // an app opened once in a while must come back too
        const int PendingMost = 200;
        const double StoreS = 15.0;          // Windows stores a volume 3-5 s late: until then an app's next stream opens at the old one
        // normalize (Microsoft describes Windows' loudness equalization as "fast attack, slow decay"):
        const double NormAttackTauS = 0.3;   // the loudness estimate follows a louder stretch this quickly
        const double NormDownRate = 20.0;    // dB/s turning a louder app down
        const double NormOffRate = 3.0;      // dB/s back to the user's own volume when switched off
        /// <summary>dB/s: the fastest a quieter app is raised back up.</summary>
        public static double NormUpRate(int releaseMs) { return 7.5 / NormDecayS(releaseMs); }
        /// <summary>How quickly (time constant, s) the loudness estimate lets go of a louder stretch.</summary>
        public static double NormDecayS(int releaseMs) { return Math.Max(1, Math.Min(AppInfo.MaxReleaseMs, releaseMs)) / 1000.0; }   // 0 = at once (1 ms, never divided by zero)

        public Settings S;
        public string RegPath;
        public bool Running;
        protected ISessionScanner scanner;
        public List<WindowApp> Apps = new List<WindowApp>();
        public Dictionary<string, string> AudioSessionNames = new Dictionary<string, string>();
        public Dictionary<int, ILevelSource> Captures = new Dictionary<int, ILevelSource>();
        public CaptureMeter MicCapture;
        public List<TriggerTarget> TriggerTargets = new List<TriggerTarget>();
        List<KeyValuePair<TriggerCfg, int>> triggerDesired = new List<KeyValuePair<TriggerCfg, int>>();
        string triggerKey;
        double appsAt = -1e9;
        public HashSet<int> ProtectedPids = new HashSet<int>();
        // per trigger process: its own family, and other apps that were started by it
        readonly Dictionary<int, HashSet<int>> families = new Dictionary<int, HashSet<int>>(), strangers = new Dictionary<int, HashSet<int>>();
        string familyKey;
        double familyAt = -1e9;
        public Dictionary<int, KeyValuePair<string, ILevelSource>> SelfCaptures = new Dictionary<int, KeyValuePair<string, ILevelSource>>();
        public Dictionary<int, double> CaptureFailUntil = new Dictionary<int, double>();
        public Dictionary<string, AppState> State = new Dictionary<string, AppState>();
        bool gateLatched;
        double? gateAboveSince, gateBelowSince;
        public double GateLevel = AppInfo.MeterFloorDb;
        public string GateBy;        // the trigger that is above its threshold (the loudest one)
        public int Ducked;           // apps with sound sessions that are reduced now
        public bool GateOn;          // ducking is on this tick (trigger above its threshold, or the return delay)
        public const double DuckLogGapS = 10.0;      // talk that goes on within this time is one record
        public readonly List<DuckRecord> DuckLog = new List<DuckRecord>();       // the last 100, only in memory
        public double TriggerLevel = AppInfo.MeterFloorDb;
        public Dictionary<string, double> TriggerReadings = new Dictionary<string, double>();
        public double TriggerBoost, MasterBoost;
        readonly Dictionary<string, Ring> boostGiven = new Dictionary<string, Ring>();   // per trigger app: the gain really applied (100 % is the end)
        public IMasterVolume Master;
        public double? MasterBaseDb, MasterLastDb;
        double masterRetryAt = -1e9, mastersAt = -1e9;
        string masterFail;
        public List<SessionEntry> SessionCache = new List<SessionEntry>();
        readonly Dictionary<string, Settled> settled = new Dictionary<string, Settled>();     // by persistent id
        public Dictionary<string, OriginalVolume> OriginalVolumes = new Dictionary<string, OriginalVolume>();
        Dictionary<string, double> lastSet = new Dictionary<string, double>();
        Dictionary<string, double> lastFactor = new Dictionary<string, double>();
        Dictionary<string, double> lastCheck = new Dictionary<string, double>();
        Dictionary<string, KeyValuePair<double, double>> baseCache = new Dictionary<string, KeyValuePair<double, double>>();
        HashSet<string> activeTouched = new HashSet<string>();
        public Dictionary<string, Ramp> Ramps = new Dictionary<string, Ramp>();
        object rampJob;
        List<Dictionary<string, object>> recoveryJournal;
        public List<Dictionary<string, object>> PendingRestore = new List<Dictionary<string, object>>();
        readonly HashSet<string> loggedSessions = new HashSet<string>();
        readonly Queue<string> loggedOrder = new Queue<string>();
        public readonly List<string> DiagnosticLines = new List<string>();
        public double NextScan;
        public double OwnGainDb;
        bool ownMuted, ownMuteFlag;
        /// <summary>This program is muted in the volume mixer and hears nothing because of it.</summary>
        public bool OwnMuted { get; private set; }
        readonly Dictionary<string, double> unheard = new Dictionary<string, double>();   // apps whose sound could not be opened, until when that counts
        public bool Unheard(string ncf) { double until; return OwnMuted || (unheard.TryGetValue(ncf, out until) && Now() < until); }
        const double IdleKeepS = 10.0;       // keep listening to an app this long after its last stream stopped
        bool lookIdle;
        const double ForgetAppS = 60.0;      // an app gone this long is forgotten (a quick restart keeps its state)
        public double MeterWindowS = LoudnessCapture.MeterWindowS;
        public double? FixedLatencyS;
        public LatencyEstimator Latency;

        // ── hooks ──
        public virtual double Now() { return Clock.Now; }
        public virtual void SetStatus(string text) { }
        public virtual void RequestSave() { }
        protected virtual object Schedule(int ms, Action action) { return null; }
        /// <summary>Windows timers tick every 15.6 ms by default, so a glide came out in 2–3 big steps; the window asks
        /// for 1 ms timing while a glide runs (only then: it costs power).</summary>
        protected virtual void FineTimer(bool on) { }
        protected virtual void Cancel(object job) { }

        public void InitEngine(Settings settings, string regPath = null)
        {
            S = settings;
            RegPath = regPath;
            recoveryJournal = Config.LoadJournal(regPath);
            bool learned = S.LatencySamples > 0;
            Latency = new LatencyEstimator(MeterWindowS, learned ? S.LatencyMs / 1000.0 : DefaultLatency(), S.LatencySamples);
        }

        // ── lifecycle ──
        public void Begin()
        {
            State.Clear();
            Ducked = 0;
            ResetGate();
            NextScan = 0.0;
            triggerKey = null;
            loggedSessions.Clear();
            loggedOrder.Clear();
            Running = true;
        }

        public void End()
        {
            Running = false;
            StopAllCaptures();
            FinishRestore();
            State.Clear();
        }

        public virtual ISessionScanner GetScanner()
        {
            if (scanner == null) scanner = new SessionScanner();
            return scanner;
        }

        public void ReleaseScanner()
        {
            var real = scanner as SessionScanner;
            if (real != null) real.Close();
            scanner = null;
        }

        public bool AnyFeatureOn() { return S.ActiveEnabled || S.AgcEnabled; }

        /// <summary>Of a difference between two levels: LUFS counts it in LU (as large as a dB).</summary>
        public string ChangeUnit() { return S.MeasureMode == "lufs" ? "LU" : "dB"; }
        public string LevelUnit() { return S.MeasureMode == "lufs" ? "LUFS" : "dB"; }

        // ── latency ──
        public double DefaultLatency() { return DefaultLatencyS + (S.SmoothVolume ? RampS / 2 : 0.0); }

        public double LatencyS()
        {
            if (FixedLatencyS.HasValue) return FixedLatencyS.Value;
            return Latency.Learned > 0 ? Latency.LatencyS : DefaultLatency();
        }

        void LearnLatency(double lagS)
        {
            double value = Latency.Add(lagS);
            int ms = (int)Math.Round(value * 1000, MidpointRounding.ToEven);
            WriteDiagnostic("LATENCY", string.Format("measured {0:F0} ms -> using {1} ms ({2} samples)", lagS * 1000, ms, Latency.Learned));
            if (Math.Abs(ms - S.LatencyMs) >= 5 || S.LatencySamples == 0)
            {
                S.LatencyMs = ms;
                S.LatencySamples = Math.Min(1000, Latency.Learned);
                RequestSave();
            }
        }

        public void ResetLatency()
        {
            S.LatencyMs = 0;
            S.LatencySamples = 0;
            Latency = new LatencyEstimator(MeterWindowS, DefaultLatency(), 0);
        }

        // ── recovery journal ──
        public int JournalWrites;

        public void SaveRecoveryJournal()
        {
            JournalWrites++;
            double now = Clock.UnixNow;
            var items = new List<Dictionary<string, object>>();
            foreach (var kv in OriginalVolumes)
            {
                items.Add(new Dictionary<string, object> {
                    { "instance_id", kv.Key }, { "process_name", kv.Value.Name }, { "persistent_id", kv.Value.Persistent },
                    { "volume", kv.Value.Volume }, { "saved_at", now } });
            }
            masterKept = MasterLastDb.HasValue ? MasterBaseDb : null;
            if (Master != null && MasterLastDb.HasValue && MasterBaseDb.HasValue)
                items.Add(new Dictionary<string, object> { { "master_device", Master.DeviceId }, { "master_db", MasterBaseDb.Value }, { "saved_at", now } });
            items.AddRange(PendingRestore);
            Config.WriteJournal(items, RegPath);
        }

        static string JStr(Dictionary<string, object> d, string k)
        {
            object v;
            return d.TryGetValue(k, out v) && v != null ? Convert.ToString(v, CultureInfo.InvariantCulture) : "";
        }

        static double JNum(Dictionary<string, object> d, string k, double fallback)
        {
            object v;
            double x;
            return d.TryGetValue(k, out v) && Config.TryDouble(v, out x) ? x : fallback;
        }

        int MatchJournal(List<Dictionary<string, object>> items, SessionEntry sess)
        {
            for (int i = 0; i < items.Count; i++)
            {
                var item = items[i];
                if (AppInfo.Fold(JStr(item, "process_name")) == sess.Ncf &&
                    (JStr(item, "instance_id") == sess.Sid || JStr(item, "persistent_id") == sess.Persistent))
                    return i;
            }
            return -1;
        }

        /// <summary>Put back volumes a previous run (or a vanished device) left lowered. Returns how many.</summary>
        public int RecoverInterruptedVolumes()
        {
            double now = Clock.UnixNow;
            double cutoff = now - PendingKeepS;
            var remaining = recoveryJournal.Where(i => JNum(i, "saved_at", now) >= cutoff).ToList();
            // a raised master whose device is not here (or audio not ready yet) stays pending until it is
            PendingRestore.AddRange(remaining.Where(i => i.ContainsKey("master_db")));
            remaining.RemoveAll(i => i.ContainsKey("master_db"));
            RestoreMasters();
            if (remaining.Count == 0)
            {
                if (recoveryJournal.Count > 0) SaveRecoveryJournal();
                recoveryJournal = new List<Dictionary<string, object>>();
                return 0;
            }
            List<SessionEntry> sessions;
            try { sessions = GetScanner().Scan(); }
            catch { sessions = new List<SessionEntry>(); }     // audio not ready: keep them all for later
            int recovered = 0;
            SessionCache = sessions;        // seen: the first scan must not take them for streams that just opened
            foreach (var sess in sessions)
            {
                int index = MatchJournal(remaining, sess);
                if (index < 0)
                {
                    var was = JustPutBack(sess, new SessionEntry[0]);
                    try { if (was != null && PutBack(sess, was)) recovered++; } catch { }
                    continue;
                }
                var item = remaining[index];
                remaining.RemoveAt(index);
                try
                {
                    if (PutBack(sess, FromJournal(item))) recovered++;
                }
                catch { remaining.Add(item); }
            }
            recoveryJournal = new List<Dictionary<string, object>>();
            foreach (var item in remaining)
            {
                var copy = new Dictionary<string, object>(item);
                if (!copy.ContainsKey("saved_at")) copy["saved_at"] = now;
                PendingRestore.Add(copy);
            }
            SaveRecoveryJournal();
            return recovered;
        }

        // ── captures ──
        public virtual ILevelSource MakeCapture(int pid)
        {
            var capture = new LoudnessCapture(pid, S.MeasureMode);
            capture.Begin();       // no waiting: a slow start froze the window and every volume for up to 3 s per app
            return capture;
        }

        /// <summary>One capture stopped. If it never got going, wait before trying again and say so in the window.</summary>
        void CaptureEnded(int pid, string ncf, ILevelSource source, double now)
        {
            var capture = source as LoudnessCapture;
            if (capture == null || capture.Started) return;
            CaptureFailed(pid, ncf, capture.Error, now);
        }

        void CaptureFailed(int pid, string ncf, string why, double now)
        {
            CaptureFailUntil[pid] = now + 5.0;
            unheard[ncf] = now + 12.0;                // past the next try
            WriteDiagnostic("CAPTURE_FAIL", "pid=" + pid + " app='" + ncf + "' " + why);
        }

        void CaptureWorks(string ncf, ILevelSource source)
        {
            var capture = source as LoudnessCapture;
            if (unheard.Count > 0 && capture != null && capture.Started) unheard.Remove(ncf);
        }

        /// <summary>A capture's level, corrected for our own mixer volume (process-loopback captures run inside
        /// this program's own audio session, so our slider scales every reading). The microphone is not affected.</summary>
        public double ReadLevel(ILevelSource capture)
        {
            double level = capture.LevelDb;
            if (double.IsNaN(level)) return AppInfo.MeterFloorDb;       // a broken buffer is not a sound
            if (level <= AppInfo.MeterFloorDb + 0.5 || !capture.IsProcess || OwnGainDb > -0.05) return level;
            return Math.Min(12.0, level - OwnGainDb);
        }

        /// <summary>An app's own level, below the −60 floor where the capture can (DeepFloorDb = silence).</summary>
        double ReadOwnLevel(ILevelSource capture)
        {
            var deep = capture as IDeepLevel;
            if (deep == null)
            {
                double l = ReadLevel(capture);
                return l <= AppInfo.MeterFloorDb + 0.5 ? KWeightedMeter.DeepFloorDb : l;
            }
            double level = deep.DeepLevelDb;
            if (double.IsNaN(level)) return KWeightedMeter.DeepFloorDb;
            if (level <= KWeightedMeter.DeepFloorDb + 0.5 || !capture.IsProcess || OwnGainDb > -0.05) return level;
            return Math.Min(12.0, level - OwnGainDb);
        }

        public void StopAllCaptures()
        {
            foreach (var c in Captures.Values) { try { c.Stop(); } catch { } }
            foreach (var c in SelfCaptures.Values) { try { c.Value.Stop(); } catch { } }
            if (MicCapture != null) { try { MicCapture.Stop(); } catch { } MicCapture = null; }
            Captures.Clear();
            SelfCaptures.Clear();
            CaptureFailUntil.Clear();
            unheard.Clear();
            TriggerTargets = new List<TriggerTarget>();
            triggerDesired = new List<KeyValuePair<TriggerCfg, int>>();
            ProtectedPids = new HashSet<int>();
            familyKey = null;
        }

        void StopTriggerCaptures()
        {
            foreach (var c in Captures.Values) { try { c.Stop(); } catch { } }
            if (MicCapture != null) { try { MicCapture.Stop(); } catch { } MicCapture = null; }
            Captures.Clear();
            TriggerTargets = new List<TriggerTarget>();
            triggerDesired = new List<KeyValuePair<TriggerCfg, int>>();
            ProtectedPids = new HashSet<int>();
            familyKey = null;
        }

        /// <summary>Windows (for the trigger app list) and audio session names (for the target list).</summary>
        public void RefreshAppLists()
        {
            Apps = Processes.WindowedApps();
            appsAt = Now();
            List<SessionEntry> sessions;
            if (!Running)
            {
                try { sessions = GetScanner().Scan(); }
                catch { sessions = new List<SessionEntry>(); }
            }
            else sessions = SessionCache;
            AudioSessionNames = new Dictionary<string, string>();
            foreach (var s in sessions) AudioSessionNames[s.Ncf] = s.Name;
        }

        List<KeyValuePair<TriggerCfg, int>> DesiredTriggers(double now)
        {
            var triggers = S.TriggerApps.Where(c => c.On && c.Name != AppInfo.MicName).ToList();
            string key = string.Join("\u0001", triggers.Select(c => AppInfo.Fold(c.Name) + "\u0002" + AppInfo.Fold(c.Title)));
            var matched = new HashSet<TriggerCfg>(triggerDesired.Where(d => Processes.PidAlive(d.Value, d.Key.Name)).Select(d => d.Key));
            bool missing = triggers.Any(c => !matched.Contains(c));
            bool due = now - appsAt >= AppsRefreshS || (missing && now - appsAt >= AppsRetryS);
            if (key != triggerKey || due)
            {
                triggerKey = key;
                Apps = Processes.WindowedApps();
                appsAt = now;
                var desired = new List<KeyValuePair<TriggerCfg, int>>();
                var used = new HashSet<int>();
                foreach (var cfg in triggers)
                {
                    var matching = Apps.Where(a => string.Equals(a.Name, cfg.Name, StringComparison.OrdinalIgnoreCase)).ToList();
                    var selected = matching.FirstOrDefault(m => string.Equals(m.Title, cfg.Title, StringComparison.OrdinalIgnoreCase))
                                   ?? matching.FirstOrDefault(m => !used.Contains(m.Pid)) ?? matching.FirstOrDefault();
                    int pid = selected != null ? selected.Pid : Processes.MainPid(cfg.Name);   // no window: closed to the tray
                    if (pid == 0) continue;
                    used.Add(pid);
                    desired.Add(new KeyValuePair<TriggerCfg, int>(cfg, pid));     // two rows of one app share its capture
                }
                triggerDesired = desired;
            }
            return triggerDesired;
        }

        public virtual void SyncTriggerCaptures(double now)
        {
            var desired = DesiredTriggers(now);
            RefreshProtectedPids(now);
            desired = desired.SelectMany(WithoutStrangers).ToList();
            var desiredPids = new HashSet<int>(desired.Select(d => d.Value));
            foreach (int pid in Captures.Keys.ToList())
            {
                if (desiredPids.Contains(pid)) continue;
                try { Captures[pid].Stop(); } catch { }
                Captures.Remove(pid);
            }
            var current = new List<TriggerTarget>();
            var micCfg = S.TriggerApps.FirstOrDefault(c => c.On && c.Name == AppInfo.MicName);
            if (micCfg == null)
            {
                if (MicCapture != null) { MicCapture.Stop(); MicCapture = null; }
            }
            else
            {
                // read the meters of apps that are recording (e.g. Discord in a call); never open the mic ourselves
                if (MicCapture == null) MicCapture = new CaptureMeter();
                current.Add(new TriggerTarget(micCfg, 0, MicCapture));
            }
            foreach (var d in desired)
            {
                int pid = d.Value;
                ILevelSource capture;
                Captures.TryGetValue(pid, out capture);
                string ncf = AppInfo.Fold(d.Key.Name);
                if (capture != null && !capture.Alive) { CaptureEnded(pid, ncf, capture, now); capture.Stop(); Captures.Remove(pid); capture = null; }
                if (capture != null) CaptureWorks(ncf, capture);
                if (capture == null)
                {
                    double until;
                    if (CaptureFailUntil.TryGetValue(pid, out until) && until > now) continue;
                    try { capture = MakeCapture(pid); }
                    catch (Exception e) { CaptureFailed(pid, ncf, e.Message, now); continue; }
                    Captures[pid] = capture;
                }
                current.Add(new TriggerTarget(d.Key, pid, capture));
            }
            TriggerTargets = current;
        }

        /// <summary>A capture hears everything its process started. When another app runs below the trigger app (a browser
        /// opened by a Discord link) and has sound of its own, listen to the trigger app's own sound processes instead,
        /// or that app's sound would duck itself.</summary>
        IEnumerable<KeyValuePair<TriggerCfg, int>> WithoutStrangers(KeyValuePair<TriggerCfg, int> trigger)
        {
            HashSet<int> family, others;
            if (!strangers.TryGetValue(trigger.Value, out others) || !families.TryGetValue(trigger.Value, out family) ||
                !SessionCache.Any(s => others.Contains(s.Pid))) return new[] { trigger };
            return SessionCache.Where(s => family.Contains(s.Pid)).Select(s => s.Pid).Distinct()
                               .Select(pid => new KeyValuePair<TriggerCfg, int>(trigger.Key, pid));
        }

        /// <summary>Trigger apps and their process family are never ducked. Re-walked only when they change.</summary>
        public virtual void RefreshProtectedPids(double now)
        {
            var pids = triggerDesired.Select(d => d.Value).Distinct().OrderBy(p => p).ToList();
            // (also when a new app starts playing: it may have been started by the trigger app)
            string key = string.Join(",", pids) + ";" + string.Join(",", SessionCache.Select(s => s.Pid).Distinct().OrderBy(p => p));
            if (key == familyKey && now - familyAt < FamilyRefreshS) return;
            familyKey = key;
            familyAt = now;
            families.Clear();
            strangers.Clear();
            ProtectedPids = new HashSet<int>();
            foreach (int pid in pids)
            {
                families[pid] = Processes.Family(new[] { pid }, strangers[pid] = new HashSet<int>());
                ProtectedPids.UnionWith(families[pid]);
            }
        }

        public virtual void SyncSelfCaptures(HashSet<string> wantedNames)
        {
            double now = Now();
            var wanted = new Dictionary<int, string>();
            foreach (var sess in SessionCache)
                if (wantedNames.Contains(sess.Ncf) && !wanted.ContainsKey(sess.Pid) &&
                    (sess.Ctl == null || sess.Active || now - sess.ActiveAt < IdleKeepS)) wanted[sess.Pid] = sess.Ncf;   // listening costs CPU even in silence
            foreach (int pid in SelfCaptures.Keys.ToList())
            {
                var had = SelfCaptures[pid];
                if (wanted.ContainsKey(pid) && had.Value.Alive) { CaptureWorks(had.Key, had.Value); continue; }
                if (wanted.ContainsKey(pid)) CaptureEnded(pid, had.Key, had.Value, now);
                try { SelfCaptures[pid].Value.Stop(); } catch { }
                SelfCaptures.Remove(pid);
            }
            foreach (var kv in wanted)
            {
                double until;
                if (SelfCaptures.ContainsKey(kv.Key) || (CaptureFailUntil.TryGetValue(kv.Key, out until) && until > now)) continue;
                try { SelfCaptures[kv.Key] = new KeyValuePair<string, ILevelSource>(kv.Value, MakeCapture(kv.Key)); }
                catch (Exception e) { CaptureFailed(kv.Key, kv.Value, e.Message, now); }
            }
        }

        /// <summary>Between scans: did an app that was idle start a stream? Then scan at once.</summary>
        bool IdleWoke()
        {
            foreach (var sess in SessionCache)
            {
                if (sess.Ctl == null || sess.Active) continue;
                int state;
                try { sess.Ctl.GetState(out state); } catch { continue; }
                if (state == 1) return true;
            }
            return false;
        }

        // ── sessions ──
        public void ScanSessions()
        {
            var sc = GetScanner();
            var cache = sc.Scan();
            var before = SessionCache;
            var seenBefore = new HashSet<string>(before.Select(x => x.Sid));
            SessionCache = cache;
            double? own = sc.OwnVolume;
            var real = sc as SessionScanner;
            ownMuteFlag = (own.HasValue && own.Value <= 0.001) || (real != null && real.OwnMuted);
            if (own.HasValue)
            {
                bool muted = own.Value <= 0.001;
                OwnGainDb = muted ? -AppInfo.MaxGrDb : Math.Max(-AppInfo.MaxGrDb, 20.0 * Math.Log10(Math.Min(1.0, own.Value)));
                if (muted && !ownMuted) WriteDiagnostic("OWN_MUTED", "this program is muted in the volume mixer: nothing can be measured");
                ownMuted = muted;
            }
            AudioSessionNames = new Dictionary<string, string>();
            foreach (var s in cache) AudioSessionNames[s.Ncf] = s.Name;
            var live = new HashSet<string>(cache.Select(s => s.Sid));
            bool dirty = false;
            foreach (var sess in cache)
            {
                // An app we are adjusting opened another stream: Windows starts it at the volume we set, not the user's.
                if (seenBefore.Contains(sess.Sid) || OriginalVolumes.ContainsKey(sess.Sid)) continue;
                var known = SameApp(sess.Persistent, sess.Sid);
                if (known == null || known.Muted) continue;
                OriginalVolumes[sess.Sid] = new OriginalVolume { Vol = sess.Vol, Base = known.Base, Name = sess.Name, Pid = sess.Pid, Persistent = sess.Persistent };
                dirty = true;
            }
            foreach (string sid in OriginalVolumes.Keys.Where(k => !live.Contains(k)).ToList())
            {
                // The session vanished while lowered: the app closed, or its device was switched/unplugged.
                var entry = OriginalVolumes[sid];
                OriginalVolumes.Remove(sid);
                double target = RestoreTarget(sid, entry.Volume);
                bool restored;
                try { entry.Vol.Set((float)target); restored = true; }
                catch { restored = false; }
                // Windows keeps an app's volume for its next start (per device), but a volume set after the app has
                // closed is accepted without an error and not kept: the app would open lowered, and the next duck
                // would take that as its original (the volume shrank a little more every time). So always put it
                // back once more when the app (or the device) comes back.
                // (not while another stream of it is still open: that one is put back itself)
                if (SameApp(entry.Persistent, sid) == null) AddPending(sid, entry, target);
                WriteSessionDiagnostic("VANISHED", entry.Pid, entry.Name, sid, target, restored ? "restored, kept until it opens again" : "pending");
                lastSet.Remove(sid);
                lastFactor.Remove(sid);
                lastCheck.Remove(sid);
                Ramps.Remove(sid);
                activeTouched.Remove(sid);
                dirty = true;
            }
            if (WaitingToPutBack)
            {
                foreach (string gone in settled.Where(x => Now() > x.Value.Until).Select(x => x.Key).ToList()) settled.Remove(gone);
                foreach (var sess in cache)
                {
                    // only a session that just appeared: an app that opened again (or a device that came back),
                    // never another session of the same app that kept running
                    if (OriginalVolumes.ContainsKey(sess.Sid) || seenBefore.Contains(sess.Sid)) continue;
                    int index = MatchJournal(PendingRestore, sess);
                    if (index < 0)
                    {
                        var was = JustPutBack(sess, before.Where(x => live.Contains(x.Sid)));
                        try { if (was != null) PutBack(sess, was); } catch { }
                        continue;
                    }
                    var item = PendingRestore[index];
                    PendingRestore.RemoveAt(index);
                    try
                    {
                        PutBack(sess, FromJournal(item));
                    }
                    catch { PendingRestore.Add(item); }
                    dirty = true;
                }
            }
            if (Now() - mastersAt >= 3.0) RestoreMasters();
            foreach (string sid in baseCache.Keys.Where(k => !live.Contains(k)).ToList()) baseCache.Remove(sid);
            if (dirty) SaveRecoveryJournal();
        }

        /// <summary>The adjusted volume of another stream of the same app on the same device, or null.</summary>
        OriginalVolume SameApp(string persistent, string exceptSid)
        {
            return string.IsNullOrEmpty(persistent) ? null : OriginalVolumes.Where(o => o.Key != exceptSid && o.Value.Persistent == persistent).Select(o => o.Value).FirstOrDefault();
        }

        /// <summary>Returns the app's config with allowed flags, or null when the app is never touched.</summary>
        public CfgEntry ConfigFor(string ncf, Dictionary<string, TargetCfg> listed, HashSet<string> excluded, HashSet<string> triggerNames)
        {
            if (AppInfo.SystemProcesses.Contains(ncf) || AppInfo.IsSelfApp(ncf)) return null;
            TargetCfg row;
            listed.TryGetValue(ncf, out row);
            TargetCfg other = excluded.Contains(ncf) ? null : S.DefaultTarget;
            TargetCfg duck = row != null && row.InDuck ? row : other, norm = row != null && row.InAgc ? row : other;
            bool active = S.ActiveEnabled && duck != null && duck.ActiveOn && !triggerNames.Contains(ncf);
            bool agc = S.AgcEnabled && norm != null && norm.AgcOn;
            if (!active && !agc) return null;
            return new CfgEntry { Duck = duck, Norm = norm, Active = active, Agc = agc };
        }

        // ── per-app layers ──
        /// <summary>Normalize, like Windows' loudness equalization but per app: each app is kept near its target
        /// loudness. Its loudness as it would be at 100 % is followed all the time (rising quickly when it gets louder,
        /// letting go slowly: the release time) and the volume is set to bring it to the target: turned down quickly,
        /// raised slowly. Silence and readings that can't be trusted (our own gain moving, or the app ducked) leave the
        /// estimate alone, so a pause never raises the volume and a duck is never taken for a quieter app.
        /// The gain is relative to the user's own volume (headroom = room up to 100 %).</summary>
        double AgcGain(AppState st, TargetCfg cfg, bool allowed, double levelIn, bool trusted, double dt)
        {
            double gain = st.AgcGain;
            if (!allowed)
            {
                st.AgcLevel = null;
                st.NormEnergy = 0.0;
                double value = gain + Math.Max(-NormOffRate * dt, Math.Min(NormOffRate * dt, -gain));
                return Math.Abs(value) < 0.02 ? 0.0 : value;
            }
            double atFull = levelIn + st.Headroom;          // as if its slider were at 100 %: the slider changes nothing
            if (trusted && st.HeadroomKnown && levelIn > AppInfo.MeterFloorDb && atFull > S.AgcGateDb)
            {
                double energy = Math.Pow(10, atFull / 10.0);
                if (st.NormEnergy <= 0.0) st.NormEnergy = energy;
                else
                {
                    double tau = energy > st.NormEnergy ? NormAttackTauS : NormDecayS(cfg.AgcReleaseMs);
                    st.NormEnergy += (energy - st.NormEnergy) * (1.0 - Math.Exp(-dt / tau));
                }
            }
            if (st.NormEnergy <= 0.0)
            {
                st.AgcLevel = null;
                return Math.Min(gain, st.AgcCeiling);          // nothing heard yet: leave the volume alone
            }
            double level = 10.0 * Math.Log10(st.NormEnergy);
            st.AgcLevel = level;
            double desired = Math.Max(st.AgcFloor, Math.Min(st.AgcCeiling, cfg.AgcTarget - level + st.Headroom));
            return gain + Math.Max(-NormDownRate * dt, Math.Min(NormUpRate(cfg.AgcReleaseMs) * dt, desired - gain));
        }

        void ResetGate()
        {
            gateLatched = false;
            gateAboveSince = gateBelowSince = null;
            GateLevel = AppInfo.MeterFloorDb;
            GateOn = false;
            if (TriggerReadings.Count > 0) TriggerReadings = new Dictionary<string, double>();   // the window would keep showing the last one
        }

        /// <summary>A trigger app's own level: our gains (normalize, boost, the cut for a raised master) are taken off, as far as they are in what
        /// the meter shows, so its threshold means the same whatever normalize does to it.</summary>
        public double ReadTriggerLevel(ILevelSource capture, string name, double now)
        {
            double value = ReadLevel(capture);
            if (value <= AppInfo.MeterFloorDb + 0.5) return value;
            Ring given;
            // (its sound may come from a helper process with another name)
            if (!boostGiven.TryGetValue(AppInfo.Fold(name), out given)) given = boostGiven.Values.FirstOrDefault();
            return given == null ? value : value - Dsp.WindowedGain(given, now, LatencyS(), MeterWindowS);
        }

        /// <summary>Ducking trigger: on while any trigger app is above its own threshold (short sounds ignored,
        /// held for RestoreHoldMs after everything dropped below).</summary>
        void UpdateGate(double now, out bool latched, out bool holding)
        {
            bool above = false;
            double level = AppInfo.MeterFloorDb, loudest = double.MinValue;
            var readings = new Dictionary<string, double>();
            foreach (var t in TriggerTargets)
            {
                double value;
                try { value = t.Pid != 0 ? ReadTriggerLevel(t.Cap, t.Cfg.Name, now) : ReadLevel(t.Cap); }
                catch { continue; }
                string key = AppInfo.Fold(t.Cfg.Name);
                double prev;
                readings[key] = readings.TryGetValue(key, out prev) ? Math.Max(prev, value) : Math.Max(AppInfo.MeterFloorDb, value);
                level = Math.Max(level, value);
                if (value <= t.Cfg.Threshold) continue;
                above = true;
                if (value > loudest) { loudest = value; GateBy = t.Cfg.Name; }
            }
            TriggerReadings = readings;
            GateLevel = level;
            if (above)
            {
                if (!gateAboveSince.HasValue) gateAboveSince = now;
                // already ducking: any sound restarts the return delay (choppy speech must not let go mid-sentence;
                // the short-sound filter is only for starting)
                if (gateLatched) gateBelowSince = null;
                if (now - gateAboveSince.Value >= S.ShortSoundIgnoreMs / 1000.0)
                {
                    gateLatched = true;
                    gateBelowSince = null;
                }
            }
            else
            {
                gateAboveSince = null;
                if (gateLatched)
                {
                    if (!gateBelowSince.HasValue) gateBelowSince = now;
                    if (now - gateBelowSince.Value >= S.RestoreHoldMs / 1000.0)
                    {
                        gateLatched = false;
                        gateBelowSince = null;
                    }
                }
            }
            latched = gateLatched;
            holding = gateLatched && gateBelowSince.HasValue;
        }

        const double FadeSpanDb = 40.0;      // volume % fades move through this range; below it is inaudible anyway
        const double CompPeakS = 0.5;        // size-proportional: judge the app by its loudest moment this recently
        const double SpreadMarginS = 0.25;   // latency error + volume glide allowed for when checking a reading (an app heard 0.2 s later than the learned delay misread ducked sound as loud at 0.12)
        double SpreadMargin() { return SpreadMarginS + (S.SmoothVolume ? MaxRampS - RampS : 0.0); }   // a long glide is still moving
        const double ImpossibleLoudDb = 6.0;  // LUFS: louder than a full-scale signal, no app plays this
        const double PlausibleMaxDb = -5.0;   // LUFS: about the loudest real music; the loudness safeguard caps readings here
        const double SpreadMaxDb = 3.0;      // readings taken while our gain moved more than this are not trusted

        /// <summary>Attack / release settings are "time to (almost) get there": a one-pole filter is 95 % done
        /// after three time constants.</summary>
        static double Reach(int ms) { return ms / 1000.0 / 3.0; }

        static double FadeDb(double factor) { return Math.Min(FadeSpanDb, Dsp.GrFromFactor(factor)); }

        /// <summary>Volume % ducking: while the trigger is on, go to the app's percent (with fades).
        /// The fade and its curve run in dB, which is how loudness is heard: interpolating the raw volume made
        /// every curve sound much the same (most of the audible change bunched up at one end).</summary>
        double ActiveDuck(AppState st, TargetCfg cfg, bool latched, double now)
        {
            double target = latched ? cfg.ActivePercent / 100.0 : 1.0;
            if (Math.Abs(target - st.FadeTo) > 1e-9)
            {
                // a new ramp starts from wherever the volume is now, so nothing jumps
                st.FadeFrom = st.DuckFactor;
                st.FadeTo = target;
                st.FadeStart = now;
                bool goingDown = target < st.DuckFactor;
                st.FadeDur = (goingDown ? S.DuckFadeMs : S.RestoreFadeMs) / 1000.0;
                st.FadeCurve = goingDown ? S.DuckAttackCurve : S.DuckReleaseCurve;
            }
            double elapsed = st.FadeDur > 0 ? (now - st.FadeStart) / st.FadeDur : 1.0;
            if (elapsed >= 1.0) st.DuckFactor = st.FadeTo;
            else
            {
                double fromDb = FadeDb(st.FadeFrom), toDb = FadeDb(st.FadeTo);
                double gr = fromDb + (toDb - fromDb) * Dsp.Ease(elapsed, st.FadeCurve);
                st.DuckFactor = Math.Pow(10, -gr / 20.0);
            }
            return st.DuckFactor >= 0.9995 ? 0.0 : Dsp.GrFromFactor(st.DuckFactor);
        }

        /// <summary>Size-proportional ducking: while the trigger is on, the part of this app's own sound above its
        /// threshold is reduced by its ratio (soft knee). During the return delay the floor is held.
        /// The app is judged by its loudest moment of the last CompPeakS: its level is only known after the meter
        /// has heard it, so reacting to each new burst let the start of every burst through before it was reduced.</summary>
        double ActiveComp(AppState st, TargetCfg cfg, bool latched, bool holding, double levelIn, double now, double dt, double attackS, double releaseS)
        {
            st.Recent.Push(now, levelIn);
            if (!latched)
            {
                st.HeldGr = 0.0;
                return Dsp.Smooth(st.ActiveGr, 0.0, dt, attackS, releaseS);
            }
            // the app went silent mid-duck (a pause in the game): keep the reduction. Letting it go made the next
            // sound play at full volume until the meter heard it.
            double peak = levelIn;
            foreach (var p in st.Recent) if (now - p.T <= CompPeakS) peak = Math.Max(peak, p.V);
            if (peak <= AppInfo.MeterFloorDb) return st.ActiveGr;
            st.CompLevel = peak;                              // shown on the app's row
            st.CompOver = peak - cfg.ActiveThreshold;
            // the app's minimum volume: never reduced by more than this (0 % = no floor)
            double cap = cfg.ActiveMinPercent > 0 ? Dsp.GrFromFactor(cfg.ActiveMinPercent / 100.0) : AppInfo.MaxGrDb;
            double target = Math.Min(cap, Dsp.KneeGainReduction(peak, cfg.ActiveThreshold, cfg.ActiveRatio, S.DuckKneeDb));
            if (holding)
            {
                if (st.HeldGr <= 0.0) st.HeldGr = Math.Max(st.ActiveGr, 1e-6);
                st.HeldGr = Math.Min(cap, st.HeldGr);
                if (target <= st.HeldGr) return st.HeldGr;
            }
            else st.HeldGr = 0.0;
            return Math.Min(cap, Dsp.Smooth(st.ActiveGr, target, dt, attackS, releaseS));
        }

        static void ReleaseActive(AppState st)
        {
            st.DuckFactor = st.FadeFrom = st.FadeTo = 1.0;
            st.FadeDur = 0.0;
            st.HeldGr = 0.0;
        }

        /// <summary>Feed natural volume steps to the latency estimator.</summary>
        void TrackLatency(AppState st, double level, double now)
        {
            if (level <= AppInfo.MeterFloorDb + 6)
            {
                st.Trace.Clear();
                st.LatEvent = null;
                return;
            }
            st.Trace.Push(now, level);
            var history = st.History;
            if (!st.LatEvent.HasValue)
            {
                if (now >= st.LatCooldown && history.Count > 3 && Math.Abs(history.Last.V - Dsp.GainAt(history, now - 0.15)) >= 3.0)
                    st.LatEvent = now;
                return;
            }
            if (now - st.LatEvent.Value < 0.6) return;
            double evt = st.LatEvent.Value;
            st.LatEvent = null;
            st.LatCooldown = now + 2.0;
            var segment = st.Trace.Where(p => evt - 0.4 <= p.T && p.T <= evt + 0.6).ToList();
            // an app measured before its volume can't teach the latency
            if (!FixedLatencyS.HasValue && !PreFader(st))
            {
                double? lag = Latency.Analyze(segment, history.ToList());
                if (lag.HasValue) LearnLatency(lag.Value);
            }
        }

        /// <summary>Verdicts belong to an app in its folder: many games share one exe name. (The name alone when the folder is unknown.)</summary>
        static string FaderKey(SessionEntry sess) { return sess.Folder == "" ? sess.Ncf : sess.Ncf + "|" + sess.Folder; }

        /// <summary>This name now belongs to another app (a different game with the same exe name), or it is new here.</summary>
        void SetFaderKey(AppState st, string key)
        {
            if (st.FaderKey == key) return;
            if (st.FaderKey != null) st.ResetProbe();
            st.FaderKey = key;
            // a name saved without its folder: "follows its volume" is what nearly every app does, so the first app of
            // that name takes it over. (The other verdict only counts until this very app is checked: PreFader)
            string ncf = AppInfo.Fold(st.Name);
            if (key == ncf || S.PreFaderApps.Contains(key) || !S.FaderCheckedApps.Remove(ncf)) return;
            if (!S.FaderCheckedApps.Contains(key)) S.FaderCheckedApps.Add(key);
            RequestSave();
        }

        /// <summary>Is this app's reading taken before its volume?</summary>
        bool PreFader(AppState st)
        {
            return S.PreFaderApps.Contains(st.FaderKey) || (S.PreFaderApps.Contains(AppInfo.Fold(st.Name)) && !S.FaderCheckedApps.Contains(st.FaderKey));
        }

        void SetPreFader(AppState st)
        {
            S.PreFaderApps.Remove(AppInfo.Fold(st.Name));      // the old entry without a folder was this app
            S.PreFaderApps.Add(st.FaderKey);
            RequestSave();
        }

        /// <summary>Forgets what was found out about an app (an entry of PreFaderApps or FaderCheckedApps): it is checked again.</summary>
        public void ForgetVerdict(string key)
        {
            S.PreFaderApps.Remove(key);
            S.FaderCheckedApps.Remove(key);
            foreach (var st in State.Values) if (st.FaderKey == key || AppInfo.Fold(st.Name) == key) st.ResetProbe();
        }

        /// <summary>Some apps (seen with Wuthering Waves) reach the loopback meter before their session volume is
        /// applied. Taking our own gain off such a reading made the app look louder the more it was turned down, and
        /// normalize / size-proportional ducking pushed it down to the minimum volume. Telling them apart by how the
        /// reading follows our gain failed on real play: normalize moves the gain because of the sound itself, and
        /// game sound swings more than the gain moves in a second. What is certain: once such an app sits low, the
        /// corrected reading claims it plays far louder than full scale, which no app can. Seen three times in a
        /// row (1.5 s) with our gain steady, the app is remembered and its reading is used as-is.</summary>
        void VoteFader(AppState st, double now)
        {
            if (now < st.FaderCheckAt) return;
            st.FaderCheckAt = now + 0.5;
            // the wiggle already proved it follows its volume: this rougher test misread browsers (a new tab starts at
            // full volume while our record says it is ducked), and then ducked sound was taken for the real level
            if (PreFader(st) || S.FaderCheckedApps.Contains(st.FaderKey)) return;
            var segment = st.Trace.Where(p => p.T >= now - 1.0).ToList();
            double lag = LatencyS();
            bool impossible = false;
            if (segment.Count >= 10 && Dsp.GainSpread(st.History, now, lag, 1.0, SpreadMargin()) <= SpreadMaxDb)
            {
                double energy = 10.0 * Math.Log10(segment.Average(p => Math.Pow(10, p.V / 10.0)));
                impossible = energy - Dsp.GainAt(st.History, now - lag) > ImpossibleLoudDb;
            }
            st.FaderVotes = impossible ? st.FaderVotes + 1 : 0;
            if (st.FaderVotes < 3) return;
            WriteDiagnostic("PREFADER", "app='" + st.Name + "' is measured before its volume: our gain is no longer taken off");
            SetPreFader(st);
        }


        // ── volume wiggle: tell an app measured before its volume apart without waiting for a runaway ──
        const double ProbeDipDb = 2.0;       // the wiggle: steps of 0 and −2 dB (±1 dB around the middle), hard to hear
        const double ProbeStepS = 0.3;       // each step lasts this long (game sound swings as much between short steps as long ones)
        const int ProbeMinPairs = 20, ProbeMaxPairs = 600;
        public bool ProbeEnabled = true;
        readonly Random probeRandom = new Random(20261201);

        /// <summary>An app nobody has checked yet gets its volume wiggled in pairs of steps (0 and −2 dB, random
        /// order) while it plays and isn't ducked. If its reading drops with our dip, the meter hears it after its
        /// volume; if not, before. We choose the pattern, so the game's own swings can't fake it (comparing with the
        /// moves normalize makes could: those follow the sound). Game sound swings about 3 dB between steps, so
        /// it takes some dozens to a few hundred pairs (one to a few minutes of sound; the loudness safeguard holds
        /// the app up meanwhile); the result is remembered and never asked again.
        /// Returns the dip to apply now.</summary>
        double ProbeStep(AppState st, bool hasLevel, double levelRaw, double now, double lag)
        {
            if (!ProbeEnabled || st.ProbeDone || S.PreFaderApps.Contains(st.FaderKey) || S.FaderCheckedApps.Contains(st.FaderKey))
                return st.ProbeDb = 0.0;
            double baseGain = st.AgcGain - st.Gr;
            st.ProbeBase.Push(now, baseGain);
            bool usable = hasLevel && levelRaw > AppInfo.MeterFloorDb + 6 && st.Gr < 0.05;
            double settle = lag + MeterWindowS + 0.03;          // a reading shows one step only after this
            if (st.ProbePairAt >= 0)
            {
                if (!usable) st.ProbePairAt = -1;                // the pair is dropped
                else
                {
                    st.ProbeBaseLo = Math.Min(st.ProbeBaseLo, baseGain);
                    st.ProbeBaseHi = Math.Max(st.ProbeBaseHi, baseGain);
                    // normalize keeps nudging the volume; take its moves off (for an app measured before its volume
                    // that adds noise but no bias: those moves never follow our random pattern)
                    st.ProbeReadings.Add(new TimedValue(now, levelRaw - Dsp.WindowedGain(st.ProbeBase, now, lag, MeterWindowS)));
                    if (now >= st.ProbePairAt + 2 * ProbeStepS + lag)
                    {
                        if (st.ProbeBaseHi - st.ProbeBaseLo <= 3.0)    // a big move (a duck starting) can't be taken off reliably
                        {
                            Func<int, List<double>> step = k => st.ProbeReadings
                                .Where(p => p.T >= st.ProbePairAt + k * ProbeStepS + settle && p.T < st.ProbePairAt + (k + 1) * ProbeStepS + lag)
                                .Select(p => p.V).ToList();
                            var a = step(0); var b = step(1);
                            if (a.Count >= 2 && b.Count >= 2)
                            {
                                Func<List<double>, double> energy = xs => 10.0 * Math.Log10(xs.Average(v => Math.Pow(10, v / 10.0)));
                                double d = st.ProbeDipFirst ? energy(a) - energy(b) : energy(b) - energy(a);
                                st.ProbeDiffs.Add(d);
                                ProbeDecide(st);
                            }
                        }
                        st.ProbePairAt = -1;
                    }
                }
            }
            if (st.ProbeDone) return st.ProbeDb = 0.0;
            if (st.ProbePairAt < 0 && usable)
            {
                st.ProbePairAt = now;
                st.ProbeDipFirst = probeRandom.Next(2) == 0;
                st.ProbeReadings.Clear();
                st.ProbeBaseLo = st.ProbeBaseHi = baseGain;
            }
            if (st.ProbePairAt < 0) return st.ProbeDb = 0.0;
            double into = now - st.ProbePairAt;
            int k2 = into < ProbeStepS ? 0 : into < 2 * ProbeStepS ? 1 : 2;
            bool dip = k2 < 2 && (k2 == 0) == st.ProbeDipFirst;
            return st.ProbeDb = dip ? -ProbeDipDb : 0.0;
        }

        void ProbeDecide(AppState st)
        {
            var ds = st.ProbeDiffs;
            int n = ds.Count;
            if (n >= ProbeMinPairs)
            {
                // 20 % trimmed mean: game sound has sudden bursts that would swing a plain average
                var s = ds.OrderBy(x => x).ToList();
                int cut = n / 5;
                var core = s.Skip(cut).Take(n - 2 * cut).ToList();
                double mean = core.Average();
                // winsorized spread for the standard error of the trimmed mean
                double lo = core[0], hi = core[core.Count - 1];
                var w = s.Select(x => Math.Max(lo, Math.Min(hi, x))).ToList();
                double wm = w.Average();
                double sd = Math.Sqrt(w.Sum(x => (x - wm) * (x - wm)) / (n - 1));
                double se = Math.Max(sd, 0.3) / (0.6 * Math.Sqrt(n));
                double mid = -ProbeDipDb / 2;
                string how = " (" + n + " pairs, " + mean.ToString("F1", CultureInfo.InvariantCulture) + " dB)";
                if (mean + 2.5 * se < mid)
                {
                    st.ProbeDone = true;
                    S.FaderCheckedApps.Add(st.FaderKey);
                    WriteDiagnostic("PROBE", "app='" + st.Name + "' follows its volume" + how);
                    RequestSave();
                }
                else if (mean - 2.5 * se > mid)
                {
                    st.ProbeDone = true;
                    WriteDiagnostic("PREFADER", "app='" + st.Name + "' is measured before its volume (wiggle" + how + ")");
                    SetPreFader(st);
                }
            }
            if (!st.ProbeDone && n >= ProbeMaxPairs) st.ProbeDone = true;   // undecided: try again next start
        }
        // ── boost past 100 % (raise the master, take it back off every other app) ──
        public virtual IMasterVolume MasterFactory() { return new MasterVolume(); }
        public virtual IMasterVolume OpenMaster(string deviceId) { return new MasterVolume(deviceId); }

        double MasterRoom()
        {
            if (!S.AgcMasterBoost)
            {
                if (Master != null) ReleaseMaster();
                return 0.0;
            }
            string def = scanner != null ? scanner.DefaultDevice : null;
            if (Master != null && !string.IsNullOrEmpty(def) && def != Master.DeviceId) ReleaseMaster();   // output switched
            double current;
            try
            {
                if (Master == null)
                {
                    if (Now() < masterRetryAt) return 0.0;
                    RestoreMasters();             // back after being unplugged while raised: its own volume first
                    Master = MasterFactory();
                }
                current = Master.GetDb();
                masterFail = null;
            }
            catch (Exception e)
            {
                ReleaseMaster();
                masterRetryAt = Now() + 2.0;      // no output device: not 20 times a second
                if (masterFail != e.Message) WriteDiagnostic("MASTER_FAIL", masterFail = e.Message);
                return 0.0;
            }
            if (!MasterLastDb.HasValue) MasterBaseDb = current;                       // not raised: follow the user's master
            else if (Math.Abs(current - MasterLastDb.Value) > 0.5)
            {
                MasterBaseDb = current - MasterBoost;                                  // the user moved it: new base
                MasterLastDb = current;
            }
            return Math.Max(0.0, Math.Min(S.AgcMasterBoostMaxDb, Master.MaxDb - MasterBaseDb.Value));
        }

        void UpdateMaster(double room)
        {
            if (Master == null) return;
            KeepMaster();               // the user may have moved it
            double need = 0.0;
            foreach (var st in State.Values)
                if (st.OnMaster) need = Math.Max(need, st.AgcGain - st.Headroom);
            double target = Math.Max(0.0, Math.Min(room, need));
            if (target < 0.05) target = 0.0;
            if (Math.Abs(target - MasterBoost) < 0.05 && !(target == 0.0 && MasterBoost > 0)) return;
            MasterBoost = target;
            try
            {
                if (target == 0.0)
                {
                    if (MasterLastDb.HasValue) Master.SetDb(MasterBaseDb.Value);
                    MasterLastDb = null;
                }
                else
                {
                    MasterLastDb = MasterBaseDb.Value + target;
                    Master.SetDb(MasterLastDb.Value);
                }
            }
            catch (Exception e) { WriteDiagnostic("MASTER_FAIL", e.Message); }
            KeepMaster();
        }

        double? masterKept;         // the user's master volume as the journal has it

        /// <summary>Only what a restore needs: writing all records at every step of the master was 17 times a second.</summary>
        void KeepMaster()
        {
            if ((MasterLastDb.HasValue ? MasterBaseDb : null) != masterKept) SaveRecoveryJournal();
        }

        void ReleaseMaster()
        {
            if (Master != null && MasterLastDb.HasValue && MasterBaseDb.HasValue)
            {
                bool back;
                try { Master.SetDb(MasterBaseDb.Value); back = Math.Abs(Master.GetDb() - MasterBaseDb.Value) < 3.0; }
                catch { back = false; }
                if (!back)      // unplugged while raised: Windows keeps the raised volume for it
                {
                    string id = Master.DeviceId;
                    PendingRestore.RemoveAll(i => i.ContainsKey("master_db") && JStr(i, "master_device") == id);
                    PendingRestore.Add(new Dictionary<string, object> { { "master_device", id }, { "master_db", MasterBaseDb.Value }, { "saved_at", Clock.UnixNow } });
                    MasterLastDb = null;
                    SaveRecoveryJournal();
                }
            }
            Master = null;
            MasterBoost = 0.0;
            MasterBaseDb = MasterLastDb = null;
        }

        /// <summary>Raised masters that could not be put back (device unplugged, or a crash): once their device is there.</summary>
        void RestoreMasters()
        {
            mastersAt = Now();
            bool changed = false;
            foreach (var item in PendingRestore.Where(i => i.ContainsKey("master_db")).ToList())
            {
                try
                {
                    var master = OpenMaster(JStr(item, "master_device"));
                    double db = JNum(item, "master_db", 0);
                    if (master.GetDb() > db) master.SetDb(db);       // lower: the user already turned it down
                    PendingRestore.Remove(item);
                    changed = true;
                    WriteDiagnostic("RECOVER", string.Format(CultureInfo.InvariantCulture, "master volume {0:F1} dB", db));
                }
                catch { }
            }
            if (changed) SaveRecoveryJournal();
        }

        // ── the tick ──
        public void Tick(double now, double dt)
        {
            var listed = new Dictionary<string, TargetCfg>();
            foreach (var a in S.TargetApps) listed[AppInfo.Fold(a.Name)] = a;
            var excluded = new HashSet<string>(S.ExcludedProcessNames.Select(AppInfo.Fold));
            var triggerNames = new HashSet<string>(S.TriggerApps.Select(a => AppInfo.Fold(a.Name)));
            bool activeOn = S.ActiveEnabled && S.TriggerApps.Any(t => t.On);
            bool agcOn = S.AgcEnabled;

            bool scanning = now >= NextScan || ((lookIdle = !lookIdle) && IdleWoke());
            if (scanning)
            {
                // a failed scan (audio service restarting, device switching) keeps the last list for this tick:
                // throwing here made the window restore every volume and duck again, which was heard as pumping
                try { ScanSessions(); }
                catch (Exception e) { WriteDiagnostic("SCAN_FAIL", e.Message); }
                if (activeOn)
                {
                    try { SyncTriggerCaptures(now); }
                    catch (Exception e) { WriteDiagnostic("TRIGGER_SYNC", e.Message); }
                }
                else if (Captures.Count > 0 || MicCapture != null) StopTriggerCaptures();
            }
            var names = new List<KeyValuePair<string, string>>();
            var nameSet = new HashSet<string>();
            var faderKeys = new Dictionary<string, string>();
            foreach (var sess in SessionCache)
                if (nameSet.Add(sess.Ncf))
                {
                    names.Add(new KeyValuePair<string, string>(sess.Ncf, sess.Name));
                    faderKeys[sess.Ncf] = FaderKey(sess);
                }
            foreach (var kv in listed)
                if (nameSet.Add(kv.Key)) names.Add(new KeyValuePair<string, string>(kv.Key, kv.Value.Name));
            var configs = new Dictionary<string, CfgEntry>();
            foreach (var kv in names) configs[kv.Key] = ConfigFor(kv.Key, listed, excluded, triggerNames);
            string style = S.ActiveStyle;
            if (scanning)
            {
                // own-level measurement: needed by ducking (shown on the meter in volume-% mode) and by normalize
                var wanted = new HashSet<string>(configs.Where(c => c.Value != null &&
                    ((c.Value.Active && activeOn) || (c.Value.Agc && agcOn))).Select(c => c.Key));
                SyncSelfCaptures(wanted);
                NextScan = now + ScanS;
            }

            bool latched = false, holding = false;
            if (activeOn) UpdateGate(now, out latched, out holding);
            else ResetGate();
            double triggerLevel = GateLevel;
            TriggerLevel = triggerLevel;
            double aAttack = Reach(S.ActiveAttackMs), aRelease = Reach(S.ActiveReleaseMs);
            double boostTarget = (activeOn && latched) ? S.DuckTriggerBoostDb : 0.0;
            TriggerBoost = Dsp.Smooth(TriggerBoost, boostTarget, dt, aAttack, aRelease);
            double masterRoom = agcOn ? MasterRoom() : 0.0;
            var measured = new Dictionary<string, double>();
            foreach (var kv in SelfCaptures.Values)
            {
                double level;
                try { level = ReadOwnLevel(kv.Value); }
                catch { level = KWeightedMeter.DeepFloorDb; }
                double prev;
                measured[kv.Key] = measured.TryGetValue(kv.Key, out prev) ? Math.Max(prev, level) : level;
            }

            OwnMuted = ownMuteFlag && GateLevel <= AppInfo.MeterFloorDb && !measured.Values.Any(v => v > KWeightedMeter.DeepFloorDb + 1.0);

            double lag = LatencyS();
            var protectedIds = new HashSet<string>(S.ProtectedAudioSessionIds);
            // apps with a session we leave alone: their volume doesn't follow our record, so it proves nothing about them
            // a session the user excluded is only adjusted by a feature whose list names the app
            Func<SessionEntry, bool, bool> leave = (x, duck) =>
            {
                TargetCfg row;
                return protectedIds.Contains(x.Ncf + "|" + x.Persistent) &&
                       !(listed.TryGetValue(x.Ncf, out row) && (duck ? row.InDuck : row.InAgc));
            };
            var untouched = new HashSet<string>(SessionCache.Where(x => ProtectedPids.Contains(x.Pid) || leave(x, true) || leave(x, false)).Select(x => x.Ncf));
            foreach (var kv in names)
            {
                string ncf = kv.Key;
                CfgEntry entry;
                configs.TryGetValue(ncf, out entry);
                AppState st;
                if (!State.TryGetValue(ncf, out st))
                {
                    if (entry == null) continue;
                    st = State[ncf] = new AppState { Name = kv.Value };
                }
                string faderKey;
                SetFaderKey(st, faderKeys.TryGetValue(ncf, out faderKey) ? faderKey : st.FaderKey ?? ncf);     // (not running: as it was)
                bool activeAllowed = entry != null && entry.Active;
                bool agcAllowed = entry != null && entry.Agc;

                // this app's own level: the meter is post-fader, so take off the gain that was in force for the
                // stretch of sound the meter is showing (delay + averaging window)
                double levelRaw;
                bool hasLevel = measured.TryGetValue(ncf, out levelRaw);
                double levelIn;
                // (read below the −60 floor: a turned-down app can measure under −60 and still be playing; treating
                // that as silence made size-proportional ducking let go and grab again)
                // (an app measured before its volume already reads as at its own slider: nothing to take off)
                bool preFader = PreFader(st);
                if (!hasLevel || levelRaw <= KWeightedMeter.DeepFloorDb + 1.0) levelIn = AppInfo.MeterFloorDb;
                else levelIn = Math.Max(AppInfo.MeterFloorDb, Math.Min(12.0, levelRaw - (preFader ? 0.0 : Dsp.WindowedGain(st.History, now, lag, MeterWindowS))));
                // A corrected reading louder than any app plays means the meter didn't hear our volume (an app measured
                // before it, not found yet): believe it no further, so normalize and ducking stop pushing it down.
                if (S.LoudnessCap && !preFader && hasLevel) levelIn = Math.Min(levelIn, Math.Max(PlausibleMaxDb, levelRaw));
                if (hasLevel) levelRaw = Math.Max(AppInfo.MeterFloorDb, levelRaw);   // the latency tracker works on the meter scale
                st.Input = hasLevel ? levelIn : AppInfo.MeterFloorDb;
                // While our own gain moved fast (the start of a duck), the corrected level is unreliable: the meter and
                // our record of the gain are a few ms apart, so a quick 18 dB step reads as an 18 dB louder app.
                // Those readings made the level measuring take apps for far too loud, and made size-proportional
                // ducking grab harder than it should. Such readings are skipped.
                bool steady = preFader || Dsp.GainSpread(st.History, now, lag, MeterWindowS, SpreadMargin()) <= SpreadMaxDb;
                if (steady || levelIn <= AppInfo.MeterFloorDb) st.SteadyLevel = levelIn;

                // Normalize never learns from ducked sound: while the app is ducked, and until the meter can no longer
                // be showing ducked sound (delay + averaging + margin), its loudness estimate is left alone. Correcting
                // the reading for the duck works on paper, but any timing or level error would be taken for the
                // game's own loudness and raise it as soon as the duck ends.
                if (st.Gr > 0.05) st.DuckedAt = now;                // last tick's reduction is still being heard
                bool clean = now - st.DuckedAt > lag + MeterWindowS + SpreadMargin();

                // normalize comes first; size-proportional ducking sees the level after it
                st.AgcGain = AgcGain(st, entry != null ? entry.Norm : null, agcAllowed && agcOn, levelIn, steady && clean, dt);
                double judged = st.SteadyLevel;
                double levelAfter = judged <= AppInfo.MeterFloorDb ? judged : Math.Min(12.0, judged + st.AgcGain);

                if (activeAllowed && activeOn)
                {
                    st.ActiveGr = style == "duck" ? ActiveDuck(st, entry.Duck, latched, now)
                                                  : ActiveComp(st, entry.Duck, latched, holding, levelAfter, now, dt, aAttack, aRelease);
                }
                else
                {
                    ReleaseActive(st);
                    st.ActiveGr = Dsp.Smooth(st.ActiveGr, 0.0, dt, aAttack, aRelease);
                }
                st.Gr = Math.Min(AppInfo.MaxGrDb, st.ActiveGr);
                // (not a trigger app: its own processes are never adjusted, so a wiggle would only exist on paper)
                // (volume % sets the volume whatever the app's level is: nothing to find out)
                if (((activeAllowed && activeOn && style != "duck") || (agcAllowed && agcOn)) && !triggerNames.Contains(ncf) && !untouched.Contains(ncf)) ProbeStep(st, hasLevel, levelRaw, now, lag);
                else { st.ProbeDb = 0.0; st.ProbePairAt = -1; }
                // the wiggle stays out of the gain record: normalize and ducking must not react to it (they would move
                // the volume in step with our pattern and blur the answer); it is only a ±1 dB flutter for them.
                // The rest is the gain really applied to this app's sessions (a raised master is taken back off them).
                st.History.Push(now, st.AgcGain - st.Gr - (st.OnMaster ? MasterBoost : 0.0));
                if (hasLevel)
                {
                    TrackLatency(st, levelRaw, now);
                    if (!untouched.Contains(ncf)) VoteFader(st, now);
                }
            }

            UpdateMaster(masterRoom);
            string masterId = Master != null ? Master.DeviceId : null;
            double masterCut = (!string.IsNullOrEmpty(masterId) && MasterBoost > 0) ? -MasterBoost : 0.0;

            bool dirty = false;
            var headroom = new Dictionary<string, double>();
            var onMaster = new HashSet<string>();
            var given = new Dictionary<string, double>();
            var cut = new Dictionary<string, double>();      // apps that are turned down for talking now, by how much
            foreach (var sess in SessionCache)
            {
                string ncf = sess.Ncf;
                bool onDevice = masterId != null && sess.Device == masterId;
                double extra = onDevice ? masterCut : 0.0;
                if (onDevice) onMaster.Add(ncf);
                if (AppInfo.SystemProcesses.Contains(ncf))
                {
                    if (ncf == AppInfo.SystemSounds && (extra != 0 || OriginalVolumes.ContainsKey(sess.Sid)))
                        dirty |= SetSessionFactor(sess, Math.Pow(10, extra / 20.0), now);   // only kept level
                    continue;
                }
                AppState st;
                State.TryGetValue(ncf, out st);
                bool triggerFamily = ProtectedPids.Contains(sess.Pid);
                double gr, boost, activePart;
                bool noDuck = leave(sess, true), noAgc = leave(sess, false);
                if (st == null || (noDuck && noAgc))
                {
                    gr = activePart = 0.0;
                    boost = triggerFamily ? TriggerBoost : 0.0;
                }
                else if (triggerFamily)
                {
                    gr = 0.0;   // trigger app family: never ducked
                    boost = st.AgcGain + TriggerBoost;
                    activePart = 0.0;
                }
                else
                {
                    gr = noDuck ? 0.0 : st.Gr;
                    boost = noAgc ? 0.0 : st.AgcGain + st.ProbeDb;
                    activePart = noDuck ? 0.0 : st.ActiveGr;
                    if (gr >= 0.5) cut[sess.Name] = gr;
                }
                double factor = gr >= AppInfo.MaxGrDb - 0.01 ? 0.0 : Math.Pow(10, (boost - gr + extra) / 20.0);
                if (triggerFamily)
                {
                    double own = SessionBaseVolume(sess, now), other;
                    double fits = own <= 0.001 ? 0.0 : Math.Min(boost + extra, -20.0 * Math.Log10(Math.Min(1.0, own)));
                    given[ncf] = given.TryGetValue(ncf, out other) ? Math.Min(other, fits) : fits;
                }
                if (activePart > 0.05) activeTouched.Add(sess.Sid);
                dirty |= SetSessionFactor(sess, factor, now);
                if (st != null && agcOn)
                {
                    double b = SessionBaseVolume(sess, now);
                    double room = b <= 0.001 ? AppInfo.MaxGrDb : -20.0 * Math.Log10(Math.Min(1.0, b));
                    double prev;
                    headroom[ncf] = headroom.TryGetValue(ncf, out prev) ? Math.Min(prev, room) : room;
                }
            }
            foreach (var kv in given)
            {
                Ring ring;
                if (!boostGiven.TryGetValue(kv.Key, out ring)) boostGiven[kv.Key] = ring = new Ring(40);
                ring.Push(now, kv.Value);
            }
            foreach (string gone in boostGiven.Keys.Where(k => !given.ContainsKey(k)).ToList()) boostGiven.Remove(gone);
            double minVolume = S.AgcMinVolume / 100.0;
            double floorDb = minVolume > 0.001 ? 20.0 * Math.Log10(minVolume) : -AppInfo.MaxGrDb;
            foreach (var kv in State)
            {
                var st = kv.Value;
                double h;
                st.HeadroomKnown = headroom.TryGetValue(kv.Key, out h);
                st.Headroom = st.HeadroomKnown ? h : 0.0;          // room up to 100 %
                st.AgcCeiling = st.Headroom + masterRoom;          // plus what a raised master could add
                st.AgcFloor = Math.Min(st.Headroom, floorDb + st.Headroom);
                st.OnMaster = onMaster.Contains(kv.Key);
            }
            if (dirty) SaveRecoveryJournal();

            foreach (var kv in State)
                if (nameSet.Contains(kv.Key)) kv.Value.LastSeen = now;
            foreach (string ncf in State.Where(p => !nameSet.Contains(p.Key) &&
                                                    ((p.Value.Gr == 0.0 && p.Value.AgcGain == 0.0) || now - p.Value.LastSeen > ForgetAppS))
                                        .Select(p => p.Key).ToList())
                State.Remove(ncf);
            GateOn = activeOn && latched;
            Ducked = cut.Count;
            if (GateOn && cut.Count > 0) LogDuck(now, cut);
            UpdateStatus(activeOn, latched, holding);
        }

        void LogDuck(double now, Dictionary<string, double> cut)
        {
            var r = DuckLog.LastOrDefault();
            if (r == null || now - r.End > DuckLogGapS)
            {
                DuckLog.Add(r = new DuckRecord { At = DateTime.Now, Start = now });
                if (DuckLog.Count > 100) DuckLog.RemoveAt(0);
            }
            r.End = now;
            if (!r.By.Contains(GateBy)) r.By.Add(GateBy);
            foreach (var kv in cut)
            {
                double most;
                r.Most[kv.Key] = r.Most.TryGetValue(kv.Key, out most) ? Math.Max(most, kv.Value) : kv.Value;
            }
        }

        /// <summary>One plain line for the window; the numbers are on the app rows.</summary>
        void UpdateStatus(bool activeOn, bool latched, bool holding)
        {
            // (a listed app that is not running has a state too)
            var here = new HashSet<string>(SessionCache.Select(x => x.Ncf));
            int ducked = Ducked;
            if (OwnMuted) { SetStatus("볼륨 믹서에서 사운드 밸런서가 음소거되어 소리를 잴 수 없습니다. 음소거를 풀어 주세요."); return; }
            var parts = new List<string>();
            if (activeOn)
                parts.Add(TriggerTargets.Count == 0 ? "소리를 들을 앱이 켜지기를 기다리는 중" : holding ? "말이 끝나서 곧 되돌립니다"
                          : latched ? (GateBy == AppInfo.MicName ? "내가 말하는 중" : AppInfo.Show(GateBy) + "에서 말하는 중") + (ducked > 0 ? " · 앱 " + ducked + "개를 줄이고 있어요" : "")
                          : "소리가 나기를 기다리는 중");
            int leveled = State.Count(p => Math.Abs(p.Value.AgcGain) >= 0.3 && here.Contains(p.Key));
            if (S.AgcEnabled && !latched) parts.Add(leveled > 0 ? "앱 " + leveled + "개의 크기를 맞추는 중" : "소리가 나는 앱의 크기를 맞춥니다");
            if (MasterBoost > 0.05) parts.Add("Windows 전체 볼륨 +" + MasterBoost.ToString("F1", CultureInfo.InvariantCulture) + " " + ChangeUnit());
            SetStatus(string.Join(" · ", parts));
        }

        // ── volume control ──
        /// <summary>Apply factor relative to the session's original volume. Returns true if the journal changed.</summary>
        public bool SetSessionFactor(SessionEntry sess, double factor, double now)
        {
            string sid = sess.Sid;
            var vol = sess.Vol;
            OriginalVolume entry;
            OriginalVolumes.TryGetValue(sid, out entry);
            // (under 1 % is inside the dead band below: not worth starting, only to let go and write the journal again)
            if (Math.Abs(factor - 1.0) < (entry == null ? 0.01 : 0.0005))
            {
                if (entry == null) return false;     // nothing to undo (a restore glide may still be finishing)
                double target = RestoreTarget(sid, entry.Volume);
                double cur;
                try { cur = vol.Get(); } catch { cur = target; }
                if (S.SmoothVolume && Math.Abs(cur - target) > 0.002)
                {
                    MoveVolume(sid, vol, cur, target);
                    Ramp r;
                    if (Ramps.TryGetValue(sid, out r)) r.Restore = true;
                }
                else
                {
                    Ramps.Remove(sid);
                    try { vol.Set((float)target); } catch { }
                }
                Settle(entry, target);
                OriginalVolumes.Remove(sid);
                lastSet.Remove(sid);
                lastFactor.Remove(sid);
                lastCheck.Remove(sid);
                activeTouched.Remove(sid);
                return true;
            }
            double previousFactor, checkedAt;
            if (entry != null && lastFactor.TryGetValue(sid, out previousFactor) && Math.Abs(previousFactor - factor) < 1e-4
                && !Ramps.ContainsKey(sid) && now - (lastCheck.TryGetValue(sid, out checkedAt) ? checkedAt : -1e9) < RecheckS)
            {
                double still;
                if (lastSet.TryGetValue(sid, out still)) entry.Note(still, now);
                return false;    // nothing changed since the last look; check the slider again shortly
            }
            double current;
            try { current = vol.Get(); } catch { return false; }
            lastCheck[sid] = now;
            bool dirty = false;
            if (entry == null)
            {
                // if we are still gliding back to the original volume, that original is the base
                Ramp ramp;
                double b = Ramps.TryGetValue(sid, out ramp) && ramp.Restore ? ramp.Target : current;
                entry = new OriginalVolume { Vol = vol, Base = b, Name = sess.Name, Pid = sess.Pid, Persistent = sess.Persistent };
                OriginalVolumes[sid] = entry;
                WriteSessionDiagnostic("ADJUST", sess.Pid, sess.Name, sid, current, "");
                dirty = true;
            }
            else
            {
                double last;
                bool hasLast = lastSet.TryGetValue(sid, out last);
                double prevFactor = lastFactor.TryGetValue(sid, out previousFactor) ? previousFactor : factor;
                if (entry.Muted && current <= 0.001) return false;
                if (hasLast && current <= 0.001 && last > 0.015 && prevFactor > 0.01)
                {
                    // Pulled to 0. As a base that would be useless: normalize would then see endless room to raise the
                    // app, and dividing by that gain when the slider comes back left a base of about 1 %.
                    entry.Muted = true;
                    Ramps.Remove(sid);
                    lastSet[sid] = current;
                    return true;
                }
                if (entry.Muted || (hasLast && Math.Abs(current - last) > 0.015 && prevFactor > 0.01))
                {
                    entry.Muted = false;
                    // The user moved the mixer slider while we were adjusting: adopt it as the new base. On a raised
                    // app the slider is the volume they want back, not that divided by our gain.
                    entry.Base = Math.Min(1.0, current / Math.Min(1.0, prevFactor));
                    dirty = true;
                }
            }
            double targetVolume = Math.Max(0.0, Math.Min(1.0, entry.Base * factor));
            // dead band of about 0.1 dB (an absolute step was several dB at low volumes and could leave a fade short)
            // (nobody hears a silent app move: no glide, and only steps of 0.5 dB)
            if (Math.Abs(current - targetVolume) > Math.Max(0.0003, targetVolume * (sess.Active ? 0.01 : 0.06))) current = MoveVolume(sid, vol, current, targetVolume, sess.Active);
            else Ramps.Remove(sid);
            lastSet[sid] = current;
            lastFactor[sid] = factor;
            entry.Note(current, now);
            entry.Note(targetVolume, now);
            return dirty;
        }

        /// <summary>Set a session volume. With smooth mode on, glide there in small steps until the next tick instead of
        /// jumping once per tick (the jumps can be heard as clicks). Returns the value set now.</summary>
        double MoveVolume(string sid, IVolume vol, double current, double target, bool heard = true)
        {
            if (!S.SmoothVolume || !heard)
            {
                Ramps.Remove(sid);
                try { vol.Set((float)target); return target; }
                catch { return current; }
            }
            Ramp ramp;
            if (Ramps.TryGetValue(sid, out ramp) && Math.Abs(ramp.Target - target) < 0.0005) return current;   // already gliding
            // a big cut on loud sound "thumps" if it is over in a few steps: give it up to 0.15 s (5 ms per dB)
            double cutDb = target < current && target > 0.0001 ? 20.0 * Math.Log10(current / target) : (target < current ? 30.0 : 0.0);
            double dur = Math.Max(RampS, Math.Min(MaxRampS, cutDb * 0.005));
            Ramps[sid] = new Ramp { Vol = vol, Start = current, Target = target, T0 = Now(), Dur = dur, Written = current };
            if (rampJob == null) { FineTimer(true); rampJob = Schedule(RampStepMs, RampStep); }
            return current;
        }

        public void RampStep()
        {
            rampJob = null;
            if (!Running) { Ramps.Clear(); FineTimer(false); return; }
            double now = Now();
            foreach (var kv in Ramps.ToList())
            {
                var ramp = kv.Value;
                double progress = Math.Min(1.0, (now - ramp.T0) / ramp.Dur);
                double value = ramp.Start + (ramp.Target - ramp.Start) * progress;
                if (Math.Abs(value - ramp.Written) >= 0.0005 || progress >= 1.0)
                {
                    try
                    {
                        // the user moved the slider mid-glide: theirs wins (the next tick adopts it)
                        if (Math.Abs(ramp.Vol.Get() - ramp.Written) > 0.015) { Ramps.Remove(kv.Key); continue; }
                        ramp.Vol.Set((float)value);
                        ramp.Written = value;
                    }
                    catch { Ramps.Remove(kv.Key); continue; }
                }
                if (lastSet.ContainsKey(kv.Key)) lastSet[kv.Key] = value;
                if (progress >= 1.0) Ramps.Remove(kv.Key);
            }
            if (Ramps.Count > 0) rampJob = Schedule(RampStepMs, RampStep);
            else FineTimer(false);
        }

        /// <summary>The volume the user set for this session (before our adjustment).</summary>
        double SessionBaseVolume(SessionEntry sess, double now)
        {
            OriginalVolume entry;
            if (OriginalVolumes.TryGetValue(sess.Sid, out entry)) return entry.Base;
            KeyValuePair<double, double> cached;
            if (baseCache.TryGetValue(sess.Sid, out cached) && now - cached.Value < 1.0) return cached.Key;
            double value;
            try { value = sess.Vol.Get(); } catch { value = 1.0; }
            baseCache[sess.Sid] = new KeyValuePair<double, double>(value, now);
            return value;
        }

        double RestoreTarget(string sid, double original)
        {
            if (S.RestoreMode == "fixed" && activeTouched.Contains(sid)) return S.RestoreVolume / 100.0;
            return original;
        }

        /// <summary>Remember to put an app's volume back when it (or its device) appears again. One per app session
        /// identity, so a journal never grows with every close.</summary>
        void AddPending(string sid, OriginalVolume entry, double volume)
        {
            string name = entry.Name, persistent = entry.Persistent;
            string ncf = AppInfo.Fold(name);
            PendingRestore.RemoveAll(i => AppInfo.Fold(JStr(i, "process_name")) == ncf &&
                                          (JStr(i, "instance_id") == sid || (persistent != "" && JStr(i, "persistent_id") == persistent)));
            PendingRestore.Add(new Dictionary<string, object> {
                { "instance_id", sid }, { "process_name", name }, { "persistent_id", persistent },
                { "volume", volume }, { "low", entry.Low }, { "high", entry.High }, { "saved_at", Clock.UnixNow } });
            if (PendingRestore.Count > PendingMost) PendingRestore.Remove(PendingRestore.First(i => !i.ContainsKey("master_db")));
        }

        /// <summary>An app's volume was just put back, but Windows may still open its next stream at the one we had set.</summary>
        void Settle(OriginalVolume entry, double volume)
        {
            if (!string.IsNullOrEmpty(entry.Persistent) && !entry.Muted)
                settled[entry.Persistent] = new Settled { Volume = volume, Low = entry.Low, High = entry.High, Until = Now() + StoreS };
        }

        /// <summary>Put a stream that just opened at a volume of ours back to the user's. One the user has set since is left alone.</summary>
        bool PutBack(SessionEntry sess, Settled was)
        {
            settled[sess.Persistent] = was;
            double current = sess.Vol.Get();
            if (was.High >= was.Low && (current < was.Low - 0.015 || current > was.High + 0.015)) return false;
            sess.Vol.Set((float)was.Volume);
            WriteSessionDiagnostic("RECOVER", sess.Pid, sess.Name, sess.Sid, was.Volume, "opened at " + current.ToString("F4", CultureInfo.InvariantCulture));
            return true;
        }

        /// <summary>(records of older versions and of a crash have no range: always put back)</summary>
        Settled FromJournal(Dictionary<string, object> item)
        {
            return new Settled { Volume = JNum(item, "volume", 1.0), Low = JNum(item, "low", 0.0), High = JNum(item, "high", 1.0), Until = Now() + StoreS };
        }

        /// <summary>What a new stream of an app put back a moment ago should have, or null.</summary>
        Settled JustPutBack(SessionEntry sess, IEnumerable<SessionEntry> before)
        {
            Settled was;
            if (string.IsNullOrEmpty(sess.Persistent) || !settled.TryGetValue(sess.Persistent, out was) || Now() > was.Until) return null;
            // the user may have moved the slider of the stream that was open already
            var other = before.FirstOrDefault(x => x.Persistent == sess.Persistent && !Ramps.ContainsKey(x.Sid));
            if (other != null) { try { was.Volume = other.Vol.Get(); } catch { } }
            return was;
        }

        public bool WaitingToPutBack { get { return PendingRestore.Count > 0 || settled.Count > 0; } }

        /// <summary>Put every lowered session back. One whose app already quit (e.g. Windows closed the game a moment
        /// before this program while shutting down) does not keep the volume, so it is put back at its next start.</summary>
        void PutBackAll(bool toRestoreTarget)
        {
            HashSet<string> live = null;
            if (OriginalVolumes.Count > 0)
            {
                try { live = new HashSet<string>(GetScanner().Scan().Select(x => x.Sid)); } catch { }
            }
            foreach (var kv in OriginalVolumes.ToList())
            {
                var e = kv.Value;
                double target = toRestoreTarget ? RestoreTarget(kv.Key, e.Volume) : e.Volume;
                bool ok;
                try { e.Vol.Set((float)target); ok = true; } catch { ok = false; }
                Settle(e, target);
                if (!ok || live == null || !live.Contains(kv.Key))
                {
                    AddPending(kv.Key, e, target);
                    WriteSessionDiagnostic("VANISHED", e.Pid, e.Name, kv.Key, target, "closed before this program: put back at its next start");
                }
            }
        }

        /// <summary>Glides back to the user's volume are no longer in OriginalVolumes: finish them instead of stopping halfway.</summary>
        void FinishGlides()
        {
            foreach (var r in Ramps.Values.Where(r => r.Restore)) { try { r.Vol.Set((float)r.Target); } catch { } }
            Ramps.Clear();
        }

        public void Restore()
        {
            FinishGlides();
            ReleaseMaster();
            RestoreMasters();
            PutBackAll(false);
            OriginalVolumes.Clear();
            lastSet.Clear();
            lastFactor.Clear();
            lastCheck.Clear();
            activeTouched.Clear();
            SaveRecoveryJournal();
        }

        public void FinishRestore()
        {
            FinishGlides();
            ReleaseMaster();
            RestoreMasters();
            TriggerBoost = 0.0;
            PutBackAll(true);
            OriginalVolumes.Clear();
            lastSet.Clear();
            lastFactor.Clear();
            lastCheck.Clear();
            activeTouched.Clear();
            SaveRecoveryJournal();
        }

        // ── diagnostics ──
        void WriteSessionDiagnostic(string action, int pid, string name, string sid, double? volume, string detail)
        {
            string key = action + "|" + pid + "|" + sid;
            if (!loggedSessions.Add(key)) return;
            loggedOrder.Enqueue(key);
            if (loggedOrder.Count > 500) loggedSessions.Remove(loggedOrder.Dequeue());
            string vt = volume.HasValue ? volume.Value.ToString("F4", CultureInfo.InvariantCulture) : "unknown";
            WriteDiagnostic(action, string.Format("pid={0} app='{1}' volume={2} session='{3}' {4}", pid, name, vt, sid, detail));
        }

        public void WriteDiagnostic(string action, string details)
        {
            DiagnosticLines.Add(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " [" + action + "] " + details);
            if (DiagnosticLines.Count > 500) DiagnosticLines.RemoveAt(0);
        }
    }
}
