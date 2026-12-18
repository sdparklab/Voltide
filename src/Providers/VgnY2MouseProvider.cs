// VGN 飞龙 Y2 大师版（Dragonfly Y2 Master）2.4G 鼠标接收器，VID 3554 / PID FB52。
// 协议来自官方 VGN HUB 的 vgn-y2 路径（经开源项目 wushuai0802/myfinder-device-battery
// 的 pulsar 提供者整理），并在真实硬件上实测。
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Threading;
using Voltide.Core;
using Voltide.Interop;

namespace Voltide.Providers
{
    /// <summary>
    /// VGN 飞龙 Y2 大师版（Dragonfly Y2 Master）2.4G 接收器 3554:FB52。
    ///
    /// 接收器是复合设备，同一 VID/PID 下有很多集合；只有 MI_01 上的厂商集合
    /// 应答电量：
    ///   usagePage 0xFF02 / usage 0x0002，输入输出报告均 17 字节，report id 0x08。
    ///   （同一设备的 0xFF04 8 字节 Feature 与 0xFF06 49 字节集合都与电量无关。）
    ///
    /// 查询（17 字节，HidD_SetOutputReport / HID SET_REPORT 送出）：
    ///
    ///     08 04 00 00 00 00 00 00 00 00 00 00 00 00 00 00 49
    ///     ^^ ^^                                            ^^
    ///     |  |                                             +-- 校验和：
    ///     |  |                                                 (0x55 - sum(bytes[0..15])) &amp; 0xFF
    ///     |  +------------------------------------------------ 命令 0x04 = 电量查询
    ///     +--------------------------------------------------- report id 0x08
    ///
    /// 回复（17 字节，同一 handle 读回）实测：
    ///
    ///     08 04 00 00 00 02 3C 00 0F B1 00 00 00 00 00 00 4B
    ///                       ^^ ^^ ^^^^^                  ^^
    ///                       |  |  |                      +-- 校验和（同为 0x55 规则）
    ///                       |  |  +------------------------- 电压 mV 大端：0x0FB1 = 4017 mV
    ///                       |  +---------------------------- 充电标志：0x01 接电，0x00 放电
    ///                       +------------------------------- 电量百分比：0x3C = 60%
    ///
    ///     [2..4] 必须为 0，[5] 为 payload 长度标记（2 或 4）；其余字段为 0。
    ///     校验和按整帧前 16 字节计算（含 report id 0x08 与命令 0x04）。
    ///
    /// 鼠标空闲几秒后停止应答（接收器保持静默），这与老 ATK 接收器一致，
    /// 按设备休眠处理；下一次刷新鼠标被唤醒后恢复读数。
    /// 注意：用 0x4D 族校验（老 ATK 373B）发出的查询只会得到一条无效短应答
    /// 08 04 01 00 ... 48，必须使用 0x55 校验。
    /// </summary>
    public class VgnY2MouseProvider : IDeviceProvider
    {
        private const ushort VendorId = 0x3554;
        private const ushort Y2MasterPid = 0xFB52;
        private const ushort VendorPage = 0xFF02;
        private const ushort VendorUsage = 0x0002;

        private const int FrameSize = 17;
        private const byte ReportId = 0x08;
        private const byte CmdBattery = 0x04;
        private const byte ChecksumBase = 0x55;

        private const int PercentIndex = 6;
        private const int ChargingIndex = 7;
        private const int VoltageIndex = 8;

        private const int ReplyTimeoutMs = 900;
        private const int RetryCount = 2;

        public string Name { get { return "VGN Y2 HID"; } }

        public List<DeviceInfo> Discover(List<HidDeviceInfo> catalog)
        {
            List<DeviceInfo> found = new List<DeviceInfo>();
            if (catalog == null) return found;

            Dictionary<string, bool> seen = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            foreach (HidDeviceInfo h in catalog)
            {
                if (h == null || h.VendorId != VendorId || h.ProductId != Y2MasterPid) continue;
                if (h.UsagePage != VendorPage || h.Usage != VendorUsage) continue;
                if (h.InputReportLength != FrameSize || h.OutputReportLength != FrameSize) continue;
                if (string.IsNullOrEmpty(h.Path) || seen.ContainsKey(h.Path)) continue;
                seen.Add(h.Path, true);

                DeviceInfo d = new DeviceInfo();
                d.Id = "vgn-y2-" + InstanceOf(h);
                d.Brand = "VGN";
                d.Model = "Y2 Master";
                d.ShortModel = "Y2 MASTER";
                d.Name = "VGN 飞龙 Y2 大师版";
                d.Kind = DeviceKind.Mouse;
                d.VendorId = h.VendorId;
                d.ProductId = h.ProductId;
                d.HidPath = h.Path;
                d.ProviderName = Name;
                found.Add(d);
            }
            return found;
        }

