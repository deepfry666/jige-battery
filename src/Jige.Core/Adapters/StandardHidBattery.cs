namespace Jige.Core.Adapters;

public enum StandardBatteryReport { Input, Feature }

/// <summary>
/// 蓝牙 HID 描述符里声明的标准电量字段（Generic Device Controls 0x06:0x20 Battery Strength，
/// 或 Battery System 0x85:0x65 Absolute State Of Charge）。位置在枚举时由 Windows 本机解析描述符得到，不访问设备。
/// </summary>
public sealed record StandardHidBatteryField(
    StandardBatteryReport Report, byte ReportId, ushort ReportLength, int BitOffset, int BitSize,
    int LogicalMin, int LogicalMax, ushort UsagePage, ushort Usage)
{
    public string UsageText => FormattableString.Invariant($"{UsagePage:X2}:{Usage:X2}");
}

/// <summary>标准电量字段的纯解析逻辑，与 Windows 无关，便于离线回放。</summary>
public static class StandardHidBattery
{
    internal const ushort GenericDeviceControls = 0x06;
    internal const ushort BatteryStrength = 0x20;
    internal const ushort BatterySystem = 0x85;
    internal const ushort AbsoluteStateOfCharge = 0x65;
    internal const ushort AppleVendorId = 0x05AC;

    /// <summary>电源设备（UPS / 电源，0x84 / 0x85）和数位板（0x0D）的顶层集合不走这条路线。</summary>
    public static bool IsExcludedTopLevel(ushort? usagePage) =>
        usagePage is null or >= 0xFF00 or 0x84 or 0x85 or 0x0D;

    public static bool IsBatteryUsage(ushort usagePage, ushort usage) =>
        usagePage == GenericDeviceControls && usage == BatteryStrength ||
        usagePage == BatterySystem && usage == AbsoluteStateOfCharge;

    /// <summary>按小端位序取出字段原始值。</summary>
    public static bool TryExtract(ReadOnlySpan<byte> report, int bitOffset, int bitSize, out uint raw)
    {
        raw = 0;
        if (bitOffset < 0 || bitSize is < 1 or > 32 || (long)bitOffset + bitSize > (long)report.Length * 8)
            return false;
        for (int i = 0; i < bitSize; i++)
        {
            int bit = bitOffset + i;
            if ((report[bit >> 3] & (1 << (bit & 7))) != 0)
                raw |= 1u << i;
        }
        return true;
    }

    /// <summary>
    /// 原始值按逻辑范围换算为百分比。原始值等于逻辑最小值时多数设备表示「字段已声明但未填充」，按暂无数据处理，
    /// 不显示 0%；越界值拒绝。苹果蓝牙键鼠声明 0–255 却直接上报百分比，按百分比处理。
    /// </summary>
    public static int? ToPercentage(StandardHidBatteryField field, uint raw, ushort? vendorId, out string? problem)
    {
        problem = null;
        long min = field.LogicalMin, max = field.LogicalMax;
        if (vendorId == AppleVendorId && raw <= 100)
            (min, max) = (0, 100);
        if (max <= min)
        {
            problem = "描述符逻辑范围无效";
            return null;
        }
        if (raw < min || raw > max)
        {
            problem = FormattableString.Invariant($"原始值 {raw} 超出逻辑范围 {min}–{max}");
            return null;
        }
        if (raw == min)
        {
            problem = "设备回复了最小值，按暂无电量数据处理";
            return null;
        }
        return (int)Math.Round((raw - min) * 100.0 / (max - min), MidpointRounding.AwayFromZero);
    }

    internal static DeviceKind KindFromTopLevel(ushort? usagePage, ushort? usage) => (usagePage, usage) switch
    {
        (0x01, 0x02) => DeviceKind.Mouse,
        (0x01, 0x06) or (0x01, 0x07) => DeviceKind.Keyboard,
        _ => DeviceKind.Other
    };

    internal static string Summary(StandardHidBatteryField field, uint? raw) => FormattableString.Invariant(
        $"标准 HID 电量字段 {field.UsageText}（{(field.Report == StandardBatteryReport.Feature ? "Feature" : "Input")} 报告 ID {field.ReportId:X2}，范围 {field.LogicalMin}–{field.LogicalMax}）；原始值 {(raw is uint value ? value.ToString(System.Globalization.CultureInfo.InvariantCulture) : "—")}");
}

/// <summary>
/// 通用蓝牙 HID 标准电量字段。只发 GET_REPORT（读 Feature / Input 报告），以零访问句柄打开，不发送任何私有命令或写报告。
/// </summary>
internal sealed class StandardHidBatteryAdapter : IDeviceAdapter
{
    internal const string SourceLabel = "蓝牙标准电量";
    internal static readonly long FailureBackoffMs = (long)TimeSpan.FromMinutes(5).TotalMilliseconds;
    private readonly Dictionary<string, long> backoffUntil = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<long> ticks;

    public StandardHidBatteryAdapter() : this(() => Environment.TickCount64) { }

    internal StandardHidBatteryAdapter(Func<long> ticks) => this.ticks = ticks;

    /// <summary>用户主动刷新或拓扑变化时清除失败退避。</summary>
    public void ResetBackoff()
    {
        lock (backoffUntil)
            backoffUntil.Clear();
    }

