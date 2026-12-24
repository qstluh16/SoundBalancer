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

    /// <summary>Two tabs, one per feature, each with its own app list. The detailed settings are in Details.cs.</summary>
    partial class MainForm : Form, ILayoutHost
    {
        class Row { public AppIcon Icon; public LevelBar Bar; public Txt Readout, Note; public double ReadAt; public TriggerCfg Trigger; public TargetCfg Target; public string Ncf; }

        public readonly UiEngine E = new UiEngine();
        public Settings S { get { return E.S; } }
        HBox header, footer;
        readonly TabButton[] tabs = new TabButton[2];
        int tab;                    // 0: 말할 때 줄이기, 1: 소리 크기 맞추기
        ScrollHost body;
        Check power;
        Txt powerText, unitNote;
        FlatButton detailsButton;
        StatusStrip2 strip;
        string statusText = "꺼져 있습니다";
        bool stoppedByTabs;         // both features were switched off: switching one on starts again
        double noticeUntil;
        readonly List<Row> rows = new List<Row>();
        bool quitting, resumeIfStaying;
        object saveJob, trimJob;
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
            int w = Math.Min(Theme.Px(716), area.Width - 40), h = Math.Min(Theme.Px(960), area.Height - 60);
            StartPosition = FormStartPosition.Manual;
            SetBounds(area.Left + (area.Width - w) / 2, area.Top + Math.Max(0, (area.Height - h) / 2 - 20), w, h);
            MinimumSize = new Size(Math.Min(Theme.Px(660), w), Math.Min(Theme.Px(420), h));   // a small screen with large scaling: never bigger than it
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
            Ui.After(8000, TrimMemory);     // start-up-only code and data are not needed afterwards
            var handle = Handle;            // so BeginInvoke works while hidden in the tray
        }

        // ── layout ──
        public void Relayout() { Lay.Pass(RelayoutNow); }

        void RelayoutNow()
        {
            int w = ClientSize.Width, h = ClientSize.Height;
            if (w <= 0 || h <= 0 || header == null) return;
            int hh = header.MeasureSize(w).Height;
            header.SetBounds(0, 0, w, hh);
            header.DoLayout();
            int fh = footer.MeasureSize(w).Height;
            footer.SetBounds(0, h - fh, w, fh);
            footer.DoLayout();
            int sh = strip.MeasureSize(w).Height;
            strip.SetBounds(0, hh, w, sh);
            strip.DoLayout();
            hh += sh;
            int th = Theme.Px(48), top = hh + th;
            tabs[0].SetBounds(0, hh, w / 2, th);
            tabs[1].SetBounds(w / 2, hh, w - w / 2, th);
            Place(body, new Rectangle(0, top, w, Math.Max(0, h - top - fh)));
            header.Invalidate(true);
            strip.Invalidate(true);
            footer.Invalidate(true);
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
            header = new HBox(Theme.Surface) { Padding = Ui.P(20, 12, 20, 12) };
            using (var icon = Ui.AppIconAt(new Size(48, 48)))      // through the handle: ToBitmap cannot read the file's PNG frames
                header.Left(new AppIcon(Icon.FromHandle(icon.Handle).ToBitmap(), 30));
            header.Left(new Txt(AppInfo.Name, Theme.F(13.5f, true), Theme.Ink, Theme.Surface), Ui.P(12, 0, 0, 0));
            power = header.Right(new Check("", E.Running, null, 18) { AccessibleName = "사운드 밸런서 켜기" });
            power.Changed += () => BeginInvoke(new Action(ToggleMonitoring));
            powerText = header.Right(new Txt("꺼짐", Theme.F(11.5f, true), Theme.Muted, Theme.Surface), Ui.P(0, 0, 10, 0));
            strip = new StatusStrip2(20);
            string[] names = { "말할 때 줄이기", "소리 크기 맞추기" };
            for (int i = 0; i < 2; i++)
            {
                int index = i;
                tabs[i] = new TabButton(names[i], i == 0 ? S.ActiveEnabled : S.AgcEnabled) { Command = () => { if (tab == index) return; tab = index; BuildBody(); body.ScrollTop(); } };
                tabs[i].Use.Changed += () => BeginInvoke(new Action(() => ToggleFeature(index == 0)));
            }
            footer = new HBox(Theme.Bg) { Padding = Ui.P(12, 5, 20, 6), BorderColor = Theme.Border, BorderTopOnly = true };
            detailsButton = footer.Left(new FlatButton("자세한 설정 열기", ToggleDetails, "ghost", Theme.F(10.5f, true), 10, 6, Theme.Bg));
            unitNote = footer.Right(new Txt("", Theme.F(9), Theme.Muted, Theme.Bg));
            body = new ScrollHost(Theme.Surface);
            body.Content.Padding = Ui.P(20, 0, 20, 18);
            foreach (var c in new Control[] { header, strip, tabs[0], tabs[1], body, footer }) Controls.Add(c);     // also the order Tab goes
            ResumeLayout(false);
            ShowPower();
            ShowStatus();
        }

        protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); Theme.Frame(this); }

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

        /// <summary>Builds the current tab anew. From a control's own event use Rebuild: this disposes that control.</summary>
        public void BuildBody()
        {
            rows.Clear();
            bool duck = tab == 0;
            tabs[0].Use.Set(S.ActiveEnabled);
            tabs[1].Use.Set(S.AgcEnabled);
            tabs[0].Selected = duck;
            tabs[1].Selected = !duck;
            unitNote.Set("숫자 단위: " + E.LevelUnit() + " (0에 가까울수록 큼)", Theme.Muted);
            var page = body.Content;
            var focused = FocusedIn(this);          // the keyboard stays where it was
            string name = focused != null && page.Contains(focused) ? focused.AccessibleName ?? focused.Text : null;
            page.SuspendLayout();
            page.ClearItems();
            if (duck)
            {
                var from = Card("이 소리가 나면", AddTriggers);
                foreach (var t in S.TriggerApps.Where(t => t.Name != AppInfo.MicName)) TriggerRow(from, t);
                TriggerRow(from, S.TriggerApps.FirstOrDefault(t => t.Name == AppInfo.MicName) ??
                           new TriggerCfg { Name = AppInfo.MicName, Threshold = AppInfo.DefaultMicThreshold, On = false });
            }
            var to = Card(duck ? "이 앱들을 줄이기" : "앱마다 목표 크기에 맞추기", () => AddTargets(duck));
            foreach (var t in Listed(duck)) TargetRow(to, t, duck);
            TargetRow(to, S.DefaultTarget, duck);
            BuildDetails(duck);
            page.ResumeLayout(false);
            UpdateMeters();
            Relayout();
            var again = string.IsNullOrEmpty(name) ? null : Named(page, name);
            if (again != null) again.Focus(); else if (name != null) ActiveControl = null;
        }

        void Rebuild() { BeginInvoke(new Action(BuildBody)); }

        List<TargetCfg> Listed(bool duck) { return S.TargetApps.Where(t => duck ? t.InDuck : t.InAgc).ToList(); }

        /// <summary>A framed box with a title; add null: no "+ 앱 추가".</summary>
        VBox Card(string title, Action add)
        {
            var box = body.Content.Add(new VBox(Theme.Bg) { BorderColor = Theme.BoxLine, Padding = Ui.P(16, 8, 16, 4) }, Ui.P(0, 16, 0, 0));
            var h = box.Add(new HBox(Theme.Bg) { BorderColor = Theme.Line, BorderBottomOnly = true, Padding = Ui.P(0, 2, 0, 7) });
            h.Left(new Txt(title, Theme.F(12, true), Theme.Ink, Theme.Bg));
            if (add != null) h.Right(new FlatButton("+ 앱 추가", add, "ghost", Theme.F(10.5f, true), 8, 5, Theme.Bg) { AccessibleName = title + ": 앱 추가" });
            return box;
        }

        static string Show(string exe) { return AppInfo.Show(exe); }

        /// <summary>The top line of a row and its bar; the caller adds the line below. on null: no switch. Folded: the top line only.</summary>
        Row NewRow(VBox card, string app, string name, string extra, bool last, bool? on, Action<bool> switched, Action remove,
                   double? handle, Action<double> moved, bool folded, out VBox item, out HBox line)
        {
            Color bg = Theme.Bg;
            item = card.Add(new VBox(bg) { BorderColor = last ? bg : Theme.Line, BorderBottomOnly = true, Padding = Ui.P(0, 10, 0, 10) });
            var row = new Row();
            var top = item.Add(new HBox(bg));
            row.Icon = top.Left(new AppIcon(app, bg));
            top.Left(new Txt(name, Theme.F(11.5f, true), Theme.Ink, bg), Ui.P(9, 0, 0, 0));
            if (remove != null) top.Right(new FlatButton("×", remove, "remove", Theme.F(14), 6, 0, bg) { AccessibleName = name + " 빼기" }, Ui.P(6, 0, 0, 0));
            if (on.HasValue)
            {
                var sw = top.Right(new Check("", on.Value) { AccessibleName = name + " 사용" }, Ui.P(9, 0, 0, 0));
                sw.Changed += () => { switched(sw.Checked); SaveSettings(); E.NextScan = 0; Rebuild(); };
            }
            row.Readout = top.Right(new Txt("", Theme.F(10.5f, true), Theme.Muted, bg), Ui.P(8, 0, 0, 0));
            if (extra != null) top.Fill(new Txt("  " + extra, Theme.F(9), Theme.Muted, bg));
            line = null;
            if (!folded)
            {
                row.Bar = item.Add(new LevelBar(name + " 기준", bg, handle, moved), Ui.P(0, 1, 0, 1));
                line = new HBox(bg);
                row.Bar.Enabled = line.Enabled = on != false;
            }
            rows.Add(row);
            return row;
        }

        void TriggerRow(VBox card, TriggerCfg t)
        {
            bool mic = t.Name == AppInfo.MicName, off = mic && !t.On;
            bool twice = S.TriggerApps.Count(a => AppInfo.Fold(a.Name) == AppInfo.Fold(t.Name)) > 1;
            VBox item;
            HBox line;
            Txt value = null;
            Action<bool> micSwitch = on => { t.On = on; if (!S.TriggerApps.Contains(t)) S.TriggerApps.Add(t); };
            Action drop = () => { S.TriggerApps.Remove(t); SaveSettings(); E.NextScan = 0; Rebuild(); };
            var row = NewRow(card, t.Name, mic ? "내 마이크" : Show(t.Name), off ? "켜면 내가 말할 때도 줄입니다" : twice && t.Title != "" ? t.Title : null, mic, mic ? (bool?)t.On : null, micSwitch,
                             mic ? null : drop, t.Threshold, v => { t.Threshold = v; value.Set(Num(v), Theme.Ink); ScheduleSave(); }, off, out item, out line);
            row.Trigger = t;
            row.Ncf = AppInfo.Fold(t.Name);
            if (off) return;
            var scale = item.Add(new HBox(Theme.Bg), Ui.P(0, 0, 0, 4));
            scale.Left(new Txt("조용함", Theme.F(8.5f), Theme.Muted, Theme.Bg));
            scale.Right(new Txt("아주 큼", Theme.F(8.5f), Theme.Muted, Theme.Bg));
            item.Add(line);
            value = line.Left(new Txt(Num(t.Threshold), Theme.F(11, true), Theme.Ink, Theme.Bg));
            line.Left(new Txt("보다 커지면 작동", Theme.F(10.5f), Theme.Ink, Theme.Bg), Ui.P(3, 0, 0, 0));
            line.Right(new FlatButton("말해 보고 정하기", () => MeasureDialog.Open(this, t, v => row.Bar.Value = v), "line", Theme.F(10, true), 12, 6) { AccessibleName = (mic ? "내 마이크" : Show(t.Name)) + ": 말해 보고 정하기" });
        }

        void TargetRow(VBox card, TargetCfg t, bool duck)
        {
            bool isDefault = t == S.DefaultTarget, comp = S.ActiveStyle == "comp";
            Color bg = Theme.Bg;
            string name = isDefault ? "그 밖의 모든 앱" : Show(t.Name);
            VBox item;
            HBox line;
            Txt value = null;
            Action<double> moved = v =>
            {
                if (duck) t.ActiveThreshold = v; else t.AgcTarget = v;
                value.Set(Num(v), Theme.Ink);
                ScheduleSave();
            };
            Action drop = () => { Config.RemoveTarget(S, t, duck); SaveSettings(); E.NextScan = 0; Rebuild(); };
            double? handle = !duck ? t.AgcTarget : comp ? t.ActiveThreshold : (double?)null;
            var row = NewRow(card, isDefault ? null : t.Name, name, isDefault ? "따로 넣지 않은 앱" : null, isDefault, duck ? t.ActiveOn : t.AgcOn, on => { if (duck) t.ActiveOn = on; else t.AgcOn = on; },
                             isDefault ? null : drop, handle, handle.HasValue ? moved : null, false, out item, out line);
            item.Add(line, Ui.P(0, 2, 0, 0));
            row.Target = t;
            row.Ncf = isDefault ? null : AppInfo.Fold(t.Name);
            Action<string, double> text = (s, gap) => line.Left(new Txt(s, Theme.F(10.5f), Theme.Ink, bg), Ui.P(gap, 0, 0, 0));
            if (!duck) text("목표", 0);
            if (handle.HasValue) value = line.Left(new Txt(Num(handle.Value), Theme.F(11, true), Theme.Ink, bg), Ui.P(duck ? 0 : 6, 0, 0, 0));
            if (duck && comp)
            {
                text("을 넘으면", 3);
                Strength(line, t, name, bg);
            }
            else if (duck)
            {
                text("원래 음량의", 0);
                line.Left(new Spin(t.ActivePercent, 0, 100, 5, v => { t.ActivePercent = (int)v; ScheduleSave(); }) { AccessibleName = name + " 줄일 음량" }, Ui.P(6, 0, 4, 0));
                text("% 로 줄이기", 0);
            }
            else row.Note = line.Right(new Txt("", Theme.F(10.5f), Theme.Muted, bg), Ui.P(8, 0, 0, 0));
        }

        public static readonly double[] Ratios = { 2.0, 4.0, 8.0, Dsp.LimiterRatio };
        public static int RatioIndex(double ratio) { return ratio > Dsp.LimiterAbove ? 3 : Array.IndexOf(Ratios, ratio); }

        /// <summary>Four named strengths; the last choice shows a box to type any other ratio, 1:1 to 10:1.</summary>
        void Strength(HBox line, TargetCfg t, string name, Color bg)
        {
            int now = RatioIndex(t.ActiveRatio);
            Segments pick = null;
            Spin typed = null;
            Txt unit = null;
            Action<bool> show = on => { line.SetCollapsed(typed, !on); line.SetCollapsed(unit, !on); };
            pick = line.Right(new Segments(name + " 줄이는 세기", new[] { "약하게", "보통", "강하게", "넘지 않게", "직접" }, now < 0 ? 4 : now, i =>
            {
                if (i == 4) typed.SetValue(t.ActiveRatio);       // goes on from the strength chosen so far
                else { t.ActiveRatio = Ratios[i]; ScheduleSave(); }
                show(i == 4);
                Relayout();
            }));
            unit = line.Right(new Txt(":1", Theme.F(10.5f), Theme.Ink, bg), Ui.P(0, 0, 8, 0));
            typed = line.Right(new Spin(t.ActiveRatio, 1, Dsp.LimiterAbove, 0.5, v =>
            {
                if (pick.Index != 4) return;      // hiding the box commits what was typed, after a named strength was picked
                t.ActiveRatio = v;
                ScheduleSave();
            }, 4) { AccessibleName = name + " 비율" });
            show(now < 0);
        }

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
            powerText.Set(E.Running ? "켜짐" : "꺼짐", E.Running ? Theme.Accent : Theme.Muted);
            ShowTray();
        }

        /// <summary>Why the settings do not allow starting, or null.</summary>
        string Missing()
        {
            if (!E.AnyFeatureOn()) return "두 기능이 모두 꺼져 있습니다. 탭 이름 옆의 스위치를 켜세요.";
            if (!S.AgcEnabled && !S.TriggerApps.Any(t => t.On)) return "소리를 들을 앱이 없습니다. '이 소리가 나면'에 디스코드 같은 앱을 추가하거나 내 마이크를 켜세요.";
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
            E.WriteDiagnostic("START", string.Format("active={0} style={1} agc={2} release={3} mode={4} latency_ms={5} triggers=[{6}] targets=[{7}]",
                S.ActiveEnabled, S.ActiveStyle, S.AgcEnabled, S.AgcReleaseMs, S.MeasureMode, S.LatencyMs,
                string.Join(", ", S.TriggerApps.Select(t => t.Name)), string.Join(", ", S.TargetApps.Select(t => t.Name))));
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
            else SetStatus("켜지 못했습니다. 오른쪽 위 스위치를 눌러 다시 켜 보세요.");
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
            if (!Start(true)) SetStatus(Missing() ?? "다시 켜지 못했습니다. 오른쪽 위 스위치를 눌러 보세요.");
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
        }

        public void EngineStatus(string text)
        {
            if (Clock.Now >= noticeUntil) statusText = text;
            ShowStatus();
        }

        /// <summary>0: off, 1: on, 2: reducing something now.</summary>
        int Doing() { return !E.Running ? 0 : E.Ducked > 0 ? 2 : 1; }

        void ShowStatus()
        {
            if (WindowVisible() || !Created) strip.Set(statusText, Doing());
            if (mini != null) mini.Status(statusText, Doing());
        }

        const double Quiet = AppInfo.MeterFloorDb + 0.5;

        void UpdateMeters()
        {
            HashSet<string> own = null;      // apps the default row does not speak for
            foreach (var row in rows)
            {
                if (uiTick % 40 == 0 && WindowVisible()) row.Icon.Look();
                if (row.Trigger != null) ShowTrigger(row);
                else if (row.Ncf != null)
                {
                    AppState st;
                    E.State.TryGetValue(row.Ncf, out st);
                    if (tab == 0) ShowDuck(row, st, ""); else ShowNorm(row, st);
                }
                else
                {
                    own = own ?? new HashSet<string>(Listed(tab == 0).Select(t => t.Name).Concat(S.ExcludedProcessNames).Concat(S.TriggerApps.Where(t => tab == 0).Select(t => t.Name)).Select(AppInfo.Fold));
                    var others = E.State.Where(p => !own.Contains(p.Key) && p.Value.Input > Quiet).Select(p => p.Value).OrderByDescending(s => s.Input).ToList();
                    if (tab == 0) ShowDuck(row, others.FirstOrDefault(), others.Count > 0 ? Show(others[0].Name) + " " : "");
                    else ShowNormDefault(row, others);
                }
            }
        }

        const string CannotHear = "소리를 잴 수 없음";

        void Put(Row row, double heard, double left, string text, bool active, string note = "")
        {
            if (row.Bar != null) row.Bar.Show(heard, left);
            // numbers change with every reading: twice a second is enough to read them, and text costs the most to draw
            Color color = active ? Theme.Accent : Theme.Muted;
            double now = Clock.Now;
            if (E.Running && row.Readout.ForeColor == color && row.Readout.Text != "" && now - row.ReadAt < 0.5) return;
            row.ReadAt = now;
            row.Readout.Set(text, color);
            if (row.Note != null) row.Note.Set(note, Theme.Muted);
        }

        void ShowTrigger(Row row)
        {
            double level;
            bool has = E.TriggerReadings.TryGetValue(row.Ncf, out level), mic = row.Ncf == AppInfo.MicName;
            if (!has) level = AppInfo.MeterFloorDb;
            bool over = has && level > row.Trigger.Threshold;
            Put(row, level, level, !row.Trigger.On ? "" : !E.Running || !S.ActiveEnabled ? "대기 중" : mic && (E.MicCapture == null || !E.MicCapture.Active) ? "마이크를 쓰는 앱 없음"
                : !mic && E.Unheard(row.Ncf) ? CannotHear : !has ? "앱이 켜지기를 기다리는 중" : over ? "작동 중" : level <= Quiet ? "지금 조용함" : "지금 " + Num(level), over);
        }

        void ShowDuck(Row row, AppState st, string who)
        {
            bool live = E.Running && S.ActiveEnabled && row.Target.ActiveOn && st != null && st.Input > Quiet;
            double heard = live ? Math.Min(0, st.Input + st.AgcGain) : AppInfo.MeterFloorDb, gr = live ? st.Gr : 0;
            double left = Math.Max(AppInfo.MeterFloorDb, heard - gr);
            Put(row, heard, left, !row.Target.ActiveOn ? "줄이지 않음" : live ? who + (gr >= AppInfo.MaxGrDb - 0.1 ? "무음" : gr >= 0.5 ? F0(gr) + " dB 줄임" : "그대로")
                : !E.Running || !S.ActiveEnabled ? "대기 중" : row.Ncf != null && E.Unheard(row.Ncf) ? CannotHear : "지금 조용함", gr >= 0.5);
        }

        void ShowNorm(Row row, AppState st)
        {
            bool on = E.Running && S.AgcEnabled, live = on && row.Target.AgcOn && st != null && st.Input > Quiet;
            double heard = live ? Math.Min(0, st.Input) : AppInfo.MeterFloorDb, gain = live ? st.AgcGain : 0;
            double left = Math.Max(AppInfo.MeterFloorDb, Math.Min(0, heard + gain));
            bool moved = Math.Abs(gain) >= 0.5;
            Put(row, heard, left, !row.Target.AgcOn ? "맞추지 않음" : live ? moved ? Change(gain) : "그대로" : !on ? "대기 중" : E.Unheard(row.Ncf) ? CannotHear : "지금 조용함", moved,
                !live ? "" : "지금 " + Num(heard) + (moved ? " → " + Num(left) : ""));
        }

        static string Change(double db) { return F0(Math.Abs(db)) + " dB " + (db < 0 ? "줄임" : "키움"); }

        void ShowNormDefault(Row row, List<AppState> others)
        {
            bool on = E.Running && S.AgcEnabled && row.Target.AgcOn;
            var st = on ? others.FirstOrDefault() : null;
            double heard = st != null ? Math.Min(0, st.Input) : AppInfo.MeterFloorDb, left = st != null ? Math.Max(AppInfo.MeterFloorDb, Math.Min(0, heard + st.AgcGain)) : heard;
            Put(row, heard, left, !row.Target.AgcOn ? "맞추지 않음" : !on ? "대기 중" : st == null ? "지금 조용함"
                : Show(st.Name) + (others.Count > 1 ? " 등 " + others.Count + "개를" : "") + " 맞추는 중", st != null, "앱마다 따로 맞춥니다");
        }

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
