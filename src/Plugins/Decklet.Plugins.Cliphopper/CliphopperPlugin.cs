using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Decklet.Contracts;
using Decklet.Contracts.Wpf;
using Decklet.Services.Cliphopper;

namespace Decklet.Plugins.Cliphopper;

/// <summary>
/// 蓝牙剪贴板插件。把原本内置于宿主的收发服务、面板动作和设置界面整体装进一个独立插件：
/// 插件启用时启动常驻蓝牙服务，停用时立即断开并释放剪贴板监听。
/// </summary>
public sealed class CliphopperPlugin : IDeckletPlugin, IDeckletBackgroundService, IPluginSettingsViewProvider, IDeckletPluginShutdown
{
    private IPluginContext? _context;
    private ClipHopperService? _service;
    private IDeckletLogger? _logger;

    public PluginMetadata Metadata { get; } = new(
        Id: "decklet.cliphopper",
        Name: "蓝牙剪贴板",
        Version: typeof(CliphopperPlugin).Assembly.GetName().Version?.ToString(3) ?? "1.0.0",
        Author: "Decklet",
        Description: "在两台 Windows 设备间通过蓝牙同步剪贴板文本、图片与文件，支持设备配对与自动重连。",
        MinHostVersion: "1.0.3",
        Permissions: new[] { "clipboard.read", "clipboard.write", "network.bluetooth", "files.read", "files.write" });

    public void Initialize(IPluginContext context)
    {
        _context = context;
        _logger = context.Logger;

        var environment = context.Host as IPluginHostEnvironment;
        var dataDirectory = environment?.DataDirectory
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Decklet");

        _service = new ClipHopperService(
            dataDirectory,
            context.Logger,
            (title, message) => _ = NotifyAsync(context, title, message));
        _service.AppVersion = environment?.HostVersion?.ToString(3) ?? "1.0.3";

        context.RegisterAction(new SendFilesAction(_service));
        context.RegisterAction(new OpenReceiveFolderAction(_service));

        context.Logger.Info($"[cliphopper.plugin] 已加载蓝牙剪贴板插件 {Metadata.Version}，数据目录：{dataDirectory}");
    }

    private static async Task NotifyAsync(IPluginContext context, string title, string message)
    {
        try
        {
            await context.Host.ShowNotificationAsync(title, message).ConfigureAwait(false);
        }
        catch
        {
            // 通知失败不影响同步服务本身。
        }
    }

    public async Task StartAsync(CancellationToken stoppingToken)
    {
        if (_service is null) return;
        try
        {
            await _service.StartAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger?.Error("[cliphopper.plugin] 启动蓝牙剪贴板服务时发生异常。", ex);
        }
    }

    public async Task StopAsync()
    {
        if (_service is null) return;
        try
        {
            await _service.StopAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger?.Warn($"[cliphopper.plugin] 停止服务时发生异常：{ex.Message}");
        }
    }

    public UIElement CreateSettingsView(IHostServices host)
    {
        if (_service is null)
            throw new InvalidOperationException("蓝牙剪贴板服务尚未初始化。");

        return new CliphopperSettingsView(_service, host, _logger ?? host.Logger);
    }

    public void Shutdown()
    {
        try
        {
            _service?.Dispose();
        }
        catch
        {
            // 卸载阶段不再抛出。
        }
    }
}
