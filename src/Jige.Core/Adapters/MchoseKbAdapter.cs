namespace Jige.Core.Adapters;

internal sealed record BeiYingKbModel(
    ushort VendorId,
    ushort ProductId,
    string Name,
    string AdapterPrefix,
    string SourceLabel,
    string Source,
    bool IsSharedReceiver = false,
    bool RequireCompanionFf04 = false);

internal static class MchoseKbProtocol
{
    public const ushort VendorId = 0x41E4;
    public const ushort K87ReceiverPid = 0x2001;
    public const ushort G98ProReceiverPid = 0x2004;
    public const ushort CompxVendorId = 0x3554;
    public const ushort CompxKeyboardPid = 0xFA09;
    public const ushort SharedAppleVendorId = 0x05AC;
    public const ushort SharedAppleKeyboardPid = 0x024F;

    public const ushort ControlUsagePage = 0xFF02;
    public const ushort ControlUsage = 0x0002;
    public const byte ControlInterfaceNumber = 1;
    public const int ReportLength = 20;
    public const byte ReportId = 0x13;
    public const byte Command = 0x4A;

    public const ushort CompanionUsagePage = 0xFF04;
    public const ushort CompanionUsage = 0x0002;
    public const int CompanionFeatureLength = 8;
    public const byte CompanionFeatureReportId = 0x06;

    /// <summary>
    /// BeiYing（贝盈）/ CompX 20 字节 Report ID 0x13 无线键盘接收器目录。
    /// 来源：MCHOSE M HUB 官方网页驱动（main-DQZs6ZzX.js，列出 41E4:2001/2004、3554:FA09 与 05AC:024F 共享同一 BY 0x13 协议）、
    /// KZZI 官方网页驱动（drive.kzzi.com，确认 KZZI 2.4G 接收器使用相同 BeiYing 0x13 帧与累加校验）、
    /// HaloBattery providers/mchose_kb.py（MIT，#378/#472/#612/#636）及 halobattery-mchose-zh providers/compx.py（MIT）。
    /// </summary>
    public static IReadOnlyList<BeiYingKbModel> AllModels { get; } =
    [
        new(VendorId, K87ReceiverPid, "MCHOSE K87", "mchose-kb:", "迈从无线接收器",
            "MCHOSE M HUB / HaloBattery mchose_kb.py（MIT）"),
        new(VendorId, G98ProReceiverPid, "MCHOSE G98 Pro", "mchose-kb:", "迈从无线接收器",
            "MCHOSE M HUB / HaloBattery mchose_kb.py（MIT，#378）"),
        new(CompxVendorId, CompxKeyboardPid, "Compx 方案无线键盘", "beiying-kb:", "2.4G 无线接收器",
            "MCHOSE M HUB / KZZI drive.kzzi.com / HaloBattery（MIT，#612/#636）/ halobattery-mchose-zh（MIT）",
            IsSharedReceiver: true),
        new(SharedAppleVendorId, SharedAppleKeyboardPid, "Compx 方案无线键盘", "beiying-kb:", "2.4G 无线接收器",
            "MCHOSE M HUB（05AC:024F BY 20B 协议）/ KZZI drive.kzzi.com（BeiYing 0x13 SDK）/ HaloBattery（MIT）",
            IsSharedReceiver: true, RequireCompanionFf04: true)
    ];

    private static readonly byte[] BatteryRequestTemplate = BuildBatteryRequest();

    private static byte[] BuildBatteryRequest()
    {
        // M HUB getBattery 19 字节模板 "13 4a 01 00×16" 拼接 crcHandler16 累加校验 0x5E（共 20 字节）。
        var frame = new byte[ReportLength];
        frame[0] = ReportId;
        frame[1] = Command;
        frame[2] = 0x01;
        frame[ReportLength - 1] = Checksum(frame.AsSpan(0, ReportLength - 1));
        return frame;
    }

    public static BeiYingKbModel? Find(ushort? vid, ushort? pid)
    {
        if (vid is not ushort v || pid is not ushort p)
            return null;
        for (int i = 0; i < AllModels.Count; i++)
        {
            if (AllModels[i].VendorId == v && AllModels[i].ProductId == p)
                return AllModels[i];
        }
        return null;
    }

    /// <summary>纯只读电量查询白名单帧：13 4A 01 00×16 5E（来源：MCHOSE M HUB / HaloBattery MIT）。</summary>
    public static byte[] EncodeBattery() => [.. BatteryRequestTemplate];

    public static byte Checksum(ReadOnlySpan<byte> data)
    {
        int sum = 0;
        foreach (byte value in data)
            sum += value;
        return unchecked((byte)sum);
    }

