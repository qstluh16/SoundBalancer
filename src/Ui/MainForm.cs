// 사운드 밸런서 — the main window. Audio logic lives in Engine.cs, settings in Config.cs.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using Microsoft.Win32;

namespace SoundBalancer
{
    class UiEngine : AudioEngine
    {
        public MainForm Form;
        public override void SetStatus(string text) { if (Form != null) Form.EngineStatus(text); }
        public override void RequestSave() { if (Form != null) Form.ScheduleSave(); }
        // the only job is the volume glide, every 10 ms: one timer that is kept, making a new one each step cost more than the glide
        Timer glide;
        Action next;
        protected override object Schedule(int ms, Action action)
        {
            if (glide == null)
            {
                glide = new Timer();
                glide.Tick += (s, e) =>
                {
                    var step = next;
                    next = null;
                    if (step != null) step();
                    if (next == null) glide.Stop();
                };
            }
            next = action;
            if (!glide.Enabled) { glide.Interval = ms; glide.Start(); }
            return glide;
        }
        bool fine;
        [System.Runtime.InteropServices.DllImport("winmm.dll")] static extern uint timeBeginPeriod(uint ms);
        [System.Runtime.InteropServices.DllImport("winmm.dll")] static extern uint timeEndPeriod(uint ms);
        protected override void FineTimer(bool on)
        {
            if (on == fine) return;
            fine = on;
            if (on) timeBeginPeriod(1); else timeEndPeriod(1);
        }
    }

    /// <summary>A menu on the left and the page chosen there. What is on the pages is in Pages.cs.</summary>
    partial class MainForm : Form, ILayoutHost
    {
        class Row { public bool Duck; public AppIcon Icon; public LevelBar Bar; public Txt Readout; public double ReadAt; public TriggerCfg Trigger; public TargetCfg Target; public string Ncf; }

        public readonly UiEngine E = new UiEngine();
        public Settings S { get { return E.S; } }
        const int HomePage = 0, DuckPage = 1, NormPage = 2, WhyPage = 3, KeysPage = 4, SettingsPage = 5;
        static readonly string[] PageNames = { "홈", "말할 때 줄이기", "소리 크기 맞추기", "왜 줄었나요?", "단축키", "설정" };
        readonly NavButton[] nav = new NavButton[6];
        VBox menu, powerBox;
        int page;
        ScrollHost body;
        Check power;
        Txt powerText, toast;
        FlatButton rest;
        string statusText = "꺼져 있습니다";
        bool stoppedByTabs;         // both features were switched off: switching one on starts again
        double noticeUntil;
        readonly List<Row> rows = new List<Row>();
        bool quitting, resumeIfStaying;
        object saveJob, trimJob, toastJob;
        readonly Timer tickTimer = new Timer { Interval = AudioEngine.TickMs };
        double lastTick;
        int uiTick;
        Form manualWindow;

        public MainForm()
        {
            AutoScaleMode = AutoScaleMode.None;
            Text = AppInfo.Title;
            var saved = Config.Load();
            Theme.SetDark(saved.DarkMode);
            BackColor = Theme.Surface;
            Font = Theme.F(10);
            Icon = Ui.AppIconAt(SystemInformation.IconSize);
            var area = Screen.PrimaryScreen.WorkingArea;
            int w = Math.Min(Theme.Px(1040), area.Width - 40), h = Math.Min(Theme.Px(800), area.Height - 60);
            StartPosition = FormStartPosition.Manual;
            SetBounds(area.Left + (area.Width - w) / 2, area.Top + Math.Max(0, (area.Height - h) / 2 - 20), w, h);
            MinimumSize = new Size(Math.Min(Theme.Px(960), w), Math.Min(Theme.Px(480), h));   // a small screen with large scaling: never bigger than it
            DoubleBuffered = true;

            E.Form = this;
            E.InitEngine(saved);
            if (S.StartupEnabled && !Program.TestMode)
            {
                try { ConfigureStartup(true); } catch { }
            }
            tickTimer.Tick += (s, e) => CheckAudio();
            BuildShell();
            BuildBody();
            int recovered = E.RecoverInterruptedVolumes();
            if (recovered > 0) SetStatus("이전 실행에서 조절된 음량을 " + recovered + "개 오디오 세션에서 복귀시켰습니다.");
            Ui.After(1000, WatchWhileOff);
            Ui.After(8000, TrimMemory);     // start-up-only code and data are not needed afterwards
            var handle = Handle;            // so BeginInvoke works while hidden in the tray
        }

