using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Runtime.InteropServices;
using Voltide.Core;

namespace Voltide.UI
{
    /// <summary>
    /// Renders Logo.svg (256 x 256: a green rounded plate with the bolt cut out in
    /// dark violet) at any size, and packs the results into a multi-size .ico.
    ///
    /// Drawn rather than downscaled from one bitmap: the tray asks for 16 px at 100%
    /// and 32 px at 200%, and a single 256 px source blurred badly at 16.
    /// </summary>
    public static class IconFactory
    {
        [DllImport("user32.dll")]
        private static extern bool DestroyIcon(IntPtr hIcon);

        private const string BoltPath =
            "M104.13,163.15h-52.65c-4.24,0-7-4.46-5.1-8.25L130.53-13.1h96.53l-72.07,113.8" +
            "h63.06c4.87,0,7.5,5.71,4.33,9.41L33.7,330.7l70.43-167.55Z";

        private static readonly float[] Stops =
            { 0f, 0.07f, 0.15f, 0.24f, 0.32f, 0.41f, 0.5f, 0.59f, 0.66f, 0.73f, 0.8f, 0.87f, 0.94f, 1f };

        private static readonly Color[] Colors = new Color[]
        {
            Color.Black,
            Color.FromArgb(0x11, 0x0f, 0x24),
            Color.FromArgb(0x22, 0x1f, 0x46),
            Color.FromArgb(0x2f, 0x2a, 0x61),
            Color.FromArgb(0x38, 0x33, 0x74),
            Color.FromArgb(0x3e, 0x38, 0x80),
            Color.FromArgb(0x40, 0x3a, 0x84),
            Color.FromArgb(0x3e, 0x38, 0x80),
            Color.FromArgb(0x38, 0x33, 0x75),
            Color.FromArgb(0x30, 0x2b, 0x63),
            Color.FromArgb(0x23, 0x20, 0x49),
            Color.FromArgb(0x13, 0x11, 0x28),
            Color.Black,
            Color.Black
        };

        private static GraphicsPath _bolt;
        private static GraphicsPath _plate;

        private static void EnsurePaths()
        {
            if (_bolt != null) return;

            _bolt = SvgPath.Parse(BoltPath);
            _plate = RoundRect(0f, 0f, 256f, 256f, 50f);
        }

        /// <summary>Draws the logo at the requested pixel size.</summary>
        public static Bitmap Render(int size)
        {
            EnsurePaths();

            Bitmap bmp = new Bitmap(size, size, PixelFormat.Format32bppPArgb);

            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.HighQuality;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.Clear(Color.Transparent);

                float k = size / 256f;
                g.ScaleTransform(k, k);

                using (SolidBrush green = new SolidBrush(Color.FromArgb(116, 221, 124)))
                {
                    g.FillPath(green, _plate);
                }

                GraphicsState state = g.Save();
                g.SetClip(_plate);

                using (LinearGradientBrush grad = new LinearGradientBrush(
                    new PointF(32.18f, 320.43f), new PointF(344.18f, -267.28f),
                    Color.Black, Color.Black))
                {
                    ColorBlend blend = new ColorBlend();
                    blend.Positions = Stops;
                    blend.Colors = Colors;
                    grad.InterpolationColors = blend;

                    g.FillPath(grad, _bolt);
                }

                g.Restore(state);
            }

            return bmp;
        }

        public static Icon ToIcon(int size)
        {
            using (Bitmap bmp = Render(size))
            {
                IntPtr handle = bmp.GetHicon();
                Icon icon = (Icon)Icon.FromHandle(handle).Clone();
                DestroyIcon(handle);
                return icon;
            }
        }

        // ------------------------------------------------------------ tray badge

        /// <summary>
        /// The tray badge: a small device silhouette, the percentage as digits, and a
        /// level bar. The static logo told the tray nothing - the number was only visible
        /// after opening the panel, which defeats the point of a status icon; the glyph
        /// says which device the number belongs to once more than one is paired.
        /// </summary>
        public static Bitmap RenderBadge(int size, int? percent, bool charging, DeviceKind kind)
        {
            // The shell gives the tray sixteen logical pixels and nothing more, so the
            // only lever left is how well those pixels are spent: drawing at 4x and
            // letting bicubic do the reduction keeps the strokes smooth where a 16 px
            // DrawString snaps them to whole pixels.
            const int Supersample = 4;
            int canvas = size * Supersample;

            Bitmap buffer = new Bitmap(canvas, canvas, PixelFormat.Format32bppPArgb);

            using (Graphics g = Graphics.FromImage(buffer))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.AntiAlias;
                g.Clear(Color.Transparent);
                DrawBadge(g, canvas, percent, charging, kind);
            }

