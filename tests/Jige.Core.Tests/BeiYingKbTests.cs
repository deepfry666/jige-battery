using Jige.Core.Adapters;
using Jige.Core.Diagnostics;

namespace Jige.Core.Tests;

public sealed class BeiYingKbTests
{
    [Fact]
    public void RequestFrameMatchesPinnedMHubWireBytesAndChecksum()
    {
        // 来源：MCHOSE M HUB（main-DQZs6ZzX.js）与 HaloBattery mchose_kb.py（MIT）
        byte[] request = MchoseKbProtocol.EncodeBattery();
        Assert.Equal(20, request.Length);
        Assert.Equal("134A01000000000000000000000000000000005E", Convert.ToHexString(request));
        Assert.Equal(0x5E, MchoseKbProtocol.Checksum(request.AsSpan(0, 19)));
    }

    [Theory]
    // HaloBattery K87 实机帧：100%、低 4 位 fullStatus=1、高 4 位 chargeStatus=0（未插线）
    [InlineData("134A0100026401000000000000000000000000C5", 100, ChargingState.NotCharging)]
    // HaloBattery #378 G98 Pro 实机无线帧：97%、flags=0x00
    [InlineData("134A0100026100000000000000000000000000C1", 97, ChargingState.NotCharging)]
    // HaloBattery #378 G98 Pro 实机插线充电帧：50%、flags=0x10（高 4 位 chargeStatus=1）
    [InlineData("134A0100023210000000000000000000000000A2", 50, ChargingState.Charging)]
    // HaloBattery PR #612 G75 Pro (3554:FA09) 实机帧：47%、flags=0x01
    [InlineData("134A0100022F0100000000000000000000000090", 47, ChargingState.NotCharging)]
    // 高 4 位未定义值（0x20）回退为 Unknown，不猜测充电状态
    [InlineData("134A0100024020000000000000000000000000C0", 64, ChargingState.Unknown)]
    public void DecodesCapturedBatteryAndChargingStates(string hex, int expectedLevel, ChargingState expectedCharging)
    {
        byte[] frame = Convert.FromHexString(hex);
        Assert.True(MchoseKbProtocol.TryDecodeBattery(frame, out int level, out var charging));
        Assert.Equal(expectedLevel, level);
        Assert.Equal(expectedCharging, charging);
    }

    [Theory]
    // 自身请求回显（[4]=0x00）
    [InlineData("134A01000000000000000000000000000000005E")]
    // 校验和错 1 位
    [InlineData("134A0100026401000000000000000000000000C4")]
    // 尾字节为 0 且校验和不匹配（不再放行 0 尾字节）
    [InlineData("134A010002640100000000000000000000000000")]
    // 电量越界（101%）
    [InlineData("134A0100026500000000000000000000000000C5")]
    // 包总数 [2] != 0x01
    [InlineData("134A0200026400000000000000000000000000C5")]
    // 包序号 [3] != 0x00
    [InlineData("134A0101026400000000000000000000000000C5")]
    // 载荷长度 [4] < 0x02
    [InlineData("134A0100016400000000000000000000000000C3")]
    // 错误长度（19 字节）
    [InlineData("134A01000264010000000000000000000000C5")]
    public void RejectsMalformedFrames(string hex)
    {
        Assert.False(MchoseKbProtocol.TryDecodeBattery(Convert.FromHexString(hex), out _, out _));
    }

