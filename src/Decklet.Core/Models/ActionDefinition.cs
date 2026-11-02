namespace Decklet.Core.Models;

public enum ActionType
{
    OpenUrl,
    OpenFile,
    LaunchApp,
    RunCommand,
    SendKeys,
    PowerShell,
    OpenTerminal
}

/// <summary>
/// 动作定义。存储为 actions/&lt;id&gt;/action.json，params 内容按 Type 解释，
/// 各类型参数见 SPEC.md 附录。
/// </summary>
public sealed class ActionDefinition
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";

    /// <summary>槽位图标，v0.1 为 emoji/单字符。</summary>
    public string Icon { get; set; } = "⚡";

    public string? Description { get; set; }

    public ActionType Type { get; set; } = ActionType.OpenUrl;

    public Dictionary<string, string> Params { get; set; } = new();
}
