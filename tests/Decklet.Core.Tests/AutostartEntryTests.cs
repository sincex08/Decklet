using Decklet.Core.Data;
using Xunit;

namespace Decklet.Core.Tests;

public class AutostartEntryTests
{
    private const string Exe = @"F:\Tools\Decklet\Decklet.exe";

    [Fact]
    public void FormatWrapsInQuotes()
        => Assert.Equal($"\"{Exe}\"", AutostartEntry.Format(Exe));

    [Theory]
    [InlineData($"\"{Exe}\"", Exe)]
    [InlineData(Exe, Exe)]
    [InlineData($"  \"{Exe}\"  ", Exe)]
    public void TryParsePathHandlesQuotesAndWhitespace(string value, string expected)
    {
        Assert.True(AutostartEntry.TryParsePath(value, out var path));
        Assert.Equal(expected, path);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\"\"")]
    public void TryParsePathRejectsEmpty(string? value)
        => Assert.False(AutostartEntry.TryParsePath(value, out _));

    [Fact]
    public void IsEnabledForMatchesCaseInsensitively()
    {
        Assert.True(AutostartEntry.IsEnabledFor($"\"{Exe}\"", @"f:\tools\decklet\decklet.exe"));
        Assert.True(AutostartEntry.IsEnabledFor(Exe, Exe));
    }

    [Fact]
    public void IsEnabledForFalseWhenMissingOrStalePath()
    {
        Assert.False(AutostartEntry.IsEnabledFor(null, Exe));
        Assert.False(AutostartEntry.IsEnabledFor("", Exe));
        // 便携模式移动过程序：注册表还指着旧路径 → 视为未对当前程序启用，触发校正
        Assert.False(AutostartEntry.IsEnabledFor("\"C:\\Old\\Decklet.exe\"", Exe));
    }
}
