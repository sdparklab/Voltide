// VALKYRIE（瓦尔基里 / VKMS）0x374A 系列 2.4G 接收器键鼠电量。
// 协议取自官方 Valkyrie Driver 3.2.13（Electron 应用）渲染层 dist/js/index.*.js
// 的 class EV：___dongleCheck24GStatusByF7 / ___commonFeature：
//
//   const n = await this.___commonFeature(new Uint8Array([247]));
//   const o = n[6], a = n[1], l = n[2];
//   o === 1 -> keyboard: { battery: n[1], isOnline: n[3] === 0, ... }
//   o === 2 -> mouse:    { battery: n[2], isOnline: n[4] === 0, ... }
//   o === 3 -> 两者都有
//
// HID 接口是接收器上的厂商集合 usagePage 0xFFFF / usage 0x0002，
// Feature 报告 65 字节（report ID 0 + 64 字节数据），reportId = 0。
// 官方 WebHID 调用 sendFeatureReport(0, [0xF7, 0...])，等 10ms 后
// receiveFeatureReport(0)；返回的 64 字节数据 n 对应 Windows 缓冲 buf[1..]：
//   buf[2] = n[1] 键盘电量 0-100
//   buf[3] = n[2] 鼠标电量 0-100
//   buf[4] = n[3] 键盘在线标志，0 = 在线
//   buf[5] = n[4] 鼠标在线标志，0 = 在线
//   buf[6] = n[5] isCanSend
//   buf[7] = n[6] 设备类型：1 键盘 / 2 鼠标 / 3 两者
//   buf[9] = n[8] isRFBoot
// 协议没有充电位。为避免在线卡片长期显示「充电状态未知」，这里按常规状态
// 展示（Charging=false，ChargingKnown 保持默认 true）。
// 接收器始终应答 F7；外设休眠时在线位为 1，仍带最后一次电量。
//
// 实机验证（2026-12-18，两个 2.4G 接收器）：
//   VK 87 Max V2 键盘接收器 374A:A272：
//     00 00 5B 00 00 01 01 01 00 00 01 ...  -> type=1, 0x5B=91%, 在线
//   VK M5 EVO 鼠标接收器 374A:A334：
//     00 00 00 64 01 01 01 02 00 00 01 ...  -> type=2, 0x64=100%, 休眠
//
// 官方驱动设备表把 14154（0x374A）的键盘、鼠标、接收器全部挂在同一页面
// 0xFFFF / 用法 0x0002 上，但 F7 状态查询只用于 dongle 类；这里只匹配官方
// 表中 type="dongle" 的 PID，避免把有线直连设备当成 dongle 误报休眠。
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Voltide.Core;
using Voltide.Interop;

namespace Voltide.Providers
{
    public class ValkyrieProvider : IDeviceProvider
    {
        private const ushort VendorId = 0x374A;
        private const ushort VendorPage = 0xFFFF;
        private const ushort VendorUsage = 0x0002;
        private const int ReportLength = 65;       // 1 字节 report ID(0) + 64 字节数据
        private const byte ReportId = 0x00;
        private const byte CmdStatus = 0xF7;

        private const int SettleMs = 15;           // 官方在 SetFeature 与 GetFeature 之间等 10ms
        private const int RetryCount = 3;
        private const int RetryDelayMs = 80;

        private const int KeyboardPercentIndex = 2;
        private const int MousePercentIndex = 3;
        private const int KeyboardOnlineIndex = 4;   // 0 = 在线
        private const int MouseOnlineIndex = 5;      // 0 = 在线
        private const int DeviceTypeIndex = 7;       // 1 键盘 / 2 鼠标 / 3 两者

        // 官方设备表中 type="dongle" 的 PID（VKMS，VID 0x374A）。
        private static readonly ushort[] DongleProductIds =
        {
            41477, 41495, 41504, 41507, 41510, 41513, 41524, 41527,
            41553, 41571, 41576, 41586, 41589, 41592, 41607, 41745,
            41748, 41753, 41762, 41769, 41780, 41783, 41792, 41798,
            41810, 41813
        };

        private DeviceReading _last;

        public string Name { get { return "VALKYRIE 2.4G"; } }