    /// <summary>
    /// 判断枚举阶段是否需要顺带读取 HID 报告 ID，以便在打开读写句柄前精确过滤 0x13 命令集合与 0x06 伴随特征集合。
    /// </summary>
    public static bool NeedsReportIds(
        ushort? vid, ushort? pid, ushort usagePage, ushort usage, ushort inputLength, ushort outputLength, ushort featureLength)
    {
        var model = Find(vid, pid);
        if (model is null)
            return false;
        if (usagePage == ControlUsagePage && usage == ControlUsage &&
            inputLength == ReportLength && outputLength == ReportLength && featureLength == 0)
            return true;
        return model.RequireCompanionFf04 &&
            usagePage == CompanionUsagePage && usage == CompanionUsage &&
            inputLength == 0 && outputLength == 0 && featureLength == CompanionFeatureLength;
    }

    /// <summary>若已采集报告 ID 列表，则要求声明目标 ID；未采集（null）或被截断列表留待打开句柄时实测复核。</summary>
    public static bool DeclaresReportIdOrMissing(string? declaredIds, byte reportId)
    {
        if (declaredIds is null)
            return true;
        if (declaredIds.Length == 0 || declaredIds.Equals("00(raw)", StringComparison.OrdinalIgnoreCase))
            return false;
        string target = $"{reportId:X2}";
        foreach (string token in declaredIds.Split(','))
        {
            if (token.Trim().Equals(target, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return declaredIds.EndsWith(",...", StringComparison.Ordinal);
    }

    public static bool TryDecodeBattery(ReadOnlySpan<byte> frame, out int level) =>
        TryDecodeBattery(frame, out level, out _);

    public static bool TryDecodeBattery(ReadOnlySpan<byte> frame, out int level, out ChargingState charging)
    {
        level = 0;
        charging = ChargingState.Unknown;
        // 合法回包：13 4A 01 00 02 <level> <flags> 00×12 <sum(0..18)&0xFF>。
        // 校验 [2]=01、[3]=00、[4]>=02 与完整尾字节累加和，天然拒绝请求回显（[4]=00）与未就绪全零载荷。
        if (frame.Length != ReportLength || frame[0] != ReportId || frame[1] != Command ||
            frame[2] != 0x01 || frame[3] != 0x00 || frame[4] < 0x02 || frame[5] > 100)
            return false;
        if (frame.SequenceEqual(BatteryRequestTemplate) || Checksum(frame[..19]) != frame[19])
            return false;
        level = frame[5];
        charging = ParseCharging(frame[6]);
        return true;
    }

    /// <summary>
    /// 标志字节高 4 位为 chargeStatus（0=电池供电，1=充电中），低 4 位为 fullStatus（满电无线时可为 0x01，不误报充电）。
    /// 依据 MCHOSE M HUB getBatteryParser 与 HaloBattery #378 实机插拔线记录。
    /// </summary>
    public static ChargingState ParseCharging(byte flags) => ((flags >> 4) & 0x0F) switch
    {
        0 => ChargingState.NotCharging,
        1 => ChargingState.Charging,
        _ => ChargingState.Unknown
    };

    /// <summary>
    /// 判断收到的非目标帧是否为畸形电量应答（排除自身请求回显以及同通道正常的其他 0x13 通知命令如 0x0A）。
    /// </summary>
    public static bool IsMalformedBatteryReply(ReadOnlySpan<byte> frame)
    {
        if (frame.Length != ReportLength || frame[0] != ReportId)
            return true;
        if (frame.SequenceEqual(BatteryRequestTemplate))
            return false;
        return frame[1] == Command;
    }
}

internal sealed class MchoseKbAdapter(SafetyGateStore? gates = null) : IDeviceAdapter, IPresenceAdapter
{
    public PresenceProbeKind PresenceKind => PresenceProbeKind.Heartbeat;

    private static bool MatchesCommandCollection(HidInterface hid)
    {
        if (DeviceCatalog.IsDisabledPath(hid, out _) || hid.MetadataIssue != ReadIssue.None || !hid.IsExternalReceiverBus)
            return false;
        if (MchoseKbProtocol.Find(hid.VendorId, hid.ProductId) is null)
            return false;
        if (hid is not
            {
                UsagePage: MchoseKbProtocol.ControlUsagePage,
                Usage: MchoseKbProtocol.ControlUsage,
                InputLength: MchoseKbProtocol.ReportLength,
                OutputLength: MchoseKbProtocol.ReportLength,
                FeatureLength: 0,
                InterfaceNumber: MchoseKbProtocol.ControlInterfaceNumber
            })
            return false;
        return MchoseKbProtocol.DeclaresReportIdOrMissing(hid.InputReportIds, MchoseKbProtocol.ReportId) &&
            MchoseKbProtocol.DeclaresReportIdOrMissing(hid.OutputReportIds, MchoseKbProtocol.ReportId);
    }

    private static bool HasCompanionFf04(HidInterface[] siblings, HidInterface command) =>
        siblings.Any(hid =>
            hid.VendorId == command.VendorId &&
            hid.ProductId == command.ProductId &&
            hid.InterfaceNumber == MchoseKbProtocol.ControlInterfaceNumber &&
            hid.MetadataIssue == ReadIssue.None &&
            hid is
            {
                UsagePage: MchoseKbProtocol.CompanionUsagePage,
                Usage: MchoseKbProtocol.CompanionUsage,
                InputLength: 0,
                OutputLength: 0,
                FeatureLength: MchoseKbProtocol.CompanionFeatureLength
            } &&
            MchoseKbProtocol.DeclaresReportIdOrMissing(hid.FeatureReportIds, MchoseKbProtocol.CompanionFeatureReportId));

    public IEnumerable<DeviceTarget> Detect(DeviceInventory inventory)
    {
        foreach (var group in inventory.Hid.GroupBy(hid => hid.ReceiverId, StringComparer.OrdinalIgnoreCase))
        {
            var endpoints = group.ToArray();
            var matches = endpoints.Where(MatchesCommandCollection).ToArray();
            if (matches.Length != 1)
                continue;
            var endpoint = matches[0];
            var model = MchoseKbProtocol.Find(endpoint.VendorId, endpoint.ProductId)!;
            // 05AC:024F 共享接收器必须同时具备同接口 MI_01 的 FF04:0002 8 字节特征集合（Report ID 06），
            // 与真苹果有线键盘、Lofree 17B、AULA FF60 33B 等不兼容设备彻底隔离。
            if (model.RequireCompanionFf04 && !HasCompanionFf04(endpoints, endpoint))
                continue;
            if (gates?.IsBlocked(endpoint, out _) == true)
                continue;
            var tier = DeviceCatalog.VerificationFor(endpoint.VendorId, endpoint.ProductId);
            yield return new(new($"{model.AdapterPrefix}{endpoint.ReceiverId}", model.Name, DeviceKind.Keyboard,
                AdaptationSource.Catalog, tier)
            {
                SourceLabel = model.SourceLabel
            }, endpoint, "0");
        }
    }

    public async ValueTask<BatteryReading> ReadAsync(
        DeviceTarget target, IReceiverTransport transport, FrameTrace? trace, CancellationToken token)
    {
        if (target.Endpoint is not HidInterface endpoint || !MatchesCommandCollection(endpoint))
            return AdapterRegistry.Failure(target, ReadIssue.IoError, "BeiYing 20B 键盘控制集合不匹配");
        if (gates?.IsBlocked(endpoint, out var blockedReason) == true)
            return AdapterRegistry.Failure(target, ReadIssue.IoError, $"安全门已拦截：{blockedReason}");
        var model = MchoseKbProtocol.Find(endpoint.VendorId, endpoint.ProductId)!;

        using var session = transport.OpenHid(
            endpoint with { RequiredInputReportId = MchoseKbProtocol.ReportId, RequiredOutputReportId = MchoseKbProtocol.ReportId }, token);
        var request = MchoseKbProtocol.EncodeBattery();
        bool observedMalformed = false;
        var frame = await HidQuery.OutputAsync(session, session, request, MchoseKbProtocol.ReportLength,
            packet =>
            {
                if (MchoseKbProtocol.TryDecodeBattery(packet, out _, out _))
                    return true;
                if (MchoseKbProtocol.IsMalformedBatteryReply(packet))
                    observedMalformed = true;
                return false;
            }, trace, token).ConfigureAwait(false);
        if (frame is null || !MchoseKbProtocol.TryDecodeBattery(frame, out int level, out var charging))
        {
            if (observedMalformed)
            {
                if (model.IsSharedReceiver)
                    gates?.Block(endpoint, "20B 电量回复格式不符合 BeiYing 协议");
                return new(target.Device, null, false, ChargingState.Unknown, LinkState.Unknown,
                    DateTimeOffset.UtcNow, ReadIssue.InvalidResponse, "接收器返回的 20B 回复格式不符合 BeiYing 协议");
            }
            return new(target.Device, null, false, ChargingState.Unknown, LinkState.Asleep,
                DateTimeOffset.UtcNow, ReadIssue.Timeout, $"{model.SourceLabel}查询超时，键盘可能正在休眠");
        }
        return new(target.Device, level, false, charging, LinkState.Online, DateTimeOffset.UtcNow);
    }

    public async ValueTask<PresenceUpdate?> CheckPresenceAsync(
        DeviceTarget target, IReceiverTransport transport, CancellationToken token)
    {
        if (target.Endpoint is not HidInterface endpoint || !MatchesCommandCollection(endpoint) ||
            gates?.IsBlocked(endpoint, out _) == true)
            return null;
        var reading = await ReadAsync(target, transport, null, token).ConfigureAwait(false);
        return new(endpoint.ReceiverId, null, target.Device.Id, reading.Link, reading.Issue)
        {
            Battery = reading.Link == LinkState.Online ? reading : null
        };
    }
}
