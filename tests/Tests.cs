// Engine/settings/DSP tests: the real AudioEngine driven by a fake clock, fake sessions and fake meters
// (ported from the Python test suite). Nothing here touches real audio; settings go to a test registry key.
using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Win32;

namespace SoundBalancer.Tests
{
    class TestFailed : Exception { public TestFailed(string m) : base(m) { } }

    static class A
    {
        public static void True(bool c, string what = "") { if (!c) throw new TestFailed("expected true " + what); }
        public static void False(bool c, string what = "") { if (c) throw new TestFailed("expected false " + what); }
        public static void Near(double actual, double expected, double delta, string what = "")
        {
            if (double.IsNaN(actual) || Math.Abs(actual - expected) > delta)
                throw new TestFailed(string.Format("{0}: {1} is not within {2} of {3}", what, actual, delta, expected));
        }
        public static void Places(double actual, double expected, int places, string what = "")
        {
            if (Math.Round(actual - expected, places) != 0)
                throw new TestFailed(string.Format("{0}: {1} != {2} to {3} places", what, actual, expected, places));
        }
        public static void Eq<T>(T actual, T expected, string what = "")
        {
            if (!Equals(actual, expected)) throw new TestFailed(string.Format("{0}: {1} != {2}", what, actual, expected));
        }
        public static void Less(double a, double b, string what = "") { if (!(a < b)) throw new TestFailed(string.Format("{0}: {1} !< {2}", what, a, b)); }
        public static void Greater(double a, double b, string what = "") { if (!(a > b)) throw new TestFailed(string.Format("{0}: {1} !> {2}", what, a, b)); }
    }

    class FakeClock { public double T = 1000.0; }

    class FakeVolume : IVolume
    {
        readonly FakeClock clock;
        public double V;
        public List<TimedValue> Log = new List<TimedValue>();
        public int Reads;
        public bool Broken;
        /// <summary>The app has closed: like real Windows, a volume set now is accepted without an error but not
        /// remembered, so the app opens next time at the volume it had when it closed.</summary>
        public bool Expired;

        public FakeVolume(FakeClock clock, double value)
        {
            this.clock = clock;
            V = value;
            Log.Add(new TimedValue(clock.T, value));
        }

        public float Get()
        {
            if (Broken) throw new InvalidOperationException("device invalidated");
            Reads++;
            return (float)V;
        }

        public void Set(float value)
        {
            if (Broken) throw new InvalidOperationException("device invalidated");
            if (Expired) return;
            V = value;
            Log.Add(new TimedValue(clock.T, value));
        }

        public double GainDbAt(double t)
        {
            double value = Log[0].V;
            foreach (var p in Log) { if (p.T <= t) value = p.V; else break; }
            return value > 0 ? 20 * Math.Log10(value) : -120.0;
        }
    }

    class FakeScanner : ISessionScanner
    {
        public List<SessionEntry> Sessions = new List<SessionEntry>();
        public double? Own = 1.0;
        public bool Throw;
        public List<SessionEntry> Scan()
        {
            if (Throw) throw new System.Runtime.InteropServices.COMException("audio service restarting");
            return Sessions.ToList();
        }
        public double? OwnVolume { get { return Own; } }
        public string DefaultId;
        public string DefaultDevice { get { return DefaultId; } }
    }

    /// <summary>Post-fader meter: source level + applied volume, seen `lag` late, averaged over `window`,
    /// scaled by this program's own mixer volume like the real capture.</summary>
    class FakeMeter : ILevelSource, IDeepLevel
    {
        public double DeepLevelDb
        {
            get
            {
                if (SourceDb <= -60) return KWeightedMeter.DeepFloorDb;
                double l = Raw();
                return Math.Max(KWeightedMeter.DeepFloorDb, l);
            }
        }
        readonly FakeClock clock;
        readonly FakeVolume volume;
        readonly FakeScanner scanner;
        public double SourceDb, Lag, Window;
        public bool PreFader;      // like Wuthering Waves: the meter hears the app before its session volume

        public FakeMeter(FakeClock clock, FakeVolume volume, double sourceDb, double lag, double window, FakeScanner scanner)
        {
            this.clock = clock; this.volume = volume; SourceDb = sourceDb; Lag = lag; Window = window; this.scanner = scanner;
        }

        public double LevelDb
        {
            get { return SourceDb <= -60 ? -60.0 : Math.Max(-60.0, Raw()); }
        }

        double Raw()
        {
            {
                double end = clock.T - Lag;
                double gain;
                if (Window <= 0) gain = volume.GainDbAt(end);
                else
                {
                    int steps = 20;
                    double power = 0;
                    for (int i = 0; i < steps; i++) power += Math.Pow(10, volume.GainDbAt(end - Window * (i + 0.5) / steps) / 10);
                    gain = 10 * Math.Log10(power / steps);
                }
                double own = scanner != null && scanner.Own.HasValue && scanner.Own.Value > 0 ? scanner.Own.Value : 1.0;
                return SourceDb + (PreFader ? 0.0 : gain) + 20 * Math.Log10(own);
            }
        }
        public bool Alive { get { return true; } }
        public bool IsProcess { get { return true; } }
        public void Stop() { }
    }

    class FakeTrigger : ILevelSource
    {
        public double Level;
        public bool Throw;
        public FakeTrigger(double level = -60.0) { Level = level; }
        public double LevelDb { get { if (Throw) throw new InvalidOperationException("capture died"); return Level; } }
        public bool Alive { get { return true; } }
        public bool IsProcess { get { return false; } }
        public void Stop() { }
    }

    class FakeMaster : IMasterVolume
    {
        public double Db = -20.0;
        public List<double> Log = new List<double>();
        public string DeviceId { get { return "dev"; } }
        public double MinDb { get { return -96.0; } }
        public double MaxDb { get { return 0.0; } }
        public bool Broken;
        public double GetDb() { if (Broken) throw new InvalidOperationException("device invalidated"); return Db; }
        public void SetDb(double value) { if (Broken) throw new InvalidOperationException("device invalidated"); Db = Math.Max(MinDb, Math.Min(MaxDb, value)); Log.Add(Db); }
    }

    class Harness : AudioEngine
    {
        public const string TestKey = @"Software\SoundBalancerCsUnitTest";
        public readonly FakeClock ClockF = new FakeClock();
        readonly List<KeyValuePair<double, Action>> jobs = new List<KeyValuePair<double, Action>>();
        public FakeScanner Scanner = new FakeScanner();
        public Dictionary<int, KeyValuePair<string, ILevelSource>> Meters = new Dictionary<int, KeyValuePair<string, ILevelSource>>();
        public List<TriggerTarget> Triggers = new List<TriggerTarget>();
        public List<string> Statuses = new List<string>();
        public int Saves;
        public FakeMaster FakeMasterVol = new FakeMaster();
        public bool FreezeFamily;

        public Harness(Action<Settings> setup = null, bool wipe = true)
        {
            if (wipe) Wipe();
            var s = Config.Sanitize(null);
            s.DefaultTarget.ActiveOn = false;
            s.DefaultTarget.AgcOn = false;
            if (setup != null) setup(s);
            InitEngine(s, TestKey);
            FixedLatencyS = 0.0;
            ProbeEnabled = false;   // the wiggle would move every exact volume; its own tests turn it on
            MeterWindowS = 0.0;
            scanner = Scanner;
            Running = true;
        }

        public static void Wipe()
        {
            try { Registry.CurrentUser.DeleteSubKeyTree(TestKey, false); } catch { }
        }

        public override double Now() { return ClockF.T; }
        public bool Unplugged;       // the output device is gone: opening it, and the object already open, fail
        public int MasterOpens;
        public override IMasterVolume MasterFactory()
        {
            MasterOpens++;
            if (Unplugged) throw new InvalidOperationException("no device");
            return FakeMasterVol;
        }
        public override IMasterVolume OpenMaster(string id) { if (id != "dev") throw new InvalidOperationException("other device"); return MasterFactory(); }
        public override ISessionScanner GetScanner() { return Scanner; }
        protected override object Schedule(int ms, Action action)
        {
            jobs.Add(new KeyValuePair<double, Action>(ClockF.T + ms / 1000.0, action));
            return jobs.Count;
        }
        public override void SetStatus(string text) { Statuses.Add(text); }
        public override void RequestSave() { Saves++; }
        public override void SyncTriggerCaptures(double now) { TriggerTargets = Triggers.ToList(); }
        public override void RefreshProtectedPids(double now) { }
        public override void SyncSelfCaptures(HashSet<string> wanted)
        {
            SelfCaptures = Meters.Where(m => wanted.Contains(m.Value.Key)).ToDictionary(m => m.Key, m => m.Value);
        }

        public FakeVolume AddApp(string name, int pid, out FakeMeter meter, double volume = 1.0, double sourceDb = -30.0,
                                 double lag = 0.0, double window = 0.0, string sid = null)
        {
            var vol = new FakeVolume(ClockF, volume);
            meter = new FakeMeter(ClockF, vol, sourceDb, lag, window, Scanner);
            Scanner.Sessions.Add(new SessionEntry { Sid = sid ?? ("sid-" + name), Pid = pid, Name = name, Ncf = name.ToLowerInvariant(),
                                                    Persistent = "p-" + name, Device = "dev", Vol = vol });
            Meters[pid] = new KeyValuePair<string, ILevelSource>(name.ToLowerInvariant(), meter);
            return vol;
        }

        public FakeVolume AddApp(string name, int pid, double volume = 1.0, double sourceDb = -30.0)
        {
            FakeMeter m;
            return AddApp(name, pid, out m, volume, sourceDb);
        }

        public TargetCfg Target(string name, Action<TargetCfg> values = null)
        {
            var t = new TargetCfg { Name = name, ActiveOn = false, AgcOn = false, AgcReleaseMs = S.AgcReleaseMs };
            if (values != null) values(t);
            S.TargetApps.Add(t);
            return t;
        }

        public FakeTrigger Discord(double threshold = -36.0, double level = -60.0)
        {
            var cfg = new TriggerCfg { Name = "Discord.exe", Title = "", Threshold = threshold };
            S.TriggerApps = new List<TriggerCfg> { cfg };
            var trig = new FakeTrigger(level);
            Triggers = new List<TriggerTarget> { new TriggerTarget(cfg, 1, trig) };
            return trig;
        }

        /// <summary>Advance the clock, running ticks every dt and scheduled ramp steps in between.</summary>
        public void Run(double seconds, double dt = 0.05, double step = 0.01)
        {
            double end = ClockF.T + seconds;
            double nextTick = ClockF.T + dt;
            while (ClockF.T < end - 1e-9)
            {
                ClockF.T = Math.Round(ClockF.T + step, 6);
                var due = jobs.Where(j => j.Key <= ClockF.T + 1e-9).ToList();
                jobs.RemoveAll(j => j.Key <= ClockF.T + 1e-9);
                foreach (var j in due) j.Value();
                if (ClockF.T >= nextTick - 1e-9)
                {
                    Tick(ClockF.T, dt);
                    nextTick += dt;
                }
            }
        }

        public AppState St(string ncf) { return State[ncf]; }

        /// <summary>The app quits. Windows keeps the volume it had at that moment for its next start.</summary>
        public double CloseApp(string name)
        {
            var gone = Scanner.Sessions.Where(x => x.Name == name).ToList();
            foreach (var x in gone) { Scanner.Sessions.Remove(x); Meters.Remove(x.Pid); ((FakeVolume)x.Vol).Expired = true; }
            return gone.Count > 0 ? ((FakeVolume)gone[0].Vol).V : 1.0;
        }
    }

    // ── fakes for the session list (managed stand-ins for the Core Audio objects) ──
    class RealSync : AudioEngine {
      public override ILevelSource MakeCapture(int pid) { return new FakeTrigger(-20); }
    }
    class NeverStarts : AudioEngine {
      public override ILevelSource MakeCapture(int pid) { return new LoudnessCapture(pid, "lufs"); }     // dead before it ever ran
    }
    class FEnum : IAudioSessionEnumerator { public FCtl C; public void GetCount(out int n){n=1;} public void GetSession(int i,out IAudioSessionControl2 s){s=C;} }
    class FMgr : IAudioSessionManager2 { public bool Fail; public FCtl C=new FCtl();
      public void GetAudioSessionControl(IntPtr a,int b,out IntPtr c){c=IntPtr.Zero;} public void GetSimpleAudioVolume(IntPtr a,int b,out IntPtr c){c=IntPtr.Zero;}
      public void GetSessionEnumerator(out IAudioSessionEnumerator s){ if(Fail) throw new Exception("service down"); s=new FEnum{C=C}; }
      public void RegisterSessionNotification(IAudioSessionNotification n){} public void UnregisterSessionNotification(IAudioSessionNotification n){}
      public void RegisterDuckNotification(string s,IntPtr n){} public void UnregisterDuckNotification(IntPtr n){} }
    class FCtl : IAudioSessionControl2 { public bool Fail;
      public void GetState(out int s){ if(Fail) throw new Exception("dead"); s=1;} public void GetDisplayName(out string n){n="";} public void SetDisplayName(string n,IntPtr e){}
      public void GetIconPath(out string p){p="";} public void SetIconPath(string p,IntPtr e){} public void GetGroupingParam(out Guid g){g=Guid.Empty;} public void SetGroupingParam(IntPtr g,IntPtr e){}
      public void RegisterAudioSessionNotification(IntPtr c){} public void UnregisterAudioSessionNotification(IntPtr c){}
      public void GetSessionIdentifier(out string i){i="p";} public void GetSessionInstanceIdentifier(out string i){i="sid";} public void GetProcessId(out int p){p=5;}
      public int IsSystemSoundsSession(){return 1;} public void SetDuckingPreference(bool o){} }
    class FDev : IMMDevice { public FEn E; public void Activate(ref Guid i,int c,IntPtr p,out object o){o=E.Mgr;} public void OpenPropertyStore(int a,out IntPtr p){p=IntPtr.Zero;} public void GetId(out string i){i="fake";} public void GetState(out int s){s=1;} }
    class FCol : IMMDeviceCollection { public FEn E; public void GetCount(out int n){n=1;} public void Item(int i,out IMMDevice d){d=new FDev{E=E};} }
    class FEn : IMMDeviceEnumerator { public FMgr Mgr=new FMgr();
      public void EnumAudioEndpoints(int f,int s,out IMMDeviceCollection d){d=new FCol{E=this};} public void GetDefaultAudioEndpoint(int f,int r,out IMMDevice e){e=new FDev{E=this};}
      public void GetDevice(string i,out IMMDevice d){d=new FDev{E=this};} public void RegisterEndpointNotificationCallback(IntPtr c){} public void UnregisterEndpointNotificationCallback(IntPtr c){} }

    static class Program
    {
        static double Db(double v) { return 20 * Math.Log10(v); }

        static readonly List<KeyValuePair<string, Action>> tests = new List<KeyValuePair<string, Action>>();
        static void T(string name, Action body) { tests.Add(new KeyValuePair<string, Action>(name, body)); }

