// The six pages. Home only shows (and switches the two features); each value has one place on the other pages. Every change applies at once.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Windows.Forms;

namespace SoundBalancer
{
    partial class MainForm
    {
        Txt headline;               // home: what is going on now
        ArrowSign sign;             // home: from who is heard to who is turned down
        LogView why;                // 왜 줄었나요?
        Txt whyTop;
        bool speeds;                // 말할 때 줄이기: the second part is shown
        int settingsPart;

        static readonly string[] CurveNames = { "일정하게", "빠르게 시작해서 천천히 끝", "천천히 시작해서 빠르게 끝", "시작과 끝 모두 부드럽게" };   // order of AppInfo.Curves

        // ── home ──
        void BuildHome()
        {
            headline = body.Content.Add(new Txt(Headline(), Theme.F(19, true), Theme.Ink, Theme.Surface, true), Ui.P(0, 2, 0, 16));
            var duck = HomeCard("말할 때 줄이기", true);
            var flow = duck.Add(new Cols(Theme.Bg, 200, 64, 0));
            var from = flow.Put(new VBox(Theme.Bg));
            foreach (var t in S.TriggerApps.Where(t => t.On || t.Name != AppInfo.MicName))
            {
                var item = from.Add(new VBox(Theme.Bg) { Padding = Ui.P(0, 5, 0, 5) });
                var row = new Row { Duck = true, Trigger = t, Ncf = AppInfo.Fold(t.Name) };
                item.Add(NameCell(row, t.Name, TriggerName(t)));
                row.Bar = item.Add(Meter(TriggerName(t), t.Threshold, Theme.Ink), Ui.P(0, 5, 0, 3));
                row.Readout = item.Add(new Txt("", Theme.F(9.5f), Theme.Muted, Theme.Bg));
                rows.Add(row);
            }
            if (rows.Count == 0) from.Add(Ui.Wrap("소리를 들을 앱이 없습니다. '말할 때 줄이기'에서 넣어 주세요.", Theme.Bg));
            sign = flow.Put(new ArrowSign(Theme.Bg));
            HomeRows(flow.Put(new VBox(Theme.Bg)), true);
            HomeRows(HomeCard("소리 크기 맞추기", false), false);
        }

        VBox HomeCard(string title, bool duck)
        {
            var box = Card(null, null);
            box.Padding = Ui.P(24, 16, 24, 18);
            var line = box.Add(new HBox(Theme.Bg), Ui.P(0, 0, 0, 8));
            line.Left(new Txt(title, Theme.F(13, true), Theme.Ink, Theme.Bg));
            line.Right(FeatureSwitch(duck, 16));
            return box;
        }

        /// <summary>Only the apps this feature is used for.</summary>
        void HomeRows(VBox box, bool duck)
        {
            var used = Listed(duck).Concat(new[] { S.DefaultTarget }).Where(t => duck ? t.ActiveOn : t.AgcOn).ToList();
            foreach (var t in used)
            {
                string name = AppName(t);
                var line = box.Add(new Cols(Theme.Bg, 128, 0, 122) { Padding = Ui.P(0, 6, 0, 6) });
                var row = new Row { Duck = duck, Target = t, Ncf = t.Name == null ? null : AppInfo.Fold(t.Name) };
                line.Put(NameCell(row, t.Name, name));
                row.Bar = line.Put(Meter(name, !duck ? t.AgcTarget : S.ActiveStyle == "comp" ? t.ActiveThreshold : (double?)null, Theme.Level));
                row.Readout = line.Put(new Txt("", Theme.F(10), Theme.Muted, Theme.Bg) { ToRight = true });
                rows.Add(row);
            }
            if (used.Count == 0) box.Add(Ui.Wrap(duck ? "줄일 앱이 모두 꺼져 있습니다." : "맞출 앱이 모두 꺼져 있습니다.", Theme.Bg));
        }

        static LevelBar Meter(string name, double? mark, Color color) { return new LevelBar(name + " 소리 크기", Theme.Bg, mark) { Height = Theme.Px(18), Mark = color }; }

