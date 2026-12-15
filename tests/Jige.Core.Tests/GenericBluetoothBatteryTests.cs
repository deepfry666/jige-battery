using Jige.Core.Adapters;
using Jige.Core.Diagnostics;
using Jige.Core.Windows;

namespace Jige.Core.Tests;

/// <summary>通用蓝牙电量：HID 标准电量字段（0x06:0x20 / 0x85:0x65）与 BLE 电量服务（0x180F / 0x2A19）。</summary>
public sealed class GenericBluetoothBatteryTests
{
    private const string Container = "6b1f0c3e-8a4d-4f5e-9c2b-1a2b3c4d5e6f";

    // ---------- HID 描述符：查找电量字段 ----------

    private static byte[] ValueCap(ushort page, ushort usage, byte reportId = 0x03, ushort bitSize = 8, ushort reportCount = 1,
        int min = 0, int max = 100, bool isRange = false, ushort usageMax = 0, ushort link = 0)
    {
        var cap = new byte[HidReportDescriptor.CapStructSize];
        BitConverter.TryWriteBytes(cap.AsSpan(0), page);
        cap[2] = reportId;
        BitConverter.TryWriteBytes(cap.AsSpan(6), link);
        cap[12] = isRange ? (byte)1 : (byte)0;
        BitConverter.TryWriteBytes(cap.AsSpan(18), bitSize);
        BitConverter.TryWriteBytes(cap.AsSpan(20), reportCount);
        BitConverter.TryWriteBytes(cap.AsSpan(40), min);
        BitConverter.TryWriteBytes(cap.AsSpan(44), max);
        BitConverter.TryWriteBytes(cap.AsSpan(56), usage);
        BitConverter.TryWriteBytes(cap.AsSpan(58), isRange ? usageMax : (ushort)0);
        return cap;
    }

    [Fact]
    public void FindsBatteryStrengthAndPrefersItOverStateOfCharge()
    {
        byte[] caps = [.. ValueCap(0x85, 0x65, reportId: 0x07), .. ValueCap(0x01, 0x30), .. ValueCap(0x06, 0x20, reportId: 0x03, link: 2)];
        var cap = HidReportDescriptor.FindBatteryCap(caps, 3);
        Assert.NotNull(cap);
        Assert.Equal((ushort)0x06, cap.Value.UsagePage);
        Assert.Equal((ushort)0x20, cap.Value.Usage);
        Assert.Equal(0x03, cap.Value.ReportId);
        Assert.Equal(2, cap.Value.LinkCollection);
    }

    [Fact]
    public void FallsBackToAbsoluteStateOfChargeAndAcceptsUsageRanges()
    {
        var soc = HidReportDescriptor.FindBatteryCap(ValueCap(0x85, 0x65, reportId: 0x09), 1);
        Assert.Equal((ushort)0x85, soc!.Value.UsagePage);
        Assert.Equal(0x09, soc.Value.ReportId);

        var ranged = HidReportDescriptor.FindBatteryCap(ValueCap(0x06, 0x10, isRange: true, usageMax: 0x2F), 1);
        Assert.Equal((ushort)0x20, ranged!.Value.Usage);
    }

    [Fact]
    public void RejectsArraysNegativeRangesAndUnrelatedUsages()
    {
        Assert.Null(HidReportDescriptor.FindBatteryCap(ValueCap(0x06, 0x20, reportCount: 2), 1));
        Assert.Null(HidReportDescriptor.FindBatteryCap(ValueCap(0x06, 0x20, min: -10, max: 100), 1));
        Assert.Null(HidReportDescriptor.FindBatteryCap(ValueCap(0x06, 0x21), 1));
        Assert.Null(HidReportDescriptor.FindBatteryCap(ValueCap(0x85, 0x66), 1));
        Assert.Null(HidReportDescriptor.FindBatteryCap(ValueCap(0x06, 0x20, bitSize: 0), 1));
    }