    [Fact]
    public async Task KzziShared05Ac024FWithCompanionFf04WorksAndReplaysThroughDiagnostics()
    {
        // 复现用户 Windows 诊断报告中珂芝 2.4G 接收器 R4 的完整描述符：
        // H7: 05AC:024F MI_01 FF02:0002 20/20/0 (in=13, out=13)
        // H8: 05AC:024F MI_01 FF04:0002 0/0/8   (feat=06)
        var cmd = new HidInterface("rx-kzzi", "p-kzzi-ff02", 0x05AC, 0x024F, "2.4G Wireless Receiver",
            0xFF02, 0x0002, 20, 20, 0, 1)
        {
            FirmwareVersion = 0x2006,
            InputReportIds = "13",
            OutputReportIds = "13"
        };
        var companion = new HidInterface("rx-kzzi", "p-kzzi-ff04", 0x05AC, 0x024F, "2.4G Wireless Receiver",
            0xFF04, 0x0002, 0, 0, 8, 1)
        {
            FirmwareVersion = 0x2006,
            FeatureReportIds = "06"
        };

        // 模拟收到一条同通道无关通知（0x0A）后再收到 82% 未充电合法电量回复
        byte[] unrelatedNotify = new byte[20];
        unrelatedNotify[0] = 0x13;
        unrelatedNotify[1] = 0x0A;
        unrelatedNotify[19] = MchoseKbProtocol.Checksum(unrelatedNotify.AsSpan(0, 19));

        byte[] reply = new byte[20];
        reply[0] = 0x13;
        reply[1] = 0x4A;
        reply[2] = 0x01;
        reply[4] = 0x02;
        reply[5] = 82;
        reply[6] = 0x00;
        reply[7] = 0xAA; // 额外私有载荷：诊断脱敏应将其清零
        reply[19] = MchoseKbProtocol.Checksum(reply.AsSpan(0, 19));

        var transport = new FakeReceiverTransport(
            (cmd.Path,
            [
                new(DiagnosticOperation.OpenHid),
                new(DiagnosticOperation.HidOutput, "134A01000000000000000000000000000000005E"),
                new(DiagnosticOperation.HidInput, Convert.ToHexString(unrelatedNotify)),
                new(DiagnosticOperation.HidInput, Convert.ToHexString(reply))
            ]));

        string report = await DiagnosticReport.GenerateAsync(new([cmd, companion], [], []), transport, CancellationToken.None);
        transport.AssertComplete();
        Assert.Contains("匹配 BeiYing / CompX 20B 键盘 H1 验证=仅按资料", report);
        Assert.Contains("结果 H1 ", report);
        Assert.Contains("Keyboard 电量 82% NotCharging Online None", report);
        // 脱敏验证：私有字节 [7]=AA 不得泄漏到报告文本
        Assert.DoesNotContain("5200AA", report);

        var (inv, replay, baud) = FakeReceiverTransport.FromReport(report);
        var gates = new SafetyGateStore();
        var registry = AdapterRegistry.CreateDefault(baud, gates);
        var detected = Assert.Single(registry.Detect(inv));
        Assert.Equal("beiying-kb:R1", detected.Target.Device.Id);
        Assert.Equal("Compx 方案无线键盘", detected.Target.Device.Name);
        Assert.Equal(VerificationTier.DocsOnly, detected.Target.Device.Verification);

        var reading = await registry.ReadAsync(detected, replay, null, CancellationToken.None);
        replay.AssertComplete();
        Assert.Equal(82, reading.Percentage);
        Assert.Equal(ChargingState.NotCharging, reading.Charging);
        Assert.Equal(LinkState.Online, reading.Link);
        Assert.Equal(0, gates.BlockedCount);
    }

    [Fact]
    public async Task G98ProAndShared3554Fa09ReadBatteryAndChargingCorrectly()
    {
        var g98 = new HidInterface("rx-g98", "p-g98", 0x41E4, 0x2004, "MCHOSE 2.4G Wireless",
            0xFF02, 0x0002, 20, 20, 0, 1)
        {
            InputReportIds = "13",
            OutputReportIds = "13"
        };
        var fa09 = new HidInterface("rx-fa09", "p-fa09", 0x3554, 0xFA09, "2.4G Wireless Receiver",
            0xFF02, 0x0002, 20, 20, 0, 1)
        {
            InputReportIds = "13",
            OutputReportIds = "13"
        };

        var transport = new FakeReceiverTransport(
            (g98.Path,
            [
                new(DiagnosticOperation.OpenHid),
                new(DiagnosticOperation.HidOutput, "134A01000000000000000000000000000000005E"),
                new(DiagnosticOperation.HidInput, "134A0100023210000000000000000000000000A2")
            ]),
            (fa09.Path,
            [
                new(DiagnosticOperation.OpenHid),
                new(DiagnosticOperation.HidOutput, "134A01000000000000000000000000000000005E"),
                new(DiagnosticOperation.HidInput, "134A0100022F0100000000000000000000000090")
            ]));

        var registry = AdapterRegistry.CreateDefault();
        var detected = registry.Detect(new([g98, fa09], [], [])).ToArray();
        Assert.Equal(2, detected.Length);

        var readings = new List<BatteryReading>();
        foreach (var d in detected)
            readings.Add(await registry.ReadAsync(d, transport, null, CancellationToken.None));
        transport.AssertComplete();

        Assert.Contains(readings, r =>
            r.Device.Id == "mchose-kb:rx-g98" &&
            r.Device.Name == "MCHOSE G98 Pro" &&
            r.Percentage == 50 &&
            r.Charging == ChargingState.Charging);
        Assert.Contains(readings, r =>
            r.Device.Id == "beiying-kb:rx-fa09" &&
            r.Device.Name == "Compx 方案无线键盘" &&
            r.Percentage == 47 &&
            r.Charging == ChargingState.NotCharging);
    }

