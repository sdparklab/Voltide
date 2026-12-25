#if !NO_BLE
using System;
using System.Collections.Generic;
using System.Threading;
using Voltide.Core;
using Voltide.Interop;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Enumeration;
using Windows.Foundation;
using Windows.Storage.Streams;

namespace Voltide.Providers
{
    /// <summary>
    /// Battery for Bluetooth LE peripherals, read from the standard GATT Battery
    /// Service (0x180F) and Battery Level characteristic (0x2A19).
    ///
    /// Why this provider exists: a NuPhy Node 75 answers the proprietary HID
    /// profile block only in wired / 2.4G mode, and that block has not been
    /// verified on this model. In Bluetooth mode the keyboard implements the
    /// standard BLE battery service, which Windows Settings also displays. That
    /// service is protocol-neutral: any paired BLE device exposing 0x180F works
    /// here, not just NuPhy.
    ///
    /// Discovery does not use the HID catalog. It enumerates the BLE devices
    /// Windows already has paired and returns every one with a name; whether the
    /// device really carries a battery service is decided by Read(), because the
    /// DeviceInformation property bag has no service list. DeviceInfo.HidPath
    /// carries the WinRT association-endpoint id (not a HID path), which is what
    /// BluetoothLEDevice.FromIdAsync expects.
    ///
    /// Limitations:
    ///  - Classic-only Bluetooth devices are not enumerated; only BLE ones are.
    ///  - The battery service carries no charging flag, so ChargingKnown is false.
    ///  - A live (Uncached) read is attempted only when Windows reports the link
    ///    as connected; a sleeping keyboard makes that query block for seconds and
    ///    then fail. When there is no live link the cached value is not reported
    ///    at all: Read() returns Online = false, Sleeping = true and no
    ///    percentage, so the card stays as "设备休眠中" with its last value.
    ///    If the link is up but the live read fails, the card stays online with
    ///    no percentage instead of disappearing. Detail is always the transport
    ///    ("蓝牙"), never a connection or freshness state.
    /// </summary>
    public class BluetoothBatteryProvider : IDeviceProvider
    {
        private const int EnumerateTimeoutMs = 3000;
        private const int OpenTimeoutMs = 3000;
        private const int GattTimeoutMs = 2500;
        private const int MaxPercent = 100;

        private string _lastDiscoveryError;

        public string Name { get { return "Bluetooth GATT"; } }

        /// <summary>Why the last Discover() returned nothing, or null.</summary>
        public string LastDiscoveryError { get { return _lastDiscoveryError; } }

        public List<DeviceInfo> Discover(List<HidDeviceInfo> catalog)
        {
            // catalog is deliberately unused: this provider talks BLE, not HID.
            List<DeviceInfo> found = new List<DeviceInfo>();

            DeviceInformationCollection paired;
            try
            {
                bool completed;
                paired = Await(
                    DeviceInformation.FindAllAsync(
                        BluetoothLEDevice.GetDeviceSelectorFromPairingState(true)),
                    EnumerateTimeoutMs, out completed);
            }
            catch (Exception ex)
            {
                _lastDiscoveryError = "蓝牙设备枚举失败：" + Describe(ex);
                return found;
            }

            if (paired == null)
            {
                _lastDiscoveryError = "蓝牙设备枚举超时";
                return found;
            }

            _lastDiscoveryError = null;

            foreach (DeviceInformation info in paired)
            {
                if (info == null || string.IsNullOrEmpty(info.Name)) continue;

                DeviceInfo d = new DeviceInfo();
                d.Id = "bt-" + AddressKey(info.Id);
                d.Name = info.Name;
                d.Brand = info.Name;
                d.Model = "";
                d.ShortModel = info.Name;
                d.Kind = DeviceKind.Keyboard;
                d.HidPath = info.Id;       // WinRT device id, not a HID path
                d.ProviderName = Name;
                found.Add(d);
            }

            return found;
        }

