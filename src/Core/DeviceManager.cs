using System;
using System.Collections.Generic;
using System.Threading;
using Voltide.Interop;
using Voltide.Providers;

namespace Voltide.Core
{
    public class DeviceSnapshot
    {
        public DeviceInfo Info;
        public DeviceReading Reading;
    }

    /// <summary>
    /// Owns all protocol providers and produces a stable snapshot for the UI.
    /// Refreshing happens on a background thread; the UI only ever reads snapshots.
    /// </summary>
    public class DeviceManager
    {
        private readonly List<IDeviceProvider> _providers = new List<IDeviceProvider>();
        private readonly object _lock = new object();
        private readonly object _refreshLock = new object();
        private List<DeviceSnapshot> _snapshots = new List<DeviceSnapshot>();
        private DateTime _snapshotAt = DateTime.MinValue;

        public DeviceManager()
        {
            _providers.Add(new LogitechProvider());
            _providers.Add(new MchoseProvider());
            _providers.Add(new MchoseA7UltraProvider());
            _providers.Add(new VxeProvider());
            _providers.Add(new EweadnProvider());
            _providers.Add(new EweadnA5ProProvider());
            _providers.Add(new DareuA950MouseProvider());
            _providers.Add(new MchoseV9HeadsetProvider());
            _providers.Add(new MchoseK7MouseProvider());
            _providers.Add(new MchoseA5MouseProvider());
            _providers.Add(new AsusRogProvider());
            _providers.Add(new AsusHeadsetProvider());
            _providers.Add(new TaiduProvider());
            _providers.Add(new ImecooProvider());
            _providers.Add(new AtkMouseProvider());
            _providers.Add(new AtkHeadsetProvider());
            _providers.Add(new XInputProvider());
            _providers.Add(new X7MouseProvider());
            _providers.Add(new XiberiaT7Provider());
            _providers.Add(new DualSenseProvider());
            _providers.Add(new RapooProvider());
            _providers.Add(new MchoseV7ProMouseProvider());
            _providers.Add(new MchoseG87V3Provider());
            _providers.Add(new KeychronM6Provider());
            _providers.Add(new SteelSeriesNovaProvider());
            _providers.Add(new AusdomProvider());
            _providers.Add(new AtkKeyboardProvider());
            _providers.Add(new XinmengProvider());
            _providers.Add(new VkM3Provider());
            _providers.Add(new InzoneH5Provider());
            _providers.Add(new ZowieProvider());
            _providers.Add(new AulaSc580SeProvider());
            _providers.Add(new EweadnX87Provider());
            _providers.Add(new FlydigiProvider());
            _providers.Add(new VgnProvider());
            _providers.Add(new LeadjoyProvider());
            _providers.Add(new RazerProvider());
            _providers.Add(new HeadsetProvider());
        }

        public List<DeviceSnapshot> Snapshot()
        {
            DateTime updatedAt;
            return Snapshot(out updatedAt);
        }

        /// <summary>Snapshot plus the wall-clock time of the refresh that produced it.</summary>
        public List<DeviceSnapshot> Snapshot(out DateTime updatedAt)
        {
            lock (_lock)
            {
                updatedAt = _snapshotAt;
                return new List<DeviceSnapshot>(_snapshots);
            }
        }

        // Budgets for SnapshotFast (the --json path). Providers used to run one
        // after another, so a single slow provider held the whole reply for
        // seconds. The fast path runs them concurrently under a total budget; a
        // provider that misses it is left out instead of delaying the answer.
        // The budget must cover a slow transport that has to wake or scan
        // before it answers, while still finishing in a few seconds.
        private const int FastDiscoverBudgetMs = 4500;
        private const int FastReadBudgetMs = 4500;

        private class PendingDevice
        {
            public int ProviderIndex;
            public IDeviceProvider Provider;
            public DeviceInfo Info;
        }