        // ── 말할 때 줄이기 ──
        void BuildDuck()
        {
            Title("말할 때 줄이기", "통화나 내 목소리가 들리면 다른 소리를 잠깐 낮춥니다.", true);
            Parts(new[] { "앱과 기준", "속도와 돌아올 때" }, speeds ? 1 : 0, i => speeds = i == 1);
            if (speeds) { DuckSpeeds(); return; }

            var from = Card("이 소리가 나면", AddTriggers);
            foreach (var t in S.TriggerApps.Where(t => t.Name != AppInfo.MicName)) TriggerRow(from, t);
            TriggerRow(from, S.TriggerApps.FirstOrDefault(t => t.Name == AppInfo.MicName) ??
                       new TriggerCfg { Name = AppInfo.MicName, Threshold = AppInfo.DefaultMicThreshold, On = false });

            if (S.MeasureMode == "lufs") Hint(from, "내 마이크만 dB인 까닭: 마이크를 직접 듣지 않고 Windows가 알려 주는 최고점을 읽어서, LUFS로 잴 수 없습니다.");

            bool comp = S.ActiveStyle == "comp";
            var to = Card("이 앱들을 줄이기", () => AddTargets(true), new Segments("줄이는 방식", new[] { "크기 비례 (큰 소리만)", "볼륨 % (정한 음량으로)" }, comp ? 0 : 1, i =>
            {
                S.ActiveStyle = i == 0 ? "comp" : "duck";
                SaveSettings();
                RestartIfRunning();
                Rebuild();
            }));
            int[] widths = comp ? new[] { 136, 0, 58, 88, 76, 46, 22 } : new[] { 136, 0, -80, 58, 80, 46, 22 };
            if (comp) Heads(to, widths, "앱", "이 크기(" + E.LevelUnit() + ")를 넘으면", "", "줄이는 비율", "최소 볼륨 %", "사용", "");
            foreach (var t in Listed(true).Concat(new[] { S.DefaultTarget }))
            {
                var app = t;
                string name = AppName(app);
                var row = new Row { Duck = true, Target = app, Ncf = app.Name == null ? null : AppInfo.Fold(app.Name) };
                var line = TableLine(to, widths);
                line.Put(NameCell(row, app.Name, name));
                if (comp)
                {
                    Level(line, row, name + " 줄이는 기준", app.ActiveThreshold, v => app.ActiveThreshold = v);
                    var ratio = line.Put(new HBox(Theme.Bg));
                    ratio.Left(RatioBox(app, name, null));
                    ratio.Left(new Txt(":1", Theme.F(9), Theme.Muted, Theme.Bg), Ui.P(4, 0, 0, 0));
                    line.Put(Box(name + " 최소 볼륨", app.ActiveMinPercent, 0, 100, 1, v => app.ActiveMinPercent = (int)v));
                }
                else
                {
                    row.Bar = line.Put(Meter(name, null, Theme.Level));
                    line.Put(Small("원래 음량의"));
                    line.Put(Box(name + " 줄일 음량", app.ActivePercent, 0, 100, 5, v => app.ActivePercent = (int)v));
                    line.Put(Small("% 로 줄이기"));
                }
                Ends(line, name, app.ActiveOn, on => app.ActiveOn = on, app.Name == null ? (Action)null : () => Config.RemoveTarget(S, app, true));
                row.Bar.Enabled = app.ActiveOn;
                rows.Add(row);
            }
            if (!comp) { Hint(to, "소리 크기와 상관없이 정한 음량으로 줄입니다. 30이면 원래 볼륨의 30%가 됩니다."); return; }
            Hint(to, "줄이는 비율: 4:1이면 기준을 넘은 만큼을 1/4로 줄입니다. 10보다 크면 ∞(무한), 기준을 넘지 않습니다.");
            Hint(to, "최소 볼륨: 볼륨을 이 아래로 내리지 않기. 원래 음량의 %이고, 0이면 제한이 없습니다.");
        }

