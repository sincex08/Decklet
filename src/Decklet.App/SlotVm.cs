using Decklet.Core.Models;

namespace Decklet.App;

/// <summary>面板槽位的展示模型。</summary>
public sealed class SlotVm
{
    public SlotVm(int number, ActionDefinition action)
    {
        Number = number.ToString();
        Action = action;
        Icon = string.IsNullOrWhiteSpace(action.Icon) ? "⚡" : action.Icon;
        Label = action.Name;
        Tooltip = BuildTooltip(action);
    }

    public string Number { get; }
    public string Icon { get; }
    public string Label { get; }
    public string Tooltip { get; }
    public ActionDefinition Action { get; }

    private static string BuildTooltip(ActionDefinition d)
    {
        var type = d.Type switch
        {
            ActionType.OpenUrl => "打开网址",
            ActionType.OpenFile => "打开文件/文件夹",
            ActionType.LaunchApp => "启动程序",
            ActionType.RunCommand => "执行命令",
            ActionType.SendKeys => "发送按键",
            ActionType.PowerShell => "PowerShell",
            _ => d.Type.ToString()
        };
        return $"{d.Name}  [{type}]" + (string.IsNullOrWhiteSpace(d.Description) ? "" : $"\n{d.Description}");
    }
}
