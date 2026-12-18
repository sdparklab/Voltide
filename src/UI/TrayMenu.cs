using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Voltide.UI
{
    internal enum MenuRowKind
    {
        Level,      // name + battery glyph + percentage
        Asleep      // dimmed row: last level + 休眠, or 休眠中
    }

    internal class MenuRow
    {
        public string Name;
        public int? Percent;
        public bool GreyValue;   // sleeping row: last level shown dimmed
        public MenuRowKind Kind;
    }

    /// <summary>
    /// The tray menu, in the Windows 11 context-menu style:
    ///
    ///   [  VK 87 Max V2   ▮▮▮▯  91%  ]   device rows: name, battery glyph, level
    ///   [  VK M5 EVO      ▮▮▮▮ 100%  ]
    ///   --------------------------------
    ///   [  开机启动                 (o) ]   Win11 toggle switch
    ///   [  退出 Voltide               ]   hover-highlighted action
    ///
    /// Light/dark colors follow the system app theme, the typeface is the system
    /// UI face (Microsoft YaHei UI / Segoe UI), and rounding comes from DWM.
    /// </summary>
    internal class MenuPanel : Control
    {
        private const float W = 292f;
        private const float SidePad = 4f;
        private const float TopPad = 6f;
        private const float BottomPad = 6f;
        private const float DeviceRowH = 40f;
        private const float ActionRowH = 36f;
        private const float SeparatorH = 9f;
        private const float ItemRadius = 4f;
        private const float MenuRadius = 8f;
        private const float ContentPadX = 14f;
        private const float ToggleW = 40f;
        private const float ToggleH = 20f;
        private const float BatteryW = 24f;
        private const float BatteryH = 13f;
        private const float BatteryGap = 7f;

        private readonly List<MenuRow> _rows;
        private readonly float _scale;
        private readonly UiPalette _pal;
        private readonly Font _font;
        private int _hot = -1;

        public event EventHandler QuitRequested;
        public event EventHandler AutostartToggled;

        private bool _autostartOn;
        private bool _autostartEnabled = true;

        /// <summary>Current switch position, read back by the host when it saves.</summary>
        public bool AutostartOn
        {
            get { return _autostartOn; }
            set { _autostartOn = value; Invalidate(); }
        }

        /// <summary>False when the process is not a real Voltide.exe (in-memory dev build),
        /// where writing a Run entry would point at powershell.exe instead.</summary>
        public bool AutostartEnabled
        {
            get { return _autostartEnabled; }
            set { _autostartEnabled = value; Invalidate(); }
        }

        public MenuPanel(List<MenuRow> rows, float scale, bool dark)
        {
            _rows = rows ?? new List<MenuRow>();
            _scale = scale;
            _pal = UiPalette.For(dark);
            _font = CreateFont(14f * scale);

            SetStyle(ControlStyles.OptimizedDoubleBuffer
                     | ControlStyles.AllPaintingInWmPaint
                     | ControlStyles.UserPaint, true);
            SetStyle(ControlStyles.Selectable, false);

            Margin = Padding.Empty;
            Size = new Size((int)Math.Round(W * scale), (int)Math.Round(TotalHeight() * scale));
            BackColor = _pal.Bg;
        }

        private static Font CreateFont(float pixelSize)
        {
            return FluentFont.Get(pixelSize, false);
        }

        private int ItemCount { get { return _rows.Count + 2; } }   // devices + autostart + quit

        private float TotalHeight()
        {
            return TopPad + _rows.Count * DeviceRowH + SeparatorH + 2f * ActionRowH + BottomPad;
        }

        private float RowTop(int index)
        {
            if (index < _rows.Count) return TopPad + index * DeviceRowH;
            float actionsTop = TopPad + _rows.Count * DeviceRowH + SeparatorH;
            return actionsTop + (index - _rows.Count) * ActionRowH;
        }

        private float SeparatorY
        {
            get { return TopPad + _rows.Count * DeviceRowH + SeparatorH / 2f; }
        }

        // --------------------------------------------------------------- input

        private int RowAt(int y)
        {
            for (int i = 0; i < ItemCount; i++)
            {
                float top = RowTop(i) * _scale;
                float h = (i < _rows.Count ? DeviceRowH : ActionRowH) * _scale;
                if (y >= top && y < top + h) return i;
            }
            return -1;
        }

        private bool IsInteractive(int index)
        {
            return index >= _rows.Count && index < ItemCount;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            int hit = RowAt(e.Y);
            if (!IsInteractive(hit)) hit = -1;
            if (hit != _hot)
            {
                _hot = hit;
                Cursor = hit >= 0 ? Cursors.Hand : Cursors.Default;
                Invalidate();
            }
            base.OnMouseMove(e);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            if (_hot != -1)
            {
                _hot = -1;
                Cursor = Cursors.Default;
                Invalidate();
            }
            base.OnMouseLeave(e);
        }

        protected override void OnMouseClick(MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) { base.OnMouseClick(e); return; }

            int hit = RowAt(e.Y);

            if (hit == _rows.Count && _autostartEnabled)
            {
                _autostartOn = !_autostartOn;
                Invalidate();
                if (AutostartToggled != null) AutostartToggled(this, EventArgs.Empty);
            }
            else if (hit == _rows.Count + 1)
            {
                if (QuitRequested != null) QuitRequested(this, EventArgs.Empty);
            }

            base.OnMouseClick(e);
        }

        // -------------------------------------------------------------- paint

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

            float s = _scale;

            using (SolidBrush bg = new SolidBrush(_pal.Bg))
                g.FillRectangle(bg, 0f, 0f, Width, Height);

            using (GraphicsPath border = Round(
                       new RectangleF(0.5f * s, 0.5f * s, Width - 1f * s, Height - 1f * s), MenuRadius * s))
            using (Pen pen = new Pen(_pal.Border, Math.Max(1f, s)))
                g.DrawPath(pen, border);

            for (int i = 0; i < _rows.Count; i++) DrawDeviceRow(g, s, i);
            DrawSeparator(g, s);
            DrawAutostartRow(g, s, _rows.Count);
            DrawQuitRow(g, s, _rows.Count + 1);
        }

        private void DrawDeviceRow(Graphics g, float s, int index)
        {
            MenuRow row = _rows[index];
            float top = RowTop(index) * s;
            float h = DeviceRowH * s;
            float rightEdge = (W - ContentPadX) * s;

            bool asleep = row.Kind == MenuRowKind.Asleep;
            bool hasLevel = row.Percent.HasValue;
            int pct = hasLevel ? row.Percent.Value : 0;

            string value;
            Color valueColor;
            Color tone;
            if (asleep)
            {
                value = hasLevel ? (pct + "% · 休眠") : "休眠中";
                valueColor = _pal.Muted;
                tone = _pal.Muted;
            }
            else
            {
                value = hasLevel ? (pct + "%") : "--";
                tone = _pal.ToneFor(row.Percent, false);
                valueColor = hasLevel ? tone : _pal.Muted;
            }

            using (StringFormat measure = new StringFormat(StringFormat.GenericTypographic))
            {
                measure.FormatFlags |= StringFormatFlags.NoWrap;
                SizeF vs = g.MeasureString(value, _font, int.MaxValue, measure);

                float valueX = rightEdge - vs.Width;
                float battX = valueX - BatteryGap * s - BatteryW * s;
                float battY = top + (h - BatteryH * s) / 2f;
                DrawBattery(g, s, battX, battY, hasLevel ? pct : -1, tone, asleep || row.GreyValue);

                using (StringFormat rf = new StringFormat(StringFormat.GenericTypographic))
                {
                    rf.Alignment = StringAlignment.Far;
                    rf.LineAlignment = StringAlignment.Center;
                    rf.FormatFlags |= StringFormatFlags.NoWrap;
                    using (SolidBrush b = new SolidBrush(valueColor))
                        g.DrawString(value, _font, b, new RectangleF(valueX - 2f * s, top, vs.Width + 4f * s, h), rf);
                }

                float nameX = ContentPadX * s;
                float nameW = Math.Max(10f * s, battX - 8f * s - nameX);
                using (StringFormat nf = new StringFormat())
                {
                    nf.Alignment = StringAlignment.Near;
                    nf.LineAlignment = StringAlignment.Center;
                    nf.Trimming = StringTrimming.EllipsisCharacter;
                    nf.FormatFlags |= StringFormatFlags.NoWrap;
                    using (SolidBrush b = new SolidBrush(asleep ? _pal.Muted : _pal.Text))
                        g.DrawString(row.Name ?? "", _font, b, new RectangleF(nameX, top, nameW, h), nf);
                }
            }
        }

        private void DrawBattery(Graphics g, float s, float x, float y, int percent, Color tone, bool stale)
        {
            float w = BatteryW * s;
            float h = BatteryH * s;
            float nubW = Math.Max(2f, w * 0.085f);
            float bodyW = w - nubW - 1f * s;
            float radius = Math.Max(1.5f, h * 0.26f);
            Color outline = stale ? _pal.Muted : _pal.Text;
            float stroke = Math.Max(1.2f, 1.2f * s);

            using (GraphicsPath body = Round(new RectangleF(x, y, bodyW, h), radius))
            using (Pen pen = new Pen(outline, stroke))
            {
                pen.LineJoin = LineJoin.Round;
                g.DrawPath(pen, body);
            }

            float nubH = h * 0.42f;
            using (GraphicsPath nub = Round(
                       new RectangleF(x + bodyW + 0.4f * s, y + (h - nubH) / 2f, nubW, nubH), Math.Max(1f, 1.5f * s)))
            using (SolidBrush nb = new SolidBrush(outline))
                g.FillPath(nb, nub);

            if (percent >= 0)
            {
                float inset = Math.Max(1.6f * s, h * 0.16f);
                float innerW = bodyW - inset * 2f;
                float innerH = h - inset * 2f;
                float fw = innerW * Math.Min(1f, percent / 100f);
                if (fw >= 1f)
                {
                    using (GraphicsPath fillPath = Round(
                               new RectangleF(x + inset, y + inset, Math.Max(fw, 1f), innerH),
                               Math.Max(1f, radius - inset * 0.6f)))
                    using (SolidBrush fb = new SolidBrush(tone))
                        g.FillPath(fb, fillPath);
                }
            }
        }

        private void DrawSeparator(Graphics g, float s)
        {
            float y = SeparatorY * s;
            using (Pen pen = new Pen(_pal.Separator, Math.Max(1f, s)))
                g.DrawLine(pen, (ContentPadX - 4f) * s, y, (W - ContentPadX + 4f) * s, y);
        }

        private void DrawAutostartRow(Graphics g, float s, int index)
        {
            float top = RowTop(index) * s;
            float h = ActionRowH * s;

            if (_hot == index) DrawHover(g, s, top, h);

            DrawActionLabel(g, s, "开机启动", top, h, _autostartEnabled ? _pal.Text : _pal.Muted);
            DrawToggle(g, s, top, h);
        }

        private void DrawQuitRow(Graphics g, float s, int index)
        {
            float top = RowTop(index) * s;
            float h = ActionRowH * s;

            if (_hot == index) DrawHover(g, s, top, h);

            DrawActionLabel(g, s, "退出 Voltide", top, h, _pal.Text);
        }

        private void DrawActionLabel(Graphics g, float s, string text, float top, float h, Color color)
        {
            using (StringFormat nf = new StringFormat())
            {
                nf.Alignment = StringAlignment.Near;
                nf.LineAlignment = StringAlignment.Center;
                nf.FormatFlags |= StringFormatFlags.NoWrap;
                using (SolidBrush b = new SolidBrush(color))
                    g.DrawString(text, _font, b, new RectangleF(ContentPadX * s, top, 180f * s, h), nf);
            }
        }

        private void DrawHover(Graphics g, float s, float top, float h)
        {
            using (GraphicsPath p = Round(
                       new RectangleF(SidePad * s, top + 1f * s, (W - 2f * SidePad) * s, h - 2f * s), ItemRadius * s))
            using (SolidBrush b = new SolidBrush(_pal.Hover))
                g.FillPath(b, p);
        }

        private void DrawToggle(Graphics g, float s, float top, float h)
        {
            float tw = ToggleW * s;
            float th = ToggleH * s;
            float tx = (W - ContentPadX) * s - tw;
            float ty = top + (h - th) / 2f;
            float radius = th / 2f;
            float knobR = th * 0.28f;
            float knobCx = _autostartOn ? tx + tw - th / 2f : tx + th / 2f;
            float knobCy = ty + th / 2f;

            if (_autostartOn)
            {
                using (GraphicsPath track = Round(new RectangleF(tx, ty, tw, th), radius))
                using (SolidBrush tb = new SolidBrush(_autostartEnabled ? _pal.Accent : _pal.Muted))
                    g.FillPath(tb, track);
                using (SolidBrush kb = new SolidBrush(Color.White))
                    g.FillEllipse(kb, knobCx - knobR, knobCy - knobR, knobR * 2f, knobR * 2f);
            }
            else
            {
                using (GraphicsPath track = Round(
                           new RectangleF(tx + 0.5f * s, ty + 0.5f * s, tw - 1f * s, th - 1f * s), radius))
                using (Pen pen = new Pen(_pal.Muted, Math.Max(1.2f, 1.4f * s)))
                {
                    g.DrawPath(pen, track);
                }
                using (SolidBrush kb = new SolidBrush(_pal.Muted))
                    g.FillEllipse(kb, knobCx - knobR, knobCy - knobR, knobR * 2f, knobR * 2f);
            }
        }

        // ------------------------------------------------------------ helpers

        private static GraphicsPath Round(RectangleF r, float radius)
        {
            GraphicsPath p = new GraphicsPath();
            float d = radius * 2f;

            if (d <= 0f)
            {
                p.AddRectangle(r);
                return p;
            }

            p.AddArc(r.Left, r.Top, d, d, 180f, 90f);
            p.AddArc(r.Right - d, r.Top, d, d, 270f, 90f);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0f, 90f);
            p.AddArc(r.Left, r.Bottom - d, d, d, 90f, 90f);
            p.CloseFigure();

            return p;
        }

        protected override void Dispose(bool disposing)
        {
            // _font comes from FluentFont's process-wide cache and must not be
            // disposed here: the main panel shares the same instance.
            base.Dispose(disposing);
        }
    }

    /// <summary>
    /// Borderless popup that hosts the panel.
    ///
    /// A ContextMenuStrip was the obvious host but it lays its items out with its own
    /// padding (left the dark strip down two edges) and, when shown manually, did not
    /// always close on an outside click. Owning the window fixes both: exact client
    /// size, no system chrome, and Deactivate does the dismissing.
    /// </summary>
    internal class TrayMenuForm : Form
    {
        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

        public MenuPanel Panel { get; set; }

        private bool _armed;
        private System.Windows.Forms.Timer _armTimer;

        public TrayMenuForm()
        {
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            DoubleBuffered = true;
            Padding = Padding.Empty;
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= 0x00000080;    // WS_EX_TOOLWINDOW: keep it out of Alt+Tab
                cp.ClassStyle |= 0x00020000; // CS_DROPSHADOW: native-style soft shadow
                return cp;
            }
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);

            // Corners come from DWM, not SetWindowRgn. A region is a 1-bit mask, so the
            // arc is stair-stepped at every DPI; DWM rounds during composition and the
            // edge is antialiased.
            try
            {
                int preference = 2;   // DWMWCP_ROUND
                DwmSetWindowAttribute(Handle, 33 /* DWMWA_WINDOW_CORNER_PREFERENCE */,
                                      ref preference, sizeof(int));
            }
            catch
            {
            }

            // Ignore the Deactivate that fires from the click that opened us.
            // Reused rather than recreated per show: a popup dismissed inside 150 ms
            // used to leave its timer running until the first tick.
            _armed = false;

            if (_armTimer == null)
            {
                _armTimer = new System.Windows.Forms.Timer();
                _armTimer.Interval = 150;
                _armTimer.Tick += delegate
                {
                    _armTimer.Stop();
                    _armed = true;
                };
            }

            _armTimer.Stop();
            _armTimer.Start();
        }

        protected override void OnDeactivate(EventArgs e)
        {
            base.OnDeactivate(e);
            if (_armed) Close();
        }

        protected override bool ProcessDialogKey(Keys keyData)
        {
            if (keyData == Keys.Escape) { Close(); return true; }
            return base.ProcessDialogKey(keyData);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && _armTimer != null)
            {
                _armTimer.Stop();
                _armTimer.Dispose();
                _armTimer = null;
            }
            base.Dispose(disposing);
        }
    }
}
