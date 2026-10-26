using Decklet.Core.Parsing;
using Xunit;

namespace Decklet.Core.Tests;

public class SendKeysParserTests
{
    [Fact]
    public void Parses_Combo_With_Modifiers()
    {
        Assert.True(SendKeysParser.TryParse("Ctrl+Shift+T", out var combo));
        Assert.Equal(0x54u, combo.VirtualKey);
        Assert.Contains(0x11u, combo.ModifierVks);
        Assert.Contains(0x10u, combo.ModifierVks);
        Assert.Equal(2, combo.ModifierVks.Length);
    }

    [Fact]
    public void Parses_Alt_Arrow()
    {
        Assert.True(SendKeysParser.TryParse("Alt+Up", out var combo));
        Assert.Equal(0x26u, combo.VirtualKey);
        Assert.Single(combo.ModifierVks, 0x12u);
    }

    [Fact]
    public void Allows_Bare_Function_Key()
    {
        Assert.True(SendKeysParser.TryParse("F5", out var combo));
        Assert.Equal(0x74u, combo.VirtualKey);
        Assert.Empty(combo.ModifierVks);
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("Ctrl+Shift")]     // 只有修饰键
    [InlineData("A+B")]            // 两个主键
    [InlineData("NoSuchKey")]
    public void Rejects_Invalid(string? text)
    {
        Assert.False(SendKeysParser.TryParse(text, out _));
    }
}
