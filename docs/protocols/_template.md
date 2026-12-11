# <品牌> <型号>

> 复制本页为 `<品牌>-<型号>.md` 后逐项填写。留空的项写在「待确认」里，不要猜——猜出来的偏移量会在真机上以「无应答」的形式失败，而那时最可能被当成协议不对。

## 设备

| 项 | 值 |
|---|---|
| VID:PID | `0x0000:0x0000` |
| 品牌 | |
| 型号 / 产品名 | |
| 类型 | 鼠标 / 键盘 / 耳机 / 手柄 |
| HID 集合 | usage page `0xFF00` / usage `0x02` |
| report 长度 | in / out / feature |
| 承载电量的集合 | 厂商自定义集合（不是标准键盘/鼠标集合） |

`--dump-hid` 的原始行贴在这里，方便核对：

```
```

## 查询

发（SET_REPORT，report id `0x00`，长度 `00`）：

```
```

收（GET_REPORT）：

```
```

各字节的含义（不确定的留 `?`，别编）：

| 偏移 | 含义 |
|---|---|
| 0 | report id |
| 1 | |
| | |

## 百分比

- 偏移：`reply[?]`
- 取值：`0`–`100` 直接可用 / 需要 `× ?` / 需要查表
- 充电时的表现：不变 / 变成 `0x??` 之类的哨兵值
- 有线模式：另一条 PID，还是同一个集合

## 校验与序列号

- 算法：前面 `?` 字节求和取低 8 位 / 异或 / 和校验常数 `0x??`
- 校验字段位置：`request[?]`
- 序列号：`request[?]`，回复是否原样带回

## 休眠行为

| 状态 | 实际表现 |
|---|---|
| 在线 | |
| 静置 30 秒后查询 | 照常应答 / 超时 / 返回全 `0xFF` |
| 从未上报过电量的休眠设备 | |

对应到 `DeviceReading`：`Sleeping` 置位吗？`Percent` 保留上次读数还是置 `null`？

## 逆向依据

只写能查证的东西：哪个 exe、哪个函数、哪条指令。

- 官方工具：`XxxAgent.exe`，版本 x.x.x
- 函数地址：`0x...`（Ghidra 里搜 `HidD_SetFeature` / `HidD_GetFeature` 的调用点，向上追缓冲区构造）
- 驱动包：`XxxInstall.exe` → 7-Zip 解开 → `XxxHid.sys`，其中的 INF 给出 VID/PID 与 HID 集合
- 抓包文件：`<品牌>-<型号>.pcapng`（不入库）

## 已知限制

- 同品牌其他型号会不会被误识别成这一台？
- 是否与别的品牌共用 VID:PID（参考迈丛 / 狼蛛共用 `3554:FA09`）？
- 是否共用接收器、需要按报告 ID 分通道？

## 适配器骨架

照这个写 `src/Providers/XxxProvider.cs`，再到 `src/Core/DeviceManager.cs` 注册一行。界面不用改。

```csharp
public class XxxProvider : IDeviceProvider
{
    private byte _sequence;
    public string Name { get { return "Xxx"; } }

    public List<DeviceInfo> Discover(List<HidDeviceInfo> catalog)
    {
        List<DeviceInfo> found = new List<DeviceInfo>();
        foreach (HidDeviceInfo h in catalog)
        {
            // 匹配条件只放「必须同时成立」的几条：
            // 多了会漏掉固件小改的版本，少了会抢走别家的设备。
            if (h.VendorId != 0x0000 || h.ProductId != 0x0000) continue;
            if (h.UsagePage != 0xFF00 || h.Usage != 2) continue;

            DeviceInfo d = new DeviceInfo();
            d.Id = "xxx-" + h.Path;
            d.Brand = "Xxx";
            d.Model = "Model";
            d.Name = "品牌 型号";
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
        r.Level = BatteryLevel.Unknown;
        try
        {
            using (HidSession s = new HidSession(d.HidPath, 8, 0))
            {
                byte sequence = _sequence++;
                byte[] query = new byte[...];   // 长度用 FeatureReportLength
                // ... 填帧

                if (!HidNative.HidD_SetFeature(s.Handle, query, query.Length))
                    throw new InvalidOperationException("电量查询发送失败");

                Thread.Sleep(100);              // 各型号的实际延迟不同，先按 100ms

                byte[] reply = new byte[...];
                if (!HidNative.HidD_GetFeature(s.Handle, reply, reply.Length))
                    throw new InvalidOperationException("未收到电量回复");

                r.Raw = BitConverter.ToString(reply, 0, 16);   // 留给 --test 核对
                r.Percent = reply[?];
                r.Level = BatteryMath.FromPercent(reply[?]);
                r.Online = true;
            }
        }
        catch (Exception ex)
        {
            r.Error = ex.Message;
        }
        return r;
    }
}
```

两条约定，现有适配器都遵守：

- `r.Raw` 一定要填。`--test` 靠它核对抓包结果，省掉这一行，以后就没法验证「读到的到底是不是这一帧」。
- 失败时只设 `r.Error`，不要抛出去。一台设备超时不该让整块面板停住刷新。