    [Fact]
    public void RestoresUnsignedLogicalMaximumThatWindowsReadAsNegative()
    {
        var cap = HidReportDescriptor.FindBatteryCap(ValueCap(0x06, 0x20, min: 0, max: -1, bitSize: 8), 1);
        Assert.Equal(255, cap!.Value.LogicalMax);
    }

    [Fact]
    public void LocatesContiguousFieldFromZeroAndOnesBuffers()
    {
        byte[] zero = [0x03, 0x00, 0x00, 0x00];
        byte[] ones = [0x03, 0x00, 0xF0, 0x0F];
        Assert.Equal(20, HidReportDescriptor.LocateField(zero, ones, 8));
        Assert.Null(HidReportDescriptor.LocateField(zero, ones, 7));
        Assert.Null(HidReportDescriptor.LocateField([0x00, 0x00], [0x81, 0x00], 2));
        Assert.Null(HidReportDescriptor.LocateField(zero, zero, 8));
    }

    // ---------- 字段解码 ----------

    private static StandardHidBatteryField Field(StandardBatteryReport report = StandardBatteryReport.Feature, byte id = 0x03,
        ushort length = 4, int offset = 8, int size = 8, int min = 0, int max = 100) =>
        new(report, id, length, offset, size, min, max, 0x06, 0x20);

    [Fact]
    public void ExtractsLittleEndianBitFields()
    {
        Assert.True(StandardHidBattery.TryExtract([0x03, 0x5A, 0x00], 8, 8, out uint whole));
        Assert.Equal(0x5Au, whole);
        Assert.True(StandardHidBattery.TryExtract([0x03, 0xF0, 0x0F], 12, 8, out uint split));
        Assert.Equal(0xFFu, split);
        Assert.False(StandardHidBattery.TryExtract([0x03, 0x00], 12, 8, out _));
    }

    [Fact]
    public void ScalesByLogicalRangeAndTreatsMinimumAsNoData()
    {
        Assert.Equal(50, StandardHidBattery.ToPercentage(Field(max: 255), 128, null, out _));
        Assert.Equal(100, StandardHidBattery.ToPercentage(Field(max: 255), 255, null, out _));
        Assert.Equal(72, StandardHidBattery.ToPercentage(Field(), 72, null, out _));
        Assert.Null(StandardHidBattery.ToPercentage(Field(), 0, null, out var empty));
        Assert.Contains("暂无电量数据", empty);
        Assert.Null(StandardHidBattery.ToPercentage(Field(), 101, null, out var outOfRange));
        Assert.Contains("超出逻辑范围", outOfRange);
    }

    [Fact]
    public void AppleDevicesDeclaringByteRangeReportPlainPercent()
    {
        Assert.Equal(64, StandardHidBattery.ToPercentage(Field(max: 255), 64, StandardHidBattery.AppleVendorId, out _));
        Assert.Equal(25, StandardHidBattery.ToPercentage(Field(max: 255), 64, 0x1234, out _));
    }

    // ---------- 识别 ----------

    private static HidInterface BluetoothHid(string path, ushort page, ushort usage, StandardHidBatteryField? field,
        string container = Container, HidBus bus = HidBus.Bluetooth, ushort vid = 0x1234, ushort pid = 0x5678) =>
        new(container, path, vid, pid, null, page, usage, 8, 0, 4, null)
        {
            Bus = bus,
            BluetoothHid = bus == HidBus.Bluetooth,
            BluetoothAddress = 0xA1B2C3D4E5F6,
            StandardBattery = field
        };

