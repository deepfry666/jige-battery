using System.Globalization;
using Microsoft.Win32.SafeHandles;

namespace Jige.Core.Windows;

public static partial class WindowsDeviceDiscovery
{
    // Windows 把每个 GATT 服务注册为以服务 UUID 为类 GUID 的设备接口（BTHLEDevice\{0000180F-...}）。
    private static readonly Guid BleBatteryServiceInterface = new("0000180F-0000-1000-8000-00805F9B34FB");
    private const uint GattFlagNone = 0x0;
    private const uint GattForceReadFromDevice = 0x4;
    private const int MoreData = unchecked((int)0x800700EA); // HRESULT_FROM_WIN32(ERROR_MORE_DATA)

    /// <summary>
    /// 读取指定蓝牙地址的 BLE 电量服务（0x180F / 0x2A19）。只读服务表、特征表和特征值，不写特征、不订阅通知。
    /// 调用方只传入 Windows 显示为已连接的设备，避免为已关机设备发起连接；单台设备读取最长 8 秒。
    /// </summary>
    public static async Task<IReadOnlyList<BleBatteryProbe>> ReadBleBatteryAsync(
        IReadOnlySet<ulong> addresses, CancellationToken cancellationToken)
    {
        if (addresses.Count == 0)
            return [];
        var services = await OperationDeadline.RunAsync(
            token => Task.FromResult(FindBleBatteryServices(addresses, token)), TimeSpan.FromSeconds(5), cancellationToken)
            .ConfigureAwait(false);
        List<BleBatteryProbe> probes = [];
        foreach (var (address, path) in services)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (probes.Any(item => item.Address == address && item.Percentage is not null))
                continue;
            try
            {
                probes.Add(await OperationDeadline.RunAsync(
                    _ => Task.FromResult(ReadBleBattery(address, path)), TimeSpan.FromSeconds(8), cancellationToken)
                    .ConfigureAwait(false));
            }
            catch (TimeoutException)
            {
                probes.Add(new(address, null, "读取超时"));
            }
        }
        foreach (ulong address in addresses)
        {
            if (!probes.Any(item => item.Address == address))
                probes.Add(new(address, null, "设备未公开电量服务"));
        }
        return probes;
    }

    private static List<(ulong Address, string Path)> FindBleBatteryServices(IReadOnlySet<ulong> addresses, CancellationToken token)
    {
        List<(ulong, string)> found = [];
        List<string> warnings = [];
        ScanInterfaces(BleBatteryServiceInterface, (_, node, path) =>
        {
            if (FindBluetoothAddress(node.DevInst) is ulong address && addresses.Contains(address))
                found.Add((address, path));
        }, warnings, token);
        return found;
    }

    private static unsafe BleBatteryProbe ReadBleBattery(ulong address, string path)
    {
        using var handle = OpenGattService(path);
        if (handle is null)
            return new(address, null, "无法打开电量服务");

        // 服务表与特征表使用 Windows 缓存；只有特征值强制向已连接的设备读取。
        int status = Native.GattGetServices(handle, 0, null, out ushort serviceCount, GattFlagNone);
        if (status != MoreData || serviceCount == 0)
            return new(address, null, Hresult("读取服务表", status));
        var services = new byte[serviceCount * BleGattLayout.ServiceSize];
        fixed (byte* buffer = services)
            status = Native.GattGetServices(handle, serviceCount, buffer, out serviceCount, GattFlagNone);
        int serviceIndex = status == 0 ? BleGattLayout.FindService(services, serviceCount, BleGattLayout.BatteryService) : -1;
        if (serviceIndex < 0)
            return new(address, null, status == 0 ? "服务表中没有 0x180F" : Hresult("读取服务表", status));

        var service = services.AsSpan(serviceIndex * BleGattLayout.ServiceSize, BleGattLayout.ServiceSize).ToArray();
        ushort characteristicCount;
        fixed (byte* servicePtr = service)
            status = Native.GattGetCharacteristics(handle, servicePtr, 0, null, out characteristicCount, GattFlagNone);
        if (status != MoreData || characteristicCount == 0)
            return new(address, null, Hresult("读取特征表", status));
        var characteristics = new byte[characteristicCount * BleGattLayout.CharacteristicSize];
        fixed (byte* servicePtr = service)
        fixed (byte* buffer = characteristics)
            status = Native.GattGetCharacteristics(handle, servicePtr, characteristicCount, buffer, out characteristicCount, GattFlagNone);
        int index = status == 0
            ? BleGattLayout.FindReadableCharacteristic(characteristics, characteristicCount, BleGattLayout.BatteryLevel)
            : -1;
        if (index < 0)
            return new(address, null, status == 0 ? "没有可读的 0x2A19 电量特征" : Hresult("读取特征表", status));

        var characteristic = characteristics.AsSpan(index * BleGattLayout.CharacteristicSize, BleGattLayout.CharacteristicSize).ToArray();
        var value = new byte[16];
        fixed (byte* characteristicPtr = characteristic)
        fixed (byte* buffer = value)
            status = Native.GattGetCharacteristicValue(handle, characteristicPtr, (uint)value.Length, buffer, out _, GattForceReadFromDevice);
        if (status != 0)
            return new(address, null, Hresult("读取电量特征", status));
        int? level = BleGattLayout.ParseBatteryLevel(value, out string parsed);
        return new(address, level, parsed);
    }

    private static SafeFileHandle? OpenGattService(string path)
    {
        // 先以只读权限打开，失败再退回零访问；两者都不允许写入。
        foreach (uint access in new[] { 0x80000000u, 0u })
        {
            var handle = Native.CreateFile(path, access, 3, 0, 3, 0, 0);
            if (!handle.IsInvalid)
                return handle;
            handle.Dispose();
        }
        return null;
    }

    private static string Hresult(string operation, int status) => status switch
    {
        unchecked((int)0x80070001) => $"{operation}失败：Windows 缓存为空（设备可能未连接）",
        unchecked((int)0x80070005) => $"{operation}失败：访问被拒绝",
        _ => string.Create(CultureInfo.InvariantCulture, $"{operation}失败（0x{status:X8}）")
    };
}
