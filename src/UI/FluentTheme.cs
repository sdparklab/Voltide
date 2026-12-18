using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Text;
using System.Windows.Forms;

namespace Voltide.UI
{
    /// <summary>
    /// System light/dark theme flag (Windows 10/11 "Choose your default app mode").
    /// Read on every open so both the panel and the tray menu follow a live switch.
    /// </summary>
    internal static class WinTheme
    {
        public static bool IsDark()
        {
            try
            {
                using (Microsoft.Win32.RegistryKey key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                           @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                {
                    if (key != null)
                    {
                        object raw = key.GetValue("AppsUseLightTheme");
                        if (raw is int) return (int)raw == 0;
                    }
                }
            }
            catch
            {
            }
            return false;
        }
    }

    /// <summary>Windows 11 Fluent colors shared by the panel and the tray menu.</summary>
    internal struct UiPalette
    {
        public Color Bg;          // tray menu surface
        public Color PanelBg;     // main panel backdrop
        public Color CardBg;      // device card surface
        public Color CardBorder;  // 1 px card outline
        public Color Text;        // primary text
        public Color Secondary;   // secondary text
        public Color Muted;       // tertiary / disabled
        public Color Hover;       // hover wash
        public Color Separator;   // divider lines
        public Color Border;      // menu outline
        public Color Accent;      // Windows accent blue
        public Color Good;        // battery tiers
        public Color Warn;
        public Color Low;
        public Color Track;       // progress track
        public Color Shadow;      // drop shadow

        public Color ToneFor(int? percent, bool muted)
        {
            if (muted || !percent.HasValue) return Muted;
            int p = percent.Value;
            if (p >= 50) return Good;
            if (p >= 20) return Warn;
            return Low;
        }

        public static UiPalette For(bool dark)
        {
            UiPalette p = new UiPalette();
            if (dark)
            {
                p.Bg = Color.FromArgb(44, 44, 44);                  // #2C2C2C
                p.PanelBg = Color.FromArgb(32, 32, 32);             // #202020
                p.CardBg = Color.FromArgb(43, 43, 43);              // #2B2B2B
                p.CardBorder = Color.FromArgb(62, 62, 62);          // #3E3E3E
                p.Text = Color.FromArgb(255, 255, 255);
                p.Secondary = Color.FromArgb(200, 200, 200);
                p.Muted = Color.FromArgb(170, 170, 170);
                p.Hover = Color.FromArgb(20, 255, 255, 255);
                p.Separator = Color.FromArgb(26, 255, 255, 255);
                p.Border = Color.FromArgb(34, 255, 255, 255);
                p.Accent = Color.FromArgb(96, 205, 255);            // #60CDFF
                p.Good = Color.FromArgb(108, 203, 95);              // #6CCB5F
                p.Warn = Color.FromArgb(247, 185, 85);              // #F7B955
                p.Low = Color.FromArgb(255, 153, 164);              // #FF99A4
                p.Track = Color.FromArgb(69, 69, 69);               // #454545
                p.Shadow = Color.FromArgb(90, 0, 0, 0);
            }
            else
            {
                p.Bg = Color.FromArgb(249, 249, 249);               // #F9F9F9
                p.PanelBg = Color.FromArgb(243, 243, 243);          // #F3F3F3
                p.CardBg = Color.FromArgb(255, 255, 255);           // #FFFFFF
                p.CardBorder = Color.FromArgb(221, 221, 221);       // #DDDDDD
                p.Text = Color.FromArgb(26, 26, 26);
                p.Secondary = Color.FromArgb(96, 96, 96);
                p.Muted = Color.FromArgb(117, 117, 117);
                p.Hover = Color.FromArgb(18, 0, 0, 0);
                p.Separator = Color.FromArgb(26, 0, 0, 0);
                p.Border = Color.FromArgb(30, 0, 0, 0);
                p.Accent = Color.FromArgb(0, 103, 192);             // #0067C0
                p.Good = Color.FromArgb(16, 124, 16);               // #107C10
                p.Warn = Color.FromArgb(157, 93, 0);                // #9D5D00
                p.Low = Color.FromArgb(196, 43, 28);                // #C42B1C
                p.Track = Color.FromArgb(230, 230, 230);            // #E6E6E6
                p.Shadow = Color.FromArgb(26, 0, 0, 0);
            }
            return p;
        }
    }

    /// <summary>
    /// System UI typeface cache: Microsoft YaHei UI on Chinese Windows, Segoe UI
    /// elsewhere. Pixel sizes (like FontManager) so DPI scaling is done by callers.
    /// </summary>
    internal static class FluentFont
    {
        private static readonly Dictionary<string, Font> Cache = new Dictionary<string, Font>();
        private static string _family;

        private static string Family
        {
            get
            {
                if (_family != null) return _family;
                string[] names = { "Microsoft YaHei UI", "Segoe UI" };
                for (int i = 0; i < names.Length; i++)
                {
                    try
                    {
                        using (Font probe = new Font(names[i], 12f))
                        {
                            _family = names[i];
                            return _family;
                        }
                    }
                    catch
                    {
                    }
                }
                _family = SystemFonts.MessageBoxFont.FontFamily.Name;
                return _family;
            }
        }

        public static Font Get(float pixelSize, bool bold)
        {
            if (pixelSize < 1f) pixelSize = 1f;
            string key = pixelSize.ToString("F1") + (bold ? "b" : "r");
            Font font;
            if (Cache.TryGetValue(key, out font)) return font;

            font = new Font(Family, pixelSize, bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Pixel);
            Cache[key] = font;
            return font;
        }

        public static float Ascent(Font font)
        {
            float em = font.FontFamily.GetEmHeight(font.Style);
            if (em <= 0f) return font.Size * 0.8f;
            return font.FontFamily.GetCellAscent(font.Style) * font.Size / em;
        }
    }
}