        public DeviceReading Read(DeviceInfo device)
        {
            DeviceReading r = new DeviceReading();
            r.UpdatedAt = DateTime.Now;
            r.Level = BatteryLevel.Unknown;
            r.Detail = "蓝牙";

            // 0x2A19 is a plain percentage; no charge flag is defined. Set the
            // contract on every path, including the early returns below, so a
            // caller never sees the DeviceReading default (ChargingKnown = true).
            r.Charging = false;
            r.ChargingKnown = false;

            if (device == null || string.IsNullOrEmpty(device.HidPath))
            {
                r.Error = "设备路径为空";
                return r;
            }

            BluetoothLEDevice bt = null;
            bool abandoned = false;
            try
            {
                bool opened;
                bt = Await(BluetoothLEDevice.FromIdAsync(device.HidPath), OpenTimeoutMs, out opened);
                if (bt == null)
                {
                    r.Sleeping = true;
                    r.Error = "蓝牙设备打开超时";
                    return r;
                }

                // Capture this before the read: it decides whether a cached
                // value means "device is gone" or "live read failed but the
                // link is still up".
                bool linked = bt.ConnectionStatus == BluetoothConnectionStatus.Connected;

                GattBattery g = ReadBattery(bt, out abandoned);

                r.Online = g.Online;
                r.Sleeping = g.Sleeping;
                r.Percent = g.Percent;
                // A cached reading is never shown, so it must not reach Raw either.
                r.Raw = g.FromCache ? null : g.Raw;
                if (g.Error != null) r.Error = g.Error;

                // Say which path produced the number. "实时" is an Uncached GATT
                // read taken just now; a cached value is never presented as one.
                if (g.FromCache)
                {
                    // The cached value is not a current reading, so it is never
                    // reported. If Windows still reports the link as connected,
                    // the device is present and the card must stay: say the live
                    // read failed. Only a link that is actually down is "not
                    // connected". Detail stays the transport ("蓝牙").
                    r.Percent = null;
                    r.Level = BatteryLevel.Unknown;
                    if (linked)
                    {
                        r.Online = true;
                        r.Sleeping = false;
                        r.Error = (g.Error == null ? "" : g.Error + "；") +
                                  "实时读取失败，缓存值不展示";
                    }
                    else
                    {
                        // The link is down. Keep the card as asleep with its
                        // last level, exactly like the Unreachable path in
                        // ReadBatteryOnce: a paired battery device that is
                        // switched off has not been removed from the machine.
                        r.Online = false;
                        r.Sleeping = true;
                        r.Error = "蓝牙未连接，缓存值不展示";
                    }
                }
                else if (g.Percent.HasValue)
                {
                    r.Level = BatteryMath.FromPercent(g.Percent.Value);
                }
            }
            catch (Exception ex)
            {
                r.Error = "蓝牙读取失败：" + Describe(ex);
            }
            finally
            {
                // Skipping Dispose after a timeout is deliberate: see Await().
                if (bt != null && !abandoned)
                {
                    try { bt.Dispose(); }
                    catch (Exception ex)
                    {
                        // Never swallow cleanup failures: surface them alongside
                        // whatever the read already reported.
                        r.Error = (string.IsNullOrEmpty(r.Error) ? "" : r.Error + "；") +
                                  "清理异常：" + Describe(ex);
                    }
                }
            }

            return r;
        }

        /// <summary>
        /// Human readable Bluetooth state for `Voltide-Test.exe --test`. The UI
        /// never calls this; it exists so a failed read can be explained without
        /// a debugger (paired devices, GATT service list, status codes).
        /// </summary>
        public List<string> Diagnose()
        {
            List<string> lines = new List<string>();

            DeviceInformationCollection paired;
            try
            {
                bool completed;
                paired = Await(
                    DeviceInformation.FindAllAsync(
                        BluetoothLEDevice.GetDeviceSelectorFromPairingState(true)),
                    EnumerateTimeoutMs, out completed);
            }
            catch (Exception ex)
            {
                lines.Add("蓝牙枚举失败：" + Describe(ex));
                return lines;
            }

            if (paired == null)
            {
                lines.Add("蓝牙枚举超时");
                return lines;
            }

            lines.Add("已配对 BLE 设备：" + paired.Count);

            foreach (DeviceInformation info in paired)
            {
                lines.Add("  " + (string.IsNullOrEmpty(info.Name) ? "(无名)" : info.Name));
                lines.Add("    id: " + info.Id);
                DiagnoseOne(info, lines);
            }

            return lines;
        }