        // ── layout ──
        public void Relayout() { Lay.Pass(RelayoutNow); }

        void RelayoutNow()
        {
            int w = ClientSize.Width, h = ClientSize.Height, mw = Theme.Px(212);
            if (w <= mw || h <= 0 || menu == null) return;
            int ph = powerBox.MeasureSize(mw).Height;
            menu.SetBounds(0, 0, mw, Math.Max(0, h - ph));
            menu.DoLayout();
            powerBox.SetBounds(0, h - ph, mw, ph);
            powerBox.DoLayout();
            Place(body, new Rectangle(mw, 0, w - mw, h));
            PlaceToast();
            menu.Invalidate(true);
            powerBox.Invalidate(true);
        }

        /// <summary>A new size re-lays the column by itself (its OnResize); only an unchanged size needs asking.</summary>
        static void Place(ScrollHost host, Rectangle r)
        {
            bool same = host.Size == r.Size;
            host.Bounds = r;
            if (same) host.Relayout();
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (WindowState != FormWindowState.Minimized) Relayout();
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            ActiveControl = null;        // Space must not switch the program off by accident
            Relayout();
            Updater.Window = () => Visible ? this : null;
            Updater.Args = () => E.Running || Paused ? " --resume" : "";
            Updater.Quit = QuitApp;
            Updater.AutoCheck();
        }

        void BuildShell()
        {
            SuspendLayout();
            menu = new VBox(Theme.Side) { Padding = Ui.P(12, 14, 12, 0) };
            for (int i = 0; i < nav.Length; i++)
            {
                int index = i;
                nav[i] = menu.Add(new NavButton(PageNames[i], i) { Command = () => GoTo(index) }, Ui.P(0, 0, 0, 4));
            }
            powerBox = new VBox(Theme.Side) { Padding = Ui.P(12, 0, 12, 14) };
            var card = powerBox.Add(new VBox(Theme.Bg) { BorderColor = Theme.Bg, Padding = Ui.P(14, 12, 14, 14) });
            var line = card.Add(new HBox(Theme.Bg));
            powerText = line.Left(new Txt("꺼짐", Theme.F(12, true), Theme.Ink, Theme.Bg));
            power = line.Right(new Check("", E.Running, null, 20) { AccessibleName = "사운드 밸런서 켜기" });
            power.Changed += () => BeginInvoke(new Action(ToggleMonitoring));
            rest = card.Add(new FlatButton("", Rest, "secondary", Theme.F(10), 10, 8), Ui.P(0, 10, 0, 0));
            body = new ScrollHost(Theme.Surface);
            body.Content.Padding = Ui.P(28, 22, 28, 22);
            toast = new Txt("", Theme.F(10, true), Theme.Surface, Theme.Ink, true) { Radius = Theme.Px(12), Padding = Ui.P(18, 10, 18, 10), Visible = false };
            foreach (var c in new Control[] { menu, powerBox, body, toast }) Controls.Add(c);     // also the order Tab goes
            toast.BringToFront();
            ResumeLayout(false);
            ShowPower();
            ShowStatus();
        }

        protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); Theme.Frame(this); SetHotKeys(); }

        /// <summary>Everything is built anew in the other colours, at the same place.</summary>
        void SetDark(bool dark)
        {
            S.DarkMode = dark;
            SaveSettings();
            int offset = body.Offset;
            Theme.SetDark(dark);
            BackColor = Theme.Surface;
            Theme.Frame(this);
            foreach (var c in Controls.Cast<Control>().ToList()) c.Dispose();
            BuildShell();
            BuildBody();
            body.ScrollBy(offset);
        }

        void ToggleFeature(bool duck)
        {
            if (duck) S.ActiveEnabled = !S.ActiveEnabled; else S.AgcEnabled = !S.AgcEnabled;
            SaveSettings();
            BuildBody();
            if (E.Running && !E.AnyFeatureOn()) { Stop(); stoppedByTabs = true; }
            else if (stoppedByTabs && !E.Running) { if (Start(true)) noticeUntil = 0; }
            else
            {
                bool was = E.Running;
                RestartIfRunning();
                stoppedByTabs = was && !E.Running;      // the feature that is left has no app to listen to
            }
        }

        static Control FocusedIn(ContainerControl c)
        {
            while (c.ActiveControl is ContainerControl) c = (ContainerControl)c.ActiveControl;
            return c.ActiveControl;
        }

        static Control Named(Control root, string name)
        {
            foreach (Control c in root.Controls)
            {
                var hit = (c.AccessibleName ?? c.Text) == name && c.CanSelect ? c : Named(c, name);
                if (hit != null) return hit;
            }
            return null;
        }

        void GoTo(int to)
        {
            if (page == to) return;
            page = to;
            BuildBody();
            body.ScrollTop();
        }

        /// <summary>Builds the current page anew. From a control's own event use Rebuild: this disposes that control.</summary>
        public void BuildBody()
        {
            rows.Clear();
            headline = null;
            sign = null;
            why = null;
            whyTop = null;
            for (int i = 0; i < nav.Length; i++) nav[i].Set(i == page, i == DuckPage ? !S.ActiveEnabled : i == NormPage && !S.AgcEnabled);
            var content = body.Content;
            var focused = FocusedIn(this);          // the keyboard stays where it was
            string name = focused != null && content.Contains(focused) ? focused.AccessibleName ?? focused.Text : null;
            content.SuspendLayout();
            content.ClearItems();
            new Action[] { BuildHome, BuildDuck, BuildNorm, BuildWhy, BuildKeys, BuildSettings }[page]();
            content.ResumeLayout(false);
            UpdateMeters();
            ShowStatus();
            Relayout();
            var again = string.IsNullOrEmpty(name) ? null : Named(content, name);
            if (again != null) again.Focus(); else if (name != null) ActiveControl = null;
        }

        void Rebuild() { BeginInvoke(new Action(BuildBody)); }

        List<TargetCfg> Listed(bool duck) { return S.TargetApps.Where(t => duck ? t.InDuck : t.InAgc).ToList(); }

        static string Show(string exe) { return AppInfo.Show(exe); }

        static string Num(double v) { return F0(v).Replace('-', '−'); }

        static string F0(double v) { return Math.Round(v, MidpointRounding.ToEven).ToString("F0", CultureInfo.InvariantCulture); }
        public void ScheduleSave()
        {
            if (saveJob != null) Ui.Cancel(saveJob);
            saveJob = Ui.After(400, SaveSettings);
        }

        public void SaveSettings()
        {
            if (saveJob != null) { Ui.Cancel(saveJob); saveJob = null; }
            if (S.TriggerApps.Count > 0)
            {
                S.TriggerName = S.TriggerApps[0].Name;
                S.TriggerTitle = S.TriggerApps[0].Title ?? "";
            }
            try { Config.Write(S); }
            catch (Exception e) { SetStatus("설정을 저장하지 못했습니다: " + e.Message); }
        }

        public void RefreshApps() { E.RefreshAppLists(); }

        void AddTriggers()
        {
            var picks = ExclusionDialogs.AddApps(this, "소리를 들을 앱 추가", "이 앱에서 소리가 나면 다른 앱을 줄입니다. 🔊 는 지금 소리를 내는 앱입니다.", true,
                (n, title) => S.TriggerApps.Any(a => AppInfo.Fold(a.Name) == AppInfo.Fold(n) && AppInfo.Fold(a.Title) == AppInfo.Fold(title)));
            var added = new List<string>();
            foreach (var p in picks)
            {
                if (S.TriggerApps.Any(a => AppInfo.Fold(a.Name) == AppInfo.Fold(p.Key) && AppInfo.Fold(a.Title) == AppInfo.Fold(p.Value))) continue;
                S.TriggerApps.Add(new TriggerCfg { Name = p.Key, Title = p.Value });
                added.Add(Show(p.Key));
            }
            Added(added, picks.Count);
        }

        void AddTargets(bool duck)
        {
            var picks = ExclusionDialogs.AddApps(this, duck ? "줄일 앱 추가" : "크기를 맞출 앱 추가", "이 앱만의 값을 따로 정합니다. 🔊 는 지금 소리를 내는 앱입니다.", false,
                (n, title) => Listed(duck).Any(a => AppInfo.Fold(a.Name) == AppInfo.Fold(n)));
            Added(picks.Where(p => Config.AddTarget(S, p.Key, duck)).Select(p => Show(p.Key)).ToList(), picks.Count);
        }

        void Added(List<string> names, int picked)
        {
            if (picked == 0) return;
            if (names.Count == 0) { SetStatus("이미 등록된 앱입니다."); return; }
            SaveSettings();
            E.NextScan = 0;
            BuildBody();
            SetStatus(string.Join(", ", names) + " 추가했습니다.");
        }

        // ── monitoring control ──
        void ToggleMonitoring()
        {
            if (E.Running) Stop();
            else if (Start()) noticeUntil = 0;       // "껐습니다" no longer holds
            ShowPower();             // the switch goes back when it could not start
        }

        void ShowPower()
        {
            power.Set(E.Running);
            powerText.Set(Paused ? "쉬는 중" : E.Running ? "켜짐" : "꺼짐", Theme.Ink);
            rest.SetKind("secondary", Paused ? "바로 다시 켜기" : PauseMinutes + "분 쉬기");
            rest.Enabled = E.Running || Paused;
            ShowTray();
        }

        /// <summary>Why the settings do not allow starting, or null.</summary>
        string Missing()
        {
            if (!E.AnyFeatureOn()) return "두 기능이 모두 꺼져 있습니다. 홈에서 하나를 켜세요.";
            if (!S.AgcEnabled && !S.TriggerApps.Any(t => t.On)) return "소리를 들을 앱이 없습니다. '말할 때 줄이기'에 디스코드 같은 앱을 추가하거나 내 마이크를 켜세요.";
            return null;
        }

        public bool Start(bool silent = false)
        {
            tickTimer.Stop();
            Func<string, string, bool> fail = (title, message) =>
            {
                if (!silent) MessageBox.Show(this, message, title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return false;
            };
            if (!Processes.IsSupported()) return fail("지원되지 않는 Windows", "Windows 10 2004 이상이 필요합니다.");
            if (Missing() != null) return fail(AppInfo.Name, Missing());
            try
            {
                E.GetScanner();
                SaveSettings();
            }
            catch (Exception e) { return fail("시작 실패", e.Message); }
            EndPause();
            stoppedByTabs = false;
            lastTick = Clock.Now;
            E.Begin();
            E.WriteDiagnostic("START", string.Format("active={0} style={1} agc={2} release={3} attack={8} mode={4} latency_ms={5} triggers=[{6}] targets=[{7}]",
                S.ActiveEnabled, S.ActiveStyle, S.AgcEnabled, S.AgcReleaseMs, S.MeasureMode, S.LatencyMs,
                string.Join(", ", S.TriggerApps.Select(t => t.Name)), string.Join(", ", S.TargetApps.Select(t => t.Name)), S.DefaultTarget.AgcAttackMs));
            ShowPower();
            tickTimer.Start();
            CheckAudio();
            return true;
        }

        /// <summary>Start watching after a Windows login. Right after login the audio service and devices may not be
        /// ready yet, so keep retrying for about three minutes instead of giving up after one try.</summary>
        public void AutoStartMonitoring(int attempt = 0)
        {
            if (E.Running || quitting) return;
            bool started;
            try { started = Start(true); }
            catch (Exception e)
            {
                started = false;
                E.WriteDiagnostic("AUTOSTART", "attempt " + (attempt + 1) + " failed: " + e.Message);
            }
            if (started)
            {
                noticeUntil = 0;
                if (attempt > 0) E.WriteDiagnostic("AUTOSTART", "started on attempt " + (attempt + 1));
                return;
            }
            if (Missing() != null) { SetStatus(Missing()); return; }     // waiting would not change this
            if (attempt < 36)
            {
                SetStatus("소리 장치를 기다리는 중…");
                Ui.After(5000, () => AutoStartMonitoring(attempt + 1));
            }
            else SetStatus("켜지 못했습니다. 왼쪽 아래 스위치를 눌러 다시 켜 보세요.");
        }

        public void Stop(bool status = true)
        {
            tickTimer.Stop();
            EndPause();
            stoppedByTabs = false;
            E.End();
            ShowPower();
            UpdateMeters();
            if (status) SetStatus("껐습니다. 모든 앱의 음량을 원래대로 되돌렸습니다.");
        }

        public void RestartIfRunning()
        {
            if (!E.Running) return;
            Stop(false);
            if (!Start(true)) SetStatus(Missing() ?? "다시 켜지 못했습니다. 왼쪽 아래 스위치를 눌러 보세요.");
        }

        /// <summary>Switched off or on a break: an app that had closed while turned down still gets its volume back when it opens.</summary>
        void WatchWhileOff()
        {
            if (quitting) return;
            if (!E.Running && E.WaitingToPutBack) { try { E.ScanSessions(); } catch { } }     // no audio right now: tried again
            Ui.After(1000, WatchWhileOff);
        }

        void CheckAudio()
        {
            if (!E.Running) { tickTimer.Stop(); return; }
            double now = Clock.Now;
            double dt = Math.Max(0.001, Math.Min(0.25, now - lastTick));
            lastTick = now;
            try { E.Tick(now, dt); }
            catch (Exception error)
            {
                E.WriteDiagnostic("ERROR", error.ToString());
                E.Restore();
                E.State.Clear();
                SetStatus("음량 조절 오류: " + error.Message);
            }
            uiTick++;
            if (uiTick % 2 == 0)
            {
                if (WindowVisible()) UpdateMeters();   // nobody sees the meters while hidden in the tray
                if (mini != null) mini.Meters();
            }
            if (uiTick % 5 == 0) ShowTray();
        }

        // ── meters ──
        public bool WindowVisible() { return Visible && WindowState != FormWindowState.Minimized; }

        /// <summary>A message for the user. It stays a few seconds: the engine reports 20 times a second.</summary>
        public void SetStatus(string text)
        {
            noticeUntil = Clock.Now + 5;
            statusText = text;
            ShowStatus();
            if (toastJob != null) Ui.Cancel(toastJob);
            toastJob = Ui.After(5100, () => { toastJob = null; ShowStatus(); });
        }

        public void EngineStatus(string text)
        {
            if (Clock.Now >= noticeUntil) statusText = text;
            ShowStatus();
        }

        /// <summary>0: off, 1: on, 2: reducing something now.</summary>
        int Doing() { return !E.Running ? 0 : E.Ducked > 0 ? 2 : 1; }

        /// <summary>The home page has it as its title; elsewhere a message shows at the bottom for a while.</summary>
        void ShowStatus()
        {
            if (WindowVisible() || !Created)
            {
                if (headline != null) headline.Set(Headline(), Theme.Ink);
                bool say = headline == null && Clock.Now < noticeUntil;
                if (say && toast.Text != statusText) { toast.Text = statusText; PlaceToast(); }
                if (toast.Visible != say) toast.Visible = say;
            }
            if (mini != null) mini.Status(statusText, Doing());
        }

        /// <summary>Only the first part while it runs: the numbers are on the app rows.</summary>
        string Headline()
        {
            int more = E.Running ? statusText.IndexOf(" · ", StringComparison.Ordinal) : -1;
            return more > 0 ? statusText.Substring(0, more) : statusText;
        }

        void PlaceToast()
        {
            int w = Math.Min(toast.MeasureSize(0).Width + Theme.Px(4), body.Width - Theme.Px(40)), h = toast.MeasureSize(w).Height;
            toast.SetBounds(body.Left + (body.Width - w) / 2, ClientSize.Height - h - Theme.Px(18), w, h);
            toast.Invalidate();
        }

        const double Quiet = AppInfo.MeterFloorDb + 0.5;

        void UpdateMeters()
        {
            if (sign != null) sign.Set(E.Running && S.ActiveEnabled && E.GateOn);
            if (why != null && (uiTick % 10 == 0 || !E.Running)) ShowWhy();
            foreach (var row in rows)
            {
                if (uiTick % 40 == 0 && WindowVisible()) row.Icon.Look();
                if (row.Trigger != null) { ShowTrigger(row); continue; }
                AppState st = null;
                if (row.Ncf != null) E.State.TryGetValue(row.Ncf, out st); else st = Loudest(row.Duck);
                if (row.Duck) ShowDuck(row, st); else ShowNorm(row, st);
            }
        }

        /// <summary>The loudest app that has no row of its own; the row of every other app shows it.</summary>
        AppState Loudest(bool duck)
        {
            var own = new HashSet<string>(Listed(duck).Select(t => t.Name).Concat(S.ExcludedProcessNames).Concat(S.TriggerApps.Where(t => duck).Select(t => t.Name)).Select(AppInfo.Fold));
            return E.State.Where(p => !own.Contains(p.Key) && p.Value.Input > Quiet).Select(p => p.Value).OrderByDescending(s => s.Input).FirstOrDefault();
        }

        const string CannotHear = "소리를 잴 수 없음";

        void Put(Row row, double heard, double left, string text, bool active)
        {
            row.Bar.Show(heard, left);
            if (row.Readout == null) return;
            // numbers change with every reading: twice a second is enough to read them, and text costs the most to draw
            Color color = !active ? Theme.Muted : row.Trigger != null ? Theme.Accent : Theme.Ink;
            double now = Clock.Now;
            if (E.Running && row.Readout.ForeColor == color && row.Readout.Text != "" && now - row.ReadAt < 0.5) return;
            row.ReadAt = now;
            row.Readout.Set(text, color);
        }

        void ShowTrigger(Row row)
        {
            double level;
            bool has = E.TriggerReadings.TryGetValue(row.Ncf, out level), mic = row.Ncf == AppInfo.MicName;
            if (!has) level = AppInfo.MeterFloorDb;
            bool over = E.Running && S.ActiveEnabled && row.Trigger.On && has && level > row.Trigger.Threshold;
            row.Bar.Fill = over ? Theme.Level : Theme.Muted;
            Put(row, level, level, !E.Running || !S.ActiveEnabled ? "대기 중" : mic && (E.MicCapture == null || !E.MicCapture.Active) ? "마이크를 쓰는 앱 없음"
                : !mic && E.Unheard(row.Ncf) ? CannotHear : !has ? "앱이 켜지기를 기다리는 중" : over ? "말하는 중" : "지금 조용함", over);
        }

        void ShowDuck(Row row, AppState st)
        {
            bool live = E.Running && S.ActiveEnabled && row.Target.ActiveOn && st != null && st.Input > Quiet;
            double heard = live ? Math.Min(0, st.Input + st.AgcGain) : AppInfo.MeterFloorDb, gr = live ? st.Gr : 0;
            double left = Math.Max(AppInfo.MeterFloorDb, heard - gr);
            Put(row, heard, left, live ? gr >= AppInfo.MaxGrDb - 0.1 ? "무음" : gr >= 0.5 ? Change(-gr) : "그대로"
                : !E.Running || !S.ActiveEnabled ? "대기 중" : row.Ncf != null && E.Unheard(row.Ncf) ? CannotHear : "지금 조용함", gr >= 0.5);
        }

        void ShowNorm(Row row, AppState st)
        {
            bool on = E.Running && S.AgcEnabled, live = on && row.Target.AgcOn && st != null && st.Input > Quiet;
            double heard = live ? Math.Min(0, st.Input) : AppInfo.MeterFloorDb, gain = live ? st.AgcGain : 0;
            double left = Math.Max(AppInfo.MeterFloorDb, Math.Min(0, heard + gain));
            bool moved = Math.Abs(gain) >= 0.5;
            Put(row, heard, left, live ? moved ? Change(gain) + AtMost(st) : "그대로" : !on ? "대기 중" : row.Ncf != null && E.Unheard(row.Ncf) ? CannotHear : "지금 조용함", moved);
        }

        /// <summary>Said after a raise that has reached the end (the app's volume is at 100 %).</summary>
        string AtMost(AppState st) { return st.HeadroomKnown && st.AgcGain >= 0.5 && st.AgcGain >= st.AgcCeiling - 0.1 ? " · 최대" : ""; }

        /// <summary>By how much, in the unit of the settings.</summary>
        string Change(double change) { return F0(Math.Abs(change)) + " " + E.ChangeUnit() + " " + (change < 0 ? "줄임" : "키움"); }

        public void ExportDiagnosticLog(IWin32Window owner)
        {
            if (E.DiagnosticLines.Count == 0)
            {
                MessageBox.Show(owner, "출력할 진단 기록이 아직 없습니다.", "로그 출력", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            using (var dialog = new SaveFileDialog { Title = "진단 로그 저장", FileName = "sound_balancer.log", DefaultExt = "log",
                                                     Filter = "진단 로그 (*.log)|*.log|텍스트 파일 (*.txt)|*.txt" })
            {
                if (dialog.ShowDialog(owner) != DialogResult.OK) return;
                try { File.WriteAllText(dialog.FileName, string.Join("\n", E.DiagnosticLines) + "\n", new System.Text.UTF8Encoding(false)); }
                catch (Exception e)
                {
                    MessageBox.Show(owner, e.Message, "로그 저장 실패", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return;
                }
                E.DiagnosticLines.Clear();
                MessageBox.Show(owner, "진단 로그를 저장했습니다.\n" + dialog.FileName, "로그 출력", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        }

        // ── auto start ──
        /// <summary>The exe Windows starts at login: a fixed copy in %LOCALAPPDATA%, refreshed from whichever version was
        /// opened last. Renaming, moving or deleting the downloaded exe then no longer breaks auto start.</summary>
        static string StartupExecutable()
        {
            string exe = Application.ExecutablePath;
            string home = Updater.Home;
            string stable = Path.Combine(home, AppInfo.Name + ".exe");
            try
            {
                if (string.Equals(Path.GetFullPath(exe), Path.GetFullPath(stable), StringComparison.OrdinalIgnoreCase)) return exe;
                Updater.SaveSource(exe);
                Directory.CreateDirectory(home);
                var source = new FileInfo(exe);
                if (File.Exists(stable))
                {
                    var current = new FileInfo(stable);
                    if (current.Length == source.Length && (long)(current.LastWriteTimeUtc - source.LastWriteTimeUtc).TotalSeconds == 0) return stable;
                }
                string temporary = Path.ChangeExtension(stable, ".tmp");
                File.Copy(exe, temporary, true);
                File.SetLastWriteTimeUtc(temporary, source.LastWriteTimeUtc);
                if (File.Exists(stable)) File.Replace(temporary, stable, null);     // never a moment without a copy to start at login
                else File.Move(temporary, stable);
                return stable;
            }
            catch { return exe; }   // the copy is running or the folder is not writable: register this exe directly
        }

        public void ConfigureStartup(bool enabled)
        {
            if (Program.TestMode) return;   // a test run never touches the real Run key
            using (var run = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run"))
            {
                // Older builds registered under a different name; never launch two copies at login.
                foreach (string legacy in AppInfo.LegacyRunValueNames) run.DeleteValue(legacy, false);
                if (enabled) run.SetValue(AppInfo.RunValueName, "\"" + StartupExecutable() + "\" --startup --background", RegistryValueKind.String);
                else run.DeleteValue(AppInfo.RunValueName, false);
            }
        }

        // ── dialogs ──
        public void OpenManual(Form owner)
        {
            if (manualWindow != null && !manualWindow.IsDisposed) { manualWindow.Activate(); return; }
            using (var win = new ManualForm(E.LevelUnit()))
            {
                manualWindow = win;
                Ui.CenterOn(win, owner ?? this, Theme.Px(640), Theme.Px(720));
                win.ShowDialog(owner ?? this);
                manualWindow = null;
            }
        }

        // ── tray / lifecycle ──
        public void ShowWindow()
        {
            Show();
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Activate();
            BringToFront();
            Relayout();
            UpdateMeters();
            ShowStatus();
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_HOTKEY) { HotKeyPressed((int)m.WParam - 1); return; }
            if (m.Msg == WM_INPUT) RawInput(m.LParam);
            base.WndProc(ref m);
            if (m.Msg != 0x0016 || !resumeIfStaying) return;      // WM_ENDSESSION
            resumeIfStaying = false;
            if (m.WParam == IntPtr.Zero) BeginInvoke(new Action(() => AutoStartMonitoring()));   // shutdown cancelled
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            StopTray();
            base.OnFormClosed(e);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (quitting) { base.OnFormClosing(e); return; }
            if (e.CloseReason == CloseReason.WindowsShutDown)
            {
                // Windows asks before it shuts down, and the user can still cancel: put every volume back, but stay
                // usable (the tray icon stays) and go on if the shutdown does not happen (WndProc)
                resumeIfStaying |= E.Running || Paused;
                Stop(false);
                SaveSettings();
                base.OnFormClosing(e);
                return;
            }
            if (e.CloseReason != CloseReason.UserClosing)
            {
                // closed from outside (Task Manager): put every volume back now
                quitting = true;
                Stop(false);
                SaveSettings();
                StopTray();
                base.OnFormClosing(e);
                return;
            }
            e.Cancel = true;
            if (S.BackgroundEnabled)
            {
                EnsureTray();
                Hide();
                Ui.After(1000, TrimMemory);
                return;
            }
            BeginInvoke(new Action(QuitApp));
        }

        /// <summary>Release idle memory pages; repeats every 10 minutes while the window is hidden.</summary>
        void TrimMemory()
        {
            if (quitting) return;
            Processes.TrimWorkingSet();
            if (trimJob != null) { Ui.Cancel(trimJob); trimJob = null; }
            if (!Visible) trimJob = Ui.After(600000, TrimMemory);
        }

        public void QuitApp()
        {
            if (quitting) return;
            quitting = true;
            Stop(false);
            SaveSettings();
            StopTray();
            E.ReleaseScanner();
            E.SessionCache = new List<SessionEntry>();
            tickTimer.Dispose();
            Application.Exit();
        }
    }
}
