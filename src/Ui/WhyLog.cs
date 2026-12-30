// "왜 줄었나요?": the talks that turned apps down, newest first. One control draws them all: 100 records would be 1000 controls.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Linq;
using System.Windows.Forms;

namespace SoundBalancer
{
    class LogView : Control, IMeasurable
    {
        readonly AudioEngine E;
        string shown;
        static int LineH { get { return Theme.Px(26); } }
        static int Pad { get { return Theme.Px(8); } }

        public LogView(AudioEngine e)
        {
            E = e;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Theme.Bg;
            AccessibleRole = AccessibleRole.List;
            AccessibleName = "줄인 기록";
            Look();
        }

        static int HeightOf(DuckRecord r) { return Math.Max(2, r.Most.Count) * LineH + 2 * Pad; }
        public Size MeasureSize(int width) { return new Size(width > 0 ? width : Theme.Px(600), LineH + Math.Max(LineH + 2 * Pad, E.DuckLog.Sum(r => HeightOf(r)))); }

        bool Now(DuckRecord r) { return E.Running && E.GateOn && E.Ducked > 0 && r == E.DuckLog[E.DuckLog.Count - 1]; }
        static string Who(DuckRecord r) { return string.Join(", ", r.By.Select(b => b == AppInfo.MicName ? "내 마이크" : AppInfo.Show(b))); }
        static string At(DuckRecord r) { return r.At.ToString("tt h:mm:ss", new CultureInfo("ko-KR")); }

        static string Length(double seconds)
        {
            int s = Math.Max(1, (int)Math.Round(seconds));
            return s < 60 ? s + "초" : s / 60 + "분" + (s % 60 > 0 ? " " + s % 60 + "초" : "");
        }

        string Cut(double by) { return by >= AppInfo.MaxGrDb - 0.1 ? "무음" : by.ToString("F0", CultureInfo.InvariantCulture) + " " + E.ChangeUnit(); }

        string Line(DuckRecord r)
        {
            return At(r) + "부터 " + Length(r.End - r.Start) + (Now(r) ? "째 " : " 동안 ") + Who(r) + "에서 소리가 나서, 줄인 앱은 " +
                   string.Join(", ", r.Most.OrderByDescending(m => m.Value).Select(m => AppInfo.Show(m.Key) + " (최대 " + Cut(m.Value) + ")")) + "입니다.";
        }

        /// <summary>The first line of the table as a sentence.</summary>
        public string TopLine() { return E.DuckLog.Count == 0 ? "아직 말소리 때문에 줄인 기록이 없습니다." : "맨 윗줄 읽는 법: " + Line(E.DuckLog[E.DuckLog.Count - 1]); }

        /// <summary>Draws anew if something changed; true: the height may have changed too.</summary>
        public bool Look()
        {
            int n = E.DuckLog.Count;
            string now = n == 0 ? "" : E.DuckLog[0].At.Ticks + "|" + n + "|" + Line(E.DuckLog[n - 1]);
            if (now == shown) return false;
            shown = now;
            AccessibleDescription = string.Join("\n", Enumerable.Reverse(E.DuckLog).Take(10).Select(r => Line(r)));
            Invalidate();
            return true;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(BackColor);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int gap = Theme.Px(12);
            int[] w = { Theme.Px(100), Theme.Px(140), Theme.Px(120), 0, Theme.Px(84), Theme.Px(70) };
            w[3] = Math.Max(Theme.Px(20), Width - w.Sum() - 5 * gap);
            var x = w.Select((v, i) => w.Take(i).Sum() + i * gap).ToArray();
            Action<int, int, string, Font, Color, bool> text = (col, y, s, font, color, right) => TextRenderer.DrawText(g, s, font, new Rectangle(x[col], y, w[col], LineH), color,
                TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | (right ? TextFormatFlags.Right : TextFormatFlags.Left));
            string[] heads = { "언제, 얼마 동안", "이 소리가 나서", "이 앱을 줄임", "가장 많이 줄인 순간", "줄인 양", "남은 볼륨" };
            for (int i = 0; i < 6; i++) text(i, 0, heads[i], Theme.F(9), Theme.Muted, i > 3);
            int top = LineH;
            using (var line = new Pen(Theme.Line)) using (var track = new SolidBrush(Theme.Track)) using (var bar = new SolidBrush(Theme.Level))
                foreach (var r in Enumerable.Reverse(E.DuckLog))
                {
                    int h = HeightOf(r);
                    if (top + h >= e.ClipRectangle.Top && top <= e.ClipRectangle.Bottom)
                    {
                        g.DrawLine(line, 0, top, Width, top);
                        text(0, top + Pad, At(r), Theme.F(10, true), Theme.Ink, false);
                        text(0, top + Pad + LineH, Now(r) ? "지금 " + Length(r.End - r.Start) + "째" : Length(r.End - r.Start), Theme.F(9), Theme.Muted, false);
                        text(1, top + Pad, Who(r), Theme.F(10, true), Theme.Ink, false);
                        int y = top + Pad;
                        foreach (var m in r.Most.OrderByDescending(m => m.Value))
                        {
                            text(2, y, AppInfo.Show(m.Key), Theme.F(10), Theme.Ink, false);
                            int bh = Theme.Px(10), by = y + (LineH - bh) / 2, bw = Math.Max(bh, (int)(w[3] * Math.Min(1, m.Value / 30)));
                            using (var p = Theme.Rounded(new Rectangle(x[3], by, w[3], bh), bh / 2)) g.FillPath(track, p);
                            using (var p = Theme.Rounded(new Rectangle(x[3], by, bw, bh), bh / 2)) g.FillPath(bar, p);
                            bool mute = m.Value >= AppInfo.MaxGrDb - 0.1;
                            text(4, y, mute ? "무음" : Cut(m.Value) + " 줄임", Theme.F(10, true), Theme.Ink, true);
                            text(5, y, (mute ? 0 : Math.Round(100 * Math.Pow(10, -m.Value / 20))).ToString("F0", CultureInfo.InvariantCulture) + "%", Theme.F(9.5f), Theme.Muted, true);
                            y += LineH;
                        }
                    }
                    top += h;
                }
        }
    }
}
