using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Voltide.Core;

namespace Voltide.UI
{
    public class TrayApp : IDisposable
    {
        private readonly DeviceManager _manager;
        private readonly NotifyIcon _tray;
        private readonly MainForm _form;
        private readonly System.Windows.Forms.Timer _timer;

        private bool _trayIconInit;
        private bool _trayIconDark;
        private int _trayIconSize;

        private bool _refreshing;
        private bool _refreshQueued;

        // A second right-click replaces the popup instead of stacking another copy.
        private TrayMenuForm _menuForm;


        internal static readonly Color MenuMuted = Color.FromArgb(135, 135, 135); // card status line

        public TrayApp()
        {
            _manager = new DeviceManager();

            _form = new MainForm(_manager);
            _form.FormClosing += delegate(object s, FormClosingEventArgs e)
            {
                if (e.CloseReason == CloseReason.UserClosing)
                {
                    e.Cancel = true;
                    _form.Hide();
                }
            };
            _form.RefreshRequested += delegate { RefreshNow(); };

            // force handle creation so cross-thread marshalling works immediately
            IntPtr handle = _form.Handle;

            bool dark = WinTheme.IsDark();
            int iconSize = SmallIconSize();

            _tray = CreateTrayIcon(LineArtIcon(dark, iconSize), true);
            _trayIconInit = true;
            _trayIconDark = dark;
            _trayIconSize = iconSize;

            _form.RefreshSeconds = LoadRefreshSeconds();
            _form.RefreshRateChanged += delegate
            {
                SaveRefreshSeconds(_form.RefreshSeconds);
                ApplyInterval();
            };

            _timer = new System.Windows.Forms.Timer();
            _timer.Interval = _form.RefreshSeconds * 1000;
            _timer.Tick += delegate
            {
                // Keep the footprint small: the receiver shares its input pipe with
                // G HUB, and every request we send is broadcast to it too. It also
                // stops answering for a while if it is polled too hard, which showed
                // up as cards flapping between "97%" and "asleep".
                ApplyInterval();
                RefreshNow();
            };
            _timer.Start();

            RefreshNow();
        }

        private NotifyIcon CreateTrayIcon(Icon icon, bool visible)
        {
            NotifyIcon tray = new NotifyIcon();
            tray.Icon = icon;
            tray.Text = "Voltide";
            tray.Visible = visible;
            tray.MouseUp += delegate(object s, MouseEventArgs e)
            {
                if (e.Button == MouseButtons.Left) { _form.ShowPanel(); return; }
                ShowMenuAboveRight();
            };
            return tray;
        }

        private static int SmallIconSize()
        {
            try
            {
                Size size = SystemInformation.SmallIconSize;
                if (size.Width >= 12) return size.Width;
            }
            catch
            {
            }
            return 16;
        }

        /// <summary>
        /// The panel's own cadence while it is open; a slow trickle while hidden in the
        /// tray so a sleeping mouse is not woken every 15 seconds for nothing.
        /// </summary>
        private void ApplyInterval()
        {
            int seconds = _form.Visible ? _form.RefreshSeconds : 300;
            if (_timer.Interval != seconds * 1000) _timer.Interval = seconds * 1000;
        }

        // ------------------------------------------------------- refresh rate

        private const string SettingsKey = @"Software\Voltide";

        private static int LoadRefreshSeconds()
        {
            try
            {
                using (Microsoft.Win32.RegistryKey key =
                       Microsoft.Win32.Registry.CurrentUser.OpenSubKey(SettingsKey, false))
                {
                    if (key == null) return 90;
                    object raw = key.GetValue("RefreshSeconds");
                    if (raw == null) return 90;

                    int seconds = Convert.ToInt32(raw);
                    return (seconds == 15 || seconds == 30 || seconds == 90) ? seconds : 90;
                }
            }
            catch
            {
                return 30;
            }
        }

