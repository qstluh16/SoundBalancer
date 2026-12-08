// Colours, fonts and the small custom controls the window is built from.
// Layout is done by two simple containers (VBox: stacked top to bottom, HBox: left/right/fill like Tk's pack),
// so wrapping text and DPI scaling behave predictably.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Windows.Forms;

namespace SoundBalancer
{
    static class Theme
    {
        // iOS system colors (light): grouped background, white cards, system blue / green / red / orange
        public static readonly Color Bg = H("#F2F2F7"), Surface = H("#FFFFFF"), RowBg = H("#F2F2F7"), Border = H("#E5E5EA");
        public static readonly Color Ink = H("#1C1C1E"), Muted = H("#6E6E73"), Faint = H("#AEAEB2"), Disabled = H("#C7C7CC");
        public static readonly Color Accent = H("#007AFF"), AccentHover = H("#0066D6"), AccentSoft = H("#E5F1FF");
        public static readonly Color Agc = H("#248A3D"), AgcSoft = H("#E3F7E8");
        public static readonly Color Danger = H("#FF3B30"), DangerHover = H("#D70015"), OkC = H("#34C759"), Warn = H("#FF9500");
        public static readonly Color Track = H("#E5E5EA"), ChipOff = H("#E5E5EA"), WarnSoft = H("#FFF4E5");
        public static readonly Color Fill = H("#EFEFF4"), FillHover = H("#E3E3E8");   // iOS gray button / pressed
        public const int CardRadius = 12;
        public const string FontName = "Malgun Gothic";
        public static float Scale = 1f;
        static readonly Dictionary<string, Font> fonts = new Dictionary<string, Font>();

        public static Color H(string hex) { return ColorTranslator.FromHtml(hex); }
        public static int Px(double v) { return (int)Math.Round(v * Scale); }

        public static Font F(float size, bool bold = false)
        {
            string key = size + (bold ? "b" : "");
            Font f;
            if (!fonts.TryGetValue(key, out f)) fonts[key] = f = new Font(FontName, size, bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Point);
            return f;
        }

        public static GraphicsPath Rounded(Rectangle r, int radius)
        {
            var path = new GraphicsPath();
            int d = Math.Max(1, Math.Min(radius * 2, Math.Min(r.Width, r.Height)));
            path.AddArc(r.X, r.Y, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }
    }

    interface IMeasurable { Size MeasureSize(int width); }    // width 0 = natural size
    interface ILayoutHost { void Relayout(); }

    static class Lay
    {
        // Boxes measure each child 2-3 times and nesting multiplies that: a resize took ~200 ms. Inside a pass each
        // box keeps what it measured per width; outside one nothing is kept, so a changed text is never stale.
        static int depth;
        public static int Gen;
        public static bool Caching { get { return depth > 0; } }
        public static void Pass(Action a)
        {
            if (depth++ == 0) Gen++;
            try { a(); } finally { depth--; }
        }

        public static int NaturalWidth(Control c)
        {
            var m = c as IMeasurable;
            return m != null ? m.MeasureSize(0).Width : c.Width;
        }

        public static int HeightFor(Control c, int width)
        {
            var m = c as IMeasurable;
            return m != null ? m.MeasureSize(width).Height : c.Height;
        }

        /// <summary>Something changed size: re-lay the smallest part that can absorb it.</summary>
        // measuring text is a slow GDI call and the same text is asked again and again; the answer depends only on
        // these inputs, so it can be kept for good (cleared now and then so it cannot grow without end)
        static readonly Dictionary<Tuple<string, Font, Size, TextFormatFlags>, Size> measured =
            new Dictionary<Tuple<string, Font, Size, TextFormatFlags>, Size>();
        public static Size Measure(string text, Font font, Size proposed, TextFormatFlags flags)
        {
            var key = Tuple.Create(text ?? "", font, proposed, flags);
            Size s;
            if (measured.TryGetValue(key, out s)) return s;
            if (measured.Count > 4000) measured.Clear();
            return measured[key] = TextRenderer.MeasureText(text, font, proposed, flags);
        }

        public static void Request(Control c) { Pass(() => RequestNow(c)); }

        static void RequestNow(Control c)
        {
            var box = c.Parent as Box;
            if (box != null && box.Width > 0 && box.MeasureSize(box.Width).Height == box.Height)
            {
                box.DoLayout();
                box.Invalidate();
                return;
            }
            for (Control p = c.Parent; p != null; p = p.Parent)
            {
                var host = p as ILayoutHost;
                if (host != null) { host.Relayout(); return; }
            }
        }
    }

    enum Side { Top, Left, Right, Fill }

    abstract class Box : Panel, IMeasurable
    {
        protected class Item
        {
            public Control C;
            public Side Side;
            public bool Fill = true;     // VBox: stretch to the full width
            public bool Top;             // HBox: align to the top instead of centring
            public bool Collapsed;
        }

        protected readonly List<Item> items = new List<Item>();
        public Color BorderColor = Color.Empty;
        public int BorderWidth = 1;
        public bool BorderTopOnly, BorderBottomOnly;