            Bitmap bmp = new Bitmap(size, size, PixelFormat.Format32bppPArgb);

            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.SmoothingMode = SmoothingMode.HighQuality;
                g.DrawImage(buffer, new Rectangle(0, 0, size, size));
            }

            buffer.Dispose();
            return bmp;
        }

        private static void DrawBadge(Graphics g, int canvas, int? percent, bool charging, DeviceKind kind)
        {
            bool known = percent.HasValue;
            int value = known ? percent.Value : 0;
            if (value < 0) value = 0;
            if (value > 100) value = 100;

            string text = known ? value.ToString() : "--";
            Color ink = !known ? Color.FromArgb(170, 170, 170)
                       : charging ? AccentGreen
                       : LevelColor(value);

            float u = canvas / 16f;

            // No level bar. It cost 2.6 of sixteen pixels to repeat what the digits
            // already say; the number gets that height back and the badge reads as a
            // number first, a decoration second.
            float textBand = canvas - 0.4f * u;

            // Three digits plus a silhouette will not share sixteen pixels: when
            // the number needs the whole box it wins, and the glyph steps aside.
            bool glyph = text.Length < 3 &&
                         (kind == DeviceKind.Mouse || kind == DeviceKind.Keyboard
                          || kind == DeviceKind.Headset);

            float glyphX = 0.25f * u;
            float glyphW = 4.0f * u;
            float glyphH = 6.6f * u;
            float glyphY = (textBand - glyphH) * 0.5f;

            float textX = glyph ? glyphX + glyphW + 0.3f * u : 0f;
            float avail = canvas - textX - 0.2f * u;

            // Shrink until the digits fit. "100" needs three glyphs in a
            // sixteen-pixel box, and a clipped "10" reads as ten percent.
            float fontPx = 15f * u;
            Font font = null;
            SizeF box = SizeF.Empty;

            for (int guard = 0; guard < 7; guard++)
            {
                font = new Font("Segoe UI", fontPx, FontStyle.Bold, GraphicsUnit.Pixel);
                box = g.MeasureString(text, font);
                if (box.Width <= avail && box.Height <= textBand) break;
                font.Dispose();
                font = null;
                fontPx *= 0.88f;
            }
            if (font == null)
            {
                font = new Font("Segoe UI", 6f * u, FontStyle.Bold, GraphicsUnit.Pixel);
            }

            using (font)
            using (StringFormat fmt = new StringFormat())
            {
                // Draw inside a fixed box and let the formatter centre it: deriving
                // an origin from MeasureString drifted right by a pixel or two.
                fmt.Alignment = StringAlignment.Center;
                fmt.LineAlignment = StringAlignment.Center;
                fmt.FormatFlags = StringFormatFlags.NoWrap;

                RectangleF band = new RectangleF(textX, 0f, canvas - textX, textBand);

                // A soft shadow keeps the digits readable on a light taskbar.
                using (SolidBrush shadow = new SolidBrush(Color.FromArgb(45, 0, 0, 0)))
                    g.DrawString(text, font, shadow,
                        new RectangleF(textX + 0.55f * u, 0.55f * u, canvas - textX, textBand), fmt);

                using (SolidBrush brush = new SolidBrush(ink))
                    g.DrawString(text, font, brush, band, fmt);
            }

            if (glyph) DrawKindGlyph(g, kind, glyphX, glyphY, glyphW, glyphH, ink);
        }

        /// <summary>
        /// A silhouette small enough to sit beside the digits. The mouse is a tapered
        /// body with the cable hooking up and to the left - the shape people already
        /// read as "mouse" from a settings screen, rather than a bare capsule.
        /// </summary>
        private static void DrawKindGlyph(Graphics g, DeviceKind kind, float x, float y, float w, float h, Color ink)
        {
            CompositingMode mode = g.CompositingMode;

            using (SolidBrush brush = new SolidBrush(ink))
            {
                if (kind == DeviceKind.Mouse)
                {
                    float bw = w * 0.92f;          // three pixels of body: the cord idea died here, at 16 px
                    float bh = h * 0.94f;          // it read as a slash through the number
                    float bx = x + (w - bw) * 0.5f;
                    float by = y + (h - bh) * 0.5f;

                    float rTop = bw * 0.50f;
                    float rBot = bw * 0.42f;

                    using (GraphicsPath body = new GraphicsPath())
                    {
                        body.AddArc(bx, by, bw, bw, 180f, 180f);                       // dome
                        body.AddLine(bx + bw, by + rTop, bx + bw, by + bh - rBot);     // right side
                        body.AddArc(bx + bw - 2f * rBot, by + bh - 2f * rBot, 2f * rBot, 2f * rBot, 0f, 90f);
                        body.AddLine(bx + bw - rBot, by + bh, bx + rBot, by + bh);     // bottom
                        body.AddArc(bx, by + bh - 2f * rBot, 2f * rBot, 2f * rBot, 90f, 90f);
                        body.AddLine(bx, by + bh - rBot, bx, by + rTop);               // left side
                        body.CloseFigure();

                        g.FillPath(brush, body);
                    }

                    // Two shallow notches do the work the cord could not: they read as
                    // the button split on top and keep the shape from being a plain pill.
                    g.CompositingMode = CompositingMode.SourceCopy;
                    using (SolidBrush clear = new SolidBrush(Color.Transparent))
                    {
                        g.FillRectangle(clear, bx + bw * 0.44f, by + bw * 0.10f, bw * 0.12f, bh * 0.34f);
                    }
                    g.CompositingMode = mode;
                }
                else if (kind == DeviceKind.Keyboard)
                {
                    float kh = h * 0.62f;
                    float top = y + (h - kh) / 2f;

                    using (GraphicsPath body = RoundRect(x, top, w, kh, kh * 0.22f))
                        g.FillPath(brush, body);

                    g.CompositingMode = CompositingMode.SourceCopy;
                    using (SolidBrush clear = new SolidBrush(Color.Transparent))
                    {
                        g.FillRectangle(clear, x + w * 0.14f, top + kh * 0.24f, w * 0.72f, kh * 0.16f);
                        g.FillRectangle(clear, x + w * 0.14f, top + kh * 0.58f, w * 0.50f, kh * 0.16f);
                    }
                    g.CompositingMode = mode;
                }
                else if (kind == DeviceKind.Headset)
                {
                    using (Pen pen = new Pen(ink, Math.Max(1.1f, w * 0.24f)))
                    {
                        pen.StartCap = LineCap.Round;
                        pen.EndCap = LineCap.Round;
                        g.DrawArc(pen, x, y + h * 0.02f, w, h * 0.86f, 180f, 180f);
                    }

                    float cupW = Math.Max(1.2f, w * 0.32f);
                    float cupH = Math.Max(2.2f, h * 0.38f);
                    g.FillRectangle(brush, x, y + h * 0.54f, cupW, cupH);
                    g.FillRectangle(brush, x + w - cupW, y + h * 0.54f, cupW, cupH);
                }
            }
        }

        public static Icon ToBadgeIcon(int size, int? percent, bool charging, DeviceKind kind)
        {
            using (Bitmap bmp = RenderBadge(size, percent, charging, kind))
            {
                IntPtr handle = bmp.GetHicon();
                Icon icon = (Icon)Icon.FromHandle(handle).Clone();
                DestroyIcon(handle);
                return icon;
            }
        }
        private static readonly Color AccentGreen = Color.FromArgb(116, 221, 124);  // #74dd7c

        private static Color LevelColor(int percent)
        {
            if (percent >= 50) return AccentGreen;                          // #74dd7c
            if (percent >= 20) return Color.FromArgb(251, 213, 132);        // #fbd584
            return Color.FromArgb(252, 134, 132);                           // #fc8684
        }

        /// <summary>
        /// Writes a Windows .ico containing one PNG entry per size. PNG entries are
        /// what Vista and later prefer; a single-size icon would be resampled by
        /// Explorer and the tray, which is exactly the blur we are avoiding.
        /// </summary>
        public static void WriteIco(string path, int[] sizes)
        {
            List<byte[]> images = new List<byte[]>();

            foreach (int size in sizes)
            {
                using (Bitmap bmp = Render(size))
                using (MemoryStream ms = new MemoryStream())
                {
                    bmp.Save(ms, ImageFormat.Png);
                    images.Add(ms.ToArray());
                }
            }

            using (FileStream fs = File.Create(path))
            using (BinaryWriter w = new BinaryWriter(fs))
            {
                w.Write((ushort)0);              // reserved
                w.Write((ushort)1);              // type: icon
                w.Write((ushort)sizes.Length);

                long offset = 6 + 16 * sizes.Length;

                for (int i = 0; i < sizes.Length; i++)
                {
                    int s = sizes[i];
                    byte dim = (byte)(s >= 256 ? 0 : s);

                    w.Write(dim);                // width
                    w.Write(dim);                // height
                    w.Write((byte)0);            // palette
                    w.Write((byte)0);            // reserved
                    w.Write((ushort)1);          // colour planes
                    w.Write((ushort)32);         // bits per pixel
                    w.Write((uint)images[i].Length);
                    w.Write((uint)offset);

                    offset += images[i].Length;
                }

                foreach (byte[] image in images)
                {
                    w.Write(image);
                }
            }
        }

        private static GraphicsPath RoundRect(float x, float y, float w, float h, float radius)
        {
            GraphicsPath p = new GraphicsPath();
            float d = radius * 2f;

            p.AddArc(x, y, d, d, 180f, 90f);
            p.AddArc(x + w - d, y, d, d, 270f, 90f);
            p.AddArc(x + w - d, y + h - d, d, d, 0f, 90f);
            p.AddArc(x, y + h - d, d, d, 90f, 90f);
            p.CloseFigure();

            return p;
        }
    }
}
