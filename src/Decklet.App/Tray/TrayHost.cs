using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using Decklet.Core.Logging;
using WinForms = System.Windows.Forms;

namespace Decklet.App.Tray;

/// <summary>
/// 系统托盘（WinForms NotifyIcon，ADR D2）。图标运行时绘制，不打包资源。
/// </summary>
public sealed class TrayHost : IDisposable
{
    private readonly WinForms.NotifyIcon _icon;
    private readonly WinForms.ContextMenuStrip _menu;

    public TrayHost(Action exit, Action showPanel, Action reloadConfig, Action showSettings, string dataRoot)
    {
        _menu = new WinForms.ContextMenuStrip();
        _menu.Items.Add("设置…", null, (_, _) => showSettings());
        _menu.Items.Add("显示面板", null, (_, _) => showPanel());
        _menu.Items.Add("打开数据文件夹", null, (_, _) => OpenFolder(dataRoot));
        _menu.Items.Add("重新加载配置", null, (_, _) => reloadConfig());
        _menu.Items.Add(new WinForms.ToolStripSeparator());
        _menu.Items.Add("退出", null, (_, _) => exit());

        _icon = new WinForms.NotifyIcon
        {
            Text = "Decklet 快板",
            ContextMenuStrip = _menu,
            Icon = CreateIcon(),
            Visible = true,
        };
        _icon.DoubleClick += (_, _) => showPanel();
    }

    public void Notify(string title, string message) =>
        _icon.ShowBalloonTip(4000, title, message, WinForms.ToolTipIcon.Info);

    private static void OpenFolder(string path)
    {
        try { Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true }); }
        catch (Exception ex) { Log.Error("打开数据文件夹失败", ex); }
    }

    private static Icon CreateIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;

        var r = 7f;
        var rect = new RectangleF(1, 1, 30, 30);
        using var path = new GraphicsPath();
        path.AddArc(rect.X, rect.Y, r * 2, r * 2, 180, 90);
        path.AddArc(rect.Right - r * 2, rect.Y, r * 2, r * 2, 270, 90);
        path.AddArc(rect.Right - r * 2, rect.Bottom - r * 2, r * 2, r * 2, 0, 90);
        path.AddArc(rect.X, rect.Bottom - r * 2, r * 2, r * 2, 90, 90);
        path.CloseFigure();

        using var bg = new SolidBrush(System.Drawing.Color.FromArgb(88, 120, 246));
        g.FillPath(bg, path);

        using var font = new Font("Microsoft YaHei UI", 13f, FontStyle.Bold, GraphicsUnit.Pixel);
        var size = g.MeasureString("快", font);
        g.DrawString("快", font, Brushes.White,
            (32 - size.Width) / 2f, (32 - size.Height) / 2f - 1f);

        return Icon.FromHandle(bmp.GetHicon());
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
        _menu.Dispose();
    }
}
