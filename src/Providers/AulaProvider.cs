using System;
using System.Collections.Generic;
using Voltide.Core;
using Voltide.Interop;

namespace Voltide.Providers
{
    /// <summary>
    /// AULA (狼蛛) F87 Pro 2.4G keyboards.
    ///
    /// The F87 Pro ships with a dongle that shares MCHOSE's USB id
    /// (3554:FA09, product string "2.4G Wireless Receiver"). The frame
    /// format is the MCHOSE one as well:
    ///
    ///   20-byte frame, first byte 0x13 (report id), sent with SET_REPORT,
    ///   answered on the interrupt-IN endpoint.
    ///
    ///   frame[0]      = 0x13
    ///   frame[1]      = command (0x4A = battery)
    ///   frame[2..3]   = 0x01 0x00
    ///   frame[19]     = checksum = sum(frame[0..18]) &amp; 0xFF
    ///
    ///   Reply: 13 4A 01 00 02 64 01 ... C5
    ///                        ^^ ^^ ^^
    ///                        |  |  +-- frame[6] high nibble = charge status
    ///                        |  +----- percent (0x64 = 100)
    ///                        +-------- payload length (2)
    ///
    /// Verified on real hardware 2026-11-04: the dongle answers 0x4A with
    /// 64 (100%). Commands 0x15/0x54/0x1A used by the official AULA driver
    /// are rejected by this dongle; only the 0x13 family works.
    ///
    /// 0x4A answered 100 on 2026-11-04, and on 2026-11-12 it moved live with the
    /// real charge: discharge 97→96 and 89→79, charge 86→96 (see
    /// docs/sessions/2026-11-12-aula-charging). 0x44 returns a 10-packet
    /// configuration block (lighting and key settings); a 30-minute RGB
    /// discharge left every byte identical, including the `5A A5` tail, so it
    /// is NOT a battery gauge. It was briefly used as one and removed. The
    /// provider therefore trusts 0x4A only, and reports it as a live percentage.
    ///
    /// Wired mode: the keyboard re-enumerates as 258A:010C and the wired
    /// channel has no battery command at all. When the dongle is absent the
    /// card takes the cable-only branch: it keeps the device online with no
    /// percentage and says "USB 有线 · 仅充电状态"; charging is inferred
    /// from the cable, so ChargingKnown stays false. With both cables in, the
    /// dongle still gives a live 2.4G reading: 插线只管供电，不抢数据通道.
    /// The cable proves external power in every branch (live frame, invalid
    /// frame, or no reply), so charging is forced on with ChargingKnown =
    /// false (the charge bit on this channel is not treated as verified while
    /// the cable is connected). A silent dongle while wired is a transport
    /// failure, not proof the keyboard is asleep.
    ///
    /// Isolation: the official AULA driver cannot tell AULA and MCHOSE
    /// dongles apart either (both are 3554:FA09 "2.4G Wireless Receiver").
    /// This provider therefore requires the extra vendor feature collection
    /// (usage FF04/0002, 8-byte feature report) that the F87 Pro dongle
    /// exposes, and is registered before MchoseProvider. A MCHOSE receiver
    /// with the same fingerprint would be labelled AULA — see
    /// docs/bugs/known-issues.md.
    /// </summary>
    public class AulaProvider : IDeviceProvider
    {
        private const ushort AulaVid = 0x3554;
        private const ushort AulaPid = 0xFA09;
        private const ushort WiredVid = 0x258A;
        private const ushort WiredPid = 0x010C;
        private const byte ReportId = 0x13;
        private const byte CmdBattery = 0x4A;

        public string Name { get { return "AULA HID"; } }

        /// <summary>Devices seen in wired mode during the last Discover call.</summary>
        private readonly HashSet<string> _wired = new HashSet<string>();

        /// <summary>
        /// Cable present this round, even when the dongle is also connected.
        /// External power is cable evidence; it is not the same as the
        /// cable-only "no battery command" branch in _wired.
        /// </summary>
        private readonly HashSet<string> _cablePresent = new HashSet<string>();

