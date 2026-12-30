// "말해 보고 정하기", the app picker and the exclusion manager.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Windows.Forms;

namespace SoundBalancer
{
    /// <summary>A plain dialog laid out with a VBox body and an HBox button row.</summary>
    class BoxDialog : Form, ILayoutHost
    {
        public readonly VBox Body;
        public readonly HBox Buttons;
        Control fillControl;

        public BoxDialog(string title)
        {
            AutoScaleMode = AutoScaleMode.None;
            Text = title;
            BackColor = Theme.Surface;
            Font = Theme.F(10);
            Icon = Ui.AppIconAt(SystemInformation.IconSize);
            ShowInTaskbar = false;
            MinimizeBox = false;
            MaximizeBox = false;
            Body = new VBox(Theme.Surface) { Padding = Ui.P(20, 16, 20, 8) };
            Buttons = new HBox(Theme.Surface) { Padding = Ui.P(20, 4, 20, 14) };
            Controls.Add(Body);
            Controls.Add(Buttons);
        }

        protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); Theme.Frame(this); }

        /// <summary>A control (a list) that takes the space left between the body and the buttons.</summary>
        public void SetFill(Control c, Padding margin)
        {
            fillControl = c;
            c.Margin = margin;
            Controls.Add(c);
        }

        public void Relayout() { Lay.Pass(RelayoutNow); }

        void RelayoutNow()
        {
            int w = ClientSize.Width, h = ClientSize.Height;
            if (w <= 0 || h <= 0) return;
            int bh = Body.MeasureSize(w).Height;
            Body.SetBounds(0, 0, w, bh);
            Body.DoLayout();
            int fh = Buttons.MeasureSize(w).Height;
            Buttons.SetBounds(0, h - fh, w, fh);
            Buttons.DoLayout();
            if (fillControl != null)
            {
                var m = fillControl.Margin;
                fillControl.SetBounds(m.Left, bh + m.Top, Math.Max(0, w - m.Horizontal), Math.Max(0, h - bh - fh - m.Vertical));
            }
            Body.Invalidate(true);
            Buttons.Invalidate(true);
        }

        public void ClearButtons() { Buttons.ClearItems(); Relayout(); }
        protected override void OnResize(EventArgs e) { base.OnResize(e); Relayout(); }
        protected override void OnShown(EventArgs e) { base.OnShown(e); Relayout(); }
    }

    static class MeasureDialog
    {
        static double Percentile(List<double> values, double q)
        {
            var ordered = values.OrderBy(v => v).ToList();
            return ordered[Math.Min(ordered.Count - 1, Math.Max(0, (int)Math.Round(q * (ordered.Count - 1), MidpointRounding.ToEven)))];
        }

        static string F0(double v) { return Math.Round(v, MidpointRounding.ToEven).ToString("F0", CultureInfo.InvariantCulture); }

        /// <summary>Returns the level reader and a temporary capture to stop afterwards (or null), or throws
        /// InvalidOperationException with a message for the user.</summary>
        static Func<double> Source(MainForm app, TriggerCfg holder, out ILevelSource temp)
        {
            var E = app.E;
            temp = null;
            if (holder.Name == AppInfo.MicName)
            {
                CaptureMeter capture = E.Running ? E.MicCapture : null;
                if (capture == null) capture = new CaptureMeter();
                bool isTemp = capture != E.MicCapture;
                double ignored = capture.LevelDb;           // finds the recording apps
                if (!capture.Active)
                {
                    if (isTemp) capture.Stop();
                    throw new InvalidOperationException("지금 마이크를 쓰는 앱이 없습니다.\n" +
                        "사운드 밸런서는 마이크를 직접 열지 않고, 디스코드처럼 마이크를 쓰고 있는 앱의 " +
                        "소리 크기를 읽습니다. 통화를 시작한 뒤 다시 눌러 주세요.");
                }
                if (isTemp) temp = capture;
                return () => capture.LevelDb;
            }
            string name = AppInfo.Fold(holder.Name);
            app.RefreshApps();
            var matches = E.Apps.Where(a => AppInfo.Fold(a.Name) == name).ToList();
            if (!string.IsNullOrEmpty(holder.Title))
                matches = matches.OrderBy(a => string.Equals(a.Title, holder.Title, StringComparison.OrdinalIgnoreCase) ? 0 : 1).ToList();
            int pid = matches.Count > 0 ? matches[0].Pid : Processes.MainPid(holder.Name);
            if (pid == 0)
                throw new InvalidOperationException(holder.Name + " 이(가) 지금 소리를 내고 있지 않습니다.\n" +
                                                    "앱을 켜고 소리가 한 번 나게 한 뒤 다시 눌러 주세요.");
            ILevelSource running;
            if (E.Running && E.Captures.TryGetValue(pid, out running)) return () => E.ReadTriggerLevel(running, holder.Name, Clock.Now);
            if (!E.Running) E.ScanSessions();       // learn our own mixer volume so readings can be corrected
            var t = E.MakeCapture(pid);
            temp = t;
            var capture2 = t as LoudnessCapture;
            if (capture2 != null) capture2.WaitStarted();
            return () => E.ReadLevel(t);
        }

        public static void Open(MainForm app, TriggerCfg holder, Action<double> apply)
        {
            bool isMic = holder.Name == AppInfo.MicName;
            string display = isMic ? "내 마이크" : holder.Name;
            Func<double> readLevel;
            ILevelSource temp;
            try { readLevel = Source(app, holder, out temp); }
            catch (InvalidOperationException error)
            {
                MessageBox.Show(app, error.Message, "측정할 수 없음", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            catch (Exception error)
            {
                MessageBox.Show(app, "소리를 측정하지 못했습니다.\n" + error.Message, "측정 실패", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            string unit = holder.Name == AppInfo.MicName ? "dB" : app.E.LevelUnit();
            const double seconds = 6.0;
            string guide = isMic ? "측정하는 동안 평소처럼 말해 보세요. 중간중간 잠깐씩 쉬어 주면 잡음 크기도 함께 잽니다."
                : "이 앱에서 평소 소리가 나는 동안 측정합니다. 예) 디스코드에서 친구가 말하는 중. " +
                  "말이 없는 순간이 섞여 있어야 잡음 크기도 함께 잴 수 있습니다.";

            using (var win = new BoxDialog("말해 보고 정하기"))
            {
                win.FormBorderStyle = FormBorderStyle.FixedDialog;
                Ui.CenterOn(win, app, Theme.Px(440), Theme.Px(300));
                win.Body.Add(new Txt(display + " — 작동 기준 측정", Theme.F(11, true), Theme.Ink, Theme.Surface), default(Padding), false);
                win.Body.Add(Ui.Wrap(guide), Ui.P(0, 4, 0, 10));
                var meter = win.Body.Add(new LevelBar("지금 소리 크기", Theme.Surface, holder.Threshold));
                var status = win.Body.Add(new Txt("", Theme.F(10), Theme.Ink, Theme.Surface, true), Ui.P(0, 10, 0, 0));
                var samples = new List<double>();
                double t0 = 0;
                double? result = null;
                var timer = new Timer { Interval = 50 };
                Action restart = null;

                Action finish = () =>
                {
                    timer.Stop();
                    win.Buttons.ClearItems();
                    double noise = Percentile(samples, 0.2), loud = Percentile(samples, 0.9);
                    if (loud <= AppInfo.MeterFloorDb + 5 || loud - noise < 6)
                        status.Set("소리가 거의 감지되지 않았습니다. (가장 큰 소리 약 " + F0(loud) + " " + unit + ")\n" +
                                   "소리가 나는 동안 다시 측정해 주세요.", Theme.Warn);
                    else
                    {
                        double value = Math.Max(noise + 4, noise + 0.35 * (loud - noise));
                        result = Math.Max(-60, Math.Min(0, Math.Round(value, MidpointRounding.ToEven)));
                        status.Set("잡음 약 " + F0(noise) + " " + unit + " · 말소리 약 " + F0(loud) + " " + unit + "\n" +
                                   "추천 기준: " + F0(result.Value) + " " + unit + "  (지금 " + F0(holder.Threshold) + ")", Theme.Ink);
                    }
                    win.Buttons.Right(new FlatButton("닫기", win.Close, "secondary", null, 16));
                    if (result.HasValue)
                        win.Buttons.Right(new FlatButton("적용", () =>
                        {
                            apply(result.Value);
                            app.SetStatus(display + ": 기준을 " + F0(result.Value) + " " + unit + "(으)로 정했습니다.");
                            win.Close();
                        }, "primary", null, 20), Ui.P(0, 0, 8, 0));
                    win.Buttons.Left(new FlatButton("다시 측정", restart, "ghost", null, 12));
                    win.Relayout();
                };

                timer.Tick += (s, e) =>
                {
                    double level;
                    try { level = readLevel(); }
                    catch { level = AppInfo.MeterFloorDb; }
                    samples.Add(level);
                    double elapsed = Clock.Now - t0;
                    meter.Show(level, level);
                    if (elapsed >= seconds) { finish(); return; }
                    status.Set("측정 중… " + F0(seconds - elapsed) + "초 남음   지금 " + F0(level) + " " + unit, Theme.Muted);
                };

                restart = () =>
                {
                    win.Buttons.ClearItems();
                    win.Buttons.Right(new FlatButton("취소", win.Close, "secondary", null, 16));
                    win.Relayout();
                    samples.Clear();
                    result = null;
                    t0 = Clock.Now;
                    timer.Start();
                };

                restart();
                win.ShowDialog(app);
                timer.Stop();
                timer.Dispose();
                if (temp != null) { try { temp.Stop(); } catch { } }
            }
        }
    }
    static class ExclusionDialogs
    {
        /// <summary>"+ 앱 추가": running apps (those with sound first) and a box for a name that is not listed.
        /// byWindow: one entry per window title (an app can listen to one of its windows).</summary>
        public static List<KeyValuePair<string, string>> AddApps(MainForm app, string title, string hint, bool byWindow, Func<string, string, bool> taken)
        {
            app.RefreshApps();
            var E = app.E;
            var items = new List<KeyValuePair<string, string>>();
            var seen = new HashSet<string>();
            foreach (var a in E.Apps)
                if (seen.Add(AppInfo.Fold(a.Name) + (byWindow ? "\n" + a.Title : ""))) items.Add(new KeyValuePair<string, string>(a.Name, a.Title));
            foreach (var kv in E.AudioSessionNames)      // sound but no window (closed to the tray)
                if (!AppInfo.SystemProcesses.Contains(kv.Key) && !E.Apps.Any(a => AppInfo.Fold(a.Name) == kv.Key))
                    items.Add(new KeyValuePair<string, string>(kv.Value, ""));
            items = items.Where(i => !AppInfo.IsSelfApp(AppInfo.Fold(i.Key)) && !taken(i.Key, byWindow ? i.Value : ""))
                         .OrderBy(i => E.AudioSessionNames.ContainsKey(AppInfo.Fold(i.Key)) ? 0 : 1).ThenBy(i => AppInfo.Fold(i.Key), StringComparer.Ordinal).ToList();
            return Pick(app, title, hint, 560, 520, items,
                        i => (E.AudioSessionNames.ContainsKey(AppInfo.Fold(i.Key)) ? "🔊 " : "      ") + i.Key + (i.Value != "" ? " — " + i.Value : ""),
                        name => new KeyValuePair<string, string>(name.Contains(".") ? name : name + ".exe", ""));
        }

        class Entry { public string Kind, Key, Label; }

        /// <summary>Live audio sessions as "name|persistent id" → label, for session exclusions.</summary>
        static Dictionary<string, string> SessionChoices(MainForm app)
        {
            var choices = new Dictionary<string, string>();
            List<SessionEntry> sessions;
            try
            {
                if (!app.E.Running) app.E.ScanSessions();
                sessions = app.E.SessionCache;
            }
            catch { return choices; }
            foreach (var s in sessions)
            {
                try
                {
                    if (s.Pid == 0 || s.Pid == AppInfo.OwnPid || string.IsNullOrEmpty(s.Persistent)) continue;
                    string display = null;
                    try { if (s.Ctl != null) s.Ctl.GetDisplayName(out display); } catch { }
                    if (string.IsNullOrEmpty(display)) display = "이름 없는 세션";
                    string volume = s.Vol != null ? (s.Vol.Get() * 100).ToString("F0", CultureInfo.InvariantCulture) + "%" : "?";
                    string key = s.Ncf + "|" + s.Persistent;
                    if (!choices.ContainsKey(key))
                        choices[key] = "세션만 제외 · " + s.Name + " (PID " + s.Pid + ") | " + display + " | " + volume + " | " + s.Sid;
                }
                catch { }
            }
            return choices;
        }

        public static BoxDialog ListDialog(Form parent, string title, string hint, int width, int height, out ListBox listing)
        {
            var dialog = new BoxDialog(title);
            Ui.CenterOn(dialog, parent, Theme.Px(width), Theme.Px(height));
            dialog.MinimumSize = new Size(Theme.Px(420), Theme.Px(300));
            dialog.MaximizeBox = true;
            dialog.Body.Padding = Ui.P(16, 14, 16, 8);
            dialog.Body.Add(Ui.Wrap(hint, null, Theme.Ink, 10));
            dialog.Buttons.Padding = Ui.P(16, 12, 16, 12);
            listing = Theme.Native(new ListBox
            {
                SelectionMode = SelectionMode.MultiExtended, Font = Theme.F(10), BorderStyle = BorderStyle.FixedSingle,
                HorizontalScrollbar = true, IntegralHeight = false,
            });
            dialog.SetFill(listing, Ui.P(16, 0, 16, 0));
            return dialog;
        }

        public static void OpenManager(MainForm app, Form parent)
        {
            var S = app.S;
            app.RefreshApps();
            var sessionLabels = SessionChoices(app);
            ListBox listing;
            using (var dialog = ListDialog(parent, "음량 조절 제외 관리",
                       "앱 전체 제외는 그 앱의 모든 오디오 세션에, 세션 제외는 선택한 세션에만 적용됩니다.", 860, 560, out listing))
            {
                var entries = new List<Entry>();
                var keys = new HashSet<string>();
                Action<string, string, string> addEntry = (kind, key, label) =>
                {
                    string unique = kind + "\n" + (kind == "app" ? AppInfo.Fold(key) : key);
                    if (keys.Add(unique)) entries.Add(new Entry { Kind = kind, Key = key, Label = label });
                };
                var titles = new Dictionary<string, WindowApp>();
                foreach (var a in app.E.Apps) if (!titles.ContainsKey(AppInfo.Fold(a.Name))) titles[AppInfo.Fold(a.Name)] = a;
                foreach (string name in S.ExcludedProcessNames)
                {
                    WindowApp a;
                    string label = titles.TryGetValue(AppInfo.Fold(name), out a) ? a.Name + " — " + a.Title : name + " — 현재 실행 중이 아님";
                    addEntry("app", name, "앱 전체 제외 · " + label);
                }
                foreach (string key in S.ProtectedAudioSessionIds)
                {
                    string label;
                    addEntry("session", key, sessionLabels.TryGetValue(key, out label) ? label : "세션만 제외 · [현재 세션 없음] " + key);
                }
                Action refresh = () =>
                {
                    listing.BeginUpdate();
                    listing.Items.Clear();
                    foreach (var e in entries) listing.Items.Add(e.Label);
                    listing.EndUpdate();
                };
                refresh();
                dialog.Buttons.Left(new FlatButton("앱 전체 제외 추가…", () =>
                {
                    foreach (var pick in PickApps(app, dialog)) addEntry("app", pick.Key, "앱 전체 제외 · " + pick.Key + " — " + pick.Value);
                    refresh();
                }, "soft"));
                dialog.Buttons.Left(new FlatButton("세션 제외 추가…", () =>
                {
                    foreach (var pick in PickSessions(app, dialog)) addEntry("session", pick.Key, pick.Value);
                    refresh();
                }, "soft"), Ui.P(6, 0, 6, 0));
                dialog.Buttons.Left(new FlatButton("선택 제거", () =>
                {
                    foreach (int index in listing.SelectedIndices.Cast<int>().OrderByDescending(i => i))
                    {
                        var e = entries[index];
                        entries.RemoveAt(index);
                        keys.Remove(e.Kind + "\n" + (e.Kind == "app" ? AppInfo.Fold(e.Key) : e.Key));
                    }
                    refresh();
                }, "secondary"));
                dialog.Buttons.Right(new FlatButton("저장", () =>
                {
                    S.ExcludedProcessNames = entries.Where(e => e.Kind == "app").Select(e => e.Key).Distinct()
                        .OrderBy(n => AppInfo.Fold(n), StringComparer.Ordinal).ToList();
                    S.ProtectedAudioSessionIds = entries.Where(e => e.Kind == "session").Select(e => e.Key).Distinct()
                        .OrderBy(n => n, StringComparer.Ordinal).ToList();
                    app.SaveSettings();
                    dialog.Close();
                }, "primary", null, 20));
                dialog.Buttons.Right(new FlatButton("취소", dialog.Close, "secondary"), Ui.P(0, 0, 6, 0));
                dialog.ShowDialog(parent);
            }
        }

        /// <summary>What was found out about each app (does its reading follow its volume?), to delete the wrong ones.</summary>
        public static void OpenVerdicts(MainForm app)
        {
            var S = app.S;
            ListBox listing;
            using (var dialog = ListDialog(app, "앱마다 알아낸 볼륨 반응", "볼륨을 줄이면 잰 소리도 따라 작아지는지 앱마다 처음 한 번 확인해 둔 결과입니다. 어떤 앱이 이상하게 작거나 크면 " +
                       "골라서 지우세요. 다음에 소리가 날 때 다시 확인합니다 (1~몇 분, 볼륨이 ±1 dB쯤 흔들립니다).", 760, 520, out listing))
            {
                var keys = new List<string>();
                Action refresh = () =>
                {
                    keys.Clear();
                    keys.AddRange(S.PreFaderApps.OrderBy(k => k, StringComparer.Ordinal).Concat(S.FaderCheckedApps.OrderBy(k => k, StringComparer.Ordinal)));
                    listing.Items.Clear();
                    foreach (string k in keys)
                    {
                        int bar = k.IndexOf('|');
                        listing.Items.Add((S.PreFaderApps.Contains(k) ? "그대로인 앱 · " : "따라 작아짐 · ") + (bar < 0 ? k : k.Substring(0, bar) + " — " + k.Substring(bar + 1)));
                    }
                };
                refresh();
                Action<IEnumerable<string>> forget = list =>
                {
                    foreach (string k in list.ToList()) app.E.ForgetVerdict(k);
                    app.SaveSettings();
                    refresh();
                };
                dialog.Buttons.Left(new FlatButton("선택한 것 지우기", () => forget(listing.SelectedIndices.Cast<int>().Select(i => keys[i])), "soft"));
                dialog.Buttons.Left(new FlatButton("모두 지우기", () => forget(keys), "secondary"), Ui.P(6, 0, 0, 0));
                dialog.Buttons.Right(new FlatButton("닫기", dialog.Close, "primary", null, 20));
                dialog.ShowDialog(app);
            }
        }

        static List<KeyValuePair<string, string>> PickApps(MainForm app, Form parent)
        {
            app.RefreshApps();
            var choices = new Dictionary<string, KeyValuePair<string, string>>();
            foreach (var a in app.E.Apps)
                if (!choices.ContainsKey(AppInfo.Fold(a.Name))) choices[AppInfo.Fold(a.Name)] = new KeyValuePair<string, string>(a.Name, a.Title);
            foreach (var kv in app.E.AudioSessionNames)
                if (!choices.ContainsKey(kv.Key)) choices[kv.Key] = new KeyValuePair<string, string>(kv.Value, "오디오 세션");
            if (choices.Count == 0)
            {
                MessageBox.Show(parent, "앱 목록을 찾지 못했습니다.", "실행 중인 앱 없음", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return new List<KeyValuePair<string, string>>();
            }
            var ordered = choices.Values.OrderBy(c => AppInfo.Fold(c.Key), StringComparer.Ordinal).ToList();
            return Pick(parent, "앱 전체 제외 추가", "선택한 앱이 만드는 모든 오디오 세션의 음량을 낮추지 않습니다.", 620, 500,
                        ordered, c => c.Key + " — " + c.Value);
        }

        static List<KeyValuePair<string, string>> PickSessions(MainForm app, Form parent)
        {
            var choices = SessionChoices(app);
            if (choices.Count == 0)
            {
                MessageBox.Show(parent, "선택할 수 있는 오디오 세션을 찾지 못했습니다.", "활성 오디오 세션 없음", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return new List<KeyValuePair<string, string>>();
            }
            var ordered = choices.OrderBy(c => c.Value.ToLowerInvariant(), StringComparer.Ordinal).ToList();
            return Pick(parent, "특정 오디오 세션 제외 추가", "선택한 오디오 세션의 음량은 낮추지 않습니다.", 900, 560, ordered, c => c.Value);
        }

        static List<T> Pick<T>(Form parent, string title, string hint, int width, int height, List<T> ordered, Func<T, string> label, Func<string, T> typed = null)
        {
            var result = new List<T>();
            ListBox listing;
            using (var picker = ListDialog(parent, title, hint, width, height, out listing))
            {
                foreach (var item in ordered) listing.Items.Add(label(item));
                TextBox box = null;
                if (typed != null)
                {
                    picker.Buttons.Left(Ui.Label("목록에 없으면"), Ui.P(0, 0, 6, 0));
                    box = picker.Buttons.Left(Theme.Native(new TextBox { Font = Theme.F(10), Width = Theme.Px(170), BorderStyle = BorderStyle.FixedSingle, AccessibleName = "실행 파일 이름" }));
                    picker.Buttons.Left(Ui.Label("예: Spotify.exe", 9, Theme.Faint), Ui.P(6, 0, 0, 0));
                }
                picker.Buttons.Right(new FlatButton("추가", () =>
                {
                    if (box != null && box.Text.Trim().Length > 0) result.Add(typed(box.Text.Trim()));
                    foreach (int i in listing.SelectedIndices) result.Add(ordered[i]);
                    picker.Close();
                }, "primary", null, 20));
                picker.Buttons.Right(new FlatButton("취소", picker.Close, "secondary"), Ui.P(0, 0, 6, 0));
                picker.ShowDialog(parent);
            }
            return result;
        }
    }
}
