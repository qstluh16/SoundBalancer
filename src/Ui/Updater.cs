// Updates: finds a newer GitHub release, checks the download by SHA-256 and swaps the exe. No helper process is used.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace SoundBalancer
{
    sealed class Release { public string Version, Url, Sha; public long Size; }

    static class Updater
    {
        const string Repo = "qstluh16/SoundBalancer";
        const string Api = "https://api.github.com/repos/" + Repo + "/releases/latest";
        const string Files = "https://github.com/" + Repo + "/releases/download/";
        const string Page = "https://github.com/" + Repo + "/releases/latest";

        /// <summary>Holds the copy Windows starts at login, and the notes of this class.</summary>
        public static readonly string Home = Path.Combine(Environment.GetEnvironmentVariable("LOCALAPPDATA") ?? Path.GetDirectoryName(Application.ExecutablePath), "SoundBalancer");
        static readonly string SourceNote = Path.Combine(Home, "source.txt"), AskedNote = Path.Combine(Home, "update_asked.txt"),
                               OldNote = Path.Combine(Home, "update_old.txt");

        public static Func<Form> Window;    // the main window, or null while there is none
        public static Func<string> Args;    // extra arguments for the restarted program
        public static Action Quit;
        static bool autoDone, busy;

        // ── GitHub ──
        static byte[] Get(string url, long max)
        {
            ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072;     // TLS 1.2
            var request = (HttpWebRequest)WebRequest.Create(url);
            request.UserAgent = "SoundBalancer";
            request.Timeout = request.ReadWriteTimeout = 15000;
            using (var response = request.GetResponse())
            using (var stream = response.GetResponseStream())
            using (var memory = new MemoryStream())
            {
                var buffer = new byte[65536];
                int n;
                while ((n = stream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    memory.Write(buffer, 0, n);
                    if (memory.Length > max) throw new InvalidDataException("받은 파일의 크기가 다릅니다.");
                }
                return memory.ToArray();
            }
        }

        static Release Latest() { return Newer(System.Text.Encoding.UTF8.GetString(Get(Api, 2000000)), AppInfo.Version); }

        /// <summary>The release in GitHub's answer if it is newer than current, else null.</summary>
        public static Release Newer(string json, string current)
        {
            var d = (Dictionary<string, object>)new JavaScriptSerializer().DeserializeObject(json);
            var version = new Version(((string)d["tag_name"]).TrimStart('v'));
            if (version <= new Version(current.TrimEnd('b'))) return null;       // 1.5.2b: built on top of 1.5.2, not released
            foreach (Dictionary<string, object> a in (object[])d["assets"])
            {
                string url = (string)a["browser_download_url"];
                object digest;
                a.TryGetValue("digest", out digest);
                string sha = digest as string;
                if (!url.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) continue;
                if (!url.StartsWith(Files, StringComparison.Ordinal) || sha == null || !sha.StartsWith("sha256:")) break;
                return new Release { Version = version.ToString(), Url = url, Sha = sha.Substring(7), Size = Convert.ToInt64(a["size"]) };
            }
            throw new InvalidDataException("새 버전 v" + version + " 이 있지만 파일을 확인할 수 없습니다.");
        }

        // ── files ──
        /// <summary>"App v1.2.3.exe" becomes "App v1.3.0.exe"; a name without a version stays.</summary>
        public static string NewName(string path, string version)
        {
            return Path.Combine(Path.GetDirectoryName(path), new Regex(@"\d+\.\d+\.\d+(b\b)?").Replace(Path.GetFileName(path), version, 1));
        }

        static bool Same(string a, string b) { return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase); }

        /// <summary>Puts the new exe beside target. A running exe cannot be overwritten but can be renamed. olds: files to remove later.</summary>
        public static string Place(byte[] data, string target, string version, List<string> olds)
        {
            string dest = NewName(target, version), part = dest + ".part", aside = dest + ".old";
            try
            {
                File.WriteAllBytes(part, data);
                if (File.Exists(dest)) { File.Delete(aside); File.Move(dest, aside); olds.Add(aside); }
                File.Move(part, dest);
            }
            catch
            {
                try { File.Delete(part); } catch { }
                if (olds.Contains(aside)) File.Move(aside, dest);
                throw;
            }
            if (!Same(dest, target)) olds.Add(target);
            return dest;
        }

        /// <summary>Remembers the exe the user opens, so that an update from the login copy also replaces that one.</summary>
        public static void SaveSource(string exe)
        {
            try { Directory.CreateDirectory(Home); File.WriteAllText(SourceNote, exe); } catch { }
        }

        static string Target()
        {
            string exe = Application.ExecutablePath;
            try
            {
                if (Same(Path.GetDirectoryName(exe), Home))
                {
                    string source = File.ReadAllText(SourceNote).Trim();
                    if (File.Exists(source)) return source;
                }
            }
            catch { }
            return exe;
        }

        static void Install(Release r, string args)
        {
            byte[] data = Get(r.Url, r.Size);
            string sha;
            using (var h = SHA256.Create()) sha = BitConverter.ToString(h.ComputeHash(data)).Replace("-", "");
            if (data.Length != r.Size || !sha.Equals(r.Sha, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("받은 파일이 깃허브의 파일과 다릅니다.");
            var olds = new List<string>();
            string dest = Place(data, Target(), r.Version, olds);
            try
            {
                Directory.CreateDirectory(Home);
                File.WriteAllLines(OldNote, olds);
                Process.Start(new ProcessStartInfo(dest, "--updated=" + Process.GetCurrentProcess().Id + args) { UseShellExecute = false }).Dispose();
            }
            catch
            {
                File.Delete(OldNote);
                File.Delete(dest);
                if (olds.Contains(dest + ".old")) File.Move(dest + ".old", dest);
                throw;
            }
        }

        /// <summary>First thing at start: waits for the version that started us to end, then moves its file to the recycle bin.</summary>
        public static void AfterUpdate(string[] args)
        {
            foreach (string a in args)
            {
                if (!a.StartsWith("--updated=")) continue;
                try { using (var p = Process.GetProcessById(int.Parse(a.Substring(10)))) p.WaitForExit(15000); } catch { }
            }
            try
            {
                if (!File.Exists(OldNote)) return;
                foreach (string old in File.ReadAllLines(OldNote))
                {
                    if (!File.Exists(old) || Same(old, Application.ExecutablePath)) continue;
                    using (File.Open(old, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }     // still in use: next start
                    Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(old, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                                                                       Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                }
                File.Delete(OldNote);
            }
            catch { }
        }

        // ── window ──
        static void Run<T>(Func<T> work, Action<T, Exception> done)
        {
            var ui = SynchronizationContext.Current;
            ThreadPool.QueueUserWorkItem(delegate
            {
                T result = default(T);
                Exception error = null;
                try { result = work(); } catch (Exception e) { error = e; }
                ui.Post(delegate { done(result, error); }, null);
            });
        }

        static string Asked() { try { return File.ReadAllText(AskedNote).Trim(); } catch { return ""; } }

        static bool MarkAsked(string version)
        {
            try { Directory.CreateDirectory(Home); File.WriteAllText(AskedNote, version); return true; } catch { return false; }
        }

        /// <summary>The first time the window is shown: tells about a newer version, once per version. Silent when offline.</summary>
        public static void AutoCheck()
        {
            if (autoDone) return;
            autoDone = true;
            Run<Release>(Latest, (r, e) => { if (r != null) Offer(r); });
        }

        static void Offer(Release r)
        {
            if (busy || Asked() == r.Version) return;
            var w = Window();
            if (w == null || !w.CanFocus || w.WindowState == FormWindowState.Minimized)
            {
                // closed to the tray, or another dialog is open: wait for the window
                var t = new System.Windows.Forms.Timer { Interval = 1000 };
                t.Tick += delegate { t.Dispose(); Offer(r); };
                t.Start();
                return;
            }
            if (!MarkAsked(r.Version)) return;      // cannot remember it: better silent than asking every time
            if (Ask(w, r, "[아니요]를 누르면 이 버전은 다시 알리지 않습니다.\n나중에 [설정]의 [업데이트 확인]에서 할 수 있습니다.")) Start(w, r, null);
        }

        static bool Ask(Form w, Release r, string note)
        {
            return MessageBox.Show(w, "새 버전 v" + r.Version + " 이 있습니다. (지금 v" + AppInfo.Version + ")\n업데이트할까요? 받은 뒤 프로그램이 다시 켜집니다.\n\n" + note,
                                   AppInfo.Name + " 업데이트", MessageBoxButtons.YesNo, MessageBoxIcon.Information) == DialogResult.Yes;
        }

        static void Start(Form w, Release r, Action failed)
        {
            busy = true;
            w.UseWaitCursor = true;
            string args = Args();
            Run<bool>(() => { Install(r, args); return true; }, (ok, e) =>
            {
                busy = false;
                if (e == null) { Quit(); return; }
                if (w.IsDisposed) return;
                w.UseWaitCursor = false;
                if (failed != null) failed();
                MessageBox.Show(w, "업데이트하지 못했습니다. 지금 버전을 그대로 씁니다.\n(" + e.Message + ")\n\n직접 받기: " + Page,
                                AppInfo.Name + " 업데이트", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            });
        }

        /// <summary>The [업데이트 확인] button.</summary>
        public static void Check(Form w, Control button)
        {
            if (busy) return;
            busy = true;
            string text = button.Text;
            Action<string> label = t => { button.Text = t; button.Invalidate(); };
            label("확인하는 중…");
            Run<Release>(Latest, (r, e) =>
            {
                busy = false;
                if (w.IsDisposed) return;
                label(text);
                if (e != null)
                    MessageBox.Show(w, "깃허브에서 새 버전을 확인하지 못했습니다.\n인터넷 연결을 확인하고 다시 눌러 주세요.\n(" + e.Message + ")",
                                    AppInfo.Name + " 업데이트", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                else if (r == null)
                    MessageBox.Show(w, "최신 버전입니다. (v" + AppInfo.Version + ")", AppInfo.Name + " 업데이트", MessageBoxButtons.OK, MessageBoxIcon.Information);
                else
                {
                    MarkAsked(r.Version);
                    if (!Ask(w, r, "설정은 그대로 이어집니다.")) return;
                    label("받는 중…");
                    Start(w, r, () => label(text));
                }
            });
        }
    }
}
