// Settings dialog: 더킹 / 노멀라이즈 / 일반 tabs. Nothing is applied until [저장].
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Windows.Forms;

namespace SoundBalancer
{
    class SettingsForm : Form, ILayoutHost
    {
        readonly MainForm app;
        readonly HBox tabBar, footer;
        readonly List<ScrollHost> pages = new List<ScrollHost>();
        readonly List<Txt> tabs = new List<Txt>();
        int current;

        // pending values (written to the settings only on [저장])
        readonly Dictionary<string, double> nums = new Dictionary<string, double>();
        readonly Check active, agc, masterBoost, smooth, startup, background, loudnessCap;
        readonly RadioGroup style, restoreMode, measure;
        string attackCurve, releaseCurve;
        Txt latencyLabel;

        Settings S { get { return app.S; } }
        AudioEngine E { get { return app.E; } }

        static readonly Dictionary<string, string> CurveNames = new Dictionary<string, string> {
            { "linear", "직선 — 일정한 속도" }, { "fast", "빠르게 시작 — 확 움직이고 천천히 마무리" },
            { "slow", "천천히 시작 — 살살 움직이다 빨라짐" }, { "smooth", "부드럽게 — 시작과 끝 모두 부드러운 S자" } };

        public SettingsForm(MainForm app, int tab)
        {
            this.app = app;
            AutoScaleMode = AutoScaleMode.None;
            Text = "설정";
            BackColor = Theme.Surface;
            Font = Theme.F(10);
            ShowInTaskbar = false;
            MinimizeBox = false;
            MaximizeBox = false;
            MinimumSize = new Size(Theme.Px(480), Theme.Px(420));
            try { Icon = app.Icon; } catch { }
            Ui.CenterOn(this, app, Theme.Px(580), Theme.Px(680));

            nums["active_attack_ms"] = S.ActiveAttackMs;
            nums["active_release_ms"] = S.ActiveReleaseMs;
            nums["duck_fade_ms"] = S.DuckFadeMs;
            nums["restore_fade_ms"] = S.RestoreFadeMs;
            nums["short_sound_ignore_ms"] = S.ShortSoundIgnoreMs;
            nums["restore_hold_ms"] = S.RestoreHoldMs;
            nums["restore_volume"] = S.RestoreVolume;
            nums["duck_knee_db"] = S.DuckKneeDb;
            nums["agc_release"] = S.AgcRelease;
            nums["agc_min_volume"] = S.AgcMinVolume;
            nums["agc_gate_db"] = S.AgcGateDb;
            nums["duck_trigger_boost_db"] = S.DuckTriggerBoostDb;
            nums["agc_master_boost_max_db"] = S.AgcMasterBoostMaxDb;
            style = new RadioGroup(S.ActiveStyle);
            restoreMode = new RadioGroup(S.RestoreMode);
            measure = new RadioGroup(S.MeasureMode);
            attackCurve = S.DuckAttackCurve;
            releaseCurve = S.DuckReleaseCurve;

            SuspendLayout();
            tabBar = new HBox(Theme.Surface) { Padding = new Padding(Theme.Px(16), Theme.Px(10), Theme.Px(16), 1), BorderColor = Theme.Border, BorderBottomOnly = true };
            footer = new HBox(Theme.Surface) { Padding = Ui.P(16, 10, 16, 10), BorderColor = Theme.Border, BorderTopOnly = true };
            footer.Right(new FlatButton("저장", Apply, "primary", null, 22));
            footer.Right(new FlatButton("취소", Close, "secondary", null, 18), Ui.P(0, 0, 8, 0));

            // tab 1 — ducking
            var p1 = Page("더킹");
            VBox activeExtra;
            active = LayerBox(p1, S.ActiveEnabled, "더킹 사용",
                "감지 대상 앱(예: 디스코드, 알림음, 영상)이 자기 트레숄드를 넘으면 조절 대상 앱의 소리를 줄입니다. " +
                "감지 대상 앱의 트레숄드는 홈 화면의 감지 대상 앱 목록에서 정합니다.", Theme.Accent, out activeExtra);
            Section(activeExtra, "줄이는 방식");
            activeExtra.Add(new Radio(style, "duck", "볼륨 %  — 정해진 음량(%)으로 줄임"), Ui.P(0, 2, 0, 2), false);
            activeExtra.Add(new Radio(style, "comp", "크기 비례  — 트레숄드를 넘는 부분을 비율만큼 줄임"), Ui.P(0, 2, 0, 2), false);
            Section(activeExtra, "공통");
            NumRow(activeExtra, "복귀 대기 시간", "restore_hold_ms", 0, 5000, 50, "ms");
            Hint(activeExtra, "감지 대상 앱 소리가 멈춘 뒤 이 시간 동안 최저점을 유지했다가 복귀합니다.");
            NumRow(activeExtra, "더킹 중 감지 대상 앱 키우기", "duck_trigger_boost_db", 0, 12, 1, "dB");
            Hint(activeExtra, "더킹하는 동안 디스코드 같은 감지 대상 앱을 이만큼 키워 말소리가 더 잘 들리게 합니다. " +
                              "그 앱 볼륨이 100%면 더 키울 수 없습니다. 0이면 끕니다.");
            Section(activeExtra, "볼륨 % 방식");
            var duckFade = NumRow(activeExtra, "음량 감소 시간", "duck_fade_ms", 0, 5000, 50, "ms");
            var restoreFade = NumRow(activeExtra, "음량 복귀 시간", "restore_fade_ms", 0, 5000, 50, "ms");
            var attackBox = CurveRow(activeExtra, "줄어드는 모양", attackCurve, c => attackCurve = c);
            var releaseBox = CurveRow(activeExtra, "돌아오는 모양", releaseCurve, c => releaseCurve = c);
            // a shape needs time to show: with 0 ms the volume just jumps, so the shape box is greyed out
            Action curveState = () =>
            {
                attackBox.Enabled = duckFade.Value > 0;
                releaseBox.Enabled = restoreFade.Value > 0;
            };
            duckFade.ValueChanged += (s, e) => curveState();
            restoreFade.ValueChanged += (s, e) => curveState();
            curveState();
            NumRow(activeExtra, "짧은 소리 무시 시간", "short_sound_ignore_ms", 0, 5000, 50, "ms");
            Hint(activeExtra, "모양은 정해진 시간 동안 볼륨이 어떤 식으로 움직일지입니다. 시간이 0 ms면 바로 바뀌므로 " +
                              "모양이 쓰이지 않습니다(음량 감소 시간의 기본값이 0 ms입니다). 모양이 잘 들리게 하려면 " +
                              "300 ms 이상을 권합니다. 복귀하는 도중 다시 소리가 나면 지금 볼륨에서 튐 없이 다시 줄입니다. " +
                              "짧은 소리 무시 시간보다 짧은 소리에는 반응하지 않습니다.");
            Section(activeExtra, "크기 비례 방식");
            NumRow(activeExtra, "소프트 니", "duck_knee_db", 0, 24, 1, "dB");
            NumRow(activeExtra, "어택 (줄어드는 속도)", "active_attack_ms", 0, 2000, 5, "ms");
            NumRow(activeExtra, "릴리즈 (돌아오는 속도)", "active_release_ms", 0, 5000, 50, "ms");
            Hint(activeExtra, "어택·릴리즈는 끝까지 줄어들고 돌아오는 데 걸리는 시간입니다(0이면 즉시). 그 앱의 최근 0.5초 중 가장 큰 " +
                              "소리를 기준으로 줄이므로, 잠깐 조용해졌다가 다시 커져도 그 첫소리부터 줄어든 채로 들립니다.");
            Hint(activeExtra, "소프트 니는 트레숄드 앞뒤로 압축이 서서히 걸리는 구간입니다. 예: 트레숄드 −20 dB, 소프트 니 6 dB면 " +
                              "−23 dB부터 살짝 줄기 시작해 −17 dB부터 정해진 비율로 압축됩니다. 0 dB는 트레숄드에서 바로 압축합니다.");
            Section(activeExtra, "더킹이 끝난 뒤 복귀할 음량");
            activeExtra.Add(new Radio(restoreMode, "original", "조절 전 음량으로 복귀"), Ui.P(0, 2, 0, 2), false);
            var fixedRow = activeExtra.Add(new HBox(Theme.Surface), Ui.P(0, 2, 0, 2));
            fixedRow.Left(new Radio(restoreMode, "fixed", "지정 음량으로 복귀"));
            var fixedSpin = fixedRow.Left(new Spin(nums["restore_volume"], 0, 100, 1, v => nums["restore_volume"] = v), Ui.P(8, 0, 4, 0));
            fixedRow.Left(new Txt("%", Theme.F(9), Theme.Muted, Theme.Surface));
            Action fixedState = () => fixedSpin.Enabled = restoreMode.Value == "fixed";
            restoreMode.Changed += fixedState;
            fixedState();

            // tab 2 — normalize
            string unit = E.LevelUnit();
            var p2 = Page("노멀라이즈");
            VBox agcExtra;
            agc = LayerBox(p2, S.AgcEnabled, "노멀라이즈 사용",
                "Windows 소리 설정의 '음량 평준화(Loudness Equalization)'와 같은 방식입니다. 앱 소리 크기를 계속 " +
                "들으면서 목표 음량보다 커지면 빨리 줄이고, 작아지면 천천히 키웁니다. Windows 것과 달리 앱마다 " +
                "따로 맞추므로, 게임 A와 게임 B를 같은 목표로 두면 같은 크기로 들립니다. 볼륨 믹서에 원래 몇 %로 " +
                "맞춰 두었는지와 상관없이 맞춥니다. 목표 음량은 홈 화면의 조절 대상 앱 목록에서 앱마다 정합니다.", Theme.Agc, out agcExtra);
            Section(agcExtra, "반응");
            NumRow(agcExtra, "복귀 시간 (Release Time)", "agc_release", AppInfo.MinRelease, AppInfo.MaxRelease, 1, "");
            Hint(agcExtra, "Windows의 복귀 시간 설정과 같은 2~7 단계입니다(기본 4). 큰 소리가 지나간 뒤 다시 키우는 " +
                           "속도로, 2는 빨리 키워 조용한 소리도 크게 들리고 7은 천천히 키워 원래의 강약이 더 남습니다. " +
                           "커지는 소리는 단계와 상관없이 빨리 줄입니다.", 6);
            NumRow(agcExtra, "무음 기준", "agc_gate_db", -60, -20, 1, unit);
            Hint(agcExtra, "이보다 작은 소리는 무음으로 보고, 무음인 동안에는 볼륨을 키우지 않습니다. 그래서 대화가 " +
                           "끊긴 사이에 잡음이 커지지 않습니다.");
            Section(agcExtra, "한계");
            NumRow(agcExtra, "최소 볼륨", "agc_min_volume", 0, 100, 1, "%");
            Hint(agcExtra, "노멀라이즈는 앱 볼륨을 최소 볼륨 ~ 100% 사이에서 정합니다.");
            masterBoost = agcExtra.Add(new Check("100% 넘게 키우기 (Windows 전체 볼륨 사용)", S.AgcMasterBoost), Ui.P(0, 8, 0, 2), false);
            NumRow(agcExtra, "전체 볼륨을 올릴 수 있는 최대량", "agc_master_boost_max_db", 0, 40, 1, "dB");
            Hint(agcExtra, "100%에서도 목표보다 작은 앱이 있으면, Windows 전체 볼륨을 그만큼 올리고 나머지 앱(시스템 " +
                           "소리 포함)을 모두 같은 만큼 내립니다. 그러면 그 앱만 커지고 다른 앱은 그대로 들립니다. " +
                           "다른 프로그램은 필요 없습니다. 전체 볼륨이 이미 최대이면 더 키울 수 없고, 사운드 " +
                           "밸런서를 끄면 전체 볼륨을 원래대로 돌려놓습니다. 작업 표시줄의 볼륨 숫자가 바뀌어 보일 수 " +
                           "있습니다.");

            // tab 3 — general
            var p3 = Page("일반");
            Section(p3, "사용 설명서", true);
            Hint(p3, "이 프로그램으로 할 수 있는 일과 각 설정의 역할을 정리했습니다.", 6, 0);
            p3.Add(new FlatButton("📖  사용 설명서 열기", () => app.OpenManual(this), "soft"), default(Padding), false);
            Section(p3, "소리 크기 측정 방식");
            p3.Add(new Radio(measure, "lufs", "LUFS (체감 음량)  — 사람 귀가 느끼는 크기에 맞춰 잼 (추천)"), Ui.P(0, 2, 0, 2), false);
            p3.Add(new Radio(measure, "rms", "RMS (단순 dB)  — 모든 주파수를 똑같이 취급"), Ui.P(0, 2, 0, 2), false);
            Hint(p3, "LUFS는 귀가 둔한 낮은 저음은 덜, 귀가 예민한 고음은 더 크게 칩니다. 같은 소리라도 RMS보다 " +
                     "2~3 정도 큰 숫자가 나오므로, 방식을 바꾸면 트레숄드와 목표 음량을 그만큼 다시 맞춰 주세요.");
            Section(p3, "볼륨 전환");
            smooth = p3.Add(new Check("부드러운 볼륨 전환 (추천)", S.SmoothVolume), Ui.P(0, 3, 0, 3), false);
            Hint(p3, "볼륨을 한 번에 바꾸지 않고 잘게 나눠 미끄러지듯 바꿔서, 볼륨이 바뀔 때의 '툭툭' 소리를 " +
                     "줄입니다. 볼륨이 실제로 움직이는 동안에만 조금 더 자주 계산하므로 평소 부담은 같습니다.");
            Section(p3, "소리 크기 보호");
            loudnessCap = p3.Add(new Check("말이 안 되게 큰 측정값은 믿지 않기 (추천)", S.LoudnessCap), Ui.P(0, 3, 0, 3), false);
            Hint(p3, "일부 게임은 볼륨을 줄여도 측정되는 소리가 그대로라서, 줄일수록 더 크게 계산됩니다. " +
                     "이 설정을 켜 두면 계산한 소리가 −5 LUFS(아주 시끄러운 음악 정도)보다 커도 그 이상은 믿지 " +
                     "않아서, 그런 앱을 0까지 내려 버리지 않습니다. 사운드 밸런서는 앱마다 처음 한 번 볼륨을 " +
                     "±1 dB 정도 살짝 흔들어 보고 그런 앱인지 알아내 기억하는데, 알아내는 동안(1~몇 분) 이 설정이 " +
                     "앱을 지켜 줍니다. 대신 −5 LUFS보다 큰 앱은 −5인 것처럼 덜 줄어듭니다.");
            Section(p3, "반응 지연 (자동 측정)");
            latencyLabel = p3.Add(new Txt("", Theme.F(10), Theme.Ink, Theme.Surface));
            ShowLatency();
            Hint(p3, "볼륨을 바꾼 뒤 그 변화가 소리 크기 측정에 나타나기까지 걸리는 시간입니다. PC마다 조금씩 " +
                     "달라서, 더킹이 볼륨을 크게 바꿀 때마다 자동으로 재서 맞춥니다. 정확할수록 크기 비례 " +
                     "더킹과 노멀라이즈가 앱 소리 크기를 더 정확히 판단합니다.", 6);
            p3.Add(new FlatButton("처음부터 다시 측정", Relearn, "secondary"), default(Padding), false);
            Section(p3, "실행");
            startup = p3.Add(new Check("Windows 로그인할 때 자동으로 실행", S.StartupEnabled), Ui.P(0, 3, 0, 3), false);
            background = p3.Add(new Check("창을 닫아도 트레이에서 계속 실행", S.BackgroundEnabled), Ui.P(0, 3, 0, 3), false);
            Hint(p3, "트레이 아이콘 메뉴에서 창을 다시 열거나 완전히 종료할 수 있습니다.");
            Section(p3, "음량 조절 제외");
            Hint(p3, "특정 앱이나 오디오 세션은 음량을 건드리지 않습니다. " +
                     "(조절 대상 앱 목록에 직접 넣은 앱은 그 설정이 우선합니다.)", 6, 0);
            p3.Add(new FlatButton("제외 목록 관리…", () => ExclusionDialogs.OpenManager(app, this), "secondary"), default(Padding), false);
            Section(p3, "문제 해결");
            p3.Add(new FlatButton("진단 로그 저장…", () => app.ExportDiagnosticLog(this), "secondary"), default(Padding), false);
            p3.Add(new Txt(AppInfo.Title, Theme.F(8), Theme.Muted, Theme.Surface), Ui.P(0, 18, 0, 0), false);

            Controls.Add(tabBar);
            Controls.Add(footer);
            ResumeLayout(false);
            Select(Math.Max(0, Math.Min(tab, pages.Count - 1)));
        }

