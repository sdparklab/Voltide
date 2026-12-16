using System;
using System.Collections.Generic;
using System.Text;
using Voltide.Core;
using Voltide.Interop;

namespace Voltide.Providers
{
    /// <summary>
    /// Inphic (英菲克) IN9 2.4G wireless mouse. The receiver enumerates as a
    /// composite USB device (USB\VID_248A&amp;PID_5B2F, "Wireless-Receiver")
    /// and exposes the vendor channel as usage page 0xFF00 / usage 0x0001
    /// with a 33-byte feature report.
    ///
    /// Wired-only operation (USB cable attached, receiver unplugged) enumerates
    /// a second interface, PID 0x5B2E, with the same usage page / usage and the
    /// same 33-byte feature report. Verified live 2026-11-11: it answers the
    /// identical query and returns the same layout. While the cable is attached
    /// the wired channel reports 100% and charge state 1, but that percentage is
    /// a charging-state placeholder rather than a gauge, and the receiver
    /// answers the same query with a zeroed template frame. The card therefore
    /// shows "有线 · 充电中" with no percentage. The wired interface wins
    /// whenever it is present, so one mouse never produces two cards.
    ///
    /// Protocol recovered on 2026-11-04 by disassembling the vendor app
    /// (Inphic IN9 GM.exe): CBattery builds the frame at RVA 0x432BCC and
    /// parses the reply at RVA 0x432E80. USBPcap could not be used on this
    /// machine (its filter driver loaded but created no \\.\USBPcapN device),
    /// so the frames were read out of the binary instead of a capture.
    ///
    ///   33-byte FEATURE report, report ID 0x0C.
    ///   Query : SET_FEATURE  0C 01 20 00 &lt;seq&gt; 00 00 00 ... (33 bytes)
    ///   wait  : ~10 ms (the vendor app calls Sleep(10) here)
    ///   Reply : GET_FEATURE into a buffer prefilled with 0xFF, byte[0] = 0x0C
    ///           valid   when reply[2] == 0x20 and reply[3] == 0x00
    ///                   and reply[6] != 0
    ///           an invalid reply is retried by the vendor app after sending
    ///           the query again; we do the same.
    ///
    ///   reply[8..11]  model string, "M909" on this unit
    ///   reply[0x12]   battery percent (0..100)
    ///   reply[0x13]   charge state: 1 = charging, 2 = charging + full, else 0
    ///   reply[0x15]   link/alive: 1 while the mouse is awake, 0 once it
    ///                 sleeps or is switched off. The receiver keeps replaying
    ///                 the last battery frame while the link is down, so the
    ///                 percentage is stale whenever this byte is 0.
    ///
    ///   Verified live 2026-11-29: switched off -> 0 for 5+ minutes with the
    ///   battery frozen at 40%; power-on -> 1 within one second and the
    ///   battery refreshed to 69/68; about 90 s without movement -> 0 again,
    ///   first movement -> 1. The vendor parser at RVA 0x432E80 treats
    ///   reply[0x15] as an arrival/leave event, which matches.
    ///
    ///   Verified live 2026-11-04 (discharging, vendor app running):
    ///   0C 01 20 00 01 01 10 00 4D 39 30 39 30 01 00 25 26 FF 41 00 FF ...
    ///   -> percent 0x41 = 65, charge 0.
    ///
    ///   The counter byte at index 4 is incremented by the vendor app on every
    ///   query; the mouse echoes it back but does not require a value.
    /// </summary>
    public class InphicProvider : IDeviceProvider
    {
        private const ushort InphicVid = 0x248A;
        private const ushort InphicPidReceiver = 0x5B2F;
        private const ushort InphicPidWired = 0x5B2E;
        // One stable id for both transports: the UI keys card order and its
        // last-percent cache by it, so plugging or unplugging the cable must
        // not look like a different mouse.
        private const string InphicDeviceId = "inphic-in9";
        private const ushort PageVendor = 0xFF00;
        private const ushort UsageVendor = 0x0001;
        private const int FrameLength = 33;
        private const byte RidQuery = 0x0C;
        private const byte QueryMarker = 0x20;
        private const int OffBattery = 0x12;
        private const int OffCharge = 0x13;
        private const int OffLink = 0x15;
        private const byte ChargeOn = 1;
        private const byte ChargeFull = 2;