        void TriggerRow(VBox card, TriggerCfg t)
        {
            bool mic = t.Name == AppInfo.MicName;
            string name = TriggerName(t);
            var row = new Row { Duck = true, Trigger = t, Ncf = AppInfo.Fold(t.Name) };
            var line = TableLine(card, 136, 0, 58, 118, 122, 46, 22);
            line.Put(NameCell(row, t.Name, name));
            Level(line, row, name + " 기준", t.Threshold, v => t.Threshold = v);
            line.Put(Small((mic ? "dB" : E.LevelUnit()) + "보다 크면 작동"));
            line.Put(new FlatButton("말해 보고 정하기", () => MeasureDialog.Open(this, t, v => row.Bar.Value = v), "secondary", Theme.F(9.5f), 8, 6) { AccessibleName = name + ": 말해 보고 정하기" });
            Ends(line, name, mic ? (bool?)t.On : null, on => { t.On = on; if (!S.TriggerApps.Contains(t)) S.TriggerApps.Add(t); }, mic ? (Action)null : () => S.TriggerApps.Remove(t));
            row.Bar.Enabled = t.On;
            rows.Add(row);
        }

        void DuckSpeeds()
        {
            bool comp = S.ActiveStyle == "comp";
            var box = Card("줄어들 때", null);
            if (comp)
            {
                Number(box, "줄어드는 속도", S.ActiveAttackMs, 0, 2000, 5, "ms", v => S.ActiveAttackMs = v);
                Number(box, "기준 근처에서 부드럽게", S.DuckKneeDb, 0, 24, 1, E.ChangeUnit(), v => S.DuckKneeDb = v);
            }
            else
            {
                ComboBox down = null;
                Number(box, "줄어드는 시간", S.DuckFadeMs, 0, 5000, 50, "ms", v => { S.DuckFadeMs = v; down.Enabled = v > 0; });
                down = Choice(box, "줄어드는 모양 (시간이 0이면 쓰이지 않음)", CurveNames, Array.IndexOf(AppInfo.Curves, S.DuckAttackCurve), i => { S.DuckAttackCurve = AppInfo.Curves[i]; ScheduleSave(); });
                down.Enabled = S.DuckFadeMs > 0;
            }
            Number(box, "이보다 짧은 소리는 무시", S.ShortSoundIgnoreMs, 0, 5000, 50, "ms", v => S.ShortSoundIgnoreMs = v);
            Number(box, "줄이는 동안 말하는 앱 키우기", S.DuckTriggerBoostDb, 0, 12, 1, E.ChangeUnit(), v => S.DuckTriggerBoostDb = v);

            box = Card("돌아올 때", null);
            Number(box, "말이 끝난 뒤 기다리기", S.RestoreHoldMs, 0, 5000, 50, "ms", v => S.RestoreHoldMs = v);
            if (comp) Number(box, "돌아오는 속도", S.ActiveReleaseMs, 0, 5000, 50, "ms", v => S.ActiveReleaseMs = v);
            else
            {
                ComboBox up = null;
                Number(box, "돌아오는 시간", S.RestoreFadeMs, 0, 5000, 50, "ms", v => { S.RestoreFadeMs = v; up.Enabled = v > 0; });
                up = Choice(box, "돌아오는 모양 (시간이 0이면 쓰이지 않음)", CurveNames, Array.IndexOf(AppInfo.Curves, S.DuckReleaseCurve), i => { S.DuckReleaseCurve = AppInfo.Curves[i]; ScheduleSave(); });
                up.Enabled = S.RestoreFadeMs > 0;
            }
            Spin volume = null;
            Choice(box, "끝난 뒤 음량", new[] { "줄이기 전으로", "정한 음량으로" }, S.RestoreMode == "fixed" ? 1 : 0, i =>
            {
                S.RestoreMode = i == 1 ? "fixed" : "original";
                volume.Enabled = i == 1;
                ScheduleSave();
            });
            volume = Number(box, "정한 음량", S.RestoreVolume, 0, 100, 1, "%", v => S.RestoreVolume = v);
            volume.Enabled = S.RestoreMode == "fixed";
            if (S.AgcEnabled) Hint(box, "'소리 크기 맞추기'가 맡은 앱은 정한 음량이 아니라 맞춘 크기로 돌아갑니다. 정한 음량을 쓰려면 그 화면에서 앱을 끄세요.");
        }

