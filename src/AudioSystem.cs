// Windows plumbing: audio sessions on every device, master volume, window/process lookups, instance checks.
//
// Memory note (measured on Windows 11 with the Python build): IAudioSessionManager2::GetSessionEnumerator leaks
// about 3 KB inside Windows on every call. So sessions are enumerated once, after that only when Windows reports
// a new session (IAudioSessionNotification) or every 10 minutes as a safety net; between those, cached session
// objects are checked with GetState(), which costs nothing.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace SoundBalancer
{
    interface IVolume
    {
        float Get();
        void Set(float value);
    }

    interface ILevelSource
    {
        double LevelDb { get; }
        bool Alive { get; }
        bool IsProcess { get; }    // process captures run in our own session (own-volume correction applies)
        void Stop();
    }

    /// <summary>A level source that can read below the −60 meter floor.</summary>
    interface IDeepLevel
    {
        double DeepLevelDb { get; }
    }

    interface IMasterVolume
    {
        string DeviceId { get; }
        double MinDb { get; }
        double MaxDb { get; }
        double GetDb();
        void SetDb(double value);
    }

    class SessionEntry
    {
        public IAudioSessionControl2 Ctl;
        public string Sid = "", Device = "", Name = "", Ncf = "", Persistent = "", Folder = "";     // Folder: Processes.FolderKey
        public int Pid;
        public bool Skip, Own;
        public int Tries;                  // skipped because it could not be read yet: asked again this often
        public bool Active = true;         // Windows says a sound stream is running
        public double ActiveAt;
        public IVolume Vol;
        public IAudioMeterInformation Meter;
    }

    interface ISessionScanner
    {
        List<SessionEntry> Scan();
        double? OwnVolume { get; }
        string DefaultDevice { get; }
    }

    class SimpleVolume : IVolume
    {
        readonly ISimpleAudioVolume v;
        public SimpleVolume(ISimpleAudioVolume v) { this.v = v; }
        public float Get() { float f; v.GetMasterVolume(out f); return f; }
        public void Set(float value) { v.SetMasterVolume(value, IntPtr.Zero); }
        public bool Muted { get { bool m; v.GetMute(out m); return m; } }
    }

    static class Clock
    {
        static readonly Stopwatch watch = Stopwatch.StartNew();
        public static double Now { get { return watch.Elapsed.TotalSeconds; } }
        public static double UnixNow { get { return (DateTime.UtcNow - new DateTime(1970, 1, 1)).TotalSeconds; } }
    }

    /// <summary>A background thread in the multithreaded apartment. Windows only delivers session notifications
    /// to MTA clients, and the window runs in an STA, so registrations are made from here.</summary>
    static class MtaWorker
    {
        static readonly BlockingCollection<Action> queue = new BlockingCollection<Action>();
        static Thread thread;
        static readonly object gate = new object();

        public static void Run(Action action, bool wait = false)
        {
            lock (gate)
            {
                if (thread == null)
                {
                    thread = new Thread(Loop) { IsBackground = true, Name = "mta-worker" };
                    thread.SetApartmentState(ApartmentState.MTA);
                    thread.Start();
                }
            }
            var done = new ManualResetEventSlim();
            queue.Add(() => { try { action(); } catch { } finally { done.Set(); } });
            if (wait) done.Wait(3000);      // only on the way out: a slow device must not freeze the window
        }

        static void Loop()
        {
            foreach (var action in queue.GetConsumingEnumerable()) action();
        }
    }

    class SessionNotifier : IAudioSessionNotification
    {
        readonly SessionWatcher watcher;
        public SessionNotifier(SessionWatcher watcher) { this.watcher = watcher; }
        public int OnSessionCreated(IntPtr newSession)
        {
            watcher.Dirty = true;
            watcher.Notifications++;
            return 0;
        }
    }

    /// <summary>The audio sessions of one direction (0 = playback, 1 = recording) on every active device.</summary>
    class SessionWatcher
    {
        const double DevicesS = 3.0;      // re-list devices this often
        const double FullS = 600.0;       // full session enumeration at least this often (safety net)

        class DeviceRecord
        {
            public IAudioSessionManager2 Manager;
            public IAudioSessionManager2 MtaManager;   // the one the notification is registered on
            public SessionNotifier Notifier;
        }

        readonly int flow;
        IMMDeviceEnumerator enumerator;
        readonly Dictionary<string, DeviceRecord> devices = new Dictionary<string, DeviceRecord>();
        readonly Dictionary<string, SessionEntry> entries = new Dictionary<string, SessionEntry>();
        public volatile bool Dirty = true;
        public int Notifications;
        double devicesAt = -1e9, fullAt = -1e9;
        public int DeviceChangeCount, FullScans;

        public SessionWatcher(int flow) { this.flow = flow; }

        public IMMDeviceEnumerator Enumerator { get { return enumerator; } }

        void RefreshDevices(double now)
        {
            devicesAt = now;
            if (enumerator == null) enumerator = Native.CreateEnumerator();
            IMMDeviceCollection collection;
            enumerator.EnumAudioEndpoints(flow, 1, out collection);       // DEVICE_STATE_ACTIVE
            var seen = new HashSet<string>();
            int count;
            collection.GetCount(out count);
            bool changed = false;
            for (int i = 0; i < count; i++)
            {
                IMMDevice device;
                collection.Item(i, out device);
                string id = Native.DeviceId(device);
                seen.Add(id);
                if (devices.ContainsKey(id)) { Native.Release(device); continue; }
                IAudioSessionManager2 manager;
                try
                {
                    Guid iid = Native.IID_IAudioSessionManager2;
                    object obj;
                    device.Activate(ref iid, Native.CLSCTX_ALL, IntPtr.Zero, out obj);
                    manager = (IAudioSessionManager2)obj;
                }
                catch { Native.Release(device); continue; }
                Native.Release(device);
                var record = new DeviceRecord { Manager = manager };
                Register(id, record);
                devices[id] = record;
                changed = true;
            }
            Native.Release(collection);
            foreach (string id in devices.Keys.Where(d => !seen.Contains(d)).ToList())
            {
                Forget(id);
                changed = true;
            }
            if (changed) { Dirty = true; DeviceChangeCount++; }
        }

        void Register(string deviceId, DeviceRecord record)
        {
            var notifier = new SessionNotifier(this);
            MtaWorker.Run(() =>
            {
                var en = Native.CreateEnumerator();
                IMMDevice device;
                en.GetDevice(deviceId, out device);
                Guid iid = Native.IID_IAudioSessionManager2;
                object obj;
                device.Activate(ref iid, Native.CLSCTX_ALL, IntPtr.Zero, out obj);
                var manager = (IAudioSessionManager2)obj;
                IAudioSessionEnumerator sessions;
                manager.GetSessionEnumerator(out sessions);    // Windows only notifies after this was called once
                Native.Release(sessions);
                manager.RegisterSessionNotification(notifier);
                record.MtaManager = manager;
                record.Notifier = notifier;
                Dirty = true;                                  // sessions opened before this was in place
                Native.Release(device);
                Native.Release(en);
            });
        }

        void Forget(string deviceId, bool wait = false)
        {
            DeviceRecord record;
            if (!devices.TryGetValue(deviceId, out record)) return;
            devices.Remove(deviceId);
            // (after its registration, which may still be waiting in the same queue)
            MtaWorker.Run(() =>
            {
                if (record.MtaManager == null) return;
                record.MtaManager.UnregisterSessionNotification(record.Notifier);
                Native.Release(record.MtaManager);
            }, wait);
            Native.Release(record.Manager);
            foreach (string sid in entries.Where(e => e.Value.Device == deviceId).Select(e => e.Key).ToList())
                entries.Remove(sid);
        }

        /// <summary>Up-to-date entries. makeEntry(ctl, sid, deviceId) returns null for ignored sessions.</summary>
        public List<SessionEntry> Refresh(Func<IAudioSessionControl2, string, string, SessionEntry> makeEntry)
        {
            double now = Clock.Now;
            if (enumerator == null || now - devicesAt >= DevicesS)
            {
                try { RefreshDevices(now); }
                catch { enumerator = null; }
            }
            if (Dirty || now - fullAt >= FullS)
            {
                Dirty = false;
                fullAt = now;
                FullScans++;
                var seen = new HashSet<string>();
                foreach (var pair in devices.ToList())
                {
                    IAudioSessionEnumerator sessions;
                    int count;
                    try
                    {
                        pair.Value.Manager.GetSessionEnumerator(out sessions);     // the call that leaks in Windows
                        sessions.GetCount(out count);
                    }
                    catch
                    {
                        // The audio service restarted: this object never works again. Drop the device, so the next
                        // device refresh (within DevicesS) opens it anew and lists its sessions.
                        Forget(pair.Key);
                        continue;
                    }
                    for (int i = 0; i < count; i++)
                    {
                        try
                        {
                            IAudioSessionControl2 control;
                            sessions.GetSession(i, out control);
                            string sid;
                            control.GetSessionInstanceIdentifier(out sid);
                            sid = sid ?? "";
                            seen.Add(sid);
                            if (!entries.ContainsKey(sid))
                            {
                                SessionEntry entry = null;
                                try { entry = makeEntry(control, sid, pair.Key); } catch { }
                                entry = entry ?? new SessionEntry { Skip = true };
                                entry.Ctl = control;
                                entry.Sid = sid;
                                entry.Device = pair.Key;
                                entries[sid] = entry;
                            }
                            else Native.Release(control);
                        }
                        catch { }
                    }
                    Native.Release(sessions);
                }
                foreach (string sid in entries.Keys.Where(k => !seen.Contains(k)).ToList()) entries.Remove(sid);
                foreach (var e in entries.Values) { try { Look(e, now); } catch { } }
            }
            else
            {
                foreach (var pair in entries.ToList())
                {
                    bool expired;
                    try { expired = Look(pair.Value, now) == 2; }
                    catch { expired = true; Dirty = true; }    // not a normal close: list again
                    if (expired) entries.Remove(pair.Key);
                    else if (pair.Value.Skip && pair.Value.Tries++ < 10)
                    {
                        // an app that only just started had no readable name yet; it used to be ignored for good
                        SessionEntry again = null;
                        try { again = makeEntry(pair.Value.Ctl, pair.Key, pair.Value.Device); } catch { }
                        if (again == null) continue;
                        again.Ctl = pair.Value.Ctl;
                        again.Sid = pair.Key;
                        again.Device = pair.Value.Device;
                        entries[pair.Key] = again;
                    }
                }
            }
            return entries.Values.Where(e => !e.Skip).ToList();
        }

        static int Look(SessionEntry e, double now)
        {
            int state;
            e.Ctl.GetState(out state);
            e.Active = state == 1;
            if (e.Active) e.ActiveAt = now;
            return state;
        }

        public void Close()
        {
            foreach (string id in devices.Keys.ToList()) Forget(id, true);
        }
    }

    /// <summary>"My microphone" without opening it: the peak meter of whatever app is recording right now.
    /// Opening the microphone ourselves would switch a Bluetooth headset into its hands-free profile.</summary>
    class CaptureMeter : ILevelSource
    {
        const double StatesS = 0.5;
        public bool Active;
        readonly SessionWatcher watcher = new SessionWatcher(1);
        List<IAudioMeterInformation> recording = new List<IAudioMeterInformation>();
        double statesAt = -1e9;

        public bool Alive { get { return true; } }
        public bool IsProcess { get { return false; } }

        static SessionEntry MakeEntry(IAudioSessionControl2 control, string sid, string device)
        {
            int pid;
            control.GetProcessId(out pid);
            if (pid == AppInfo.OwnPid) return null;
            return new SessionEntry { Meter = (IAudioMeterInformation)control, Pid = pid };
        }

        public double LevelDb
        {
            get
            {
                double now = Clock.Now;
                float peak = 0;
                try
                {
                    if (now - statesAt >= StatesS)
                    {
                        statesAt = now;
                        var list = new List<IAudioMeterInformation>();
                        foreach (var e in watcher.Refresh(MakeEntry))
                        {
                            int state;
                            e.Ctl.GetState(out state);
                            if (state == 1) list.Add(e.Meter);
                        }
                        recording = list;
                        Active = list.Count > 0;
                    }
                    foreach (var m in recording)
                    {
                        float p;
                        m.GetPeakValue(out p);
                        peak = Math.Max(peak, p);
                    }
                }
                catch
                {
                    recording = new List<IAudioMeterInformation>();
                    Active = false;
                    return AppInfo.MeterFloorDb;
                }
                return peak > 0.001 ? Math.Max(AppInfo.MeterFloorDb, 20.0 * Math.Log10(peak)) : AppInfo.MeterFloorDb;
            }
        }

        public void Stop()
        {
            watcher.Close();
            recording = new List<IAudioMeterInformation>();
        }
    }

    /// <summary>The default output device's master volume, in dB (for boosting one app past 100 %).</summary>
    class MasterVolume : IMasterVolume
    {
        readonly IAudioEndpointVolume endpoint;
        public string DeviceId { get; private set; }
        public double MinDb { get; private set; }
        public double MaxDb { get; private set; }

        /// <summary>The default output, or the one with this id.</summary>
        public MasterVolume(string id = null)
        {
            var en = Native.CreateEnumerator();
            IMMDevice device;
            if (id == null) en.GetDefaultAudioEndpoint(0, 1, out device);       // eRender, eMultimedia
            else en.GetDevice(id, out device);
            DeviceId = Native.DeviceId(device);
            Guid iid = Native.IID_IAudioEndpointVolume;
            object obj;
            device.Activate(ref iid, Native.CLSCTX_ALL, IntPtr.Zero, out obj);
            endpoint = (IAudioEndpointVolume)obj;
            float lo, hi, step;
            endpoint.GetVolumeRange(out lo, out hi, out step);
            MinDb = lo;
            MaxDb = hi;
        }

        public double GetDb() { float v; endpoint.GetMasterVolumeLevel(out v); return v; }
        public void SetDb(double value) { endpoint.SetMasterVolumeLevel((float)Math.Max(MinDb, Math.Min(MaxDb, value)), IntPtr.Zero); }
    }

    /// <summary>Playback sessions on every active output device, as entries the engine works with.</summary>
    class SessionScanner : ISessionScanner
    {
        const double DeviceRefreshS = 3.0;
        public readonly SessionWatcher Watcher = new SessionWatcher(0);
        public double? OwnVolume { get; private set; }
        public bool OwnMuted { get; private set; }
        public string DefaultDevice { get; private set; }
        double defaultAt = -1e9;

        static SessionEntry MakeEntry(IAudioSessionControl2 control, string sid, string device)
        {
            int pid;
            control.GetProcessId(out pid);
            var volume = new SimpleVolume((ISimpleAudioVolume)control);
            string persistent;
            control.GetSessionIdentifier(out persistent);
            persistent = persistent ?? "";
            if (pid == AppInfo.OwnPid)
                return new SessionEntry { Own = true, Pid = pid, Vol = volume };   // our capture streams live here
            if (pid == 0)   // Windows system sounds: never controlled, only kept level when the master is raised
                return new SessionEntry { Pid = 0, Name = "Windows 시스템 소리", Ncf = AppInfo.SystemSounds, Persistent = persistent, Vol = volume };
            string name = Processes.Name(pid, 0.5);      // a fresh look: Windows reuses process ids, and this name is kept
            if (name == null) return null;
            return new SessionEntry { Pid = pid, Name = name, Ncf = AppInfo.Fold(name), Persistent = persistent, Vol = volume, Folder = Processes.FolderKey(Processes.Folder(pid)) };
        }

        public List<SessionEntry> Scan()
        {
            double now = Clock.Now;
            var result = new List<SessionEntry>();
            double? own = null;
            bool muted = false;
            foreach (var e in Watcher.Refresh(MakeEntry))
            {
                if (e.Own)
                {
                    try { float v = e.Vol.Get(); own = own.HasValue ? Math.Min(own.Value, v) : v; muted |= ((SimpleVolume)e.Vol).Muted; } catch { }
                }
                else result.Add(e);
            }
            OwnVolume = own;
            OwnMuted = muted;
            if (now - defaultAt >= DeviceRefreshS && Watcher.Enumerator != null)
            {
                defaultAt = now;
                DefaultDevice = DefaultRenderId(Watcher.Enumerator);
            }
            return result;
        }

        public static string DefaultRenderId(IMMDeviceEnumerator en)
        {
            try
            {
                IMMDevice device;
                en.GetDefaultAudioEndpoint(0, 1, out device);
                string id = Native.DeviceId(device);
                Native.Release(device);
                return id;
            }
            catch { return null; }
        }

        public void Close() { Watcher.Close(); }
    }

    class WindowApp
    {
        public string Name, Title;
        public int Pid;
    }

    /// <summary>Process names and parents from one Toolhelp snapshot (cheap, and it has the .exe names).</summary>
    static class Processes
    {
        class Info { public string Name; public int Parent; }
        static Dictionary<int, Info> snapshot = new Dictionary<int, Info>();
        static double snapshotAt = -1e9;

        static void Refresh()
        {
            var map = new Dictionary<int, Info>();
            IntPtr handle = Native.CreateToolhelp32Snapshot(2, 0);    // TH32CS_SNAPPROCESS
            if (handle == IntPtr.Zero || handle == new IntPtr(-1)) return;
            try
            {
                var entry = new PROCESSENTRY32 { dwSize = Marshal.SizeOf(typeof(PROCESSENTRY32)) };
                if (Native.Process32FirstW(handle, ref entry))
                {
                    do { map[entry.th32ProcessID] = new Info { Name = entry.szExeFile, Parent = entry.th32ParentProcessID }; }
                    while (Native.Process32NextW(handle, ref entry));
                }
            }
            finally { Native.CloseHandle(handle); }
            snapshot = map;
            snapshotAt = Clock.Now;
        }

        /// <summary>The process's exe name (e.g. "Spotify.exe"), or null when it is gone.</summary>
        public static string Name(int pid, double ttlS = 30.0)
        {
            Info info;
            double now = Clock.Now;
            if (now - snapshotAt < ttlS && snapshot.TryGetValue(pid, out info)) return info.Name;
            if (now - snapshotAt > 0.2) Refresh();
            if (snapshot.TryGetValue(pid, out info)) return info.Name;
            string path = ExePath(pid);         // started after a snapshot this fresh
            return path != null ? System.IO.Path.GetFileName(path) : null;
        }

        public static bool PidAlive(int pid, string name)
        {
            string current = Name(pid, 5.0);
            return current != null && string.Equals(current, name, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>The main process of an app without a visible window (closed to the tray): the one not started by
        /// another process of the same name. 0 when it is not running.</summary>
        public static int MainPid(string name)
        {
            Refresh();
            foreach (var kv in snapshot)
            {
                Info parent;
                if (string.Equals(kv.Value.Name, name, StringComparison.OrdinalIgnoreCase) &&
                    !(snapshot.TryGetValue(kv.Value.Parent, out parent) && string.Equals(parent.Name, name, StringComparison.OrdinalIgnoreCase)))
                    return kv.Key;
            }
            return 0;
        }

        /// <summary>The exe of a running app by its name (for its icon), or null.</summary>
        public static string PathOf(string name)
        {
            if (Clock.Now - snapshotAt > 5.0) Refresh();
            foreach (var kv in snapshot)
            {
                if (!string.Equals(kv.Value.Name, name, StringComparison.OrdinalIgnoreCase)) continue;
                string path = ExePath(kv.Key);
                if (path != null) return path;
            }
            return null;
        }

        /// <summary>The folder of a process's exe with a trailing separator, or null when Windows won't tell.</summary>
        public static string Folder(int pid)
        {
            string path = ExePath(pid);
            return path != null ? System.IO.Path.GetDirectoryName(path).TrimEnd('\\') + "\\" : null;
        }

        /// <summary>Tells apps with the same exe name apart (many games are client-win64-shipping.exe): the folder, with
        /// version numbers left out so that an updated app is still the same one. "": unknown, or unpacked anew into a
        /// temporary folder at every start.</summary>
        public static string FolderKey(string folder)
        {
            string f = AppInfo.Fold(folder);
            return f.Contains(@"\temp\") ? "" : System.Text.RegularExpressions.Regex.Replace(f, @"\d+(\.\d+)+", "#");
        }

        static string ExePath(int pid)
        {
            IntPtr handle = Native.OpenProcess(0x1000, false, pid);    // PROCESS_QUERY_LIMITED_INFORMATION
            if (handle == IntPtr.Zero) return null;
            try
            {
                var buffer = new StringBuilder(1024);
                int size = buffer.Capacity;
                return Native.QueryFullProcessImageNameW(handle, 0, buffer, ref size) ? buffer.ToString() : null;
            }
            finally { Native.CloseHandle(handle); }
        }

        /// <summary>A different app that merely was started by this one (a browser opened by a Discord link), not one of
        /// its helpers: installed in an unrelated folder. When in doubt it is a helper.</summary>
        public static bool IsOtherApp(string folder, string otherFolder, string otherName)
        {
            if (folder == null || otherFolder == null || AppInfo.Fold(otherName) == "msedgewebview2.exe") return false;
            return !folder.StartsWith(otherFolder, StringComparison.OrdinalIgnoreCase) &&
                   !otherFolder.StartsWith(folder, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>The given processes plus their children and (up to a shell) their parents. Other apps among them are
        /// left out; those that were started from below a given process are reported in strangers.</summary>
        public static HashSet<int> Family(IEnumerable<int> pids) { return Family(pids, new HashSet<int>()); }

        public static HashSet<int> Family(IEnumerable<int> pids, HashSet<int> strangers)
        {
            Refresh();
            var protectedPids = new HashSet<int>(pids);
            var stopNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
                "explorer.exe", "services.exe", "winlogon.exe", "wininit.exe", "userinit.exe",
                "cmd.exe", "powershell.exe", "pwsh.exe", "python.exe", "pythonw.exe" };
            var children = new Dictionary<int, List<int>>();
            foreach (var kv in snapshot)
            {
                if (kv.Key == kv.Value.Parent) continue;
                List<int> list;
                if (!children.TryGetValue(kv.Value.Parent, out list)) children[kv.Value.Parent] = list = new List<int>();
                list.Add(kv.Key);
            }
            foreach (int root in protectedPids.ToList())
            {
                if (!snapshot.ContainsKey(root)) continue;
                string home = Folder(root);
                var stack = new Stack<int>();
                stack.Push(root);
                var visited = new HashSet<int>();
                while (stack.Count > 0)
                {
                    int p = stack.Pop();
                    if (!visited.Add(p)) continue;
                    // (a stranger's own children are strangers too: the app's capture hears them all)
                    if (p != root && (strangers.Contains(p) || IsOtherApp(home, Folder(p), snapshot[p].Name)))
                    {
                        strangers.Add(p);
                        if (children.ContainsKey(p)) foreach (int k in children[p]) strangers.Add(k);
                    }
                    else protectedPids.Add(p);
                    List<int> kids;
                    if (children.TryGetValue(p, out kids)) foreach (int k in kids) stack.Push(k);
                }
                int current = root;
                for (int depth = 0; depth < 32; depth++)
                {
                    Info info;
                    if (!snapshot.TryGetValue(current, out info)) break;
                    int parent = info.Parent;
                    Info parentInfo;
                    if (parent == 0 || parent == current || !snapshot.TryGetValue(parent, out parentInfo)) break;
                    if (stopNames.Contains(parentInfo.Name) || IsOtherApp(home, Folder(parent), parentInfo.Name)) break;
                    protectedPids.Add(parent);
                    current = parent;
                }
            }
            return protectedPids;
        }

        /// <summary>Every visible, titled top-level window as (process name, pid, title).</summary>
        public static List<WindowApp> WindowedApps()
        {
            var found = new Dictionary<string, WindowApp>();
            Native.EnumWindows((hwnd, lp) =>
            {
                if (!Native.IsWindowVisible(hwnd)) return true;
                int length = Native.GetWindowTextLengthW(hwnd);
                if (length <= 0) return true;
                var buffer = new StringBuilder(length + 1);
                Native.GetWindowTextW(hwnd, buffer, length + 1);
                int pid;
                Native.GetWindowThreadProcessId(hwnd, out pid);
                string name = Name(pid, 5.0);
                if (name != null) found[name + "\0" + pid] = new WindowApp { Name = name, Pid = pid, Title = buffer.ToString() };
                return true;
            }, IntPtr.Zero);
            return found.Values.ToList();
        }

        /// <summary>Other running copies of this program (any version, Python or C#).</summary>
        public static List<KeyValuePair<int, string>> OtherInstances()
        {
            Refresh();
            var others = new List<KeyValuePair<int, string>>();
            foreach (var kv in snapshot)
            {
                string name = AppInfo.Fold(kv.Value.Name);
                if (kv.Key == AppInfo.OwnPid || !name.EndsWith(".exe") || !AppInfo.IsSelfApp(name)) continue;
                others.Add(new KeyValuePair<int, string>(kv.Key, kv.Value.Name));
            }
            return others;
        }

        public static void Kill(IEnumerable<int> pids)
        {
            var procs = new List<Process>();
            foreach (int pid in pids)
            {
                try { var p = Process.GetProcessById(pid); p.Kill(); procs.Add(p); } catch { }
            }
            foreach (var p in procs) { try { p.WaitForExit(3000); } catch { } }
        }

        /// <summary>Hand memory pages we are not using back to Windows (they come back on demand).</summary>
        public static void TrimWorkingSet()
        {
            try { Native.EmptyWorkingSet(Native.GetCurrentProcess()); } catch { }
        }

        public static bool IsSupported()
        {
            // Per-process capture (process loopback) needs Windows 10 2004 (build 19041) or later.
            // Environment.OSVersion lies (says Windows 8) without a manifest, so ask ntdll.
            try
            {
                var info = new OSVERSIONINFOEX { dwOSVersionInfoSize = Marshal.SizeOf(typeof(OSVERSIONINFOEX)) };
                if (RtlGetVersion(ref info) == 0) return info.dwMajorVersion > 10 || (info.dwMajorVersion == 10 && info.dwBuildNumber >= 19041);
            }
            catch { }
            return false;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct OSVERSIONINFOEX
        {
            public int dwOSVersionInfoSize, dwMajorVersion, dwMinorVersion, dwBuildNumber, dwPlatformId;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szCSDVersion;
            public short wServicePackMajor, wServicePackMinor, wSuiteMask;
            public byte wProductType, wReserved;
        }

        [DllImport("ntdll.dll")]
        static extern int RtlGetVersion(ref OSVERSIONINFOEX info);
    }
}
