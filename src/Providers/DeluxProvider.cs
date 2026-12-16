using System;
using System.Collections.Generic;
using Voltide.Core;
using Voltide.Interop;

namespace Voltide.Providers
{
    /// <summary>
    /// Delux M700 Pro+ 8K mouse. It enumerates as one of two products:
    ///
    ///   320F:228A  "M700 8K 2.4G"   wireless receiver
    ///   320F:2289  "M700 8K wired"  USB cable
    ///
    /// Both expose the same 0xFF1C/0x0092 64-byte battery channel and answer the
    /// same query, so one provider covers both transports. The 0x320F VID is
    /// shared by ATK, Glorious and Lamzu dongles, so this provider matches those
    /// two PIDs (and the "M700" product string when the firmware exposes one)
    /// and nothing else. The two Delux M800 entries (0x258A) are untouched.
    ///
    /// Battery interface: usage page 0xFF1C / usage 0x0092, 64-byte interrupt
    /// in/out (MI_01 collection 4, the last collection on that interface).
    /// The feature collections (0xFF0B 61-byte and 0xFF02 21-byte) reject
    /// HidD_SetFeature on this unit and never answer, so they are not used.
    ///
    /// Protocol, verified on the real dongle on 2026-11-04:
    ///
    ///   query: 64 bytes written with WriteFile on the 0xFF1C handle.
    ///
    ///     query[0] = 0x04  vendor report id
    ///     query[1] = seq   request sequence (the firmware does not echo it)
    ///     query[2] = 0x00
    ///     query[3] = 0x1A  battery opcode
    ///
    ///   reply: 64 bytes read back from the same handle:
    ///
    ///     04 00 00 1A 00 00 00 00 18 00 00 ...
    ///     ^^       ^^             ^^ ^^
    ///     |        |              |  +-- charging flag: 0x00 discharging,
    ///     |        |              |                    0x01 charging,
    ///     |        |              |                    0x02 full (observed at
    ///     |        |              |                    100% while wired)
    ///     |        |              +----- percent (0x18 = 24)
    ///     |        +-------------------- opcode echo
    ///     +----------------------------- report id echo
    ///
    ///   Sending the same frame with marker 0x00 only echoes it back with a
    ///   zero payload (04 01 00 00 00 ...), so 0x1A really is the battery opcode.
    ///   The percent and charging bytes sit at the same offsets as the ATK V75X
    ///   protocol on this VID/usage. Both charging states were verified on this
    ///   unit: 24% discharging (18 00) and 27% with the cable in (1B 01).
    ///
    ///   Wired query, verified 2026-11-04 on 320F:2289:
    ///     TX 04 01 00 1A ...
    ///     RX 04 01 00 1A 00 00 00 00 57 01 ...   (0x57 = 87%, charging)
    ///   This is a real gauge on the wired channel as well: a valid 0x1A
    ///   reply is shown as read. The firmware may pin the value at 99-100
    ///   while charging; report it as-is instead of "correcting" it.
    ///   An empty or missing reply still leaves the percentage unknown and
    ///   the card says "USB 有线 · 充电中" (cable = external power).
    ///
    /// Liveness, verified 2026-11-14 on the 2.4G receiver:
    ///   a 0x1A query is answered from the dongle cache and never produces a
    ///   link frame, so it cannot tell "mouse switched off" from "mouse on but
    ///   idle" (both return the same cached 0x1A frame).
    ///   A 0xAA link query does produce link frames:
    ///     04 AA 00 AA 00 00 00 00 FF ...   link up (mouse awake)
    ///     04 AA 00 AA 00 00 00 00 00 ...   link down
    ///   Link down covers both a physically switched-off mouse and a mouse
    ///   that auto-slept after its idle timeout: after the transition burst
    ///   both settle to one 00 frame for 0xAA and no reply for 0x00, so frames
    ///   cannot tell them apart (verified 3/3 off and 4/4 auto-slept runs).
    ///   The probe is a liveness query, not an FF gate: when the receiver
    ///   returns no link frame at all, the 0x1A reply is still used, so daily
    ///   use never depends on catching a heartbeat. Only a positive 00 link
    ///   frame suppresses the reading; the UI then shows a grey card with the
    ///   last percentage and "设备休眠中". Right after the link comes up the
    ///   first 0x1A reply can be all zero; that is "not ready yet", not 0%.
    /// </summary>
    public class DeluxProvider : IDeviceProvider
    {
        private const ushort DeluxVid = 0x320F;
        private const ushort WirelessPid = 0x228A;   // "M700 8K 2.4G"
        private const ushort WiredPid = 0x2289;      // "M700 8K wired"
        private const ushort VendorPage = 0xFF1C;
        private const ushort VendorUsage = 0x0092;