        // ── building blocks ──
        VBox Page(string title)
        {
            int index = pages.Count;
            var tab = tabBar.Left(new Txt(title, Theme.F(10, true), Theme.Muted, Theme.Surface)
                                  { Padding = Ui.P(14, 6, 14, 8), Cursor = Cursors.Hand, Center = true }, Ui.P(0, 0, 4, 0));
            tab.Paint += (s, e) =>
            {
                if (index != current) return;
                using (var b = new SolidBrush(Theme.Accent)) e.Graphics.FillRectangle(b, 0, tab.Height - Theme.Px(3), tab.Width, Theme.Px(3));
            };
            tab.MouseUp += (s, e) => { if (e.Button == MouseButtons.Left && tab.ClientRectangle.Contains(e.Location)) Select(index); };
            tabs.Add(tab);
            var host = new ScrollHost(Theme.Surface) { Visible = false };
            host.Content.Padding = Ui.P(20, 14, 20, 14);
            pages.Add(host);
            Controls.Add(host);
            return host.Content;
        }

        void Select(int index)
        {
            current = index;
            for (int i = 0; i < pages.Count; i++)
            {
                pages[i].Visible = i == index;
                tabs[i].ForeColor = i == index ? Theme.Accent : Theme.Muted;
                tabs[i].Invalidate();
            }
            Relayout();
        }

