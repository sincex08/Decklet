using Xunit;
using Decklet.Core;

namespace Decklet.Core.Tests;

public class KeyMapTests
{
    [Theory]
    [InlineData("A", 0x41)]
    [InlineData("a", 0x41)]
    [InlineData("F1", 0x70)]
    [InlineData(";", 0xBA)]
    [InlineData("Up", 0x26)]
    [InlineData("Space", 0x20)]
    [InlineData("Enter", 0x0D)]
    public void Get_ReturnsCorrectVk(string key, int expectedVk)
    {
        Assert.Equal(expectedVk, KeyMap.Get(key));
    }

    [Theory]
    [InlineData("A", 0x41)]
    [InlineData("F1", 0x70)]
    [InlineData(";", 0xBA)]
    [InlineData("Up", 0x26)]
    public void TryGet_KnownKey_ReturnsTrue(string key, int expectedVk)
    {
        var result = KeyMap.TryGet(key, out var vk);

        Assert.True(result);
        Assert.Equal(expectedVk, vk);
    }

    [Fact]
    public void TryGet_UnknownKey_ReturnsFalse()
    {
        var result = KeyMap.TryGet("NotAKey", out var vk);

        Assert.False(result);
        Assert.Equal(0, vk);
    }

    [Fact]
    public void Get_UnknownKey_ReturnsZero()
    {
        Assert.Equal(0, KeyMap.Get("NotAKey"));
    }

    [Theory]
    [InlineData("A")]
    [InlineData("F1")]
    [InlineData(";")]
    [InlineData("Up")]
    public void Contains_KnownKey_ReturnsTrue(string key)
    {
        Assert.True(KeyMap.Contains(key));
    }

    [Fact]
    public void Contains_UnknownKey_ReturnsFalse()
    {
        Assert.False(KeyMap.Contains("NotAKey"));
    }
}
