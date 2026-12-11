# Windows 抓包

目标是拿到官方工具读出电量那一来一回的两个报文。有实物的时候，这条路比逆向驱动快一个数量级——先抓，抓不到再拆驱动。

## 准备

- 官方配置软件装好，确认**它自己能显示电量**。它读不出来，就没有可对照的流量，先解决这个再谈抓包。
- [USBPcap](https://desowin.org/usbpcap/) + Wireshark。USBPcap 安装时勾选设备所插的根集线器。笔记本上多半是 `USBPcap2` 或 `USBPcap3`；**别全选**，全选会掉包，而且噪音大到没法看。
- 记下设备插在哪个口，中途别换。

## 抓

1. Wireshark 选对应的 `USBPcapN` 接口开始抓。
2. 打开官方工具，切到电量显示，或点一次它的刷新。
3. 读数出现后停止抓包。

只看这台设备：

```
usb.idVendor == 0x258a
```

`0x258a` 换成目标 VID。接收器和设备可能是同一个 VID、不同 PID，先用上面的过滤看全貌再收窄。

## 找那一来一回

HID 的 feature report 走控制传输，特征很好认：

| 动作 | bmRequestType | bRequest | wValue |
|---|---|---|---|
| 发查询（SET_REPORT） | `0x21` | `0x09` | 高字节 `0x03`，低字节 report id |
| 读回复（GET_REPORT） | `0xA1` | `0x01` | 同上 |

过滤器：

```
usb.setup.bRequest == 0x09 || usb.setup.bRequest == 0x01
```

`wValue` 高字节是 `0x03` 说明是 feature report；`0x02` 是 output report（对应 `HidD_SetOutputReport`）。两种都可能承载电量查询，看官方工具用的是哪个。

**另一种情况：设备主动上报。** 官方工具什么都不发，只是在读 interrupt IN。这时看：

```
usb.transfer_type == 0x01 && usb.endpoint_address.direction == 1
```

周期性出现的同一帧就是它。这类设备往往不需要查询，`Read()` 里挂一个读循环即可——但要处理「不主动发就永远读不到」的超时。

## 取报文

在目标帧上右键 → Copy → **Bytes → Hex Dump**，贴进笔记。

帧里常见的结构，逐字节对一遍：

- **第 0 字节**：report id。注意 C# 里 `byte[]` 传给 `HidD_SetFeature` 时，这个 id 就在 `buf[0]`，长度是 `FeatureReportLength`（含 id）。少一位或多一位都会静默失败。
- **开头几个字节**：固定的命令码，例如 `02 12 01` 表示「查电池」。
- **序列号**：多数厂商每发一次就自增，回复里原样带回。回调对不上就是没应答。
- **校验**：常见是前面若干字节求和取低 8 位，放在倒数几位。**总和取模还是异或、算到第几位为止**，这三件事必须写准。
- **百分比**：找一个 0–100 之间、充放电时会变的字节。找不到就看它在插电时是否跳成 `0xFF` 之类的哨兵值。

## 收尾

- 存 `File → Export Specified Packets`，只留目标设备相关的包。`*.pcap` 已在 `.gitignore` 里，**不要提交**；把 hex 贴进 `docs/protocols/<品牌>-<型号>.md`。
- 同一次抓包顺手记下：设备休眠 30 秒后再查会发生什么（超时？返回全 `0xFF`？还是照常应答？）。这个行为决定卡片显示「`--`」还是保留上次读数，而它几乎不可能从驱动里静态看出来。
