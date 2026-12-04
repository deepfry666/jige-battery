using Jige.Core.Adapters;

namespace Jige.Core.Windows;

internal static class HidReportDescriptor
{
    internal const int Success = 0x00110000; // HIDP_STATUS_SUCCESS
    internal const int UsageNotFound = unchecked((int)0xC0110004); // HIDP_STATUS_USAGE_NOT_FOUND
    // Windows WDK hidpi.h 中 HIDP_BUTTON_CAPS 与 HIDP_VALUE_CAPS 均按 4 字节对齐、固定 72 字节且无指针字段，ReportID 均位于偏移 2。
    internal const int CapStructSize = 72;
    internal const int CapReportIdOffset = 2;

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
