using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using Voltide.Core;

namespace Voltide.UI
{
    /// <summary>
    /// One device card, in the Windows 11 Fluent card style:
    ///
    ///   VALKYRIE            brand (small, secondary)
    ///   VK 87 Max V2        model (semibold)
    ///   92%                 level (large, coloured by tier)
    ///   电池放电中           status
    ///   ████████████░░░░     rounded level bar
    ///   2.4G          20:45  source / last update
    ///
    /// The surface is a rounded rect with a hairline outline and a soft shadow.
    /// Everything is drawn directly per frame from the palette, so light/dark
    /// switches need no cache invalidation and an idle panel repaints nothing.
    /// </summary>
    public static class CardRenderer
    {
        public const float DesignW = 220f;
        public const float DesignH = 300f;
        public const float DesignRadius = 8f;

        private const float PadX = 20f;
        private const float BrandBaseline = 32f;
        private const float ModelBaseline = 52f;
        private const float PctBaseline = 106f;
        private const float StatusBaseline = 128f;
        private const float BarY = 224f;
        private const float BarH = 8f;
        private const float MetaBaseline = 254f;

        public static void Draw(Graphics g, RectangleF card, DeviceSnapshot snap,
                                float lastPct, float shownPct, float opacity, float dim, bool dark)
        {
            if (opacity <= 0.01f) return;

            UiPalette pal = UiPalette.For(dark);
            CardText t = CardText.From(snap, lastPct);

            float k = card.Width / DesignW;
            float sx = k;
            float sy = card.Height / DesignH;
            float alpha = Math.Min(1f, Math.Max(0f, opacity));
            float dimAmt = 1f - Math.Min(1f, Math.Max(0f, dim));

            // --- shadow + surface ---
            float radius = DesignRadius * k;
            if (alpha > 0.99f)
            {
                using (SolidBrush sb = new SolidBrush(ScaleAlpha(pal.Shadow, 0.55f)))
                using (GraphicsPath sh = RoundRect(new RectangleF(
                           card.X + 1f * k, card.Y + 3f * k, card.Width - 2f * k, card.Height), radius))
                    g.FillPath(sb, sh);

                using (SolidBrush sb = new SolidBrush(ScaleAlpha(pal.Shadow, 0.35f)))
                using (GraphicsPath sh = RoundRect(new RectangleF(
                           card.X, card.Y + 5f * k, card.Width, card.Height), radius + 1f * k))
                    g.FillPath(sb, sh);
            }

            using (GraphicsPath body = RoundRect(card, radius))
            {
                using (SolidBrush b = new SolidBrush(WithAlpha(pal.CardBg, alpha)))
                    g.FillPath(b, body);

                using (Pen pen = new Pen(WithAlpha(pal.CardBorder, alpha), Math.Max(1f, k)))
                {
                    pen.Alignment = PenAlignment.Inset;
                    g.DrawPath(pen, body);
                }
            }

            Color primary = WithAlpha(Mix(pal.Text, pal.Muted, dimAmt), alpha);
            Color secondary = WithAlpha(Mix(pal.Secondary, pal.Muted, dimAmt), alpha);
            Color muted = WithAlpha(pal.Muted, alpha);

            float left = card.Left + PadX * sx;
            float right = card.Right - PadX * sx;

            // brand
            DrawText(g, string.IsNullOrEmpty(t.Brand) ? "" : t.Brand.ToUpperInvariant(),
                FluentFont.Get(10.5f * sx, false), left, card.Top + BrandBaseline * sy, secondary);

            // model
            DrawTextFit(g, t.Model, 14.5f * sx, true, left, right - left,
                card.Top + ModelBaseline * sy, primary);

            // percentage
            Color tone = t.HasLiveLevel ? pal.ToneFor(t.Percent, false) : pal.Muted;
            Color pctColor = t.Percent.HasValue
                ? WithAlpha(Mix(tone, pal.Muted, dimAmt * 0.6f), alpha)
                : muted;
            DrawText(g, t.Pct, FluentFont.Get(38f * sx, true), left, card.Top + PctBaseline * sy, pctColor);

            // status
            DrawText(g, t.Status, FluentFont.Get(11.5f * sx, false), left,
                card.Top + StatusBaseline * sy, secondary);

            // level bar
            float barW = right - left;
            float barTop = card.Top + BarY * sy;
            float barH = BarH * sy;
            float barR = barH / 2f;

            using (GraphicsPath track = RoundRect(new RectangleF(left, barTop, barW, barH), barR))
            using (SolidBrush tb = new SolidBrush(WithAlpha(pal.Track, alpha)))
                g.FillPath(tb, track);

            float pctFill = shownPct;
            if (pctFill < 0f) pctFill = 0f;
            if (pctFill > 100f) pctFill = 100f;
            float fillW = barW * pctFill / 100f;
            if (fillW >= 1f)
            {
                Color fill = t.HasLiveLevel ? pal.ToneFor(t.Percent, false) : pal.Muted;
                fill = WithAlpha(Mix(fill, pal.Muted, dimAmt * 0.6f), alpha);
                using (GraphicsPath fp = RoundRect(
                           new RectangleF(left, barTop, Math.Max(barH, fillW), barH), barR))
                using (SolidBrush fb = new SolidBrush(fill))
                    g.FillPath(fb, fp);
            }

            // meta line: source left, time right
            DrawText(g, t.Source, FluentFont.Get(10.5f * sx, false), left,
                card.Top + MetaBaseline * sy, muted);

            if (!string.IsNullOrEmpty(t.Time))
            {
                Font metaFont = FluentFont.Get(10.5f * sx, false);
                float tw = Measure(g, t.Time, metaFont);
                DrawText(g, t.Time, metaFont, right - tw,
                    card.Top + MetaBaseline * sy, muted);
            }
        }

