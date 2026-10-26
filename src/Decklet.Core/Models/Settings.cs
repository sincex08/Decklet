namespace Decklet.Core.Models;

public sealed class Settings
{
    public int Version { get; set; } = 1;

    /// <summary>全局唤起快捷键，如 "Ctrl+;"。修饰键 Ctrl/Alt/Shift/Win + 键名。</summary>
    public string Hotkey { get; set; } = "Ctrl+;";

    /// <summary>设置界面主题：system（跟随系统）/ dark / light。</summary>
    public string Theme { get; set; } = "system";

    public PanelSettings Panel { get; set; } = new();
}

public sealed class PanelSettings
{
    /// <summary>面板槽位列数（行数随动作数量自动增长）。</summary>
    public int Columns { get; set; } = 6;

    /// <summary>槽位按钮边长（DIP）。</summary>
    public int ButtonSize { get; set; } = 80;

    /// <summary>面板不透明度 0.0-1.0。</summary>
    public double Opacity { get; set; } = 0.97;
}
