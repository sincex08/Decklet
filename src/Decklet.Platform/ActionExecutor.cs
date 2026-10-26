using System.Diagnostics;
using System.Text;
using Decklet.Core.Data;
using Decklet.Core.Logging;
using Decklet.Core.Models;
using Decklet.Core.Parsing;

namespace Decklet.Platform;

/// <summary>
/// 六种动作类型的执行器。所有失败走日志，不向调用方抛异常。
/// SendKeys 类型先把焦点还给原窗口（ADR D7）。
/// </summary>
public sealed class ActionExecutor
{
    private readonly ConfigStore _store;

    public ActionExecutor(ConfigStore store) => _store = store;

    public void Execute(ActionDefinition action, IntPtr previousForegroundHwnd)
    {
        try
        {
            switch (action.Type)
            {
                case ActionType.OpenUrl: OpenUrl(action); break;
                case ActionType.OpenFile: OpenFile(action); break;
                case ActionType.LaunchApp: LaunchApp(action); break;
                case ActionType.RunCommand: RunCommand(action); break;
                case ActionType.SendKeys: SendKeys(action, previousForegroundHwnd); break;
                case ActionType.PowerShell: RunPowerShell(action); break;
                default:
                    Log.Warn($"未知动作类型: {action.Type} [{action.Id}]");
                    break;
            }
        }
        catch (Exception ex)
        {
            Log.Error($"动作执行失败 [{action.Id} {action.Type}]", ex);
        }
    }

    private static void OpenUrl(ActionDefinition a)
    {
        var url = Param(a, "url");
        if (string.IsNullOrWhiteSpace(url)) { Log.Warn($"openUrl 缺少 url [{a.Id}]"); return; }
        if (!url.Contains("://")) url = "https://" + url;
        Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
    }

    private void OpenFile(ActionDefinition a)
    {
        var path = ResolvePath(a, Param(a, "path"));
        if (string.IsNullOrWhiteSpace(path)) { Log.Warn($"openFile 缺少 path [{a.Id}]"); return; }
        Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
    }

    private static void LaunchApp(ActionDefinition a)
    {
        var path = Param(a, "path");
        if (string.IsNullOrWhiteSpace(path)) { Log.Warn($"launchApp 缺少 path [{a.Id}]"); return; }

        var psi = new ProcessStartInfo
        {
            FileName = path,
            UseShellExecute = true,
        };
        var args = Param(a, "args");
        if (!string.IsNullOrWhiteSpace(args)) psi.Arguments = args;
        var wd = Param(a, "workingDir");
        if (!string.IsNullOrWhiteSpace(wd)) psi.WorkingDirectory = Environment.ExpandEnvironmentVariables(wd);
        if (IsTrue(Param(a, "elevated"))) psi.Verb = "runas";

        Process.Start(psi);
    }

    private static void RunCommand(ActionDefinition a)
    {
        var path = Param(a, "path");
        if (string.IsNullOrWhiteSpace(path)) { Log.Warn($"runCommand 缺少 path [{a.Id}]"); return; }

        var visible = IsTrue(Param(a, "visible"));
        var psi = new ProcessStartInfo
        {
            FileName = path,
            Arguments = Param(a, "args") ?? "",
        };
        if (visible)
        {
            psi.UseShellExecute = true;
        }
        else
        {
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.WindowStyle = ProcessWindowStyle.Hidden;
        }

        var proc = Process.Start(psi);
        if (IsTrue(Param(a, "waitForExit")))
        {
            _ = proc?.WaitForExit(30_000);
            if (proc is { HasExited: true })
                Log.Info($"命令完成 [{a.Id}] 退出码 {proc.ExitCode}");
        }
    }

    private static void SendKeys(ActionDefinition a, IntPtr previousForegroundHwnd)
    {
        var keys = Param(a, "keys");
        var text = Param(a, "text");

        if (string.IsNullOrWhiteSpace(keys) && string.IsNullOrWhiteSpace(text))
        {
            Log.Warn($"sendKeys 缺少 keys/text [{a.Id}]");
            return;
        }

        // 面板刚隐藏，焦点回到原窗口并稍等输入队列稳定，再注入
        Focus.Restore(previousForegroundHwnd);
        Thread.Sleep(100);

        if (!string.IsNullOrWhiteSpace(keys))
        {
            if (!SendKeysParser.TryParse(keys, out var combo))
            {
                Log.Error($"keys 无法解析: \"{keys}\" [{a.Id}]（示例: Ctrl+Shift+T）");
                return;
            }
            KeyboardInjector.SendCombo(combo.ModifierVks, combo.VirtualKey);
        }
        else
        {
            KeyboardInjector.SendText(text!);
        }
    }

    private void RunPowerShell(ActionDefinition a)
    {
        var engine = Param(a, "executable", "powershell.exe");
        var inline = Param(a, "script");
        var file = Param(a, "scriptFile");
        var visible = IsTrue(Param(a, "visible"));

        string args;
        if (!string.IsNullOrWhiteSpace(inline))
        {
            // -EncodedCommand(UTF-16LE Base64) 规避一切引号转义问题（ADR D10）
            var b64 = Convert.ToBase64String(Encoding.Unicode.GetBytes(inline));
            args = $"-NoProfile -ExecutionPolicy Bypass -EncodedCommand {b64}";
        }
        else if (!string.IsNullOrWhiteSpace(file))
        {
            args = $"-NoProfile -ExecutionPolicy Bypass -File \"{ResolvePath(a, file)}\"";
        }
        else
        {
            Log.Warn($"powerShell 缺少 script/scriptFile [{a.Id}]");
            return;
        }

        var psi = new ProcessStartInfo { FileName = engine, Arguments = args };
        if (visible)
        {
            psi.UseShellExecute = true;
        }
        else
        {
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.WindowStyle = ProcessWindowStyle.Hidden;
        }
        Process.Start(psi);
    }

    /// <summary>相对路径相对动作文件夹解析；支持 %ENV% 展开。</summary>
    private string ResolvePath(ActionDefinition a, string? p)
    {
        if (string.IsNullOrWhiteSpace(p)) return "";
        var expanded = Environment.ExpandEnvironmentVariables(p);
        if (Path.IsPathRooted(expanded)) return expanded;
        return Path.Combine(_store.GetActionDir(a.Id), expanded);
    }

    private static string? Param(ActionDefinition a, string key)
        => a.Params.TryGetValue(key, out var v) ? v : null;

    private static string Param(ActionDefinition a, string key, string fallback)
        => a.Params.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v : fallback;

    private static bool IsTrue(string? s)
        => string.Equals(s, "true", StringComparison.OrdinalIgnoreCase) || s == "1";
}