        public string Name { get { return "INPHIC Mouse"; } }

        public List<DeviceInfo> Discover(List<HidDeviceInfo> catalog)
        {
            // The same mouse exposes two vendor interfaces: the 2.4G receiver
            // (0x5B2F) and, while the USB cable is attached, a wired interface
            // (0x5B2E). While the cable is attached the mouse talks over the
            // wired channel and the receiver answers with a zeroed template
            // frame (verified 2026-11-11), so the wired interface wins whenever
            // it is present. Exactly one of the two lists is used, which also
            // keeps one mouse from producing two cards.
            List<HidDeviceInfo> receiver = new List<HidDeviceInfo>();
            List<HidDeviceInfo> wired = new List<HidDeviceInfo>();
            HashSet<string> seen = new HashSet<string>();

            foreach (HidDeviceInfo h in catalog)
            {
                if (h.VendorId != InphicVid) continue;
                if (h.UsagePage != PageVendor) continue;
                if (h.Usage != UsageVendor) continue;
                if (h.FeatureReportLength != FrameLength) continue;
                if (!seen.Add(h.Path)) continue;

                if (h.ProductId == InphicPidReceiver) receiver.Add(h);
                else if (h.ProductId == InphicPidWired) wired.Add(h);
            }

            List<HidDeviceInfo> chosen = wired.Count > 0 ? wired : receiver;

            List<DeviceInfo> found = new List<DeviceInfo>();
            foreach (HidDeviceInfo h in chosen)
            {
                DeviceInfo d = new DeviceInfo();
                d.Id = InphicDeviceId;
                d.Brand = "INPHIC";
                d.Model = "IN9";
                d.ShortModel = "IN9";
                d.Name = "英菲克 IN9";
                d.Kind = DeviceKind.Mouse;
                d.VendorId = h.VendorId;
                d.ProductId = h.ProductId;
                d.HidPath = h.Path;
                d.ProviderName = Name;
                found.Add(d);
            }
            return found;
        }

