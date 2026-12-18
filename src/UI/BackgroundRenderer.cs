using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;

namespace Voltide.UI
{
    /// <summary>
    /// The panel chrome in the Windows 11 style:
    ///   - flat themed backdrop (light #F3F3F3 / dark #202020)
    ///   - page title "Voltide" + subtitle top-left, system font
    ///   - refresh and close icon buttons top-right with a Fluent hover wash
    ///
    /// Everything is expressed in the original artboard units (941x573) and
    /// multiplied by the display scale, so the layout is unchanged at any DPI.
    /// </summary>
    public static class BackgroundRenderer
    {
        public const int DesignW = 941;
        public const int DesignH = 573;

        // card strip: x centered, y=152, 220x300 cards with 29px gaps
        public const int CardTop = 152;
        public const int CardGap = 29;

        // header type
        private const float TitleX = 44.87f;
        private const float TitleBaseline = 64f;
        private const float SubtitleBaseline = 90f;
        private const float TitlePx = 33f;
        private const float SubtitlePx = 13.5f;

        // ---------------------------------------------------------------- paths
        // Icon geometry kept verbatim from the original artboard so hit testing
        // and motion (spin / press) behave exactly as before.

        private const string ClosePathA =
            "M875.59,54.37s0,0,0,0l12.38-12.38c.75-.75.75-1.96,0-2.7-.75-.75-1.96-.75-2.7,0" +
            "l-11.03,11.03-11.03-11.03c-.75-.75-1.96-.75-2.71,0-.75.75-.75,1.96,0,2.7l11.03,11.03" +
            "-11.03,11.03c-.75.75-.75,1.96,0,2.7.37.37.86.56,1.35.56s.98-.19,1.35-.56l12.38-12.38s0,0,0,0Z";

        private const string ClosePathB =
            "M887.97,64.05l-7.2-7.2c-1.49-1.49-3.92-1.49-5.41,0l9.91,9.91c.37.37.86.56,1.35.56" +
            "s.98-.19,1.35-.56c.75-.75.75-1.96,0-2.7Z";

        private const string RefreshPathData =
            "M794.97,37.19c-8.45-.14-15.43,6.66-16.05,14.97l-1.12-1.12c-.75-.75-1.96-.75-2.71,0" +
            "-.75.75-.75,1.96,0,2.7l4.33,4.33c.36.36.85.56,1.35.56s.99-.2,1.35-.56l4.33-4.33" +
            "c.75-.75.75-1.96,0-2.7-.75-.75-1.96-.75-2.7,0l-1,1c.62-5.92,5.39-10.77,11.43-11.01" +
            ",7.03-.29,12.81,5.51,12.5,12.54-.22,5.05-3.67,9.51-8.51,10.95-3.83,1.14-7.79.32-10.77-1.95" +
            "-.12-.09-.29-.25-.5-.45-1.49-1.45-3.85-1.51-5.42-.14l1.04,1.19c2.94,3.37,7.1,5.51,11.57,5.68" +
            ",9,.33,16.43-6.89,16.43-15.82s-6.96-15.69-15.56-15.83Z";

        private static GraphicsPath _closePath;
        private static GraphicsPath _refresh;
        private static RectangleF _closeBox;
        private static RectangleF _refreshBox;

        /// <summary>Centre of the refresh icon's ring, in artboard units.</summary>
        private static readonly PointF RefreshPivot = new PointF(794.73f, 53.01f);

        private static void InitIcons()
        {
            if (_closePath != null) return;

            using (GraphicsPath a = SvgPath.Parse(ClosePathA))
            using (GraphicsPath b = SvgPath.Parse(ClosePathB))
            {
                _closePath = new GraphicsPath();
                _closePath.AddPath(a, false);
                _closePath.AddPath(b, false);
                _closeBox = _closePath.GetBounds();
            }

            _refresh = SvgPath.Parse(RefreshPathData);
            _refreshBox = _refresh.GetBounds();
        }

        private static RectangleF RefreshHit
        {
            get { InitIcons(); return Inflate(_refreshBox, 10f); }
        }

        private static RectangleF CloseHit
        {
            get { InitIcons(); return Inflate(_closeBox, 10f); }
        }

        /// <summary>
        /// Maps a client point back into artboard space. Returns 1 for refresh,
        /// 2 for close, 0 for nothing.
        /// </summary>
        public static int HitTest(int x, int y, int width, float scale)
        {
            InitIcons();

            float offsetX = width - DesignW * scale;
            float ax = (x - offsetX) / scale;
            float ay = y / scale;

            if (RefreshHit.Contains(ax, ay)) return 1;
            if (CloseHit.Contains(ax, ay)) return 2;
            return 0;
        }

        private static RectangleF Inflate(RectangleF r, float d)
        {
            return new RectangleF(r.X - d, r.Y - d, r.Width + d * 2f, r.Height + d * 2f);
        }

        // ----------------------------------------------------------- backdrop

        public static void DrawBackdrop(Graphics g, int w, int h, bool dark)
        {
            UiPalette pal = UiPalette.For(dark);
            using (SolidBrush brush = new SolidBrush(pal.PanelBg))
                g.FillRectangle(brush, 0, 0, w, h);
        }

        /// <summary>
        /// Edge fade over the card strip: a card scrolling out of the three visible
        /// slots dissolves into the panel background instead of being cut off by the
        /// window frame. Painted in the panel colour, so it follows the theme.
        /// </summary>
        public static void DrawEdgeFade(Graphics g, int w, int h, float scale, bool dark)
        {
            UiPalette pal = UiPalette.For(dark);

            int top = (int)Math.Round(CardTop * scale) - 4;
            int bottom = (int)Math.Round((CardTop + 300) * scale) + 8;
            if (top < 0) top = 0;
            if (bottom > h) bottom = h;

            int bandW = (int)Math.Round(110f * scale);
            if (bandW < 1) bandW = 1;

            DrawEdgeBand(g, new Rectangle(0, top, bandW, bottom - top), pal.PanelBg, true);
            DrawEdgeBand(g, new Rectangle(w - bandW, top, bandW, bottom - top), pal.PanelBg, false);
        }

