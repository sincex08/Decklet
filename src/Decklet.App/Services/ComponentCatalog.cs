using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;

namespace Decklet.App.Services;

public enum ComponentState
{
    /// <summary>Installed or built in — feature is usable.</summary>
    Ok,

    /// <summary>Not present, but the user can download and install it.</summary>
    Missing,

    /// <summary>Not present and not downloadable (usually hardware).</summary>
    Unavailable,
}

/// <summary>One row of the 设置 → 通用「运行环境」card.</summary>
public sealed class AppComponentStatus
{
    public string Id { get; init; } = "";
    public string DisplayName { get; init; } = "";
    public string Description { get; init; } = "";
    public ComponentState State { get; init; }
    /// <summary>Human-readable verdict, e.g. 「内置」 / 「已安装 v10.0.5」 / 「未检测到」.</summary>
    public string StateText { get; init; } = "";
    /// <summary>Download page URL; null when nothing can be downloaded (built in / hardware).</summary>
    public string? DownloadUrl { get; init; }

    public bool ShowDownloadButton => DownloadUrl is not null && State != ComponentState.Ok;
}

/// <summary>
/// Inspects optional feature dependencies for the portable zip distribution. The main
/// app is published self-contained, so it always starts; what this card covers are the
/// pieces a fresh machine may lack: the shared .NET Desktop Runtime (framework-
/// dependent builds only — self-contained builds report 内置) and Bluetooth hardware.
/// </summary>
public static class ComponentCatalog
{
    public static IReadOnlyList<AppComponentStatus> Inspect()
    {
        return new List<AppComponentStatus>
        {
            InspectDotNetRuntime(),
            InspectBluetooth(),
        };
    }

    private static AppComponentStatus InspectDotNetRuntime()
    {
        // A self-contained publish copies the runtime (coreclr.dll, hostfxr.dll, the
        // Microsoft.WindowsDesktop.App assemblies) next to the exe — nothing to check
        // or download on a fresh machine.
        if (IsSelfContainedDeploy())
        {
            return new AppComponentStatus
            {
                Id = "dotnet-runtime",
                DisplayName = ".NET 桌面运行时",
                Description = "Decklet 主程序已内置，无需下载。",
                State = ComponentState.Ok,
                StateText = "内置",
            };
        }

        var (found, version) = FindDesktopRuntime();
        if (found)
        {
            return new AppComponentStatus
            {
                Id = "dotnet-runtime",
                DisplayName = ".NET 桌面运行时",
                Description = "Decklet 主程序依赖的系统组件。",
                State = ComponentState.Ok,
                StateText = "已安装 " + version,
            };
        }

        return new AppComponentStatus
        {
            Id = "dotnet-runtime",
            DisplayName = ".NET 桌面运行时",
            Description = "缺少该组件 Decklet 无法启动；点击下载官方安装包。",
            State = ComponentState.Missing,
            StateText = "未检测到",
            DownloadUrl = "https://dotnet.microsoft.com/download/dotnet/"
                + Environment.Version.Major
                + "/runtime?cid=getdotnetcore&runtime=desktop&arch=x64",
        };
    }

    private static bool IsSelfContainedDeploy()
    {
        try
        {
            return File.Exists(Path.Combine(AppContext.BaseDirectory, "coreclr.dll"));
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Same scan as the publish-time RuntimeGuard: shared runtime folders under Program Files.</summary>
    private static (bool found, string? version) FindDesktopRuntime()
    {
        try
        {
            foreach (var root in new[]
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet"),
                Path.Combine(Environment.GetEnvironmentVariable("ProgramFiles(x86)") ?? "", "dotnet"),
            })
            {
                var dir = Path.Combine(root, "shared", "Microsoft.WindowsDesktop.App");
                if (!Directory.Exists(dir)) continue;

                Version? best = null;
                foreach (var sub in Directory.GetDirectories(dir))
                {
                    if (Version.TryParse(Path.GetFileName(sub), out var v)
                        && v.Major == Environment.Version.Major
                        && (best is null || v > best))
                    {
                        best = v;
                    }
                }

                if (best is not null) return (true, "v" + best);
            }
        }
        catch
        {
            // fall through to "not detected"
        }

        return (false, null);
    }

    private static AppComponentStatus InspectBluetooth()
    {
        try
        {
            // WinRT call; must run on an STA-capable context — settings window is fine.
            var adapter = Windows.Devices.Bluetooth.BluetoothAdapter.GetDefaultAsync()
                .AsTask().GetAwaiter().GetResult();

            if (adapter is null)
            {
                return new AppComponentStatus
                {
                    Id = "bluetooth",
                    DisplayName = "蓝牙（隔空传送）",
                    Description = "未检测到蓝牙适配器；该功能需要硬件支持，无法下载。",
                    State = ComponentState.Unavailable,
                    StateText = "无适配器",
                };
            }

            return new AppComponentStatus
            {
                Id = "bluetooth",
                DisplayName = "蓝牙（隔空传送）",
                Description = "ClipHopper 蓝牙传输依赖本机蓝牙适配器。",
                State = ComponentState.Ok,
                StateText = "可用",
            };
        }
        catch (Exception ex)
        {
            return new AppComponentStatus
            {
                Id = "bluetooth",
                DisplayName = "蓝牙（隔空传送）",
                Description = "蓝牙状态查询失败：" + ex.Message,
                State = ComponentState.Unavailable,
                StateText = "未知",
            };
        }
    }

    /// <summary>Opens the component's download page in the default browser.</summary>
    public static void OpenDownload(AppComponentStatus component)
    {
        if (component.DownloadUrl is null) return;
        Process.Start(new ProcessStartInfo
        {
            FileName = component.DownloadUrl,
            UseShellExecute = true,
        });
    }
}