        // -------------------------------------------------------------- text

        private struct CardText
        {
            public string Brand;
            public string Model;
            public string Pct;
            public string Status;
            public string Source;
            public string Time;
            public int? Percent;
            public bool HasLiveLevel;

            public static CardText From(DeviceSnapshot snap, float lastPct)
            {
                CardText t = new CardText();
                t.Brand = "UNKNOWN";
                t.Model = "";
                t.Pct = "--";
                t.Status = "未连接";
                t.Source = "";
                t.Time = "";
                t.Percent = null;
                t.HasLiveLevel = false;

                if (snap == null) return t;

                if (snap.Info != null)
                {
                    if (snap.Info.Brand != null) t.Brand = snap.Info.Brand;
                    if (snap.Info.Model != null) t.Model = snap.Info.Model;
                }

                DeviceReading r = snap.Reading;
                if (r == null) return t;

                t.HasLiveLevel = r.Online && r.Percent.HasValue;

                int? shown = null;
                if (r.Percent.HasValue) shown = r.Percent;
                else if (lastPct > 0.5f) shown = (int?)Math.Round(lastPct);

                t.Percent = shown;
                t.Pct = shown.HasValue ? shown.Value + "%" : "--";

                // Same state order as always: charging, awake without a level,
                // asleep, unknown charge state, discharging.
                if (r.Charging) t.Status = "电池充电中";
                else if (r.Online && !r.Percent.HasValue) t.Status = "无电量上报";
                else if (r.Sleeping || !r.Online) t.Status = "设备休眠中";
                else if (!r.ChargingKnown) t.Status = "充电状态未知";
                else t.Status = "电池放电中";

                t.Source = r.Detail ?? "";
                t.Time = (r.Online && r.UpdatedAt != default(DateTime))
                    ? r.UpdatedAt.ToString("HH:mm")
                    : "";
                return t;
            }
        }

        private static void DrawText(Graphics g, string text, Font font, float x,
                                     float baselineY, Color color)
        {
            if (string.IsNullOrEmpty(text)) return;

            bool cjk = HasCjk(text);
            using (StringFormat sf = cjk
                       ? new StringFormat()
                       : new StringFormat(StringFormat.GenericTypographic))
            using (SolidBrush brush = new SolidBrush(color))
            {
                float ascent = FluentFont.Ascent(font);
                g.DrawString(text, font, brush, x, baselineY - ascent, sf);
            }
        }

        /// <summary>Shrinks a font until the string fits maxWidth (floor at 9 px).</summary>
        private static void DrawTextFit(Graphics g, string text, float px, bool bold,
                                        float x, float maxWidth, float baselineY, Color color)
        {
            if (string.IsNullOrEmpty(text)) return;

            Font font = FluentFont.Get(px, bold);
            float width = Measure(g, text, font);
            if (width > maxWidth && width > 0f)
            {
                float fitted = Math.Max(9f, px * (maxWidth / width));
                font = FluentFont.Get(fitted, bold);
            }
            DrawText(g, text, font, x, baselineY, color);
        }

        private static float Measure(Graphics g, string text, Font font)
        {
            bool cjk = HasCjk(text);
            using (StringFormat sf = cjk
                       ? new StringFormat()
                       : new StringFormat(StringFormat.GenericTypographic))
            {
                return g.MeasureString(text, font, int.MaxValue, sf).Width;
            }
        }

        internal static bool HasCjk(string s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if ((c >= 0x2E80 && c <= 0x9FFF)
                    || (c >= 0x3000 && c <= 0x303F)
                    || (c >= 0xFF00 && c <= 0xFFEF)) return true;
            }
            return false;
        }

        // ------------------------------------------------------------ helpers

        private static GraphicsPath RoundRect(RectangleF r, float radius)
        {
            GraphicsPath p = new GraphicsPath();
            float d = radius * 2f;
            if (d <= 0f)
            {
                p.AddRectangle(r);
                return p;
            }
            p.AddArc(r.X, r.Y, d, d, 180f, 90f);
            p.AddArc(r.Right - d, r.Y, d, d, 270f, 90f);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0f, 90f);
            p.AddArc(r.X, r.Bottom - d, d, d, 90f, 90f);
            p.CloseFigure();
            return p;
        }

        private static Color WithAlpha(Color c, float alpha)
        {
            if (alpha >= 0.999f) return c;
            if (alpha <= 0f) alpha = 0f;
            return Color.FromArgb((int)Math.Round(c.A * alpha), c.R, c.G, c.B);
        }

        private static Color ScaleAlpha(Color c, float factor)
        {
            int a = (int)Math.Round(c.A * factor);
            if (a > 255) a = 255;
            if (a < 0) a = 0;
            return Color.FromArgb(a, c.R, c.G, c.B);
        }

        private static Color Mix(Color a, Color b, float t)
        {
            if (t <= 0f) return a;
            if (t >= 1f) return b;
            return Color.FromArgb(
                (int)(a.R + (b.R - a.R) * t),
                (int)(a.G + (b.G - a.G) * t),
                (int)(a.B + (b.B - a.B) * t));
        }
    }
}