        private static void DrawEdgeBand(Graphics g, Rectangle rect, Color color, bool left)
        {
            if (rect.Width <= 0 || rect.Height <= 0) return;

            PointF p1 = left ? new PointF(rect.Left, 0f) : new PointF(rect.Right, 0f);
            PointF p2 = left ? new PointF(rect.Right, 0f) : new PointF(rect.Left, 0f);

            using (LinearGradientBrush brush = new LinearGradientBrush(p1, p2, color, Color.FromArgb(0, color)))
            {
                ColorBlend blend = new ColorBlend();
                blend.Positions = new float[] { 0f, 0.55f, 1f };
                blend.Colors = new Color[]
                {
                    color,
                    Color.FromArgb(140, color),
                    Color.FromArgb(0, color)
                };
                brush.InterpolationColors = blend;
                g.FillRectangle(brush, rect);
            }
        }

        public static void DrawHeader(Graphics g, float scale, bool dark)
        {
            UiPalette pal = UiPalette.For(dark);

            Font title = FluentFont.Get(TitlePx * scale, true);
            Font sub = FluentFont.Get(SubtitlePx * scale, false);

            using (SolidBrush brush = new SolidBrush(pal.Text))
            using (StringFormat sf = new StringFormat(StringFormat.GenericTypographic))
            {
                sf.FormatFlags |= StringFormatFlags.NoWrap;
                g.DrawString("Voltide", title, brush, TitleX * scale,
                    TitleBaseline * scale - FluentFont.Ascent(title), sf);
            }

            using (SolidBrush brush = new SolidBrush(pal.Secondary))
            using (StringFormat sf = new StringFormat())
            {
                sf.FormatFlags |= StringFormatFlags.NoWrap;
                g.DrawString("无线外设电量", sub, brush, TitleX * scale,
                    SubtitleBaseline * scale - FluentFont.Ascent(sub), sf);
            }
        }

        // -------------------------------------------------------------- icons

        /// <summary>
        /// Icons stay pinned to the right edge when the window grows for extra cards,
        /// so the whole group is offset by the extra width and then scaled.
        /// </summary>
        public static void DrawIcons(Graphics g, int width, float scale,
                                     float spinAngle, float refreshHot, float refreshPress,
                                     float closeHot, float closePress, bool dark)
        {
            InitIcons();
            UiPalette pal = UiPalette.For(dark);

            GraphicsState state = g.Save();
            g.TranslateTransform(width - DesignW * scale, 0f);
            g.ScaleTransform(scale, scale);

            DrawHoverBackdrop(g, BoxCentre(_refreshBox), refreshHot, pal);
            DrawHoverBackdrop(g, BoxCentre(_closeBox), closeHot, pal);

            DrawIcon(g, _refresh, RefreshPivot, spinAngle, refreshHot, refreshPress, pal);
            DrawIcon(g, _closePath, BoxCentre(_closeBox), 0f, closeHot, closePress, pal);

            g.Restore(state);
        }

        private static PointF BoxCentre(RectangleF box)
        {
            return new PointF(box.Left + box.Width / 2f, box.Top + box.Height / 2f);
        }

        private static void DrawHoverBackdrop(Graphics g, PointF centre, float hot, UiPalette pal)
        {
            if (hot <= 0.01f) return;

            const float size = 36f;
            RectangleF rect = new RectangleF(centre.X - size / 2f, centre.Y - size / 2f, size, size);
            Color fill = Color.FromArgb(
                (int)Math.Round(pal.Hover.A * Math.Min(1f, hot)), pal.Hover.R, pal.Hover.G, pal.Hover.B);

            using (GraphicsPath p = Round(rect, 4f))
            using (SolidBrush b = new SolidBrush(fill))
                g.FillPath(b, p);
        }

        private static void DrawIcon(Graphics g, GraphicsPath path, PointF pivot,
                                     float angle, float hot, float press, UiPalette pal)
        {
            float cx = pivot.X;
            float cy = pivot.Y;

            GraphicsState state = g.Save();

            g.TranslateTransform(cx, cy);
            if (angle != 0f) g.RotateTransform(angle);
            if (press < 0.999f) g.ScaleTransform(press, press);
            g.TranslateTransform(-cx, -cy);

            using (SolidBrush brush = new SolidBrush(Blend(pal.Muted, pal.Text, hot)))
            {
                g.FillPath(brush, path);
            }

            g.Restore(state);
        }

        private static GraphicsPath Round(RectangleF r, float radius)
        {
            GraphicsPath p = new GraphicsPath();
            float d = radius * 2f;
            p.AddArc(r.X, r.Y, d, d, 180f, 90f);
            p.AddArc(r.Right - d, r.Y, d, d, 270f, 90f);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0f, 90f);
            p.AddArc(r.X, r.Bottom - d, d, d, 90f, 90f);
            p.CloseFigure();
            return p;
        }

        private static Color Blend(Color from, Color to, float t)
        {
            if (t <= 0f) return from;
            if (t >= 1f) return to;
            return Color.FromArgb(
                (int)(from.R + (to.R - from.R) * t),
                (int)(from.G + (to.G - from.G) * t),
                (int)(from.B + (to.B - from.B) * t));
        }
    }
}
