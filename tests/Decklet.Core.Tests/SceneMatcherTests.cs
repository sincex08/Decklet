using Decklet.Core.Models;
using Decklet.Core.Matching;
using Xunit;

namespace Decklet.Core.Tests;

public class SceneMatcherTests
{
    private static List<Scene> SampleScenes() =>
    [
        new Scene
        {
            Id = "browser", Name = "浏览器",
            Match = new SceneMatch { ProcessNames = ["chrome.exe", "msedge.exe"] },
        },
        new Scene
        {
            Id = "global", Name = "全局",
            Match = new SceneMatch { ProcessNames = [] },
        }
    ];

    [Theory]
    [InlineData("chrome")]
    [InlineData("chrome.exe")]
    [InlineData("CHROME.EXE")]
    public void Matches_Process_Case_Insensitive(string rule)
    {
        var scenes = SampleScenes();
        scenes[0].Match.ProcessNames = [rule];
        Assert.Equal("browser", SceneMatcher.Match(scenes, "chrome")!.Id);
    }

    [Fact]
    public void Falls_Back_To_Default_Scene()
    {
        var scenes = SampleScenes();
        Assert.Equal("global", SceneMatcher.Match(scenes, "devenv")!.Id);
        Assert.Equal("global", SceneMatcher.Match(scenes, "")!.Id);
        Assert.Equal("global", SceneMatcher.Match(scenes, null)!.Id);
    }

    [Fact]
    public void Returns_Null_When_No_Default_Scene()
    {
        var scenes = SampleScenes();
        scenes.RemoveAt(1);
        Assert.Null(SceneMatcher.Match(scenes, "devenv"));
        Assert.Equal("browser", SceneMatcher.Match(scenes, "msedge")!.Id);
    }

    [Fact]
    public void First_Match_Wins_In_Order()
    {
        var scenes = SampleScenes();
        scenes.Insert(0, new Scene
        {
            Id = "canary",
            Match = new SceneMatch { ProcessNames = ["chrome"] },
        });
        Assert.Equal("canary", SceneMatcher.Match(scenes, "chrome")!.Id);
    }

    [Fact]
    public void Normalize_Strips_Exe_Suffix()
    {
        Assert.Equal("chrome", SceneMatcher.Normalize("Chrome.EXE"));
        Assert.Equal("", SceneMatcher.Normalize(null));
    }
}