    [Fact]
    public void DetectsOneTargetPerContainerAndPrefersFeatureReports()
    {
        var consumer = BluetoothHid(@"\\?\hid#consumer", 0x0C, 0x01, Field(StandardBatteryReport.Input));
        var keyboard = BluetoothHid(@"\\?\hid#keyboard", 0x01, 0x06, Field(StandardBatteryReport.Feature));
        var plain = BluetoothHid(@"\\?\hid#mouse", 0x01, 0x02, null);
        var targets = new StandardHidBatteryAdapter().Detect(new([consumer, keyboard, plain], [], [])).ToArray();

        var target = Assert.Single(targets);
        Assert.Equal(keyboard.Path, target.Endpoint.Path);
        Assert.Equal(DeviceKind.Keyboard, target.Device.Kind);
        Assert.Equal(DeviceConnection.Bluetooth, target.Device.Connection);
        Assert.Equal(AdaptationSource.Generic, target.Device.Source);
        Assert.Equal(BluetoothBattery.DeviceId(Container, 0xA1B2C3D4E5F6), target.Device.Id);
        var endpoint = Assert.IsType<HidInterface>(target.Endpoint);
        Assert.True(endpoint.FeatureOnly);
        Assert.Equal((byte)0x03, endpoint.RequiredFeatureReportId);
    }

    [Fact]
    public void SkipsUsbDigitizerPowerAndLogitechHidppContainers()
    {
        HidInterface[] hids =
        [
            BluetoothHid(@"\\?\usb", 0x01, 0x02, Field(), container: "usb", bus: HidBus.Usb),
            BluetoothHid(@"\\?\pen-battery", 0x01, 0x02, Field(), container: "pen"),
            BluetoothHid(@"\\?\pen-digitizer", 0x0D, 0x02, null, container: "pen"),
            BluetoothHid(@"\\?\ups", 0x84, 0x04, Field(), container: "ups"),
            BluetoothHid(@"\\?\logi-kb", 0x01, 0x06, Field(), container: "logi", vid: 0x046D),
            BluetoothHid(@"\\?\logi-hidpp", 0xFF43, 0x0202, null, container: "logi", vid: 0x046D),
            BluetoothHid(@"\\?\vendor", 0xFF00, 0x01, Field(), container: "vendor")
        ];
        Assert.Empty(new StandardHidBatteryAdapter().Detect(new(hids, [], [])));
    }

    [Fact]
    public void DefaultRegistryIncludesStandardBatteryAdapter() =>
        Assert.Contains(AdapterRegistry.CreateDefault().Adapters, adapter => adapter is StandardHidBatteryAdapter);

    // ---------- 读取与合并 ----------

    private sealed class ReportSession(byte[] reply) : IHidSession
    {
        public int FeatureReads, InputReads, Writes;
        public ValueTask WriteOutputAsync(byte[] report, CancellationToken token) { Writes++; return ValueTask.CompletedTask; }
        public ValueTask<int> ReadInputAsync(byte[] report, CancellationToken token) => throw new InvalidOperationException("不应监听输入通道");
        public ValueTask WriteFeatureAsync(byte[] report, CancellationToken token) { Writes++; return ValueTask.CompletedTask; }
        public ValueTask ReadFeatureAsync(byte[] report, CancellationToken token)
        {
            FeatureReads++;
            reply.CopyTo(report, 0);
            return ValueTask.CompletedTask;
        }
        public ValueTask ReadInputReportAsync(byte[] report, CancellationToken token)
        {
            InputReads++;
            reply.CopyTo(report, 0);
            return ValueTask.CompletedTask;
        }
        public void Dispose() { }
    }

    private sealed class SingleSessionTransport(IHidSession session) : IReceiverTransport
    {
        public HidInterface? Opened;
        public IHidSession OpenHid(HidInterface endpoint, CancellationToken token)
        {
            Opened = endpoint;
            return session;
        }
        public ISerialSession OpenSerial(UsbSerialPort endpoint, int baudRate, CancellationToken token) => throw new NotSupportedException();
    }

    private static DeviceTarget DetectSingle(HidInterface hid) =>
        Assert.Single(new StandardHidBatteryAdapter().Detect(new([hid], [], [])));

