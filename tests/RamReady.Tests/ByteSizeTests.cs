using RamReady.Core;

namespace RamReady.Tests;

public class ByteSizeTests
{
    [Theory]
    [InlineData("16GB", 16UL << 30)]
    [InlineData("16GiB", 16UL << 30)]
    [InlineData("512mb", 512UL << 20)]
    [InlineData("1.5GB", 3UL << 29)]
    public void 接受有單位的大小(string text, ulong expected)
    {
        Assert.True(ByteSize.TryParse(text, out var bytes));
        Assert.Equal(expected, bytes);
    }

    [Theory]
    [InlineData("16")]
    [InlineData("-1GB")]
    [InlineData("GB")]
    [InlineData("1,5GB")]
    [InlineData("99999999999TB")]
    [InlineData("")]
    public void 拒絕無單位或不合理的大小(string text) => Assert.False(ByteSize.TryParse(text, out _));
}
