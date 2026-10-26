using Decklet.Core.Parsing;
using Xunit;

namespace Decklet.Core.Tests;

public class HotkeyParserTests
{
    [Theory]
    [InlineData("Ctrl+;", 0x2, 0xBA)]
    [InlineData("ctrl + a", 0x2, 0x41)]
    [InlineData("Ctrl+Alt+Delete", 0x2 | 0x1, 0x2E)]
    [InlineData("Alt+F4", 0x1, 0x73)]
    [InlineData("Ctrl+Shift+P", 0x2 | 0x4, 0x50)]
    [InlineData("Win+D", 0x8, 0x44)]
    [InlineData("Ctrl+`", 0x2, 0xC0)]
    public void Parses_Valid_Hotkeys(string text, uint expectedMods, uint expectedVk)
    {
        Assert.True(HotkeyParser.TryParse(text, out var hk));
        Assert.Equal(expectedMods, hk.Modifiers);
        Assert.Equal(expectedVk, hk.VirtualKey);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    [InlineData("A")]          // 缺修饰键
    [InlineData("Ctrl")]       // 缺主键
    [InlineData("Ctrl+")]      // 空主键
    [InlineData("Foo+Bar")]    // 未知键名
    [InlineData("A+Ctrl")]     // 修饰键必须在主键前
    public void Rejects_Invalid_Hotkeys(string? text)
    {
        Assert.False(HotkeyParser.TryParse(text, out _));
    }
}