    [Fact]
    public async Task ReadsFeatureReportWithoutWritingAndMergesIntoWindowsDevice()
    {
        var target = DetectSingle(BluetoothHid(@"\\?\kb", 0x01, 0x06, Field(max: 255)));
        var session = new ReportSession([0x03, 0xBF, 0x00, 0x00]);
        var transport = new SingleSessionTransport(session);
        var reading = await new StandardHidBatteryAdapter().ReadAsync(target, transport, null, default);

        Assert.Equal(75, reading.Percentage);
        Assert.Equal(LinkState.Online, reading.Link);
        Assert.Equal(1, session.FeatureReads);
        Assert.Equal(0, session.InputReads);
        Assert.Equal(0, session.Writes);
        Assert.True(transport.Opened!.FeatureOnly);
        Assert.Contains("06:20", reading.ProtocolSummary);

        var property = new BluetoothDevice(Container, "My Keyboard", DeviceKind.Keyboard, true, 40) { Address = 0xA1B2C3D4E5F6, MainNode = true };
        var merged = Assert.Single(BluetoothBattery.Merge([reading], [property], DateTimeOffset.UtcNow));
        Assert.Equal(75, merged.Percentage);
        Assert.Equal("My Keyboard", merged.Device.Name);
        Assert.Equal(StandardHidBatteryAdapter.SourceLabel, merged.Device.SourceLabel);
    }

    [Fact]
    public async Task ReadsInputReportOnDemandForInputFields()
    {
        var target = DetectSingle(BluetoothHid(@"\\?\mouse", 0x01, 0x02, Field(StandardBatteryReport.Input, id: 0x05, offset: 16)));
        var session = new ReportSession([0x05, 0x01, 0x3C, 0x00]);
        var reading = await new StandardHidBatteryAdapter().ReadAsync(target, new SingleSessionTransport(session), null, default);

        Assert.Equal(60, reading.Percentage);
        Assert.Equal(DeviceKind.Mouse, reading.Device.Kind);
        Assert.Equal(1, session.InputReads);
        Assert.Equal(0, session.FeatureReads);
        Assert.Equal((byte)0x05, Assert.IsType<HidInterface>(target.Endpoint).RequiredInputReportId);
    }

    [Fact]
    public async Task EmptyFieldFallsBackToWindowsPropertyInsteadOfShowingZero()
    {
        var target = DetectSingle(BluetoothHid(@"\\?\kb", 0x01, 0x06, Field()));
        var reading = await new StandardHidBatteryAdapter().ReadAsync(
            target, new SingleSessionTransport(new ReportSession([0x03, 0x00, 0x00, 0x00])), null, default);
        Assert.Null(reading.Percentage);
        Assert.Equal(LinkState.Asleep, reading.Link);

        var property = new BluetoothDevice(Container, "My Keyboard", DeviceKind.Keyboard, true, 40) { Address = 0xA1B2C3D4E5F6 };
        Assert.Equal(40, Assert.Single(BluetoothBattery.Merge([reading], [property], DateTimeOffset.UtcNow)).Percentage);
    }

    [Fact]
    public async Task MismatchedReportIdIsRejected()
    {
        var target = DetectSingle(BluetoothHid(@"\\?\kb", 0x01, 0x06, Field()));
        var reading = await new StandardHidBatteryAdapter().ReadAsync(
            target, new SingleSessionTransport(new ReportSession([0x04, 0x50, 0x00, 0x00])), null, default);
        Assert.Null(reading.Percentage);
        Assert.Equal(ReadIssue.InvalidResponse, reading.Issue);
    }

    private sealed class CountingTransport(Func<IHidSession> open) : IReceiverTransport
    {
        public int Opens;
        public IHidSession OpenHid(HidInterface endpoint, CancellationToken token)
        {
            Opens++;
            return open();
        }
        public ISerialSession OpenSerial(UsbSerialPort endpoint, int baudRate, CancellationToken token) => throw new NotSupportedException();
    }

