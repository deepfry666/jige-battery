using Jige.Core.Adapters;
using Jige.Core.Diagnostics;

namespace Jige.Core.Tests;

/// <summary>
/// 渴创 Keychron <c>B3 06 → B4 06</c> 只读状态协议：充电位、M6 8K、VIA 通道排除与 FFC1:0001 输出报告兜底。
/// 协议事实出处：keychron-battery-dkms（仅参考事实）与 HaloBattery providers/keychron.py（MIT，#270 / #373 / #421）。
/// </summary>
public sealed class KeychronProtocolTests
{
    private static string Pad(string hex, int length) => hex.PadRight(length * 2, '0');

    private static string Reply(byte status)
    {
        var reply = new byte[64];
        reply[0] = 0xB4;
        reply[1] = 0x06;
        reply[20] = status;
        return Convert.ToHexString(reply);
    }

    private static AdapterRegistry Registry() => new(new ExtendedPeripheralsAdapter(null, TimeSpan.Zero));

    [Theory]
    [InlineData(0x4D, 77, false)]
    [InlineData(0x80 | 55, 55, true)]
    [InlineData(0x80 | 100, 100, true)]
    [InlineData(0x00, 0, false)]
    public void DecodeSplitsLevelAndChargingBit(byte status, int level, bool charging)
    {
        var frame = Convert.FromHexString(Reply(status));
        Assert.True(ExtendedPeripheralProtocol.TryDecodeKeychron(frame, out int decoded, out bool isCharging));
        Assert.Equal(level, decoded);
        Assert.Equal(charging, isCharging);
    }

    [Theory]
    [InlineData("B40665")]                  // 太短：没有 [20]
    [InlineData("B30600000000000000000000000000000000000000")] // 请求回显
    [InlineData("B40700000000000000000000000000000000000032")] // 其他命令
    [InlineData("B40600000000000000000000000000000000000065")] // 101%
    [InlineData("B406000000000000000000000000000000000000FF")] // 充电位 + 127%
    public void DecodeRejectsMalformedReplies(string hex)
    {
        Assert.False(ExtendedPeripheralProtocol.TryDecodeKeychron(Convert.FromHexString(hex), out _, out _));
    }

    [Fact]
    public async Task ChargingReplyIsReadInsteadOfTreatedAsTimeout()
    {
        var registry = Registry();
        var kc = new HidInterface("kc-chg", "p-kc-chg", 0x3434, 0xD028, "Keychron", 0xFF00, 1, 64, 0, 64, 4);
        var target = Assert.Single(registry.Detect(new([kc], [], [])));
        var transport = new FakeReceiverTransport((kc.Path,
        [
            new(DiagnosticOperation.OpenHid),
            new(DiagnosticOperation.OpenHid),
            new(DiagnosticOperation.HidInput, Reply(0x80 | 42)),
            new(DiagnosticOperation.SetFeature, Pad("B306", 64))
        ]));

        var reading = await registry.ReadAsync(target, transport, null, CancellationToken.None);
        Assert.Equal(42, reading.Percentage);
        Assert.Equal(ChargingState.Charging, reading.Charging);
        Assert.Equal(LinkState.Online, reading.Link);
        transport.AssertComplete();
    }

    [Fact]
    public async Task M6EightKWiredIsDetectedOnVendorInterfaceFour()
    {
        var registry = Registry();
        var m6 = new HidInterface("kc-m6", "p-kc-m6", 0x3434, 0xD049, "Keychron M6 8K", 0xFF00, 1, 64, 0, 64, 4);
        var target = Assert.Single(registry.Detect(new([m6], [], [])));
        Assert.Equal("Keychron M6 8K", target.Target.Device.Name);
        Assert.Equal(DeviceConnection.UsbCable, target.Target.Device.Connection);
        Assert.Equal(VerificationTier.DocsOnly, DeviceCatalog.VerificationFor(0x3434, 0xD049));

        var transport = new FakeReceiverTransport((m6.Path,
        [
            new(DiagnosticOperation.OpenHid),
            new(DiagnosticOperation.OpenHid),
            new(DiagnosticOperation.HidInput, Reply(88)),
            new(DiagnosticOperation.SetFeature, Pad("B306", 64))
        ]));
        var reading = await registry.ReadAsync(target, transport, null, CancellationToken.None);
        Assert.Equal(88, reading.Percentage);
        Assert.Equal(ChargingState.NotCharging, reading.Charging);
        transport.AssertComplete();

        // 其他接口号上的同 PID 集合不匹配。
        Assert.Empty(registry.Detect(new([m6 with { InterfaceNumber = 2 }], [], [])));
    }