        private const int FrameSize = 64;
        private const byte ReportId = 0x04;
        private const byte CmdBattery = 0x1A;
        private const byte CmdLinkState = 0xAA;

        private const int PercentIndex = 8;
        private const int ChargingIndex = 9;

        // Bounded HID read windows, not online/sleep time thresholds.
        private const int BatteryWindowMs = 900;
        private const int LinkWindowMs = 600;

        public string Name { get { return "Delux HID"; } }

        public List<DeviceInfo> Discover(List<HidDeviceInfo> catalog)
        {
            List<DeviceInfo> found = new List<DeviceInfo>();
            Dictionary<string, HidDeviceInfo> candidates = new Dictionary<string, HidDeviceInfo>();

            foreach (HidDeviceInfo h in catalog)
            {
                if (h.VendorId != DeluxVid) continue;
                if (h.ProductId != WirelessPid && h.ProductId != WiredPid) continue;
                if (h.UsagePage != VendorPage) continue;
                if (h.Usage != VendorUsage) continue;
                if (h.InputReportLength != FrameSize) continue;
                if (h.OutputReportLength != FrameSize) continue;
                // Some 0x320F:PID pairs are rebranded; trust the product string
                // when it is present instead of hijacking a different model.
                if (!string.IsNullOrEmpty(h.ProductName) &&
                    h.ProductName.IndexOf("M700", StringComparison.OrdinalIgnoreCase) < 0) continue;

                string key = h.VendorId.ToString("X4") + ":" + h.ProductId.ToString("X4");
                if (!candidates.ContainsKey(key)) candidates.Add(key, h);
            }

            HidDeviceInfo wireless = null;
            HidDeviceInfo wired = null;
            foreach (KeyValuePair<string, HidDeviceInfo> kv in candidates)
            {
                if (kv.Value.ProductId == WirelessPid) wireless = kv.Value;
                else if (kv.Value.ProductId == WiredPid) wired = kv.Value;
            }

            // User decision 2026-11-25: the cable and the 2.4G link can be up
            // at the same time and they are the same mouse, so emit one card.
            // Read over 2.4G when its link is up; the cable is charge evidence
            // only. With no 2.4G interface at all, fall back to the wired
            // transport, which has no usable gauge.
            HidDeviceInfo chosen = wireless != null ? wireless : wired;
            if (chosen == null) return found;

            DeviceInfo d = new DeviceInfo();
            // One stable id: plugging the cable must not look like a new mouse.
            d.Id = "delux-m700";
            d.Brand = "Delux";
            d.Model = "M700 Pro+";
            d.Name = "Delux M700 Pro+";
            d.ShortModel = "M700 Pro+";
            d.Kind = DeviceKind.Mouse;
            d.VendorId = chosen.VendorId;
            d.ProductId = chosen.ProductId;
            d.HidPath = chosen.Path;
            d.ProviderName = Name;
            d.IsCharging = wired != null;   // the cable is in
            found.Add(d);
            return found;
        }

        /// <summary>
        /// Cable in and the 2.4G link is down: the mouse is running on the
        /// wired transport, which has no usable gauge. Report the charge state
        /// without a number instead of a grey "sleeping" card.
        /// </summary>
        private static DeviceReading WiredCharging(DeviceReading r, byte[] linkFrame)
        {
            r.Online = true;
            r.Sleeping = false;
            r.Percent = null;
            r.Level = BatteryLevel.Unknown;
            r.Charging = true;
            r.ChargingKnown = false;
            r.Detail = "USB 有线 · 充电中";
            r.Raw = Hex(linkFrame);
            r.Error = "";
            return r;
        }