    public IEnumerable<DeviceTarget> Detect(DeviceInventory inventory)
    {
        var excludedContainers = inventory.Hid
            .Where(hid => hid.UsagePage == 0x0D || IsLogitechHidpp(hid))
            .Select(hid => hid.ReceiverId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return inventory.Hid
            .Where(IsCandidate)
            .Where(hid => !excludedContainers.Contains(hid.ReceiverId))
            .GroupBy(hid => hid.ReceiverId, StringComparer.OrdinalIgnoreCase)
            .Select(group => group
                .OrderByDescending(hid => hid.StandardBattery!.Report == StandardBatteryReport.Feature)
                .ThenByDescending(hid => StandardHidBattery.KindFromTopLevel(hid.UsagePage, hid.Usage) != DeviceKind.Other)
                .ThenBy(hid => hid.Path, StringComparer.OrdinalIgnoreCase)
                .First())
            .Select(CreateTarget);

        // 罗技蓝牙设备已有 HID++ 实时电量与充电状态，不重复读标准字段。
        static bool IsLogitechHidpp(HidInterface hid) => hid.VendorId == 0x046D && hid is { UsagePage: 0xFF43, Usage: 0x0202 };
    }

    internal static bool IsCandidate(HidInterface hid) =>
        hid.StandardBattery is not null && (hid.Bus == HidBus.Bluetooth || hid.BluetoothHid) &&
        !StandardHidBattery.IsExcludedTopLevel(hid.UsagePage);

    private static DeviceTarget CreateTarget(HidInterface hid)
    {
        var field = hid.StandardBattery!;
        var endpoint = field.Report == StandardBatteryReport.Feature
            ? hid with { FeatureOnly = true, RequiredFeatureReportId = field.ReportId }
            : hid with { FeatureOnly = true, RequiredInputReportId = field.ReportId };
        var device = new DeviceIdentity(BluetoothBattery.DeviceId(hid.ReceiverId, hid.BluetoothAddress),
            string.IsNullOrWhiteSpace(hid.Product) ? "蓝牙设备" : hid.Product!,
            StandardHidBattery.KindFromTopLevel(hid.UsagePage, hid.Usage), AdaptationSource.Generic,
            Connection: DeviceConnection.Bluetooth)
        {
            BluetoothContainerKey = BluetoothBattery.DeviceId(hid.ReceiverId, null),
            SourceLabel = SourceLabel
        };
        return new(device, endpoint, "");
    }

    public async ValueTask<BatteryReading> ReadAsync(
        DeviceTarget target, IReceiverTransport transport, FrameTrace? trace, CancellationToken token)
    {
        if (target.Endpoint is not HidInterface hid || hid.StandardBattery is not { } field)
            return AdapterRegistry.Failure(target, ReadIssue.IoError, "未匹配蓝牙标准电量字段");

        // 蓝牙设备关机后集合可能仍在，GET_REPORT 会一直等到超时。失败后 5 分钟内不再打开句柄，改用 Windows 属性。
        lock (backoffUntil)
        {
            if (backoffUntil.TryGetValue(hid.Path, out long until) && ticks() < until)
                return new(target.Device, null, false, ChargingState.Unknown, LinkState.Asleep, DateTimeOffset.UtcNow,
                    ReadIssue.Timeout, "上次读取失败，暂缓重试")
                {
                    BluetoothContainer = hid.ReceiverId,
                    BluetoothAddress = hid.BluetoothAddress
                };
        }
        var buffer = new byte[field.ReportLength];
        bool replied = false;
        try
        {
            using var session = transport.OpenHid(hid, token);
            buffer[0] = field.ReportId;
            if (field.Report == StandardBatteryReport.Feature)
                await session.ReadFeatureAsync(buffer, token).ConfigureAwait(false);
            else
                await session.ReadInputReportAsync(buffer, token).ConfigureAwait(false);
            replied = true;
        }
        finally
        {
            lock (backoffUntil)
            {
                if (replied)
                    backoffUntil.Remove(hid.Path);
                else
                    backoffUntil[hid.Path] = ticks() + FailureBackoffMs;
            }
        }
        trace?.Invoke(FrameDirection.Received, buffer);

        if (field.ReportId != 0 && buffer[0] != field.ReportId ||
            !StandardHidBattery.TryExtract(buffer, field.BitOffset, field.BitSize, out uint raw))
            return Reading(null, LinkState.Unknown, ReadIssue.InvalidResponse, "标准电量报告格式不符", null);

        int? percentage = StandardHidBattery.ToPercentage(field, raw, hid.VendorId, out string? problem);
        return Reading(percentage, percentage is null ? LinkState.Asleep : LinkState.Online, ReadIssue.None, problem, raw);

        BatteryReading Reading(int? level, LinkState link, ReadIssue issue, string? detail, uint? value) =>
            new(target.Device, level, false, ChargingState.Unknown, link, DateTimeOffset.UtcNow, issue, detail)
            {
                BluetoothContainer = hid.ReceiverId,
                BluetoothAddress = hid.BluetoothAddress,
                ProtocolSummary = StandardHidBattery.Summary(field, value)
            };
    }
}
