# 蓝牙设备适配路线

更新：2026-12-15（当前开发版 `0.2.32` / 最新稳定版 `v0.2.31`）。

本文是蓝牙方向的调研与排期依据，只记录现状、缺口、证据要求和顺序。所有新路线都必须遵守 [CONTRIBUTING.md](../CONTRIBUTING.md) 的只读、出处与验证分级红线。

## 一、现状（0.2.4 起已交付）

| 路线 | 做法 | 覆盖范围 | 验证状态 |
|---|---|---|---|
| Windows 蓝牙电量属性 | SetupAPI 读 `{104EA319-6EE2-4701-BD47-8DDBF425BBE5}, 2`（单字节 0–100），枚举 `BTHENUM` / `BTHLE` 节点，按容器与蓝牙地址合并。不打开设备、不发包。见 [WindowsBluetoothDiscovery.cs](../src/Jige.Core/Windows/WindowsBluetoothDiscovery.cs) | 任何品牌，前提是 Windows「设置 → 蓝牙和设备」里能看到电量 | 仅按资料 |
| 罗技蓝牙 HID++ | 读 `FF43:0202` 长集合，与 Windows 属性在 [BluetoothBattery.cs](../src/Jige.Core/BluetoothBattery.cs) 合并为一条 | 罗技蓝牙鼠标、键盘 | 仅按资料（MX Anywhere 3S / MX Keys 回放为合成数据） |

设备类型只识别 `Input.Mouse`、`Input.Keyboard`、`Audio.Headphones`、`Communication.Headset*`，其余（例如音箱）归为「其他」，仍会显示，只是使用通用图标。

## 二、缺口与评估

### 缺口 1：Windows 没给电量的 BLE 设备 → 直读标准电量服务

