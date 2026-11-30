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
