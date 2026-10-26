namespace Decklet.Core.Models;

public sealed class SceneConfigFile
{
    public int Version { get; set; } = 1;

    /// <summary>
    /// 内置种子版本快照。缺失（旧文件）或低于 SeedData.Version 时，
    /// 加载会一次性补入新内置动作并写入当前版本；≥ 当前版本则视为用户自有配置，永不动。
    /// </summary>
    public int SeedVersion { get; set; }

    public List<Scene> Scenes { get; set; } = new();
}

public sealed class Scene
{
    public string Id { get; set; } = "";

    /// <summary>显示名，如"浏览器"。</summary>
    public string Name { get; set; } = "";

    public SceneMatch Match { get; set; } = new();

    /// <summary>动作 id 的有序卡组，即面板槽位顺序。</summary>
    public List<string> Actions { get; set; } = new();
}

public sealed class SceneMatch
{
    /// <summary>
    /// 进程名列表（大小写不敏感，带不带 .exe 均可）。
    /// 空列表 = 默认场景：所有未命中的前台进程都回落到它。
    /// </summary>
    public List<string> ProcessNames { get; set; } = new();
}
