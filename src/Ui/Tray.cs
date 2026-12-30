// The tray: icon showing what is going on, its menu, the small window, and "30분 쉬기".
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Linq;
using System.Windows.Forms;

namespace SoundBalancer
{
    partial class MainForm
    {
        const int PauseMinutes = 30;
        NotifyIcon tray;
        int trayKind = -1;
        readonly Icon[] trayIcons = new Icon[3];
        MiniForm mini;
        double miniClosedAt = -1;
        object pauseJob;
        DateTime pausedUntil;

        // ── a break ──
        public bool Paused { get { return pauseJob != null; } }

        public void Pause()
        {
            if (!E.Running) return;
            Stop(false);
            pausedUntil = DateTime.Now.AddMinutes(PauseMinutes);
            WaitForPauseEnd();
            trayKind = -1;           // same icon as off, other text
            ShowPower();
            SetStatus("쉬는 중 · " + pausedUntil.ToString("tt h:mm", new CultureInfo("ko-KR")) + "에 다시 켭니다");
        }

        void Rest() { if (Paused) ToggleMonitoring(); else Pause(); }

        /// <summary>By the clock: a timer of 30 minutes stands still while the computer sleeps.</summary>
        void WaitForPauseEnd()
        {
            pauseJob = Ui.After(10000, () =>
            {
                if (DateTime.Now < pausedUntil) { WaitForPauseEnd(); return; }
                EndPause();
                AutoStartMonitoring();
            });
        }

        void EndPause()
        {
            if (pauseJob != null) Ui.Cancel(pauseJob);
            pauseJob = null;
        }

