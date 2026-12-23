// 사운드 밸런서 — the main window. Audio logic lives in Engine.cs, settings in Config.cs.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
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
        public override void SetStatus(string text) { if (Form != null) Form.SetStatus(text); }
        public override void RequestSave() { if (Form != null) Form.ScheduleSave(); }
        protected override object Schedule(int ms, Action action) { return Ui.After(ms, action); }
        protected override void Cancel(object job) { Ui.Cancel(job); }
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

    class AppChoice
    {
        public WindowApp App;
        public override string ToString() { return App.Name + " — " + App.Title + "  (PID " + App.Pid + ")"; }
    }

    class MainForm : Form, ILayoutHost
    {
        class TriggerRow { public Meter Meter; public Txt Readout; public TriggerCfg Cfg; }
        class TargetRow { public Meter Meter; public Txt Readout; public TargetCfg Cfg; public Txt Agc; }

        public readonly UiEngine E = new UiEngine();
        public Settings S { get { return E.S; } }
        HBox header, chips, footer;
        ScrollHost body, left;     // right: apps to adjust, left: apps to listen to
        Panel divider;
        FlatButton toggleButton;
        Txt stateDot, statusLabel;
        VBox triggerList, targetList;
        ComboBox appBox, targetBox;
        List<TriggerRow> triggerMeters = new List<TriggerRow>();     // the same app can be listed twice
        Dictionary<string, TargetRow> targetRows = new Dictionary<string, TargetRow>();
        Txt defaultReadout, defaultAgcLabel;
        NotifyIcon tray;
        bool quitting, resumeIfStaying;
        object saveJob, trimJob;
        readonly Timer tickTimer = new Timer { Interval = AudioEngine.TickMs };
        double lastTick;
        int uiTick;
        public Form SettingsDialog;
        Form manualWindow;

        public MainForm()
        {
            AutoScaleMode = AutoScaleMode.None;
            Text = AppInfo.Title;
            BackColor = Theme.Bg;
            Font = Theme.F(10);
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
            var area = Screen.PrimaryScreen.WorkingArea;
            int w = Math.Min(Theme.Px(1120), area.Width - 40), h = Math.Min(Theme.Px(720), area.Height - 80);
            StartPosition = FormStartPosition.Manual;
            SetBounds(area.Left + (area.Width - w) / 2, area.Top + Math.Max(0, (area.Height - h) / 2 - 20), w, h);
            MinimumSize = new Size(Math.Min(Theme.Px(820), w), Math.Min(Theme.Px(480), h));   // a small screen with large scaling: never bigger than it
            DoubleBuffered = true;

            E.Form = this;
            E.InitEngine(Config.Load());
            if (S.StartupEnabled && !Program.TestMode)
            {
                try { ConfigureStartup(true); } catch { }
            }
            tickTimer.Tick += (s, e) => CheckAudio();
            BuildShell();
            RefreshApps(false);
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
            int top = hh + Theme.Px(6);
            int bh = Math.Max(0, h - top - fh), lw = w * 2 / 5;
            Place(left, new Rectangle(0, top, lw, bh));
            divider.SetBounds(lw, top + Theme.Px(8), 1, Math.Max(0, bh - Theme.Px(16)));
            Place(body, new Rectangle(lw + 1, top, w - lw - 1, bh));
            header.Invalidate(true);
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
            Relayout();
        }

        void BuildShell()
        {
            SuspendLayout();
            header = new HBox(Theme.Bg) { Padding = Ui.P(16, 14, 16, 6) };
            // added first so it keeps its full width; when the window is narrow the chips give way instead
            header.Right(new FlatButton("⚙  설정", () => OpenSettings(0), "ghost", Theme.F(10), ghostBg: Theme.Bg), top: true);
            var titles = header.Fill(new VBox(Theme.Bg));
            titles.Add(new Txt(AppInfo.Name, Theme.F(17, true), Theme.Ink, Theme.Bg), fill: false);
            chips = titles.Add(new HBox(Theme.Bg), Ui.P(0, 4, 0, 0));

            footer = new HBox(Theme.Surface) { Padding = Ui.P(16, 12, 16, 12), BorderColor = Theme.Border, BorderTopOnly = true };
            toggleButton = footer.Right(new FlatButton("▶  시작", ToggleMonitoring, "primary", Theme.F(11, true), 26, 9));
            var statusBox = footer.Fill(new HBox(Theme.Surface), Ui.P(0, 0, 12, 0));
            stateDot = statusBox.Left(new Txt("●", Theme.F(10), Theme.Faint, Theme.Surface), top: true);
            statusLabel = statusBox.Fill(new Txt("준비됨", Theme.F(9), Theme.Muted, Theme.Surface, true), Ui.P(6, 0, 0, 0), top: true);

            body = new ScrollHost(Theme.Bg);
            left = new ScrollHost(Theme.Bg);
            divider = new Panel { BackColor = Theme.Border };
            Controls.Add(left);
            Controls.Add(divider);
            Controls.Add(body);
            Controls.Add(header);
            Controls.Add(footer);
            ResumeLayout(false);
        }

        void RefreshChips()
        {
            chips.ClearItems();
            Action<bool, string, Color, Color, Action> sw = (on, title, fg, bg, toggle) =>
            {
                var chip = new Txt((on ? "●" : "○") + "  " + title + "  " + (on ? "켜짐" : "꺼짐"), Theme.F(9, true),
                                   on ? fg : Theme.Faint, on ? bg : Theme.ChipOff)
                { Padding = Ui.P(10, 3, 10, 3), Radius = Theme.Px(4), Cursor = Cursors.Hand };
                chip.MouseUp += (s, e) => { if (e.Button == MouseButtons.Left && chip.ClientRectangle.Contains(e.Location)) toggle(); };
                chips.Left(chip, Ui.P(0, 0, 6, 0));
            };
            sw(S.ActiveEnabled, "더킹", Theme.Accent, Theme.AccentSoft, () => ToggleFeature(true));
            sw(S.AgcEnabled, "노멀라이즈", Theme.Agc, Theme.AgcSoft, () => ToggleFeature(false));
            chips.Left(new Txt("클릭해서 켜기/끄기", Theme.F(8), Theme.Faint, Theme.Bg));
        }

        void ToggleFeature(bool ducking)
        {
            if (ducking) S.ActiveEnabled = !S.ActiveEnabled;
            else S.AgcEnabled = !S.AgcEnabled;
            SaveSettings();
            BuildBody();
            if (E.Running)
            {
                if (!E.AnyFeatureOn()) Stop();
                else RestartIfRunning();
            }
            bool on = ducking ? S.ActiveEnabled : S.AgcEnabled;
            if (!E.Running) SetStatus((ducking ? "더킹을 " : "노멀라이즈를 ") + (on ? "켰" : "껐") + "습니다.");
        }

        public void BuildBody()
        {
            left.Content.SuspendLayout();
            left.Content.ClearItems();
            body.Content.SuspendLayout();
            body.Content.ClearItems();
            triggerMeters = new List<TriggerRow>();
            targetRows = new Dictionary<string, TargetRow>();
            defaultReadout = defaultAgcLabel = null;
            appBox = targetBox = null;
            RefreshChips();
            left.Content.Add(new Panel { Height = Theme.Px(4), BackColor = Theme.Bg });
            body.Content.Add(new Panel { Height = Theme.Px(4), BackColor = Theme.Bg });
            if (S.ActiveEnabled) BuildTriggerCard();
            else MakeCard(left, "감지 대상 앱").Add(Ui.Wrap("더킹이 꺼져 있어서 지금은 쓰지 않습니다. 위의 더킹 스위치를 누르면 켜집니다."), Ui.P(0, 4, 0, 0));
            BuildTargetCard();
            if (!E.AnyFeatureOn())
            {
                var card = MakeCard(body, "모든 기능이 꺼져 있습니다");
                card.Add(Ui.Wrap("위의 더킹 · 노멀라이즈 스위치를 눌러 켜세요. 사용법은 ⚙ 설정 → 일반 → 사용 설명서에 있습니다."), Ui.P(0, 4, 0, 0));
            }
            left.Content.ResumeLayout(false);
            body.Content.ResumeLayout(false);
            UpdateIdleMeters();
            Relayout();
            left.ScrollTop();
            body.ScrollTop();
        }

        VBox MakeCard(ScrollHost host, string title, string subtitle = null, string badge = null, Color? badgeFg = null, Color? badgeBg = null)
        {
            var card = host.Content.Add(new VBox(Theme.Surface) { BorderColor = Theme.Border, Padding = Ui.P(16, 14, 16, 14) }, Ui.P(16, 0, 16, 12));
            var head = card.Add(new HBox(Theme.Surface));
            head.Left(new Txt(title, Theme.F(11, true), Theme.Ink, Theme.Surface));
            if (badge != null)
                head.Left(new Txt(badge, Theme.F(8, true), badgeFg.Value, badgeBg.Value) { Padding = Ui.P(8, 1, 8, 1), Radius = Theme.Px(3) }, Ui.P(8, 0, 0, 0));
            if (subtitle != null) card.Add(Ui.Wrap(subtitle), Ui.P(0, 2, 0, 10));
            return card;
        }

        void BuildTriggerCard()
        {
            var card = MakeCard(left, "감지 대상 앱", "이 앱(예: 디스코드)이나 내 마이크에서 소리가 나면 오른쪽 앱들의 소리를 줄입니다.",
                                "더킹", Theme.Accent, Theme.AccentSoft);
            var row = card.Add(new HBox(Theme.Surface));
            row.Right(new FlatButton("추가", AddTriggerApp, "soft", null, 14, 5), Ui.P(6, 0, 0, 0));
            row.Right(new FlatButton("↻", () => RefreshApps(), "secondary", Theme.F(11), 10, 3), Ui.P(6, 0, 0, 0));
            appBox = row.Fill(Ui.Combo(false));
            FillAppBox();
            var micRow = card.Add(new HBox(Theme.Surface), Ui.P(0, 6, 0, 0));
            micRow.Left(new FlatButton("🎤  내 마이크 추가", AddMicTrigger, "secondary", null, 12, 4));
            card.Add(Ui.Wrap("내가 말할 때도 소리를 줄이려면 추가하세요."), Ui.P(0, 4, 0, 0));
            triggerList = card.Add(new VBox(Theme.Surface), Ui.P(0, 10, 0, 0));
            RefreshTriggerList();
        }

        void RefreshTriggerList()
        {
            triggerList.ClearItems();
            triggerMeters = new List<TriggerRow>();
            var apps = S.TriggerApps;
            if (apps.Count == 0)
            {
                triggerList.Add(Ui.Label("아직 등록된 앱이 없습니다. 위 목록에서 선택한 뒤 [추가]를 누르세요."), Ui.P(0, 4, 0, 4), false);
                return;
            }
            for (int index = 0; index < apps.Count; index++)
            {
                var app = apps[index];
                int i = index;
                var item = triggerList.Add(new VBox(Theme.RowBg) { BorderColor = Theme.Border, Padding = Ui.P(12, 8, 12, 8) }, Ui.P(0, 0, 0, 6));
                var top = item.Add(new HBox(Theme.RowBg));
                bool isMic = app.Name == AppInfo.MicName;
                top.Left(new Txt(isMic ? "🎤 내 마이크" : app.Name, Theme.F(10, true), Theme.Ink, Theme.RowBg));
                string subtitle = isMic ? "마이크를 쓰는 앱(통화 중)의 최고점" : (string.IsNullOrEmpty(app.Title) ? "창 제목 무관" : app.Title);
                top.Left(new Txt("  " + subtitle, Theme.F(8), Theme.Muted, Theme.RowBg));
                top.Right(new FlatButton("✕", () => RemoveTriggerAppAt(i), "ghost", null, 8, 2, Theme.RowBg));
                var readout = top.Right(new Txt("대기", Theme.F(9), Theme.Muted, Theme.RowBg), Ui.P(8, 0, 8, 0));
                var meter = item.Add(new Meter(Theme.Px(8), Theme.RowBg, false), Ui.P(0, 6, 0, 4));
                var controls = item.Add(new HBox(Theme.RowBg));
                controls.Left(new Txt("트레숄드", Theme.F(9), Theme.Muted, Theme.RowBg));
                var spin = controls.Left(new Spin(app.Threshold, -60, 0, 1, v => { app.Threshold = v; ScheduleSave(); }), Ui.P(5, 0, 3, 0));
                controls.Left(new Txt(E.LevelUnit() + " 를 넘으면 더킹 시작", Theme.F(9), Theme.Muted, Theme.RowBg));
                // own row: the left column is narrow, and beside the threshold it got cut off
                item.Add(new HBox(Theme.RowBg), Ui.P(0, 4, 0, 0))
                    .Left(new FlatButton("측정해서 정하기", () => OpenMeasureDialog(app, spin), "ghost", Theme.F(9), 8, 2, Theme.RowBg));
                triggerMeters.Add(new TriggerRow { Meter = meter, Readout = readout, Cfg = app });
            }
        }

        void BuildTargetCard()
        {
            var parts = new List<string>();
            if (S.ActiveEnabled)
                parts.Add(S.ActiveStyle == "duck" ? "더킹: 감지 대상 앱이 자기 트레숄드를 넘으면 이 앱을 정한 음량(%)으로 줄입니다."
                    : "더킹: 감지 대상 앱이 자기 트레숄드를 넘는 동안, 이 앱 소리 중 이 앱의 트레숄드를 넘는 부분을 비율만큼 줄입니다.");
            if (S.AgcEnabled) parts.Add("노멀라이즈: Windows의 음량 평준화처럼 앱 소리 크기를 계속 들으면서, 목표 음량보다 크면 " +
                                        "빨리 줄이고 작으면 천천히 키웁니다. 앱마다 따로 맞춥니다.");
            var card = MakeCard(body, "조절 대상 앱", parts.Count > 0 ? string.Join("\n", parts) : null);
            var row = card.Add(new HBox(Theme.Surface));
            row.Right(new FlatButton("추가", AddTargetApp, "soft", null, 14, 5), Ui.P(6, 0, 0, 0));
            row.Right(new FlatButton("↻", () => RefreshApps(), "secondary", Theme.F(11), 10, 3), Ui.P(6, 0, 0, 0));
            targetBox = row.Fill(Ui.Combo(true));
            card.Add(Ui.Wrap("🔊 표시는 지금 소리를 내고 있는 앱입니다. 프로세스 이름(예: Spotify.exe)을 직접 입력해도 됩니다. " +
                             "미터: 초록/주황 = 레벨, 검은 선 = 트레숄드, 빨강 = 줄어든 양"), Ui.P(0, 6, 0, 0));
            FillTargetBox();
            targetList = card.Add(new VBox(Theme.Surface), Ui.P(0, 10, 0, 0));
            RefreshTargetList();
        }

        void RefreshTargetList()
        {
            targetList.ClearItems();
            targetRows = new Dictionary<string, TargetRow>();
            if (S.TargetApps.Count == 0)
                targetList.Add(Ui.Label("아직 등록된 앱이 없습니다. 예: 게임 −20 dB, 음악 −25 dB"), Ui.P(0, 0, 0, 8), false);
            for (int i = 0; i < S.TargetApps.Count; i++) TargetRowFor(S.TargetApps[i], i);
            TargetRowFor(S.DefaultTarget, -1);
        }

        void TargetRowFor(TargetCfg holder, int index)
        {
            bool isDefault = index < 0;
            Color bg = isDefault ? Theme.Surface : Theme.RowBg;
            var item = targetList.Add(new VBox(bg) { BorderColor = Theme.Border, Padding = Ui.P(12, 10, 12, 10) }, Ui.P(0, 0, 0, 8));
            var top = item.Add(new HBox(bg));
            top.Left(new Txt(isDefault ? "목록에 없는 다른 앱 (기본값)" : holder.Name, Theme.F(10, true), Theme.Ink, bg));
            if (!isDefault) top.Right(new FlatButton("✕", () => RemoveTargetAppAt(index), "ghost", null, 8, 2, bg));
            var readout = top.Right(new Txt("대기", Theme.F(9), Theme.Muted, bg), Ui.P(8, 0, 8, 0));
            Meter meter = null;
            if (!isDefault) meter = item.Add(new Meter(Theme.Px(14), bg), Ui.P(0, 8, 0, 4));
            if (S.ActiveEnabled) LayerLine(item, bg, holder, false);
            Txt agcLabel = null;
            if (S.AgcEnabled) agcLabel = LayerLine(item, bg, holder, true);
            if (isDefault)
            {
                item.Add(Ui.Wrap("제외 목록의 앱과 감지 대상 앱에는 기본값이 적용되지 않습니다.", bg), Ui.P(0, 6, 0, 0));
                defaultReadout = readout;
                defaultAgcLabel = agcLabel;
            }
            else targetRows[AppInfo.Fold(holder.Name)] = new TargetRow { Meter = meter, Readout = readout, Cfg = holder, Agc = agcLabel };
            if (agcLabel != null) ShowAgcStatus(isDefault ? null : AppInfo.Fold(holder.Name), agcLabel);
        }

        Txt LayerLine(VBox parent, Color bg, TargetCfg holder, bool agc)
        {
            var row = parent.Add(new HBox(bg), Ui.P(0, 6, 0, 0));
            Color color = agc ? Theme.Agc : Theme.Accent, soft = agc ? Theme.AgcSoft : Theme.AccentSoft;
            row.Left(new Txt(agc ? "노멀라이즈" : "더킹", Theme.F(8, true), color, soft) { MinWidth = Theme.Px(64), Center = true, Padding = Ui.P(0, 1, 0, 1) },
                     Ui.P(0, 0, 8, 0));
            var controls = new List<Control>();
            var chk = row.Left(new Check("사용", agc ? holder.AgcOn : holder.ActiveOn), Ui.P(0, 0, 10, 0));
            chk.Changed += () =>
            {
                if (agc) holder.AgcOn = chk.Checked; else holder.ActiveOn = chk.Checked;
                foreach (var c in controls) c.Enabled = chk.Checked;
                ScheduleSave();
            };
            Action<string, double, double, double, double, string, Action<double>> spin = (label, value, lo, hi, step, unit, set) =>
            {
                row.Left(new Txt(label, Theme.F(9), Theme.Muted, bg));
                var w = row.Left(new Spin(value, lo, hi, step, v => { set(v); ScheduleSave(); }), Ui.P(5, 0, 3, 0));
                row.Left(new Txt(unit, Theme.F(9), Theme.Muted, bg), Ui.P(0, 0, 12, 0));
                controls.Add(w);
            };
            string levelUnit = E.LevelUnit();
            Txt status = null;
            if (agc)
            {
                spin("목표 음량", holder.AgcTarget, -60, 0, 1, levelUnit, v => holder.AgcTarget = v);
                // the loudness being followed, on its own line so the row never runs out of width
                var info = parent.Add(new HBox(bg), Ui.P(0, 2, 0, 0));
                info.Left(new Txt("", Theme.F(9), Theme.Muted, bg) { MinWidth = Theme.Px(64) }, Ui.P(0, 0, 8, 0));
                status = info.Fill(new Txt("", Theme.F(9), Theme.Muted, bg));
            }
            else if (S.ActiveStyle == "duck")
                spin("줄일 음량", holder.ActivePercent, 0, 100, 5, "%", v => holder.ActivePercent = (int)v);
            else
            {
                spin("트레숄드", holder.ActiveThreshold, -60, 0, 1, levelUnit, v => holder.ActiveThreshold = v);
                // ratio: 1 … 10, and one step above 10 is ∞ (a limiter)
                row.Left(new Txt("비율", Theme.F(9), Theme.Muted, bg));
                Txt ratioUnit = null;
                Func<double, string> unitText = r => ": 1";   // ∞ already says limiter (the word no longer fit beside the switch)
                var ratio = row.Left(new RatioSpin(holder.ActiveRatio, v =>
                {
                    holder.ActiveRatio = v;
                    if (ratioUnit != null) ratioUnit.Set(unitText(v), Theme.Muted);
                    ScheduleSave();
                }), Ui.P(5, 0, 3, 0));
                ratioUnit = row.Left(new Txt(unitText(holder.ActiveRatio), Theme.F(9), Theme.Muted, bg), Ui.P(0, 0, 12, 0));
                controls.Add(ratio);
                // minimum volume on its own line (the row above is already full)
                row = parent.Add(new HBox(bg), Ui.P(0, 4, 0, 0));
                row.Left(new Txt("", Theme.F(9), Theme.Muted, bg) { MinWidth = Theme.Px(64) }, Ui.P(0, 0, 8, 0));
                spin("최소 음량", holder.ActiveMinPercent, 0, 100, 1, "%", v => holder.ActiveMinPercent = (int)v);
                row.Left(new Txt("이 아래로는 줄이지 않음 (0% = 제한 없음)", Theme.F(9), Theme.Faint, bg));
            }
            foreach (var c in controls) c.Enabled = chk.Checked;
            return status;
        }

        /// <summary>Normalize's state under an app row: the loudness it is following (ncf null = the default row).</summary>
        void ShowAgcStatus(string ncf, Txt label)
        {
            if (label == null || label.IsDisposed) return;
            string unit = E.LevelUnit();
            if (ncf == null)
            {
                var listed = new HashSet<string>(S.TargetApps.Select(a => AppInfo.Fold(a.Name)));
                int following = E.State.Count(p => !listed.Contains(p.Key) && p.Value.AgcLevel.HasValue);
                label.Set(following > 0 ? "다른 앱 " + following + "개를 각각 맞추는 중" : "소리가 나는 앱마다 따로 맞춥니다", Theme.Muted);
                return;
            }
            AppState st;
            double? level = E.State.TryGetValue(ncf, out st) ? st.AgcLevel : null;
            if (level.HasValue) label.Set("지금 소리 크기 " + F0(level.Value) + " " + unit + " (100% 기준)", Theme.Agc);
            else label.Set("소리가 나면 맞추기 시작합니다", Theme.Muted);
        }

        static string F0(double v) { return Math.Round(v, MidpointRounding.ToEven).ToString("F0", CultureInfo.InvariantCulture); }
        static string F1(double v) { return v.ToString("F1", CultureInfo.InvariantCulture); }
        static string Signed(double v) { return (v >= 0 ? "+" : "") + F1(v); }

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

        public void RefreshApps(bool updateStatus = true)
        {
            E.RefreshAppLists();
            if (!updateStatus) return;
            FillAppBox();
            FillTargetBox();
            if (!E.Running) SetStatus("앱 목록을 새로 고쳤습니다.");
        }

        void FillAppBox()
        {
            if (appBox == null || appBox.IsDisposed) return;
            string current = appBox.SelectedItem != null ? appBox.SelectedItem.ToString() : null;
            var choices = E.Apps.Select(a => new AppChoice { App = a }).OrderBy(c => c.ToString().ToLowerInvariant(), StringComparer.Ordinal).ToList();
            appBox.BeginUpdate();
            appBox.Items.Clear();
            foreach (var c in choices) appBox.Items.Add(c);
            appBox.EndUpdate();
            int index = choices.FindIndex(c => c.ToString() == current);
            if (index >= 0) appBox.SelectedIndex = index;
            else if (choices.Count > 0) appBox.SelectedIndex = 0;
        }

        void FillTargetBox()
        {
            if (targetBox == null || targetBox.IsDisposed) return;
            var names = new Dictionary<string, string>();
            foreach (var a in E.Apps) names[AppInfo.Fold(a.Name)] = a.Name;
            foreach (var kv in E.AudioSessionNames) names[kv.Key] = kv.Value;
            var listed = new HashSet<string>(S.TargetApps.Select(a => AppInfo.Fold(a.Name)));
            var audio = E.AudioSessionNames.Where(kv => !listed.Contains(kv.Key)).Select(kv => kv.Value)
                         .OrderBy(n => n.ToLowerInvariant(), StringComparer.Ordinal).ToList();
            var others = names.Where(kv => !listed.Contains(kv.Key) && !E.AudioSessionNames.ContainsKey(kv.Key)).Select(kv => kv.Value)
                          .OrderBy(n => n.ToLowerInvariant(), StringComparer.Ordinal).ToList();
            string text = targetBox.Text;
            targetBox.BeginUpdate();
            targetBox.Items.Clear();
            foreach (string n in audio) targetBox.Items.Add("🔊 " + n);
            foreach (string n in others) targetBox.Items.Add(n);
            targetBox.EndUpdate();
            if (string.IsNullOrEmpty(text) && targetBox.Items.Count > 0) targetBox.SelectedIndex = 0;
            else targetBox.Text = text;
            if (targetBox.IsHandleCreated) targetBox.Select(targetBox.Text.Length, 0);  // setting Text selects it all
        }

        void AddTriggerApp()
        {
            var choice = appBox != null ? appBox.SelectedItem as AppChoice : null;
            if (choice == null)
            {
                MessageBox.Show(this, "목록에서 추가할 앱을 먼저 선택하세요.", "감지 대상 앱", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            string name = choice.App.Name, title = choice.App.Title;
            if (S.TriggerApps.Any(a => string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase) &&
                                       string.Equals(a.Title ?? "", title, StringComparison.OrdinalIgnoreCase)))
            {
                SetStatus("이미 등록된 감지 대상 앱입니다.");
                return;
            }
            S.TriggerApps.Add(new TriggerCfg { Name = name, Title = title, Threshold = AppInfo.DefaultTriggerThreshold });
            RefreshTriggerList();
            Relayout();
            SaveSettings();
            E.NextScan = 0;
            SetStatus("감지 대상 앱 '" + name + "'을(를) 추가했습니다.");
        }

        void AddMicTrigger()
        {
            if (S.TriggerApps.Any(a => a.Name == AppInfo.MicName))
            {
                SetStatus("내 마이크는 이미 등록되어 있습니다.");
                return;
            }
            S.TriggerApps.Add(new TriggerCfg { Name = AppInfo.MicName, Title = "", Threshold = AppInfo.DefaultMicThreshold });
            RefreshTriggerList();
            Relayout();
            SaveSettings();
            E.NextScan = 0;
            SetStatus("내 마이크를 추가했습니다. 디스코드처럼 마이크를 쓰는 앱이 있을 때(통화 중) 내가 말하면 조절 대상 앱 소리가 줄어듭니다.");
        }

        void RemoveTriggerAppAt(int index)
        {
            if (index < 0 || index >= S.TriggerApps.Count) return;
            S.TriggerApps.RemoveAt(index);
            BeginInvoke(new Action(() => { RefreshTriggerList(); Relayout(); }));   // not while the ✕ button is handling its click
            SaveSettings();
            E.NextScan = 0;
        }

        void AddTargetApp()
        {
            string name = (targetBox.Text ?? "").Replace("🔊", "").Trim();
            if (name.Length == 0)
            {
                MessageBox.Show(this, "목록에서 앱을 고르거나 프로세스 이름을 입력하세요.", "조절 대상 앱", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (!name.Contains(".")) name += ".exe";
            if (S.TargetApps.Any(a => string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                SetStatus("이미 등록된 앱입니다.");
                return;
            }
            var t = Config.NewTarget(name, S.DefaultTarget);
            t.ActiveOn = true;
            t.AgcOn = true;
            S.TargetApps.Add(t);
            targetBox.Text = "";
            RefreshTargetList();
            FillTargetBox();
            UpdateIdleMeters();
            Relayout();
            SaveSettings();
            E.NextScan = 0;
            SetStatus("'" + name + "'을(를) 추가했습니다. 더킹·노멀라이즈 값을 앱마다 따로 정할 수 있습니다.");
        }

        void RemoveTargetAppAt(int index)
        {
            if (index < 0 || index >= S.TargetApps.Count) return;
            S.TargetApps.RemoveAt(index);
            BeginInvoke(new Action(() => { RefreshTargetList(); FillTargetBox(); UpdateIdleMeters(); Relayout(); }));
            SaveSettings();
            E.NextScan = 0;
        }

        // ── monitoring control ──
        void ToggleMonitoring()
        {
            if (E.Running) Stop();
            else Start();
        }

        void UpdateToggleButton()
        {
            if (E.Running)
            {
                toggleButton.SetKind("danger", "■  중지");
                stateDot.Set("●", Theme.OkC);
            }
            else
            {
                toggleButton.SetKind("primary", "▶  시작");
                stateDot.Set("●", Theme.Faint);
            }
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
            if (!E.AnyFeatureOn()) return fail("기능이 꺼져 있음", "위의 더킹 · 노멀라이즈 스위치를 눌러 켜세요.");
            if (S.ActiveEnabled && !S.AgcEnabled)
            {
                if (S.TriggerApps.Count == 0 && appBox != null && appBox.SelectedItem != null) AddTriggerApp();
                if (S.TriggerApps.Count == 0) return fail("감지 대상 앱", "더킹을 쓰려면 감지 대상 앱(예: 디스코드)을 먼저 추가하세요.");
            }
            try
            {
                E.GetScanner();
                SaveSettings();
            }
            catch (Exception e) { return fail("시작 실패", e.Message); }
            lastTick = Clock.Now;
            E.Begin();
            E.WriteDiagnostic("START", string.Format("active={0} style={1} agc={2} release={3} mode={4} latency_ms={5} triggers=[{6}] targets=[{7}]",
                S.ActiveEnabled, S.ActiveStyle, S.AgcEnabled, S.AgcRelease, S.MeasureMode, S.LatencyMs,
                string.Join(", ", S.TriggerApps.Select(t => t.Name)), string.Join(", ", S.TargetApps.Select(t => t.Name))));
            UpdateToggleButton();
            SetStatus("감시를 시작했습니다.");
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
                if (attempt > 0) E.WriteDiagnostic("AUTOSTART", "started on attempt " + (attempt + 1));
                return;
            }
            if (!E.AnyFeatureOn())
            {
                SetStatus("자동 감시 대기 중: 기능 스위치가 모두 꺼져 있습니다.");
                return;
            }
            if (attempt < 36)
            {
                SetStatus("자동 감시 준비 중… (오디오 장치를 기다리는 중)");
                Ui.After(5000, () => AutoStartMonitoring(attempt + 1));
            }
            else SetStatus("자동 감시 대기 중: 설정을 확인하세요.");
        }

        public void Stop(bool status = true)
        {
            tickTimer.Stop();
            E.End();
            UpdateToggleButton();
            UpdateIdleMeters();
            if (status) SetStatus("중지됨. 음량을 원래대로 되돌렸습니다.");
        }

        public void RestartIfRunning()
        {
            if (!E.Running) return;
            Stop(false);
            if (!Start(true)) SetStatus("설정이 바뀌어 감시를 중지했습니다. 조건을 확인한 뒤 다시 시작하세요.");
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
            if (uiTick % 2 == 0 && WindowVisible()) UpdateLiveMeters();   // nobody sees the meters while hidden in the tray
        }

        // ── meters ──
        public bool WindowVisible() { return Visible && WindowState != FormWindowState.Minimized; }

        public void SetStatus(string text)
        {
            // the engine reports every tick; only touch the label when someone can see it
            if (E.Running && !WindowVisible()) return;
            if (statusLabel != null) statusLabel.Set(text, Theme.Muted);
        }

        void UpdateLiveMeters()
        {
            var levels = E.TriggerReadings;     // what the gate read this tick (no second read)
            foreach (var row in triggerMeters)
            {
                string ncf = AppInfo.Fold(row.Cfg.Name);
                if (row.Meter.IsDisposed) continue;
                double level;
                bool has = levels.TryGetValue(ncf, out level);
                if (!has) level = AppInfo.MeterFloorDb;
                row.Meter.SetValues(level, row.Cfg.Threshold, 0.0);
                if (ncf == AppInfo.MicName && (E.MicCapture == null || !E.MicCapture.Active)) row.Readout.Set("마이크 쓰는 앱 없음", Theme.Muted);
                else if (!has) row.Readout.Set("실행 대기", Theme.Muted);
                else if (level > row.Cfg.Threshold) row.Readout.Set(F0(level) + " dB · 감지됨", Theme.Warn);
                else row.Readout.Set(F0(level) + " dB", level > AppInfo.MeterFloorDb + 0.5 ? Theme.OkC : Theme.Muted);
            }
            bool refreshAgc = uiTick % 20 == 0;     // measurement text: twice a second is plenty
            foreach (var kv in targetRows)
            {
                var row = kv.Value;
                if (row.Meter == null || row.Meter.IsDisposed) continue;
                AppState st;
                E.State.TryGetValue(kv.Key, out st);
                row.Meter.SetValues(st != null ? st.Input : AppInfo.MeterFloorDb, TargetThreshold(row.Cfg), st != null ? st.Gr : 0.0);
                Color fg;
                string text = Readout(st, row.Cfg, out fg);
                row.Readout.Set(text, fg);
                if (refreshAgc && row.Agc != null) ShowAgcStatus(kv.Key, row.Agc);
            }
            if (refreshAgc && defaultAgcLabel != null) ShowAgcStatus(null, defaultAgcLabel);
            if (defaultReadout != null && !defaultReadout.IsDisposed)
            {
                var listed = new HashSet<string>(S.TargetApps.Select(a => AppInfo.Fold(a.Name)));
                var others = E.State.Where(p => !listed.Contains(p.Key) && p.Value.Gr >= 0.3).Select(p => p.Value.Gr).ToList();
                int boosted = E.State.Count(p => !listed.Contains(p.Key) && Math.Abs(p.Value.AgcGain) >= 0.3);
                var top = E.State.Where(p => !listed.Contains(p.Key) && p.Value.Gr >= 0.3).OrderByDescending(p => p.Value.Gr)
                               .Select(p => p.Value).FirstOrDefault();
                if (top != null && S.ActiveStyle == "comp" && S.DefaultTarget.ActiveOn && E.GateOn)
                    // the app reduced most, with what was heard and how far over the threshold it was
                    defaultReadout.Set(top.Name + " 감지 " + F0(top.CompLevel) + " " + E.LevelUnit() + " · 초과 " + Signed(top.CompOver) +
                                       " · 압축 −" + F1(top.ActiveGr) + " dB" + (others.Count > 1 ? " 외 " + (others.Count - 1) + "개" : ""), Theme.Danger);
                else if (boosted > 0 && others.Count == 0) defaultReadout.Set(boosted + "개 앱 노멀라이즈 중", Theme.Agc);
                else if (others.Count > 0) defaultReadout.Set(others.Count + "개 앱 조절 중 · 최대 −" + F1(others.Max()) + " dB", Theme.Danger);
                else defaultReadout.Set("조절 없음", Theme.Muted);
            }
        }

        string Readout(AppState st, TargetCfg cfg, out Color fg)
        {
            string unit = E.LevelUnit();
            double agc = st != null ? st.AgcGain : 0.0;
            // size-proportional ducking at work: what was heard, how far over the threshold, how much came off
            if (st != null && S.ActiveEnabled && S.ActiveStyle == "comp" && cfg.ActiveOn && E.GateOn)
            {
                string text;
                if (st.CompLevel <= AppInfo.MeterFloorDb + 0.5) { text = "감지 소리 없음"; fg = Theme.Muted; }
                else if (st.CompOver <= 0 && st.ActiveGr < 0.1)
                {
                    text = "감지 " + F0(st.CompLevel) + " " + unit + " · 트레숄드 아래 (" + F1(st.CompOver) + ")";
                    fg = Theme.Muted;
                }
                else
                {
                    text = "감지 " + F0(st.CompLevel) + " " + unit + " · 초과 " + Signed(st.CompOver) + " · 압축 −" + F1(st.ActiveGr) + " dB";
                    fg = Theme.Danger;
                }
                if (Math.Abs(agc) >= 0.1) text += " · 노멀라이즈 " + Signed(agc);
                return text;
            }
            if (st == null || (st.Gr < 0.1 && Math.Abs(agc) < 0.1))
            {
                if (st != null && st.Input > AppInfo.MeterFloorDb + 0.5) { fg = Theme.OkC; return F0(st.Input) + " " + unit; }
                fg = Theme.Muted;
                return "조절 없음";
            }
            var bits = new List<string>();
            if (Math.Abs(agc) >= 0.1) bits.Add("노멀라이즈 " + Signed(agc));
            if (st.ActiveGr >= 0.1) bits.Add("더킹 −" + F1(st.ActiveGr));
            double total = agc - st.Gr;
            fg = total < 0 ? Theme.Danger : Theme.Agc;
            return string.Join(" · ", bits) + "  (총 " + Signed(total) + " dB)";
        }

        /// <summary>Threshold line on a target row's meter (all are measured against the app's own level).</summary>
        double? TargetThreshold(TargetCfg cfg)
        {
            if (S.ActiveEnabled && cfg.ActiveOn && S.ActiveStyle == "comp") return cfg.ActiveThreshold;
            if (S.AgcEnabled && cfg.AgcOn) return cfg.AgcTarget;
            return null;
        }

        public void UpdateIdleMeters()
        {
            foreach (var row in triggerMeters)
            {
                if (row.Meter.IsDisposed) continue;
                row.Meter.SetValues(AppInfo.MeterFloorDb, row.Cfg.Threshold, 0.0);
                row.Readout.Set("대기", Theme.Muted);
            }
            foreach (var kv in targetRows)
            {
                var row = kv.Value;
                if (row.Meter != null && !row.Meter.IsDisposed)
                {
                    row.Meter.SetValues(AppInfo.MeterFloorDb, TargetThreshold(row.Cfg), 0.0);
                    row.Readout.Set("대기", Theme.Muted);
                }
                ShowAgcStatus(kv.Key, row.Agc);
            }
            if (defaultReadout != null && !defaultReadout.IsDisposed) defaultReadout.Set("대기", Theme.Muted);
            if (defaultAgcLabel != null) ShowAgcStatus(null, defaultAgcLabel);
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
            string local = Environment.GetEnvironmentVariable("LOCALAPPDATA");
            string home = Path.Combine(string.IsNullOrEmpty(local) ? Path.GetDirectoryName(exe) : local, "SoundBalancer");
            string stable = Path.Combine(home, AppInfo.Name + ".exe");
            try
            {
                if (string.Equals(Path.GetFullPath(exe), Path.GetFullPath(stable), StringComparison.OrdinalIgnoreCase)) return exe;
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
                if (File.Exists(stable)) File.Delete(stable);
                File.Move(temporary, stable);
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
        public void OpenSettings(int tab)
        {
            if (SettingsDialog != null && !SettingsDialog.IsDisposed) { SettingsDialog.Activate(); return; }
            using (var dialog = new SettingsForm(this, tab))
            {
                SettingsDialog = dialog;
                dialog.ShowDialog(this);
                SettingsDialog = null;
            }
        }

        void OpenMeasureDialog(TriggerCfg holder, Spin spin)
        {
            MeasureDialog.Open(this, holder, spin);
        }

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
        public void EnsureTray()
        {
            if (tray != null) return;
            var menu = new ContextMenuStrip();
            var open = new ToolStripMenuItem("창 열기", null, (s, e) => ShowWindow()) { Font = new Font(menu.Font, FontStyle.Bold) };
            menu.Items.Add(open);
            menu.Items.Add(new ToolStripMenuItem("완전히 종료", null, (s, e) => BeginInvoke(new Action(QuitApp))));
            tray = new NotifyIcon { Icon = Icon ?? SystemIcons.Application, Text = AppInfo.Name, ContextMenuStrip = menu, Visible = true };
            tray.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) ShowWindow(); };
        }

        public void StopTray()
        {
            if (tray == null) return;
            tray.Visible = false;
            tray.Dispose();
            tray = null;
        }

        public void ShowWindow()
        {
            Show();
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Activate();
            BringToFront();
            Relayout();
            UpdateIdleMeters();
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
                resumeIfStaying |= E.Running;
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
            if (S.BackgroundEnabled || S.StartupEnabled)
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