    [Fact]
    public void IncompatibleSharedDevicesAreNeverDetectedOrOpened()
    {
        var registry = AdapterRegistry.CreateDefault();

        // 1. 真苹果有线铝键盘（05AC:024F）：只有标准键盘/媒体页，无 FF02/FF04 厂商页
        HidInterface[] realApple =
        [
            new("rx-apple", "p-a1", 0x05AC, 0x024F, "Apple Keyboard", 0x0001, 0x0006, 8, 1, 0, 0),
            new("rx-apple", "p-a2", 0x05AC, 0x024F, "Apple Keyboard", 0x000C, 0x0001, 2, 0, 0, 1)
        ];
        Assert.Empty(registry.Detect(new(realApple, [], [])));

        // 2. Lofree Flow Lite84（05AC:024F）：FF02:0002 为 17 字节 Report ID 08，而非 20 字节 0x13
        HidInterface[] lofree17 =
        [
            new("rx-lofree", "p-l1", 0x05AC, 0x024F, "2.4G Wireless Receiver", 0xFF02, 0x0002, 17, 17, 0, 1)
                { InputReportIds = "08", OutputReportIds = "08" },
            new("rx-lofree", "p-l2", 0x05AC, 0x024F, "2.4G Wireless Receiver", 0xFF04, 0x0002, 0, 0, 8, 1)
                { FeatureReportIds = "06" }
        ];
        Assert.Empty(registry.Detect(new(lofree17, [], [])));

        // 3. AULA F108 Pro / S75 Pro（05AC:024F）：FF60:0061 33 字节 MI_03
        HidInterface[] aula33 =
        [
            new("rx-aula", "p-au1", 0x05AC, 0x024F, "F108Pro Dongle", 0xFF60, 0x0061, 33, 33, 0, 3)
        ];
        Assert.Empty(registry.Detect(new(aula33, [], [])));

        // 4. 05AC:024F 仅有 FF02:0002 20/20 但缺少伴随 FF04:0002 8B 特征集合 → 必须拒绝
        HidInterface[] missingCompanion =
        [
            new("rx-nocomp", "p-nc1", 0x05AC, 0x024F, "2.4G Wireless Receiver", 0xFF02, 0x0002, 20, 20, 0, 1)
                { InputReportIds = "13", OutputReportIds = "13" }
        ];
        Assert.Empty(registry.Detect(new(missingCompanion, [], [])));

        // 5. 05AC:024F 虽有 20/20 与 FF04 8B，但描述符未声明 Report ID 13（或伴随未声明 06） → 必须拒绝
        HidInterface[] wrongReportId =
        [
            new("rx-rid", "p-r1", 0x05AC, 0x024F, "2.4G Wireless Receiver", 0xFF02, 0x0002, 20, 20, 0, 1)
                { InputReportIds = "08", OutputReportIds = "08" },
            new("rx-rid", "p-r2", 0x05AC, 0x024F, "2.4G Wireless Receiver", 0xFF04, 0x0002, 0, 0, 8, 1)
                { FeatureReportIds = "06" }
        ];
        Assert.Empty(registry.Detect(new(wrongReportId, [], [])));

        HidInterface[] wrongCompanionReportId =
        [
            new("rx-crid", "p-cr1", 0x05AC, 0x024F, "2.4G Wireless Receiver", 0xFF02, 0x0002, 20, 20, 0, 1)
                { InputReportIds = "13", OutputReportIds = "13" },
            new("rx-crid", "p-cr2", 0x05AC, 0x024F, "2.4G Wireless Receiver", 0xFF04, 0x0002, 0, 0, 8, 1)
                { FeatureReportIds = "07" }
        ];
        Assert.Empty(registry.Detect(new(wrongCompanionReportId, [], [])));

        // 6. 3554:FA09 17 字节版本（AULA F75 / LEOBOG Hi75C Pro）→ 不命中 20B 键盘适配器
        HidInterface[] fa09Seventeen =
        [
            new("rx-fa09-17", "p-f17", 0x3554, 0xFA09, "2.4G Wireless Receiver", 0xFF02, 0x0002, 17, 17, 0, 1)
                { InputReportIds = "08", OutputReportIds = "08" }
        ];
        Assert.Empty(registry.Detect(new(fa09Seventeen, [], [])));

        // 7. 同一接收器出现重复匹配集合 → 安全门 ① 拒绝
        HidInterface[] duplicate =
        [
            new("rx-dup", "p-d1", 0x3554, 0xFA09, null, 0xFF02, 0x0002, 20, 20, 0, 1),
            new("rx-dup", "p-d2", 0x3554, 0xFA09, null, 0xFF02, 0x0002, 20, 20, 0, 1)
        ];
        Assert.Empty(registry.Detect(new(duplicate, [], [])));
    }