    [Fact]
    public async Task FailedReadBacksOffWithoutReopeningUntilIntervalOrReset()
    {
        long now = 0;
        var adapter = new StandardHidBatteryAdapter(() => now);
        var target = DetectSingle(BluetoothHid(@"\\?\kb", 0x01, 0x06, Field()));
        bool fail = true;
        var transport = new CountingTransport(() => fail
            ? throw new TransportException(ReadIssue.Timeout, "设备未回复")
            : new ReportSession([0x03, 0x2A, 0x00, 0x00]));

        await Assert.ThrowsAsync<TransportException>(() => adapter.ReadAsync(target, transport, null, default).AsTask());
        var skipped = await adapter.ReadAsync(target, transport, null, default);
        Assert.Equal(1, transport.Opens);
        Assert.Equal(LinkState.Asleep, skipped.Link);
        Assert.Null(skipped.Percentage);

        fail = false;
        now = StandardHidBatteryAdapter.FailureBackoffMs;
        Assert.Equal(42, (await adapter.ReadAsync(target, transport, null, default)).Percentage);
        Assert.Equal(2, transport.Opens);

        fail = true;
        await Assert.ThrowsAsync<TransportException>(() => adapter.ReadAsync(target, transport, null, default).AsTask());
        adapter.ResetBackoff();
        fail = false;
        Assert.Equal(42, (await adapter.ReadAsync(target, transport, null, default)).Percentage);
        Assert.Equal(4, transport.Opens);
    }

    [Fact]
    public void DiagnosticReplyKeepsOnlyReportIdAndBatteryBytes()
    {
        var hid = BluetoothHid(@"\\?\kb", 0x01, 0x06, Field(length: 5, offset: 12, size: 8));
        var masked = DiagnosticPrivacy.HidReply(new StandardHidBatteryAdapter(), hid, [0x03, 0xAB, 0xCD, 0xEF, 0x12], [], []);
        Assert.Equal(new byte[] { 0x03, 0xAB, 0xCD, 0x00, 0x00 }, masked);
    }

    // ---------- BLE 电量服务 ----------

    private static byte[] ShortUuid(ushort value)
    {
        var uuid = new byte[20];
        uuid[0] = 1;
        BitConverter.TryWriteBytes(uuid.AsSpan(4), value);
        return uuid;
    }

    private static byte[] LongUuid(ushort value)
    {
        var uuid = new byte[20];
        new Guid($"0000{value:X4}-0000-1000-8000-00805F9B34FB").TryWriteBytes(uuid.AsSpan(4));
        return uuid;
    }

    private static byte[] Characteristic(byte[] uuid, bool readable)
    {
        var item = new byte[BleGattLayout.CharacteristicSize];
        uuid.CopyTo(item, 4);
        item[29] = readable ? (byte)1 : (byte)0;
        return item;
    }

    [Fact]
    public void MatchesShortAndBluetoothBaseLongUuids()
    {
        Assert.True(BleGattLayout.IsUuid(ShortUuid(0x180F), 0x180F));
        Assert.True(BleGattLayout.IsUuid(LongUuid(0x180F), 0x180F));
        Assert.False(BleGattLayout.IsUuid(LongUuid(0x180A), 0x180F));
        var custom = new byte[20];
        new Guid("0000180F-0000-1000-8000-0123456789AB").TryWriteBytes(custom.AsSpan(4));
        Assert.False(BleGattLayout.IsUuid(custom, 0x180F));
    }

    [Fact]
    public void FindsBatteryServiceAndFirstReadableLevelCharacteristic()
    {
        var services = new byte[BleGattLayout.ServiceSize * 2];
        ShortUuid(0x1800).CopyTo(services, 0);
        LongUuid(0x180F).CopyTo(services, BleGattLayout.ServiceSize);
        Assert.Equal(1, BleGattLayout.FindService(services, 2, BleGattLayout.BatteryService));

        byte[] characteristics =
        [
            .. Characteristic(ShortUuid(0x2A19), readable: false),
            .. Characteristic(ShortUuid(0x2A1A), readable: true),
            .. Characteristic(ShortUuid(0x2A19), readable: true)
        ];
        Assert.Equal(2, BleGattLayout.FindReadableCharacteristic(characteristics, 3, BleGattLayout.BatteryLevel));
        Assert.Equal(-1, BleGattLayout.FindReadableCharacteristic(characteristics, 2, BleGattLayout.BatteryLevel));
    }