        /// <summary>
        /// One-shot snapshot with a hard time budget, used by --json only.
        /// Provider read logic is untouched: each provider just runs on its own
        /// thread instead of waiting for the previous one.
        /// </summary>
        public List<DeviceSnapshot> SnapshotFast()
        {
            DateTime runStarted = DateTime.Now;
            List<HidDeviceInfo> catalog = EnumerateCatalogSafe();

            int count = _providers.Count;
            List<DeviceInfo>[] discovered = new List<DeviceInfo>[count];
            Thread[] threads = new Thread[count];
            for (int i = 0; i < count; i++)
            {
                int index = i;
                threads[i] = StartProviderThread(delegate
                {
                    discovered[index] = DiscoverSafe(_providers[index], catalog);
                });
            }
            JoinAll(threads, FastDiscoverBudgetMs);

            // Discovery order still decides who owns a shared HID path: merge in
            // provider order after the parallel run, not in completion order.
            List<PendingDevice> pending = OrderAndClaim(discovered);

            // Providers are not thread safe: RapooProvider keeps a session and a
            // last reading, LogitechProvider mutates a static index cache, and
            // several keep sequence counters. Read each provider's devices on one
            // thread (sequential inside a provider, parallel between providers).
            DeviceReading[] readings = new DeviceReading[pending.Count];
            List<Thread> readThreads = new List<Thread>();
            Dictionary<int, List<int>> groups = new Dictionary<int, List<int>>();
            List<int> groupOrder = new List<int>();
            for (int i = 0; i < pending.Count; i++)
            {
                int providerIndex = pending[i].ProviderIndex;
                List<int> indices;
                if (!groups.TryGetValue(providerIndex, out indices))
                {
                    indices = new List<int>();
                    groups[providerIndex] = indices;
                    groupOrder.Add(providerIndex);
                }
                indices.Add(i);
            }

            for (int g = 0; g < groupOrder.Count; g++)
            {
                List<int> indices = groups[groupOrder[g]];
                readThreads.Add(StartProviderThread(delegate
                {
                    for (int k = 0; k < indices.Count; k++)
                    {
                        int index = indices[k];
                        readings[index] = ReadSafe(pending[index].Provider, pending[index].Info);
                    }
                }));
            }
            JoinAll(readThreads.ToArray(), FastReadBudgetMs);

            List<DeviceSnapshot> next = new List<DeviceSnapshot>(pending.Count);
            for (int i = 0; i < pending.Count; i++)
            {
                DeviceReading r = readings[i];
                if (r == null)
                {
                    // The card stays visible with an honest reason instead of
                    // disappearing just because the reply had to be fast.
                    r = new DeviceReading();
                    r.UpdatedAt = DateTime.Now;
                    r.Level = BatteryLevel.Unknown;
                    r.ChargingKnown = false;
                    r.Error = "读取超时";
                }

                DeviceSnapshot s = new DeviceSnapshot();
                s.Info = pending[i].Info;
                s.Reading = r;
                MarkCached(s.Reading, runStarted);
                next.Add(s);
            }

            return next;
        }

        /// <summary>
        /// Marks a percentage that did not come from this run. Providers fall back
        /// to their own in-memory or on-disk cache when a device sleeps, and some
        /// keep the original measurement time; both must reach consumers as stale
        /// instead of looking like a fresh measurement.
        /// </summary>
        internal static void MarkCached(DeviceReading r, DateTime collectedAt)
        {
            if (r == null || r.Stale || !r.Percent.HasValue) return;
            if (r.UpdatedAt >= collectedAt && !r.Sleeping) return;

            r.Stale = true;
            string label = "缓存";
            // Only a timestamp older than this run identifies when the value
            // was measured; a sleeping provider that replays its last value
            // without one is labelled without inventing a time.
            if (r.UpdatedAt != default(DateTime) && r.UpdatedAt < collectedAt)
                label += " " + r.UpdatedAt.ToString("HH:mm");
            if (string.IsNullOrEmpty(r.Detail)) r.Detail = label;
            else if (r.Detail.IndexOf("缓存", StringComparison.Ordinal) < 0)
                r.Detail = r.Detail + " · " + label;
        }

