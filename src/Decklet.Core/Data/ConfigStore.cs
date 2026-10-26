using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Decklet.Core.Logging;
using Decklet.Core.Models;

namespace Decklet.Core.Data;

public static class Json
{
    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        // 写出 camelCase（与 README 手编示例一致）；读取大小写不敏感（兼容旧 PascalCase 文件）
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        // 中文与 emoji 直接原样写入，保证手工编辑可读
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };
}

/// <summary>
/// 配置存储：settings.json / scenes.json / actions/&lt;id&gt;/action.json。
/// 读取容错（坏文件回落默认并记日志），写入原子（临时文件替换）。
/// </summary>
public sealed class ConfigStore
{
    public ConfigStore(string root)
    {
        Root = root;
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(ActionsDir);
    }

    public string Root { get; }
    public string SettingsFile => Path.Combine(Root, "settings.json");
    public string ScenesFile => Path.Combine(Root, "scenes.json");
    public string ActionsDir => Path.Combine(Root, "actions");

    public AppConfig LoadAll()
    {
        SeedIfMissing();

        var settings = Load<Settings>(SettingsFile) ?? new Settings();
        var scenes = Load<SceneConfigFile>(ScenesFile) ?? SeedData.Scenes();
        var actions = LoadActions();

        return new AppConfig(settings, scenes, actions);
    }

    public void SeedIfMissing()
    {
        try
        {
            if (!File.Exists(SettingsFile))
                Save(SettingsFile, SeedData.Settings());
            if (!File.Exists(ScenesFile))
                Save(ScenesFile, SeedData.Scenes());
            else
                UpgradeSceneSeed();
            // 无论配置多老，内置动作目录缺哪个补哪个（不覆盖已有修改）
            SeedData.EnsureActionFiles(ActionsDir, Save);
        }
        catch (Exception ex)
        {
            Log.Error("种子配置写入失败", ex);
        }
    }

    /// <summary>
    /// 种子升级（一次性）：旧版本场景文件把缺失的内置动作补进默认场景，然后标记为当前种子版本；
    /// 已是当前版本的文件视为用户自有配置，永不改动。
    /// </summary>
    private void UpgradeSceneSeed()
    {
        var scenes = Load<SceneConfigFile>(ScenesFile);
        if (scenes is null || scenes.SeedVersion >= SeedData.Version)
            return;

        var referenced = scenes.Scenes
            .SelectMany(s => s.Actions)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var missing = SeedData.Actions()
            .Where(a => !referenced.Contains(a.Id))
            .Select(a => a.Id)
            .ToList();

        if (missing.Count > 0)
        {
            var def = scenes.Scenes.FirstOrDefault(s => s.Match is null || s.Match.ProcessNames.Count == 0);
            if (def is null)
            {
                def = new Scene { Id = "global", Name = "全局", Match = new SceneMatch() };
                scenes.Scenes.Add(def);
            }
            def.Actions.AddRange(missing);
        }

        scenes.SeedVersion = SeedData.Version;
        Save(ScenesFile, scenes);
        Log.Info($"场景配置已升级到种子 v{SeedData.Version}" +
                 (missing.Count > 0 ? $"，默认场景补入动作: {string.Join(", ", missing)}" : "（无新增动作）"));
    }

    private Dictionary<string, ActionDefinition> LoadActions()
    {
        var dict = new Dictionary<string, ActionDefinition>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(ActionsDir))
            return dict;

        foreach (var dir in Directory.GetDirectories(ActionsDir))
        {
            var file = Path.Combine(dir, "action.json");
            if (!File.Exists(file))
                continue;
            try
            {
                var def = JsonSerializer.Deserialize<ActionDefinition>(File.ReadAllText(file), Json.Options);
                if (def is { Id.Length: > 0 })
                    dict[def.Id] = def;
                else
                    Log.Warn($"动作文件缺少 id: {file}");
            }
            catch (Exception ex)
            {
                Log.Error($"动作文件解析失败: {file}", ex);
            }
        }
        return dict;
    }

    /// <summary>动作文件夹内文件（如 script.ps1）的解析基准目录。</summary>
    public string GetActionDir(string actionId) => Path.Combine(ActionsDir, actionId);

    public static T? Load<T>(string file) where T : class
    {
        try
        {
            if (!File.Exists(file)) return null;
            return JsonSerializer.Deserialize<T>(File.ReadAllText(file), Json.Options);
        }
        catch (Exception ex)
        {
            Log.Error($"配置读取失败: {file}", ex);
            return null;
        }
    }

    public static void Save(string file, object value)
    {
        var json = JsonSerializer.Serialize(value, Json.Options);
        var tmp = file + ".tmp";
        File.WriteAllText(tmp, json);
        File.Move(tmp, file, overwrite: true);
    }
}