        private static void SaveRefreshSeconds(int seconds)
        {
            try
            {
                using (Microsoft.Win32.RegistryKey key =
                       Microsoft.Win32.Registry.CurrentUser.CreateSubKey(SettingsKey))
                {
                    if (key != null) key.SetValue("RefreshSeconds", seconds);
                }
            }
            catch
            {
            }
        }

        /// <summary>
        /// Opens the popup to the upper-right of the cursor, in a borderless window of
        /// our own so the size, the corners and the dismissal are all under our control.
        /// </summary>
        private void ShowMenuAboveRight()
        {
            // One popup at a time. Without this, each right-click built a new window
            // and the old one stayed alive until it lost focus — repeated clicks piled
            // up as a stack of menus.
            if (_menuForm != null && !_menuForm.IsDisposed)
            {
                try { _menuForm.Close(); } catch { }
                _menuForm = null;
            }

            MenuPanel panel = BuildMenu();
            if (panel == null) return;

            TrayMenuForm form = new TrayMenuForm();
            form.Panel = panel;
            form.ClientSize = panel.Size;
            form.BackColor = panel.BackColor;

            panel.Dock = DockStyle.Fill;
            panel.QuitRequested += delegate { Application.Exit(); };

            panel.AutostartEnabled = Autostart.IsSupported();
            panel.AutostartOn = Autostart.IsSupported() && Autostart.IsEnabled();

            MenuPanel captured = panel;
            panel.AutostartToggled += delegate { Autostart.Set(captured.AutostartOn); };

            form.Controls.Add(panel);

            Point p = Cursor.Position;
            Rectangle screen = Screen.FromPoint(p).WorkingArea;

            int x = p.X + 4;
            int y = p.Y - panel.Height - 4;

            if (x + panel.Width > screen.Right) x = p.X - panel.Width - 4;
            if (y < screen.Top) y = p.Y + 4;

            form.Location = new Point(x, y);
            _menuForm = form;
            form.Show();
            form.Activate();
            panel.Focus();
        }

        // ---------------------------------------------------------------- menu

        /// <summary>
        /// Rebuilt on every open so the list is never stale. Order matches the panel:
        /// reporting a level, then awake-but-waiting, then asleep.
        /// </summary>
        private MenuPanel BuildMenu()
        {
            using (Graphics g = Graphics.FromHwnd(IntPtr.Zero))
            {
                float scale = g.DpiX / 96f;

                List<MenuRow> rows = new List<MenuRow>();

                foreach (DeviceSnapshot s in OrderedForMenu())
                {
                    MenuRow row = new MenuRow();

                    // The tray row is narrow, so devices may publish a shorter label
                    // than the one the card uses.
                    if (!string.IsNullOrEmpty(s.Info.ShortModel)) row.Name = s.Info.ShortModel;
                    else if (!string.IsNullOrEmpty(s.Info.Model)) row.Name = s.Info.Model;
                    else row.Name = s.Info.Brand;

                    if (HasLevel(s))
                    {
                        row.Kind = MenuRowKind.Level;
                        row.Percent = s.Reading.Percent.Value;
                    }
                    else
                    {
                        row.Kind = MenuRowKind.Asleep;

                        int? last = _form.LastPercent(s.Info.Id);
                        if (last.HasValue)
                        {
                            // Still paired, just idle: keep the last known level, dimmed.
                            row.Percent = last.Value;
                            row.GreyValue = true;
                        }
                    }

                    rows.Add(row);
                }

                return new MenuPanel(rows, scale, WinTheme.IsDark());
            }
        }
        private List<DeviceSnapshot> OrderedForMenu()
        {
            List<DeviceSnapshot> live = new List<DeviceSnapshot>();
            List<DeviceSnapshot> asleep = new List<DeviceSnapshot>();

            foreach (DeviceSnapshot s in _manager.Snapshot())
            {
                if (s.Reading == null) { asleep.Add(s); continue; }

                if (s.Reading.Online && s.Reading.Percent.HasValue) live.Add(s);
                else asleep.Add(s);
            }

            live.AddRange(asleep);
            return live;
        }