        protected Box()
        {
            DoubleBuffered = true;
            SetStyle(ControlStyles.ResizeRedraw, true);
        }

        protected Item AddItem(Control c, Side side, Padding margin)
        {
            c.Margin = margin;
            var item = new Item { C = c, Side = side };
            items.Add(item);
            Controls.Add(c);
            return item;
        }

        public void SetCollapsed(Control c, bool collapsed)
        {
            foreach (var i in items.Where(i => i.C == c)) i.Collapsed = collapsed;
            c.Visible = !collapsed;
        }

        public void ClearItems()
        {
            foreach (var i in items) i.C.Dispose();
            items.Clear();
            Controls.Clear();
        }

        int cacheGen = -1;
        readonly Dictionary<int, Size> cache = new Dictionary<int, Size>();

        public Size MeasureSize(int width)
        {
            if (!Lay.Caching) return Measure(width);
            if (cacheGen != Lay.Gen) { cache.Clear(); cacheGen = Lay.Gen; }
            Size s;
            if (!cache.TryGetValue(width, out s)) cache[width] = s = Measure(width);
            return s;
        }

        protected abstract Size Measure(int width);
        // we place the children ourselves: without this WinForms re-ran its own layout on every child moved
        public void DoLayout() { SuspendLayout(); try { Arrange(); } finally { ResumeLayout(false); } }
        protected abstract void Arrange();

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (BorderColor.IsEmpty) return;
            var g = e.Graphics;
            using (var pen = new Pen(BorderColor, BorderWidth))
            {
                pen.Alignment = PenAlignment.Inset;
                if (BorderTopOnly) g.DrawLine(pen, 0, 0, Width, 0);
                else if (BorderBottomOnly) g.DrawLine(pen, 0, Height - 1, Width, Height - 1);
                else
                {
                    // a card: iOS-style rounded corners (the corners show the parent's background)
                    g.Clear(Parent != null ? Parent.BackColor : Theme.Bg);
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    using (var path = Theme.Rounded(new Rectangle(0, 0, Width - BorderWidth, Height - BorderWidth), Theme.Px(Theme.CardRadius)))
                    using (var brush = new SolidBrush(BackColor))
                    {
                        g.FillPath(brush, path);
                        g.DrawPath(pen, path);
                    }
                }
            }
        }
    }

    class VBox : Box
    {
        public VBox(Color bg) { BackColor = bg; }

        public T Add<T>(T c, Padding margin = default(Padding), bool fill = true) where T : Control
        {
            AddItem(c, Side.Top, margin).Fill = fill;
            return c;
        }

        int ChildWidth(Item i, int inner)
        {
            var m = i.C.Margin;
            return i.Fill ? inner - m.Horizontal : Math.Min(Lay.NaturalWidth(i.C), inner - m.Horizontal);
        }

        protected override Size Measure(int width)
        {
            int inner = width > 0 ? width - Padding.Horizontal : 0;
            int h = Padding.Vertical, w = 0;
            foreach (var i in items)
            {
                if (i.Collapsed) continue;
                var m = i.C.Margin;
                int nat = Lay.NaturalWidth(i.C);
                int cw = inner > 0 ? ChildWidth(i, inner) : nat;
                h += m.Vertical + Lay.HeightFor(i.C, Math.Max(1, cw));
                w = Math.Max(w, nat + m.Horizontal);
            }
            return new Size(width > 0 ? width : w + Padding.Horizontal, h);
        }

        protected override void Arrange()
        {
            int inner = ClientSize.Width - Padding.Horizontal;
            int y = Padding.Top;
            foreach (var i in items)
            {
                if (i.Collapsed) continue;
                var m = i.C.Margin;
                int cw = Math.Max(0, ChildWidth(i, inner));
                int ch = Lay.HeightFor(i.C, Math.Max(1, cw));
                i.C.SetBounds(Padding.Left + m.Left, y + m.Top, cw, ch);
                var b = i.C as Box;
                if (b != null) b.DoLayout();
                y += m.Vertical + ch;
            }
        }
    }

    class HBox : Box
    {
        public HBox(Color bg) { BackColor = bg; }

        public new T Left<T>(T c, Padding margin = default(Padding), bool top = false) where T : Control { AddItem(c, Side.Left, margin).Top = top; return c; }
        public new T Right<T>(T c, Padding margin = default(Padding), bool top = false) where T : Control { AddItem(c, Side.Right, margin).Top = top; return c; }
        public T Fill<T>(T c, Padding margin = default(Padding), bool top = false) where T : Control { AddItem(c, Side.Fill, margin).Top = top; return c; }

        int FixedWidth()
        {
            return items.Where(i => !i.Collapsed && i.Side != Side.Fill).Sum(i => Lay.NaturalWidth(i.C) + i.C.Margin.Horizontal);
        }