        // ---------------------------------------------------------------- gatt

        /// <summary>One GATT battery read attempt, kept free of the UI model.</summary>
        private sealed class GattBattery
        {
            public int? Percent;
            public string Error;
            public bool Sleeping;
            public bool Online;
            public bool FromCache;
            public string Raw;
            public string Trace;
        }

        /// <summary>
        /// A live read is attempted only when Windows reports the link as
        /// connected; otherwise the query blocks for seconds and fails (measured
        /// ~8 s, then Unreachable). Whatever the live attempt does, Windows keeps
        /// the last value it observed - the one Settings displays - so a cached
        /// read is the fallback, flagged as such. A cached percentage is never
        /// presented as live.
        /// </summary>
        private static GattBattery ReadBattery(BluetoothLEDevice bt, out bool abandoned)
        {
            abandoned = false;
            GattBattery live = null;

            if (bt.ConnectionStatus == BluetoothConnectionStatus.Connected)
            {
                live = ReadBatteryOnce(bt, BluetoothCacheMode.Uncached, out abandoned);
                if (live.Percent.HasValue) return live;
            }

            bool cachedAbandoned;
            GattBattery cached = ReadBatteryOnce(bt, BluetoothCacheMode.Cached, out cachedAbandoned);
            abandoned = abandoned || cachedAbandoned;

            if (cached.Percent.HasValue)
            {
                cached.FromCache = true;
                cached.Sleeping = false;
                if (live != null) cached.Trace = "实时:" + live.Trace + " 缓存:" + cached.Trace;
                return cached;
            }

            // No value either way; the live attempt explains the failure better.
            return live != null ? live : cached;
        }

