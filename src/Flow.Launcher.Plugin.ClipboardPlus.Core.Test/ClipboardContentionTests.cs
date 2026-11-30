using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using Flow.Launcher.Plugin.ClipboardPlus.Core.Helpers;
using Xunit;

namespace Flow.Launcher.Plugin.ClipboardPlus.Core.Test;

public class ClipboardContentionTests
{
    [Fact]
    public void NativeTextIsNullTerminatedUnicode()
    {
        Assert.Equal(Encoding.Unicode.GetBytes("Synthetic \\ test Ω\0"), NativeClipboard.EncodeText("Synthetic \\ test Ω"));
    }

    [Fact]
    public void WrapsStandardPackedDibAsBmp()
    {
        var dib = new byte[44];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(dib, 40);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(4), 1);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(8), 1);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(dib.AsSpan(12), 1);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(dib.AsSpan(14), 24);
        var bmp = NativeClipboard.WrapDib(dib);
        Assert.Equal((byte)'B', bmp[0]);
        Assert.Equal((byte)'M', bmp[1]);
        Assert.Equal(54u, System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bmp.AsSpan(10)));
        Assert.Equal(dib, bmp[14..]);
    }

    [Fact]
    public void RejectsTruncatedDib()
    {
        Assert.Throws<FormatException>(() => NativeClipboard.WrapDib(new byte[4]));
    }

    [Fact]
    public async Task RetriesBusyClipboardAndReturnsExpectedData()
    {
        int calls = 0;
        var result = await NativeClipboard.ReadWithRetryAsync<string>(() =>
        {
            if (++calls < 3) throw new COMException("Synthetic contention", NativeClipboard.CantOpen);
            return Task.FromResult<string?>("synthetic");
        }, () => 7, 7, delayMs: 0);
        Assert.Equal("synthetic", result);
        Assert.Equal(3, calls);
    }

    [Fact]
    public async Task DoesNotReturnDataFromNewClipboardGeneration()
    {
        uint sequence = 7;
        var result = await NativeClipboard.ReadWithRetryAsync<string>(() =>
        {
            sequence++;
            return Task.FromResult<string?>("new data");
        }, () => sequence, 7, delayMs: 0);
        Assert.Null(result);
    }

    [Fact]
    public async Task StopsAfterBoundedAttempts()
    {
        int calls = 0;
        var result = await NativeClipboard.ReadWithRetryAsync<string>(() =>
        {
            calls++;
            return Task.FromResult<string?>(null);
        }, () => 7, 7, attempts: 3, delayMs: 0);
        Assert.Null(result);
        Assert.Equal(3, calls);
    }
}
