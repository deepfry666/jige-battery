using Jige.Core.Adapters;
using Jige.Core.Windows;

namespace Jige.Core.Tests;

public sealed class HidReportDescriptorTests
{
    private const int Declared = HidReportDescriptor.Success;
    private const int Absent = TransportException.ReportIdNotFound;
    private const int InvalidDescriptor = unchecked((int)0xC0110001);

    [Fact]
    public void DiagnosticListSortsDeduplicatesAndIncludesIdsAfterTheFirstSixteen()
    {
        var ids = HidReportDescriptor.FormatIds(Declared,
            [0xFF, 0x05, 0x2A, 0x00, 0x01, 0x05, 0x0F, 0x0A, 0x02, 0x03, 0x04, 0x06, 0x07, 0x08, 0x09, 0x0B, 0x0C, 0x0D, 0x0E]);
        Assert.Equal("00,01,02,03,04,05,06,07,08,09,0A,0B,0C,0D,0E,0F,2A,FF", ids);
    }

    [Fact]
    public void CollectReportIdsExtractsAsymmetricInputAndOutputReportIdsAtOffsetTwo()
    {
        // 模拟 Keychron TurboLink 8K (3434:D05A) 的 FFC1:0001：Input 声明 B4/B6，Output 声明 B3/B5。
        byte[] inputCaps = BuildRawCaps(0xB6, 0xB4);
        byte[] outputCaps = BuildRawCaps(0xB5, 0xB3);

        Span<bool> inSeen = stackalloc bool[256];
        Span<bool> outSeen = stackalloc bool[256];
        HidReportDescriptor.CollectReportIds(inputCaps, 2, inSeen);
        HidReportDescriptor.CollectReportIds(outputCaps, 2, outSeen);

        byte[] inIds = HidReportDescriptor.ToSortedIds(inSeen);
        byte[] outIds = HidReportDescriptor.ToSortedIds(outSeen);

        Assert.Equal("B4,B6", HidReportDescriptor.FormatIds(Declared, inIds));
        Assert.Equal("B3,B5", HidReportDescriptor.FormatIds(Declared, outIds));

        HidReportDescriptor.Require(0, 0xB4, "B4,B6", Declared, inIds);
        HidReportDescriptor.Require(1, 0xB3, "B3,B5", Declared, outIds);
        Assert.Equal(Absent, Assert.Throws<TransportException>(() =>
            HidReportDescriptor.Require(1, 0xB4, "B3,B5", Declared, outIds)).NativeCode);
    }

    [Fact]
    public void InvalidDescriptorCannotAuthorizeAnUnnumberedReport()
    {
        Assert.Null(HidReportDescriptor.FormatIds(InvalidDescriptor, []));
        var error = Assert.Throws<TransportException>(() => HidReportDescriptor.Require(2, 0, null, InvalidDescriptor, []));
        Assert.Equal(InvalidDescriptor, error.NativeCode);
    }

    [Fact]
    public void LosingAKnownIdInvalidatesTheCachedCollection()
    {
        var changed = Assert.Throws<TransportException>(() => HidReportDescriptor.Require(1, 0x0C, "03,0C", Declared, [0x03]));
        Assert.Equal(ReadIssue.Disconnected, changed.Issue);
        var missing = Assert.Throws<TransportException>(() => HidReportDescriptor.Require(1, 0x0C, "03,05", Declared, [0x03, 0x05]));
        Assert.Equal(ReadIssue.IoError, missing.Issue);
        Assert.Equal(Absent, missing.NativeCode);
    }

    [Fact]
    public void OnlyTheUnnumberedReportMayUseAnEntirelyRawDescriptor()
    {
        Assert.Equal("00(raw)", HidReportDescriptor.FormatIds(Declared, []));
        HidReportDescriptor.Require(2, 0, null, Declared, []);
        Assert.Equal(Absent, Assert.Throws<TransportException>(() => HidReportDescriptor.Require(2, 5, null, Declared, [])).NativeCode);

        byte[] numbered = [0xFF];
        Assert.Equal(Absent, Assert.Throws<TransportException>(() => HidReportDescriptor.Require(2, 0, null, Declared, numbered)).NativeCode);
        HidReportDescriptor.Require(2, 0xFF, null, Declared, numbered);
    }

    private static byte[] BuildRawCaps(params byte[] reportIds)
    {
        var buffer = new byte[reportIds.Length * HidReportDescriptor.CapStructSize];
        for (int i = 0; i < reportIds.Length; i++)
            buffer[i * HidReportDescriptor.CapStructSize + HidReportDescriptor.CapReportIdOffset] = reportIds[i];
        return buffer;
    }
}
