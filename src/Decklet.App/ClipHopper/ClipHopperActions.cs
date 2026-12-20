using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Decklet.Contracts;

namespace Decklet.App.ClipHopper;

/// <summary>
/// 面板按钮「蓝牙发送文件」：弹多选文件对话框，把选中的文件加入
/// <see cref="global::Decklet.Services.Cliphopper.ClipHopperService"/> 的发送队列。
/// </summary>
public sealed class SendFilesAction : IActionProvider
{
    private readonly global::Decklet.Services.Cliphopper.ClipHopperService _service;

    public SendFilesAction(global::Decklet.Services.Cliphopper.ClipHopperService service)
        => _service = service;

    public ActionDescriptor Descriptor { get; } = new()
    {
        TypeId = "decklet.cliphopper.send",
        DisplayName = "蓝牙发送文件",
        Icon = "📡",
        Description = "把文件发送到已配对的设备",
    };

    public Task<ExecutionResult> ExecuteAsync(ActionContext context)
    {
        try
        {
            // 面板动作在 UI 线程执行，文件对话框可以直接弹出（无所有者，避免牵连面板窗口）。
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Title = "选择要通过蓝牙发送的文件",
                Filter = "所有文件 (*.*)|*.*",
                Multiselect = true,
                CheckFileExists = true,
            };
            if (dialog.ShowDialog() != true)
            {
                return Task.FromResult(ExecutionResult.Ok("已取消发送。"));
            }

            var paths = new List<string>(dialog.FileNames);
            if (_service.TryQueueFiles(paths, out var error))
            {
                return Task.FromResult(ExecutionResult.Ok($"已加入发送队列（{paths.Count} 个文件）。"));
            }
            return Task.FromResult(ExecutionResult.Fail(error));
        }
        catch (Exception ex)
        {
            return Task.FromResult(ExecutionResult.Fail($"发送失败：{ex.Message}"));
        }
    }
}

/// <summary>面板按钮「打开接收夹」：在资源管理器中打开蓝牙接收目录。</summary>
public sealed class OpenReceiveFolderAction : IActionProvider
{
    private readonly global::Decklet.Services.Cliphopper.ClipHopperService _service;

    public OpenReceiveFolderAction(global::Decklet.Services.Cliphopper.ClipHopperService service)
        => _service = service;

    public ActionDescriptor Descriptor { get; } = new()
    {
        TypeId = "decklet.cliphopper.folder",
        DisplayName = "打开接收夹",
        Icon = "📂",
        Description = "打开蓝牙接收目录",
    };

    public Task<ExecutionResult> ExecuteAsync(ActionContext context)
    {
        try
        {
            var dir = _service.ResolvedReceiveDir;
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo
            {
                FileName = dir,
                UseShellExecute = true,
            });
            return Task.FromResult(ExecutionResult.Ok());
        }
        catch (Exception ex)
        {
            return Task.FromResult(ExecutionResult.Fail($"打开接收目录失败：{ex.Message}"));
        }
    }
}