    [Fact]
    public void ViaChannelIsNeverQueried()
    {
        var registry = Registry();
        var via = new HidInterface("kc-via", "p-kc-via", 0x3434, 0xD028, "Keychron", 0xFF60, 0x61, 64, 64, 64, 4);
        Assert.Empty(registry.Detect(new([via], [], [])));
    }

    [Fact]
    public async Task BatteryCollectionFallsBackToOutputReportWhenFeatureIsRefused()
    {
        var registry = Registry();
        var link = new HidInterface("kc-link", "p-kc-link", 0x3434, 0xD026, "Keychron Link-KM", 0xFFC1, 0x0001, 64, 64, 64, 1);
        var target = Assert.Single(registry.Detect(new([link], [], [])));
        var transport = new FakeReceiverTransport((link.Path,
        [
            new(DiagnosticOperation.OpenHid),
            new(DiagnosticOperation.OpenHid),
            new(DiagnosticOperation.HidInput, Issue: ReadIssue.Timeout),
            new(DiagnosticOperation.SetFeature, Pad("B306", 64), ReadIssue.IoError),
            new(DiagnosticOperation.OpenHid),
            new(DiagnosticOperation.HidInput, Reply(0x80 | 61)),
            new(DiagnosticOperation.HidOutput, Pad("B306", 64))
        ]));

        var reading = await registry.ReadAsync(target, transport, null, CancellationToken.None);
        Assert.Equal(61, reading.Percentage);
        Assert.Equal(ChargingState.Charging, reading.Charging);
        var output = transport.OpenedHids[2];
        Assert.False(output.InputOnly);
        Assert.False(output.FeatureOnly);
        Assert.Equal((byte)0xB3, output.RequiredOutputReportId);
        transport.AssertComplete();
    }

    [Fact]
    public async Task BatteryCollectionFallsBackToOutputReportWhenFeatureIsUnanswered()
    {
        var registry = Registry();
        var link = new HidInterface("kc-link2", "p-kc-link2", 0x3434, 0xD026, "Keychron Link-KM", 0xFFC1, 0x0001, 64, 64, 64, 1);
        var target = Assert.Single(registry.Detect(new([link], [], [])));
        var transport = new FakeReceiverTransport((link.Path,
        [
            new(DiagnosticOperation.OpenHid),
            new(DiagnosticOperation.OpenHid),
            new(DiagnosticOperation.HidInput, Issue: ReadIssue.Timeout),
            new(DiagnosticOperation.SetFeature, Pad("B306", 64)),
            new(DiagnosticOperation.OpenHid),
            new(DiagnosticOperation.HidInput, Reply(73)),
            new(DiagnosticOperation.HidOutput, Pad("B306", 64))
        ]));

        var reading = await registry.ReadAsync(target, transport, null, CancellationToken.None);
        Assert.Equal(73, reading.Percentage);
        Assert.Equal(ChargingState.NotCharging, reading.Charging);
        transport.AssertComplete();
    }

    [Fact]
    public async Task VendorCollectionWithoutBatteryUsageNeverUsesOutputReport()
    {
        var registry = Registry();
        var kc = new HidInterface("kc-nofb", "p-kc-nofb", 0x3434, 0xD028, "Keychron", 0xFF00, 1, 64, 64, 64, 4);
        var target = Assert.Single(registry.Detect(new([kc], [], [])));
        var transport = new FakeReceiverTransport((kc.Path,
        [
            new(DiagnosticOperation.OpenHid),
            new(DiagnosticOperation.OpenHid),
            new(DiagnosticOperation.HidInput, Issue: ReadIssue.Timeout),
            new(DiagnosticOperation.SetFeature, Pad("B306", 64))
        ]));

        var reading = await registry.ReadAsync(target, transport, null, CancellationToken.None);
        Assert.Null(reading.Percentage);
        Assert.Equal(1, transport.Writes);
        Assert.DoesNotContain(transport.OpenedHids, hid => hid.RequiredOutputReportId is not null);
        transport.AssertComplete();
    }

    [Fact]
    public void OutputFallbackIsLimitedToBatteryCollectionWithOutputReports()
    {
        var battery = new HidInterface("r", "p", 0x3434, 0xD026, null, 0xFFC1, 0x0001, 64, 64, 64, 1);
        Assert.True(ExtendedPeripheralProtocol.AllowsKeychronOutputFallback(battery));
        Assert.False(ExtendedPeripheralProtocol.AllowsKeychronOutputFallback(battery with { OutputLength = 0 }));
        Assert.False(ExtendedPeripheralProtocol.AllowsKeychronOutputFallback(battery with { UsagePage = 0xFF00 }));
        Assert.False(ExtendedPeripheralProtocol.AllowsKeychronOutputFallback(battery with { Usage = 0x0002 }));
    }
}