        public List<DeviceInfo> Discover(List<HidDeviceInfo> catalog)
        {
            List<DeviceInfo> found = new List<DeviceInfo>();
            _wired.Clear();
            _cablePresent.Clear();

            HidDeviceInfo channel = null;
            bool hasVendorFeature = false;
            HidDeviceInfo wiredKeyboard = null;

            foreach (HidDeviceInfo h in catalog)
            {
                if (h.VendorId == WiredVid && h.ProductId == WiredPid)
                {
                    if (wiredKeyboard == null) wiredKeyboard = h;
                    continue;
                }

                if (h.VendorId != AulaVid || h.ProductId != AulaPid) continue;

                if (h.UsagePage == 0xFF02 && h.InputReportLength == 20 && h.OutputReportLength == 20)
                    channel = h;

                // F87 Pro dongle also exposes a small feature-only vendor
                // collection; MCHOSE receivers do not (assumption, documented).
                if (h.UsagePage == 0xFF04 && h.FeatureReportLength > 0)
                    hasVendorFeature = true;
            }

            HidDeviceInfo dongle = (channel != null && hasVendorFeature) ? channel : null;
            if (dongle == null && wiredKeyboard == null) return found;

            // Wired mode re-enumerates the keyboard as 258A:010C. The card is
            // still keyed to the dongle path when the dongle is plugged in, so
            // the same-path dedup in DeviceManager keeps MchoseProvider away
            // from the receiver; without a dongle the wired collection supplies
            // the path, so a cable-only setup still gets a card.
            HidDeviceInfo source = dongle != null ? dongle : wiredKeyboard;

            DeviceInfo d = new DeviceInfo();
            // One stable id across transports: switching between 2.4G and USB
            // must not fade one card out and a second one in.
            d.Id = "aula-f87pro";
            d.Brand = "AULA";
            d.Model = "F87 Pro";
            d.Name = "AULA F87 Pro";
            d.Kind = DeviceKind.Keyboard;
            d.VendorId = source.VendorId;
            d.ProductId = source.ProductId;
            d.HidPath = source.Path;
            d.ProviderName = Name;

            // Only a cable-only setup takes the wired "charging only" branch.
            // With the receiver present the dongle still carries 2.4G data, so
            // it wins over the cable for the reading (unified rule: plugging
            // in supplies power but does not take over the data channel).
            if (wiredKeyboard != null)
            {
                _cablePresent.Add(d.Id);
                if (dongle == null) _wired.Add(d.Id);
            }

            found.Add(d);
            return found;
        }

        public DeviceReading Read(DeviceInfo d)
        {
            DeviceReading r = new DeviceReading();
            r.UpdatedAt = DateTime.Now;
            r.Online = false;
            r.Level = BatteryLevel.Unknown;

            // Wired mode: the wired channel has no battery command at all. Keep
            // the card online with no percentage so the panel says "USB 有线 ·
            // 仅充电状态" instead of a fabricated level. Charging is inferred
            // from the cable, not measured by the protocol.
            if (_wired.Contains(d.Id))
            {
                r.Online = true;
                r.Percent = null;
                r.Charging = true;
                r.ChargingKnown = false;
                r.Detail = "USB 有线 · 仅充电状态";
                r.Error = "有线模式不提供电量";
                return r;
            }

            try
            {
                byte[] cmd = new byte[20];
                cmd[0] = ReportId;
                cmd[1] = CmdBattery;
                cmd[2] = 0x01;
                cmd[3] = 0x00;
                cmd[19] = Checksum(cmd);

                using (HidSession s = new HidSession(d.HidPath, 20, 20))
                {
                    s.Flush(30);

                    byte[] resp = null;

                    for (int attempt = 0; attempt < 3 && resp == null; attempt++)
                    {
                        if (attempt > 0) System.Threading.Thread.Sleep(120);

                        if (!s.SetOutputReport(cmd))
                        {
                            r.Error = "发送失败（设备被占用？）";
                            return r;
                        }

                        resp = WaitFor(s, 450);
                    }

                    if (resp == null)
                    {
                        ApplyNoReply(r, d.Id);
                        return r;
                    }

                    r.Raw = Hex(resp);

                    int level;
                    bool charging;
                    bool chargingKnown;
                    if (!TryParseBattery(resp, out level, out charging, out chargingKnown))
                    {
                        // The dongle answered, so the device is online; only the
                        // frame was unusable. Keep the card and report "no
                        // reading" instead of letting it vanish.
                        r.Online = true;
                        ApplyCablePower(r, d.Id);
                        r.Error = "电量回复无效";
                        return r;
                    }

                    r.Percent = level;
                    r.Level = BatteryMath.FromPercent(level);
                    r.Online = true;
                    // The cable proves external power even while the dongle
                    // supplies the live 2.4G percentage. ChargingKnown stays
                    // false: the frame's charge bit is not trusted when wired.
                    if (_cablePresent.Contains(d.Id))
                    {
                        ApplyCablePower(r, d.Id);
                    }
                    else
                    {
                        r.Charging = charging;
                        r.ChargingKnown = chargingKnown;
                    }
                    // 0x44 is a static config block, not a battery reading.
                    r.Detail = "2.4G";
                }
            }
            catch (Exception ex)
            {
                r.Error = ex.Message;
            }

            return r;
        }