        public List<DeviceInfo> Discover(List<HidDeviceInfo> catalog)
        {
            List<DeviceInfo> found = new List<DeviceInfo>();
            if (catalog == null) return found;

            Dictionary<string, bool> seen = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            foreach (HidDeviceInfo h in catalog)
            {
                if (h == null || h.VendorId != VendorId) continue;
                if (!IsDongleProduct(h.ProductId)) continue;
                if (h.UsagePage != VendorPage || h.Usage != VendorUsage) continue;
                if (h.FeatureReportLength < ReportLength) continue;
                if (string.IsNullOrEmpty(h.Path) || seen.ContainsKey(h.Path)) continue;
                seen.Add(h.Path, true);

                string model = ResolveModel(h);
                DeviceInfo d = new DeviceInfo();
                d.Id = "valkyrie-" + InstanceOf(h);
                d.Brand = "VALKYRIE";
                d.Model = model;
                d.ShortModel = ShortOf(model);
                d.Name = "VALKYRIE " + model;
                d.Kind = KindOf(h.ProductId, model);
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
            r.Level = BatteryLevel.Unknown;

            if (device == null || device.VendorId != VendorId || string.IsNullOrEmpty(device.HidPath))
            {
                r.Error = "不支持的 VALKYRIE 设备";
                return r;
            }

            IntPtr handle = HidNative.CreateFile(
                device.HidPath,
                HidNative.GENERIC_READ | HidNative.GENERIC_WRITE,
                HidNative.FILE_SHARE_RW,
                IntPtr.Zero,
                HidNative.OPEN_EXISTING,
                0,
                IntPtr.Zero);

            if (handle == new IntPtr(-1))
            {
                r.Error = "打开失败（错误 " + Marshal.GetLastWin32Error() + "）";
                return r;
            }

            try
            {
                byte[] reply = null;
                for (int attempt = 0; attempt < RetryCount && reply == null; attempt++)
                {
                    if (attempt > 0) Thread.Sleep(RetryDelayMs);

                    byte[] request = new byte[ReportLength];
                    request[0] = ReportId;
                    request[1] = CmdStatus;
                    if (!HidNative.HidD_SetFeature(handle, request, ReportLength)) continue;

                    Thread.Sleep(SettleMs);
                    byte[] buf = new byte[ReportLength];
                    if (!HidNative.HidD_GetFeature(handle, buf, ReportLength)) continue;

                    int type = buf[DeviceTypeIndex];
                    if (type == 1 || type == 2 || type == 3) reply = buf;
                }

                if (reply == null)
                {
                    RestoreLast(r);
                    r.Sleeping = true;
                    r.Detail = "2.4G";
                    r.Error = "设备休眠";
                    return r;
                }

                int replyType = reply[DeviceTypeIndex];
                // type=3 表示接收器同时连了键盘和鼠标，按 Discover 猜出的类型取其一。
                bool mouseSlot = replyType == 2 ||
                                 (replyType == 3 && device.Kind == DeviceKind.Mouse);
                int percent = mouseSlot ? reply[MousePercentIndex] : reply[KeyboardPercentIndex];
                bool online = mouseSlot ? reply[MouseOnlineIndex] == 0 : reply[KeyboardOnlineIndex] == 0;

                r.Raw = ToHex(reply);
                r.Detail = "2.4G";

                if (percent > 100)
                {
                    r.Error = "电量应答无效";
                    return r;
                }

                r.Percent = percent;
                r.Level = BatteryMath.FromPercent(percent);
                r.Online = online;
                r.Sleeping = !online;
                r.Error = online ? null : "设备休眠";
                _last = r;
                return r;
            }
            catch (Exception ex)
            {
                r.Error = ex.Message;
            }
            finally
            {
                HidNative.CloseHandle(handle);
            }

            return r;
        }

        private static bool IsDongleProduct(ushort pid)
        {
            for (int i = 0; i < DongleProductIds.Length; i++)
                if (DongleProductIds[i] == pid) return true;
            return false;
        }

        private static string ResolveModel(HidDeviceInfo h)
        {
            string product = h.ProductName;
            if (!string.IsNullOrEmpty(product))
            {
                product = product.Trim().Trim('\0');
                StringBuilder sb = new StringBuilder(product.Length);
                bool space = false;
                foreach (char c in product)
                {
                    if (char.IsWhiteSpace(c))
                    {
                        space = sb.Length > 0;
                        continue;
                    }
                    if (space) { sb.Append(' '); space = false; }
                    sb.Append(c);
                }
                if (sb.Length > 0) return sb.ToString();
            }
            if (h.ProductId == 0xA272) return "VK 87 Max V2";
            if (h.ProductId == 0xA334) return "VK M5 EVO";
            return "VK " + h.ProductId.ToString("X4");
        }

        /// <summary>"VK 87 Max V2" -> "VK87 Max V2"；其余保持原样。</summary>
        private static string ShortOf(string model)
        {
            if (string.IsNullOrEmpty(model)) return model;
            if (model.StartsWith("VK ", StringComparison.OrdinalIgnoreCase))
            {
                string rest = model.Substring(3);
                if (rest.Length > 0 && char.IsDigit(rest[0])) return "VK" + rest;
            }
            return model;
        }

        private static DeviceKind KindOf(ushort pid, string model)
        {
            if (pid == 0xA272) return DeviceKind.Keyboard;
            if (pid == 0xA334) return DeviceKind.Mouse;
            if (string.IsNullOrEmpty(model)) return DeviceKind.Unknown;

            string[] tokens = model.Split(new[] { ' ', '-', '_' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < tokens.Length; i++)
            {
                string t = tokens[i];
                // M3 / M4 / M5 / M7 系列鼠标
                if (t.Length >= 2 && (t[0] == 'M' || t[0] == 'm') && char.IsDigit(t[1]))
                    return DeviceKind.Mouse;
            }
            for (int i = 0; i < tokens.Length; i++)
            {
                string t = tokens[i];
                // "VK 87 …" / "MAG 75" 这类带独立数字段的键盘
                bool digits = t.Length > 0;
                for (int k = 0; k < t.Length && digits; k++)
                    if (!char.IsDigit(t[k])) digits = false;
                if (digits) return DeviceKind.Keyboard;
            }
            return DeviceKind.Unknown;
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

        private void RestoreLast(DeviceReading reading)
        {
            if (_last == null || !_last.Percent.HasValue) return;
            reading.Percent = _last.Percent;
            reading.Level = _last.Level;
            reading.Raw = _last.Raw;
            // Charging 不复制：界面先看 Charging，旧值会盖住「设备休眠中」。
            reading.Charging = false;
        }

        private static string ToHex(byte[] report)
        {
            StringBuilder text = new StringBuilder(report.Length * 3);
            for (int i = 0; i < report.Length; i++)
            {
                if (i != 0) text.Append(' ');
                text.Append(report[i].ToString("X2"));
            }
            return text.ToString();
        }
    }
}