        public DeviceReading Read(DeviceInfo device)
        {
            DeviceReading r = new DeviceReading();
            r.UpdatedAt = DateTime.Now;
            r.Online = false;
            r.Level = BatteryLevel.Unknown;

            if (device == null || device.VendorId != VendorId || string.IsNullOrEmpty(device.HidPath))
            {
                r.Error = "不支持的 VGN Y2 设备";
                return r;
            }

            try
            {
                byte[] query = CreateQuery();

                using (HidSession s = new HidSession(device.HidPath, FrameSize, FrameSize))
                {
                    s.Flush(30);

                    byte[] resp = null;
                    for (int attempt = 0; attempt < RetryCount && resp == null; attempt++)
                    {
                        if (attempt > 0) Thread.Sleep(120);

                        if (!s.SetOutputReport(query))
                        {
                            r.Error = "发送失败（设备被占用？）";
                            return r;
                        }

                        resp = WaitFor(s);
                    }

                    if (resp == null)
                    {
                        r.Sleeping = true;
                        r.Error = "设备休眠";
                        return r;
                    }

                    int percent;
                    bool charging;
                    int millivolts;
                    if (!TryParse(resp, out percent, out charging, out millivolts))
                    {
                        r.Raw = Hex(resp);
                        r.Error = "电量应答无效";
                        return r;
                    }

                    r.Percent = percent;
                    r.Level = BatteryMath.FromPercent(percent);
                    r.Charging = charging;
                    r.Online = true;
                    r.Detail = "2.4G " + millivolts + " mV";
                    r.Raw = Hex(resp);
                }
            }
            catch (Exception ex)
            {
                r.Error = ex.Message;
            }

            return r;
        }

        internal static byte[] CreateQuery()
        {
            byte[] cmd = new byte[FrameSize];
            cmd[0] = ReportId;
            cmd[1] = CmdBattery;
            cmd[FrameSize - 1] = Checksum(cmd);
            return cmd;
        }

        /// <summary>
        /// 整帧校验：前 16 字节之和与校验字节相加后低 8 位等于 0x55。
        /// </summary>
        private static byte Checksum(byte[] frame)
        {
            int sum = 0;
            for (int i = 0; i < FrameSize - 1; i++) sum += frame[i];
            return (byte)((ChecksumBase - sum) & 0xFF);
        }

        /// <summary>Internal so the parsing rules can be verified without hardware.</summary>
        internal static bool TryParse(byte[] frame, out int percent, out bool charging, out int millivolts)
        {
            percent = 0;
            charging = false;
            millivolts = 0;

            if (frame == null || frame.Length < FrameSize) return false;
            if (frame[0] != ReportId || frame[1] != CmdBattery) return false;
            if (frame[FrameSize - 1] != Checksum(frame)) return false;

            // 同族的 08 04 01 00… 短应答没有 payload 长度标记，这里一并拒掉。
            if (frame[2] != 0 || frame[3] != 0 || frame[4] != 0) return false;
            if (frame[5] != 2 && frame[5] != 4) return false;

            int level = frame[PercentIndex];
            if (level > 100) return false;

            percent = level;
            charging = frame[ChargingIndex] == 0x01;
            millivolts = (frame[VoltageIndex] << 8) | frame[VoltageIndex + 1];
            return true;
        }

        private static byte[] WaitFor(HidSession s)
        {
            Stopwatch timer = Stopwatch.StartNew();
            while (timer.ElapsedMilliseconds < ReplyTimeoutMs)
            {
                int remaining = ReplyTimeoutMs - (int)timer.ElapsedMilliseconds;
                byte[] p = s.Read(Math.Max(60, Math.Min(150, remaining)));
                if (p == null) continue;

                int percent;
                bool charging;
                int millivolts;
                if (TryParse(p, out percent, out charging, out millivolts))
                {
                    byte[] reply = new byte[FrameSize];
                    Array.Copy(p, reply, FrameSize);
                    return reply;
                }
            }
            return null;
        }

        private static string InstanceOf(HidDeviceInfo h)
        {
            if (!string.IsNullOrEmpty(h.Path))
            {
                string[] parts = h.Path.Split('#');
                if (parts.Length >= 3)
                {
                    int cut = parts[2].LastIndexOf('&');
                    if (cut > 0) return parts[2].Substring(0, cut).ToUpperInvariant();
                }
            }
            return h.ProductId.ToString("X4");
        }

        private static string Hex(byte[] b)
        {
            if (b == null) return "";
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < b.Length; i++)
            {
                sb.Append(b[i].ToString("X2"));
                sb.Append(' ');
            }
            return sb.ToString().Trim();
        }
    }
}