        /// <summary>
        /// Cable is external-power evidence, not a verified charge bit from
        /// the protocol: ChargingKnown stays false while a cable is present.
        /// </summary>
        private void ApplyCablePower(DeviceReading r, string deviceId)
        {
            if (!_cablePresent.Contains(deviceId)) return;
            r.Charging = true;
            r.ChargingKnown = false;
        }

        /// <summary>
        /// A silent dongle while plugged in is a transport failure, not proof
        /// the keyboard is asleep (unified rule: cable proves power).
        /// </summary>
        private void ApplyNoReply(DeviceReading r, string deviceId)
        {
            if (!_cablePresent.Contains(deviceId))
            {
                r.Sleeping = true;
                r.Error = "设备休眠";
                return;
            }
            ApplyCablePower(r, deviceId);
            r.Detail = "2.4G · USB 供电（未收到电量回复）";
            r.Error = "未收到电量回复";
        }

        private static byte Checksum(byte[] buf)
        {
            int sum = 0;
            for (int i = 0; i < buf.Length - 1; i++) sum += buf[i];
            return (byte)(sum & 0xFF);
        }

        private static bool TryParseBattery(
            byte[] frame, out int percent, out bool charging, out bool chargingKnown)
        {
            percent = 0;
            charging = false;
            chargingKnown = false;

            if (frame == null || frame.Length != 20) return false;
            if (frame[0] != ReportId || frame[1] != CmdBattery) return false;
            if (frame[2] != 0x01 || frame[3] != 0 || frame[4] != 0x02) return false;
            if (frame[19] != Checksum(frame)) return false;
            if (frame[5] > 100) return false;

            percent = frame[5];

            // Same bit field as MCHOSE: low nibble = full status,
            // high nibble = charge status. Only 0 (not charging) and 1
            // (charging) were confirmed on hardware. Any other value means
            // the firmware said something we cannot verify, so the card must
            // show "充电状态未知" instead of claiming the device is discharging.
            int chargeStatus = frame[6] >> 4;
            charging = chargeStatus == 1;
            chargingKnown = chargeStatus == 0 || chargeStatus == 1;
            return true;
        }

        private static byte[] WaitFor(HidSession s, int timeoutMs)
        {
            System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
            byte[] invalid = null;

            while (clock.ElapsedMilliseconds < timeoutMs)
            {
                int remaining = timeoutMs - (int)clock.ElapsedMilliseconds;
                byte[] p = s.Read(Math.Max(1, remaining));
                if (p == null) break;

                if (p.Length < 2 || p[0] != ReportId || p[1] != CmdBattery) continue;

                // The receiver echoes the query first; it carries no level.
                if (p.Length == 20 && p[4] == 0 && p[19] == Checksum(p)) continue;

                int percent;
                bool charging;
                bool chargingKnown;
                if (TryParseBattery(p, out percent, out charging, out chargingKnown)) return p;

                invalid = p;
            }

            return invalid;
        }

        private static string Hex(byte[] b)
        {
            if (b == null) return "";
            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            for (int i = 0; i < b.Length; i++)
            {
                sb.Append(b[i].ToString("X2"));
                sb.Append(' ');
            }
            return sb.ToString().Trim();
        }
    }
}