- **做法**：设备公开 Battery Service `0x180F` / Battery Level `0x2A19` 时读取单字节 0–100。优先读系统缓存值，支持通知的设备订阅 `ValueChanged`，避免主动轮询。
- **只读风险**：低。只读标准特征，不写任何特征。主要副作用是非缓存读取可能唤醒设备或建立连接，需要限频，且游戏中不主动读。
- **实现约束**：WinRT GATT 在 NativeAOT 下需要评估 CsWinRT 的体积和裁剪影响；备选是 Win32 `BluetoothGATTGetCharacteristicValue`（`BluetoothApis.dll`）。两者都要先在实机上做最小原型。
- **价值**：中。Windows 已经会把很多 BLE 设备的 BAS 电量同步进上面的属性，所以这条只补「同步缺失或不更新」的那部分。
- 出处：[Bluetooth SIG Battery Service](https://www.bluetooth.com/specifications/specs/battery-service/)、[微软 GATT 客户端](https://learn.microsoft.com/en-us/windows/uwp/devices-sensors/gatt-client)、[codex-report.md](codex-report.md) 第 59 行。

### 缺口 2：经典蓝牙 HID 设备的标准电量字段

- **做法**：HID 描述符声明了 Generic Device Controls `0x06:0x20`（Battery Strength）或 Battery System `0x85:0x65` 时，读对应输入 / Feature 报告。跳过 UPS 与电源类集合（`0x84` / `0x85` 电源集合）。
- **只读风险**：低。只读设备已声明的标准字段，不发私有命令。
- **价值**：中低。仅对 HID 设备有效（鼠标、键盘、手柄），对音箱、耳机无效。
- 出处：[similar-projects.md](similar-projects.md) 第 23 行（BatteryHub 为 GPL，只参考公开协议事实，独立实现）。

### 缺口 3：各品牌私有协议的蓝牙模式

- 例如雷蛇（`1532:0095` 目前有意交给 Windows 属性）、索尼 INZONE、渴创、国产三模鼠标。
- **只读风险**：中到高，每个品牌都要单独核实命令是否只读。
- **成本**：最高，必须逐个设备抓包取证，不能按 2.4G 协议推测蓝牙协议。
- **价值**：低。几格的核心用户在游戏时走 2.4G 接收器，蓝牙多用于办公设备。

## 三、第一台实机目标：JBL Grip

用户手头有一台 JBL Grip（便携蓝牙音箱），目前几格读不到或读不准。

它不是 HID 设备，所以**缺口 2 不适用**。可能的路线只有两条，需要实机证据来决定：

| 情况 | 结论 | 需要做的 |
|---|---|---|
| Windows「蓝牙和设备」里能看到 Grip 的电量 | 现有属性路线就应该能读到。几格不显示则是现有代码的缺陷（节点挑选、合并或类型识别） | 修现有路线；可顺带增加「音箱」类型与图标 |
| Windows 看不到电量，但设备公开 `0x180F` | 走缺口 1 | 做 BLE 直读原型 |
| Windows 看不到电量，设备也没有 `0x180F`（只有 JBL 私有服务） | 属于缺口 3，需要抓 JBL Portable App 的通信 | 暂缓，登记待抓包 |

经典蓝牙音频设备向 Windows 上报电量通常依赖 HFP（免提）通道。Grip 是否支持 HFP、是否公开 `0x180F`，目前**均未核实**。

### 需要的证据（在 Windows 上，Grip 已连接）

1. 「设置 → 蓝牙和设备」里 Grip 是否显示电量百分比。
2. 几格「管理设备 → 导出诊断信息」中 `蓝牙电量来源|B…` 相关行。
3. 只读 PowerShell 查询（不修改任何设置）：

   ```powershell
   Get-PnpDevice -PresentOnly | Where-Object FriendlyName -like '*JBL*' | ForEach-Object {
     $battery = Get-PnpDeviceProperty -InstanceId $_.InstanceId -KeyName '{104EA319-6EE2-4701-BD47-8DDBF425BBE5} 2' -ErrorAction SilentlyContinue
     $category = Get-PnpDeviceProperty -InstanceId $_.InstanceId -KeyName 'DEVPKEY_DeviceDisplay_Category' -ErrorAction SilentlyContinue
     [pscustomobject]@{ Name = $_.FriendlyName; Id = $_.InstanceId; Battery = $battery.Data; Category = ($category.Data -join ',') }
   } | Format-List
   ```

   `Id` 里出现 `{0000180F-…}` 说明设备公开了标准电量服务。

## 四、建议顺序

1. **先验证现有路线**（成本最低）：在公司电脑上用 MX Anywhere 3S 导出诊断，确认罗技蓝牙 HID++ 与 Windows 属性能否在实机读数；同时用 JBL Grip 收集上面三项证据。
   - 2026-12-15 公司电脑（Windows 10 19045，几格 0.2.30）诊断：MX Anywhere 3S 与 MX Keys S 均经 Logi Bolt 接收器 `046D:C548` 连接，HID++ 4.5 经 `1004` Unified Battery 读到 60% / 85%，槽位 3–6 回 HID++ 1.0 错误 `09`（空槽）。报告中没有任何 `蓝牙电量来源|B…` 行，说明这次走的是 2.4G，**蓝牙路线仍未实机验证**。下一步需把 MX Anywhere 3S 切到蓝牙通道（Easy-Switch）配对同一台电脑后重新导出。
2. **按 Grip 结果分支**：属于现有路线缺陷就直接修；需要 BLE 直读就做缺口 1 原型。
3. **缺口 1 与缺口 2 合并为一个版本**：两者都只读标准字段，可共用「标准电量来源」的合并与诊断输出。
4. **缺口 3 按设备、按证据推进**，进入 [backlog.md](backlog.md) 待抓包表格，不主动排期。

## 五、验收标准

- 新路线不得写入任何特征或报告；非缓存 BLE 读取有频率上限，游戏中不主动读。
- 同一台设备无论走几条路线，主面板只显示一条，诊断中能看出最终来源。
- 附离线回放 / 模拟测试，零警告构建与全部测试通过。
- 只有在 Windows 实机上实际看到读数，才能把对应设备标为「已实机验证」。