        public DeviceReading Read(DeviceInfo device)
        {
            DeviceReading r = new DeviceReading();
            r.UpdatedAt = DateTime.Now;
            r.Online = false;
            r.Level = BatteryLevel.Unknown;

            try
            {
                byte[] cmd = NewQuery();
                using (HidSession s = new HidSession(device.HidPath, FrameSize, FrameSize))
                {
                    s.Flush(30);

                    byte[] resp;
                    int replies;
                    bool linkDown;
                    byte[] linkFrame;

                    if (device.ProductId == WirelessPid)
                    {
                        // A 0x1A query never produces a link frame (the dongle
                        // answers it from cache), so ask the 0xAA liveness
                        // query first. The last link frame decides: FF = link
                        // up, 00 = link down (switched off or auto-slept; the
                        // frames do not distinguish those). No link frame at
                        // all falls through to the 0x1A reply, so this is not
                        // an FF gate and cannot break daily use.
                        ProbeLink(s, LinkWindowMs, out linkDown,
                                  out linkFrame);
                        if (linkDown)
                        {
                            if (device.IsCharging) return WiredCharging(r, linkFrame);
                            r.Sleeping = true;
                            r.Detail = "2.4G";
                            r.Raw = Hex(linkFrame);
                            r.Error = "设备休眠";
                            return r;
                        }
                    }

                    // WriteFile is the path the vendor software uses; keep
                    // SET_REPORT as a fallback for firmware that only takes it.
                    if (!s.Write(cmd, 400) && !s.SetOutputReport(cmd))
                    {
                        r.Online = true;
                        r.Detail = device.ProductId == WiredPid ? "USB 有线" : "2.4G";
                        r.Error = "本轮不可读：发送失败（设备被占用？）";
                        return r;
                    }

                    if (device.ProductId == WirelessPid)
                    {
                        resp = CollectBattery(s, BatteryWindowMs, out replies,
                                              out linkDown, out linkFrame);
                        if (linkDown)
                        {
                            if (device.IsCharging) return WiredCharging(r, linkFrame);
                            r.Sleeping = true;
                            r.Detail = "2.4G";
                            r.Raw = Hex(linkFrame);
                            r.Error = "设备休眠";
                            return r;
                        }
                        if (resp == null)
                        {
                            r.Online = true;
                            r.Detail = "2.4G";
                            r.Raw = linkFrame == null ? "" : Hex(linkFrame);
                            r.Error = "本轮不可读：没有电量回复";
                            if (device.IsCharging)
                            {
                                r.Charging = true;
                                r.ChargingKnown = false;
                                r.Detail = "2.4G · 充电中";
                            }
                            return r;
                        }
                    }
                    else
                    {
                        // Wired: a single reply is the whole protocol.
                        resp = WaitFor(s, 700);
                        if (resp == null)
                        {
                            r.Online = true;
                            r.Detail = "USB 有线";
                            r.Charging = true;
                            r.ChargingKnown = false;
                            r.Error = "本轮不可读：有线没有电量回复";
                            return r;
                        }
                    }

                    r.Raw = Hex(resp);

                    // First reply after the link comes up is all zeroes.
                    if (IsEmptyPayload(resp))
                    {
                        r.Online = true;
                        r.Error = "设备未就绪";
                        if (device.ProductId == WiredPid)
                        {
                            r.Charging = true;
                            r.ChargingKnown = false;
                            r.Detail = "USB 有线 · 充电中";
                        }
                        else
                        {
                            r.Detail = "2.4G";
                        }
                        return r;
                    }

                    int level = resp[PercentIndex];
                    int chargeByte = resp[ChargingIndex];
                    if (level > 100 || chargeByte > 2)
                    {
                        r.Online = true;
                        r.Percent = null;
                        r.Detail = device.ProductId == WiredPid ? "USB 有线" : "2.4G";
                        if (device.ProductId == WiredPid)
                        {
                            r.Charging = true;
                            r.ChargingKnown = false;
                        }
                        r.Error = "读数异常";
                        return r;
                    }

                    // 0x01 = charging, 0x02 = full (seen at 100% on the cable).
                    bool charging = chargeByte == 0x01 || chargeByte == 0x02;
                    bool wired = device.ProductId == WiredPid;

                    r.Online = true;
                    r.Charging = charging;

                    if (device.IsCharging)
                    {
                        // Cable in while the 2.4G link still carries the reply:
                        // the percentage is the live wireless reading, and the
                        // cable only proves charging (unified rules 1 and 2).
                        if (!charging) r.ChargingKnown = false;
                        r.Charging = true;
                    }

                    if (wired)
                    {
                        // User decision 2026-11-25: the wired channel reports
                        // 99-100% as soon as the cable is in, which is a
                        // charging-state placeholder, not a gauge. Show the
                        // transport and the charge state, never the number.
                        r.Percent = null;
                        r.Level = BatteryLevel.Unknown;
                        r.Detail = "USB 有线 · 充电中";
                        r.Charging = true;
                        r.ChargingKnown = false;
                    }
                    else
                    {
                        // A 0x1A reply without a 00 link frame is the daily-use
                        // online reading. Cached values while OFF and no 00 are
                        // the accepted known cost of this product decision.
                        r.Percent = level;
                        r.Level = BatteryMath.FromPercent(level);
                        r.Detail = device.IsCharging ? "2.4G · 充电中" : "2.4G";
                    }
                }
            }
            catch (Exception ex)
            {
                r.Online = true;
                r.Detail = device.ProductId == WiredPid ? "USB 有线" : "2.4G";
                r.Error = "本轮不可读：" + ex.Message;
            }

            return r;
        }

