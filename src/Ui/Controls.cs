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
        public static Color Bg, Surface, Side, Border, Line, Ink, Muted, Faint, Disabled;
        public static Color Accent, AccentHover, AccentSoft, AccentSoftHover, OnAccent;      // OnAccent: text on an accent fill
        public static Color Level, OnLevel;      // the green of switches, sliders and chosen items, and text on it
        public static Color BoxLine;             // the frame around a box
        public static Color Danger, Warn, Track, WarnSoft, Fill, FillHover, RemoveHover, Field, FieldOff;     // Field: boxes to type or choose in
        public static bool Dark { get; private set; }

        static Theme() { SetDark(false); }

        /// <summary>Controls take their colours when they are built: build the window anew after this.</summary>
        public static void SetDark(bool dark)
        {
            Dark = dark;
            Func<string, string, Color> c = (light, night) => H(dark ? night : light);
            Bg = c("#F3F5F4", "#1B201D"); Surface = c("#FFFFFF", "#101311"); Side = c("#E9EDEB", "#161A18"); Border = c("#DBE2DE", "#363E39"); Line = c("#E3E9E5", "#2D3430");
            Ink = c("#14201A", "#E6ECE8"); Muted = c("#46534C", "#A9B5AE"); Faint = c("#87938C", "#7C8881"); Disabled = c("#A9B3AD", "#616C65");
            Accent = c("#0E7A41", "#3CCB7F"); AccentHover = c("#0B6335", "#6AD7A0"); AccentSoft = c("#EAF6EF", "#1C3327"); AccentSoftHover = c("#D5ECDF", "#264635");
            OnAccent = c("#FFFFFF", "#0B1F14");
            Level = H("#3CCB7F"); OnLevel = H("#07130C");
            BoxLine = c("#BCC8C1", "#4A544E");
            Danger = c("#A3241A", "#FF8F84"); Warn = c("#9A5B00", "#F0B35A");
            Track = c("#DDE3E0", "#2A302C"); WarnSoft = c("#FFF4E5", "#3A2E17");
            Fill = c("#E8ECEA", "#2D3430"); FillHover = c("#D9DFDC", "#3B443F"); RemoveHover = c("#FBE3E0", "#4C2723");
            Field = c("#FFFFFF", "#272D2A"); FieldOff = c("#F2F4F7", "#222725");
        }

        [System.Runtime.InteropServices.DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attribute, ref int value, int size);
        [System.Runtime.InteropServices.DllImport("uxtheme.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)] static extern int SetWindowTheme(IntPtr h, string app, string ids);

        /// <summary>Title bar in the same colours (Windows 10 2004 and later; older ones keep theirs).</summary>
        public static void Frame(Form f)
        {
            int on = Dark ? 1 : 0;
            try { DwmSetWindowAttribute(f.Handle, 20, ref on, 4); } catch { }
        }

        /// <summary>A Windows list or text box: our colours, and Windows' dark scroll bar.</summary>
        public static T Native<T>(T c) where T : Control
        {
            c.BackColor = Field;
            c.ForeColor = Ink;
            if (Dark) c.HandleCreated += (s, e) => { try { SetWindowTheme(c.Handle, "DarkMode_Explorer", null); } catch { } };
            return c;
        }

        /// <summary>The small arrow of a number or choice box (Windows only draws light ones).</summary>
        public static void Arrow(Graphics g, Rectangle r, bool up, bool enabled)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int w = Px(3.5), h = up ? -Px(2) : Px(2), x = r.X + r.Width / 2, y = r.Y + r.Height / 2;
            using (var pen = new Pen(enabled ? Muted : Disabled, Math.Max(1.5f, Px(1.5)))) g.DrawLines(pen, new[] { new Point(x - w, y - h), new Point(x, y + h), new Point(x + w, y - h) });
        }

        /// <summary>The rounded frame of a box to type or choose in, green while it is used; fill null: what is inside stays.</summary>
        public static void Field8(Graphics g, Control c, Color? fill, bool active)
        {
            var all = new Rectangle(0, 0, c.Width, c.Height);
            using (var path = Rounded(new Rectangle(0, 0, c.Width - 1, c.Height - 1), Px(8)))
            using (var outside = new Region(all))
            using (var around = new SolidBrush(c.Parent != null ? c.Parent.BackColor : Surface))
            using (var pen = new Pen(active ? Accent : c.Enabled ? BoxLine : Border, active ? 2 : 1))
            using (var line = active ? Rounded(new Rectangle(1, 1, c.Width - 2, c.Height - 2), Px(8) - 1) : (GraphicsPath)path.Clone())
            {
                outside.Exclude(path);
                g.FillRegion(around, outside);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                if (fill.HasValue) using (var b = new SolidBrush(fill.Value)) g.FillPath(b, path);
                g.DrawPath(pen, line);
            }
        }

        public const int CardRadius = 14;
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
            using (var brush = new SolidBrush(hover || dragOffset >= 0 ? Theme.Faint : Theme.Disabled))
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

        public int Offset { get { return offset; } }
        public void ScrollTop() { offset = 0; Content.Top = 0; bar.Value = 0; bar.Invalidate(); }
    }

    /// <summary>Text label: single line or wrapping, optionally a rounded pill; clickable.</summary>
    class Txt : Control, IMeasurable
    {
        public bool Wrap;
        public int MinWidth;
        public int Radius;
        public bool Center, ToRight;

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
                var f = TextFormatFlags.NoPrefix | (Center ? TextFormatFlags.HorizontalCenter : ToRight ? TextFormatFlags.Right : TextFormatFlags.Left);
                return Wrap ? f | TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl
                            : f | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis;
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

    /// <summary>Something to click: also reached with Tab and pressed with Space or Enter.</summary>
    abstract class Press : Control
    {
        protected Press()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            Cursor = Cursors.Hand;
        }

        protected abstract void Pressed();
        protected virtual bool On { get { return false; } }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button == MouseButtons.Left && Enabled && ClientRectangle.Contains(e.Location)) Pressed();
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyData != Keys.Space && e.KeyData != Keys.Enter) return;
            e.Handled = e.SuppressKeyPress = true;
            Pressed();
        }

        /// <summary>The ring that shows where the keyboard is.</summary>
        protected void Ring(Graphics g)
        {
            if (!Focused || !ShowFocusCues) return;
            using (var pen = new Pen(Theme.Ink, Math.Max(1, Theme.Px(1.5))) { Alignment = PenAlignment.Inset })
            using (var path = Theme.Rounded(new Rectangle(0, 0, Width - 1, Height - 1), Theme.Px(6))) g.DrawPath(pen, path);
        }

        protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
        protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }
        protected override void OnChangeUICues(UICuesEventArgs e) { base.OnChangeUICues(e); Invalidate(); }
        protected override void OnEnabledChanged(EventArgs e) { base.OnEnabledChanged(e); Invalidate(); }
        protected override AccessibleObject CreateAccessibilityInstance() { return new Acc(this); }

        class Acc : ControlAccessibleObject
        {
            readonly Press press;
            public Acc(Press press) : base(press) { this.press = press; }
            public override AccessibleStates State { get { return base.State | (press.On ? AccessibleStates.Checked : AccessibleStates.None); } }
            public override string DefaultAction { get { return "누르기"; } }
            public override void DoDefaultAction() { if (press.Enabled) press.Pressed(); }
        }
    }

    class FlatButton : Press, IMeasurable
    {
        static Dictionary<string, Color[]> Kinds { get { return new Dictionary<string, Color[]> {
            { "primary", new[] { Theme.Accent, Theme.OnAccent, Theme.AccentHover } },
            { "remove", new[] { Theme.Surface, Theme.Muted, Theme.RemoveHover } },
            { "line", new[] { Theme.Field, Theme.Ink, Theme.FillHover } },
            { "secondary", new[] { Theme.Fill, Theme.Ink, Theme.FillHover } },
            { "soft", new[] { Theme.AccentSoft, Theme.Accent, Theme.AccentSoftHover } },
            { "ghost", new[] { Theme.Surface, Theme.Accent, Theme.Fill } } }; } }
        Color bg, fg, hoverBg;
        bool framed;
        readonly Color? ghostBg;
        bool hover;
        public Action Command;

        public FlatButton(string text, Action command, string kind = "secondary", Font font = null, int padx = 14, int pady = 6, Color? ghostBg = null)
        {
            Text = text;
            Command = command;
            Font = font ?? Theme.F(10);
            Padding = new Padding(Theme.Px(padx), Theme.Px(pady), Theme.Px(padx), Theme.Px(pady));
            this.ghostBg = ghostBg;
            AccessibleRole = AccessibleRole.PushButton;
            SetKind(kind);
        }

        public void SetKind(string kind, string text = null)
        {
            var c = Kinds[kind];
            bg = (kind == "ghost" || kind == "remove") && ghostBg.HasValue ? ghostBg.Value : c[0];
            fg = c[1];
            hoverBg = c[2];
            framed = kind == "line";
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
            using (var path = Theme.Rounded(new Rectangle(0, 0, Width - 1, Height - 1), Theme.Px(8)))
            {
                g.FillPath(brush, path);
                if (framed) using (var pen = new Pen(Theme.BoxLine)) g.DrawPath(pen, path);
            }
            Ring(g);
            TextRenderer.DrawText(g, Text, Font, ClientRectangle, Enabled ? fg : Theme.Disabled,
                TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }

        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); }
        protected override void Pressed() { if (Command != null) Command(); }
    }

    /// <summary>On/off control drawn as a switch (green track, white knob). Same API as a check box.</summary>
    class Check : Press, IMeasurable
    {
        bool isChecked;
        public event Action Changed;
        readonly int box;

        public Check(string text, bool value, Font font = null, int boxSize = 16)
        {
            Text = text;
            isChecked = value;
            Font = font ?? Theme.F(10);
            box = Theme.Px(boxSize * 1.3);     // switch height; width is about 1.65x (iOS 51 x 31)
            AccessibleRole = AccessibleRole.CheckButton;
        }

        int SwitchW { get { return (int)Math.Round(box * 1.65); } }

        public bool Checked
        {
            get { return isChecked; }
            set { if (value == isChecked) return; isChecked = value; Invalidate(); if (Changed != null) Changed(); }
        }

        /// <summary>Shows a state that came from elsewhere (no Changed).</summary>
        public void Set(bool value) { if (value != isChecked) { isChecked = value; Invalidate(); } }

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
            Color track = isChecked ? Theme.Level : Theme.Faint;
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
            Ring(g);
            if (!string.IsNullOrEmpty(Text))
                TextRenderer.DrawText(g, Text, Font, new Rectangle(SwitchW + Theme.Px(8), 0, Width - SwitchW - Theme.Px(8), Height),
                    Enabled ? Theme.Ink : Theme.Faint, TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter);
        }

        protected override void Pressed() { Checked = !Checked; }
        protected override bool On { get { return isChecked; } }
    }

    /// <summary>One page in the menu on the left.</summary>
    class NavButton : Press, IMeasurable
    {
        static readonly PointF[][][] Icons = {
            new[] { P(3, 9, 10, 3, 17, 9, 17, 17, 12, 17, 12, 12, 8, 12, 8, 17, 3, 17, 3, 9) },
            new[] { P(4, 4, 16, 4, 16, 13, 9.5f, 13, 6, 16, 6, 13, 4, 13, 4, 4) },
            new[] { P(5, 3, 5, 17), P(10, 3, 10, 17), P(15, 3, 15, 17), P(3, 12, 7, 12), P(8, 7, 12, 7), P(13, 11, 17, 11) },
            new[] { P(10, 6, 10, 10, 13, 12) },
            new[] { P(3, 6, 17, 6, 17, 15, 3, 15, 3, 6), P(7, 12, 13, 12), P(6, 9, 6.1f, 9), P(10, 9, 10.1f, 9), P(14, 9, 14.1f, 9) },
            new[] { P(3, 6, 11, 6), P(15, 6, 17, 6), P(3, 14, 5, 14), P(9, 14, 17, 14), P(13, 4, 13, 8), P(7, 12, 7, 16) } };
        static PointF[] P(params float[] v) { return Enumerable.Range(0, v.Length / 2).Select(i => new PointF(v[2 * i], v[2 * i + 1])).ToArray(); }

        readonly int icon;
        bool selected, off, hover;
        public Action Command;

        public NavButton(string text, int icon)
        {
            Text = text;
            this.icon = icon;
            BackColor = Theme.Side;
            AccessibleRole = AccessibleRole.PageTab;
            AccessibleName = text;
        }

        public void Set(bool selected, bool off) { this.selected = selected; this.off = off; AccessibleDescription = off ? "꺼짐" : null; Invalidate(); }
        public Size MeasureSize(int width) { return new Size(width > 0 ? width : Theme.Px(188), Theme.Px(42)); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(BackColor);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            if (selected || hover)
                using (var b = new SolidBrush(selected ? Theme.Track : Theme.Bg))
                using (var p = Theme.Rounded(new Rectangle(0, 0, Width - 1, Height - 1), Theme.Px(10))) g.FillPath(b, p);
            Color fg = selected ? Theme.Ink : Theme.Muted;
            var state = g.Save();
            float s = Theme.Px(20) / 20f;
            g.TranslateTransform(Theme.Px(12), (Height - 20 * s) / 2);
            g.ScaleTransform(s, s);
            using (var pen = new Pen(fg, 1.7f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
            {
                foreach (var line in Icons[icon]) g.DrawLines(pen, line);
                if (icon == 3) g.DrawEllipse(pen, 3, 3, 14, 14);
            }
            g.Restore(state);
            var flags = TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter;
            TextRenderer.DrawText(g, Text, Theme.F(10.5f, selected), new Rectangle(Theme.Px(42), 0, Width - Theme.Px(42), Height), fg, flags);
            if (off) TextRenderer.DrawText(g, "꺼짐", Theme.F(9), new Rectangle(0, 0, Width - Theme.Px(8), Height), Theme.Muted, flags | TextFormatFlags.Right);
            Ring(g);
        }

        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); }
        protected override void Pressed() { if (Command != null) Command(); }
        protected override bool On { get { return selected; } }
    }

    /// <summary>One line of a table: cells of fixed width; 0 takes what is left, a negative width keeps the cell at its right side.</summary>
    class Cols : Box
    {
        readonly int[] widths;
        public Cols(Color bg, params int[] widths) { BackColor = bg; this.widths = widths; }
        public T Put<T>(T c) where T : Control { AddItem(c, Side.Left, default(Padding)); return c; }

        int[] Cells(int width)
        {
            int gap = Theme.Px(10), rest = width - Padding.Horizontal - gap * (widths.Length - 1) - widths.Sum(w => Theme.Px(Math.Abs(w)));
            return widths.Select(w => w == 0 ? Math.Max(1, rest) : Theme.Px(Math.Abs(w))).ToArray();
        }

        static int WidthIn(Control c, int cell) { return c is LevelBar || c is Box || c is Txt ? cell : Math.Min(cell, Lay.NaturalWidth(c)); }

        protected override Size Measure(int width)
        {
            if (width <= 0) width = widths.Sum(w => Theme.Px(w == 0 ? 120 : Math.Abs(w))) + Theme.Px(10) * (widths.Length - 1) + Padding.Horizontal;
            var cells = Cells(width);
            return new Size(width, Padding.Vertical + items.Select((i, n) => Lay.HeightFor(i.C, WidthIn(i.C, cells[n]))).DefaultIfEmpty(0).Max());
        }

        protected override void Arrange()
        {
            var cells = Cells(ClientSize.Width);
            int x = Padding.Left, inner = ClientSize.Height - Padding.Vertical;
            for (int n = 0; n < items.Count; n++)
            {
                var c = items[n].C;
                int w = WidthIn(c, cells[n]), h = Lay.HeightFor(c, w);
                c.SetBounds(widths[n] < 0 ? x + cells[n] - w : x, Padding.Top + Math.Max(0, (inner - h) / 2), w, h);
                var b = c as Box;
                if (b != null) b.DoLayout();
                x += cells[n] + Theme.Px(10);
            }
        }
    }

    /// <summary>"therefore": from the app that is heard to the apps turned down.</summary>
    class ArrowSign : Control
    {
        public ArrowSign(Color bg)
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = bg;
            Size = new Size(Theme.Px(64), Theme.Px(32));
            AccessibleName = "그래서 줄어드는 앱";
        }
        public void Set(bool on) { var c = on ? Theme.Level : Theme.Faint; if (ForeColor != c) ForeColor = c; }
        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(BackColor);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            float s = Theme.Px(100) / 100f, y = Height / 2f, x = (Width - 44 * s) / 2;
            using (var pen = new Pen(ForeColor, 3 * s) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
            {
                e.Graphics.DrawLine(pen, x, y, x + 44 * s, y);
                e.Graphics.DrawLines(pen, new[] { new PointF(x + 33 * s, y - 11 * s), new PointF(x + 44 * s, y), new PointF(x + 33 * s, y + 11 * s) });
            }
        }
    }

    /// <summary>A row of choices of which one is picked (-1: none of them). Arrow keys move the choice.</summary>
    class Segments : Control, IMeasurable
    {
        readonly string[] names;
        readonly Action<int> picked;
        int index;

        public Segments(string label, string[] names, int index, Action<int> picked)
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            this.names = names;
            this.index = index;
            this.picked = picked;
            Font = Theme.F(10);
            Cursor = Cursors.Hand;
            AccessibleRole = AccessibleRole.List;
            AccessibleName = label;
        }

        public int Index { get { return index; } }
        int[] Widths() { return names.Select(n => Lay.Measure(n, Theme.F(10, true), Size.Empty, TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine).Width + Theme.Px(20)).ToArray(); }
        public Size MeasureSize(int width) { return new Size(width > 0 ? width : Widths().Sum() + 1, Font.Height + Theme.Px(12)); }

        /// <summary>Right edge of every choice; spare width is shared out.</summary>
        int[] Edges()
        {
            var w = Widths();
            int spare = Math.Max(0, Width - 1 - w.Sum()), x = 0;
            return w.Select((v, i) => x += v + spare / w.Length + (i < spare % w.Length ? 1 : 0)).ToArray();
        }

        void Pick(int i)
        {
            if (i < 0 || i >= names.Length || i == index) return;
            index = i;
            Invalidate();
            AccessibilityNotifyClients(AccessibleEvents.ValueChange, -1);
            picked(i);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(Parent != null ? Parent.BackColor : Theme.Surface);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var edges = Edges();
            using (var path = Theme.Rounded(new Rectangle(0, 0, Width - 1, Height - 1), Theme.Px(6)))
            using (var field = new SolidBrush(Theme.Fill))
            using (var accent = new SolidBrush(Enabled ? Theme.Level : Theme.Track))
            {
                g.FillPath(field, path);
                int l = index <= 0 ? 0 : edges[index - 1], m = Theme.Px(2);
                if (index >= 0) using (var p = Theme.Rounded(new Rectangle(l + m, m, edges[index] - l - 1 - 2 * m, Height - 1 - 2 * m), Theme.Px(6))) g.FillPath(accent, p);
            }
            for (int i = 0; i < names.Length; i++)
            {
                int l = i == 0 ? 0 : edges[i - 1];
                var r = new Rectangle(l, 0, edges[i] - l, Height);
                TextRenderer.DrawText(g, names[i], Theme.F(10, i == index), r, !Enabled ? Theme.Disabled : i == index ? Theme.OnLevel : Theme.Ink,
                    TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            }
            if (Focused && ShowFocusCues)
                using (var pen = new Pen(Theme.Ink, Math.Max(1, Theme.Px(1.5))) { Alignment = PenAlignment.Inset })
                using (var path = Theme.Rounded(new Rectangle(0, 0, Width - 1, Height - 1), Theme.Px(6))) g.DrawPath(pen, path);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button == MouseButtons.Left && ClientRectangle.Contains(e.Location)) Pick(Array.FindIndex(Edges(), x => e.X < x));
        }

        protected override bool IsInputKey(Keys k) { return k == Keys.Left || k == Keys.Right || base.IsInputKey(k); }
        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode == Keys.Left) Pick(Math.Max(0, index - 1));
            else if (e.KeyCode == Keys.Right) Pick(index + 1);
        }

        protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
        protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }
        protected override void OnEnabledChanged(EventArgs e) { base.OnEnabledChanged(e); Invalidate(); }
        protected override AccessibleObject CreateAccessibilityInstance() { return new Acc(this); }

        class Acc : ControlAccessibleObject
        {
            readonly Segments s;
            public Acc(Segments s) : base(s) { this.s = s; }
            public override string Value { get { return s.index < 0 ? "" : s.names[s.index]; } set { s.Pick(Array.IndexOf(s.names, value)); } }
        }
    }

    /// <summary>A small filled circle.</summary>
    class Dot : Control
    {
        public Dot()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
            Size = new Size(Theme.Px(10), Theme.Px(10));
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(BackColor);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (var b = new SolidBrush(ForeColor)) e.Graphics.FillEllipse(b, 0, 0, Width - 1, Height - 1);
        }
    }

    /// <summary>One line that says what is going on now, coloured by it.</summary>
    class StatusStrip2 : HBox
    {
        readonly Dot dot;
        readonly Txt text;
        int kind = -1;
        public StatusStrip2(double side) : base(Theme.Fill)
        {
            Padding = Ui.P(side, 9, side, 10);
            dot = Left(new Dot());
            text = Fill(new Txt(" ", Theme.F(10.5f, true), Theme.Ink, Theme.Fill, true), Ui.P(10, 0, 0, 0));
        }
        public string Line { get { return text.Text; } }
        /// <summary>kind 0: off, 1: on, 2: reducing now.</summary>
        public void Set(string line, int now)
        {
            text.Set(line, Theme.Ink);
            if (now == kind) return;
            kind = now;
            BackColor = dot.BackColor = text.BackColor = now == 0 ? Theme.Fill : Theme.AccentSoft;
            dot.ForeColor = now == 0 ? Theme.Faint : Theme.Accent;
            Invalidate(true);
        }
    }

    /// <summary>−60…0 dB. A plain meter: the sound that is left is solid, what was taken off (or added) is striped, a line marks
    /// the threshold or target. With onChange a slider for that value (drag it, or use the arrow keys), and a thin meter below.</summary>
    class LevelBar : Control
    {
        double heard = AppInfo.MeterFloorDb, left = AppInfo.MeterFloorDb, value;
        readonly Action<double> onChange;      // null: a plain meter
        readonly bool handle;
        bool dragging;
        Color fill = Theme.Ink;
        public Color Fill { set { if (value != fill) { fill = value; Invalidate(); } } }
        public Color Mark = Theme.Level;

        public LevelBar(string name, Color bg, double? value = null, Action<double> onChange = null)
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            Height = Theme.Px(34);
            BackColor = bg;
            handle = value.HasValue;
            this.value = value ?? 0;
            this.onChange = onChange;
            TabStop = onChange != null;
            SetStyle(ControlStyles.Selectable, TabStop);
            if (TabStop) Cursor = Cursors.SizeWE;
            AccessibleName = name;
        }

        public double Value
        {
            get { return value; }
            set
            {
                double v = Math.Max(AppInfo.MeterFloorDb, Math.Min(0.0, Math.Round(value)));
                if (v == this.value) return;
                this.value = v;
                Invalidate();
                if (onChange != null) onChange(v);
            }
        }

        /// <summary>The level heard before our change and the level left after it.</summary>
        public void Show(double heardDb, double leftDb)
        {
            if (Math.Abs(heardDb - heard) < 0.4 && Math.Abs(leftDb - left) < 0.4) return;
            int lo = X(Math.Min(heard, left)), hi = X(Math.Max(heard, left));
            bool turned = left > heard != leftDb > heardDb;      // raised and lowered look different
            heard = heardDb;
            left = leftDb;
            int lo2 = X(Math.Min(heard, left)), hi2 = X(Math.Max(heard, left));
            // only the part that changed is drawn anew
            int from = lo != lo2 ? Math.Min(lo, lo2) : Math.Min(hi, hi2), to = hi != hi2 ? Math.Max(hi, hi2) : Math.Max(lo, lo2);
            if (turned) { from = Math.Min(lo, lo2); to = Math.Max(hi, hi2); }
            Invalidate(new Rectangle(from - 2, 0, to - from + 4, Height));
        }

        int Pad { get { return onChange != null ? Theme.Px(8) : 0; } }
        int X(double db) { return Pad + (int)Math.Round(Math.Max(0.0, Math.Min(1.0, (db - AppInfo.MeterFloorDb) / -AppInfo.MeterFloorDb)) * (Width - 2 * Pad)); }
        Color Dim(Color c) { return Enabled ? c : Color.FromArgb((c.R * 2 + BackColor.R * 3) / 5, (c.G * 2 + BackColor.G * 3) / 5, (c.B * 2 + BackColor.B * 3) / 5); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(BackColor);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int lo = X(Math.Min(heard, left)), hi = X(Math.Max(heard, left));
            if (onChange != null)
            {
                int k = Theme.Px(16), th = Theme.Px(6), ty = Height / 2 - Theme.Px(3) - th / 2, at = X(value), my = ty + th + Theme.Px(8), mh = Theme.Px(4);
                Strip(g, Pad, Width - Pad, ty, th, Theme.Track);
                Strip(g, Pad, at, ty, th, Theme.Level);
                Strip(g, Pad, Width - Pad, my, mh, Theme.Track);
                Strip(g, Pad, hi, my, mh, left > heard ? Theme.Level : Theme.Faint);
                Strip(g, Pad, lo, my, mh, Theme.Muted);
                using (var b = new SolidBrush(Dim(Theme.Level))) g.FillEllipse(b, at - k / 2, ty + th / 2 - k / 2, k, k);
            }
            else
            {
                int h = Math.Min(Height, Theme.Px(14)), y = (Height - h) / 2;
                if (Width <= 0) return;
                using (var path = Theme.Rounded(new Rectangle(0, y, Width, h), h / 2))
                using (var bg = new SolidBrush(Dim(Theme.Track)))
                using (var solid = new SolidBrush(Dim(fill)))
                {
                    g.FillPath(bg, path);
                    g.SetClip(path);
                    g.FillRectangle(solid, 0, y, lo, h);
                    if (left > heard) using (var raised = new SolidBrush(Dim(Theme.Level))) g.FillRectangle(raised, lo, y, hi - lo, h);
                    else if (hi > lo)
                    {
                        g.IntersectClip(new Rectangle(lo, y, hi - lo, h));
                        using (var stripe = new Pen(Dim(Theme.Faint), Theme.Px(2)))
                            for (int x = -h; x < hi + h; x += Theme.Px(7)) g.DrawLine(stripe, x, y + h, x + h, y);
                        g.SetClip(path);
                    }
                    if (handle)
                    {
                        // a gap on both sides: a green mark would vanish on the green of a raised part
                        int at = Math.Max(0, Math.Min(Width - Theme.Px(3), X(value) - Theme.Px(1))), gap = Math.Max(1, Theme.Px(1.5));
                        using (var around = new SolidBrush(BackColor)) g.FillRectangle(around, at - gap, y, Theme.Px(3) + 2 * gap, h);
                        using (var line = new SolidBrush(Dim(Mark))) g.FillRectangle(line, at, y, Theme.Px(3), h);
                    }
                    g.ResetClip();
                }
            }
            if (Focused && ShowFocusCues) ControlPaint.DrawFocusRectangle(g, ClientRectangle);
        }

        void Strip(Graphics g, int from, int to, int y, int h, Color c)
        {
            if (to > from) using (var b = new SolidBrush(Dim(c))) using (var p = Theme.Rounded(new Rectangle(from, y, to - from, h), h / 2)) g.FillPath(b, p);
        }

        void FromMouse(int x) { Value = AppInfo.MeterFloorDb + (double)(x - Pad) / Math.Max(1, Width - 2 * Pad) * -AppInfo.MeterFloorDb; }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (onChange == null || e.Button != MouseButtons.Left) return;
            Focus();
            dragging = true;
            if (Math.Abs(e.X - X(value)) > Theme.Px(8)) FromMouse(e.X);     // on the handle itself: nothing moves until it is dragged
        }

        protected override void OnMouseMove(MouseEventArgs e) { base.OnMouseMove(e); if (dragging) FromMouse(e.X); }
        protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); dragging = false; }
        protected override void OnMouseCaptureChanged(EventArgs e) { base.OnMouseCaptureChanged(e); if (!Capture) dragging = false; }
        protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
        protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }
        protected override void OnEnabledChanged(EventArgs e) { base.OnEnabledChanged(e); Invalidate(); }

        static int Step(Keys k)
        {
            switch (k)
            {
                case Keys.Left: case Keys.Down: return -1;
                case Keys.Right: case Keys.Up: return 1;
                case Keys.PageDown: return -5;
                case Keys.PageUp: return 5;
                case Keys.Home: return -60;
                case Keys.End: return 60;
                default: return 0;
            }
        }

        protected override bool IsInputKey(Keys keyData) { return Step(keyData) != 0 || base.IsInputKey(keyData); }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (onChange == null || Step(e.KeyData) == 0) return;
            Value += Step(e.KeyData);
            e.Handled = true;
        }

        protected override AccessibleObject CreateAccessibilityInstance() { return new Acc(this); }

        class Acc : ControlAccessibleObject
        {
            readonly LevelBar bar;
            public Acc(LevelBar bar) : base(bar) { this.bar = bar; }
            public override AccessibleRole Role { get { return bar.onChange != null ? AccessibleRole.Slider : AccessibleRole.ProgressBar; } }
            public override string Value
            {
                get { return (bar.handle ? bar.value : bar.left).ToString("F0"); }
                set { double v; if (bar.onChange != null && double.TryParse(value, out v)) bar.Value = v; }
            }
        }
    }

    /// <summary>An app's own icon, or a drawn one (the microphone, "every other app", an app that is not running).</summary>
    class AppIcon : Control
    {
        static readonly Dictionary<string, Bitmap> found = new Dictionary<string, Bitmap>();
        readonly string app;      // null: every other app
        Bitmap image;

        public AppIcon(string app, Color bg, int size = 24)
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
            this.app = app;
            BackColor = bg;
            Size = new Size(Theme.Px(size), Theme.Px(size));
            Look();
        }

        public AppIcon(Bitmap image, int size) : this("", Theme.Surface, size) { this.image = image; }

        /// <summary>Again later: the app may have been started since.</summary>
        public void Look()
        {
            if (image != null || string.IsNullOrEmpty(app) || app == AppInfo.MicName) return;
            string key = AppInfo.Fold(app);
            if (!found.TryGetValue(key, out image))
            {
                try
                {
                    string path = Processes.PathOf(app);
                    if (path == null) return;
                    using (var icon = Icon.ExtractAssociatedIcon(path)) found[key] = image = icon.ToBitmap();
                }
                catch { return; }
            }
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(BackColor);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            if (image != null) { g.DrawImage(image, ClientRectangle); return; }
            g.ScaleTransform(Width / 40f, Height / 40f);       // drawn on a 40 x 40 grid
            using (var ink = new SolidBrush(Theme.Ink))
            using (var pen = new Pen(Theme.Ink, 3) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            {
                if (app == AppInfo.MicName)
                {
                    using (var p = Theme.Rounded(new Rectangle(14, 4, 12, 20), 6)) g.FillPath(ink, p);
                    g.DrawArc(pen, 8, 6, 24, 24, 0, 180);
                    g.DrawLine(pen, 20, 30, 20, 36);
                    g.DrawLine(pen, 13, 36, 27, 36);
                }
                else if (app == null)
                    foreach (int x in new[] { 5, 22 }) foreach (int y in new[] { 5, 22 })
                        using (var p = Theme.Rounded(new Rectangle(x, y, 13, 13), 3)) g.FillPath(ink, p);
                else
                {
                    pen.Color = Theme.Faint;
                    using (var p = Theme.Rounded(new Rectangle(4, 6, 32, 28), 4)) g.DrawPath(pen, p);
                    g.DrawLine(pen, 5, 14, 35, 14);
                }
            }
        }
    }

    /// <summary>Choice box; its rounded frame and arrow are drawn over Windows' own.</summary>
    class Combo : ComboBox
    {
        protected override void WndProc(ref Message m)
        {
            base.WndProc(ref m);
            if (m.Msg != 0x000F) return;      // WM_PAINT
            using (var g = Graphics.FromHwnd(Handle))
            using (var fill = new SolidBrush(BackColor))
            {
                int w = SystemInformation.VerticalScrollBarWidth + Theme.Px(4);
                var button = new Rectangle(Width - w - 1, 1, w, Height - 2);
                g.FillRectangle(fill, button);
                Theme.Arrow(g, button, false, Enabled);
                Theme.Field8(g, this, null, Focused || DroppedDown);
            }
        }

        protected override void OnEnabledChanged(EventArgs e) { BackColor = Enabled ? Theme.Field : Theme.FieldOff; base.OnEnabledChanged(e); }
        protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
        protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }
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
            BackColor = Theme.Field;
            ForeColor = Theme.Ink;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            Controls[0].Paint += (s, e) =>
            {
                var r = Controls[0].ClientRectangle;
                var top = new Rectangle(r.X, r.Y, r.Width, r.Height / 2);
                var low = new Rectangle(r.X, top.Bottom, r.Width, r.Height - top.Height);
                var mouse = Controls[0].PointToClient(MousePosition);
                e.Graphics.Clear(BackColor);
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                foreach (var half in new[] { top, low })
                    if (Enabled && half.Contains(mouse))
                        using (var b = new SolidBrush(Theme.FillHover))
                        using (var path = Theme.Rounded(new Rectangle(half.X, half.Y, half.Width - 1, half.Height - 1), Theme.Px(4))) e.Graphics.FillPath(b, path);
                Theme.Arrow(e.Graphics, top, true, Enabled);
                Theme.Arrow(e.Graphics, low, false, Enabled);
            };
            this.onChange = onChange;
            ValueChanged += (s, e) => { if (this.onChange != null) this.onChange((double)Value); };
        }

        protected override void OnPaint(PaintEventArgs e) { Theme.Field8(e.Graphics, this, BackColor, ContainsFocus); }
        protected override void OnEnter(EventArgs e) { base.OnEnter(e); Invalidate(); }
        protected override void OnLeave(EventArgs e) { base.OnLeave(e); Invalidate(); }
        protected override void OnEnabledChanged(EventArgs e) { BackColor = Enabled ? Theme.Field : Theme.FieldOff; base.OnEnabledChanged(e); }
        protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); Place(); }
        protected override void OnLayout(LayoutEventArgs e) { base.OnLayout(e); Place(); }
        protected override void OnTextBoxResize(object source, EventArgs e) { }     // would put the parts back where Windows has them

        /// <summary>Windows fills the whole box with the text and the arrows: keep them inside the rounded frame.</summary>
        void Place()
        {
            var text = Controls.Count < 2 ? null : Controls[1] as TextBox;
            if (text == null) return;
            int inset = Theme.Px(3), side = Theme.Px(6), w = Theme.Px(17), h = text.PreferredHeight;
            Controls[0].SetBounds(Width - w - inset, inset, w, Height - 2 * inset);
            text.SetBounds(side, (Height - h) / 2, Width - w - inset - side, h);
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

    /// <summary>Ratio box: above 10 the engine lets nothing past the threshold, shown as ∞, one step above 10.</summary>
    class RatioSpin : Spin
    {
        public RatioSpin(double ratio, Action<double> onChange) : base(ratio, 1, Dsp.LimiterRatio, 0.5, onChange, 4) { }

        bool Endless { get { return Value > (decimal)Dsp.LimiterAbove; } }

        protected override void UpdateEditText()
        {
            if (!Endless) { base.UpdateEditText(); return; }
            ChangingText = true;        // our own text change, not typing
            Text = "∞";
        }

        public override void UpButton()
        {
            if (Value >= (decimal)Dsp.LimiterAbove) Value = Maximum; else base.UpButton();
        }

        public override void DownButton()
        {
            if (Endless) Value = (decimal)Dsp.LimiterAbove; else base.DownButton();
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
            var box = new Combo
            {
                DropDownStyle = editable ? ComboBoxStyle.DropDown : ComboBoxStyle.DropDownList,
                Font = Theme.F(10),
                FlatStyle = FlatStyle.Flat,
                IntegralHeight = false,
                MaxDropDownItems = 16,
            };
            box.BackColor = Theme.Field;
            box.ForeColor = Theme.Ink;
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
                    Color bg = selected ? Theme.Accent : (box.Enabled ? Theme.Field : Theme.FieldOff);
                    Color fg = selected ? Theme.OnAccent : (box.Enabled ? Theme.Ink : Theme.Disabled);
                    using (var brush = new SolidBrush(bg)) e.Graphics.FillRectangle(brush, e.Bounds);
                    if (e.Index >= 0)
                        TextRenderer.DrawText(e.Graphics, box.GetItemText(box.Items[e.Index]), box.Font,
                            new Rectangle(e.Bounds.X + Theme.Px(3), e.Bounds.Y, e.Bounds.Width - Theme.Px(3), e.Bounds.Height), fg,
                            TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
                };
            }
            return box;
        }

        /// <summary>The app's icon with all its sizes, so the title bar and the tray get the bolder small drawing.</summary>
        public static Icon AppIconAt(Size size)
        {
            using (var s = typeof(Ui).Assembly.GetManifestResourceStream("app.ico")) return new Icon(s, size);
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
