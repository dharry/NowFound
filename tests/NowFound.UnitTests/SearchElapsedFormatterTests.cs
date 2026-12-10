using NowFound.Web.Services;

namespace NowFound.UnitTests;

public sealed class SearchElapsedFormatterTests
{
    [Theory]
    [InlineData(0, "0.00")]
    [InlineData(420, "0.42")]
    [InlineData(999, "1.00")]
    [InlineData(1000, "1.0")]
    [InlineData(3140, "3.1")]
    public void Format_UsesTwoDecimalsUnderOneSecond_AndOneDecimalOtherwise(int milliseconds, string expected)
    {
        Assert.Equal(expected, SearchElapsedFormatter.Format(TimeSpan.FromMilliseconds(milliseconds)));
    }
}
