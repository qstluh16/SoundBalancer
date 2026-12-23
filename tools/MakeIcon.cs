// Generates app_icon.ico (PNG-compressed, 16/20/24/32/40/48/64/256 px) and an optional 256 px preview.
// Design: green tile with a white speaker and a volume slider; up to 24 px the sound wave is left out and all is bolder.
// Copied from hangul_auto/tools/MakeIcon.cs (same ICO writer); only Draw() differs.
// Build: csc /r:System.Drawing.dll MakeIcon.cs, then MakeIcon.exe ../app_icon.ico icon_preview.png
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;

static class MakeIcon
{
    static GraphicsPath RoundRect(float x, float y, float w, float h, float r)
    {
        var p = new GraphicsPath();
        float d = r * 2;
        p.AddArc(x, y, d, d, 180, 90);
        p.AddArc(x + w - d, y, d, d, 270, 90);
        p.AddArc(x + w - d, y + h - d, d, d, 0, 90);
        p.AddArc(x, y + h - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    static GraphicsPath Speaker()
    {
        var p = new GraphicsPath();
        p.AddArc(-4, 17, 8, 8, 180, 90);
        p.AddLines(new[] { new PointF(14, 17), new PointF(34, 0), new PointF(34, 60), new PointF(14, 43) });
        p.AddArc(-4, 35, 8, 8, 90, 90);
        p.CloseFigure();
        return p;
    }

    static void Line(Graphics g, string color, float width, float x1, float x2, float y)
    {
        using (var pen = new Pen(ColorTranslator.FromHtml(color), width) { StartCap = LineCap.Round, EndCap = LineCap.Round }) g.DrawLine(pen, x1, y, x2, y);
    }

    static Bitmap Draw(int size)
    {
        var bmp = new Bitmap(size, size);
        bool small = size <= 24;
        using (var g = Graphics.FromImage(bmp))
        using (var green = new SolidBrush(ColorTranslator.FromHtml("#12924f")))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.ScaleTransform(size / 100f, size / 100f);      // drawn on a 100 x 100 grid
            using (var tile = small ? RoundRect(0, 0, 100, 100, 22) : RoundRect(3, 3, 94, 94, 22)) g.FillPath(green, tile);
            var state = g.Save();
            g.TranslateTransform(small ? 35 : 31, small ? 8 : 13);
            g.ScaleTransform(small ? 0.92f : 0.74f, small ? 0.92f : 0.74f);
            using (var speaker = Speaker()) g.FillPath(Brushes.White, speaker);
            if (!small)
                using (var pen = new Pen(Color.White, 9) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                    g.DrawBezier(pen, 45, 17, 52.33f, 25.67f, 52.33f, 34.33f, 45, 43);
            g.Restore(state);
            if (small)
            {
                Line(g, "#a5d8bb", 13, 14, 86, 80);
                g.FillEllipse(Brushes.White, 23, 65, 30, 30);
            }
            else
            {
                Line(g, "#8ccba8", 10, 18, 82, 77);
                Line(g, "#ffffff", 10, 18, 42, 77);
                g.FillEllipse(Brushes.White, 31, 65, 24, 24);
            }
        }
        return bmp;
    }

    static void Main(string[] args)
    {
        string ico = args.Length > 0 ? args[0] : "app.ico";
        string preview = args.Length > 1 ? args[1] : null;
        int[] sizes = { 16, 20, 24, 32, 40, 48, 64, 256 };
        var pngs = new List<byte[]>();
        foreach (int s in sizes)
        {
            using (Bitmap b = Draw(s))
            using (var ms = new MemoryStream())
            {
                b.Save(ms, ImageFormat.Png);
                pngs.Add(ms.ToArray());
                if (s == 256 && preview != null) b.Save(preview, ImageFormat.Png);
            }
        }
        using (var w = new BinaryWriter(File.Create(ico)))
        {
            w.Write((ushort)0); w.Write((ushort)1); w.Write((ushort)sizes.Length);
            int offset = 6 + 16 * sizes.Length;
            for (int i = 0; i < sizes.Length; i++)
            {
                byte dim = (byte)(sizes[i] >= 256 ? 0 : sizes[i]);
                w.Write(dim); w.Write(dim); w.Write((byte)0); w.Write((byte)0);
                w.Write((ushort)1); w.Write((ushort)32); w.Write((uint)pngs[i].Length); w.Write((uint)offset);
                offset += pngs[i].Length;
            }
            foreach (byte[] p in pngs) w.Write(p);
        }
        Console.WriteLine("wrote " + ico);
    }
}
