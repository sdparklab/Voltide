using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Voltide.Core;
using Voltide.UI;

namespace Voltide
{
    public static class Program
    {
        [DllImport("user32.dll")]
        private static extern bool SetProcessDPIAware();

        /// <summary>
        /// Entry point usable from an in-memory compiled assembly
        /// (Add-Type ... then [Voltide.Program]::Run(@('--show'))).
        /// </summary>
        public static void Run(string[] args)
        {
            Main(args != null ? args : new string[0]);
        }

        [STAThread]
        private static void Main(string[] args)
        {
            try
            {
                if (args != null && args.Length > 0 && args[0] == "--test")
                {
                    RunTest();
                    return;
                }

                // Machine-readable snapshot for external consumers. --query asks
                // the running tray over a named pipe and falls back to --json,
                // which always performs a full read.
                if (args != null && args.Length > 0 && args[0] == "--query")
                {
                    RunQuery();
                    return;
                }

                if (args != null && args.Length > 0 && args[0] == "--json")
                {
                    RunJson();
                    return;
                }

                bool autoShow = false;
                if (args != null)
                {
                    for (int i = 0; i < args.Length; i++)
                    {
                        if (args[i] == "--show") autoShow = true;
                    }
                }

                bool createdNew;
                using (Mutex mutex = new Mutex(true, "Voltide-SingleInstance", out createdNew))
                {
                    if (!createdNew)
                    {
                        return;
                    }

                    SetProcessDPIAware();
                    Application.EnableVisualStyles();
                    Application.SetCompatibleTextRenderingDefault(false);

                    Application.ThreadException += delegate(object s, ThreadExceptionEventArgs e)
                    {
                        Log("UI thread: " + e.Exception);
                    };

                    AppDomain.CurrentDomain.UnhandledException += delegate(object s, UnhandledExceptionEventArgs e)
                    {
                        Log("Domain: " + e.ExceptionObject);
                    };

                    using (TrayApp app = new TrayApp())
                    {
                        if (autoShow) app.ShowPanel();
                        Application.Run();
                    }
                }
            }
            catch (Exception ex)
            {
                Log("Main: " + ex);
                throw;
            }
        }

        private static void Log(string msg)
        {
            try
            {
                string path = Path.Combine(Path.GetTempPath(), "Voltide-error.txt");
                File.AppendAllText(path, DateTime.Now.ToString("HH:mm:ss") + "  " + msg + Environment.NewLine);
            }
            catch
            {
            }
        }

        private static void RunTest()
        {
            DeviceManager m = new DeviceManager();
            m.Refresh();

            List<DeviceSnapshot> snaps = m.Snapshot();
            Console.WriteLine("devices: " + snaps.Count);

            foreach (DeviceSnapshot s in snaps)
            {
                Console.WriteLine("----------------------------------------");
                Console.WriteLine("name    : " + s.Info.Name);
                Console.WriteLine("brand   : " + s.Info.Brand);
                Console.WriteLine("model   : " + s.Info.Model);
                Console.WriteLine("vid/pid : " + s.Info.VendorId.ToString("X4") + ":" + s.Info.ProductId.ToString("X4"));
                Console.WriteLine("path    : " + s.Info.HidPath);
                Console.WriteLine("online  : " + s.Reading.Online);
                Console.WriteLine("percent : " + (s.Reading.Percent.HasValue ? s.Reading.Percent.Value.ToString() + "%" : "null"));
                Console.WriteLine("charging: " + s.Reading.Charging);
                Console.WriteLine("detail  : " + s.Reading.Detail);
                Console.WriteLine("raw     : " + s.Reading.Raw);
                Console.WriteLine("error   : " + s.Reading.Error);
            }
        }

        /// <summary>
        /// Asks the running tray for its snapshot. Milliseconds when the tray is
        /// up; falls back to a full read when it is not, so the caller always
        /// gets data.
        /// </summary>
        private static void RunQuery()
        {
            string json = SnapshotBridge.TryQuery(400);

            // A tray that has just started still has an empty snapshot; paying
            // for one full read beats reporting "no devices" to the caller. A
            // truncated or foreign reply is treated the same way: stdout must
            // carry one complete document or none.
            if (SnapshotBridge.IsEmptySnapshot(json) || !SnapshotBridge.IsValidSnapshot(json))
            {
                RunJson();
                return;
            }

            byte[] bytes = new UTF8Encoding(false).GetBytes(json);
            using (Stream stdout = Console.OpenStandardOutput())
            {
                stdout.Write(bytes, 0, bytes.Length);
                stdout.Flush();
            }
        }

        /// <summary>
        /// One-shot snapshot: a single JSON document on stdout, then exit. UTF-8
        /// bytes are written straight to the stream so non-ASCII text survives
        /// redirection.
        /// </summary>
        private static void RunJson()
        {
            DeviceManager m = new DeviceManager();

            // Anything measured before this moment is a provider cache (a
            // sleeping device replaying its last value), not a reading of this
            // run; it must not be stored as fresh lastgood data.
            DateTime runStarted = DateTime.Now;

            // Bounded, parallel snapshot: discovery and reads each have a 4.5s
            // budget, so a stalling provider cannot hold the reply open. UI
            // refresh keeps using Refresh().
            List<DeviceSnapshot> snaps = m.SnapshotFast();

            // Every --json run is a new process, so a provider's in-memory
            // "last good" value is gone by the time the next run starts. A
            // failed read therefore used to reach the consumer as null even
            // when the device answered a minute ago. Fill those rows from the
            // last snapshot this command wrote, labelled stale, and refresh the
            // file with whatever was actually measured this time.
            FillFromLastGood(snaps);
            string json = SnapshotBridge.BuildJson(snaps, DateTime.Now);
            byte[] bytes = new UTF8Encoding(false).GetBytes(json);

            using (Stream stdout = Console.OpenStandardOutput())
            {
                stdout.Write(bytes, 0, bytes.Length);
                stdout.Flush();
            }

            // The cache is best effort: it must never prevent the answer above
            // from reaching the caller, so it runs after stdout is flushed.
            SaveLastGood(snaps, runStarted);
        }