        public void Relayout() { Lay.Pass(RelayoutNow); }

        void RelayoutNow()
        {
            int w = ClientSize.Width, h = ClientSize.Height;
            if (w <= 0 || h <= 0 || tabBar == null || pages.Count == 0) return;
            int th = tabBar.MeasureSize(w).Height;
            tabBar.SetBounds(0, 0, w, th);
            tabBar.DoLayout();
            int fh = footer.MeasureSize(w).Height;
            footer.SetBounds(0, h - fh, w, fh);
            footer.DoLayout();
            foreach (var p in pages) p.SetBounds(0, th, w, Math.Max(0, h - th - fh));
            pages[current].Relayout();
            tabBar.Invalidate(true);
            footer.Invalidate(true);
        }

        protected override void OnResize(EventArgs e) { base.OnResize(e); Relayout(); }
        protected override void OnShown(EventArgs e) { base.OnShown(e); Relayout(); }

        void Section(VBox parent, string title, bool first = false)
        {
            parent.Add(new Txt(title, Theme.F(10, true), Theme.Ink, Theme.Surface), Ui.P(0, first ? 0 : 16, 0, 6), false);
        }

        void Hint(VBox parent, string text, int below = 0, int above = 2)
        {
            parent.Add(Ui.Wrap(text), Ui.P(0, above, 0, below));
        }