        private static Thread StartProviderThread(ThreadStart body)
        {
            Thread t = new Thread(body);
            t.IsBackground = true;
            // Providers touch SetupAPI and device handles; keep them on the same
            // apartment the tray app uses instead of an MTA pool thread.
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
            return t;
        }

        private static void JoinAll(Thread[] threads, int budgetMs)
        {
            int deadline = Environment.TickCount + budgetMs;
            for (int i = 0; i < threads.Length; i++)
            {
                int left = deadline - Environment.TickCount;
                if (left <= 0) return;
                threads[i].Join(left);
            }
        }

        private static List<HidDeviceInfo> EnumerateCatalogSafe()
        {
            try
            {
                return HidNative.Enumerate();
            }
            catch
            {
                return new List<HidDeviceInfo>();
            }
        }

        private static List<DeviceInfo> DiscoverSafe(IDeviceProvider provider, List<HidDeviceInfo> catalog)
        {
            try
            {
                return provider.Discover(catalog);
            }
            catch
            {
                return new List<DeviceInfo>();
            }
        }

        private static DeviceReading ReadSafe(IDeviceProvider provider, DeviceInfo device)
        {
            try
            {
                return provider.Read(device);
            }
            catch (Exception ex)
            {
                DeviceReading r = new DeviceReading();
                r.UpdatedAt = DateTime.Now;
                r.ChargingKnown = false;
                r.Error = ex.Message;
                r.Level = BatteryLevel.Unknown;
                return r;
            }
        }

        private List<PendingDevice> OrderAndClaim(List<DeviceInfo>[] discovered)
        {
            HashSet<string> claimed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            List<PendingDevice> pending = new List<PendingDevice>();

            for (int i = 0; i < discovered.Length; i++)
            {
                List<DeviceInfo> devices = discovered[i];
                if (devices == null) continue;

                for (int j = 0; j < devices.Count; j++)
                {
                    DeviceInfo d = devices[j];
                    if (!string.IsNullOrEmpty(d.HidPath) && !claimed.Add(d.HidPath)) continue;

                    PendingDevice p = new PendingDevice();
                    p.ProviderIndex = i;
                    p.Provider = _providers[i];
                    p.Info = d;
                    pending.Add(p);
                }
            }

            return pending;
        }

        /// <summary>Blocking. Safe to call from several threads: calls are serialized.</summary>
        public void Refresh()
        {
            lock (_refreshLock)
            {
                RefreshCore();
            }
        }

        private void RefreshCore()
        {
            DateTime refreshStarted = DateTime.Now;
            List<DeviceSnapshot> next = new List<DeviceSnapshot>();

            // Enumerate once per refresh and share the result. Every provider used to
            // walk the whole HID tree itself, which cost ~400 ms per provider on a
            // machine with a busy USB stack — five providers meant two seconds of
            // identical work.
            List<HidDeviceInfo> catalog;
            try
            {
                catalog = HidNative.Enumerate();
            }
            catch
            {
                catalog = new List<HidDeviceInfo>();
            }

            List<DeviceInfo>[] discovered = new List<DeviceInfo>[_providers.Count];
            for (int i = 0; i < _providers.Count; i++)
                discovered[i] = DiscoverSafe(_providers[i], catalog);

            // Same claiming rule as SnapshotFast, so the tray and --json expose
            // the same unique device set instead of duplicates.
            List<PendingDevice> pending = OrderAndClaim(discovered);
            for (int i = 0; i < pending.Count; i++)
            {
                DeviceReading r = ReadSafe(pending[i].Provider, pending[i].Info);
                MarkCached(r, refreshStarted);

                DeviceSnapshot s = new DeviceSnapshot();
                s.Info = pending[i].Info;
                s.Reading = r;
                next.Add(s);
            }

            lock (_lock)
            {
                _snapshots = next;
                _snapshotAt = DateTime.Now;
            }
        }
    }
}
