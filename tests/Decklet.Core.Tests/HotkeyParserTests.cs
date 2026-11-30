using Xunit;
using Decklet.Core;

namespace Decklet.Core.Tests;

public class HotkeyParserTests
{
    [Fact]
    public void Parse_CtrlSemicolon()
    {
        var result = HotkeyParser.TryParse("Ctrl+;", out var combo);

        Assert.True(result);
        Assert.NotNull(combo);
        Assert.Single(combo.Modifiers);
        Assert.Contains("Ctrl", combo.Modifiers);
        Assert.Equal(";", combo.Key);
    }

    [Fact]
    public void Parse_AltF4()
    {
        var result = HotkeyParser.TryParse("Alt+F4", out var combo);

        Assert.True(result);
        Assert.NotNull(combo);
        Assert.Single(combo.Modifiers);
        Assert.Contains("Alt", combo.Modifiers);
        Assert.Equal("F4", combo.Key);
    }

    [Fact]
    public void Parse_CtrlShiftT()
    {
        var result = HotkeyParser.TryParse("Ctrl+Shift+T", out var combo);

        Assert.True(result);
        Assert.NotNull(combo);
        Assert.Equal(2, combo.Modifiers.Count);
        Assert.Contains("Ctrl", combo.Modifiers);
        Assert.Contains("Shift", combo.Modifiers);
        Assert.Equal("T", combo.Key);
    }

    [Fact]
    public void Parse_WinE()
    {
        var result = HotkeyParser.TryParse("Win+E", out var combo);

        Assert.True(result);
        Assert.NotNull(combo);
        Assert.Single(combo.Modifiers);
        Assert.Contains("Win", combo.Modifiers);
        Assert.Equal("E", combo.Key);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    [InlineData("Ctrl+")]
    [InlineData("+")]
    [InlineData("Ctrl+Alt+")]
    public void Parse_Invalid_ReturnsFalse(string? input)
    {
        var result = HotkeyParser.TryParse(input!, out var combo);

        Assert.False(result);
        Assert.Null(combo);
    }
}