        private static GattBattery ReadBatteryOnce(
            BluetoothLEDevice bt, BluetoothCacheMode mode, out bool abandoned)
        {
            abandoned = false;
            GattBattery g = new GattBattery();

            bool servicesCompleted;
            GattDeviceServicesResult services = Await(
                bt.GetGattServicesForUuidAsync(GattServiceUuids.Battery, mode),
                GattTimeoutMs, out servicesCompleted);

            if (!servicesCompleted) abandoned = true;

            if (services == null)
            {
                g.Sleeping = true;
                g.Error = "电池服务查询超时";
                g.Trace = "服务查询超时";
                return g;
            }

            g.Trace = "服务:" + StatusText(services.Status);

            if (services.Status != GattCommunicationStatus.Success)
            {
                g.Sleeping = services.Status == GattCommunicationStatus.Unreachable;
                g.Error = "蓝牙不可达（" + StatusText(services.Status) + "）";
                return g;
            }

            if (services.Services == null || services.Services.Count == 0)
            {
                g.Online = true;
                g.Error = "设备未提供电池服务（0x180F）";
                return g;
            }

            bool charsCompleted;
            GattCharacteristicsResult chars = Await(
                services.Services[0].GetCharacteristicsForUuidAsync(
                    GattCharacteristicUuids.BatteryLevel, mode),
                GattTimeoutMs, out charsCompleted);

            if (!charsCompleted) abandoned = true;

            if (chars == null)
            {
                g.Sleeping = true;
                g.Error = "电池特征查询超时";
                g.Trace += " 特征:超时";
                return g;
            }

            g.Trace += " 特征:" + StatusText(chars.Status);

            if (chars.Status != GattCommunicationStatus.Success)
            {
                g.Sleeping = chars.Status == GattCommunicationStatus.Unreachable;
                g.Error = "电池特征读取失败（" + StatusText(chars.Status) + "）";
                return g;
            }

            if (chars.Characteristics == null || chars.Characteristics.Count == 0)
            {
                g.Online = true;
                g.Error = "电池服务缺少 Battery Level（0x2A19）";
                return g;
            }

            GattCharacteristic levelCharacteristic = chars.Characteristics[0];
            GattCharacteristicProperties properties = levelCharacteristic.CharacteristicProperties;

            // ReadValueAsync(Uncached) is the only way to ask the keyboard for a
            // fresh value. Check the properties first: calling ReadValueAsync on
            // a Notify-only characteristic silently returns the cached value.
            if ((properties & GattCharacteristicProperties.Read) == 0)
            {
                g.Online = true;
                g.Error = "电池特征不可读（不支持 Read）";
                return g;
            }

            bool readCompleted;
            GattReadResult read = Await(
                levelCharacteristic.ReadValueAsync(mode),
                GattTimeoutMs, out readCompleted);

            if (!readCompleted) abandoned = true;

            if (read == null)
            {
                g.Sleeping = true;
                g.Error = "电量读取超时";
                g.Trace += " 读取:超时";
                return g;
            }

            g.Trace += " 读取:" + StatusText(read.Status);

            if (read.Status != GattCommunicationStatus.Success)
            {
                g.Sleeping = read.Status == GattCommunicationStatus.Unreachable;
                g.Error = "电量读取失败（" + StatusText(read.Status) + "）";
                return g;
            }

            if (read.Value == null || read.Value.Length < 1)
            {
                g.Online = true;
                g.Error = "电量回复为空";
                return g;
            }

            byte[] data = new byte[read.Value.Length];
            using (DataReader reader = DataReader.FromBuffer(read.Value))
            {
                reader.ReadBytes(data);
            }

            int pct = data[0];
            g.Raw = "2A19=" + pct.ToString("X2");

            if (pct > MaxPercent)
            {
                g.Online = true;
                g.Error = "读数异常（" + pct + "）";
                return g;
            }

            g.Percent = pct;
            g.Online = true;
            return g;
        }

        private static void DiagnoseOne(DeviceInformation info, List<string> lines)
        {
            BluetoothLEDevice bt = null;
            bool abandoned = false;
            // Declared outside the try so a throw after ReadBattery has already
            // flagged a timed-out live read still prevents Dispose() below.
            bool readAbandoned = false;
            try
            {
                bool opened;
                bt = Await(BluetoothLEDevice.FromIdAsync(info.Id), OpenTimeoutMs, out opened);
                if (bt == null)
                {
                    lines.Add("    打开超时");
                    return;
                }

                lines.Add("    地址: " + bt.BluetoothAddress.ToString("X12") +
                          "  连接: " + bt.ConnectionStatus);

                bool fromCache = bt.ConnectionStatus != BluetoothConnectionStatus.Connected;
                bool allCompleted;
                GattDeviceServicesResult all = Await(
                    bt.GetGattServicesAsync(
                        fromCache ? BluetoothCacheMode.Cached : BluetoothCacheMode.Uncached),
                    GattTimeoutMs, out allCompleted);

                if (!allCompleted) abandoned = true;

                if (all == null && !fromCache)
                {
                    bool cachedCompleted;
                    all = Await(
                        bt.GetGattServicesAsync(BluetoothCacheMode.Cached),
                        GattTimeoutMs, out cachedCompleted);
                    if (!cachedCompleted) abandoned = true;
                    fromCache = all != null;
                }

                if (all == null)
                {
                    lines.Add("    服务列表: 超时");
                    return;
                }

                lines.Add("    服务列表" + (fromCache ? "（缓存）" : "") + ": " +
                          StatusText(all.Status) + "，数量 " +
                          (all.Services == null ? 0 : all.Services.Count));

                if (all.Services != null)
                {
                    foreach (GattDeviceService svc in all.Services)
                    {
                        lines.Add("      " + svc.Uuid);
                    }
                }

                GattBattery g = ReadBattery(bt, out readAbandoned);
                if (readAbandoned) abandoned = true;

                if (g.Percent.HasValue)
                {
                    lines.Add("    电量: " + g.Percent.Value + "%（" + g.Trace + "）");
                }
                else
                {
                    lines.Add("    电量不可读: " + g.Error + "（" + g.Trace + "）");
                }
            }
            catch (Exception ex)
            {
                lines.Add("    异常: " + Describe(ex));
            }
            finally
            {
                // If ReadBattery timed out and then threw, the out value above
                // was never copied; readAbandoned is declared outside the try so
                // its true value still blocks Dispose() here.
                if (readAbandoned) abandoned = true;

                // Skipping Dispose after a timeout is deliberate: see Await().
                if (bt != null && !abandoned)
                {
                    try { bt.Dispose(); }
                    catch (Exception ex)
                    {
                        lines.Add("    清理异常: " + Describe(ex));
                    }
                }
            }
        }