        static int Main(string[] args)
        {
            if (args.Length > 0) { System.Threading.Thread.Sleep(20000); return 0; }     // the running exe of the update test
            // ── updates ──
            T("update found, compared and refused", () =>
            {
                string at = "https://github.com/qstluh16/SoundBalancer/releases/download/v1.10.0/a.exe";
                Func<string, string, string> json = (url, digest) => "{\"tag_name\":\"v1.10.0\",\"assets\":[{\"browser_download_url\":\"x.txt\",\"size\":1},{\"browser_download_url\":\"" +
                    url + "\",\"size\":7,\"digest\":" + digest + "}]}";
                var r = Updater.Newer(json(at, "\"sha256:ab\""), "1.9.3");
                A.Eq(r.Version + r.Url + r.Sha + r.Size, "1.10.0" + at + "ab7");
                A.True(Updater.Newer(json(at, "\"sha256:ab\""), "1.10.0") == null, "same version");
                A.True(Updater.Newer(json(at, "\"sha256:ab\""), "2.0.0") == null, "older on GitHub");
                foreach (string bad in new[] { json(at, "null"), json("https://example.com/a.exe", "\"sha256:ab\"") })
                {
                    bool threw = false;
                    try { Updater.Newer(bad, "1.0.0"); } catch (System.IO.InvalidDataException) { threw = true; }
                    A.True(threw, bad);
                }
            });
            T("update swaps a running exe", () =>
            {
                string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "sb_update_" + AppInfo.OwnPid);
                System.IO.Directory.CreateDirectory(dir);
                try
                {
                    foreach (string name in new[] { "앱 v1.2.5.exe", "app.exe" })
                    {
                        string exe = System.IO.Path.Combine(dir, name), now = System.IO.Path.Combine(dir, name.Replace("1.2.5", "1.3.0"));
                        System.IO.File.Copy(System.Reflection.Assembly.GetExecutingAssembly().Location, exe);
                        using (var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe, "--wait") { UseShellExecute = false }))
                        {
                            var olds = new List<string>();
                            A.Eq(Updater.Place(new byte[] { 1, 2 }, exe, "1.3.0", olds), now);
                            A.Eq(System.IO.File.ReadAllBytes(now).Length, 2);
                            A.Eq(string.Join("|", olds), name == "app.exe" ? exe + ".old" : exe);
                            A.True(System.IO.File.Exists(olds[0]), "the old one is kept until the new one runs");
                            p.Kill();
                            p.WaitForExit();
                        }
                    }
                }
                finally { System.IO.Directory.Delete(dir, true); }
            });

            // ── DSP ──
            T("knee", () =>
            {
                A.Near(Dsp.KneeGainReduction(-9, -20, 4, 0), 8.25, 1e-9);
                A.Near(Dsp.KneeGainReduction(-50, -50, 4, 6), 0.5625, 1e-9);
                A.Eq(Dsp.KneeGainReduction(-60, -20, 4, 6), 0.0);
                A.Near(Dsp.KneeGainReduction(0, -60, 100, 0), 60.0, 1e-9);     // above 10:1 is a limiter
            });
            T("windowed gain", () =>
            {
                var h = new List<TimedValue> { new TimedValue(0, 0), new TimedValue(1, -20) };
                A.Near(Dsp.WindowedGain(h, 0.9, 0, 0), 0, 1e-9);
                A.Near(Dsp.WindowedGain(h, 1.2, 0, 0.1), -20, 1e-9);
                A.Near(Dsp.WindowedGain(h, 1.05, 0, 0.1), 10 * Math.Log10((1 + 0.01) / 2), 1e-6);
            });
            T("latency estimator synthetic", () =>
            {
                var h = new List<TimedValue> { new TimedValue(0, 0), new TimedValue(1, -12) };
                var est = new LatencyEstimator(0.1, 0.05);
                var trace = Enumerable.Range(12, 20).Select(t => new TimedValue(t / 20.0, -30 + Dsp.WindowedGain(h, t / 20.0, 0.12, 0.1))).ToList();
                A.Near(est.Analyze(trace, h) ?? -1, 0.12, 0.011);
                var noisy = trace.Select((p, i) => new TimedValue(p.T, p.V + (i % 2 == 1 ? 5 : -5))).ToList();
                A.False(est.Analyze(noisy, h).HasValue, "noisy");
            });
            T("curves", () =>
            {
                A.Near(Dsp.Ease(0.5, "linear"), 0.5, 1e-12);
                A.Greater(Dsp.Ease(0.25, "fast"), 0.25);
                A.Less(Dsp.Ease(0.25, "slow"), 0.25);
                A.Less(Dsp.Ease(0.1, "smooth"), 0.1);
                A.Greater(Dsp.Ease(0.9, "smooth"), 0.9);
                foreach (string c in AppInfo.Curves) { A.Eq(Dsp.Ease(0, c), 0.0); A.Eq(Dsp.Ease(1, c), 1.0); }
            });
            T("K-weighting reference levels", () =>
            {
                Func<double, double, double, double, bool, double> tone = (freq, amp, left, right, weighted) =>
                {
                    var m = new KWeightedMeter(2, weighted: weighted);
                    int n = 48000 * 2;
                    var buf = new float[n * 2];
                    for (int i = 0; i < n; i++)
                    {
                        double s = amp * Math.Sin(2 * Math.PI * freq * i / 48000.0);
                        buf[2 * i] = (float)(s * left);
                        buf[2 * i + 1] = (float)(s * right);
                    }
                    var e = new List<double>();
                    m.Feed(buf, n, e);
                    return e.Skip(4).Average();     // skip the filters' settling
                };
                A.Near(KWeightedMeter.EnergyToLufs(tone(997, 1.0, 1, 1, true)), 0.0, 0.05, "997 Hz stereo");
                A.Near(KWeightedMeter.EnergyToLufs(tone(997, 1.0, 1, 0, true)), -3.01, 0.05, "997 Hz one channel");
                double bass = KWeightedMeter.EnergyToLufs(tone(50, 0.5, 1, 1, true));
                double mid = KWeightedMeter.EnergyToLufs(tone(1000, 0.5, 1, 1, true));
                A.Less(bass, mid - 3, "bass counts less");
                A.Near(KWeightedMeter.EnergyToRmsDb(tone(440, 0.5, 1, 1, false), 2), -9.03, 0.05, "rms");
            });

            // ── typed numbers ──
            T("a positive number typed into a level box means the negative one", () =>
            {
                var c = System.Globalization.CultureInfo.InvariantCulture;
                double v;
                A.True(Config.ParseTyped("20", true, c, out v)); A.Eq(v, -20.0, "20 -> -20");
                A.True(Config.ParseTyped(" -35 ", true, c, out v)); A.Eq(v, -35.0, "already negative");
                A.True(Config.ParseTyped("0", true, c, out v)); A.Eq(v, 0.0, "zero");
                A.True(Config.ParseTyped("12.5", true, c, out v)); A.Eq(v, -12.5, "decimal");
                A.True(Config.ParseTyped("20", false, c, out v)); A.Eq(v, 20.0, "boxes that take positive values keep them");
                A.False(Config.ParseTyped("", true, c, out v), "empty");
                A.False(Config.ParseTyped("-", true, c, out v), "just a minus while typing");
                A.False(Config.ParseTyped("abc", true, c, out v), "text");
                A.False(Config.ParseTyped("NaN", true, c, out v), "NaN");
                A.False(Config.ParseTyped("Infinity", true, c, out v), "infinity");
            });

            // ── settings ──
            T("defaults", () =>
            {
                var s = Config.Sanitize(null);
                A.Eq(s.MeasureMode, "lufs");
                A.True(s.DefaultTarget.AgcOn, "normalize covers every app once switched on");
                A.Eq(s.AgcReleaseMs, 1500);
                A.False(s.AgcEnabled, "normalize itself starts off");
                A.False(s.AgcMasterBoost);
            });
            T("bad values clamped", () =>
            {
                var s = Config.Sanitize(new Dictionary<string, object> { { "agc_release", 99999 }, { "agc_gate_db", "-90" },
                    { "measure_mode", "nonsense" }, { "active_style", "x" }, { "restore_volume", -5 } });
                A.Eq(s.AgcReleaseMs, 12000);
                A.Eq(Config.Sanitize(new Dictionary<string, object> { { "agc_release", 0 } }).AgcReleaseMs, 375);
                A.Eq(Config.Sanitize(new Dictionary<string, object> { { "agc_release_ms", 99999 } }).AgcReleaseMs, 15000);
                A.Eq(s.AgcGateDb, -60.0);
                A.Eq(s.MeasureMode, "lufs");
                A.Eq(s.ActiveStyle, "duck");
                A.Eq(s.RestoreVolume, 0);
            });
            T("migrate 1.15", () =>
            {
                var s = Config.Sanitize(new Dictionary<string, object> { { "duck_percent", 25 }, { "threshold_dbfs", -35 },
                    { "trigger_name", "Discord.exe" }, { "trigger_title", "친구" } });
                A.Eq(s.DefaultTarget.ActivePercent, 25);
                A.Eq(s.TriggerApps.Count, 1);
                A.Eq(s.TriggerApps[0].Title, "친구");
                A.Eq(s.TriggerApps[0].Threshold, -35.0);
            });
            T("migrate 2.0 compressor modes", () =>
            {
                var apps = new[] { "{\"name\": \"Game.exe\", \"threshold\": -22, \"ratio\": 6, \"enabled\": true}" };
                var own = Config.Sanitize(new Dictionary<string, object> { { "control_mode", "compressor" }, { "comp_source", "self" }, { "comp_apps", apps } });
                A.Eq(own.TargetApps[0].Name, "Game.exe");
                var side = Config.Sanitize(new Dictionary<string, object> { { "control_mode", "compressor" }, { "comp_source", "trigger" }, { "comp_apps", apps } });
                A.Eq(side.ActiveStyle, "comp");
                A.Eq(side.TargetApps[0].ActiveRatio, 6.0);
            });
            T("settings from 3.4", () =>
            {
                var s = Config.Sanitize(new Dictionary<string, object> { { "passive_enabled", 1 }, { "comp_knee_db", 6 },
                    { "target_apps", new[] { "{\"name\": \"Game.exe\", \"passive_on\": true, \"passive_threshold\": -20, \"agc_on\": true, \"agc_target\": -18}" } } });
                var t = s.TargetApps[0];
                A.Eq(t.Name, "Game.exe"); A.True(t.ActiveOn); A.Eq(t.ActiveThreshold, -30.0); A.Eq(t.ActiveRatio, 4.0);
                A.Eq(t.ActivePercent, 30); A.True(t.AgcOn); A.Eq(t.AgcTarget, -18.0);
            });
            T("registry round trip", () =>
            {
                Harness.Wipe();
                var s = Config.Sanitize(null);
                s.TargetApps.Add(new TargetCfg { Name = "Spotify.exe", AgcTarget = -18 });
                s.TriggerApps.Add(new TriggerCfg { Name = AppInfo.MicName, Threshold = -45.0 });
                s.AgcGateDb = -42.0;
                s.LatencyMs = 73; s.LatencySamples = 5;
                s.AgcReleaseMs = 0;
                A.False(s.DarkMode, "light unless asked"); s.DarkMode = true;
                Config.Write(s, Harness.TestKey);
                var back = Config.Load(Harness.TestKey);
                A.Eq(back.TargetApps[0].AgcTarget, -18.0);
                A.Eq(back.TriggerApps[0].Name, AppInfo.MicName);
                A.Eq(back.AgcGateDb, -42.0);
                A.Eq(back.LatencyMs, 73); A.Eq(back.LatencySamples, 5);
                A.Eq(back.AgcReleaseMs, 0);
                A.True(back.DarkMode);
                // the stored types are the Python build's (it must still be able to read them)
                using (var key = Registry.CurrentUser.OpenSubKey(Harness.TestKey))
                {
                    A.Eq(key.GetValueKind("agc_gate_db"), RegistryValueKind.String);
                    A.Eq((string)key.GetValue("agc_gate_db"), "-42.0");
                    A.Eq(key.GetValueKind("target_apps"), RegistryValueKind.MultiString);
                    A.Eq(key.GetValueKind("agc_enabled"), RegistryValueKind.DWord);
                    A.Eq(key.GetValueKind("default_target"), RegistryValueKind.String);
                }
                Harness.Wipe();
            });
            T("release steps 2-7 become the same speed in ms", () =>
            {
                for (int step = 2; step <= 7; step++)
                {
                    Harness.Wipe();
                    using (var key = Registry.CurrentUser.CreateSubKey(Harness.TestKey))
                    {
                        key.SetValue("agc_release", step, RegistryValueKind.DWord);
                        key.SetValue("default_target", "{\"agc_on\": false}", RegistryValueKind.String);
                        key.SetValue("target_apps", new[] { "{\"name\": \"Music.exe\"}" }, RegistryValueKind.MultiString);
                    }
                    var s = Config.Load(Harness.TestKey);
                    A.Near(AudioEngine.NormDecayS(s.AgcReleaseMs), 1.5 * Math.Pow(2, step - 4), 1e-9, "decay as before");
                    A.Near(AudioEngine.NormUpRate(s.AgcReleaseMs), 5.0 * Math.Pow(2, 4 - step), 1e-9, "rate as before");
                    s.AgcReleaseMs = 2300;
                    Config.Write(s, Harness.TestKey);
                    s = Config.Load(Harness.TestKey);
                    A.Eq(s.AgcReleaseMs, 2300, "ms wins over the old step");
                    A.False(s.DefaultTarget.AgcOn, "other apps stay switched off");
                }
                Harness.Wipe();
            });
            T("settings from 4.x: normalize on for other apps, old measurements left in the registry", () =>
            {
                Harness.Wipe();
                using (var key = Registry.CurrentUser.CreateSubKey(Harness.TestKey))
                {
                    key.SetValue("agc_enabled", 1, RegistryValueKind.DWord);
                    key.SetValue("agc_measure_s", 180, RegistryValueKind.DWord);
                    key.SetValue("agc_profiles", "{\"game.exe\": {\"h\": {\"100\": 3.5}, \"done\": true}}", RegistryValueKind.String);
                    key.SetValue("default_target", "{\"agc_on\": false, \"agc_target\": -22}", RegistryValueKind.String);
                    key.SetValue("target_apps", new[] { "{\"name\": \"Music.exe\", \"agc_on\": false, \"agc_ref\": \"loud\"}" }, RegistryValueKind.MultiString);
                }
                var s = Config.Load(Harness.TestKey);
                A.True(s.AgcEnabled, "the switch stays as it was");
                A.True(s.DefaultTarget.AgcOn, "other apps: on");
                A.Eq(s.DefaultTarget.AgcTarget, -22.0, "target kept");
                A.False(s.TargetApps[0].AgcOn, "an app the user switched off stays off");
                Config.Write(s, Harness.TestKey);
                var again = Config.Load(Harness.TestKey);
                again.DefaultTarget.AgcOn = false;
                Config.Write(again, Harness.TestKey);
                A.False(Config.Load(Harness.TestKey).DefaultTarget.AgcOn, "switching it off later sticks");
                using (var key = Registry.CurrentUser.OpenSubKey(Harness.TestKey))
                    A.True(key.GetValue("agc_profiles") != null, "old measurements are not deleted (an older build can still use them)");
                Harness.Wipe();
            });
            T("journal round trip", () =>
            {
                Config.WriteJournal(new List<Dictionary<string, object>> { new Dictionary<string, object> { { "instance_id", "a" }, { "process_name", "x.exe" }, { "volume", 0.4 } } }, Harness.TestKey);
                double v;
                Config.TryDouble(Config.LoadJournal(Harness.TestKey)[0]["volume"], out v);
                A.Near(v, 0.4, 1e-9);
                Harness.Wipe();
            });

            // ── ducking ──
            Func<Action<Settings>, Harness> duck = extra => new Harness(s =>
            {
                s.ActiveEnabled = true; s.SmoothVolume = false; s.ShortSoundIgnoreMs = 0; s.DuckFadeMs = 0; s.RestoreFadeMs = 0;
                if (extra != null) extra(s);
            });
            T("size-proportional ducking", () =>
            {
                var h = duck(s => { s.ActiveStyle = "comp"; s.RestoreHoldMs = 1000; s.ActiveAttackMs = 20; s.ActiveReleaseMs = 150; s.DuckKneeDb = 0; });
                var trig = h.Discord();
                h.Target("Spotify.exe", t => { t.ActiveOn = true; t.ActiveThreshold = -50; t.ActiveRatio = 4; });
                FakeMeter meter;
                var vol = h.AddApp("Spotify.exe", 42, out meter, sourceDb: -30);
                h.Run(1); A.Near(vol.V, 1.0, 1e-6);
                trig.Level = -40; h.Run(1); A.Near(vol.V, 1.0, 1e-6);
                trig.Level = -30; h.Run(1);
                A.Near(h.St("spotify.exe").ActiveGr, 15.0, 0.15, "gr");
                A.Near(h.St("spotify.exe").Input, -30.0, 0.2, "own level");
                meter.SourceDb = -45; h.Run(1); A.Near(h.St("spotify.exe").ActiveGr, 3.75, 0.15);
                meter.SourceDb = -55; h.Run(1); A.Less(h.St("spotify.exe").ActiveGr, 0.05);
            });
            T("return delay holds the floor", () =>
            {
                var h = duck(s => { s.ActiveStyle = "comp"; s.RestoreHoldMs = 1000; s.ActiveAttackMs = 20; s.ActiveReleaseMs = 150; s.DuckKneeDb = 0; });
                var trig = h.Discord();
                h.Target("Spotify.exe", t => { t.ActiveOn = true; t.ActiveThreshold = -50; t.ActiveRatio = 4; });
                h.AddApp("Spotify.exe", 42, sourceDb: -30);
                trig.Level = -30; h.Run(1);
                trig.Level = -60; h.Run(0.9); A.Greater(h.St("spotify.exe").ActiveGr, 14.5);
                h.Run(0.6); A.Less(h.St("spotify.exe").ActiveGr, 5.0);
            });
            T("size-proportional keeps the reduction while the app is silent", () =>
            {
                // the game paused while the friend kept talking: the next sound used to play at full volume
                var h = duck(s => { s.ActiveStyle = "comp"; s.RestoreHoldMs = 500; s.ActiveAttackMs = 1; s.ActiveReleaseMs = 500; s.DuckKneeDb = 0; });
                var trig = h.Discord();
                h.Target("Game.exe", t => { t.ActiveOn = true; t.ActiveThreshold = -40; t.ActiveRatio = 20; });
                FakeMeter m;
                var vol = h.AddApp("Game.exe", 42, out m, sourceDb: -20);
                trig.Level = -20; h.Run(1); A.Places(vol.V, 0.1, 3);
                m.SourceDb = -70; h.Run(1.5); A.Places(vol.V, 0.1, 3, "held through the pause");
                m.SourceDb = -45; h.Run(2); A.Greater(vol.V, 0.9, "a quiet (not silent) app is let go as before");
                trig.Level = -60; m.SourceDb = -70; h.Run(2); A.Places(vol.V, 1.0, 3, "back when the duck ends");
            });
            T("size-proportional attack/release 0 = immediate", () =>
            {
                var h = duck(s => { s.ActiveStyle = "comp"; s.RestoreHoldMs = 0; s.ActiveAttackMs = 0; s.ActiveReleaseMs = 0; s.DuckKneeDb = 0; });
                var trig = h.Discord();
                h.Target("Game.exe", t => { t.ActiveOn = true; t.ActiveThreshold = -40; t.ActiveRatio = 20; });
                var vol = h.AddApp("Game.exe", 42, sourceDb: -20);
                h.Run(0.5);
                trig.Level = -20; h.Run(0.15); A.Less(vol.V, 0.15, "down at once");
                trig.Level = -60; h.Run(0.15); A.Greater(vol.V, 0.95, "back at once");
            });
            T("size-proportional minimum volume", () =>
            {
                var h = duck(s => { s.ActiveStyle = "comp"; s.RestoreHoldMs = 500; s.ActiveAttackMs = 1; s.ActiveReleaseMs = 150; s.DuckKneeDb = 0; });
                var trig = h.Discord();
                var cfg = h.Target("Spotify.exe", t => { t.ActiveOn = true; t.ActiveThreshold = -40; t.ActiveRatio = 20; t.ActiveMinPercent = 20; });
                var vol = h.AddApp("Spotify.exe", 42, sourceDb: -14);
                trig.Level = -30; h.Run(1); A.Places(vol.V, 0.2, 3, "floor");
                trig.Level = -60; h.Run(0.3); A.Places(vol.V, 0.2, 3, "floor while holding");
                cfg.ActiveMinPercent = 0;
                trig.Level = -30; h.Run(1); A.Near(vol.V, 0.05, 0.002, "no floor at 0 %");
                var back = Config.SanitizeTarget(new TargetCfg { ActiveMinPercent = 35 }.ToJson());
                A.Eq(back.ActiveMinPercent, 35);
                A.Eq(Config.SanitizeTarget(new Dictionary<string, object>()).ActiveMinPercent, 0);   // older saved settings: no floor
            });
            T("app heard later than the learned delay is not over-ducked", () =>
            {
                // the meter shows this app 0.3 s late while 0.09 s was learned: ducked sound used to be read as loud (1 %)
                var h = new Harness(s => { s.ActiveEnabled = true; s.ActiveStyle = "comp"; s.SmoothVolume = true; s.ShortSoundIgnoreMs = 0;
                                           s.DuckFadeMs = 0; s.RestoreHoldMs = 500; s.ActiveAttackMs = 1; s.ActiveReleaseMs = 500; s.DuckKneeDb = 0; });
                h.FixedLatencyS = 0.09; h.MeterWindowS = LoudnessCapture.MeterWindowS;
                var trig = h.Discord();
                h.Target("Game.exe", t => { t.ActiveOn = true; t.ActiveThreshold = -40; t.ActiveRatio = 20; });
                FakeMeter m;
                var vol = h.AddApp("Game.exe", 42, out m, sourceDb: -20, lag: 0.3, window: LoudnessCapture.MeterWindowS);
                h.Run(2);
                double min = 1;
                for (int i = 0; i < 10; i++)
                {
                    trig.Level = -20;
                    for (int k = 0; k < 15; k++) { h.Run(0.1); min = Math.Min(min, vol.V); }
                    trig.Level = -60; h.Run(0.4);
                }
                A.Greater(min, 0.09, "never far below the 10 % the limiter asks for");
            });
            T("volume percent", () =>
            {
                var h = duck(s => { s.ActiveStyle = "duck"; s.RestoreHoldMs = 500; });
                var trig = h.Discord();
                h.Target("Spotify.exe", t => { t.ActiveOn = true; t.ActivePercent = 25; });
                var vol = h.AddApp("Spotify.exe", 42);
                trig.Level = -30; h.Run(0.3); A.Places(vol.V, 0.25, 3);
                trig.Level = -60; h.Run(0.3); A.Places(vol.V, 0.25, 3, "hold");
                h.Run(0.5); A.Places(vol.V, 1.0, 3);
            });
            T("changed values apply while running", () =>
            {
                foreach (bool smooth in new[] { false, true })
                {
                    var h = duck(s => { s.ActiveStyle = "duck"; s.RestoreHoldMs = 0; s.SmoothVolume = smooth; s.DuckFadeMs = 300; s.RestoreFadeMs = 300; });
                    var trig = h.Discord();
                    h.Target("Spotify.exe", t => { t.ActiveOn = true; t.ActivePercent = 50; });
                    h.S.DefaultTarget.ActiveOn = true; h.S.DefaultTarget.ActivePercent = 50;
                    var listed = h.AddApp("Spotify.exe", 42);
                    var other = h.AddApp("Game.exe", 43);
                    trig.Level = -20; h.Run(0.6);
                    A.Places(listed.V, 0.5, 2, "listed 50 %");
                    A.Places(other.V, 0.5, 2, "default 50 %");
                    h.S.TargetApps[0].ActivePercent = 10;
                    h.S.DefaultTarget.ActivePercent = 20;
                    h.Run(0.6);
                    A.Places(listed.V, 0.1, 2, "listed follows the new percent (smooth=" + smooth + ")");
                    A.Places(other.V, 0.2, 2, "default follows the new percent (smooth=" + smooth + ")");
                }
                var c = duck(s => { s.ActiveStyle = "comp"; s.RestoreHoldMs = 0; s.ActiveAttackMs = 30; s.ActiveReleaseMs = 300; s.DuckKneeDb = 0; });
                var ct = c.Discord();
                c.Target("Game.exe", t => { t.ActiveOn = true; t.ActiveThreshold = -40; t.ActiveRatio = 2; });
                c.AddApp("Game.exe", 42, sourceDb: -20);
                ct.Level = -20; c.Run(0.6);
                A.Near(c.St("game.exe").ActiveGr, 10.0, 0.3, "2:1");
                A.Near(c.St("game.exe").CompOver, 20.0, 0.3, "over shown");
                c.S.TargetApps[0].ActiveRatio = 4; c.Run(0.6);
                A.Near(c.St("game.exe").ActiveGr, 15.0, 0.3, "ratio change applies");
                c.S.TargetApps[0].ActiveThreshold = -30; c.Run(1.0);
                A.Near(c.St("game.exe").ActiveGr, 7.5, 0.3, "threshold change applies");
                A.True(c.GateOn, "gate state shown");
            });
            T("size-proportional holds steady when the reduced app measures below −60", () =>
            {
                var h = duck(s => { s.ActiveStyle = "comp"; s.RestoreHoldMs = 0; s.ActiveAttackMs = 30; s.ActiveReleaseMs = 300; s.DuckKneeDb = 0; });
                var trig = h.Discord();
                h.Target("Quiet.exe", t => { t.ActiveOn = true; t.ActiveThreshold = -60; t.ActiveRatio = Dsp.LimiterRatio; });
                h.AddApp("Quiet.exe", 42, sourceDb: -56);     // turned down by 4 dB it measures −60: at the old floor
                trig.Level = -20; h.Run(1.0);
                double lowest = 99;
                for (int i = 0; i < 40; i++) { h.Run(0.05); lowest = Math.Min(lowest, h.St("quiet.exe").ActiveGr); }
                A.Greater(lowest, 3.5, "never lets go");
            });
            T("trigger family is not ducked", () =>
            {
                var h = duck(s => s.ActiveStyle = "duck");
                var trig = h.Discord();
                h.S.DefaultTarget.ActiveOn = true; h.S.DefaultTarget.ActivePercent = 10;
                var vol = h.AddApp("Helper.exe", 77);
                h.ProtectedPids = new HashSet<int> { 77 };
                trig.Level = -20; h.Run(0.3);
                A.Near(vol.V, 1.0, 1e-6);
            });

            // ── volume control ──
            Func<bool, Tuple<Harness, FakeTrigger, FakeVolume>> vc = smooth =>
            {
                var h = new Harness(s => { s.ActiveEnabled = true; s.ActiveStyle = "duck"; s.SmoothVolume = smooth; s.DuckFadeMs = 0; s.RestoreFadeMs = 0; s.RestoreHoldMs = 0; });
                var trig = h.Discord();
                h.Target("Spotify.exe", t => { t.ActiveOn = true; t.ActivePercent = 10; });
                var vol = h.AddApp("Spotify.exe", 42);
                return Tuple.Create(h, trig, vol);
            };
            T("a big cut glides longer, in small steps (no 'thump')", () =>
            {
                var x = vc(true);
                x.Item1.Run(0.2);
                x.Item2.Level = -20;
                int start = x.Item3.Log.Count;
                x.Item1.Run(0.4);
                var steps = x.Item3.Log.Skip(start).ToList();
                double first = steps.First().T, last = steps.First(p => p.V <= 0.1005).T;
                A.True(last - first >= 0.09, "20 dB down takes at least 0.09 s: " + (last - first).ToString("F3"));
                double jump = 0, prev = 1.0;
                foreach (var p in steps) { jump = Math.Max(jump, Math.Abs(p.V - prev)); prev = p.V; }
                A.True(jump <= 0.12, "no single step bigger than 0.12: " + jump.ToString("F3"));
            });
            T("smooth glides and stops", () =>
            {
                var x = vc(true);
                x.Item1.Run(0.2);
                x.Item2.Level = -20;
                int start = x.Item3.Log.Count;
                x.Item1.Run(0.3);
                var values = x.Item3.Log.Skip(start).Select(p => p.V).ToList();
                A.True(values.Count >= 3, "several steps");
                A.True(values.Any(v => v > 0.15 && v < 0.95), "passes the middle");
                A.Places(x.Item3.V, 0.1, 3);
                A.Eq(values.Count, values.Distinct().Count(), "never the same value twice");
                A.Eq(x.Item1.Ramps.Count, 0, "stepping stops");
                x.Item2.Level = -60;
                x.Item1.Run(0.3);
                A.Places(x.Item3.V, 1.0, 3);
            });
            T("jump when smooth off", () =>
            {
                var x = vc(false);
                x.Item2.Level = -20;
                int start = x.Item3.Log.Count;
                x.Item1.Run(0.3);
                var values = x.Item3.Log.Skip(start).Select(p => p.V).ToList();
                A.Eq(values.Count, 1);
                A.Near(values[0], 0.1, 1e-6);
            });
            T("unchanged volume not re-read every tick", () =>
            {
                var x = vc(false);
                x.Item2.Level = -20;
                x.Item1.Run(0.5);
                int reads = x.Item3.Reads;
                x.Item1.Run(2.0);
                A.True(x.Item3.Reads - reads <= 10, "reads " + (x.Item3.Reads - reads));
            });
            T("slider move adopted", () =>
            {
                var x = vc(false);
                x.Item2.Level = -20;
                x.Item1.Run(0.3);
                x.Item3.V = 0.05;
                x.Item1.Run(0.6);
                x.Item2.Level = -60;
                x.Item1.Run(0.3);
                A.Places(x.Item3.V, 0.5, 2);
            });

            // ── vanished sessions ──
            Func<Tuple<Harness, FakeVolume>> vanish = () =>
            {
                var h = new Harness(s => { s.ActiveEnabled = true; s.ActiveStyle = "duck"; s.SmoothVolume = false; s.DuckFadeMs = 0; s.RestoreFadeMs = 0; s.RestoreHoldMs = 0; });
                h.Discord(level: -20);
                h.Target("Game.exe", t => { t.ActiveOn = true; t.ActivePercent = 20; });
                FakeMeter m;
                var vol = h.AddApp("Game.exe", 5, out m, volume: 0.8, sid: "headset-session");
                return Tuple.Create(h, vol);
            };
            T("vanished session restored when reachable", () =>
            {
                var x = vanish();
                x.Item1.Run(0.3); A.Places(x.Item2.V, 0.16, 3);
                x.Item1.Scanner.Sessions.Clear();
                x.Item1.Run(1.1); A.Places(x.Item2.V, 0.8, 3);
                A.Eq(x.Item1.PendingRestore.Count, 1, "kept until the app opens again (Windows may not have kept it)");
            });
            T("vanished session restored when the device comes back", () =>
            {
                var x = vanish();
                var h = x.Item1;
                h.Run(0.3);
                var old = h.Scanner.Sessions[0];
                h.Scanner.Sessions.Clear();
                x.Item2.Broken = true;
                h.Run(1.1);
                A.Eq(h.PendingRestore.Count, 1);
                double v;
                Config.TryDouble(Config.LoadJournal(h.RegPath)[0]["volume"], out v);
                A.Near(v, 0.8, 1e-6, "journal");
                ((FakeTrigger)h.Triggers[0].Cap).Level = -60;
                x.Item2.Broken = false;
                h.Scanner.Sessions.Add(old);
                h.Run(1.1);
                A.Places(x.Item2.V, 0.8, 3);
                A.Eq(h.PendingRestore.Count, 0);
            });

            // ── latency ──
            T("learns the meter delay", () =>
            {
                double trueLag = 0.08, window = 0.1;
                var h = new Harness(s => { s.ActiveEnabled = true; s.ActiveStyle = "duck"; s.SmoothVolume = false; s.DuckFadeMs = 0; s.RestoreFadeMs = 0; s.RestoreHoldMs = 0; });
                h.FixedLatencyS = null;
                h.MeterWindowS = window;
                h.Latency.WindowS = window;
                var trig = h.Discord();
                h.Target("Spotify.exe", t => { t.ActiveOn = true; t.ActivePercent = 25; });
                FakeMeter m;
                h.AddApp("Spotify.exe", 42, out m, sourceDb: -25, lag: trueLag, window: window);
                for (int i = 0; i < 6; i++) { trig.Level = -20; h.Run(1.5); trig.Level = -60; h.Run(1.5); }
                A.True(h.Latency.Learned >= 3, "learned " + h.Latency.Learned);
                A.Near(h.LatencyS(), trueLag, 0.015);
                A.Eq(h.S.LatencyMs, (int)Math.Round(h.LatencyS() * 1000));
                A.Greater(h.Saves, 0);
            });
            T("compensation uses the delay", () =>
            {
                var errors = new Dictionary<string, double>();
                foreach (var c in new[] { Tuple.Create("right", 0.08), Tuple.Create("none", 0.0) })
                {
                    var h = new Harness(s => { s.ActiveEnabled = true; s.ActiveStyle = "duck"; s.SmoothVolume = false; s.DuckFadeMs = 0; s.RestoreFadeMs = 0; s.RestoreHoldMs = 0; });
                    h.FixedLatencyS = c.Item2;
                    h.MeterWindowS = 0.1;
                    var trig = h.Discord();
                    h.Target("Spotify.exe", t => { t.ActiveOn = true; t.ActivePercent = 25; });
                    FakeMeter m;
                    h.AddApp("Spotify.exe", 42, out m, sourceDb: -25, lag: 0.08, window: 0.1);
                    h.Run(1);
                    trig.Level = -20;
                    double worst = 0;
                    for (int i = 0; i < 20; i++) { h.Run(0.05); worst = Math.Max(worst, Math.Abs(h.St("spotify.exe").Input + 25)); }
                    errors[c.Item1] = worst;
                }
                A.Less(errors["right"], 0.5);
                A.Greater(errors["none"], 5.0);
            });

            // ── ramp curves / trigger boost ──
            T("volume % ramp follows the curve", () =>
            {
                var halfway = new Dictionary<string, double>();
                // the fade runs in dB: 100 % → 10 % is 0 → −20 dB
                foreach (string curve in new[] { "linear", "fast", "slow", "smooth" })
                {
                    var h = new Harness(s => { s.ActiveEnabled = true; s.ActiveStyle = "duck"; s.SmoothVolume = false; s.DuckFadeMs = 1000; s.RestoreFadeMs = 0; s.RestoreHoldMs = 0; s.DuckAttackCurve = curve; });
                    var trig = h.Discord();
                    h.Target("Spotify.exe", t => { t.ActiveOn = true; t.ActivePercent = 10; });
                    var vol = h.AddApp("Spotify.exe", 42);
                    trig.Level = -20;
                    h.Run(0.5);
                    halfway[curve] = 20 * Math.Log10(vol.V);
                    h.Run(0.6);
                    A.Near(20 * Math.Log10(vol.V), -20.0, 0.15, curve + " ends at the percent");
                }
                A.Near(halfway["linear"], -10.0, 1.2);
                A.Near(halfway["smooth"], -10.0, 2.0);     // steepest in the middle, so the start-up tick shows more
                A.Near(halfway["fast"], -15.0, 1.5);
                A.Near(halfway["slow"], -5.0, 1.5);
            });
            T("volume % release follows its curve", () =>
            {
                var quarter = new Dictionary<string, double>();
                foreach (string curve in new[] { "linear", "slow" })
                {
                    var h = new Harness(s => { s.ActiveEnabled = true; s.ActiveStyle = "duck"; s.SmoothVolume = false; s.DuckFadeMs = 0; s.RestoreFadeMs = 1000; s.RestoreHoldMs = 0; s.DuckReleaseCurve = curve; });
                    var trig = h.Discord();
                    h.Target("Spotify.exe", t => { t.ActiveOn = true; t.ActivePercent = 10; });
                    var vol = h.AddApp("Spotify.exe", 42);
                    trig.Level = -20; h.Run(0.3);
                    trig.Level = -60; h.Run(0.25);
                    quarter[curve] = 20 * Math.Log10(vol.V);
                    h.Run(1.0);
                    A.Places(vol.V, 1.0, 3, curve + " back to full");
                }
                A.Less(quarter["slow"], quarter["linear"] - 2.0);
            });
            T("size-proportional: a burst after a quiet moment is reduced at once", () =>
            {
                var h = duck(s => { s.ActiveStyle = "comp"; s.RestoreHoldMs = 300; s.ActiveAttackMs = 30; s.ActiveReleaseMs = 500; s.DuckKneeDb = 0; });
                var trig = h.Discord();
                h.Target("Game.exe", t => { t.ActiveOn = true; t.ActiveThreshold = -40; t.ActiveRatio = 4; });
                FakeMeter meter;
                h.AddApp("Game.exe", 42, out meter, sourceDb: -20);
                trig.Level = -20; h.Run(0.5);
                A.Near(h.St("game.exe").ActiveGr, 15.0, 0.3, "loud");
                meter.SourceDb = -45; h.Run(0.2);               // a short quiet moment inside the duck
                A.Greater(h.St("game.exe").ActiveGr, 14.0, "the floor is kept through a short gap");
                meter.SourceDb = -20; h.Run(0.05);
                A.Greater(h.St("game.exe").ActiveGr, 14.0, "the next burst is already reduced");
            });
            T("ratio above 10 is a limiter", () =>
            {
                A.Near(Dsp.KneeGainReduction(-20, -40, 10, 0), 18.0, 1e-9, "10:1");
                A.Near(Dsp.KneeGainReduction(-20, -40, Dsp.LimiterRatio, 0), 20.0, 1e-9, "∞ holds the threshold");
                A.Near(Dsp.KneeGainReduction(-20, -40, 10.5, 0), 20.0, 1e-9, "anything above 10");
                var h = duck(s => { s.ActiveStyle = "comp"; s.RestoreHoldMs = 0; s.ActiveAttackMs = 30; s.ActiveReleaseMs = 500; s.DuckKneeDb = 0; });
                var trig = h.Discord();
                h.Target("Game.exe", t => { t.ActiveOn = true; t.ActiveThreshold = -40; t.ActiveRatio = Dsp.LimiterRatio; });
                var vol = h.AddApp("Game.exe", 42, sourceDb: -20);
                trig.Level = -20; h.Run(0.5);
                A.Near(20 * Math.Log10(vol.V), -20.0, 0.3, "the game comes out at the threshold");
            });
            T("size-proportional release finishes within its time", () =>
            {
                var h = duck(s => { s.ActiveStyle = "comp"; s.RestoreHoldMs = 0; s.ActiveAttackMs = 30; s.ActiveReleaseMs = 500; s.DuckKneeDb = 0; });
                var trig = h.Discord();
                h.Target("Game.exe", t => { t.ActiveOn = true; t.ActiveThreshold = -40; t.ActiveRatio = 4; });
                h.AddApp("Game.exe", 42, sourceDb: -20);
                trig.Level = -20; h.Run(0.1);
                A.Greater(h.St("game.exe").ActiveGr, 14.0, "attack reached within 100 ms");
                trig.Level = -60; h.Run(0.55);
                A.Less(h.St("game.exe").ActiveGr, 1.0, "released after 0.5 s");
            });
            T("trigger app raised while ducking", () =>
            {
                var h = new Harness(s => { s.ActiveEnabled = true; s.ActiveStyle = "duck"; s.SmoothVolume = false; s.DuckFadeMs = 0; s.RestoreFadeMs = 0; s.RestoreHoldMs = 0; s.DuckTriggerBoostDb = 6; s.ActiveAttackMs = 10; s.ActiveReleaseMs = 50; });
                var cfg = new TriggerCfg { Name = "Discord.exe", Threshold = -36.0 };
                h.S.TriggerApps = new List<TriggerCfg> { cfg };
                FakeMeter discordMeter;
                var discordVol = h.AddApp("Discord.exe", 1, out discordMeter, volume: 0.5, sourceDb: -60);
                h.Triggers = new List<TriggerTarget> { new TriggerTarget(cfg, 1, discordMeter) };
                h.ProtectedPids = new HashSet<int> { 1 };
                h.Target("Spotify.exe", t => { t.ActiveOn = true; t.ActivePercent = 25; });
                var spotify = h.AddApp("Spotify.exe", 42);
                discordMeter.SourceDb = -24;
                h.Run(1.0);
                A.Near(Db(discordVol.V / 0.5), 6.0, 0.2, "boost");
                A.Places(spotify.V, 0.25, 2);
                A.Near(h.TriggerReadings["discord.exe"], -30.0, 0.5, "gate ignores our boost");
                discordMeter.SourceDb = -60;
                h.Run(1.0);
                A.Places(discordVol.V, 0.5, 2);
                A.Places(spotify.V, 1.0, 2);
            });

            T("trigger app follows normalize's default target, is never ducked, and its threshold ignores normalize", () =>
            {
                foreach (double target in new[] { -45.0, -20.0 })     // turned down below its threshold / raised above it
                foreach (bool on in new[] { true, false })
                {
                    var h = new Harness(s => { s.ActiveEnabled = true; s.AgcEnabled = true; s.ActiveStyle = "duck"; s.SmoothVolume = false; s.AgcMinVolume = 1; s.RestoreHoldMs = 0; });
                    h.S.DefaultTarget.AgcOn = true; h.S.DefaultTarget.AgcTarget = target;
                    h.S.DefaultTarget.ActiveOn = true; h.S.DefaultTarget.ActivePercent = 25;
                    double source = target < -36 ? -24 : -34;           // at half volume: -30 (over -36) / -40 (under)
                    var cfg = new TriggerCfg { Name = "Discord.exe", Threshold = -36.0, On = on };
                    h.S.TriggerApps = new List<TriggerCfg> { cfg };
                    FakeMeter m;
                    var vol = h.AddApp("Discord.exe", 1, out m, volume: 0.5, sourceDb: source);
                    if (on) { h.Triggers = new List<TriggerTarget> { new TriggerTarget(cfg, 1, m) }; h.ProtectedPids = new HashSet<int> { 1 }; }
                    h.Run(20);
                    A.Near(source + Db(vol.V), Math.Min(source, target), 1.0, "normalized, target " + target);
                    A.Near(h.St("discord.exe").Gr, 0.0, 0.01, "never ducked");
                    if (!on) continue;
                    A.Near(h.TriggerReadings["discord.exe"], source + Db(0.5), 0.5, "own level");
                    A.Eq(h.GateOn, target < -36, "gate judges own level");
                }
            });

            // ── normalize ──
            Func<Action<Settings>, Harness> agc = extra =>
            {
                var h = new Harness(s =>
                {
                    s.ActiveEnabled = false; s.AgcEnabled = true; s.SmoothVolume = false; s.AgcMinVolume = 5; s.AgcGateDb = -50.0;
                    if (extra != null) extra(s);
                });
                h.S.DefaultTarget.AgcOn = true;
                h.S.DefaultTarget.AgcTarget = -20;
                return h;
            };
            T("an app measured before its volume is found and not turned down further and further [safeguard off]", () =>
            {
                // Wuthering Waves: lowering it never showed on the meter, so normalize took it for louder and louder.
                // Real play: game sound swings by several dB every fraction of a second and the volume glides.
                var h = agc(s => { s.SmoothVolume = true; s.AgcMinVolume = 1; s.LoudnessCap = false; });   // the fallback alone
                FakeMeter m, n, l;
                var game = h.AddApp("Game.exe", 1, out m, sourceDb: -20);
                m.PreFader = true;
                var normal = h.AddApp("Normal.exe", 2, out n, sourceDb: -20);
                var loud = h.AddApp("Loud.exe", 3, out l, sourceDb: -6);
                var rnd = new Random(11);
                Func<double> swing = () => (rnd.NextDouble() + rnd.NextDouble() + rnd.NextDouble() - 1.5) * 10.0;
                for (int i = 0; i < 600; i++)
                {
                    m.SourceDb = -20 + swing(); n.SourceDb = -20 + swing(); l.SourceDb = -6 + swing();
                    h.Run(0.1);
                }
                A.True(h.S.PreFaderApps.Contains("game.exe"), "found");
                A.False(h.S.PreFaderApps.Contains("normal.exe"), "a normal app is not");
                A.False(h.S.PreFaderApps.Contains("loud.exe"), "nor a very loud one turned well down");
                A.True(Db(game.V) > -8.0, "not pushed down to the minimum: " + Db(game.V).ToString("F1"));
                A.True(Db(loud.V) < -6.0, "the loud app is still turned down: " + Db(loud.V).ToString("F1"));
                // saved: the next start knows it at once and size-proportional ducking gets it right from the start
                var d = duck(s => { s.ActiveStyle = "comp"; s.RestoreHoldMs = 500; s.ActiveAttackMs = 1; s.ActiveReleaseMs = 150; s.DuckKneeDb = 0;
                                    s.PreFaderApps = new List<string> { "game.exe" }; });
                var trig = d.Discord();
                d.Target("Game.exe", t => { t.ActiveOn = true; t.ActiveThreshold = -40; t.ActiveRatio = 20; });
                FakeMeter dm;
                var dv = d.AddApp("Game.exe", 1, out dm, sourceDb: -20);
                dm.PreFader = true;
                trig.Level = -20; d.Run(3);
                A.Places(dv.V, 0.1, 3, "limiter at −40 for a −20 app: 10 %, not less");
            });
            T("an app the wiggle found to follow its volume is never flagged later (browser ducked only a little)", () =>
            {
                // readings that look impossibly loud (here: a meter that ignores the volume) must not undo the wiggle's answer
                var h = agc(s => { s.SmoothVolume = true; s.AgcMinVolume = 1; s.LoudnessCap = false;
                                   s.FaderCheckedApps = new List<string> { "brave.exe" }; });
                FakeMeter m;
                h.AddApp("brave.exe", 1, out m, sourceDb: -10);
                m.PreFader = true;
                h.Run(30);
                A.False(h.S.PreFaderApps.Contains("brave.exe"), "still follows its volume");
                // a setting saved in both lists by an older version is repaired on load
                const string path = @"Software\SoundBalancerCsTestPrefaderBoth";
                try
                {
                    var s = Config.Load(path);
                    s.PreFaderApps = new List<string> { "brave.exe", "client-win64-shipping.exe" };
                    s.FaderCheckedApps = new List<string> { "brave.exe" };
                    Config.Write(s, path);
                    var back = Config.Load(path);
                    A.True(back.PreFaderApps.Count == 1 && back.PreFaderApps[0] == "client-win64-shipping.exe", "brave taken off, the real one kept");
                }
                finally { Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(path, false); }
            });
            T("an app found measured before its volume is still known after a restart", () =>
            {
                const string path = @"Software\SoundBalancerCsTestPrefader";
                try
                {
                    var s = Config.Load(path);
                    s.PreFaderApps = new List<string> { "client-win64-shipping.exe" };
                    Config.Write(s, path);
                    var back = Config.Load(path);
                    A.True(back.PreFaderApps.Count == 1 && back.PreFaderApps[0] == "client-win64-shipping.exe", "kept");
                }
                finally { Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(path, false); }
            });
            T("the volume wiggle tells an app measured before its volume apart, before it is turned down", () =>
            {
                var h = agc(s => { s.SmoothVolume = true; s.AgcMinVolume = 1; });
                h.ProbeEnabled = true;
                h.FixedLatencyS = 0.08; h.MeterWindowS = 0.1;
                FakeMeter m, n, l;
                var game = h.AddApp("Game.exe", 1, out m, sourceDb: -20, lag: 0.08, window: 0.1);
                m.PreFader = true;
                var normal = h.AddApp("Normal.exe", 2, out n, sourceDb: -20, lag: 0.08, window: 0.1);
                var loud = h.AddApp("Loud.exe", 3, out l, sourceDb: -8, lag: 0.08, window: 0.1);
                var rnd = new Random(5);   // (checked with 12 seeds: never wrong, a few take longer than this run)
                Func<double> swing = () => (rnd.NextDouble() + rnd.NextDouble() + rnd.NextDouble() - 1.5) * 8.0;
                double lowest = 0;
                for (int i = 0; i < 3000; i++)
                {
                    m.SourceDb = -20 + swing(); n.SourceDb = -20 + swing(); l.SourceDb = -8 + swing();
                    h.Run(0.1);
                    lowest = Math.Min(lowest, Db(game.V));
                }
                A.True(h.S.PreFaderApps.Contains("game.exe"), "found");
                A.False(h.S.FaderCheckedApps.Contains("game.exe"));
                A.True(h.S.FaderCheckedApps.Contains("normal.exe") && !h.S.PreFaderApps.Contains("normal.exe"), "normal app checked");
                A.True(h.S.FaderCheckedApps.Contains("loud.exe") && !h.S.PreFaderApps.Contains("loud.exe"), "loud app checked");
                A.True(lowest > -17.0, "never pushed far down while checking: " + lowest.ToString("F1"));
                A.True(Db(game.V) > -6.0, "back up once known: " + Db(game.V).ToString("F1"));
                A.True(Db(loud.V) < -6.0, "the loud app is still turned down: " + Db(loud.V).ToString("F1"));
                // checked apps are not wiggled again
                m.SourceDb = n.SourceDb = l.SourceDb = -20; h.Run(5);
                A.Near(Db(normal.V), 0.0, 0.3, "no more wiggling");
            });
            T("loudness safeguard: an unknown app measured before its volume stops going down", () =>
            {
                foreach (bool on in new[] { true, false })
                {
                    var h = agc(s => { s.SmoothVolume = true; s.AgcMinVolume = 1; s.LoudnessCap = on; });
                    FakeMeter m;
                    var game = h.AddApp("Game.exe", 1, out m, sourceDb: -10);
                    m.PreFader = true;
                    h.Run(3);
                    if (on) A.Near(Db(game.V), -15.0, 1.0, "target −20, nothing louder than −5 believed");
                    else A.True(Db(game.V) < -20.0, "without it the app sinks: " + Db(game.V).ToString("F1"));
                }
                // a really loud app is still read as it is
                var h2 = agc(s => { s.LoudnessCap = true; });
                var real = h2.AddApp("Real.exe", 1, sourceDb: -2);
                h2.Run(3);
                A.Near(Db(real.V), -15.0, 1.0, "known cost: an app louder than −5 is turned down as if it were −5");
            });
            T("normalize: a loud app is turned down within a second, a quiet one raised", () =>
            {
                var h = agc(null);
                var loud = h.AddApp("Loud.exe", 1, volume: 1.0, sourceDb: -8);
                var quiet = h.AddApp("Quiet.exe", 2, volume: 0.5, sourceDb: -32);
                h.Run(1.0);
                A.Less(Db(loud.V), -9.0, "loud: most of the way down after 1 s");
                h.Run(10);
                A.Near(Db(loud.V) - 8, -20.0, 0.3, "loud at the target");
                A.Places(quiet.V, 1.0, 2, "quiet: raised as far as it goes");
            });
            T("normalize: two games equally loud whatever their sliders", () =>
            {
                var h = agc(null);
                var a = h.AddApp("GameA.exe", 1, volume: 0.10, sourceDb: -15);
                var b = h.AddApp("GameB.exe", 2, volume: 1.00, sourceDb: -8);
                h.Run(20);
                A.Near(Db(a.V) - 15, -20.0, 0.3);
                A.Near(Db(b.V) - 8, -20.0, 0.3);
            });
            T("normalize: limited by headroom and minimum", () =>
            {
                var h = agc(s => s.AgcMinVolume = 20);
                var quiet = h.AddApp("Quiet.exe", 1, volume: 0.5, sourceDb: -30);
                var loud = h.AddApp("Loud.exe", 2, volume: 1.0, sourceDb: -5);
                h.Run(20);
                A.Places(quiet.V, 1.0, 2);
                A.Places(loud.V, 0.20, 2);
            });
            T("normalize: follows the sound, down fast and back up slowly", () =>
            {
                var h = agc(null);
                FakeMeter m;
                var v = h.AddApp("Game.exe", 7, out m, volume: 1.0, sourceDb: -30);
                h.Run(15);
                A.Places(v.V, 1.0, 2, "quiet scene: at the top");
                m.SourceDb = -10; h.Run(1.5);
                A.Less(Db(v.V), -7.0, "fight turned down within 1.5 s");
                h.Run(5);
                A.Near(Db(v.V), -10.0, 0.3, "fight at the target");
                m.SourceDb = -30; h.Run(1.0);
                A.Less(Db(v.V), -5.0, "quiet again: not raised at once");
                h.Run(15);
                A.Places(v.V, 1.0, 2, "quiet again: raised back after a while");
            });
            T("normalize: a short release time raises faster than a long one", () =>
            {
                Func<int, double, double> after = (release, wait) =>
                {
                    var h = agc(s => s.AgcReleaseMs = release);
                    FakeMeter m;
                    var v = h.AddApp("Game.exe", 7, out m, volume: 1.0, sourceDb: -5);
                    h.Run(10);
                    double low = Db(v.V);
                    m.SourceDb = -25; h.Run(wait);
                    return Db(v.V) - low;
                };
                double fast = after(375, 3), normal = after(1500, 3), slow = after(12000, 3);
                A.Greater(fast, normal + 2, "375 faster than 1500");
                A.Greater(normal, slow + 2, "1500 faster than 12000");
                foreach (int ms in new[] { 1500, 3000, 12000 }) A.Near(after(ms, ms / 1000.0), 4.0, 0.7, "about 4 dB in the time shown");
                A.Near(AudioEngine.NormUpRate(99999), AudioEngine.NormUpRate(15000), 1e-9, "out of range clamped");
            });
            T("normalize: release time 0 raises at once and stays steady", () =>
            {
                foreach (bool smooth in new[] { false, true })
                {
                    var h = agc(s => { s.AgcReleaseMs = 0; s.SmoothVolume = smooth; });
                    FakeMeter m;
                    var v = h.AddApp("Game.exe", 7, out m, volume: 1.0, sourceDb: -5, lag: 0.07, window: 0.1);
                    h.Run(10);
                    A.Near(Db(v.V), -15.0, 0.5, "at the target");
                    h.Tick(h.ClockF.T, 0.0);         // two ticks at the same moment: no 0 x infinity
                    m.SourceDb = -15; h.Run(1.5);
                    for (int i = 0; i < 40; i++) { h.Run(0.05); A.Near(Db(v.V), -5.0, 0.5, "raised, no pumping"); }
                }
            });
            T("normalize: pauses never raise the volume", () =>
            {
                var h = agc(null);
                FakeMeter m;
                var v = h.AddApp("Voice.exe", 7, out m, volume: 1.0, sourceDb: -10);
                h.Run(10);
                double talking = v.V;
                m.SourceDb = -58; h.Run(30);              // only noise, below the silence threshold
                A.Places(v.V, talking, 3, "held through the pause");
                var fresh = h.AddApp("Silent.exe", 8, volume: 0.7, sourceDb: -60);
                h.Run(10);
                A.Places(fresh.V, 0.7, 3, "an app that never made a sound is left alone");
            });
            T("normalize: steady sound settles without bouncing, even with a long meter delay", () =>
            {
                var h = agc(s => s.AgcMinVolume = 0);
                FakeMeter m;
                var v = h.AddApp("Game.exe", 7, out m, volume: 0.3, sourceDb: -45, lag: 0.25, window: 0.4);
                h.FixedLatencyS = 0.25; h.MeterWindowS = 0.4;
                h.S.DefaultTarget.AgcTarget = -40;
                h.Run(20);
                m.SourceDb = -5;                         // 40 dB louder: a long way down
                h.Run(2.0);
                double lowest = 9, worstRise = 0;
                for (int i = 0; i < 300; i++)
                {
                    h.Run(0.05);
                    double db = Db(v.V);
                    worstRise = Math.Max(worstRise, db - lowest);
                    lowest = Math.Min(lowest, db);
                }
                A.Less(worstRise, 0.5, "volume went back up on the way down");
                A.Near(Db(v.V), -35.0, 0.5, "reached the target");
                double before = v.V; h.Run(20);
                A.Near(Db(v.V), Db(before), 0.2, "stays put while the sound is steady");
            });
            T("normalize: target change applies at once", () =>
            {
                var h = agc(null);
                var app = h.Target("Game.exe", t => { t.AgcOn = true; t.AgcTarget = -20; });
                var vol = h.AddApp("Game.exe", 7, volume: 1.0, sourceDb: -10);
                h.Run(10);
                app.AgcTarget = -26;
                h.Run(2);
                A.Near(Db(vol.V), -16.0, 0.3);
            });
            T("normalize: own mixer volume corrected", () =>
            {
                var h = agc(null);
                h.Scanner.Own = 0.18;
                var vol = h.AddApp("Game.exe", 7, volume: 0.5, sourceDb: -10);
                h.Run(15);
                A.Near(h.St("game.exe").AgcLevel ?? 99, -10.0, 0.3, "loudness as at 100 %");
                A.Places(vol.V, Math.Pow(10, -10 / 20.0), 2);
            });
            T("normalize: switching off restores", () =>
            {
                var h = agc(null);
                var vol = h.AddApp("Game.exe", 7, volume: 0.5, sourceDb: -10);
                h.Run(15);
                h.S.AgcEnabled = false;
                h.Run(5);
                A.Places(vol.V, 0.5, 3);
                A.Eq(h.OriginalVolumes.Count, 0);
                A.True(h.St("game.exe").AgcLevel == null || !h.State.ContainsKey("game.exe"), "estimate dropped");
            });
            T("normalize: off for one app, on for the rest", () =>
            {
                var h = agc(null);
                h.Target("Music.exe", t => t.AgcOn = false);
                var music = h.AddApp("Music.exe", 1, volume: 0.8, sourceDb: -5);
                var game = h.AddApp("Game.exe", 2, volume: 0.8, sourceDb: -5);
                h.Run(10);
                A.Places(music.V, 0.8, 3, "left alone");
                A.Less(game.V, 0.3, "turned down");
            });

            // ── master boost ──
            Func<bool, Tuple<Harness, FakeVolume, FakeMeter, FakeVolume, FakeMeter>> mb = enabled =>
            {
                var h = new Harness(s => { s.ActiveEnabled = false; s.AgcEnabled = true; s.SmoothVolume = false; s.AgcMinVolume = 1; s.AgcMasterBoost = enabled; s.AgcMasterBoostMaxDb = 20; });
                h.S.DefaultTarget.AgcOn = true;
                h.S.DefaultTarget.AgcTarget = -20;
                h.FakeMasterVol.Db = -20.0;
                FakeMeter q, l;
                var qv = h.AddApp("Quiet.exe", 1, out q, volume: 1.0, sourceDb: -30);
                var lv = h.AddApp("Loud.exe", 2, out l, volume: 1.0, sourceDb: -14);
                return Tuple.Create(h, qv, q, lv, l);
            };
            T("quiet app reaches the target through the master", () =>
            {
                var x = mb(true);
                var h = x.Item1;
                h.Run(45);
                A.Near(h.FakeMasterVol.Db, -10.0, 0.3, "master +10");
                Func<FakeMeter, double> heard = m => m.LevelDb + (h.FakeMasterVol.Db + 20.0);
                A.Near(heard(x.Item3), -20.0, 0.5, "quiet heard");
                A.Near(heard(x.Item5), -20.0, 0.5, "loud heard");
                A.True(Config.LoadJournal(h.RegPath).Any(i => i.ContainsKey("master_db") && Math.Abs(Convert.ToDouble(i["master_db"]) + 20.0) < 1e-9), "journal");
                h.End();
                A.Places(h.FakeMasterVol.Db, -20.0, 3);
                A.Places(x.Item2.V, 1.0, 3);
                A.Places(x.Item4.V, 1.0, 3);
            });
            T("without master boost nothing moves the master", () =>
            {
                var x = mb(false);
                x.Item1.Run(45);
                A.Eq(x.Item1.FakeMasterVol.Log.Count, 0);
                A.Near(x.Item3.LevelDb, -30.0, 0.3);
            });
            T("user moving the master is respected", () =>
            {
                var x = mb(true);
                var h = x.Item1;
                h.Run(45);
                h.FakeMasterVol.Db -= 6.0;
                h.Run(5);
                A.Near(h.MasterBaseDb.Value, -26.0, 0.3);
                h.End();
                A.Places(h.FakeMasterVol.Db, -26.0, 3);
            });

            // ── edge cases: odd apps, odd sounds, odd timing ──
            Action<FakeVolume, string> sane = (v, what) =>
            {
                foreach (var p in v.Log)
                    if (double.IsNaN(p.V) || double.IsInfinity(p.V) || p.V < 0 || p.V > 1)
                        throw new TestFailed(what + ": wrote volume " + p.V);
            };
            foreach (string style in new[] { "duck", "comp" })
            {
                string st = style;
                T("broken meter readings (NaN/∞) never reach a volume [" + st + "]", () =>
                {
                    var h = duck(s => { s.ActiveStyle = st; s.RestoreHoldMs = 0; s.DuckKneeDb = 0; s.AgcEnabled = true; });
                    var trig = h.Discord();
                    h.Target("Game.exe", t => { t.ActiveOn = true; t.ActiveThreshold = -40; t.ActiveRatio = 4; t.ActivePercent = 30; t.AgcOn = true; });
                    FakeMeter m;
                    var vol = h.AddApp("Game.exe", 42, out m, sourceDb: -20);
                    trig.Level = -20; h.Run(1);
                    foreach (double bad in new[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity })
                    {
                        m.SourceDb = bad; h.Run(0.5);
                        m.SourceDb = -20; h.Run(0.5);
                    }
                    trig.Level = double.NaN; h.Run(0.5);
                    trig.Level = -20; h.Run(1);
                    sane(vol, "game");
                    A.False(double.IsNaN(h.St("game.exe").ActiveGr) || double.IsNaN(h.St("game.exe").AgcGain), "state stays a number");
                    if (st == "comp") A.Near(h.St("game.exe").ActiveGr, 15.0, 0.5, "keeps working afterwards");
                    else A.Places(vol.V, 0.3, 2, "keeps working afterwards");
                    trig.Level = -60; h.Run(1); h.End();
                    A.Places(vol.V, 1.0, 3, "restored");
                });
            }
            T("app closes while ducked and opens again", () =>
            {
                var h = duck(s => { s.ActiveStyle = "duck"; s.RestoreHoldMs = 0; });
                var trig = h.Discord(level: -20);
                h.Target("Game.exe", t => { t.ActiveOn = true; t.ActivePercent = 20; });
                var first = h.AddApp("Game.exe", 5, volume: 0.6);
                h.Run(0.5); A.Places(first.V, 0.12, 3);
                h.Scanner.Sessions.Clear(); h.Meters.Clear();
                h.Run(0.5); A.Places(first.V, 0.6, 3, "closed session put back");
                FakeMeter m;
                var second = h.AddApp("Game.exe", 9, out m, volume: 0.6, sid: "new-session");
                h.Run(0.5); A.Places(second.V, 0.12, 3, "new instance ducked from its own volume");
                trig.Level = -60; h.Run(0.5); A.Places(second.V, 0.6, 3);
                A.Eq(h.OriginalVolumes.Count, 0, "nothing left to restore");
            });
            foreach (string mode in new[] { "original", "fixed" })
            {
                string md = mode;
                T("app closed while ducked opens again at its own volume, no shrinking [" + md + "]", () =>
                {
                    var h = duck(s => { s.ActiveStyle = "duck"; s.RestoreHoldMs = 0; s.RestoreMode = md; s.RestoreVolume = 60; });
                    var trig = h.Discord(level: -20);
                    h.Target("Game.exe", t => { t.ActiveOn = true; t.ActivePercent = 20; });
                    h.AddApp("Game.exe", 5, volume: 0.6);
                    for (int round = 1; round <= 3; round++)
                    {
                        trig.Level = -20; h.Run(0.5);
                        double left = h.CloseApp("Game.exe");          // closed while ducked
                        A.Places(left, 0.12, 3, "round " + round + ": ducked when it closed");
                        h.Run(0.5);
                        trig.Level = -60;
                        FakeMeter gm; var again = h.AddApp("Game.exe", 10 + round, out gm, volume: left, sid: "s" + round);   // Windows reopens it ducked
                        h.Run(0.5);
                        A.Places(again.V, 0.6, 3, "round " + round + ": put back when it opened again");
                        trig.Level = -20; h.Run(0.5);
                        A.Places(again.V, 0.12, 3, "round " + round + ": ducked from 60 %, not from the ducked volume");
                        trig.Level = -60; h.Run(0.5);
                        A.Places(again.V, 0.6, 3, "round " + round + ": back to 60 %");
                    }
                    A.Eq(h.PendingRestore.Count, 0, "nothing left over");
                });
            }
            T("another stream of an app that is turned down keeps the app's own volume", () =>
            {
                // Windows opens it at the volume we set; that was taken for the user's and stayed for good
                foreach (bool sameScan in new[] { false, true })
                {
                    var h = new Harness(s => { s.AgcEnabled = true; s.DefaultTarget.AgcOn = true; s.DefaultTarget.AgcTarget = -20; });
                    FakeMeter m;
                    var first = h.AddApp("brave.exe", 5, out m, 1.0, -15.4, sid: "old");
                    h.Run(8);
                    var old = h.Scanner.Sessions[0];
                    double cut = first.V;
                    A.True(cut < 0.7, "turned down");
                    if (sameScan) h.CloseApp("brave.exe");
                    var second = h.AddApp("brave.exe", 6, out m, cut, -15.4, sid: "new");
                    h.Run(1);
                    A.Places(h.OriginalVolumes["new"].Base, 1.0, 3, "the user's volume is known");
                    if (!sameScan) { h.Scanner.Sessions.Remove(old); h.Meters.Remove(5); }
                    h.Run(5);
                    A.Places(second.V, cut, 1, "still turned down as much");
                    A.Eq(h.PendingRestore.Count, 0, "nothing to put back later: the app is still open");
                    h.Restore();
                    A.Places(second.V, 1.0, 3, "back to the user's volume");
                }
            });
            Action<Settings> toTwenty = s => { s.ActiveStyle = "duck"; s.RestoreHoldMs = 0; s.DefaultTarget.ActiveOn = true; s.DefaultTarget.ActivePercent = 20; };
            T("volume put back a moment ago: a stream that opens at the old one is put back too", () =>
            {
                // Windows stores a volume 3-5 s late
                var h = duck(toTwenty);
                var trig = h.Discord(level: -20);
                FakeMeter m;
                var first = h.AddApp("Game.exe", 5, out m, sid: "s1");
                h.Run(20);
                double low = first.V;
                trig.Level = -60; h.Run(1);
                A.Places(first.V, 1.0, 3);
                var second = h.AddApp("Game.exe", 5, out m, low, sid: "s2");
                h.Run(1);
                A.Places(second.V, 1.0, 3, "second stream");
                first.V = 0.5; h.Run(0.5);          // the user turns the app down
                var third = h.AddApp("Game.exe", 5, out m, low, sid: "s3");
                h.Run(1);
                A.Places(third.V, 0.5, 3, "the slider the user has just moved counts");
                trig.Level = -20; h.Run(3); h.End();
                A.Places(second.V, 1.0, 3, "after closing this program");
                A.Places(first.V, 0.5, 3); A.Places(third.V, 0.5, 3);
            });
            T("an app closed while turned down opens again with two streams", () =>
            {
                foreach (bool running in new[] { true, false })
                    foreach (double gap in new[] { 0.0, 1.0 })
                    {
                        string what = "running " + running + ", gap " + gap;
                        var h = duck(toTwenty);
                        var trig = h.Discord(level: -20);
                        FakeMeter m;
                        h.AddApp("Game.exe", 5, out m, sid: "s1");
                        h.Run(6);
                        double low = h.CloseApp("Game.exe");
                        h.Run(1); trig.Level = -60; h.Run(2);
                        if (!running) h.End();              // switched off: the window keeps looking while something waits
                        Action<double> pass = s => { if (running) h.Run(s); else { h.ClockF.T += s; A.True(h.WaitingToPutBack, "waiting"); h.ScanSessions(); } };
                        var a = h.AddApp("Game.exe", 6, out m, low, sid: "s2");
                        if (gap > 0) pass(gap);
                        var b = h.AddApp("Game.exe", 6, out m, low, sid: "s3");
                        pass(1);
                        A.Places(a.V, 1.0, 3, what + ": first stream");
                        A.Places(b.V, 1.0, 3, what + ": second stream");
                        A.Eq(h.PendingRestore.Count, 0, what);
                    }
            });
            T("next start: put back after weeks, but not over the user's own volume", () =>
            {
                foreach (double opened in new[] { 0.2, 0.4 })
                {
                    var h = duck(toTwenty);
                    h.Discord(level: -20);
                    FakeMeter m;
                    h.AddApp("Game.exe", 5, out m, sid: "s1");
                    h.Run(20); h.CloseApp("Game.exe"); h.Run(1); h.End();
                    var saved = Config.LoadJournal(h.RegPath);
                    A.Eq(saved.Count, 1);
                    saved[0]["saved_at"] = Clock.UnixNow - 60 * 86400.0;
                    Config.WriteJournal(saved, h.RegPath);
                    var next = new Harness(null, false);
                    var app = next.AddApp("Game.exe", 6, out m, opened, sid: "s2");
                    next.RecoverInterruptedVolumes();
                    A.Places(app.V, opened == 0.2 ? 1.0 : 0.4, 3, "opened at " + opened);
                    A.Eq(next.PendingRestore.Count, 0);
                }
            });
            T("after a crash two streams get back each its own volume", () =>
            {
                var h = duck(toTwenty);
                h.Discord(level: -20);
                FakeMeter m;
                var a = h.AddApp("Game.exe", 5, out m, 1.0, sid: "s1"); var b = h.AddApp("Game.exe", 5, out m, 0.5, sid: "s2");
                h.Run(6);
                var next = new Harness(null, false);
                next.Scanner.Sessions.AddRange(h.Scanner.Sessions);
                next.RecoverInterruptedVolumes();
                next.Run(1);
                A.Places(a.V, 1.0, 3); A.Places(b.V, 0.5, 3);
            });
            T("slider moved while the app is raised: that volume comes back", () =>
            {
                var h = new Harness(s => { s.AgcEnabled = true; s.DefaultTarget.AgcOn = true; s.DefaultTarget.AgcTarget = -10; });
                FakeMeter m;
                var app = h.AddApp("Game.exe", 5, out m, 0.4, sid: "s1");
                h.Run(20);
                A.Places(app.V, 1.0, 2, "raised to the end");
                app.V = 0.8; h.Run(0.5);
                A.Places(h.OriginalVolumes["s1"].Base, 0.8, 3);
                h.End();
                A.Places(app.V, 0.8, 3);
            });
            T("Windows shutting down: the game quit just before this program", () =>
            {
                var h = duck(s => { s.ActiveStyle = "duck"; s.RestoreHoldMs = 0; });
                var trig = h.Discord(level: -20);
                h.Target("Game.exe", t => { t.ActiveOn = true; t.ActivePercent = 20; });
                h.AddApp("Game.exe", 5, volume: 0.6);
                h.Run(0.5);
                double left = h.CloseApp("Game.exe");   // no tick in between: this program closes right after
                h.End();
                var next = new Harness(s => { s.ActiveEnabled = true; s.ActiveStyle = "duck"; s.SmoothVolume = false; s.RestoreHoldMs = 0; s.DuckFadeMs = 0; s.RestoreFadeMs = 0; }, wipe: false);
                A.Eq(next.RecoverInterruptedVolumes(), 0, "the game is not running yet");
                var trig2 = next.Discord(level: -60);
                next.Target("Game.exe", t => { t.ActiveOn = true; t.ActivePercent = 20; });
                FakeMeter nm; var again = next.AddApp("Game.exe", 7, out nm, volume: left, sid: "after-reboot");
                next.Run(0.5);
                A.Places(again.V, 0.6, 3, "put back when the game started after the reboot");
                trig2.Level = -20; next.Run(0.5);
                A.Places(again.V, 0.12, 3, "ducked from 60 %");
                trig2.Level = -60; next.Run(0.5);
                A.Places(again.V, 0.6, 3);
            });
            T("several sessions of one app: a closed one does not overwrite the others", () =>
            {
                var h = duck(s => { s.ActiveStyle = "duck"; s.RestoreHoldMs = 0; });
                var trig = h.Discord(level: -20);
                h.Target("chrome.exe", t => { t.ActiveOn = true; t.ActivePercent = 50; });
                FakeMeter m;
                var a = h.AddApp("chrome.exe", 10, out m, volume: 1.0, sid: "c1");
                var b = h.AddApp("chrome.exe", 11, out m, volume: 0.4, sid: "c2");
                h.Run(0.5);
                h.Scanner.Sessions.RemoveAll(x => x.Sid == "c1"); a.Expired = true;   // one tab closes while ducked
                h.Run(0.5);
                trig.Level = -60; h.Run(1.0);
                A.Places(b.V, 0.4, 3, "the other tab keeps its own volume");
            });
            T("one app with several processes and sessions", () =>
            {
                var h = duck(s => { s.ActiveStyle = "duck"; s.RestoreHoldMs = 0; });
                var trig = h.Discord();
                h.Target("chrome.exe", t => { t.ActiveOn = true; t.ActivePercent = 50; });
                FakeMeter m;
                var a = h.AddApp("chrome.exe", 10, out m, volume: 1.0, sid: "c1");
                var b = h.AddApp("chrome.exe", 11, out m, volume: 0.4, sid: "c2");
                var c = h.AddApp("chrome.exe", 12, out m, volume: 0.0, sid: "c3");   // muted tab stays muted
                trig.Level = -20; h.Run(0.5);
                A.Places(a.V, 0.5, 3); A.Places(b.V, 0.2, 3); A.Places(c.V, 0.0, 3);
                trig.Level = -60; h.Run(0.5);
                A.Places(a.V, 1.0, 3); A.Places(b.V, 0.4, 3); A.Places(c.V, 0.0, 3);
            });
            T("session that stops answering mid-duck", () =>
            {
                var h = duck(s => { s.ActiveStyle = "duck"; s.RestoreHoldMs = 0; });
                var trig = h.Discord(level: -20);
                h.Target("Game.exe", t => { t.ActiveOn = true; t.ActivePercent = 20; });
                var vol = h.AddApp("Game.exe", 5, volume: 0.8);
                var ok = h.AddApp("Music.exe", 6);
                h.Target("Music.exe", t => { t.ActiveOn = true; t.ActivePercent = 50; });
                h.Run(0.5);
                vol.Broken = true;
                h.Run(0.5);
                A.Places(ok.V, 0.5, 3, "other apps keep working");
                h.Scanner.Sessions.RemoveAll(x => x.Name == "Game.exe");
                h.Run(0.5);
                A.Eq(h.PendingRestore.Count, 1, "remembered for later");
            });
            T("audio service hiccup does not drop the ducking", () =>
            {
                var h = duck(s => { s.ActiveStyle = "duck"; s.RestoreHoldMs = 0; });
                var trig = h.Discord(level: -20);
                h.Target("Game.exe", t => { t.ActiveOn = true; t.ActivePercent = 20; });
                var vol = h.AddApp("Game.exe", 5);
                h.Run(0.5);
                h.Scanner.Throw = true;
                h.Run(1.0);       // must not throw (the window would restore every volume and duck again: pumping)
                A.Places(vol.V, 0.2, 3, "held while the scan fails");
                h.Scanner.Throw = false;
                trig.Level = -60; h.Run(0.5);
                A.Places(vol.V, 1.0, 3, "recovers");
            });
            T("trigger capture that throws is skipped", () =>
            {
                var h = duck(s => { s.ActiveStyle = "duck"; s.RestoreHoldMs = 0; });
                var trig = h.Discord(level: -20);
                h.Target("Game.exe", t => { t.ActiveOn = true; t.ActivePercent = 20; });
                var vol = h.AddApp("Game.exe", 5);
                h.Run(0.5);
                trig.Throw = true; h.Run(0.5);
                A.Places(vol.V, 1.0, 3, "a dead trigger counts as quiet");
            });
            T("trigger app that is also a target, excluded and system apps are left alone", () =>
            {
                var h = duck(s => { s.ActiveStyle = "duck"; s.RestoreHoldMs = 0; s.ExcludedProcessNames = new List<string> { "Obs64.exe" }; });
                var trig = h.Discord();
                h.S.DefaultTarget.ActiveOn = true; h.S.DefaultTarget.ActivePercent = 10;
                h.Target("Discord.exe", t => { t.ActiveOn = true; t.ActivePercent = 10; });
                var discord = h.AddApp("Discord.exe", 1);
                var obs = h.AddApp("obs64.exe", 2);
                var sys = h.AddApp(AppInfo.SystemSounds, 3);
                var game = h.AddApp("Game.exe", 4);
                trig.Level = -20; h.Run(0.5);
                A.Places(discord.V, 1.0, 3, "trigger"); A.Places(obs.V, 1.0, 3, "excluded (case-insensitive)");
                A.Places(sys.V, 1.0, 3, "system sounds"); A.Places(game.V, 0.1, 3, "default target");
            });
            T("flickering trigger: short sounds ignored, no chatter", () =>
            {
                var h = duck(s => { s.ActiveStyle = "duck"; s.ShortSoundIgnoreMs = 200; s.RestoreHoldMs = 500; });
                var trig = h.Discord();
                h.Target("Game.exe", t => { t.ActiveOn = true; t.ActivePercent = 20; });
                var vol = h.AddApp("Game.exe", 5);
                for (int i = 0; i < 40; i++) { trig.Level = i % 2 == 0 ? -10 : -60; h.Run(0.1); }
                A.Places(vol.V, 1.0, 3, "clicks shorter than the ignore time");
                trig.Level = -10; h.Run(0.5);
                int writes = vol.Log.Count;
                for (int i = 0; i < 20; i++) { trig.Level = i % 2 == 0 ? -10 : -60; h.Run(0.15); }   // gaps shorter than the hold
                A.Eq(vol.Log.Count, writes, "held through short gaps");
            });
            T("settings changed while ducked", () =>
            {
                var h = duck(s => { s.ActiveStyle = "duck"; s.RestoreHoldMs = 0; s.DuckKneeDb = 0; });
                var trig = h.Discord(level: -20);
                h.Target("Game.exe", t => { t.ActiveOn = true; t.ActivePercent = 20; t.ActiveThreshold = -40; t.ActiveRatio = 2; });
                var vol = h.AddApp("Game.exe", 5, sourceDb: -20);
                h.Run(0.5); A.Places(vol.V, 0.2, 3);
                h.S.ActiveStyle = "comp"; h.Run(2);
                A.Near(Db(vol.V), -10.0, 0.5, "switched style");
                h.S.TargetApps[0].ActiveOn = false; h.Run(2);
                A.Places(vol.V, 1.0, 2, "switched off for the app");
                h.S.TargetApps[0].ActiveOn = true; h.Run(2);
                h.S.TargetApps.Clear(); h.Run(2);
                A.Places(vol.V, 1.0, 2, "removed from the list");
                h.S.TargetApps.Add(new TargetCfg { Name = "Game.exe", ActiveOn = true, ActivePercent = 20 });
                h.S.ActiveStyle = "duck"; h.Run(0.5);
                h.S.ActiveEnabled = false; h.Run(3);
                A.Places(vol.V, 1.0, 3, "ducking switched off");
                h.S.ActiveEnabled = true; h.Run(0.5); h.S.TriggerApps.Clear(); h.Run(3);
                A.Places(vol.V, 1.0, 3, "trigger removed");
            });
            T("fixed restore volume", () =>
            {
                var h = duck(s => { s.ActiveStyle = "duck"; s.RestoreHoldMs = 0; s.RestoreMode = "fixed"; s.RestoreVolume = 70; });
                var trig = h.Discord(level: -20);
                h.Target("Game.exe", t => { t.ActiveOn = true; t.ActivePercent = 20; });
                var vol = h.AddApp("Game.exe", 5, volume: 0.3);
                h.Run(0.5); trig.Level = -60; h.Run(0.5);
                A.Places(vol.V, 0.7, 3);
            });
            T("long random run: volumes stay valid and come back exactly", () =>
            {
                var rnd = new Random(7);
                foreach (string st in new[] { "duck", "comp" })
                foreach (bool smooth in new[] { false, true })
                foreach (bool withAgc in new[] { false, true })
                {
                    var h = new Harness(s =>
                    {
                        s.ActiveEnabled = true; s.ActiveStyle = st; s.SmoothVolume = smooth; s.AgcEnabled = withAgc; s.AgcReleaseMs = 375;
                        s.ShortSoundIgnoreMs = 100; s.RestoreHoldMs = 300; s.DuckFadeMs = 200; s.RestoreFadeMs = 400;
                    });
                    var trig = h.Discord();
                    h.S.DefaultTarget.ActiveOn = true; h.S.DefaultTarget.ActivePercent = 25; h.S.DefaultTarget.AgcOn = withAgc;
                    h.Target("Spotify.exe", t => { t.ActiveOn = true; t.ActiveThreshold = -45; t.ActiveRatio = Dsp.LimiterRatio; t.ActivePercent = 5; t.AgcOn = withAgc; });
                    var bases = new[] { 1.0, 0.35, 0.02, 0.8 };
                    var names = new[] { "Spotify.exe", "Game.exe", "Video.exe", "Browser.exe" };
                    var vols = new List<FakeVolume>(); var meters = new List<FakeMeter>();
                    for (int i = 0; i < names.Length; i++)
                    {
                        FakeMeter m;
                        vols.Add(h.AddApp(names[i], 100 + i, out m, volume: bases[i], sourceDb: -30, lag: 0.08, window: 0.1));
                        meters.Add(m);
                    }
                    h.FixedLatencyS = 0.08; h.MeterWindowS = 0.1;
                    for (int step = 0; step < 600; step++)        // 2 minutes in 0.2 s steps
                    {
                        if (rnd.NextDouble() < 0.15) trig.Level = rnd.NextDouble() < 0.5 ? -60 : -70 + rnd.NextDouble() * 70;
                        foreach (var m in meters)
                            if (rnd.NextDouble() < 0.2) m.SourceDb = rnd.NextDouble() < 0.2 ? -120 : -70 + rnd.NextDouble() * 75;
                        h.Run(0.2);
                    }
                    string what = st + (smooth ? " smooth" : "") + (withAgc ? " agc" : "");
                    for (int i = 0; i < vols.Count; i++) sane(vols[i], what + " " + names[i]);
                    h.End();
                    for (int i = 0; i < vols.Count; i++) A.Places(vols[i].V, bases[i], 3, what + " restored " + names[i]);
                    A.Eq(h.OriginalVolumes.Count, 0, what + " nothing left");
                }
            });
            T("apps coming and going for hours leave nothing behind", () =>
            {
                var h = duck(s => { s.ActiveStyle = "comp"; s.RestoreHoldMs = 0; s.AgcEnabled = true; });
                var trig = h.Discord(level: -20);
                h.S.DefaultTarget.ActiveOn = true; h.S.DefaultTarget.ActiveThreshold = -50; h.S.DefaultTarget.AgcOn = true;
                for (int i = 0; i < 300; i++)
                {
                    FakeMeter m;
                    h.AddApp("App" + (i % 40) + ".exe", 1000 + i, out m, sid: "s" + i);
                    h.Run(0.4);
                    h.Scanner.Sessions.RemoveAt(0); h.Meters.Remove(1000 + i);
                }
                h.Scanner.Sessions.Clear(); h.Meters.Clear();
                h.Run(65);
                A.Eq(h.OriginalVolumes.Count, 0, "original volumes");
                A.Eq(h.Ramps.Count, 0, "ramps");
                A.True(h.State.Count == 0, "app states left: " + h.State.Count);
                A.True(h.SelfCaptures.Count == 0, "captures left: " + h.SelfCaptures.Count);
                A.True(h.DiagnosticLines.Count <= 500, "log bounded");
                foreach (var f in typeof(AudioEngine).GetFields(System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance))
                {
                    var coll = f.GetValue(h) as System.Collections.ICollection;
                    if (coll != null && f.Name != "loggedSessions" && f.Name != "loggedOrder")
                        A.True(coll.Count == 0, f.Name + " left " + coll.Count);
                }
            });
            T("many apps at once stay cheap", () =>
            {
                var h = duck(s => { s.ActiveStyle = "comp"; s.RestoreHoldMs = 0; s.AgcEnabled = true; s.SmoothVolume = true; });
                var trig = h.Discord(level: -20);
                h.S.DefaultTarget.ActiveOn = true; h.S.DefaultTarget.ActiveThreshold = -50; h.S.DefaultTarget.AgcOn = true;
                for (int i = 0; i < 150; i++) h.AddApp("App" + i + ".exe", 2000 + i, sourceDb: -20 - i % 30);
                h.Run(2);
                var sw = System.Diagnostics.Stopwatch.StartNew();
                for (int i = 0; i < 200; i++) h.Tick(h.ClockF.T += 0.05, 0.05);
                double ms = sw.Elapsed.TotalMilliseconds / 200;
                Console.WriteLine("      (150 apps: " + ms.ToString("F3") + " ms per tick)");
                A.Less(ms, 5.0, "ms per tick");
            });
            T("meter comes to rest after a sound and silent buffers cost nothing", () =>
            {
                int fs = KWeightedMeter.SampleRate, n = fs / 100;
                var meter = new KWeightedMeter(2);
                var reference = new KWeightedMeter(2);
                var buf = new float[n * 2];
                var outA = new List<double>(); var outB = new List<double>();
                for (int k = 0; k < 50; k++)          // half a second of 1 kHz at about −20 dBFS
                {
                    for (int i = 0; i < n; i++) buf[2 * i] = buf[2 * i + 1] = (float)(0.1 * Math.Sin(2 * Math.PI * 1000 * (k * n + i) / fs));
                    meter.Feed(buf, n, outA); reference.Feed(buf, n, outB);
                }
                Array.Clear(buf, 0, buf.Length);
                int restAfter = -1;
                for (int k = 0; k < 1500; k++)        // 15 s of silence
                {
                    meter.FeedSilence(n, buf, outA); reference.Feed(buf, n, outB);
                    if (restAfter < 0 && meter.AtRest) restAfter = k;
                }
                A.True(restAfter >= 0 && restAfter < 300, "at rest within 3 s (" + restAfter * 10 + " ms)");
                A.Eq(outA.Count, outB.Count, "same number of blocks");
                for (int i = 0; i < outA.Count; i++)
                    A.Near(KWeightedMeter.EnergyToLufsDeep(outA[i]), KWeightedMeter.EnergyToLufsDeep(outB[i]), 0.01, "block " + i);
            });
            foreach (string style in new[] { "comp", "duck" })
            foreach (double assumed in new[] { 0.12, 0.05, 0.25 })
            {
                string sty = style; double lat = assumed;
                T("ducking + normalize together: loudness unbiased [" + sty + ", latency guess " + lat + " s]", () =>
                {
                    var h = new Harness(s =>
                    {
                        s.ActiveEnabled = true; s.ActiveStyle = sty; s.AgcEnabled = true; s.SmoothVolume = true; s.AgcGateDb = -50;
                        s.ShortSoundIgnoreMs = 0; s.RestoreHoldMs = 300; s.DuckKneeDb = 0; s.ActiveAttackMs = 20; s.ActiveReleaseMs = 300;
                        s.DuckFadeMs = 100; s.RestoreFadeMs = 300;
                    });
                    var trig = h.Discord();
                    h.Target("Game.exe", t => { t.ActiveOn = true; t.ActiveThreshold = -50; t.ActiveRatio = 10; t.ActivePercent = 30; t.AgcOn = true; t.AgcTarget = -30; });
                    FakeMeter m;
                    var vol = h.AddApp("Game.exe", 7, out m, volume: 1.0, sourceDb: -20, lag: 0.12, window: 0.1);
                    h.FixedLatencyS = lat; h.MeterWindowS = 0.1;
                    double maxGr = 0, lowLevel = 99, highLevel = -99;
                    h.Run(10);
                    for (int i = 0; i < 40; i++)
                    {
                        trig.Level = i % 2 == 0 ? -10 : -60;
                        for (int k = 0; k < 30; k++)
                        {
                            h.Run(0.05);
                            var st = h.St("game.exe");
                            maxGr = Math.Max(maxGr, st.ActiveGr);
                            if (st.AgcLevel.HasValue) { lowLevel = Math.Min(lowLevel, st.AgcLevel.Value); highLevel = Math.Max(highLevel, st.AgcLevel.Value); }
                        }
                    }
                    trig.Level = -60; h.Run(10);
                    double gain = h.St("game.exe").AgcGain;
                    A.Less(maxGr, 28.5, "never grabs deeper than the ratio allows");
                    trig.Level = -10; h.Run(2);
                    double ducked = Db(vol.V);
                    Console.WriteLine(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                        "      loudness seen {0:F1}..{1:F1} (true -20.0), gain {2:F1} (want -10.0), while ducked {3:F1} dB", lowLevel, highLevel, gain, ducked));
                    A.Near(lowLevel, -20.0, 1.0, "never took the duck for a quieter game");
                    A.Near(highLevel, -20.0, 1.0, "never took the return for a louder game");
                    A.Near(gain, -10.0, 1.0, "normalize gain");
                    double want = sty == "comp" ? -10 - 18 : -10 + Db(0.3);
                    A.Near(ducked, want, 1.0, "total while ducked");
                });
            }
            foreach (string style in new[] { "duck", "comp" })
            {
                string sty = style;
                T("normalize never raises a ducked app, even with a wrong delay guess [" + sty + "]", () =>
                {
                    var h = new Harness(s =>
                    {
                        s.ActiveEnabled = true; s.ActiveStyle = sty; s.AgcEnabled = true; s.SmoothVolume = true; s.AgcGateDb = -50;
                        s.ShortSoundIgnoreMs = 0; s.RestoreHoldMs = 300; s.DuckKneeDb = 0; s.DuckFadeMs = 300; s.RestoreFadeMs = 600;
                    });
                    var trig = h.Discord();
                    h.Target("Game.exe", t => { t.ActiveOn = true; t.ActiveThreshold = -50; t.ActiveRatio = Dsp.LimiterRatio; t.ActivePercent = 5; t.AgcOn = true; t.AgcTarget = -30; });
                    FakeMeter m;
                    h.AddApp("Game.exe", 7, out m, volume: 1.0, sourceDb: -20, lag: 0.05, window: 0.1);
                    h.FixedLatencyS = 0.5; h.MeterWindowS = 0.1;      // the duck correction is deliberately wrong
                    h.Run(10);
                    double before = h.St("game.exe").AgcLevel.Value;
                    trig.Level = -10; h.Run(6);
                    A.Near(h.St("game.exe").AgcLevel.Value, before, 0.3, "estimate left alone while ducked");
                    A.Near(h.St("game.exe").AgcGain, -10.0, 0.5, "normalize did not move under the duck");
                    for (int i = 0; i < 30; i++) { trig.Level = i % 3 == 2 ? -60 : -10; h.Run(1.5); }   // ducked two thirds of the time
                    trig.Level = -60; h.Run(10);
                    A.Near(h.St("game.exe").AgcLevel.Value, -20.0, 0.5, "followed the game's own loudness");
                    A.Near(h.St("game.exe").AgcGain, -10.0, 0.5, "normalize gain");
                });
            }
            T("our own slider at 0 or tiny", () =>
            {
                var h = duck(s => { s.ActiveStyle = "comp"; s.RestoreHoldMs = 0; s.AgcEnabled = true; });
                var trig = h.Discord(level: -20);
                h.Target("Game.exe", t => { t.ActiveOn = true; t.ActiveThreshold = -40; t.ActiveRatio = 4; t.AgcOn = true; });
                var vol = h.AddApp("Game.exe", 5, sourceDb: -20);
                foreach (double own in new[] { 0.0, 0.0005, 0.01, 1.0 }) { h.Scanner.Own = own; h.Run(2); }
                sane(vol, "game");
                int muted = h.DiagnosticLines.Count(l => l.Contains("OWN_MUTED"));
                A.True(muted <= 2, "muted warning logged " + muted + " times");
            });

            // ── 1.2.3 ──
            T("removing every trigger app survives a restart", () =>
            {
                var s = Config.Sanitize(null);
                s.TriggerName = "Discord.exe";
                Config.Write(s, Harness.TestKey);
                A.Eq(Config.Load(Harness.TestKey).TriggerApps.Count, 0);
            });
            foreach (double volume in new[] { 1.0, 0.8, 0.3 })
            {
                double start = volume;
                T("trigger boost that does not fit under 100 % does not flutter [" + start + "]", () =>
                {
                    var h = new Harness(s => { s.ActiveEnabled = true; s.ActiveStyle = "duck"; s.DuckTriggerBoostDb = 6; s.RestoreHoldMs = 0; });
                    h.Target("Game.exe", t => { t.ActiveOn = true; t.ActivePercent = 30; });
                    var trig = h.Discord();
                    FakeMeter m;
                    h.AddApp("Discord.exe", 1, out m, start, -33 - Db(start), 0.05, 0.1);
                    h.FixedLatencyS = 0.05; h.MeterWindowS = 0.1;
                    h.ProtectedPids = new HashSet<int> { 1 };
                    h.Triggers = new List<TriggerTarget> { new TriggerTarget(h.S.TriggerApps[0], 1, m) };
                    h.AddApp("Game.exe", 7);
                    int flips = 0; bool last = false;
                    for (int i = 0; i < 200; i++) { h.Run(0.05); if (h.GateOn != last) { flips++; last = h.GateOn; } }
                    A.Eq(flips, 1, "gate changes during steady speech");
                    m.SourceDb = -40 - Db(start); h.Run(2);     // under the threshold, but over it if our boost were counted
                    A.False(h.GateOn, "lets go");
                });
            }
            T("slider pulled to 0 and back keeps the volume", () =>
            {
                var h = new Harness(s => { s.ActiveEnabled = false; s.AgcEnabled = true; });
                h.Target("Game.exe", t => { t.AgcOn = true; t.AgcTarget = -20; });
                var v = h.AddApp("Game.exe", 7, 1.0, -10);
                h.Run(10); v.V = 0; h.Run(15);
                A.Eq(v.V, 0.0, "stays at 0");
                v.V = 0.5; h.Run(5);
                A.Near(v.V, 0.316, 0.01, "normalized again");
                h.FinishRestore();
                A.Near(v.V, 1.0, 0.02, "after stop");
            });
            T("a small step up from 0 does not jump, and a slider moved mid-glide is not overwritten", () =>
            {
                var h = new Harness(s => { s.ActiveEnabled = false; s.AgcEnabled = true; });
                h.Target("Game.exe", t => { t.AgcOn = true; t.AgcTarget = -20; });
                var v = h.AddApp("Game.exe", 7, 1.0, -10);
                h.Run(10); v.V = 0; h.Run(1); v.V = 0.01; h.Run(0.3);
                A.Less(v.V, 0.05, "small step");
                A.True(h.Ramps.Count > 0, "gliding");
                v.V = 0.316; h.Run(5); h.FinishRestore();
                A.Greater(v.V, 0.8, "the last position counts");
            });
            T("slider at 0 stays at 0 after stop", () =>
            {
                var h = new Harness(s => { s.ActiveEnabled = false; s.AgcEnabled = true; });
                h.Target("Game.exe", t => { t.AgcOn = true; t.AgcTarget = -20; });
                var v = h.AddApp("Game.exe", 7, 1.0, -10);
                h.Run(10); v.V = 0; h.Run(2); h.FinishRestore();
                A.Eq(v.V, 0.0);
            });
            T("stop during the glide back finishes it", () =>
            {
                var h = new Harness(s => { s.ActiveEnabled = true; s.ActiveStyle = "duck"; s.SmoothVolume = true; s.RestoreFadeMs = 0; });
                h.Target("Game.exe", t => { t.ActiveOn = true; t.ActivePercent = 10; });
                var trig = h.Discord(level: -10);
                var v = h.AddApp("Game.exe", 7);
                h.Run(2); trig.Level = -60; h.Run(0.05); h.Run(0.02);
                A.Less(v.V, 0.9, "still gliding");
                h.FinishRestore();
                A.Near(v.V, 1.0, 1e-6);
            });
            T("trigger app closed to the tray is still heard, two rows both count", () =>
            {
                string exe = System.Diagnostics.Process.GetCurrentProcess().ProcessName + ".exe";
                var e = new RealSync();
                e.InitEngine(Config.Sanitize(null), Harness.TestKey);
                e.S.TriggerApps.Add(new TriggerCfg { Name = exe, Title = "one" });
                e.S.TriggerApps.Add(new TriggerCfg { Name = exe, Title = "two" });
                e.SyncTriggerCaptures(1000);       // this test program has no visible window at all
                A.Eq(e.TriggerTargets.Count, 2, "triggers");
                A.Eq(e.Captures.Count, 1, "one capture");
                A.Eq(e.TriggerTargets[0].Pid, AppInfo.OwnPid, "pid");
            });
            T("an app started by the trigger app is not part of it", () =>
            {
                A.True(Processes.IsOtherApp("C:\\Discord\\app-1\\", "C:\\Brave\\", "brave.exe"));
                A.False(Processes.IsOtherApp("C:\\Discord\\", "C:\\Discord\\app-1\\", "Discord.exe"), "helper below");
                A.False(Processes.IsOtherApp("C:\\Discord\\app-1\\", "C:\\Discord\\", "Update.exe"), "launcher above");
                A.False(Processes.IsOtherApp("C:\\App\\", "C:\\Edge\\", "msedgewebview2.exe"), "embedded browser");
                A.False(Processes.IsOtherApp("C:\\App\\", null, "x.exe"), "unknown folder");
                var child = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ping", "-n 30 127.0.0.1")
                    { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true });
                try
                {
                    var e = new RealSync();
                    e.InitEngine(Config.Sanitize(null), Harness.TestKey);
                    string exe = System.Diagnostics.Process.GetCurrentProcess().ProcessName + ".exe";
                    e.S.TriggerApps.Add(new TriggerCfg { Name = exe });
                    e.SyncTriggerCaptures(1000);
                    A.False(e.ProtectedPids.Contains(child.Id), "child of another app");
                    A.True(e.ProtectedPids.Contains(AppInfo.OwnPid), "itself");
                    A.Eq(e.TriggerTargets.Count, 1, "listens to the whole tree while the child is silent");
                    e.SessionCache.Add(new SessionEntry { Pid = child.Id, Ncf = "ping.exe" });
                    e.SyncTriggerCaptures(1001);
                    A.Eq(e.TriggerTargets.Count, 0, "never hears the child");
                }
                finally { child.Kill(); child.WaitForExit(); }
            });
            T("no wiggle verdict on an app we leave alone", () =>
            {
                var h = new Harness(s => { s.ActiveEnabled = true; s.AgcEnabled = true; s.DefaultTarget.AgcOn = true; s.DefaultTarget.AgcTarget = -20; });
                h.Discord(); h.ProbeEnabled = true; h.MeterWindowS = 0.1; h.FixedLatencyS = 0.05;
                FakeMeter m;
                h.AddApp("Browser.exe", 7, out m, 1.0, -8, 0.05, 0.1);
                h.ProtectedPids.Add(7);
                h.Run(60);
                A.Eq(h.S.PreFaderApps.Count + h.S.FaderCheckedApps.Count, 0, "verdicts while protected");
                h.ProtectedPids.Clear(); h.Run(60);
                A.True(h.S.FaderCheckedApps.Contains("browser.exe"), "checked once adjusted");
            });
            // ── 1.3.0 ──
            T("size-proportional is the default only for a first start", () =>
            {
                A.Eq(Config.Sanitize(null).ActiveStyle, "comp");
                A.Eq(Config.Sanitize(new Dictionary<string, object> { { "smooth_volume", 1 } }).ActiveStyle, "duck");
            });
            T("old target apps are on both lists; removing from one keeps the other", () =>
            {
                var s = Config.Sanitize(new Dictionary<string, object> { { "agc_release", 4 },
                    { "target_apps", new[] { "{\"name\": \"Game.exe\", \"active_on\": false, \"active_ratio\": 6, \"agc_target\": -18}" } } });
                var g = s.TargetApps[0];
                A.True(g.InDuck && g.InAgc && !g.ActiveOn, "both lists, still switched off");
                A.False(Config.AddTarget(s, "game.EXE", true), "already listed");
                Config.RemoveTarget(s, g, true);
                Config.Write(s, Harness.TestKey);
                s = Config.Load(Harness.TestKey);
                g = s.TargetApps[0];
                A.True(!g.InDuck && g.InAgc, "saved"); A.Eq(g.AgcTarget, -18.0);
                A.True(Config.AddTarget(s, "Game.exe", true)); A.Eq(s.TargetApps.Count, 1);
                A.True(g.ActiveOn); A.Eq(g.ActiveRatio, 4.0, "default row's value"); A.Eq(g.AgcTarget, -18.0, "other list untouched");
                Config.RemoveTarget(s, g, true); Config.RemoveTarget(s, g, false);
                A.Eq(s.TargetApps.Count, 0);
            });
            T("each list falls back to the default row by itself", () =>
            {
                var h = duck(s => { s.ActiveStyle = "duck"; s.RestoreHoldMs = 0; });
                h.Discord(level: -10);
                h.S.DefaultTarget.ActiveOn = true; h.S.DefaultTarget.ActivePercent = 50;
                h.Target("Game.exe", t => { t.ActiveOn = true; t.ActivePercent = 20; t.InDuck = false; t.AgcOn = false; });
                var v = h.AddApp("Game.exe", 7);
                h.Run(2); A.Near(v.V, 0.5, 0.01, "default row");
                h.S.TargetApps[0].InDuck = true; h.Run(2); A.Near(v.V, 0.2, 0.01, "own row");
                h.S.TargetApps[0].InDuck = false; h.S.ExcludedProcessNames.Add("game.exe"); h.Run(2);
                A.Near(v.V, 1.0, 0.01, "excluded, and not on this list");
            });
            T("microphone off: remembered, never heard, no stale reading", () =>
            {
                var s = Config.Sanitize(null);
                s.TriggerApps.Add(new TriggerCfg { Name = AppInfo.MicName, Threshold = -33, On = false });
                Config.Write(s, Harness.TestKey);
                s = Config.Load(Harness.TestKey);
                A.False(s.TriggerApps[0].On); A.Eq(s.TriggerApps[0].Threshold, -33.0);
                var h = duck(x => { x.ActiveStyle = "duck"; x.RestoreHoldMs = 0; });
                h.Discord(level: -10);
                h.Target("Game.exe", t => { t.ActiveOn = true; t.ActivePercent = 20; });
                var v = h.AddApp("Game.exe", 7);
                h.Run(1); A.True(h.GateOn && h.TriggerReadings.Count == 1);
                h.S.TriggerApps[0].On = false; h.Run(2);
                A.Near(v.V, 1.0, 0.01); A.False(h.GateOn); A.Eq(h.TriggerReadings.Count, 0);
            });
            Func<SessionWatcher, int> list = w => w.Refresh((ctl, sid, dev) => new SessionEntry { Pid = 5, Name = "g" }).Count;
            Func<FEn, SessionWatcher> watch = en =>
            {
                var w = new SessionWatcher(0);
                typeof(SessionWatcher).GetField("enumerator", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).SetValue(w, en);
                return w;
            };
            T("sessions come back after a failed listing and an audio service restart", () =>
            {
                FEn once = new FEn(), restart = new FEn();
                SessionWatcher a = watch(once), b = watch(restart);
                A.Eq(list(a) + list(b), 2, "at first");
                once.Mgr.Fail = true; a.Dirty = true; list(a); once.Mgr.Fail = false;
                restart.Mgr.Fail = restart.Mgr.C.Fail = true; restart.Mgr = new FMgr();
                list(b); list(b);
                System.Threading.Thread.Sleep(3200);       // the next device refresh
                A.Eq(list(a), 1, "one failure");
                A.Eq(list(b), 1, "service restart");
            });

            // ── 1.5.2 ──
            T("every file name this program ever had counts as itself", () =>
            {
                foreach (string n in new[] { "Sound Balancer v1.5.1.exe", "Sound.Balancer.v1.5.1.exe", "SoundBalancer-v1.5.0.exe", "사운드 밸런서 v1.4.0.exe",
                                             "사운드 밸런서.exe", "sound_balancer.exe", "audio_ducker.exe", "오디오 더킹 v2.exe" })
                    A.True(AppInfo.IsSelfApp(AppInfo.Fold(n)), n);
                foreach (string n in new[] { "Discord.exe", "SoundVolumeView.exe", "Sound Recorder.exe" }) A.False(AppInfo.IsSelfApp(AppInfo.Fold(n)), n);
            });
            T("status counts only apps that are there", () =>
            {
                var h = new Harness(s => { s.ActiveEnabled = true; s.ActiveStyle = "duck"; s.SmoothVolume = false; });
                foreach (string n in new[] { "Music.exe", "closed1.exe", "closed2.exe" }) h.Target(n, t => { t.ActiveOn = true; t.ActivePercent = 30; });
                h.AddApp("Music.exe", 7, 1.0, -20);
                h.Discord(-36, -20);
                h.Run(3);
                A.True(h.Statuses.Last().Contains("앱 1개를 줄이고"), h.Statuses.Last());
            });
            // ── 1.5.0 ──
            Func<Action<Harness>, Harness> raisedThenGone = before =>
            {
                var h = mb(true).Item1;
                h.Run(45);
                A.Near(h.FakeMasterVol.Db, -10.0, 0.3, "raised");
                h.FakeMasterVol.Broken = h.Unplugged = true;
                h.Run(1);
                before(h);
                h.FakeMasterVol.Broken = h.Unplugged = false;
                return h;
            };
            T("raised master: few writes, silent apps move seldom, all comes back", () =>
            {
                var h = new Harness(s => { s.AgcEnabled = true; s.DefaultTarget.AgcOn = true; s.DefaultTarget.AgcTarget = -20; s.DefaultTarget.AgcReleaseMs = 1000; s.AgcMasterBoost = true; s.AgcMasterBoostMaxDb = 20; });
                FakeMeter loud, none;
                h.AddApp("music.exe", 1, out loud, sourceDb: -30, sid: "m");
                var silent = h.AddApp("steam.exe", 2, out none, 0.8, -80, sid: "s");
                h.Scanner.Sessions[1].Active = false;
                h.Scanner.DefaultId = "dev";
                h.Run(10);
                int moves = silent.Log.Count, steps = h.FakeMasterVol.Log.Count, writes = h.JournalWrites;
                var rnd = new Random(3);
                for (int i = 0; i < 60; i++)
                {
                    loud.SourceDb = -34 + rnd.Next(9); h.Run(0.5);
                    A.True(Math.Abs(Db(silent.V / 0.8) + h.MasterBoost) < 1.6, "a silent app is kept level: " + Db(silent.V / 0.8) + " / " + h.MasterBoost);
                }
                A.True(h.FakeMasterVol.Log.Count - steps > 200, "the master moved");
                A.True(h.JournalWrites - writes <= 4, "journal written " + (h.JournalWrites - writes) + " times");
                A.True(silent.Log.Count - moves < 30 * 12, "silent app moved " + (silent.Log.Count - moves) + " times in 30 s");
                h.FakeMasterVol.Db -= 5; h.Run(0.2);            // the user turns the master down: that must be on record at once
                double kept;
                Config.TryDouble(Config.LoadJournal(h.RegPath).First(x => x.ContainsKey("master_db"))["master_db"], out kept);
                A.Near(kept, -25.0, 0.6, "the user's new master volume");
                h.Scanner.Sessions[1].Active = true; h.Run(0.3);
                A.True(Math.Abs(Db(silent.V / 0.8) + h.MasterBoost) < 1.6, "level when it starts to play");
                h.End();
                A.Places(silent.V, 0.8, 3); A.Near(h.FakeMasterVol.Db, -25.0, 0.6);
                A.Eq(Config.LoadJournal(h.RegPath).Count, 0);
            });
            T("raised master: headphones unplugged and plugged back in", () =>
            {
                var h = raisedThenGone(x => { });
                h.End();
                A.Near(h.FakeMasterVol.Db, -20.0, 0.01, "stopped right after");
                h = raisedThenGone(x => { });
                h.Run(45);
                A.Near(h.MasterBaseDb.Value, -20.0, 0.01, "still the user's volume");
                A.Near(h.FakeMasterVol.Db, -10.0, 0.3, "raised from there again");
                h.End();
                A.Near(h.FakeMasterVol.Db, -20.0, 0.01, "stopped later");
            });
            T("raised master: stopped while unplugged, put back at the next start, once", () =>
            {
                raisedThenGone(x => x.End());
                var h = new Harness(null, false);
                h.Unplugged = true; h.RecoverInterruptedVolumes();
                A.Eq(Config.LoadJournal(h.RegPath).Count, 1, "device not here yet: kept");
                h = new Harness(null, false);
                h.FakeMasterVol.Db = -10; h.RecoverInterruptedVolumes();
                A.Near(h.FakeMasterVol.Db, -20.0, 0.01);
                A.Eq(Config.LoadJournal(h.RegPath).Count, 0, "done");
            });
            T("no output device: a quiet retry, not 20 a second", () =>
            {
                var h = mb(true).Item1;
                h.Unplugged = true;
                h.Run(30);
                A.True(h.MasterOpens <= 16, h.MasterOpens + " tries");
                A.Eq(h.DiagnosticLines.Count(l => l.Contains("MASTER_FAIL")), 1);
            });
            foreach (string where in new[] { "dev", "headset" })
            {
                string device = where;
                T("raised master does not make a trigger app read louder [" + device + "]", () =>
                {
                    var h = mb(true).Item1;
                    h.S.ActiveEnabled = true; h.S.ActiveStyle = "duck";
                    var trig = h.Discord(-36, -60);
                    FakeMeter m;
                    var own = h.AddApp("Discord.exe", 9, out m, 1.0, -60);
                    h.S.TargetApps.Add(new TargetCfg { Name = "Discord.exe", AgcOn = false, ActiveOn = false });
                    h.Scanner.Sessions.Last().Device = device; h.ProtectedPids = new HashSet<int> { 9 };
                    h.Run(45);
                    A.Near(h.MasterBoost, 10, 0.3);
                    trig.Level = -42 + 20 * Math.Log10(own.V);       // what a capture of it reads
                    h.Run(1);
                    A.Near(h.GateLevel, -42, 0.3, "its own level");
                    A.False(h.GateOn);
                });
            }
            T("volume % without normalize: nothing to wiggle for", () =>
            {
                var h = new Harness(s => { s.ActiveEnabled = true; s.ActiveStyle = "duck"; s.SmoothVolume = false; });
                h.ProbeEnabled = true; h.MeterWindowS = 0.1;
                h.Target("Music.exe", t => { t.ActiveOn = true; t.ActivePercent = 30; });
                var v = h.AddApp("Music.exe", 7, 1.0, -20);
                h.Discord();
                h.Run(10);
                A.Eq(v.Log.Count, 1, "volume untouched");
            });
            T("an app just started has a name", () =>
            {
                System.Threading.Thread.Sleep(250);
                Processes.Name(AppInfo.OwnPid, 0.0);
                using (var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ping", "-n 5 127.0.0.1") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true }))
                {
                    string name = Processes.Name(p.Id, 0.5);
                    p.Kill();
                    A.Eq(AppInfo.Fold(name), "ping.exe");
                }
            });
            T("a session that could not be read at first is asked again", () =>
            {
                var w = watch(new FEn());
                int asked = 0;
                Func<int> ask = () => w.Refresh((ctl, sid, dev) => ++asked < 3 ? null : new SessionEntry { Pid = 5, Name = "g" }).Count;
                System.Threading.Thread.Sleep(100);
                int found = 0;
                for (int i = 0; i < 5; i++) found = ask();
                A.Eq(found, 1);
            });
            T("idle apps are not listened to, and are the moment they play", () =>
            {
                var e = new RealSync();
                e.InitEngine(Config.Sanitize(null), Harness.TestKey);
                var s = new SessionEntry { Pid = 5, Ncf = "g.exe", Ctl = new FCtl(), Active = false, ActiveAt = -100 };
                e.SessionCache.Add(s);
                var wanted = new HashSet<string> { "g.exe" };
                e.SyncSelfCaptures(wanted); A.Eq(e.SelfCaptures.Count, 0, "idle");
                s.Active = true; e.SyncSelfCaptures(wanted); A.Eq(e.SelfCaptures.Count, 1, "playing");
                s.Active = false; s.ActiveAt = e.Now(); e.SyncSelfCaptures(wanted); A.Eq(e.SelfCaptures.Count, 1, "a short pause");
                s.ActiveAt = e.Now() - 11; e.SyncSelfCaptures(wanted); A.Eq(e.SelfCaptures.Count, 0, "stopped");
            });
            T("a capture that cannot start: said so, retried later", () =>
            {
                var e = new NeverStarts();
                e.InitEngine(Config.Sanitize(null), Harness.TestKey);
                e.SessionCache.Add(new SessionEntry { Pid = 5, Ncf = "g.exe" });
                var wanted = new HashSet<string> { "g.exe" };
                e.SyncSelfCaptures(wanted); e.SyncSelfCaptures(wanted);
                A.True(e.Unheard("g.exe"), "said so");
                A.Eq(e.SelfCaptures.Count, 0, "waits before the next try");
            });
            T("starting a capture does not hold up the window", () =>
            {
                var e = new AudioEngine();
                e.InitEngine(Config.Sanitize(null), Harness.TestKey);
                e.SessionCache.Add(new SessionEntry { Pid = AppInfo.OwnPid, Ncf = "g.exe" });
                var clock = System.Diagnostics.Stopwatch.StartNew();
                e.SyncSelfCaptures(new HashSet<string> { "g.exe" });
                long ms = clock.ElapsedMilliseconds;
                e.StopAllCaptures();
                A.Less(ms, 100, "ms");
            });

            // ── after 1.5.2 ──
            T("an unreleased build (1.5.2b) is offered the next release, not its own base", () =>
            {
                Func<string, string> json = v => "{\"tag_name\":\"v" + v + "\",\"assets\":[{\"browser_download_url\":\"https://github.com/qstluh16/SoundBalancer/releases/download/v" + v +
                    "/a.exe\",\"size\":7,\"digest\":\"sha256:ab\"}]}";
                A.True(Updater.Newer(json("1.5.2"), "1.5.2b") == null, "its base");
                A.Eq(Updater.Newer(json("1.6.0"), "1.5.2b").Version, "1.6.0");
                A.Eq(Updater.NewName(@"C:\a\SoundBalancer-v1.5.2b.exe", "1.6.0"), @"C:\a\SoundBalancer-v1.6.0.exe");
                A.Eq(Updater.NewName(@"C:\a\SoundBalancer-v1.5.2.exe", "1.6.0"), @"C:\a\SoundBalancer-v1.6.0.exe");
                Updater.Newer(json("99.0.0"), AppInfo.Version);       // our own version can be read
            });
            T("shortcuts: every key can be chosen, four of them are saved", () =>
            {
                const int C = HotKey.Ctrl, L = HotKey.Alt, H = HotKey.Shift, W = HotKey.Win;
                for (int vk = 3; vk < 255; vk++) if (HotKey.Plain(vk) == vk)
                {
                    A.True(HotKey.Valid(vk), "alone " + vk); A.True(HotKey.Name(vk).Trim().Length > 0, "named " + vk);
                    if (HotKey.ModifierOf(vk) == 0) A.True(HotKey.Valid(C | L | H | W | vk), "with all modifiers " + vk);
                }
                foreach (int k in new[] { 0, 1, 2, C | 1, 0xA2, 0x5C, C, C | 0x11, 0x100000 | 0x78, -1, int.MaxValue }) A.False(HotKey.Valid(k), k.ToString("X"));
                foreach (int k in new[] { 0x78, C | 0x73, C | L | 'M', C | H | '1' }) A.True(HotKey.Exclusive(k), HotKey.Name(k));
                foreach (int k in new[] { 'M', C | 'C', 0x1B, 0x2E, 0x15, 0x7B, L | 0x73, 5, 0x11, C | L | 0x2E }) A.False(HotKey.Exclusive(k), HotKey.Name(k));
                A.Eq(HotKey.Name(C | L | 'M'), "Ctrl + Alt + M"); A.Eq(HotKey.Name(0x78), "F9"); A.Eq(HotKey.Name(H | C | 0x65), "Ctrl + Shift + 숫자판 5");
                A.Eq(HotKey.Name(HotKey.Alone(C | L)), "Ctrl + Alt"); A.Eq(HotKey.Name(0x15), "한/영"); A.Eq(HotKey.Name(6), "마우스 앞으로");
                // the numbers are those of Windows.Forms
                A.Eq(C, (int)System.Windows.Forms.Keys.Control); A.Eq(L, (int)System.Windows.Forms.Keys.Alt); A.Eq(H, (int)System.Windows.Forms.Keys.Shift);
                Harness.Wipe();
                var s = Config.Sanitize(null);
                A.Eq(s.HotKeys.Sum(), 0, "none at first");
                s.HotKeys = new[] { 0x78, 'M', HotKey.Alone(C | W), 5 };
                Config.Write(s, Harness.TestKey);
                A.Eq(string.Join(",", Config.Load(Harness.TestKey).HotKeys), string.Join(",", s.HotKeys));
                var bad = Config.Sanitize(new Dictionary<string, object> { { "hotkey_power", 1 }, { "hotkey_duck", -5 }, { "hotkey_pause", "x" } });
                A.Eq(bad.HotKeys.Sum(), 0, "a broken value takes no key");
            });
            T("shortcuts: what is pressed is told apart", () =>
            {
                const int C = HotKey.Ctrl, L = HotKey.Alt;
                var k = new KeyTracker();
                double now = 0;
                Func<int, bool> none = vk => false;
                Func<int, bool, int> e = (vk, down) => k.Event(vk, down, now += 0.05, none);
                A.Eq(e('M', true), 'M'); A.Eq(e('M', true), 0, "held: once"); A.Eq(e('M', false), 0);
                A.Eq(e(0xA2, true), 0); A.Eq(e('M', true), C | 'M'); A.Eq(e('M', false), 0); A.Eq(e(0xA2, false), 0, "Ctrl+M is not Ctrl");
                A.Eq(e(0xA3, true), 0); A.Eq(e(0xA3, false), HotKey.Alone(C), "right Ctrl alone");
                e(0x11, true); e(0x12, true); A.Eq(e(0x11, false), HotKey.Alone(C | L), "Ctrl+Alt alone"); A.Eq(e(0x12, false), 0, "once");
                e(0x11, true); A.Eq(e(1, true), C | 1); e(1, false); A.Eq(e(0x11, false), 0, "Ctrl and a click is not Ctrl");
                e(0x11, true); k.Spoil(); A.Eq(e(0x11, false), 0, "Ctrl and the wheel is not Ctrl");
                A.Eq(e(0x76, false), C | 0x76, "a key another program took: only its release comes, maybe just after that of Ctrl"); now += 1; A.Eq(e(0x76, false), 0x76, "and without Ctrl");
                // a release that was never heard (a window with administrator rights was in front)
                e(0x11, true); now += 10; A.Eq(e('M', true), 'M', "Ctrl is up again");
            });
            T("normalize speed per app: saved, old settings keep the one they had", () =>
            {
                var old = Config.Sanitize(new Dictionary<string, object> { { "agc_release_ms", 1000 }, { "target_apps", new[] { "{\"name\":\"Spotify.exe\",\"agc_target\":-18}" } },
                                                                          { "default_target", "{\"agc_target\":-20}" } });
                A.Eq(old.TargetApps[0].AgcReleaseMs, 1000, "listed app"); A.Eq(old.AgcReleaseMs, 1000, "every other app");
                Config.AddTarget(old, "Discord.exe", false);
                A.Eq(old.TargetApps[1].AgcReleaseMs, 1000, "a new app starts from the default row");
                old.TargetApps[0].AgcReleaseMs = 5000; old.TargetApps[1].AgcReleaseMs = 0;
                Harness.Wipe();
                Config.Write(old, Harness.TestKey);
                var back = Config.Load(Harness.TestKey);
                A.Eq(back.TargetApps[0].AgcReleaseMs, 5000); A.Eq(back.TargetApps[1].AgcReleaseMs, 0); A.Eq(back.AgcReleaseMs, 1000);
                A.Eq(Config.Sanitize(new Dictionary<string, object> { { "target_apps", new[] { "{\"name\":\"a.exe\",\"agc_release_ms\":99999}" } } }).TargetApps[0].AgcReleaseMs, 15000, "clamped");
            });
            T("normalize: speed of turning down, per app, saved, as before at the default", () =>
            {
                A.Near(AudioEngine.NormDownRate(AppInfo.DefaultAttackMs), 20.0, 1e-9, "as before"); A.Eq(AppInfo.DefaultAttackMs, 200);
                Func<int, double, double> cut = (ms, wait) =>
                {
                    var h = agc(s => s.DefaultTarget.AgcAttackMs = ms);
                    FakeMeter m;
                    var v = h.AddApp("Game.exe", 7, out m, volume: 1.0, sourceDb: -20);
                    h.Run(5);
                    m.SourceDb = -5; h.Run(wait);
                    return -Db(v.V);
                };
                foreach (int ms in new[] { 1000, 3000, 8000 }) A.Near(cut(ms, ms / 1000.0), 4.0, 0.7, "about 4 dB in the time shown");
                foreach (int ms in new[] { 0, 200, 3000 }) A.Near(cut(ms, 20), 15.0, 0.5, "gets there: " + ms);
                A.Greater(cut(0, 0.2), 14.0, "0: at once"); A.Less(cut(15000, 1), 1.0, "15000: slowly");

                var old = Config.Sanitize(new Dictionary<string, object> { { "target_apps", new[] { "{\"name\":\"Spotify.exe\"}" } }, { "default_target", "{\"agc_target\":-20}" } });
                A.Eq(old.TargetApps[0].AgcAttackMs, 200, "settings from before"); A.Eq(old.DefaultTarget.AgcAttackMs, 200);
                old.DefaultTarget.AgcAttackMs = 900; old.TargetApps[0].AgcAttackMs = 0;
                Config.AddTarget(old, "Discord.exe", false);
                Harness.Wipe();
                Config.Write(old, Harness.TestKey);
                var back = Config.Load(Harness.TestKey);
                A.Eq(back.DefaultTarget.AgcAttackMs, 900); A.Eq(back.TargetApps[0].AgcAttackMs, 0); A.Eq(back.TargetApps[1].AgcAttackMs, 900, "a new app starts from the default row");
                A.Eq(Config.Sanitize(new Dictionary<string, object> { { "target_apps", new[] { "{\"name\":\"a.exe\",\"agc_attack_ms\":99999}" } } }).TargetApps[0].AgcAttackMs, 15000, "clamped");
            });
            T("normalize speed per app: each app is raised at its own", () =>
            {
                var h = agc(s => s.AgcReleaseMs = 1500);
                h.Target("Call.exe", t => { t.AgcOn = true; t.AgcTarget = -20; t.AgcReleaseMs = 300; });
                h.Target("Music.exe", t => { t.AgcOn = true; t.AgcTarget = -20; t.AgcReleaseMs = 8000; });
                FakeMeter a, b, c;
                h.AddApp("Call.exe", 1, out a, sourceDb: -5); h.AddApp("Music.exe", 2, out b, sourceDb: -5); h.AddApp("Other.exe", 3, out c, sourceDb: -5);
                h.Run(4);
                foreach (string n in new[] { "call.exe", "music.exe", "other.exe" }) A.Near(h.St(n).AgcGain, -15, 0.5, n + " turned down alike");
                a.SourceDb = b.SourceDb = c.SourceDb = -15;
                h.Run(1.5);
                double call = h.St("call.exe").AgcGain, other = h.St("other.exe").AgcGain, music = h.St("music.exe").AgcGain;
                A.Greater(call, other + 2, "call faster than the rest"); A.Greater(other, music + 1, "music slower");
                h.Run(60);
                foreach (string n in new[] { "call.exe", "music.exe", "other.exe" }) A.Near(h.St(n).AgcGain, -5, 0.5, n + " gets there");
            });
            T("the folder tells apps with one exe name apart, an update or a temporary folder does not", () =>
            {
                A.Eq(Processes.FolderKey(@"D:\Games\WW\Client\"), @"d:\games\ww\client\");
                A.Eq(Processes.FolderKey(@"C:\Discord\app-1.0.9175\"), Processes.FolderKey(@"C:\Discord\app-1.0.9180\"));
                A.True(Processes.FolderKey(@"D:\Game1\") != Processes.FolderKey(@"D:\Game2\"), "a number that is part of the name");
                A.Eq(Processes.FolderKey(@"C:\Users\a\AppData\Local\Temp\x81\"), ""); A.Eq(Processes.FolderKey(null), "");
                A.True(Processes.FolderKey(Processes.Folder(AppInfo.OwnPid)) == Processes.FolderKey(System.IO.Path.GetDirectoryName(System.Reflection.Assembly.GetExecutingAssembly().Location) + "\\"), "this program");
            });
            // two games with the same exe name, played one after the other: "a" is measured before its volume, "b" is not
            const string Same = "client-win64-shipping.exe";
            Action<Harness, bool, double> play = (h, a, seconds) =>
            {
                FakeMeter m;
                h.Scanner.Sessions.Clear(); h.Meters.Clear();
                h.AddApp("Client-Win64-Shipping.exe", a ? 1 : 2, out m, 1.0, -14, 0.08, 0.1, a ? "a" : "b");
                h.Scanner.Sessions[0].Folder = a ? @"d:\a\" : @"d:\b\";
                m.PreFader = a;
                var rnd = new Random(5);
                for (double t = 0; t < seconds; t += 0.1) { m.SourceDb = -14 + (rnd.NextDouble() + rnd.NextDouble() + rnd.NextDouble() - 1.5) * 4.0; h.Run(0.1); }
            };
            Func<Action<Settings>, Harness> probing = extra =>
            {
                var h = agc(s => { s.SmoothVolume = true; s.AgcMinVolume = 1; if (extra != null) extra(s); });
                h.ProbeEnabled = true; h.FixedLatencyS = 0.08; h.MeterWindowS = 0.1;
                return h;
            };
            T("two games with the same exe name each get their own verdict", () =>
            {
                foreach (bool first in new[] { true, false })
                {
                    var h = probing(null);
                    play(h, first, 120); play(h, !first, 120);
                    A.Eq(string.Join(" ", h.S.PreFaderApps), Same + @"|d:\a\", "a"); A.Eq(string.Join(" ", h.S.FaderCheckedApps), Same + @"|d:\b\", "b");
                    play(h, true, 10); double a = h.St(Same).AgcGain;
                    play(h, false, 10); double b = h.St(Same).AgcGain;
                    Console.WriteLine("      (same sound, a " + a.ToString("F1") + " dB, b " + b.ToString("F1") + " dB)");
                    A.Near(a, -8, 1.5, "a at its target"); A.Near(b, a, 0.5, "b alike");      // (−6 for a steady sound; this one swings)
                }
            });
            T("a verdict saved without a folder: kept, and the wrong one is found out", () =>
            {
                // the entry came from game a; game b must not be taken for one for ever
                var h = probing(s => s.PreFaderApps = new List<string> { Same });
                play(h, false, 120);
                A.True(h.S.FaderCheckedApps.Contains(Same + @"|d:\b\") && h.S.PreFaderApps.Contains(Same), "b checked, a's entry kept");
                play(h, true, 120);
                A.Eq(string.Join(" ", h.S.PreFaderApps), Same + @"|d:\a\", "a's entry now has its folder");
                // "follows its volume" goes to the first app of that name without asking again
                var k = probing(s => s.FaderCheckedApps = new List<string> { "steam.exe", Same });
                play(k, false, 5);
                A.Eq(string.Join(" ", k.S.FaderCheckedApps), "steam.exe " + Same + @"|d:\b\", "taken over"); A.True(k.Saves > 0, "saved");
                A.Eq(k.St(Same).ProbeDiffs.Count, 0, "no wiggle");
                // saved and read back
                Harness.Wipe();
                Config.Write(h.S, Harness.TestKey);
                A.Eq(Config.Load(Harness.TestKey).PreFaderApps[0], Same + @"|d:\a\");
            });
            T("a deleted verdict is found out again while the app plays", () =>
            {
                var h = probing(s => s.FaderCheckedApps = new List<string> { Same + @"|d:\a\" });       // wrong
                play(h, true, 10);
                A.Eq(h.S.PreFaderApps.Count, 0, "believed");
                h.ForgetVerdict(Same + @"|d:\a\");
                A.Eq(h.S.FaderCheckedApps.Count, 0);
                play(h, true, 120);
                A.Eq(string.Join(" ", h.S.PreFaderApps), Same + @"|d:\a\");
                h.ForgetVerdict(Same + @"|d:\a\");
                play(h, true, 120);
                A.Eq(string.Join(" ", h.S.PreFaderApps), Same + @"|d:\a\", "also after it was decided in this run");
            });
            T("why it was reduced: who, which apps, how much; one record per talk", () =>
            {
                var h = duck(s => { s.ActiveStyle = "duck"; s.RestoreHoldMs = 0; s.ProtectedAudioSessionIds = new List<string> { "kept.exe|p-Kept.exe" }; });
                h.S.DefaultTarget.ActiveOn = true; h.S.DefaultTarget.ActivePercent = 25;
                var trig = h.Discord();
                h.AddApp("Music.exe", 7, 1.0, -20); h.AddApp("Kept.exe", 8, 1.0, -20);
                h.Run(5);
                A.Eq(h.DuckLog.Count, 0, "nothing said yet");
                trig.Level = -20; h.Run(4); trig.Level = -60; h.Run(3); trig.Level = -20; h.Run(2);
                A.Eq(h.Ducked, 1, "a session left alone is not counted");
                trig.Level = -60; h.Run(1);
                A.Eq(h.DuckLog.Count, 1, "a short pause is the same talk");
                var r = h.DuckLog[0];
                A.Eq(string.Join(",", r.By), "Discord.exe"); A.Eq(string.Join(",", r.Most.Keys), "Music.exe");
                A.Near(r.Most["Music.exe"], 12.04, 0.1, "25 %"); A.Near(r.End - r.Start, 9, 0.3, "seconds");
                h.Run(AudioEngine.DuckLogGapS + 1); trig.Level = -20; h.Run(1);
                A.Eq(h.DuckLog.Count, 2, "a new talk");
                h.End(); h.Begin();
                A.Eq(h.DuckLog.Count, 2, "kept while switched off and on");
                for (int i = 0; i < 120; i++) { trig.Level = -60; h.Run(11, 0.25, 0.25); trig.Level = -20; h.Run(0.5, 0.25, 0.25); }
                A.Eq(h.DuckLog.Count, 100, "bounded");
            });

            int failed = 0;
            foreach (var t in tests)
            {
                try
                {
                    t.Value();
                    Console.WriteLine("ok    " + t.Key);
                }
                catch (Exception e)
                {
                    failed++;
                    Console.WriteLine("FAIL  " + t.Key + ": " + (e is TestFailed ? e.Message : e.ToString()));
                }
                finally { Harness.Wipe(); }
            }
            Console.WriteLine();
            Console.WriteLine(string.Format("{0} tests, {1} failed", tests.Count, failed));
            return failed == 0 ? 0 : 1;
        }
    }
}