        // ── 소리 크기 맞추기 ──
        void BuildNorm()
        {
            Title("소리 크기 맞추기", "앱마다 다른 소리 크기를 비슷하게 맞춥니다. 말소리와 상관없이 늘 작동합니다.", false);
            var box = Card("앱마다 목표 크기에 맞추기", () => AddTargets(false));
            int[] widths = { 136, 0, 58, 104, 104, 46, 22 };
            Heads(box, widths, "앱", "목표 크기 (" + E.LevelUnit() + ")", "", "줄이는 속도", "다시 키우는 속도", "사용", "");
            foreach (var t in Listed(false).Concat(new[] { S.DefaultTarget }))
            {
                var app = t;
                string name = AppName(app);
                var row = new Row { Target = app, Ncf = app.Name == null ? null : AppInfo.Fold(app.Name) };
                var line = TableLine(box, widths);
                line.Put(NameCell(row, app.Name, name));
                Level(line, row, name + " 목표 크기", app.AgcTarget, v => app.AgcTarget = v);
                Speed(line, name + " 줄이는 속도", app.AgcAttackMs, 50, v => app.AgcAttackMs = v);
                Speed(line, name + " 다시 키우는 속도", app.AgcReleaseMs, 100, v => app.AgcReleaseMs = v);
                Ends(line, name, app.AgcOn, on => app.AgcOn = on, app.Name == null ? (Action)null : () => Config.RemoveTarget(S, app, false));
                row.Bar.Enabled = app.AgcOn;
                rows.Add(row);
            }
            Hint(box, "목표 크기: 0에 가까울수록 크게 들립니다. −20 정도에서 시작해 들어 보며 맞추세요.");
            Hint(box, "줄이는 속도, 다시 키우는 속도: 소리를 4 " + E.ChangeUnit() + "쯤 바꾸는 데 걸리는 시간입니다. 기본값은 200과 1500입니다.");

            box = Card("모든 앱에 함께 쓰는 값", null);
            Number(box, "이보다 작으면 쉬는 중으로 보기", S.AgcGateDb, -60, -20, 1, E.LevelUnit(), v => S.AgcGateDb = v);
            Number(box, "볼륨을 이 아래로 내리지 않기", S.AgcMinVolume, 0, 100, 1, "%", v => S.AgcMinVolume = v);
            Spin most = null;
            Switch(box, "100% 넘게 키우기 (Windows 전체 볼륨 사용)", S.AgcMasterBoost, v => { S.AgcMasterBoost = v; most.Enabled = v; });
            most = Number(box, "전체 볼륨을 올릴 수 있는 최대량", S.AgcMasterBoostMaxDb, 0, 40, 1, E.ChangeUnit(), v => S.AgcMasterBoostMaxDb = v);
            most.Enabled = S.AgcMasterBoost;
            Hint(box, "작은 앱을 위해 전체 볼륨을 올리고 나머지 앱은 그만큼 내립니다. 프로그램을 끄면 되돌립니다.");
        }

        void Speed(Cols line, string label, int ms, double step, Action<int> set)
        {
            var cell = line.Put(new HBox(Theme.Bg));
            cell.Left(Box(label, ms, AppInfo.MinReleaseMs, AppInfo.MaxReleaseMs, step, v => set((int)v), 5));
            cell.Left(Small("ms"), Ui.P(4, 0, 0, 0));
        }

        // ── 왜 줄었나요? ──
        void BuildWhy()
        {
            Title("왜 줄었나요?", "말소리 때문에 다른 앱을 줄인 기록입니다. 맨 위가 가장 최근입니다.", null);
            var top = body.Content.Add(new VBox(Theme.Surface) { BorderColor = Theme.Border, Padding = Ui.P(20, 12, 20, 12) }, Ui.P(0, 14, 0, 0));
            whyTop = top.Add(Ui.Wrap("", Theme.Surface, Theme.Ink, 10));
            string unit = E.ChangeUnit();
            top.Add(Ui.Wrap(unit + "는 들린 크기가 아니라 줄인 양입니다. 숫자가 크고 막대가 길수록 더 많이 줄였습니다." + (unit == "LU" ? " (LU는 LUFS의 차이를 세는 단위이고, 1 LU는 1 dB와 같습니다)" : ""), Theme.Surface, null, 9.5f), Ui.P(0, 4, 0, 0));
            var box = body.Content.Add(new VBox(Theme.Bg) { BorderColor = Theme.Bg, Padding = Ui.P(20, 10, 20, 8) }, Ui.P(0, 14, 0, 0));
            why = box.Add(new LogView(E));
            body.Content.Add(Ui.Wrap("남은 볼륨은 원래 볼륨을 100%로 본 값입니다. 10초 안에 이어진 말은 한 줄로 묶습니다. 최근 100개까지 보이고, 프로그램을 끄면 사라집니다."), Ui.P(4, 10, 4, 0));
        }

