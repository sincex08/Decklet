using Decklet.Core.Data;
using Decklet.Core.Models;
using Xunit;

namespace Decklet.Core.Tests;

/// <summary>
/// 种子升级机制（ConfigStore.UpgradeSceneSeed）：
/// 旧版 scenes.json（无 seedVersion）→ 一次性补入缺失的内置动作到默认场景；
/// 已是当前版本的文件视为用户自有配置，永不改动。
/// </summary>
public class SeedUpgradeTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "decklet-tests-" + Guid.NewGuid().ToString("N")[..8]);

    private ConfigStore Store() => new(_root);

    [Fact]
    public void Old_File_Without_SeedVersion_Gets_Builtin_Actions_Merged()
    {
        var store = Store();
        File.WriteAllText(store.ScenesFile,
            """
            {
              "version": 1,
              "scenes": [
                { "id": "global", "name": "全局", "match": { "processNames": [] }, "actions": ["open-downloads"] },
                { "id": "mine", "name": "自定义", "match": { "processNames": ["devenv"] }, "actions": ["open-github"] }
              ]
            }
            """);

        _ = store.LoadAll();

        var reloaded = ConfigStore.Load<SceneConfigFile>(store.ScenesFile)!;
        Assert.Equal(SeedData.Version, reloaded.SeedVersion);

        var global = reloaded.Scenes.Single(s => s.Id == "global");
        Assert.Equal("open-downloads", global.Actions[0]);          // 原有动作保持原位
        Assert.Contains("open-cmd", global.Actions);                // 新内置动作补入
        Assert.Contains("open-powershell-admin", global.Actions);

        var mine = reloaded.Scenes.Single(s => s.Id == "mine");     // 用户场景不动
        Assert.Single(mine.Actions, "open-github");
    }

    [Fact]
    public void Upgrade_Is_Idempotent()
    {
        var store = Store();
        File.WriteAllText(store.ScenesFile,
            """{"version":1,"scenes":[{"id":"global","name":"全局","match":{"processNames":[]},"actions":[]}]}""");

        _ = store.LoadAll();
        var afterFirst = ConfigStore.Load<SceneConfigFile>(store.ScenesFile)!;
        var count1 = afterFirst.Scenes.Single(s => s.Id == "global").Actions.Count;

        _ = store.LoadAll();
        var afterSecond = ConfigStore.Load<SceneConfigFile>(store.ScenesFile)!;
        var count2 = afterSecond.Scenes.Single(s => s.Id == "global").Actions.Count;

        Assert.Equal(SeedData.Version, afterSecond.SeedVersion);
        Assert.Equal(count1, count2);   // 第二次加载不再追加
    }

    [Fact]
    public void Current_Version_File_Is_Never_Touched()
    {
        var store = Store();
        File.WriteAllText(store.ScenesFile,
            $$"""{"version":1,"seedVersion":{{SeedData.Version}},"scenes":[{"id":"global","name":"全局","match":{"processNames":[]},"actions":["open-downloads"]}]}""");

        _ = store.LoadAll();

        var reloaded = ConfigStore.Load<SceneConfigFile>(store.ScenesFile)!;
        Assert.Single(reloaded.Scenes.Single(s => s.Id == "global").Actions, "open-downloads");
    }

    [Fact]
    public void Missing_Builtin_Action_Dirs_Are_Created_Event_With_Current_Version()
    {
        var store = Store();
        File.WriteAllText(store.ScenesFile,
            $$"""{"version":1,"seedVersion":{{SeedData.Version}},"scenes":[{"id":"global","name":"全局","match":{"processNames":[]},"actions":[]}]}""");

        _ = store.LoadAll();

        // 内置动作目录补种与 seedVersion 无关：缺哪个补哪个
        Assert.True(File.Exists(Path.Combine(store.ActionsDir, "open-cmd", "action.json")));
        Assert.True(File.Exists(Path.Combine(store.ActionsDir, "open-powershell-admin", "action.json")));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }
}
