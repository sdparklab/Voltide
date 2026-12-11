// ROYUAN-family 2.4G keyboard receiver ("Shark" / "ROYUAN" boards).
using System;
using System.Collections.Generic;
using System.Threading;
using Voltide.Core;
using Voltide.Interop;

namespace Voltide.Providers
{
    /// <summary>
    /// ROYUAN-family 2.4G keyboard (NOOPPO, Attack Shark, Akko, MonsGeek, VGN …
    /// share this vendor stack). Verified on a NOOPPO C98 Pro, 3151:5026, over
    /// its 2.4G link (2026-11-20):
    ///
    ///   collection : usage page 0xFFFF, usage 0x0002, 65-byte feature report
    ///                (the 64-byte report plus its report id 0). The same board's
    ///                usage page 0xFFFF / usage 0x0001 collection carries the
    ///                magnetic-switch travel stream and has no feature report,
    ///                so it is rejected here.
    ///
    ///   query : one 65-byte feature report, report id 0, opcode 0xF7
    ///           ("receiver status") in byte 1, sent with HidD_SetFeature.
    ///
    ///   reply : the same 65-byte feature report read back with HidD_GetFeature.
    ///           Bytes below are offsets *after* the report id, i.e. reply[1+n]:
    ///
    ///     n=0  1 when a relayed reply is waiting
    ///     n=1  keyboard battery, percent        (live capture: 0x47 = 71%)
    ///     n=2  mouse battery, percent           (0x64 = 100%)
    ///     n=3  keyboard online when 0           (0 = online)
    ///     n=4  mouse online when 0
    ///     n=5  1 when the receiver will accept a command to relay
    ///     n=6  1 keyboard, 2 mouse, 3 both
    ///     n=7,
    ///     n=8  RF boot flags: both 1 in boot, both 0 done
    ///
    /// Battery is answered by the receiver itself, so no command is sent to the
    /// keyboard and nothing is written to it. The percent is a cached figure: it
    /// is still answered while the keyboard is off, which is why presence has to
    /// come from n=3 rather than from the number.
    ///
    /// There is no charge flag in this status reply: while the keyboard charges the
    /// receiver reports 100 % regardless of the real level (71 % -> 100 % within
    /// minutes, verified 2026-11-20) and no other byte moves. Charging is therefore
    /// reported as unknown, and the 100 % shown while plugged in is not "full".
    ///
    /// Unsupported opcodes replay the previous reply instead of returning an
    /// error, so a probe must compare against the preceding answer, not zero.
    /// </summary>
    public class RoyuanKeyboardProvider : IDeviceProvider
    {
        private const ushort RoyuanVid = 0x3151;
        private const ushort VendorPage = 0xFFFF;
        private const ushort CommandUsage = 0x0002;
        private const int FeatureLength = 65;

        private const byte ReportId = 0x00;
        private const byte StatusOpcode = 0xF7;
        private const byte IdentifyOpcode = 0x8F;
        private const byte RelaySelectOpcode = 0xF6;
        private const byte RelayReleaseOpcode = 0xFC;

        // Offsets after the report id, see the class comment.
        private const int KeyboardPercent = 2;
        private const int KeyboardPresent = 4;

        private const int ReplyWaitMs = 120;

        // device id per HID path. The board reports it itself, but through the
        // receiver's relay, which costs several feature exchanges; a board does not
        // change identity while plugged in, so cache it (a failed lookup retries
        // after a minute instead of on every refresh).
        private static readonly Dictionary<string, IdentifyStamp> _identify =
            new Dictionary<string, IdentifyStamp>();
        private static readonly object _identifyLock = new object();

        private sealed class IdentifyStamp
        {
            public int Id;
            public DateTime At;
        }

        public string Name { get { return "ROYUAN HID"; } }