    [Fact]
    public void ParsesSingleByteBatteryLevelOnly()
    {
        Assert.Equal(87, BleGattLayout.ParseBatteryLevel([1, 0, 0, 0, 87, 0, 0, 0], out _));
        Assert.Null(BleGattLayout.ParseBatteryLevel([1, 0, 0, 0, 101], out var high));
        Assert.Contains("超出", high);
        Assert.Null(BleGattLayout.ParseBatteryLevel([2, 0, 0, 0, 50, 50], out _));
        Assert.Null(BleGattLayout.ParseBatteryLevel([1, 0], out _));
    }

    private static BluetoothDevice Device(ulong address, bool? connected, int? level = 30) =>
        new($"c{address}", "BLE 鼠标", DeviceKind.Mouse, connected, level) { Address = address, MainNode = true };

    [Fact]
    public void OnlyConnectedDevicesAreDueAndReadsAreSpacedOut()
    {
        var cache = new BleBatteryCache();
        IReadOnlyList<BluetoothDevice> devices = [Device(1, true), Device(2, false), Device(3, null), Device(4, true) with { Address = null }];
        var due = cache.Due(devices, 1_000);
        Assert.Equal(new[] { 1UL }, due.ToArray());

        cache.Record(due, [new(1, 88, "已读取")], 1_000);
        Assert.Empty(cache.Due(devices, 1_000 + BleBatteryCache.ReadIntervalMs - 1));
        Assert.Equal(new[] { 1UL }, cache.Due(devices, 1_000 + BleBatteryCache.ReadIntervalMs).ToArray());

        cache.ResetAttempts();
        Assert.Equal(new[] { 1UL }, cache.Due(devices, 2_000).ToArray());
    }

    [Fact]
    public void FreshBleReadingOverridesPropertyUntilItGoesStale()
    {
        var cache = new BleBatteryCache();
        cache.Record(new HashSet<ulong> { 1 }, [new(1, 88, "已读取")], 0);
        var applied = Assert.Single(cache.Apply([Device(1, true)], BleBatteryCache.FreshMs));
        Assert.Equal(88, applied.Percentage);
        Assert.True(applied.FromGatt);

        Assert.Equal(30, Assert.Single(cache.Apply([Device(1, true)], BleBatteryCache.FreshMs + 1)).Percentage);
        Assert.Equal(30, Assert.Single(cache.Apply([Device(1, false)], 0)).Percentage);
    }

    [Fact]
    public void FailedReadKeepsPreviousValueAndStillBacksOff()
    {
        var cache = new BleBatteryCache();
        var due = new HashSet<ulong> { 1 };
        cache.Record(due, [new(1, 70, "已读取")], 0);
        cache.Record(due, [new(1, null, "读取超时")], BleBatteryCache.ReadIntervalMs);
        Assert.Equal(70, Assert.Single(cache.Apply([Device(1, true)], BleBatteryCache.ReadIntervalMs)).Percentage);
        Assert.Empty(cache.Due([Device(1, true)], BleBatteryCache.ReadIntervalMs + 1));
    }

    [Fact]
    public void BleSourcedPropertyIsLabelledInReadingAndSummary()
    {
        var reading = BluetoothBattery.FromProperty(Device(1, true, 64) with { FromGatt = true }, DateTimeOffset.UtcNow);
        Assert.Equal("BLE 电量服务", reading.Device.SourceLabel);
        Assert.Contains("0x180F", reading.ProtocolSummary);
        Assert.Equal("Windows 蓝牙", BluetoothBattery.FromProperty(Device(1, true, 64), DateTimeOffset.UtcNow).Device.SourceLabel);
    }
}