        void ShowWhy()
        {
            int before = body.Content.Height;
            whyTop.Set(why.TopLine(), Theme.Ink);
            if (!why.Look()) return;
            Lay.Request(why);
            if (body.Offset > 0) body.ScrollBy(body.Content.Height - before);       // new lines come in above: what is being read stays
        }

        // ── 단축키 ──
        void BuildKeys()
        {
            Title("단축키", "칸을 누른 다음 쓰고 싶은 키를 누르세요. 게임을 하는 중에도 작동합니다.", null);
            HotKeyDetails(Card(null, null));
        }

        // ── 설정 ──
        void BuildSettings()
        {
            Title("설정", "한 번 정해 두면 거의 바꿀 일이 없는 것들입니다.", null);
            Parts(new[] { "프로그램", "소리 재기", "문제 해결" }, settingsPart, i => settingsPart = i);
            var box = Card(null, null);
            if (settingsPart == 0)
            {
                Switch(box, "다크 모드 (어두운 화면)", S.DarkMode, v => BeginInvoke(new Action(() => SetDark(v))));
                Check startup = null;
                startup = Switch(box, "Windows 로그인할 때 자동으로 실행", S.StartupEnabled, v =>
                {
                    if (v == S.StartupEnabled) return;       // put back below
                    try { ConfigureStartup(v); }
                    catch (Exception error)
                    {
                        MessageBox.Show(this, error.Message, "자동 실행 설정 실패", MessageBoxButtons.OK, MessageBoxIcon.Error);
                        startup.Checked = !v;
                        return;
                    }
                    S.StartupEnabled = v;
                });
                Switch(box, "창을 닫아도 트레이에서 계속 실행", S.BackgroundEnabled, v => { S.BackgroundEnabled = v; if (v) EnsureTray(); else StopTray(); });
                Line(box, "음량을 건드리지 않을 앱").Right(Button("제외 목록…", () => ExclusionDialogs.OpenManager(this, this)));
                FlatButton update = null;
                update = Line(box, "지금 버전 v" + AppInfo.Version).Right(Button("업데이트 확인", () => Updater.Check(this, update)));
            }
            else if (settingsPart == 1)
            {
                Choice(box, "소리 크기 재는 방식", new[] { "LUFS (귀로 느끼는 크기)", "RMS (단순 dB)" }, S.MeasureMode == "rms" ? 1 : 0, i =>
                {
                    S.MeasureMode = i == 1 ? "rms" : "lufs";
                    SaveSettings();
                    RestartIfRunning();
                    Rebuild();
                });
                Hint(box, "같은 소리도 LUFS가 RMS보다 2~3 큰 숫자로 나옵니다. 바꾸면 기준과 목표를 다시 맞춰 주세요. LUFS일 때 줄이거나 키운 양은 LU로 나오고, 1 LU는 1 dB와 같습니다.");
                Switch(box, "볼륨을 부드럽게 바꾸기 (추천)", S.SmoothVolume, v => S.SmoothVolume = v);
                Switch(box, "말이 안 되게 큰 측정값은 믿지 않기 (추천)", S.LoudnessCap, v => S.LoudnessCap = v);
                Hint(box, "볼륨을 줄여도 잰 소리가 그대로인 게임을 0까지 내려 버리지 않게 합니다.");
            }
            else
            {
                Line(box, "앱마다 알아낸 볼륨 반응 (" + (S.PreFaderApps.Count + S.FaderCheckedApps.Count) + "개)").Right(Button("보고 지우기…", () => { ExclusionDialogs.OpenVerdicts(this); Rebuild(); }));
                Hint(box, "어떤 앱이 이상하게 작거나 크면 여기서 그 앱을 지우세요. 다음에 소리가 날 때 다시 알아냅니다.");
                var lag = Line(box, "볼륨을 바꾸고 측정에 나타나기까지");
                Txt lagText = null;
                Func<string> lagNow = () => E.Latency.Learned > 0 ? (E.LatencyS() * 1000).ToString("F0", CultureInfo.InvariantCulture) + " ms (" + E.Latency.Learned + "번 잼)" : "아직 안 잼";
                lag.Right(Button("다시 재기", () => { E.ResetLatency(); SaveSettings(); lagText.Set(lagNow(), Theme.Ink); }));
                lagText = lag.Right(new Txt(lagNow(), Theme.F(10, true), Theme.Ink, Theme.Bg), Ui.P(8, 0, 10, 0));
                Line(box, "사용 설명서").Right(Button("열기", () => OpenManual(this)));
                Line(box, "문제가 생겼을 때 볼 기록").Right(Button("진단 로그 저장…", () => ExportDiagnosticLog(this)));
            }
        }