        private static bool HasLevel(DeviceSnapshot s)
        {
            return s != null && s.Reading != null && s.Reading.Online && s.Reading.Percent.HasValue;
        }

        /// <summary>
        /// Single tray icon: the line-art Voltide logo in the system foreground colour
        /// so it sits naturally next to Windows' own tray glyphs. The hover tooltip
        /// carries the exact device levels (NotifyIcon.Text is capped at 63 characters
        /// on .NET Framework, so summaries are clipped rather than allowed to throw).
        /// </summary>
        private void UpdateTray(List<DeviceSnapshot> snapshots)
        {
            bool dark = WinTheme.IsDark();
            int size = SmallIconSize();

            if (!_trayIconInit || dark != _trayIconDark || size != _trayIconSize)
            {
                Icon next = LineArtIcon(dark, size);
                Icon old = _tray.Icon;
                _tray.Icon = next;
                if (old != null) old.Dispose();
                _trayIconInit = true;
                _trayIconDark = dark;
                _trayIconSize = size;
            }

            List<DeviceSnapshot> ordered = OrderedForMenu();
            string text = ordered.Count == 0
                ? "Voltide"
                : "Voltide · " + string.Join(" · ", DescribeList(ordered).ToArray());
            _tray.Text = FitTooltip(text);
        }

        private static Icon LineArtIcon(bool dark, int size)
        {
            using (Bitmap bmp = IconFactory.RenderLineArt(dark, size))
                return IconFactory.ToIcon(bmp);
        }

        private List<string> DescribeList(List<DeviceSnapshot> devices)
        {
            List<string> parts = new List<string>();
            foreach (DeviceSnapshot s in devices) parts.Add(Describe(s));
            return parts;
        }

        private string Describe(DeviceSnapshot s)
        {
            string name;
            if (!string.IsNullOrEmpty(s.Info.ShortModel)) name = s.Info.ShortModel;
            else if (!string.IsNullOrEmpty(s.Info.Model)) name = s.Info.Model;
            else name = s.Info.Brand;

            if (HasLevel(s)) return name + " " + s.Reading.Percent.Value + "%";

            int? last = _form.LastPercent(s.Info.Id);
            if (last.HasValue) return name + " " + last.Value + "% 休眠";
            return name + " 休眠";
        }

        private static string FitTooltip(string text)
        {
            if (string.IsNullOrEmpty(text)) return "Voltide";
            if (text.Length > 63) text = text.Substring(0, 60) + "...";
            return text;
        }

        // ------------------------------------------------------------- refresh

        private void RefreshNow()
        {
            if (_refreshing)
            {
                // A read is already running. Queue one more instead of dropping the
                // request — dropping it is what made a click on the refresh icon spin
                // the arrow and change nothing at all.
                _refreshQueued = true;
                return;
            }

            _refreshing = true;
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    _manager.Refresh();
                }
                catch
                {
                }
                finally
                {
                    _refreshing = false;
                }

                try
                {
                    _form.BeginInvoke(new MethodInvoker(delegate
                    {
                        List<DeviceSnapshot> snap = _manager.Snapshot();
                        _form.UpdateSnapshot(snap);
                        UpdateTray(snap);
                    }));
                }
                catch
                {
                }

                if (_refreshQueued)
                {
                    _refreshQueued = false;
                    RefreshNow();
                }
            });
        }

        public void ShowPanel()
        {
            _form.ShowPanel();
        }

        public void Dispose()
        {
            // The popup is a separate top-level window: closing the tray app must not
            // leave it on screen.
            if (_menuForm != null && !_menuForm.IsDisposed)
            {
                try { _menuForm.Close(); } catch { }
                _menuForm = null;
            }

            if (_timer != null)
            {
                _timer.Stop();
                _timer.Dispose();
            }

            ReleaseTray(_tray);
        }

        private static void ReleaseTray(NotifyIcon tray)
        {
            if (tray == null) return;
            tray.Visible = false;
            Icon icon = tray.Icon;
            tray.Icon = null;
            tray.Dispose();
            if (icon != null) icon.Dispose();
        }
    }
}