        protected override Size Measure(int width)
        {
            int inner = width > 0 ? width - Padding.Horizontal : 0;
            int fixedW = FixedWidth();
            int h = 0, w = fixedW;
            foreach (var i in items)
            {
                if (i.Collapsed) continue;
                var m = i.C.Margin;
                int cw;
                if (i.Side == Side.Fill)
                {
                    int nat = Lay.NaturalWidth(i.C);
                    cw = inner > 0 ? Math.Max(1, inner - fixedW - m.Horizontal) : nat;
                    w += nat + m.Horizontal;
                }
                else cw = Lay.NaturalWidth(i.C);
                h = Math.Max(h, Lay.HeightFor(i.C, cw) + m.Vertical);
            }
            return new Size(width > 0 ? width : w + Padding.Horizontal, h + Padding.Vertical);
        }

        protected override void Arrange()
        {
            int innerH = ClientSize.Height - Padding.Vertical;
            int x = Padding.Left, xr = ClientSize.Width - Padding.Right;
            Action<Item, int, int> place = (i, left, w) =>
            {
                var m = i.C.Margin;
                int h = Lay.HeightFor(i.C, Math.Max(1, w));
                int y = i.Top ? Padding.Top + m.Top : Padding.Top + m.Top + Math.Max(0, (innerH - m.Vertical - h) / 2);
                i.C.SetBounds(left, y, Math.Max(0, w), h);
                var b = i.C as Box;
                if (b != null) b.DoLayout();
            };
            foreach (var i in items.Where(i => !i.Collapsed && i.Side == Side.Left))
            {
                int w = Lay.NaturalWidth(i.C);
                place(i, x + i.C.Margin.Left, w);
                x += w + i.C.Margin.Horizontal;
            }
            foreach (var i in items.Where(i => !i.Collapsed && i.Side == Side.Right))
            {
                int w = Lay.NaturalWidth(i.C);
                xr -= i.C.Margin.Right + w;
                place(i, xr, w);
                xr -= i.C.Margin.Left;
            }
            foreach (var i in items.Where(i => !i.Collapsed && i.Side == Side.Fill))
            {
                var m = i.C.Margin;
                place(i, x + m.Left, Math.Max(0, xr - x - m.Horizontal));
            }
        }
    }

    /// <summary>Thin scrollbar like the Python build's (no arrows).</summary>
    class ThinScrollBar : Control
    {
        public int Maximum = 1, Page = 1, Value;
        public event Action<int> Scrolled;
        int dragOffset = -1;
        bool hover;

        public ThinScrollBar()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Theme.Bg;
        }

        Rectangle Thumb()
        {
            int track = Height;
            int h = Math.Max(Theme.Px(30), (int)((long)track * Page / Math.Max(1, Maximum)));
            int range = Math.Max(1, Maximum - Page);
            int y = (int)((long)(track - h) * Value / range);
            return new Rectangle(Theme.Px(1), y, Width - Theme.Px(2), h);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(Parent != null ? Parent.BackColor : BackColor);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (var brush = new SolidBrush(hover || dragOffset >= 0 ? Theme.H("#AEAEB2") : Theme.H("#C7C7CC")))
            using (var path = Theme.Rounded(Thumb(), Width / 2))
                e.Graphics.FillPath(brush, path);
        }

        void SetValueFromY(int y)
        {
            var t = Thumb();
            int range = Math.Max(1, Maximum - Page);
            int v = (int)((long)(y - dragOffset) * range / Math.Max(1, Height - t.Height));
            v = Math.Max(0, Math.Min(range, v));
            if (v != Value) { Value = v; Invalidate(); if (Scrolled != null) Scrolled(v); }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            var t = Thumb();
            if (t.Contains(e.Location)) dragOffset = e.Y - t.Y;
            else
            {
                int v = Math.Max(0, Math.Min(Maximum - Page, Value + (e.Y < t.Y ? -Page : Page)));
                if (v != Value) { Value = v; Invalidate(); if (Scrolled != null) Scrolled(v); }
            }
        }