    [Fact]
    public async Task SharedReceiverMalformedReplyTripsSafetyGateWhilePureTimeoutStaysAsleep()
    {
        var cmd = new HidInterface("rx-shared", "p-shared-ff02", 0x05AC, 0x024F, "2.4G Wireless Receiver",
            0xFF02, 0x0002, 20, 20, 0, 1)
        {
            InputReportIds = "13",
            OutputReportIds = "13"
        };
        var companion = new HidInterface("rx-shared", "p-shared-ff04", 0x05AC, 0x024F, "2.4G Wireless Receiver",
            0xFF04, 0x0002, 0, 0, 8, 1)
        {
            FeatureReportIds = "06"
        };

        var gates = new SafetyGateStore();
        var registry = AdapterRegistry.CreateDefault(gates: gates);
        var detected = Assert.Single(registry.Detect(new([cmd, companion], [], [])));

        // 纯超时（键盘休眠）：返回 Asleep，不得误触发安全门 ③
        var timeoutTransport = new FakeReceiverTransport(
            (cmd.Path,
            [
                new(DiagnosticOperation.OpenHid),
                new(DiagnosticOperation.HidOutput, "134A01000000000000000000000000000000005E"),
                new(DiagnosticOperation.HidInput, Issue: ReadIssue.Timeout)
            ]));
        var asleep = await registry.ReadAsync(detected, timeoutTransport, null, CancellationToken.None);
        timeoutTransport.AssertComplete();
        Assert.Equal(LinkState.Asleep, asleep.Link);
        Assert.Equal(ReadIssue.Timeout, asleep.Issue);
        Assert.False(gates.IsBlocked(cmd, out _));

        // 收到校验和错误的 0x4A 畸形回复后超时：触发安全门 ③ 持久化拦截，后续 Detect 不再匹配
        var badReplyTransport = new FakeReceiverTransport(
            (cmd.Path,
            [
                new(DiagnosticOperation.OpenHid),
                new(DiagnosticOperation.HidOutput, "134A01000000000000000000000000000000005E"),
                new(DiagnosticOperation.HidInput, "134A010002640100000000000000000000000000"),
                new(DiagnosticOperation.HidInput, Issue: ReadIssue.Timeout)
            ]));
        var invalid = await registry.ReadAsync(detected, badReplyTransport, null, CancellationToken.None);
        badReplyTransport.AssertComplete();
        Assert.Equal(ReadIssue.InvalidResponse, invalid.Issue);
        Assert.True(gates.IsBlocked(cmd, out _));
        Assert.Empty(registry.Detect(new([cmd, companion], [], [])));
    }
}
