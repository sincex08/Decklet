using Decklet.Core.Models;

namespace Decklet.Core.Data;

/// <summary>
/// 首次运行的示例配置：让用户装完即可上手体验，同时充当各动作类型的活文档。
/// SeedVersion 用于配置升级：低于当前版本的场景文件会被一次性补入新内置动作（见 ConfigStore）。
/// </summary>
public static class SeedData
{
    /// <summary>内置种子版本。新增内置动作时 +1，并在 Scenes() 默认场景中引用。</summary>
    public const int Version = 2;

    public static Settings Settings() => new();

    public static SceneConfigFile Scenes() => new()
    {
        Version = 1,
        SeedVersion = Version,
        Scenes =
        [
            new Scene
            {
                Id = "browser", Name = "浏览器",
                Match = new SceneMatch { ProcessNames = ["chrome.exe", "msedge.exe", "firefox.exe"] },
                Actions = ["browser-reopen-tab", "browser-new-tab", "open-downloads", "open-github"]
            },
            new Scene
            {
                Id = "explorer", Name = "资源管理器",
                Match = new SceneMatch { ProcessNames = ["explorer.exe", "pulse.exe"] },
                Actions = ["explorer-up", "explorer-new-folder", "open-downloads"]
            },
            new Scene
            {
                Id = "global", Name = "全局",
                Match = new SceneMatch { ProcessNames = [] },   // 空匹配表 = 默认场景
                Actions =
                [
                    "open-cmd", "open-powershell", "open-cmd-admin", "open-powershell-admin",
                    "open-downloads", "open-github", "launch-notepad", "launch-taskmgr",
                    "datetime-to-clipboard", "clip-clear", "lock-screen"
                ]
            }
        ]
    };

    public static List<ActionDefinition> Actions() =>
    [
        new()
        {
            Id = "open-cmd", Name = "CMD 终端", Icon = "CMD", Type = ActionType.LaunchApp,
            Params = new() { ["path"] = "cmd.exe" }
        },
        new()
        {
            Id = "open-cmd-admin", Name = "CMD（管理员）", Icon = "CMD", Type = ActionType.LaunchApp,
            Description = "以管理员身份打开（弹 UAC 确认）",
            Params = new() { ["path"] = "cmd.exe", ["elevated"] = "true" }
        },
        new()
        {
            Id = "open-powershell", Name = "PowerShell", Icon = "PS", Type = ActionType.LaunchApp,
            Params = new() { ["path"] = "powershell.exe" }
        },
        new()
        {
            Id = "open-powershell-admin", Name = "PowerShell（管理员）", Icon = "PS", Type = ActionType.LaunchApp,
            Description = "以管理员身份打开（弹 UAC 确认）",
            Params = new() { ["path"] = "powershell.exe", ["elevated"] = "true" }
        },
        new()
        {
            Id = "open-downloads", Name = "下载文件夹", Icon = "⬇", Type = ActionType.OpenFile,
            Description = "打开当前用户的下载文件夹",
            Params = new() { ["path"] = "%USERPROFILE%\\Downloads" }
        },
        new()
        {
            Id = "open-github", Name = "GitHub", Icon = "🌐", Type = ActionType.OpenUrl,
            Params = new() { ["url"] = "https://github.com" }
        },
        new()
        {
            Id = "launch-notepad", Name = "记事本", Icon = "📝", Type = ActionType.LaunchApp,
            Params = new() { ["path"] = "notepad.exe" }
        },
        new()
        {
            Id = "launch-taskmgr", Name = "任务管理器", Icon = "🖥", Type = ActionType.LaunchApp,
            Params = new() { ["path"] = "taskmgr.exe" }
        },
        new()
        {
            Id = "lock-screen", Name = "锁定电脑", Icon = "🔒", Type = ActionType.RunCommand,
            Description = "立即锁定工作站",
            Params = new() { ["path"] = "rundll32.exe", ["args"] = "user32.dll,LockWorkStation" }
        },
        new()
        {
            Id = "datetime-to-clipboard", Name = "时间→剪贴板", Icon = "🕒", Type = ActionType.PowerShell,
            Description = "把当前时间 yyyy-MM-dd HH:mm:ss 复制到剪贴板",
            Params = new() { ["script"] = "Get-Date -Format 'yyyy-MM-dd HH:mm:ss' | Set-Clipboard" }
        },
        new()
        {
            Id = "clip-clear", Name = "清空剪贴板", Icon = "🧹", Type = ActionType.PowerShell,
            Params = new() { ["script"] = "Set-Clipboard -Value ''" }
        },
        new()
        {
            Id = "browser-reopen-tab", Name = "恢复关闭标签", Icon = "🔄", Type = ActionType.SendKeys,
            Description = "向浏览器发送 Ctrl+Shift+T",
            Params = new() { ["keys"] = "Ctrl+Shift+T" }
        },
        new()
        {
            Id = "browser-new-tab", Name = "新建标签页", Icon = "➕", Type = ActionType.SendKeys,
            Params = new() { ["keys"] = "Ctrl+T" }
        },
        new()
        {
            Id = "explorer-up", Name = "返回上级", Icon = "⬆", Type = ActionType.SendKeys,
            Description = "向资源管理器发送 Alt+↑",
            Params = new() { ["keys"] = "Alt+Up" }
        },
        new()
        {
            Id = "explorer-new-folder", Name = "新建文件夹", Icon = "📁", Type = ActionType.SendKeys,
            Params = new() { ["keys"] = "Ctrl+Shift+N" }
        }
    ];

    /// <summary>
    /// 确保内置动作文件存在：只补缺失的目录，绝不覆盖用户已修改的动作。
    /// </summary>
    public static void EnsureActionFiles(string actionsDir, Action<string, object> save)
    {
        foreach (var action in Actions())
        {
            var dir = Path.Combine(actionsDir, action.Id);
            if (Directory.Exists(dir)) continue;
            Directory.CreateDirectory(dir);
            save(Path.Combine(dir, "action.json"), action);
        }
    }
}