        Spin NumRow(VBox parent, string label, string key, double lo, double hi, double step, string unit)
        {
            var row = parent.Add(new HBox(Theme.Surface), Ui.P(0, 3, 0, 3));
            row.Left(new Txt(label, Theme.F(10), Theme.Ink, Theme.Surface));
            row.Right(new Txt(unit, Theme.F(9), Theme.Muted, Theme.Surface) { MinWidth = Theme.Px(28) });
            return row.Right(new Spin(nums[key], lo, hi, step, v => nums[key] = v, 7), Ui.P(6, 0, 6, 0));
        }

        ComboBox CurveRow(VBox parent, string label, string value, Action<string> set)
        {
            var row = parent.Add(new HBox(Theme.Surface), Ui.P(0, 3, 0, 3));
            row.Left(new Txt(label, Theme.F(10), Theme.Ink, Theme.Surface));
            var box = row.Right(Ui.Combo(false, Theme.Px(290)));
            box.Font = Theme.F(9);
            foreach (string c in AppInfo.Curves) box.Items.Add(CurveNames[c]);
            box.SelectedIndex = Math.Max(0, Array.IndexOf(AppInfo.Curves, value));
            box.SelectedIndexChanged += (s, e) => set(AppInfo.Curves[box.SelectedIndex]);
            return box;
        }