        protected override void OnMouseMove(MouseEventArgs e) { if (dragOffset >= 0) SetValueFromY(e.Y); }
        protected override void OnMouseUp(MouseEventArgs e) { dragOffset = -1; Invalidate(); }
        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); }
    }

    /// <summary>A vertically scrolling area holding one VBox; the scrollbar shows only when needed.</summary>
    class ScrollHost : Panel, ILayoutHost
    {
        public readonly VBox Content;
        readonly ThinScrollBar bar = new ThinScrollBar();
        int offset;

        public ScrollHost(Color bg)
        {
            BackColor = bg;
            DoubleBuffered = true;
            Content = new VBox(bg);
            Controls.Add(Content);
            Controls.Add(bar);
            bar.Visible = false;
            bar.Scrolled += v => { offset = v; Content.Top = -offset; };
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            Relayout();
        }

        public void Relayout() { Lay.Pass(RelayoutNow); }

        const int WM_SETREDRAW = 0x000B;
        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, IntPtr l);

        void RelayoutNow()
        {
            if (ClientSize.Width <= 0 || ClientSize.Height <= 0) return;
            int barW = Theme.Px(8);
            int w = ClientSize.Width;
            int h = Content.MeasureSize(w).Height;
            bool need = h > ClientSize.Height;
            if (need)
            {
                w = ClientSize.Width - barW - Theme.Px(2);
                h = Content.MeasureSize(w).Height;
                need = h > ClientSize.Height;
                if (!need) { w = ClientSize.Width; h = Content.MeasureSize(w).Height; }
            }
            offset = Math.Max(0, Math.Min(offset, h - ClientSize.Height));
            Content.SetBounds(0, -offset, w, h);
            // moving ~100 child windows with drawing on made each one copy and repaint itself at once (most of a
            // resize step); with it off they just move, and the Invalidate below paints the column once
            bool hidden = Content.IsHandleCreated;
            if (hidden) SendMessage(Content.Handle, WM_SETREDRAW, IntPtr.Zero, IntPtr.Zero);
            try { Content.DoLayout(); }
            finally { if (hidden) SendMessage(Content.Handle, WM_SETREDRAW, (IntPtr)1, IntPtr.Zero); }
            bar.Visible = need;
            if (need)
            {
                bar.SetBounds(ClientSize.Width - barW, 0, barW, ClientSize.Height);
                bar.Maximum = h;
                bar.Page = ClientSize.Height;
                bar.Value = offset;
                bar.Invalidate();
            }
            Content.Invalidate(true);
        }

        public void ScrollBy(int delta)
        {
            if (!bar.Visible) return;
            int v = Math.Max(0, Math.Min(Content.Height - ClientSize.Height, offset + delta));
            if (v == offset) return;
            offset = v;
            Content.Top = -offset;
            bar.Value = offset;
            bar.Invalidate();
        }

        public void ScrollTop() { offset = 0; Content.Top = 0; bar.Value = 0; bar.Invalidate(); }
    }

    /// <summary>Text label: single line or wrapping, optionally a rounded pill; clickable.</summary>
    class Txt : Control, IMeasurable
    {
        public bool Wrap;
        public int MinWidth;
        public int Radius;
        public bool Center;

        public Txt(string text, Font font, Color fg, Color bg, bool wrap = false)
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
            Text = text;
            Font = font;
            ForeColor = fg;
            BackColor = bg;
            Wrap = wrap;
        }

        TextFormatFlags Flags
        {
            get
            {
                var f = TextFormatFlags.NoPrefix | (Center ? TextFormatFlags.HorizontalCenter : TextFormatFlags.Left);
                return Wrap ? f | TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl
                            : f | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter;
            }
        }

        public Size MeasureSize(int width)
        {
            string t = string.IsNullOrEmpty(Text) ? " " : Text;
            if (Wrap && width > 0)
            {
                var sz = Lay.Measure(t, Font, new Size(Math.Max(1, width - Padding.Horizontal), int.MaxValue), Flags);
                return new Size(width, sz.Height + Padding.Vertical);
            }
            var s = Lay.Measure(t, Font, Size.Empty, TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
            if (Wrap) s.Width = Math.Min(s.Width, Theme.Px(560));
            return new Size(Math.Max(MinWidth, s.Width + Padding.Horizontal), s.Height + Padding.Vertical);
        }

        public void Set(string text, Color fg)
        {
            if (Text == text && ForeColor == fg) return;
            bool resize = Text != text;
            Size before = resize && Width > 0 ? MeasureSize(Wrap ? Width : 0) : Size.Empty;
            Text = text;
            ForeColor = fg;
            Invalidate();
            if (resize && Width > 0)
            {
                Size after = MeasureSize(Wrap ? Width : 0);
                if (after != before || (!Wrap && after.Width != Width)) Lay.Request(this);
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            Color parentBg = Parent != null ? Parent.BackColor : BackColor;
            if (Radius > 0)
            {
                g.Clear(parentBg);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using (var brush = new SolidBrush(BackColor))
                using (var path = Theme.Rounded(new Rectangle(0, 0, Width - 1, Height - 1), Radius))
                    g.FillPath(brush, path);
            }
            else g.Clear(BackColor);
            var r = new Rectangle(Padding.Left, Padding.Top, Width - Padding.Horizontal, Height - Padding.Vertical);
            Color fg = Enabled ? ForeColor : Theme.Disabled;
            TextRenderer.DrawText(g, Text, Font, r, fg, Flags);
            base.OnPaint(e);    // raises Paint (used for extra decoration such as the selected tab's underline)
        }

        protected override void OnEnabledChanged(EventArgs e) { base.OnEnabledChanged(e); Invalidate(); }
    }

    class FlatButton : Control, IMeasurable
    {
        static readonly Dictionary<string, Color[]> Kinds = new Dictionary<string, Color[]> {
            { "primary", new[] { Theme.Accent, Color.White, Theme.AccentHover } },
            { "danger", new[] { Theme.Danger, Color.White, Theme.DangerHover } },
            { "secondary", new[] { Theme.Fill, Theme.Accent, Theme.FillHover } },
            { "soft", new[] { Theme.AccentSoft, Theme.Accent, Theme.H("#D4E7FF") } },
            { "ghost", new[] { Theme.Surface, Theme.Accent, Theme.Fill } } };
        Color bg, fg, hoverBg;
        readonly Color? ghostBg;
        bool hover;
        public Action Command;

        public FlatButton(string text, Action command, string kind = "secondary", Font font = null, int padx = 14, int pady = 6, Color? ghostBg = null)
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            Text = text;
            Command = command;
            Font = font ?? Theme.F(10);
            Padding = new Padding(Theme.Px(padx), Theme.Px(pady), Theme.Px(padx), Theme.Px(pady));
            Cursor = Cursors.Hand;
            this.ghostBg = ghostBg;
            SetKind(kind);
        }

        public void SetKind(string kind, string text = null)
        {
            var c = Kinds[kind];
            bg = kind == "ghost" && ghostBg.HasValue ? ghostBg.Value : c[0];
            fg = c[1];
            hoverBg = c[2];
            if (text != null && text != Text) { Text = text; Lay.Request(this); }
            Invalidate();
        }

        public Size MeasureSize(int width)
        {
            var s = Lay.Measure(Text, Font, Size.Empty, TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
            return new Size(s.Width + Padding.Horizontal, s.Height + Padding.Vertical);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(Parent != null ? Parent.BackColor : Theme.Surface);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Color fill = Enabled ? (hover ? hoverBg : bg) : Color.FromArgb(120, bg);
            using (var brush = new SolidBrush(fill))
            using (var path = Theme.Rounded(new Rectangle(0, 0, Width - 1, Height - 1), Theme.Px(10)))
                g.FillPath(brush, path);
            TextRenderer.DrawText(g, Text, Font, ClientRectangle, Enabled ? fg : Theme.Disabled,
                TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }

        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); }
        protected override void OnEnabledChanged(EventArgs e) { base.OnEnabledChanged(e); Invalidate(); }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button == MouseButtons.Left && Enabled && ClientRectangle.Contains(e.Location) && Command != null) Command();
        }
    }

    /// <summary>On/off control drawn as an iOS switch (green track, white knob). Same API as a check box.</summary>
    class Check : Control, IMeasurable
    {
        bool isChecked;
        public event Action Changed;
        readonly int box;

        public Check(string text, bool value, Font font = null, int boxSize = 16)
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            Text = text;
            isChecked = value;
            Font = font ?? Theme.F(10);
            box = Theme.Px(boxSize * 1.3);     // switch height; width is about 1.65x (iOS 51 x 31)
            Cursor = Cursors.Hand;
        }

        int SwitchW { get { return (int)Math.Round(box * 1.65); } }

        public bool Checked
        {
            get { return isChecked; }
            set { if (value == isChecked) return; isChecked = value; Invalidate(); if (Changed != null) Changed(); }
        }

        public Size MeasureSize(int width)
        {
            var s = Lay.Measure(Text, Font, Size.Empty, TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
            int gap = string.IsNullOrEmpty(Text) ? 0 : Theme.Px(8);
            return new Size(SwitchW + gap + (string.IsNullOrEmpty(Text) ? 0 : s.Width), Math.Max(box, s.Height) + Theme.Px(4));
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(Parent != null ? Parent.BackColor : Theme.Surface);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var r = new Rectangle(0, (Height - box) / 2, SwitchW - 1, box - 1);
            Color track = isChecked ? Theme.OkC : Theme.Track;
            if (!Enabled) track = Color.FromArgb(110, track);
            using (var path = Theme.Rounded(r, box / 2))
            using (var brush = new SolidBrush(track))
                g.FillPath(brush, path);
            int pad = Math.Max(2, box / 14), knob = box - 1 - pad * 2;
            var k = new Rectangle(isChecked ? r.Right - pad - knob : r.X + pad, r.Y + pad, knob, knob);
            using (var shadow = new SolidBrush(Color.FromArgb(40, 0, 0, 0)))
                g.FillEllipse(shadow, k.X, k.Y + Math.Max(1, box / 20), k.Width, k.Height);
            using (var brush = new SolidBrush(Enabled ? Color.White : Theme.H("#F7F7F7")))
                g.FillEllipse(brush, k);
            if (!string.IsNullOrEmpty(Text))
                TextRenderer.DrawText(g, Text, Font, new Rectangle(SwitchW + Theme.Px(8), 0, Width - SwitchW - Theme.Px(8), Height),
                    Enabled ? Theme.Ink : Theme.Faint, TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter);
        }

        protected override void OnEnabledChanged(EventArgs e) { base.OnEnabledChanged(e); Invalidate(); }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button == MouseButtons.Left && Enabled && ClientRectangle.Contains(e.Location)) Checked = !Checked;
        }
    }

    class RadioGroup
    {
        string value;
        public readonly List<Radio> Members = new List<Radio>();
        public event Action Changed;
        public RadioGroup(string value) { this.value = value; }
        public string Value
        {
            get { return value; }
            set
            {
                if (value == this.value) return;
                this.value = value;
                foreach (var r in Members) r.Invalidate();
                if (Changed != null) Changed();
            }
        }
    }

    class Radio : Control, IMeasurable
    {
        readonly RadioGroup group;
        readonly string value;

        public Radio(RadioGroup group, string value, string text)
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            this.group = group;
            this.value = value;
            Text = text;
            Font = Theme.F(10);
            Cursor = Cursors.Hand;
            group.Members.Add(this);
        }

        int Dot { get { return Theme.Px(16); } }

        public Size MeasureSize(int width)
        {
            var s = Lay.Measure(Text, Font, Size.Empty, TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
            return new Size(Dot + Theme.Px(7) + s.Width, Math.Max(Dot, s.Height) + Theme.Px(4));
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(Parent != null ? Parent.BackColor : Theme.Surface);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var r = new Rectangle(0, (Height - Dot) / 2, Dot - 1, Dot - 1);
            bool on = group.Value == value;
            if (on)
            {
                using (var brush = new SolidBrush(Enabled ? Theme.Accent : Color.FromArgb(110, Theme.Accent))) g.FillEllipse(brush, r);
                using (var pen = new Pen(Color.White, Math.Max(1.6f, Dot / 9f)) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                    g.DrawLines(pen, new[] { new PointF(r.X + Dot * 0.28f, r.Y + Dot * 0.52f), new PointF(r.X + Dot * 0.44f, r.Y + Dot * 0.67f),
                                             new PointF(r.X + Dot * 0.73f, r.Y + Dot * 0.35f) });
            }
            else
                using (var pen = new Pen(Enabled ? Theme.Disabled : Theme.Track, Theme.Scale * 1.5f)) g.DrawEllipse(pen, r);
            TextRenderer.DrawText(g, Text, Font, new Rectangle(Dot + Theme.Px(7), 0, Width - Dot - Theme.Px(7), Height),
                Enabled ? Theme.Ink : Theme.Faint, TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter);
        }

        protected override void OnEnabledChanged(EventArgs e) { base.OnEnabledChanged(e); Invalidate(); }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button == MouseButtons.Left && Enabled && ClientRectangle.Contains(e.Location)) group.Value = value;
        }
    }

    /// <summary>Level bar (−60…0 dB) with threshold marker and a gain-reduction strip.</summary>
    class Meter : Control
    {
        readonly bool showGr;
        double level = AppInfo.MeterFloorDb, gr;
        double? threshold;
        string drawn;

        public Meter(int height, Color bg, bool showGr = true)
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            Height = height;
            BackColor = bg;
            this.showGr = showGr;
        }

        static double X(double db, int width)
        {
            return Math.Max(0.0, Math.Min(1.0, (db - AppInfo.MeterFloorDb) / -AppInfo.MeterFloorDb)) * width;
        }

        public void SetValues(double levelDb, double? thresholdDb, double grDb)
        {
            level = levelDb;
            threshold = thresholdDb;
            gr = grDb;
            // redraw only when something visible changed (a fifth of a dB)
            string key = Math.Round(levelDb * 5) + "|" + thresholdDb + "|" + Math.Round(grDb * 5);
            if (key == drawn) return;
            drawn = key;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(BackColor);
            int w = Width, h = Height;
            int barH = (int)(h * (showGr ? 0.6 : 1.0));
            using (var track = new SolidBrush(Theme.Track)) g.FillRectangle(track, 0, 0, w, barH);
            bool over = threshold.HasValue && level > threshold.Value;
            using (var lv = new SolidBrush(over ? Theme.Warn : Theme.OkC)) g.FillRectangle(lv, 0, 0, (int)X(level, w), barH);
            if (threshold.HasValue)
            {
                int tx = (int)X(threshold.Value, w);
                using (var ink = new SolidBrush(Theme.Ink)) g.FillRectangle(ink, tx - 1, 0, Math.Max(2, Theme.Px(2)), barH);
            }
            if (showGr)
            {
                int gy = barH + Math.Max(2, (int)(h * 0.12));
                using (var track = new SolidBrush(Theme.Track)) g.FillRectangle(track, 0, gy, w, h - gy);
                int grW = (int)(Math.Min(1.0, gr / 24.0) * w);
                using (var red = new SolidBrush(Theme.Danger)) g.FillRectangle(red, w - grW, gy, grW, h - gy);
            }
        }
    }

    /// <summary>Number box that reports every committed change.</summary>
    class Spin : NumericUpDown
    {
        readonly Action<double> onChange;

        public Spin(double value, double lo, double hi, double step, Action<double> onChange, int chars = 5)
        {
            DecimalPlaces = step < 1 ? 1 : 0;
            Minimum = (decimal)lo;
            Maximum = (decimal)hi;
            Increment = (decimal)step;
            Value = (decimal)Math.Max(lo, Math.Min(hi, value));
            Font = Theme.F(10);
            TextAlign = HorizontalAlignment.Center;
            BorderStyle = BorderStyle.FixedSingle;
            Width = Theme.Px(chars * 9 + 30);
            this.onChange = onChange;
            ValueChanged += (s, e) => { if (this.onChange != null) this.onChange((double)Value); };
        }

        public void SetValue(double v) { Value = (decimal)Math.Max((double)Minimum, Math.Min((double)Maximum, v)); }

        /// <summary>Boxes that only take values up to 0 (dB / LUFS levels): there a typed positive number means the
        /// negative one, so "20" is read as −20 instead of being clamped to 0.</summary>
        public bool NegativeOnly { get { return Maximum <= 0 && Minimum < 0; } }

        /// <summary>The number typed in the box (with the minus added where only negative values make sense).</summary>
        static bool ParseTyped(string text, bool negativeOnly, out double value)
        {
            return Config.ParseTyped(text, negativeOnly, System.Globalization.CultureInfo.CurrentCulture, out value);
        }

        /// <summary>A typed number takes effect as soon as it is a valid value. Windows only commits it when the box
        /// loses focus, and clicking our own buttons does not take the focus away, so a typed value used to wait
        /// until something else was clicked (it looked like it only applied after stop / start).</summary>
        protected override void OnTextChanged(EventArgs e)
        {
            base.OnTextChanged(e);
            if (!UserEdit) return;
            double d;
            if (NegativeOnly && ParseTyped(Text, false, out d) && d > 0)
            {
                // a level box: show the minus as soon as a positive number is typed ("20" -> "-20"), caret at the end
                ChangingText = true;
                Text = "-" + Text.Trim().TrimStart('+');
                Select(Text.Length, 0);
                return;                  // setting Text came back through here with the negative number
            }
            if (onChange == null) return;
            if (ParseTyped(Text, NegativeOnly, out d) && d >= (double)Minimum && d <= (double)Maximum)
                onChange(d);
        }

        /// <summary>When the typed number is committed (Enter, leaving the box), show the minus that was added.</summary>
        protected override void ValidateEditText()
        {
            double d;
            if (UserEdit && NegativeOnly && ParseTyped(Text, false, out d) && d > 0)
            {
                ChangingText = true;     // our own text change, not typing
                Text = (-d).ToString(System.Globalization.CultureInfo.CurrentCulture);
            }
            base.ValidateEditText();
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode == Keys.Enter) { ValidateEditText(); e.Handled = e.SuppressKeyPress = true; }
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            if (Focused) base.OnMouseWheel(e);   // only change the number while editing it
        }
    }

    /// <summary>Ratio box: 1 … 10 in half steps, then one more step up is ∞ (a limiter). ∞ is saved as
    /// Dsp.LimiterRatio, which the Python build also accepts.</summary>
    class RatioSpin : Spin
    {
        const decimal InfinityStep = 10.5m;

        public RatioSpin(double ratio, Action<double> onChange)
            : base(ratio > Dsp.LimiterAbove ? (double)InfinityStep : ratio, 1, (double)InfinityStep, 0.5,
                   v => onChange(v > Dsp.LimiterAbove ? Dsp.LimiterRatio : v))
        {
            UpdateEditText();
        }

        protected override void UpdateEditText()
        {
            // ChangingText: our own text change, not typing (otherwise reading Value re-validates and loops)
            if (Value > (decimal)Dsp.LimiterAbove) { ChangingText = true; Text = "∞"; }
            else base.UpdateEditText();
        }

        protected override void ValidateEditText()
        {
            string t = (Text ?? "").Trim().ToLowerInvariant();
            double d;
            if (t == "∞" || t == "inf" || t == "무한" ||
                (double.TryParse(t, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.CurrentCulture, out d) && d > Dsp.LimiterAbove))
            {
                UserEdit = false;
                Value = InfinityStep;
                UpdateEditText();
            }
            else base.ValidateEditText();
        }
    }

    /// <summary>Mouse wheel scrolls the scroll area under the pointer (not whatever has focus).</summary>
    class WheelFilter : IMessageFilter
    {
        public bool PreFilterMessage(ref Message m)
        {
            if (m.Msg != 0x020A) return false;    // WM_MOUSEWHEEL
            var pos = Cursor.Position;
            IntPtr hwnd = Native.WindowFromPoint(new POINT { X = pos.X, Y = pos.Y });
            Control c = Control.FromChildHandle(hwnd);
            int delta = (short)(((long)m.WParam >> 16) & 0xFFFF);
            for (Control x = c; x != null; x = x.Parent)
            {
                // a closed combo box scrolls the page: otherwise scrolling past one silently changed its choice
                if ((x is NumericUpDown && x.ContainsFocus) || (x is ComboBox && ((ComboBox)x).DroppedDown) ||
                    x is ListBox || x is RichTextBox || x is TextBoxBase) return false;
                var host = x as ScrollHost;
                if (host != null)
                {
                    host.ScrollBy(-delta / 120 * Theme.Px(60) + (delta % 120 != 0 ? -Math.Sign(delta) * Theme.Px(20) : 0));
                    return true;
                }
            }
            return false;
        }
    }

    /// <summary>Clicking anywhere that is not a text box ends editing: our panels, labels and buttons never take the
    /// focus, so the caret used to stay in the last number box until another box was clicked.</summary>
    class ClickAwayFilter : IMessageFilter
    {
        public bool PreFilterMessage(ref Message m)
        {
            if (m.Msg != 0x0201 && m.Msg != 0x0204) return false;   // WM_LBUTTONDOWN, WM_RBUTTONDOWN
            Control c = Control.FromChildHandle(m.HWnd);
            if (c == null) return false;     // e.g. a combo box's open list (its own window): leave it alone
            for (Control x = c; x != null; x = x.Parent)
                if (x is UpDownBase || x is TextBoxBase || x is ComboBox || x is ListBox) return false;
            var form = c.FindForm();
            if (form == null) return false;
            var active = form.ActiveControl;
            while (active is ContainerControl && ((ContainerControl)active).ActiveControl != null)
                active = ((ContainerControl)active).ActiveControl;
            if (active is UpDownBase || active is TextBoxBase || active is ComboBox || (active != null && active.Parent is UpDownBase))
                form.ActiveControl = null;   // leaving the box also commits the typed number
            return false;                    // the click itself still goes through
        }
    }

    static class Ui
    {
        public static object After(int ms, Action action)
        {
            var t = new Timer { Interval = Math.Max(1, ms) };
            t.Tick += (s, e) => { t.Stop(); t.Dispose(); action(); };
            t.Start();
            return t;
        }

        public static void Cancel(object job)
        {
            var t = job as Timer;
            if (t != null) { t.Stop(); t.Dispose(); }
        }

        public static Padding P(double l, double t, double r, double b)
        {
            return new Padding(Theme.Px(l), Theme.Px(t), Theme.Px(r), Theme.Px(b));
        }

        public static Txt Label(string text, float size = 9, Color? fg = null, Color? bg = null, bool bold = false, bool wrap = false)
        {
            return new Txt(text, Theme.F(size, bold), fg ?? Theme.Muted, bg ?? Theme.Surface, wrap);
        }

        public static Txt Wrap(string text, Color? bg = null, Color? fg = null, float size = 9)
        {
            return new Txt(text, Theme.F(size), fg ?? Theme.Muted, bg ?? Theme.Surface, true);
        }

        public static ComboBox Combo(bool editable, int widthPx = 0)
        {
            var box = new ComboBox
            {
                DropDownStyle = editable ? ComboBoxStyle.DropDown : ComboBoxStyle.DropDownList,
                Font = Theme.F(10),
                FlatStyle = FlatStyle.Flat,
                IntegralHeight = false,
                MaxDropDownItems = 16,
            };
            if (widthPx > 0) box.Width = widthPx;
            if (editable)
            {
                // Windows selects (highlights) the whole text whenever the box gets focus or a choice is made,
                // which looked like the box was stuck pressed. Put the caret at the end instead.
                Action unselect = () =>
                {
                    if (!box.IsHandleCreated) return;
                    box.BeginInvoke(new Action(() => { if (!box.IsDisposed) box.Select(box.Text.Length, 0); }));
                };
                box.GotFocus += (s, e) => unselect();
                // Windows also selects it whenever the box is resized (every layout pass) or first created
                box.Resize += (s, e) => unselect();
                box.HandleCreated += (s, e) => unselect();
                box.SelectedIndexChanged += (s, e) => unselect();
                box.DropDownClosed += (s, e) => unselect();
            }
            else
            {
                // drawn by us so the closed box shows its choice without the blue "focused" highlight
                box.DrawMode = DrawMode.OwnerDrawFixed;
                box.ItemHeight = TextRenderer.MeasureText("가", box.Font).Height + Theme.Px(4);
                box.DrawItem += (s, e) =>
                {
                    bool edit = (e.State & DrawItemState.ComboBoxEdit) != 0;
                    bool selected = !edit && (e.State & DrawItemState.Selected) != 0;
                    Color bg = selected ? Theme.Accent : (box.Enabled ? Color.White : Theme.H("#F2F4F7"));
                    Color fg = selected ? Color.White : (box.Enabled ? Theme.Ink : Theme.Disabled);
                    using (var brush = new SolidBrush(bg)) e.Graphics.FillRectangle(brush, e.Bounds);
                    if (e.Index >= 0)
                        TextRenderer.DrawText(e.Graphics, box.GetItemText(box.Items[e.Index]), box.Font,
                            new Rectangle(e.Bounds.X + Theme.Px(3), e.Bounds.Y, e.Bounds.Width - Theme.Px(3), e.Bounds.Height), fg,
                            TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
                };
            }
            return box;
        }

        /// <summary>(left, top, right, bottom) of the usable area of the monitor the window is on.</summary>
        public static Rectangle WorkArea(Control c)
        {
            try { return Screen.FromControl(c).WorkingArea; }
            catch { return Screen.PrimaryScreen.WorkingArea; }
        }

        /// <summary>Size a dialog and centre it on its owner, kept inside the owner's monitor.</summary>
        public static void CenterOn(Form dialog, Form owner, int width, int height)
        {
            var area = WorkArea(owner);
            width = Math.Min(width, area.Width - 40);
            height = Math.Min(height, area.Height - 40);
            int x = owner.Left + (owner.Width - width) / 2;
            int y = owner.Top + (owner.Height - height) / 2;
            x = Math.Max(area.Left, Math.Min(x, area.Right - width));
            y = Math.Max(area.Top, Math.Min(y, area.Bottom - height));
            dialog.StartPosition = FormStartPosition.Manual;
            dialog.SetBounds(x, y, width, height);
        }
    }
}