        // ── icon and menu ──
        public void EnsureTray()
        {
            if (tray != null) return;
            var menu = new ContextMenuStrip();
            menu.Opening += (s, e) => { e.Cancel = false; FillMenu(menu); };
            menu.Items.Add("…");             // an empty menu never opens
            tray = new NotifyIcon { ContextMenuStrip = menu };
            tray.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) ToggleMini(); };
            trayKind = -1;
            ShowTray();
            tray.Visible = true;
        }

        void FillMenu(ContextMenuStrip menu)
        {
            menu.Renderer = new ToolStripProfessionalRenderer(new MenuColors()) { RoundedEdges = false };
            menu.BackColor = Theme.Surface;
            menu.Font = Theme.F(10);
            foreach (var old in menu.Items.Cast<ToolStripItem>().ToList()) old.Dispose();
            menu.Items.Clear();
            Action<string, bool, bool, Action> item = (text, check, enabled, act) => menu.Items.Add(new ToolStripMenuItem(text, null, (s, e) => BeginInvoke(act))
                { Checked = check, Enabled = enabled, ForeColor = Theme.Ink, Padding = Ui.P(0, 3, 0, 3) });
            item("켜짐", E.Running, true, ToggleMonitoring);
            item("말할 때 줄이기", S.ActiveEnabled, true, () => ToggleFeature(true));
            item("소리 크기 맞추기", S.AgcEnabled, true, () => ToggleFeature(false));
            menu.Items.Add(new ToolStripSeparator());
            if (Paused) item("그만 쉬고 다시 켜기", false, true, ToggleMonitoring);
            else item(PauseMinutes + "분 동안 쉬기", false, E.Running, Pause);
            item("창 열기", false, true, ShowWindow);
            menu.Items.Add(new ToolStripSeparator());
            item("완전히 종료", false, true, QuitApp);
        }

        class MenuColors : ProfessionalColorTable
        {
            public override Color ToolStripDropDownBackground { get { return Theme.Surface; } }
            public override Color ImageMarginGradientBegin { get { return Theme.Surface; } }
            public override Color ImageMarginGradientMiddle { get { return Theme.Surface; } }
            public override Color ImageMarginGradientEnd { get { return Theme.Surface; } }
            public override Color MenuBorder { get { return Theme.BoxLine; } }
            public override Color MenuItemBorder { get { return Theme.FillHover; } }
            public override Color MenuItemSelected { get { return Theme.FillHover; } }
            public override Color SeparatorDark { get { return Theme.Line; } }
            public override Color SeparatorLight { get { return Theme.Line; } }
            public override Color CheckBackground { get { return Theme.Level; } }
            public override Color CheckSelectedBackground { get { return Theme.Level; } }
            public override Color CheckPressedBackground { get { return Theme.Level; } }
            public override Color ButtonSelectedBorder { get { return Theme.Level; } }
        }

        void ShowTray()
        {
            if (tray == null) return;
            int kind = Doing();
            if (kind == trayKind) return;
            trayKind = kind;
            tray.Icon = trayIcons[kind] ?? (trayIcons[kind] = TrayIcon(kind));
            tray.Text = AppInfo.Name + " · " + (Paused ? "쉬는 중" : new[] { "꺼짐", "켜짐", "지금 줄이는 중" }[kind]);
        }

        /// <summary>The app's icon with its green tile in grey (off), or with an arrow down on it (reducing now).</summary>
        static Icon TrayIcon(int kind)
        {
            var icon = Ui.AppIconAt(SystemInformation.SmallIconSize);
            if (kind == 1) return icon;
            Color to = Theme.H(kind == 0 ? "#66716A" : "#12924F");
            using (icon)
            using (var bitmap = Icon.FromHandle(icon.Handle).ToBitmap())
            {
                for (int y = 0; y < bitmap.Height; y++)
                    for (int x = 0; x < bitmap.Width; x++)
                    {
                        var p = bitmap.GetPixel(x, y);
                        double white = kind == 2 ? 0 : Math.Max(0, Math.Min(1, (p.R - 18) / 237.0));      // the tile is #12924F, the drawing white
                        Func<int, int> mix = c => (int)(c + (255 - c) * white);
                        bitmap.SetPixel(x, y, Color.FromArgb(p.A, mix(to.R), mix(to.G), mix(to.B)));
                    }
                if (kind == 2)
                    using (var g = Graphics.FromImage(bitmap))
                    using (var pen = new Pen(Color.White, bitmap.Width / 8f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                    {
                        float u = bitmap.Width / 16f;
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        g.DrawLine(pen, 8 * u, 3.5f * u, 8 * u, 12 * u);
                        g.DrawLines(pen, new[] { new PointF(4.5f * u, 8.5f * u), new PointF(8 * u, 12 * u), new PointF(11.5f * u, 8.5f * u) });
                    }
                return Icon.FromHandle(bitmap.GetHicon());       // three at most, kept
            }
        }

        public void StopTray()
        {
            if (mini != null) mini.Close();
            if (tray == null) return;
            tray.Visible = false;
            tray.Dispose();
            tray = null;
        }

        // ── the small window ──
        void ToggleMini()
        {
            // clicking the icon while it is open: losing the focus has closed it just now
            if (mini != null) { mini.Close(); return; }
            if (Clock.Now - miniClosedAt < 0.3) return;
            OpenMini(Cursor.Position);
        }

        public MiniForm OpenMini(Point at)
        {
            mini = new MiniForm(this, at);
            mini.FormClosed += (s, e) => { mini = null; miniClosedAt = Clock.Now; };
            mini.Status(statusText, Doing());
            mini.Show();
            mini.Activate();
            return mini;
        }

        /// <summary>Opened by a left click on the tray icon; goes away when something else is clicked.</summary>
        public class MiniForm : Form, ILayoutHost
        {
            class Line { public AppState App; public LevelBar Bar; public Txt Text; public double At, TextAt; }

            readonly MainForm main;
            readonly VBox box;
            readonly VBox apps;
            readonly StatusStrip2 strip;
            readonly Check power;
            readonly Txt powerText;
            readonly Point at;
            readonly List<Line> lines = new List<Line>();
            bool? running;

            public MiniForm(MainForm main, Point at)
            {
                this.main = main;
                this.at = at;
                AutoScaleMode = AutoScaleMode.None;
                Text = AppInfo.Name;
                FormBorderStyle = FormBorderStyle.None;
                StartPosition = FormStartPosition.Manual;
                ShowInTaskbar = false;
                TopMost = true;
                KeyPreview = true;
                BackColor = Theme.BoxLine;       // one pixel of it is the frame
                box = new VBox(Theme.Surface) { Padding = Ui.P(18, 14, 18, 16) };
                Controls.Add(box);
                var head = box.Add(new HBox(Theme.Surface));
                head.Left(new Txt(AppInfo.Name, Theme.F(11.5f, true), Theme.Ink, Theme.Surface));
                power = head.Right(new Check("", false, null, 18) { AccessibleName = "사운드 밸런서 켜기" });
                power.Changed += () => main.BeginInvoke(new Action(main.ToggleMonitoring));
                powerText = head.Right(new Txt("꺼짐", Theme.F(11, true), Theme.Muted, Theme.Surface), Ui.P(0, 0, 9, 0));
                strip = box.Add(new StatusStrip2(12), Ui.P(0, 12, 0, 4));
                apps = box.Add(new VBox(Theme.Surface));
                var S = main.S;
                if (S.ActiveEnabled && S.ActiveStyle == "comp")
                {
                    var line = box.Add(new HBox(Theme.Surface), Ui.P(0, 12, 0, 0));
                    line.Left(new Txt("줄이는 비율 (따로 정하지 않은 앱)", Theme.F(9.5f), Theme.Muted, Theme.Surface));
                    line.Right(new Txt(":1", Theme.F(9), Theme.Muted, Theme.Surface), Ui.P(4, 0, 0, 0));
                    line.Right(main.RatioBox(S.DefaultTarget, "그 밖의 앱", main.Rebuild));
                }
                var foot = box.Add(new HBox(Theme.Surface), Ui.P(0, 14, 0, 0));
                foot.Right(new FlatButton("창 열기", () => { main.BeginInvoke(new Action(main.ShowWindow)); Close(); }, "line", Theme.F(10, true), 22, 7));
                rest = foot.Left(new FlatButton(PauseMinutes + "분 쉬기", () => main.BeginInvoke(new Action(main.Rest)), "line", Theme.F(10, true), 22, 7));
                Meters();
            }

            readonly FlatButton rest;

            public void Relayout() { Lay.Pass(Arrange); }

            void Arrange()
            {
                int w = Theme.Px(380), h = box.MeasureSize(w - 2).Height + 2;
                var area = Screen.FromPoint(at).WorkingArea;
                int x = Math.Max(area.Left + 8, Math.Min(at.X - w / 2, area.Right - w - Theme.Px(10)));
                int y = at.Y > area.Top + area.Height / 2 ? Math.Min(at.Y, area.Bottom) - h - Theme.Px(10) : Math.Max(at.Y, area.Top) + Theme.Px(10);
                SetBounds(x, Math.Max(area.Top, y), w, h);
                box.SetBounds(1, 1, w - 2, h - 2);
                box.DoLayout();
                box.Invalidate(true);
            }

            [System.Runtime.InteropServices.DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attribute, ref int value, int size);
            protected override void OnHandleCreated(EventArgs e)
            {
                base.OnHandleCreated(e);
                int round = 2;
                try { DwmSetWindowAttribute(Handle, 33, ref round, 4); } catch { }       // round corners on Windows 11
            }

            protected override void OnShown(EventArgs e) { base.OnShown(e); ActiveControl = null; Relayout(); }
            protected override void OnDeactivate(EventArgs e) { base.OnDeactivate(e); if (IsHandleCreated) BeginInvoke(new Action(() => { if (!IsDisposed) Close(); })); }
            protected override void OnKeyDown(KeyEventArgs e) { base.OnKeyDown(e); if (e.KeyCode == Keys.Escape) Close(); }

            public void Status(string text, int kind)
            {
                int more = text.IndexOf(" · ", StringComparison.Ordinal);      // the apps are listed below
                strip.Set(kind == 2 && more > 0 ? text.Substring(0, more) : text, kind);
                if (kind == 0 || running == null) Meters();
            }

            /// <summary>The apps playing now (one that just went quiet stays a moment), at most four.</summary>
            public void Meters()
            {
                var E = main.E;
                if (running != E.Running)
                {
                    running = E.Running;
                    power.Set(E.Running);
                    powerText.Set(E.Running ? "켜짐" : "꺼짐", E.Running ? Theme.Accent : Theme.Muted);
                }
                rest.SetKind("line", main.Paused ? "다시 켜기" : PauseMinutes + "분 쉬기");
                rest.Enabled = E.Running || main.Paused;
                double now = Clock.Now;
                foreach (var l in lines) if (l.App.Input > Quiet) l.At = now;
                bool changed = lines.RemoveAll(l => now - l.At > 4 || !E.State.ContainsValue(l.App)) > 0;
                foreach (var st in E.State.Values.Where(s => s.Input > Quiet).OrderByDescending(s => s.Input))
                {
                    if (lines.Count >= 4) break;
                    if (lines.Any(l => l.App == st)) continue;
                    lines.Add(new Line { App = st, At = now });
                    changed = true;
                }
                if (changed)
                {
                    apps.ClearItems();
                    foreach (var l in lines)
                    {
                        var top = apps.Add(new HBox(Theme.Surface), Ui.P(0, 9, 0, 0));
                        top.Left(new AppIcon(l.App.Name, Theme.Surface, 22));
                        top.Left(new Txt(AppInfo.Show(l.App.Name), Theme.F(10.5f, true), Theme.Ink, Theme.Surface), Ui.P(8, 0, 0, 0));
                        l.Text = top.Right(new Txt(" ", Theme.F(9.5f, true), Theme.Muted, Theme.Surface));
                        l.TextAt = 0;
                        l.Bar = apps.Add(new LevelBar(l.App.Name + " 소리 크기", Theme.Surface) { Height = Theme.Px(20) }, Ui.P(0, 0, 0, 0));
                    }
                    Relayout();
                }
                foreach (var l in lines)
                {
                    double change = l.App.AgcGain - l.App.Gr, heard = Math.Min(0, l.App.Input);
                    l.Bar.Show(heard, Math.Max(AppInfo.MeterFloorDb, Math.Min(0, heard + change)));
                    if (now - l.TextAt < 0.5) continue;
                    l.TextAt = now;
                    bool moved = Math.Abs(change) >= 0.5;
                    l.Text.Set(l.App.Gr >= AppInfo.MaxGrDb - 0.1 ? "무음" : moved ? main.Change(change) : "그대로", moved ? Theme.Ink : Theme.Muted);
                }
            }
        }
    }
}