        private static byte[] NewQuery()
        {
            byte[] cmd = new byte[FrameSize];
            cmd[0] = ReportId;
            cmd[3] = CmdBattery;
            return cmd;
        }

        /// <summary>All payload bytes zero: the receiver has no reading yet.</summary>
        private static bool IsEmptyPayload(byte[] frame)
        {
            for (int i = PercentIndex; i < frame.Length; i++)
            {
                if (frame[i] != 0) return false;
            }
            return true;
        }

        /// <summary>
        /// Sends the 0xAA link query and reads one bounded window. The last
        /// 04 AA 00 AA frame decides the state: byte 8 FF = link up, 00 = link
        /// down. Any other byte, and no link frame at all, leaves linkDown
        /// false so the caller falls back to the 0x1A reply. This is the only
        /// query that makes the receiver emit a link frame; a 0x1A query is
        /// answered from cache and never does.
        /// </summary>
        private static void ProbeLink(HidSession s, int windowMs,
            out bool linkDown, out byte[] lastLinkFrame)
        {
            linkDown = false;
            lastLinkFrame = null;

            byte[] cmd = new byte[FrameSize];
            cmd[0] = ReportId;
            cmd[1] = 0x01;
            cmd[3] = CmdLinkState;
            if (!s.Write(cmd, 400) && !s.SetOutputReport(cmd)) return;

            System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
            while (clock.ElapsedMilliseconds < windowMs)
            {
                int remaining = windowMs - (int)clock.ElapsedMilliseconds;
                byte[] p = s.Read(Math.Max(1, remaining));
                if (p == null) break;

                if (p.Length > 8 &&
                    p[0] == ReportId &&
                    p[1] == 0xAA &&
                    p[3] == 0xAA)
                {
                    lastLinkFrame = p;
                    linkDown = p[8] == 0x00;
                }
            }
        }

        /// <summary>
        /// Reads frames for one bounded HID window. The last 04 AA 00 AA link
        /// frame decides link state (FF = up, 00 = down). The last 0x1A frame
        /// is this refresh's battery reply.
        /// </summary>
        private static byte[] CollectBattery(
            HidSession s, int windowMs, out int count, out bool linkDown,
            out byte[] linkFrame)
        {
            count = 0;
            linkDown = false;
            linkFrame = null;
            byte[] last = null;

            System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
            while (clock.ElapsedMilliseconds < windowMs)
            {
                int remaining = windowMs - (int)clock.ElapsedMilliseconds;
                byte[] p = s.Read(Math.Max(1, remaining));
                if (p == null) break;

                if (p.Length > 8 &&
                    p[0] == ReportId &&
                    p[1] == 0xAA &&
                    p[3] == 0xAA)
                {
                    linkDown = p[8] == 0x00;
                    linkFrame = p;
                    continue;
                }

                if (p.Length > ChargingIndex &&
                    p[0] == ReportId &&
                    p[3] == CmdBattery)
                {
                    count++;
                    last = p;
                }
            }

            return last;
        }

        /// <summary>
        /// One frame at a time: zero-payload echoes share the report id but have
        /// marker 0x00, so the marker byte keeps them out of the result.
        /// </summary>
        private static byte[] WaitFor(HidSession s, int timeoutMs)
        {
            for (int i = 0; i < 12; i++)
            {
                byte[] p = s.Read(Math.Max(60, timeoutMs / 4));
                if (p == null) return null;
                if (p.Length > ChargingIndex &&
                    p[0] == ReportId &&
                    p[3] == CmdBattery) return p;
            }
            return null;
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
