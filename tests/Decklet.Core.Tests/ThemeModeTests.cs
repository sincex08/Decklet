using Decklet.Core.Models;
using Xunit;

namespace Decklet.Core.Tests;

public class UiThemeTests
{
    [Theory]
    [InlineData(null, UiTheme.System)]
    [InlineData("", UiTheme.System)]
    [InlineData("system", UiTheme.System)]
    [InlineData("dark", UiTheme.Dark)]
    [InlineData("DARK", UiTheme.Dark)]
    [InlineData("light", UiTheme.Light)]
    [InlineData(" Light ", UiTheme.Light)]
    [InlineData("whatever", UiTheme.System)]
    public void ParseHandlesAllInputs(string? value, UiTheme expected)
        => Assert.Equal(expected, UiThemeParser.Parse(value));

    [Fact]
    public void ToTextRoundTrips()
    {
        foreach (var mode in new[] { UiTheme.System, UiTheme.Dark, UiTheme.Light })
            Assert.Equal(mode, UiThemeParser.Parse(UiThemeParser.ToText(mode)));
    }
}