        /// <summary>
        /// Where the --json path remembers the last measured percentage per
        /// device. One line per device: id|percent|ticks|level, kept in local
        /// app data and never in the repository.
        /// </summary>
        private static string LastGoodPath()
        {
            string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrEmpty(root)) return null;
            string dir = Path.Combine(root, "Voltide");
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, "lastgood.txt");
        }

        private const int LastGoodMinutes = 10;

        private static void FillFromLastGood(List<DeviceSnapshot> snaps)
        {
            if (snaps == null) return;
            try
            {
                string path = LastGoodPath();
                if (path == null || !File.Exists(path)) return;
                Dictionary<string, string[]> byId = new Dictionary<string, string[]>();
                string[] lines = File.ReadAllLines(path);
                for (int i = 0; i < lines.Length; i++)
                {
                    string[] parts = lines[i].Split('|');
                    if (parts.Length >= 4) byId[parts[0]] = parts;
                }
                for (int i = 0; i < snaps.Count; i++)
                {
                    DeviceSnapshot s = snaps[i];
                    if (s.Info == null || s.Reading == null) continue;
                    // A provider without an id has no cache key; the JSON falls
                    // back to device-<index>, which is not stable across runs.
                    if (string.IsNullOrEmpty(s.Info.Id)) continue;
                    if (s.Reading.Percent.HasValue) continue;
                    // Charging on a channel without a gauge must keep showing
                    // "charging", not inherit the last wireless percentage. The
                    // flag can come from the reading or from the device itself
                    // while the read failed, so either one blocks the fill.
                    if (s.Reading.Charging || (s.Info != null && s.Info.IsCharging)) continue;
                    // A provider cache is already a stale value; overwriting it
                    // with lastgood would only relabel the same number.
                    if (s.Reading.Stale) continue;
                    string[] parts;
                    if (!byId.TryGetValue(s.Info.Id, out parts)) continue;
                    int pct;
                    long ticks;
                    if (!int.TryParse(parts[1], out pct)) continue;
                    if (!long.TryParse(parts[2], out ticks)) continue;
                    DateTime at = new DateTime(ticks, DateTimeKind.Local);
                    if ((DateTime.Now - at).TotalMinutes > LastGoodMinutes) continue;
                    s.Reading.Percent = pct;
                    s.Reading.Stale = true;
                    string prefix = string.IsNullOrEmpty(s.Reading.Detail) ? "" : s.Reading.Detail + " · ";
                    s.Reading.Detail = prefix + "缓存 " + at.ToString("HH:mm");
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("lastgood read failed: " + ex.Message);
            }
        }

        private static void SaveLastGood(List<DeviceSnapshot> snaps, DateTime runStarted)
        {
            if (snaps == null) return;
            string temp = null;
            try
            {
                string path = LastGoodPath();
                if (path == null) return;
                temp = path + ".tmp";

                // Keep rows that were not measured this round (and rows that
                // only came from the cache): writing just the measured subset
                // erased the entry after one failed read, so the next failure
                // had nothing left to fall back to.
                Dictionary<string, string[]> kept = new Dictionary<string, string[]>();
                if (File.Exists(path))
                {
                    string[] old = File.ReadAllLines(path);
                    for (int i = 0; i < old.Length; i++)
                    {
                        string[] parts = old[i].Split('|');
                        if (parts.Length >= 4) kept[parts[0]] = parts;
                    }
                }

                DateTime now = DateTime.Now;
                for (int i = 0; i < snaps.Count; i++)
                {
                    DeviceSnapshot s = snaps[i];
                    if (s.Info == null || s.Reading == null) continue;
                    if (string.IsNullOrEmpty(s.Info.Id)) continue;
                    if (!s.Reading.Percent.HasValue || s.Reading.Stale) continue;
                    // Only this run's measurements may refresh the timestamp. A
                    // provider cache (sleeping device replaying an old value) is
                    // excluded here, so it expires normally instead of being
                    // renewed by every poll.
                    if (s.Reading.UpdatedAt < runStarted) continue;
                    kept[s.Info.Id] = new string[]
                    {
                        s.Info.Id,
                        s.Reading.Percent.Value.ToString(CultureInfo.InvariantCulture),
                        s.Reading.UpdatedAt.Ticks.ToString(CultureInfo.InvariantCulture),
                        ((int)s.Reading.Level).ToString(CultureInfo.InvariantCulture)
                    };
                }

                string text = "";
                foreach (KeyValuePair<string, string[]> kv in kept)
                {
                    long ticks;
                    if (!long.TryParse(kv.Value[2], out ticks)) continue;
                    DateTime at = new DateTime(ticks, DateTimeKind.Local);
                    if ((now - at).TotalMinutes > LastGoodMinutes) continue;
                    text += kv.Key + "|" + kv.Value[1] + "|" + kv.Value[2] + "|"
                        + kv.Value[3] + "\n";
                }

                // Write-then-replace: an interrupted write must not leave a
                // truncated cache that the next run cannot parse.
                File.WriteAllText(temp, text);
                if (File.Exists(path)) File.Replace(temp, path, null);
                else File.Move(temp, path);
            }
            catch (Exception ex)
            {
                try
                {
                    if (File.Exists(temp)) File.Delete(temp);
                }
                catch
                {
                }
                Console.Error.WriteLine("lastgood write failed: " + ex.Message);
            }
        }
    }
}