        Check LayerBox(VBox parent, bool on, string title, string desc, Color color, out VBox extra)
        {
            var frame = parent.Add(new VBox(Theme.Surface) { BorderColor = Theme.Border, Padding = Ui.P(14, 12, 14, 12) }, Ui.P(0, 6, 0, 6));
            var chk = frame.Add(new Check(title, on, Theme.F(11, true), 18), default(Padding), false);
            frame.Add(Ui.Wrap(desc), Ui.P(26, 4, 0, 0));
            var inner = frame.Add(new VBox(Theme.Surface), Ui.P(26, 0, 0, 0));
            Action refresh = () =>
            {
                frame.BorderColor = chk.Checked ? color : Theme.Border;
                frame.BorderWidth = chk.Checked ? Math.Max(2, Theme.Px(2)) : 1;
                inner.Enabled = chk.Checked;
                frame.Invalidate();
            };
            chk.Changed += refresh;
            refresh();
            extra = inner;
            return chk;
        }

        // ── actions ──
        void ShowLatency()
        {
            string text = E.Latency != null && E.Latency.Learned > 0
                ? "지금 값: " + (E.LatencyS() * 1000).ToString("F0", CultureInfo.InvariantCulture) + " ms  (" + E.Latency.Learned + "번 측정해서 맞춤)"
                : "아직 측정 전 — 기본값 " + (E.DefaultLatency() * 1000).ToString("F0", CultureInfo.InvariantCulture) + " ms 사용 중";
            latencyLabel.Set(text, Theme.Ink);
        }

