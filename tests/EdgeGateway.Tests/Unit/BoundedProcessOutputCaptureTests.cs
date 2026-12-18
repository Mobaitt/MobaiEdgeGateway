using System.Text;
using EdgeGateway.Tests.Support;
using Xunit;

namespace EdgeGateway.Tests.Unit;

public sealed class BoundedProcessOutputCaptureTests
{
    [Fact]
    public async Task CapturesFirstLineAndOnlyRetainsBoundedOutputTail()
    {
        const string output = "signal-line-that-is-long\nsecond-line\nthird-line";
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(output));
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var capture = new BoundedProcessOutputCapture(reader, maximumCharacters: 12, maximumFirstLineCharacters: 8);

        await capture.Completion;

        Assert.Equal("signal-l", await capture.FirstLine);
        Assert.Equal(output[^12..], capture.Tail);
    }

    [Fact]
    public async Task ReportsEndOfStreamWhenProcessProducesNoSignal()
    {
        await using var stream = new MemoryStream();
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var capture = new BoundedProcessOutputCapture(reader);

        await capture.Completion;

        Assert.Null(await capture.FirstLine);
        Assert.Equal(string.Empty, capture.Tail);
    }
}