        public DeviceReading Read(DeviceInfo d)
        {
            DeviceReading r = new DeviceReading();
            r.UpdatedAt = DateTime.Now;
            r.Online = false;
            r.Level = BatteryLevel.Unknown;

            bool wired = d.ProductId == InphicPidWired;

            try
            {
                using (HidSession s = new HidSession(d.HidPath, FrameLength, FrameLength))
                {
                    s.Flush(30);

                    byte[] reply = null;
                    byte seq = 1;
                    for (int attempt = 0; attempt < 3 && reply == null; attempt++)
                    {
                        if (attempt > 0) System.Threading.Thread.Sleep(60);

                        if (!SendQuery(s, seq++))
                        {
                            r.Error = "查询发送失败";
                            continue;
                        }

                        reply = FetchReply(s);
                    }

                    // A send failure from an earlier attempt is stale once a
                    // reply arrived; keep it only when no reply came at all.
                    if (reply != null) r.Error = null;

                    if (wired)
                    {
                        // Cable attached: the mouse charges through this channel
                        // and the firmware reports 100% while doing so, which is
                        // not a usable gauge. Show the transport state without a
                        // number instead of repeating 100 (or the receiver's
                        // zeroed template) as if it had been measured.
                        r.Online = true;
                        r.Sleeping = false;
                        r.Charging = true;
                        r.Detail = "有线 · 充电中";
                        r.ChargingKnown = false;

                        if (reply != null)
                        {
                            r.Raw = Hex(reply, OffBattery + 2);
                            byte wiredCharge = reply[OffCharge];
                            r.ChargingKnown = wiredCharge == ChargeOn || wiredCharge == ChargeFull;
                        }
                        else
                        {
                            r.Error = "充电中，电量不可用";
                        }
                        return r;
                    }

                    if (reply == null)
                    {
                        r.Sleeping = true;
                        r.Error = "设备无响应";
                        return r;
                    }

                    // A switched-off or auto-slept mouse still gets a reply:
                    // the receiver replays its last battery frame. Only
                    // reply[0x15] follows the link, so never present the
                    // cached percentage as live while that byte is 0.
                    if (reply[OffLink] == 0)
                    {
                        return Asleep(r, reply);
                    }

                    int percent = reply[OffBattery];
                    byte charge = reply[OffCharge];

                    r.Raw = Hex(reply, OffBattery + 2);
                    r.Detail = "2.4G";

                    if (percent > 100)
                    {
                        r.Error = "电量字段越界: " + percent;
                        return r;
                    }

                    r.Charging = charge == ChargeOn || charge == ChargeFull;
                    if (r.Charging)
                    {
                        // User decision 2026-11-29: the firmware pins the
                        // percentage at 100 while the cable is attached, so a
                        // charging card shows the transport and the charge
                        // state, never that number. Same rule as the wired
                        // channel (2026-11-11).
                        r.Percent = null;
                        r.Level = BatteryLevel.Unknown;
                        r.Detail = "2.4G · 充电中";
                    }
                    else
                    {
                        r.Percent = percent;
                        r.Level = BatteryMath.FromPercent(percent);
                    }
                    r.Online = true;
                }
            }
            catch (Exception ex)
            {
                r.Error = ex.Message;
            }

            return r;
        }

        /// <summary>SET_FEATURE with the 33-byte query frame the vendor app builds.</summary>
        private static bool SendQuery(HidSession s, byte seq)
        {
            byte[] tx = new byte[FrameLength];
            tx[0] = RidQuery;
            tx[1] = 0x01;
            tx[2] = QueryMarker;
            tx[3] = 0x00;
            tx[4] = seq;
            tx[5] = 0x00;
            tx[6] = 0x00;
            if (!s.SetFeature(tx, 400)) return false;

            // The mouse needs a moment to fill the reply bank; the vendor app
            // waits 10 ms, then reads.
            System.Threading.Thread.Sleep(10);
            return true;
        }

        /// <summary>
        /// GET_FEATURE into a 0xFF-prefilled buffer. Returns null when the reply
        /// is the untouched filler or does not carry the query marker.
        /// </summary>
        private static byte[] FetchReply(HidSession s)
        {
            byte[] rx = new byte[FrameLength];
            for (int i = 0; i < rx.Length; i++) rx[i] = 0xFF;
            rx[0] = RidQuery;

            if (!s.GetFeature(rx, 400)) return null;
            if (rx[0] != RidQuery) return null;
            if (rx[2] != QueryMarker || rx[3] != 0x00) return null;
            if (rx[6] == 0x00) return null;
            return rx;
        }

        /// <summary>
        /// Receiver present, link down: the mouse is asleep or switched off
        /// and the battery bytes are its last cached frame. Show the transport
        /// state without a number instead of a live-looking percentage.
        /// </summary>
        private static DeviceReading Asleep(DeviceReading r, byte[] reply)
        {
            r.Sleeping = true;
            r.Detail = "2.4G";
            r.Raw = Hex(reply, OffLink + 1);
            r.Error = "设备休眠";
            return r;
        }

        private static string Hex(byte[] b, int count)
        {
            if (b == null) return "";
            StringBuilder sb = new StringBuilder();
            int n = count < b.Length ? count : b.Length;
            for (int i = 0; i < n; i++)
            {
                sb.Append(b[i].ToString("X2"));
                sb.Append(' ');
            }
            return sb.ToString().Trim();
        }
    }
}