        void Relearn()
        {
            E.ResetLatency();
            app.SaveSettings();
            ShowLatency();
        }

        void Apply()
        {
            ValidateChildren();     // commit a number that is still being typed
            try { app.ConfigureStartup(startup.Checked); }
            catch (Exception error)
            {
                MessageBox.Show(this, error.Message, "자동 실행 설정 실패", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }
            var oldLayout = Tuple.Create(S.ActiveEnabled, S.ActiveStyle, S.AgcEnabled, S.MeasureMode);
            S.ActiveAttackMs = (int)nums["active_attack_ms"];
            S.ActiveReleaseMs = (int)nums["active_release_ms"];
            S.DuckFadeMs = (int)nums["duck_fade_ms"];
            S.RestoreFadeMs = (int)nums["restore_fade_ms"];
            S.ShortSoundIgnoreMs = (int)nums["short_sound_ignore_ms"];
            S.RestoreHoldMs = (int)nums["restore_hold_ms"];
            S.RestoreVolume = (int)nums["restore_volume"];
            S.DuckKneeDb = (int)nums["duck_knee_db"];
            S.AgcRelease = (int)nums["agc_release"];
            S.AgcMinVolume = (int)nums["agc_min_volume"];
            S.AgcGateDb = (int)nums["agc_gate_db"];
            S.DuckTriggerBoostDb = (int)nums["duck_trigger_boost_db"];
            S.AgcMasterBoostMaxDb = (int)nums["agc_master_boost_max_db"];
            S.ActiveEnabled = active.Checked;
            S.ActiveStyle = style.Value;
            S.AgcEnabled = agc.Checked;
            S.MeasureMode = measure.Value;
            S.SmoothVolume = smooth.Checked;
            S.LoudnessCap = loudnessCap.Checked;
            S.StartupEnabled = startup.Checked;
            S.BackgroundEnabled = background.Checked;
            S.RestoreMode = restoreMode.Value;
            S.DuckAttackCurve = attackCurve;
            S.DuckReleaseCurve = releaseCurve;
            S.AgcMasterBoost = masterBoost.Checked;
            app.SaveSettings();
            if (S.BackgroundEnabled) app.EnsureTray();
            else app.StopTray();
            Close();
            if (!oldLayout.Equals(Tuple.Create(S.ActiveEnabled, S.ActiveStyle, S.AgcEnabled, S.MeasureMode)))
            {
                app.BuildBody();
                if (E.Running)
                {
                    if (!E.AnyFeatureOn()) app.Stop();
                    else app.RestartIfRunning();
                }
            }
            if (!E.Running) app.SetStatus("설정을 저장했습니다.");
        }
    }
}
