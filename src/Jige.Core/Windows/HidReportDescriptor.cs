using Jige.Core.Adapters;

namespace Jige.Core.Windows;

internal static class HidReportDescriptor
{
    internal const int Success = 0x00110000; // HIDP_STATUS_SUCCESS
    internal const int UsageNotFound = unchecked((int)0xC0110004); // HIDP_STATUS_USAGE_NOT_FOUND
    // Windows WDK hidpi.h 中 HIDP_BUTTON_CAPS 与 HIDP_VALUE_CAPS 均按 4 字节对齐、固定 72 字节且无指针字段，ReportID 均位于偏移 2。
    internal const int CapStructSize = 72;
    internal const int CapReportIdOffset = 2;

    // HIDP_VALUE_CAPS 字段偏移（hidpi.h）：UsagePage 0、ReportID 2、LinkCollection 6、IsRange 12、BitSize 18、
    // ReportCount 20、LogicalMin 40、LogicalMax 44、Range.UsageMin / NotRange.Usage 56、Range.UsageMax 58。
    internal readonly record struct BatteryValueCap(
        byte ReportId, ushort UsagePage, ushort Usage, ushort LinkCollection, int BitSize, int LogicalMin, int LogicalMax);

    /// <summary>在 HidP_GetValueCaps 结果中找出标准电量字段；Battery Strength 优先于 Absolute State Of Charge。</summary>
    public static BatteryValueCap? FindBatteryCap(ReadOnlySpan<byte> capsBuffer, int count)
    {
        int available = Math.Min(count, capsBuffer.Length / CapStructSize);
        BatteryValueCap? fallback = null;
        for (int i = 0; i < available; i++)
        {
            var cap = capsBuffer.Slice(i * CapStructSize, CapStructSize);
            ushort page = Read16(cap, 0);
            bool isRange = cap[12] != 0;
            ushort first = Read16(cap, 56), last = isRange ? Read16(cap, 58) : first;
            ushort usage = page == Jige.Core.Adapters.StandardHidBattery.GenericDeviceControls
                ? Jige.Core.Adapters.StandardHidBattery.BatteryStrength
                : Jige.Core.Adapters.StandardHidBattery.AbsoluteStateOfCharge;
            if (!Jige.Core.Adapters.StandardHidBattery.IsBatteryUsage(page, usage) || usage < first || usage > last)
                continue;
            int bitSize = Read16(cap, 18);
            int reportCount = Read16(cap, 20);
            int min = BitConverter.ToInt32(cap[40..44]);
            int max = BitConverter.ToInt32(cap[44..48]);
            // Windows 对 1 字节编码的 255 等逻辑最大值会按有符号数还原成 -1，按字段位宽恢复为无符号值。
            if (max <= min && min >= 0 && bitSize is > 0 and < 32)
                max = (int)((uint)max & ((1u << bitSize) - 1));
            if (bitSize is < 1 or > 32 || reportCount != 1 || min < 0 || max <= min)
                continue;
            var found = new BatteryValueCap(cap[2], page, usage, Read16(cap, 6), bitSize, min, max);
            if (page == Jige.Core.Adapters.StandardHidBattery.GenericDeviceControls)
                return found;
            fallback ??= found;
        }
        return fallback;

        static ushort Read16(ReadOnlySpan<byte> span, int offset) => (ushort)(span[offset] | span[offset + 1] << 8);
    }

    /// <summary>
    /// 对比同一报告分别写入全 0 与全 1 的本机缓冲区（HidP_SetUsageValue，不访问设备），得到字段的起始位。
    /// 变化位必须连续且数量等于位宽，否则视为无法定位。
    /// </summary>
    public static int? LocateField(ReadOnlySpan<byte> zero, ReadOnlySpan<byte> ones, int bitSize)
    {
        if (zero.Length != ones.Length || bitSize < 1)
            return null;
        int first = -1, changed = 0, lastBit = -1;
        for (int bit = 0; bit < zero.Length * 8; bit++)
        {
            int mask = 1 << (bit & 7);
            if ((zero[bit >> 3] & mask) == (ones[bit >> 3] & mask))
                continue;
            if (first < 0)
                first = bit;
            else if (bit != lastBit + 1)
                return null;
            lastBit = bit;
            changed++;
        }
        return first >= 0 && changed == bitSize ? first : null;
    }

    public static void CollectReportIds(ReadOnlySpan<byte> capsBuffer, int count, Span<bool> seen)
    {
        int available = Math.Min(count, capsBuffer.Length / CapStructSize);
        for (int i = 0; i < available; i++)
            seen[capsBuffer[i * CapStructSize + CapReportIdOffset]] = true;
    }

    public static byte[] ToSortedIds(ReadOnlySpan<bool> seen)
    {
        int total = 0;
        for (int id = 0; id < seen.Length; id++)
        {
            if (seen[id])
                total++;
        }
        if (total == 0)
            return [];
        var result = new byte[total];
        int index = 0;
        for (int id = 0; id < seen.Length; id++)
        {
            if (seen[id])
                result[index++] = (byte)id;
        }
        return result;
    }

    public static string? FormatIds(int status, ReadOnlySpan<byte> declaredIds)
    {
        if (status != Success)
            return null; // 摘要未知，打开接口时仍须严格校验实际需要的编号。
        if (declaredIds.Length == 0)
            return "00(raw)";
        Span<bool> seen = stackalloc bool[256];
        foreach (byte id in declaredIds)
            seen[id] = true;
        List<string> ids = [];
        for (int id = 0; id <= byte.MaxValue; id++)
        {
            if (seen[id])
                ids.Add($"{id:X2}");
        }
        return string.Join(',', ids);
    }

    public static bool IsDeclared(int type, byte id, int status, ReadOnlySpan<byte> declaredIds)
    {
        if (status != Success)
            throw new TransportException(ReadIssue.IoError,
                $"校验 HID 报告 ID {id:X2} 失败（类型 {type}，0x{status:X8}）", nativeCode: status);
        // 雷蛇等设备的原始无编号报告有长度，但描述符没有 button/value caps，此时仅放行 0x00。
        if (declaredIds.Length == 0)
            return id == 0;
        return declaredIds.Contains(id);
    }

    public static void Require(int type, byte id, string? enumeratedIds, int status, ReadOnlySpan<byte> declaredIds)
    {
        if (IsDeclared(type, id, status, declaredIds))
            return;
        if (id == 0 && enumeratedIds == "00(raw)" ||
            enumeratedIds?.Split(',').Contains($"{id:X2}", StringComparer.OrdinalIgnoreCase) == true)
            throw new TransportException(ReadIssue.Disconnected, "枚举时声明的 HID 报告编号已变更，请重新枚举");
        throw new TransportException(ReadIssue.IoError, $"HID 描述符未声明报告 ID {id:X2}（类型 {type}）",
            nativeCode: TransportException.ReportIdNotFound);
    }
}
