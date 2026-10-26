using Decklet.Core.Data;
using Decklet.Core.Models;
using Xunit;

namespace Decklet.Core.Tests;

public class ConfigStoreTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "decklet-tests-" + Guid.NewGuid().ToString("N")[..8]);

    [Fact]
    public void First_Load_Seeds_All_Files()
    {
        var store = new ConfigStore(_root);
        var config = store.LoadAll();

        Assert.True(File.Exists(store.SettingsFile));
        Assert.True(File.Exists(store.ScenesFile));
        Assert.True(Directory.GetDirectories(store.ActionsDir).Length >= 10);

        Assert.Equal("Ctrl+;", config.Settings.Hotkey);
        Assert.Contains(config.Scenes.Scenes, s => s.Id == "global");
        Assert.Contains(config.Scenes.Scenes, s => s.Id == "browser");
        Assert.Contains(config.Actions.Keys, id => id == "open-downloads");
        Assert.Contains(config.Actions.Keys, id => id == "browser-reopen-tab");
    }

    [Fact]
    public void Seed_Action_Ids_Match_Scene_References()
    {
        var store = new ConfigStore(_root);
        var config = store.LoadAll();

        foreach (var scene in config.Scenes.Scenes)
            foreach (var actionId in scene.Actions)
                Assert.True(config.Actions.ContainsKey(actionId),
                    $"场景 {scene.Id} 引用的动作 {actionId} 不存在于种子数据");
    }

    [Fact]
    public void Save_And_Reload_Roundtrip()
    {
        var store = new ConfigStore(_root);
        store.LoadAll();   // 先播种

        var settings = new Settings { Hotkey = "Alt+Q" };
        ConfigStore.Save(store.SettingsFile, settings);

        var reloaded = ConfigStore.Load<Settings>(store.SettingsFile);
        Assert.NotNull(reloaded);
        Assert.Equal("Alt+Q", reloaded!.Hotkey);
    }

    [Fact]
    public void Corrupt_Settings_Falls_Back_To_Default()
    {
        var store = new ConfigStore(_root);
        store.LoadAll();
        File.WriteAllText(store.SettingsFile, "{ 这不是合法 JSON");

        var settings = ConfigStore.Load<Settings>(store.SettingsFile);
        Assert.Null(settings);   // 读失败返回 null，由调用方回落默认
    }

    [Fact]
    public void CamelCase_Handwritten_Files_Parse_Like_Readme_Teaches()
    {
        var store = new ConfigStore(_root);
        store.LoadAll();   // 建立目录结构

        // README 中的手编示例格式（camelCase 属性名）
        File.WriteAllText(store.SettingsFile,
            """{ "version": 1, "hotkey": "Ctrl+Q", "panel": { "columns": 4, "buttonSize": 72, "opacity": 0.9 } }""");
        Directory.CreateDirectory(Path.Combine(store.ActionsDir, "hand-made"));
        File.WriteAllText(Path.Combine(store.ActionsDir, "hand-made", "action.json"),
            """{ "id": "hand-made", "name": "手写动作", "icon": "✏", "type": "openUrl", "params": { "url": "https://example.com" } }""");

        var settings = ConfigStore.Load<Settings>(store.SettingsFile)!;
        Assert.Equal("Ctrl+Q", settings.Hotkey);
        Assert.Equal(4, settings.Panel.Columns);

        var action = ConfigStore.Load<ActionDefinition>(Path.Combine(store.ActionsDir, "hand-made", "action.json"))!;
        Assert.Equal("hand-made", action.Id);
        Assert.Equal(ActionType.OpenUrl, action.Type);
        Assert.Equal("https://example.com", action.Params["url"]);
    }

    [Fact]
    public void Legacy_PascalCase_Files_Still_Parse()
    {
        var store = new ConfigStore(_root);
        store.LoadAll();

        // 早期版本写出的 PascalCase 文件必须继续可读
        File.WriteAllText(store.SettingsFile,
            """{ "Version": 1, "Hotkey": "Alt+Z", "Panel": { "Columns": 8 } }""");
        var settings = ConfigStore.Load<Settings>(store.SettingsFile)!;
        Assert.Equal("Alt+Z", settings.Hotkey);
        Assert.Equal(8, settings.Panel.Columns);
    }

    [Fact]
    public void Save_Writes_CamelCase_Json()
    {
        var store = new ConfigStore(_root);
        store.LoadAll();

        ConfigStore.Save(store.SettingsFile, new Settings { Hotkey = "Ctrl+8" });
        var text = File.ReadAllText(store.SettingsFile);
        Assert.Contains("\"hotkey\"", text);   // 与 README 示例一致
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }
}