        // ── building blocks ──
        /// <summary>duck null: a page without a switch.</summary>
        void Title(string title, string lead, bool? duck)
        {
            var line = body.Content.Add(new HBox(Theme.Surface));
            var text = line.Fill(new VBox(Theme.Surface));
            text.Add(new Txt(title, Theme.F(19, true), Theme.Ink, Theme.Surface));
            text.Add(new Txt(lead, Theme.F(10), Theme.Muted, Theme.Surface), Ui.P(1, 4, 0, 0));
            if (duck.HasValue) line.Right(FeatureSwitch(duck.Value, 20));
        }

        Check FeatureSwitch(bool duck, int size)
        {
            var c = new Check("", duck ? S.ActiveEnabled : S.AgcEnabled, null, size) { AccessibleName = PageNames[duck ? DuckPage : NormPage] + " 사용" };
            c.Changed += () => BeginInvoke(new Action(() => ToggleFeature(duck)));
            return c;
        }

        void Parts(string[] names, int now, Action<int> pick)
        {
            body.Content.Add(new Segments("묶음", names, now, i => { pick(i); Rebuild(); }), Ui.P(0, 14, 0, 0), false);
        }

        /// <summary>A panel; title null: none, add null: no "+ 앱 추가".</summary>
        VBox Card(string title, Action add, Control extra = null)
        {
            var box = body.Content.Add(new VBox(Theme.Bg) { BorderColor = Theme.Bg, Padding = Ui.P(20, 10, 20, 10) }, Ui.P(0, 14, 0, 0));
            if (title == null) return box;
            var h = box.Add(new HBox(Theme.Bg), Ui.P(0, 2, 0, 8));
            h.Left(new Txt(title, Theme.F(12, true), Theme.Ink, Theme.Bg));
            if (add != null) h.Right(new FlatButton("+ 앱 추가", add, "secondary", Theme.F(10), 12, 6) { AccessibleName = title + ": 앱 추가" }, Ui.P(10, 0, 0, 0));
            if (extra != null) h.Right(extra);
            return box;
        }

        static string AppName(TargetCfg t) { return t.Name == null ? "그 밖의 앱" : Show(t.Name); }

        /// <summary>With the window's title when the same app is there more than once.</summary>
        string TriggerName(TriggerCfg t)
        {
            if (t.Name == AppInfo.MicName) return "내 마이크";
            return Show(t.Name) + (t.Title != "" && S.TriggerApps.Count(a => AppInfo.Fold(a.Name) == AppInfo.Fold(t.Name)) > 1 ? " · " + t.Title : "");
        }

        static HBox NameCell(Row row, string app, string name)
        {
            var cell = new HBox(Theme.Bg);
            row.Icon = cell.Left(new AppIcon(app, Theme.Bg));
            cell.Fill(new Txt(name, Theme.F(10.5f, true), Theme.Ink, Theme.Bg), Ui.P(9, 0, 0, 0));
            return cell;
        }