        public List<DeviceInfo> Discover(List<HidDeviceInfo> catalog)
        {
            List<DeviceInfo> found = new List<DeviceInfo>();
            if (catalog == null) return found;

            foreach (HidDeviceInfo h in catalog)
            {
                // Adding another board of this family is this match plus a row in
                // docs/protocols/, unless it lands on a different report length.
                if (h.VendorId != RoyuanVid) continue;
                if (h.UsagePage != VendorPage) continue;
                if (h.Usage != CommandUsage) continue;
                if (h.FeatureReportLength != FeatureLength) continue;
                if (string.IsNullOrEmpty(h.Path)) continue;

                string brand = "ROYUAN";
                string model = string.IsNullOrEmpty(h.ProductName)
                    ? "2.4G 无线键盘"
                    : h.ProductName.Trim();
                string display = model;

                // The receiver's product string is just "2.4G Wireless Keyboard" on
                // every board of this family, so the real model comes from the
                // keyboard's own identify reply.
                string idBrand;
                string idModel;
                if (TryModel(IdentifyCached(h.Path), out idBrand, out idModel))
                {
                    brand = idBrand;
                    model = idModel;
                    display = idBrand + " " + idModel;
                }

                DeviceInfo d = new DeviceInfo();
                d.Id = "royuan-" + h.VendorId.ToString("X4") + ":" +
                       h.ProductId.ToString("X4") + "-" + h.Path;
                d.Brand = brand;
                d.Model = model;
                d.ShortModel = model;
                d.Name = display;
                d.Kind = DeviceKind.Keyboard;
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
            r.Level = BatteryLevel.Unknown;
            // The status reply has no charging bit, and the vendor's own app shows a
            // flat 100% while plugged in — so there is nothing to report, ever.
            r.ChargingKnown = false;   // the status reply carries no charging bit

            try
            {
                using (HidSession s = new HidSession(d.HidPath, FeatureLength, FeatureLength))
                {
                    byte[] query = new byte[FeatureLength];
                    query[0] = ReportId;
                    query[1] = StatusOpcode;
                    if (!HidNative.HidD_SetFeature(s.Handle, query, query.Length))
                        throw new InvalidOperationException("发送失败（设备被占用？）");

                    Thread.Sleep(ReplyWaitMs);

                    byte[] reply = new byte[FeatureLength];
                    reply[0] = ReportId;
                    if (!HidNative.HidD_GetFeature(s.Handle, reply, reply.Length))
                        throw new InvalidOperationException("未收到状态回复");

                    // Only a 2.4 GHz receiver answers 0xF7. A board plugged in by
                    // cable never does: GetFeature hands back the feature buffer,
                    // which is either our own query ("00 F7 ...") or whatever the
                    // vendor tool last wrote (sharkfin's 0x28 clock frame showed up
                    // here as "00 28 ... D7 07"). A real status reply always has a
                    // pending flag of 0/1 in this byte; an opcode means replay.
                    if (reply[1] > 1)
                    {
                        r.Sleeping = true;
                        r.Error = "有线模式不报电量（请用 2.4G 接收器）";
                        return r;
                    }

                    r.Raw = Hex(reply, 10);
                    r.Online = true;

                    int percent = reply[KeyboardPercent];
                    if (percent > 100)
                    {
                        r.Error = "读数异常";
                        return r;
                    }

                    // n=3 flips to non-zero whenever the keyboard sleeps, which
                    // it does while idle even though the receiver keeps the last
                    // figure. Keep showing that figure and say it is cached;
                    // only a zero while offline is "not reported".
                    if (reply[KeyboardPresent] != 0)
                    {
                        if (percent == 0)
                        {
                            r.Sleeping = true;
                            r.Error = "键盘离线";
                            return r;
                        }

                        r.Sleeping = true;
                        r.Detail = "2.4G";
                    }
                    else if (percent == 0)
                    {
                        // A keyboard is never genuinely at 0 %: it powers off long
                        // before that. Verified 2026-11-22 — after unplugging a fully
                        // charged C98 Pro the receiver answered 0 while still
                        // reporting the board online, and stayed that way until the
                        // board's power switch was flipped (the cache had been
                        // emptied and the link had not re-handshaked). Report "no
                        // reading yet", never an empty battery.
                        r.Sleeping = true;
                        r.Error = "接收器未上报电量（拨一下键盘电源）";
                        return r;
                    }
                    else
                    {
                        r.Detail = "2.4G";
                    }

                    r.Percent = percent;
                    r.Level = BatteryMath.FromPercent(percent);
                }
            }
            catch (Exception ex)
            {
                r.Error = ex.Message;
            }

            return r;
        }


        /// <summary>
        /// Reads the keyboard's own device id through the receiver's relay, so the
        /// card can show a real model name instead of the generic product string.
        /// Returns -1 when the keyboard does not answer (asleep, unpaired).
        /// </summary>
        private static int ReadIdentify(string path)
        {
            try
            {
                using (HidSession s = new HidSession(path, FeatureLength, FeatureLength))
                {
                    if (!WaitForRelay(s)) return -1;

                    byte[] sel = new byte[FeatureLength];
                    sel[0] = ReportId;
                    sel[1] = RelaySelectOpcode;
                    sel[2] = 0x0A;   // keyboard target
                    if (!HidNative.HidD_SetFeature(s.Handle, sel, sel.Length)) return -1;

                    byte[] req = new byte[FeatureLength];
                    req[0] = ReportId;
                    req[1] = IdentifyOpcode;
                    req[8] = (byte)(0xFF - IdentifyOpcode);   // Bit7 checksum
                    if (!HidNative.HidD_SetFeature(s.Handle, req, req.Length)) return -1;
                    Thread.Sleep(150);

                    bool ready = false;
                    for (int i = 0; i < 8 && !ready; i++)
                    {
                        byte[] st = Ask(s, StatusOpcode);
                        if (st != null && st[1] == 1) ready = true;
                        else Thread.Sleep(100);
                    }
                    if (!ready) return -1;

                    byte[] release = new byte[FeatureLength];
                    release[0] = ReportId;
                    release[1] = RelayReleaseOpcode;
                    HidNative.HidD_SetFeature(s.Handle, release, release.Length);

                    byte[] reply = new byte[FeatureLength];
                    if (!HidNative.HidD_GetFeature(s.Handle, reply, reply.Length)) return -1;
                    if (reply[1] != IdentifyOpcode) return -1;
                    return reply[2] | (reply[3] << 8) | (reply[4] << 16) | (reply[5] << 24);
                }
            }
            catch
            {
                return -1;
            }
        }

        private static int IdentifyCached(string path)
        {
            lock (_identifyLock)
            {
                IdentifyStamp stamp;
                if (_identify.TryGetValue(path, out stamp) &&
                    (stamp.Id > 0 || (DateTime.Now - stamp.At).TotalSeconds < 60))
                    return stamp.Id;
            }

            int id = ReadIdentify(path);

            lock (_identifyLock)
            {
                IdentifyStamp stamp;
                if (!_identify.TryGetValue(path, out stamp))
                {
                    stamp = new IdentifyStamp();
                    _identify.Add(path, stamp);
                }
                stamp.Id = id;
                stamp.At = DateTime.Now;
            }

            return id;
        }

        private static byte[] Ask(HidSession s, byte opcode)
        {
            byte[] q = new byte[FeatureLength];
            q[0] = ReportId;
            q[1] = opcode;
            if (!HidNative.HidD_SetFeature(s.Handle, q, q.Length)) return null;
            Thread.Sleep(80);
            byte[] r = new byte[FeatureLength];
            if (!HidNative.HidD_GetFeature(s.Handle, r, r.Length)) return null;
            return r;
        }

        private static bool WaitForRelay(HidSession s)
        {
            for (int i = 0; i < 5; i++)
            {
                byte[] st = Ask(s, StatusOpcode);
                if (st != null && st[6] == 1) return true;
                Thread.Sleep(100);
            }
            return false;
        }

        /// <summary>
        /// Device ids seen on real hardware (and in sharkfin's registry). An id that
        /// is not here keeps the generic product string, which is still better than
        /// a wrong name.
        /// </summary>
        private static bool TryModel(int id, out string brand, out string model)
        {
            brand = null;
            model = null;

            switch (id)
            {
                case 2694: brand = "NOOPPO"; model = "C98 Pro"; return true;
                case 1220: brand = "NOOPPO"; model = "C98 Pro"; return true;
                case 942:  brand = "AKOS";   model = "BC98";    return true;
                default: return false;
            }
        }

        private static string Hex(byte[] b, int count)
        {
            if (b == null) return "";
            int n = Math.Min(count, b.Length);
            System.Text.StringBuilder sb = new System.Text.StringBuilder(n * 3);
            for (int i = 0; i < n; i++)
            {
                sb.Append(b[i].ToString("X2"));
                sb.Append(' ');
            }
            return sb.ToString().Trim();
        }
    }
}
