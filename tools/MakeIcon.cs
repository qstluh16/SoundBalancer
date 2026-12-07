// Generates app_icon.ico (PNG-compressed, 16/24/32/48/64/256 px) and an optional 256 px preview.
// Design: iOS-style tile (corner radius 22.37 % of the side, blue gradient) with a white speaker and a down arrow.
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

    static Bitmap Draw(int size)
    {
        var bmp = new Bitmap(size, size);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            float f = size;
            using (var tile = RoundRect(0, 0, f - 0.5f, f - 0.5f, f * 0.2237f))
            using (var bg = new LinearGradientBrush(new RectangleF(0, 0, f, f), Color.FromArgb(90, 200, 250), Color.FromArgb(0, 102, 255), 90f))
                g.FillPath(bg, tile);
            // a speaker and a down arrow: "turns the sound down"; small sizes get a bolder arrow so it stays readable
            bool small = size <= 32;
            using (var speaker = new GraphicsPath())
            {
                speaker.AddPolygon(new[] {
                    new PointF(f * 0.14f, f * 0.39f), new PointF(f * 0.27f, f * 0.39f), new PointF(f * 0.47f, f * 0.22f),
                    new PointF(f * 0.47f, f * 0.78f), new PointF(f * 0.27f, f * 0.61f), new PointF(f * 0.14f, f * 0.61f) });
                g.FillPath(Brushes.White, speaker);
            }
            float cx = f * 0.71f, shaft = f * (small ? 0.12f : 0.09f), head = f * (small ? 0.30f : 0.26f);
            using (var s = RoundRect(cx - shaft / 2, f * 0.22f, shaft, f * 0.36f, shaft / 2)) g.FillPath(Brushes.White, s);
            g.FillPolygon(Brushes.White, new[] { new PointF(cx - head / 2 - f * 0.02f, f * 0.52f), new PointF(cx + head / 2 + f * 0.02f, f * 0.52f), new PointF(cx, f * 0.78f) });
        }
        return bmp;
    }

    static void Main(string[] args)
    {
        string ico = args.Length > 0 ? args[0] : "app.ico";
        string preview = args.Length > 1 ? args[1] : null;
        int[] sizes = { 16, 24, 32, 48, 64, 256 };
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
