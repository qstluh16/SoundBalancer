// "자세한 설정": the folded part below the app lists. Every change applies at once.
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
        bool detailsOpen;
        VBox details;

        void ToggleDetails()
        {
            detailsOpen = !detailsOpen;
            BuildBody();
            if (details != null) body.ScrollTo(details);
        }

        static readonly string[] CurveNames = { "일정하게", "빠르게 시작해서 천천히 끝", "천천히 시작해서 빠르게 끝", "시작과 끝 모두 부드럽게" };   // order of AppInfo.Curves

        void BuildDetails(bool duck)
        {
            detailsButton.SetKind("ghost", detailsOpen ? "자세한 설정 닫기" : "자세한 설정 열기");
            details = null;
            if (!detailsOpen) return;
            var box = details = Card("자세한 설정", null);
            box.Padding = Ui.P(12, 10, 12, 10);

            if (duck) DuckDetails(box); else NormDetails(box);

            Section(box, "소리 재기");
            Choice(box, "소리 크기 재는 방식", new[] { "LUFS (귀로 느끼는 크기)", "RMS (단순 dB)" }, S.MeasureMode == "rms" ? 1 : 0, i =>
            {
                S.MeasureMode = i == 1 ? "rms" : "lufs";
                SaveSettings();
                RestartIfRunning();
                Rebuild();
            });
            Hint(box, "같은 소리도 LUFS가 RMS보다 2~3 큰 숫자로 나옵니다. 바꾸면 기준과 목표를 다시 맞춰 주세요.");
            Switch(box, "볼륨을 부드럽게 바꾸기 (추천)", S.SmoothVolume, v => S.SmoothVolume = v);
            Switch(box, "말이 안 되게 큰 측정값은 믿지 않기 (추천)", S.LoudnessCap, v => S.LoudnessCap = v);
            Hint(box, "볼륨을 줄여도 잰 소리가 그대로인 게임을 0까지 내려 버리지 않게 합니다.");
            var lag = Line(box, "볼륨을 바꾸고 측정에 나타나기까지");
            Txt lagText = null;
            Func<string> lagNow = () => E.Latency.Learned > 0 ? (E.LatencyS() * 1000).ToString("F0", CultureInfo.InvariantCulture) + " ms (" + E.Latency.Learned + "번 잼)" : "아직 안 잼";
            lag.Right(Button("다시 재기", () => { E.ResetLatency(); SaveSettings(); lagText.Set(lagNow(), Theme.Ink); }));
            lagText = lag.Right(new Txt(lagNow(), Theme.F(10, true), Theme.Ink, Theme.Bg), Ui.P(8, 0, 10, 0));

            Section(box, "프로그램");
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
            Line(box, "사용 설명서").Right(Button("열기", () => OpenManual(this)));
            Line(box, "문제가 생겼을 때 볼 기록").Right(Button("진단 로그 저장…", () => ExportDiagnosticLog(this)));
            FlatButton update = null;
            update = Line(box, "지금 버전 v" + AppInfo.Version).Right(Button("업데이트 확인", () => Updater.Check(this, update)));
        }

        void DuckDetails(VBox box)
        {
            Section(box, "줄이기");
            Choice(box, "줄이는 방식", new[] { "크기 비례 (큰 소리만)", "볼륨 % (정한 음량으로)" }, S.ActiveStyle == "comp" ? 0 : 1, i =>
            {
                S.ActiveStyle = i == 0 ? "comp" : "duck";
                SaveSettings();
                RestartIfRunning();
                Rebuild();
            });
            if (S.ActiveStyle == "comp")
            {
                Number(box, "줄어드는 속도", S.ActiveAttackMs, 0, 2000, 5, "ms", v => S.ActiveAttackMs = v);
                Number(box, "돌아오는 속도", S.ActiveReleaseMs, 0, 5000, 50, "ms", v => S.ActiveReleaseMs = v);
                Number(box, "기준 근처에서 부드럽게", S.DuckKneeDb, 0, 24, 1, "dB", v => S.DuckKneeDb = v);
            }
            else
            {
                ComboBox down = null, up = null;
                Number(box, "줄어드는 시간", S.DuckFadeMs, 0, 5000, 50, "ms", v => { S.DuckFadeMs = v; down.Enabled = v > 0; });
                down = Choice(box, "줄어드는 모양", CurveNames, Array.IndexOf(AppInfo.Curves, S.DuckAttackCurve), i => { S.DuckAttackCurve = AppInfo.Curves[i]; ScheduleSave(); });
                Number(box, "돌아오는 시간", S.RestoreFadeMs, 0, 5000, 50, "ms", v => { S.RestoreFadeMs = v; up.Enabled = v > 0; });
                up = Choice(box, "돌아오는 모양", CurveNames, Array.IndexOf(AppInfo.Curves, S.DuckReleaseCurve), i => { S.DuckReleaseCurve = AppInfo.Curves[i]; ScheduleSave(); });
                down.Enabled = S.DuckFadeMs > 0;         // no time, no shape
                up.Enabled = S.RestoreFadeMs > 0;
                Hint(box, "시간이 0이면 바로 바뀌어서 모양이 쓰이지 않습니다.");
            }
            Number(box, "말이 끝난 뒤 기다리기", S.RestoreHoldMs, 0, 5000, 50, "ms", v => S.RestoreHoldMs = v);
            Number(box, "이보다 짧은 소리는 무시", S.ShortSoundIgnoreMs, 0, 5000, 50, "ms", v => S.ShortSoundIgnoreMs = v);
            Number(box, "줄이는 동안 말하는 앱 키우기", S.DuckTriggerBoostDb, 0, 12, 1, "dB", v => S.DuckTriggerBoostDb = v);
            Spin volume = null;
            Choice(box, "끝난 뒤 음량", new[] { "줄이기 전으로", "정한 음량으로" }, S.RestoreMode == "fixed" ? 1 : 0, i =>
            {
                S.RestoreMode = i == 1 ? "fixed" : "original";
                volume.Enabled = i == 1;
                ScheduleSave();
            });
            volume = Number(box, "정한 음량", S.RestoreVolume, 0, 100, 1, "%", v => S.RestoreVolume = v);
            volume.Enabled = S.RestoreMode == "fixed";
            if (S.AgcEnabled) Hint(box, "'소리 크기 맞추기'가 맡은 앱은 정한 음량이 아니라 맞춘 크기로 돌아갑니다. 정한 음량을 쓰려면 그 탭에서 앱을 끄세요.");
            if (S.ActiveStyle != "comp") return;
            Section(box, "이 아래로는 줄이지 않기");
            Hint(box, "아무리 큰 소리여도 원래 음량의 이 % 아래로는 내리지 않습니다. 0이면 제한이 없습니다.");
            foreach (var t in Listed(true).Concat(new[] { S.DefaultTarget }))
            {
                var app = t;
                Number(box, app == S.DefaultTarget ? "그 밖의 모든 앱" : Show(app.Name), app.ActiveMinPercent, 0, 100, 1, "%", v => app.ActiveMinPercent = v);
            }
        }

        void NormDetails(VBox box)
        {
            Section(box, "맞추기");
            Number(box, "큰 소리 뒤에 다시 키우는 속도", S.AgcReleaseMs, AppInfo.MinReleaseMs, AppInfo.MaxReleaseMs, 100, "ms", v => S.AgcReleaseMs = v);
            Hint(box, "작아진 소리를 4 dB쯤 다시 키우는 데 걸리는 시간입니다. 짧으면 작은 소리도 금방 크게 들리고, 길면 원래의 강약이 남습니다. 0은 바로 키워서 소리가 출렁일 수 있습니다.");
            Number(box, "이보다 작으면 쉬는 중으로 보기", S.AgcGateDb, -60, -20, 1, E.LevelUnit(), v => S.AgcGateDb = v);
            Number(box, "볼륨을 이 아래로 내리지 않기", S.AgcMinVolume, 0, 100, 1, "%", v => S.AgcMinVolume = v);
            Spin most = null;
            Switch(box, "100% 넘게 키우기 (Windows 전체 볼륨 사용)", S.AgcMasterBoost, v => { S.AgcMasterBoost = v; most.Enabled = v; });
            most = Number(box, "전체 볼륨을 올릴 수 있는 최대량", S.AgcMasterBoostMaxDb, 0, 40, 1, "dB", v => S.AgcMasterBoostMaxDb = v);
            most.Enabled = S.AgcMasterBoost;
            Hint(box, "작은 앱을 위해 전체 볼륨을 올리고 나머지 앱은 그만큼 내립니다. 프로그램을 끄면 되돌립니다.");
        }

        // ── building blocks ──
        static void Section(VBox box, string title)
        {
            box.Add(new Txt(title, Theme.F(10.5f, true), Theme.Accent, Theme.Bg), Ui.P(4, 14, 0, 4), false);
        }

        static void Hint(VBox box, string text) { box.Add(Ui.Wrap(text, Theme.Bg, null, 9.5f), Ui.P(4, 0, 4, 6)); }

        static HBox Line(VBox box, string label)
        {
            var row = box.Add(new HBox(Theme.Bg), Ui.P(4, 4, 4, 4));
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