        // ------------------------------------------------------------- helpers

        /// <summary>
        /// Blocks on a WinRT async operation with a deadline by polling
        /// IAsyncOperation.Status and calling GetResults() once it settles.
        /// AsTask()/await are deliberately not used: they live in
        /// System.Runtime.WindowsRuntime and require the unified Windows.winmd
        /// metadata, so a machine without the Windows SDK fails to compile
        /// (CS0012). Status polling only needs Windows.Foundation.winmd.
        ///
        /// Returns default(T) when the deadline passes. A faulted operation
        /// rethrows its own exception (unwrapped, unlike Task.Wait).
        /// Blocking is safe here: callers run on the refresh worker or the test
        /// console, never on a thread that WinRT must marshal back to.
        ///
        /// completed is false when the deadline passed. The caller MUST NOT call
        /// BluetoothLEDevice.Dispose() after that: disposing a device while one of
        /// its async operations is still in flight blocks until that operation
        /// finishes (measured: 40 s+ when the keyboard is asleep and the GATT
        /// query eventually reports Unreachable).
        /// </summary>
        private static T Await<T>(IAsyncOperation<T> operation, int timeoutMs, out bool completed)
        {
            completed = false;
            if (operation == null) return default(T);

            int started = Environment.TickCount;
            while (operation.Status == AsyncStatus.Started)
            {
                // TickCount wraps every ~49 days; the unchecked difference stays
                // correct across a wrap for any timeout shorter than that.
                if (unchecked(Environment.TickCount - started) > timeoutMs)
                {
                    return default(T);
                }
                Thread.Sleep(10);
            }

            AsyncStatus status = operation.Status;
            if (status == AsyncStatus.Completed)
            {
                completed = true;
                return operation.GetResults();
            }

            if (status == AsyncStatus.Error)
            {
                Exception error = operation.ErrorCode;
                if (error != null) throw error;
                throw new Exception("WinRT async operation failed");
            }

            // AsyncStatus.Canceled: the operation will never produce a result.
            throw new OperationCanceledException();
        }

        private static string AddressKey(string deviceId)
        {
            if (string.IsNullOrEmpty(deviceId)) return "unknown";

            int dash = deviceId.LastIndexOf('-');
            string tail = dash >= 0 ? deviceId.Substring(dash + 1) : deviceId;
            tail = tail.Replace(":", "").ToLowerInvariant();
            if (tail.Length > 12) tail = tail.Substring(tail.Length - 12);
            return tail;
        }

        private static string StatusText(GattCommunicationStatus status)
        {
            switch (status)
            {
                case GattCommunicationStatus.Success: return "成功";
                case GattCommunicationStatus.Unreachable: return "不可达";
                case GattCommunicationStatus.ProtocolError: return "协议错误";
                case GattCommunicationStatus.AccessDenied: return "拒绝访问";
                default: return status.ToString();
            }
        }

        private static string Describe(Exception ex)
        {
            AggregateException agg = ex as AggregateException;
            if (agg != null && agg.InnerExceptions.Count > 0) ex = agg.InnerExceptions[0];
            return ex.GetType().Name + ": " + ex.Message;
        }
    }
}
#endif
