namespace Jige.Core;

/// <summary>一次 BLE 电量服务（0x180F / 0x2A19）读取的结果；地址只在内存中用于匹配，不写入诊断。</summary>
public sealed record BleBatteryProbe(ulong Address, int? Percentage, string Status);

/// <summary>
/// bluetoothleapis.h 结构体的固定排布（x86 / x64 相同，4 字节对齐）与纯解析逻辑：
/// BTH_LE_UUID 20 字节（IsShortUuid @0，ShortUuid / LongUuid @4）；BTH_LE_GATT_SERVICE 24 字节；
/// BTH_LE_GATT_CHARACTERISTIC 36 字节（ServiceHandle @0、UUID @4、IsReadable @29）；
/// BTH_LE_GATT_CHARACTERISTIC_VALUE 为 DataSize @0、Data @4。
/// </summary>
public static class BleGattLayout
{
    public const int ServiceSize = 24;
    public const int CharacteristicSize = 36;
    public const int ValueHeaderSize = 4;
    public const ushort BatteryService = 0x180F;
    public const ushort BatteryLevel = 0x2A19;
    private const int CharacteristicUuidOffset = 4;
    private const int IsReadableOffset = 29;
    // 蓝牙基准 UUID 0000xxxx-0000-1000-8000-00805F9B34FB 在 GUID 内存排布中 Data1 之后的 12 字节：
    // Data2 = 0000（小端）、Data3 = 1000（小端 00 10）、Data4 = 80 00 00 80 5F 9B 34 FB。
    private static readonly byte[] BaseUuidTail = [0x00, 0x00, 0x00, 0x10, 0x80, 0x00, 0x00, 0x80, 0x5F, 0x9B, 0x34, 0xFB];

    /// <summary>短 UUID 或基于蓝牙基准 UUID 的长 UUID 都按 16 位值比较。</summary>
    public static bool IsUuid(ReadOnlySpan<byte> uuid, ushort expected)
    {
        if (uuid.Length < 20)
            return false;
        bool shortUuid = uuid[0] != 0;
        if ((ushort)(uuid[4] | uuid[5] << 8) != expected)
            return false;
        return shortUuid || uuid[6] == 0 && uuid[7] == 0 && uuid.Slice(8, 12).SequenceEqual(BaseUuidTail);
    }

    public static int FindService(ReadOnlySpan<byte> services, int count, ushort expected)
    {
        for (int i = 0; i < count && (i + 1) * ServiceSize <= services.Length; i++)
        {
            if (IsUuid(services.Slice(i * ServiceSize, 20), expected))
                return i;
        }
        return -1;
    }

    /// <summary>返回第一个可读的电量特征序号；有多个电量特征（例如左右耳机）时只取第一个。</summary>
    public static int FindReadableCharacteristic(ReadOnlySpan<byte> characteristics, int count, ushort expected)
    {
        for (int i = 0; i < count && (i + 1) * CharacteristicSize <= characteristics.Length; i++)
        {
            var item = characteristics.Slice(i * CharacteristicSize, CharacteristicSize);
            if (IsUuid(item.Slice(CharacteristicUuidOffset, 20), expected) && item[IsReadableOffset] != 0)
                return i;
        }
        return -1;
    }

    /// <summary>Battery Level 为单字节 0–100，其他长度或越界值拒绝。</summary>
    public static int? ParseBatteryLevel(ReadOnlySpan<byte> value, out string status)
    {
        if (value.Length < ValueHeaderSize)
        {
            status = "特征值缓冲区过短";
            return null;
        }
        uint size = BitConverter.ToUInt32(value[..4]);
        if (size != 1 || value.Length < ValueHeaderSize + 1)
        {
            status = $"特征值长度 {size} 不是 1 字节";
            return null;
        }
        byte level = value[ValueHeaderSize];
        if (level > 100)
        {
            status = $"设备回复 {level}，超出 0–100";
            return null;
        }
        status = "已读取";
        return level;
    }
}

/// <summary>
/// BLE 电量服务的读取节奏与缓存。只对 Windows 显示「已连接」的设备读取，每台设备至少间隔 10 分钟，
/// 30 分钟内的读数优先于 Windows 电量属性；读取失败同样按间隔退避，不重试刷屏。
/// </summary>
public sealed class BleBatteryCache
{
    internal static readonly long ReadIntervalMs = (long)TimeSpan.FromMinutes(10).TotalMilliseconds;
    internal static readonly long FreshMs = (long)TimeSpan.FromMinutes(30).TotalMilliseconds;
    private readonly Dictionary<ulong, (long AttemptMs, int? Value, long ValueMs)> entries = [];
    private readonly Lock gate = new();

    public IReadOnlySet<ulong> Due(IReadOnlyList<BluetoothDevice> devices, long nowMs)
    {
        lock (gate)
        {
            var due = new HashSet<ulong>();
            foreach (var device in devices)
            {
                if (device.Connected != true || device.Address is not ulong address)
                    continue;
                if (!entries.TryGetValue(address, out var entry) || nowMs - entry.AttemptMs >= ReadIntervalMs)
                    due.Add(address);
            }
            return due;
        }
    }

    public void Record(IReadOnlySet<ulong> attempted, IReadOnlyList<BleBatteryProbe> probes, long nowMs)
    {
        lock (gate)
        {
            foreach (ulong address in attempted)
            {
                var previous = entries.TryGetValue(address, out var entry) ? entry : (0, null, 0);
                var probe = probes.FirstOrDefault(item => item.Address == address && item.Percentage is not null);
                entries[address] = probe is { Percentage: int value }
                    ? (nowMs, value, nowMs)
                    : (nowMs, previous.Value, previous.ValueMs);
            }
        }
    }

    /// <summary>用新鲜的 BLE 读数覆盖 Windows 属性值；已断开的设备保持原样。</summary>
    public IReadOnlyList<BluetoothDevice> Apply(IReadOnlyList<BluetoothDevice> devices, long nowMs)
    {
        lock (gate)
        {
            return devices.Select(device =>
                device.Connected != false && device.Address is ulong address &&
                entries.TryGetValue(address, out var entry) && entry.Value is int value && nowMs - entry.ValueMs <= FreshMs
                    ? device with { Percentage = value, FromGatt = true }
                    : device).ToArray();
        }
    }

    /// <summary>用户主动刷新或拓扑变化时允许立即重读，保留已有读数。</summary>
    public void ResetAttempts()
    {
        lock (gate)
        {
            foreach (var address in entries.Keys.ToArray())
                entries[address] = entries[address] with { AttemptMs = long.MinValue / 2 };
        }
    }
}