        static Cols TableLine(VBox box, params int[] widths) { return box.Add(new Cols(Theme.Bg, widths) { BorderColor = Theme.Line, BorderTopOnly = true, Padding = Ui.P(0, 6, 0, 6) }); }

        static void Heads(VBox box, int[] widths, params string[] names)
        {
            var line = box.Add(new Cols(Theme.Bg, widths) { Padding = Ui.P(0, 0, 0, 4) });
            foreach (string n in names) line.Put(Small(n));
        }

        static Txt Small(string text) { return new Txt(text, Theme.F(9), Theme.Muted, Theme.Bg); }

        Spin Box(string label, double value, double lo, double hi, double step, Action<double> set, int chars = 3)
        {
            return new Spin(value, lo, hi, step, v => { set(v); ScheduleSave(); }, chars) { AccessibleName = label };
        }

        Spin RatioBox(TargetCfg t, string name, Action changed)
        {
            return new RatioSpin(t.ActiveRatio, v => { t.ActiveRatio = v; ScheduleSave(); if (changed != null) changed(); }) { AccessibleName = name + " 줄이는 비율" };
        }

        /// <summary>A slider and a box to type in, for the same level.</summary>
        void Level(Cols line, Row row, string label, double value, Action<double> set)
        {
            Spin typed = null;
            row.Bar = line.Put(new LevelBar(label + " (끌어서 조절)", Theme.Bg, value, v =>
            {
                set(v);
                ScheduleSave();
                if (!typed.ContainsFocus) typed.SetValue(v);        // while it is typed in, the box is left alone
            }));
            typed = line.Put(Box(label, value, AppInfo.MeterFloorDb, 0, 1, v => row.Bar.Value = v));
        }

        /// <summary>The end of a table line: the switch and ×, where there are any.</summary>
        void Ends(Cols line, string name, bool? on, Action<bool> switched, Action remove)
        {
            if (!on.HasValue) line.Put(Small(""));
            else
            {
                var sw = line.Put(new Check("", on.Value) { AccessibleName = name + " 사용" });
                sw.Changed += () => { switched(sw.Checked); SaveSettings(); E.NextScan = 0; Rebuild(); };
            }
            if (remove == null) line.Put(Small(""));
            else line.Put(new FlatButton("×", () => { remove(); SaveSettings(); E.NextScan = 0; Rebuild(); }, "remove", Theme.F(13), 4, 0, Theme.Bg) { AccessibleName = name + " 빼기" });
        }

        static void Hint(VBox box, string text) { box.Add(Ui.Wrap(text, Theme.Bg, null, 9.5f), Ui.P(0, 2, 0, 6)); }

        static HBox Line(VBox box, string label)
        {
            var row = box.Add(new HBox(Theme.Bg), Ui.P(0, 5, 0, 5));
            row.Left(new Txt(label, Theme.F(10.5f), Theme.Ink, Theme.Bg));
            return row;
        }

        static FlatButton Button(string text, Action command) { return new FlatButton(text, command, "secondary", Theme.F(10), 12, 5); }

        Spin Number(VBox box, string label, double value, double lo, double hi, double step, string unit, Action<int> set)
        {
            var row = Line(box, label);
            row.Right(new Txt(unit, Theme.F(10), Theme.Muted, Theme.Bg) { MinWidth = Theme.Px(38) });
            return row.Right(new Spin(value, lo, hi, step, v => { set((int)v); ScheduleSave(); }) { AccessibleName = label }, Ui.P(8, 0, 6, 0));
        }

        ComboBox Choice(VBox box, string label, string[] names, int index, Action<int> set)
        {
            var c = Line(box, label).Right(Ui.Combo(false, Theme.Px(230)), Ui.P(8, 0, 0, 0));
            c.AccessibleName = label;
            foreach (string n in names) c.Items.Add(n);
            c.SelectedIndex = Math.Max(0, index);
            c.SelectedIndexChanged += (s, e) => set(c.SelectedIndex);
            return c;
        }

        Check Switch(VBox box, string label, bool value, Action<bool> set)
        {
            var c = Line(box, label).Right(new Check("", value) { AccessibleName = label }, Ui.P(8, 0, 0, 0));
            c.Changed += () => { set(c.Checked); ScheduleSave(); };
            return c;
        }
    }
}
