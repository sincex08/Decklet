using System.Diagnostics;
using System.IO;
using System.Text;
using Decklet.Contracts;

namespace Decklet.Plugins.RunCmd;

/// <summary>
/// Launches a configured command: writes a temp script (so quoting stays predictable),
/// cds into the target directory inside the script as well as via WorkingDirectory (the
/// script-level cd also rescues elevated sessions, which start in System32), then hands
/// the script to cmd / powershell with UseShellExecute so Windows Terminal hosts it.
/// Fire-and-forget: with an external terminal host the starter process exits immediately,
/// so the PID it reports is never a reliable success signal.
/// </summary>
internal static class RunCmdLauncher
{
    private const string ScriptPrefix = "decklet-runcmd-";

    public static ExecutionResult Launch(CommandEntry entry)
    {
        if (string.IsNullOrWhiteSpace(entry.Directory))
        {
            return ExecutionResult.Fail("未配置目录。请在插件设置中填写目标目录。");
        }

        if (string.IsNullOrWhiteSpace(entry.Command))
        {
            return ExecutionResult.Fail("未配置命令。请在插件设置中填写要执行的命令。");
        }

        var directory = ExpandDirectory(entry.Directory);
        if (!System.IO.Directory.Exists(directory))
        {
            return ExecutionResult.Fail($"目录不存在：{directory}");
        }

        var isPowerShell = string.Equals(entry.Shell, "powershell", StringComparison.OrdinalIgnoreCase);
        string scriptPath;
        string arguments;

        try
        {
            if (isPowerShell)
            {
                scriptPath = WriteScript(".ps1", BuildPowerShellScript(directory, entry.Command));
                // -NoExit keeps the window open; BOM (written by WriteScript) is REQUIRED for
                // Windows PowerShell 5.1 to parse UTF-8 non-ASCII correctly.
                arguments = $"-NoExit -ExecutionPolicy Bypass -File \"{scriptPath}\"";
            }
            else
            {
                scriptPath = WriteScript(".cmd", BuildCmdScript(directory, entry));
                arguments = entry.KeepOpen
                    ? $"/k call \"{scriptPath}\""
                    : $"/c call \"{scriptPath}\"";
            }
        }
        catch (Exception ex)
        {
            return ExecutionResult.Fail($"生成临时脚本失败：{ex.Message}");
        }

        try
        {
            CleanupOldScripts();

            var psi = new ProcessStartInfo
            {
                FileName = isPowerShell ? "powershell.exe" : "cmd.exe",
                Arguments = arguments,
                UseShellExecute = true,
                WorkingDirectory = directory,
            };

            if (entry.Elevated)
            {
                psi.Verb = "runas";
            }

            Process.Start(psi);
            ScheduleCleanup(scriptPath);
            var shellName = isPowerShell ? "PowerShell" : "命令提示符";
            return ExecutionResult.Ok(
                $"已在 {directory} 启动{shellName}" + (entry.Elevated ? "（管理员）" : "") + "。");
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            // 1223 = ERROR_CANCELLED: the user dismissed the UAC prompt.
            return ExecutionResult.Fail("已取消提权（UAC）。");
        }
        catch (Exception ex)
        {
            return ExecutionResult.Fail($"启动失败：{ex.Message}");
        }
    }

    private static string ExpandDirectory(string directory)
    {
        try
        {
            return Path.GetFullPath(Environment.ExpandEnvironmentVariables(directory.Trim()));
        }
        catch (Exception)
        {
            return directory;
        }
    }

    private static string BuildCmdScript(string directory, CommandEntry entry)
    {
        var title = string.IsNullOrWhiteSpace(entry.Name) ? entry.Command : entry.Name;
        var builder = new StringBuilder();
        builder.AppendLine("@echo off");
        builder.AppendLine("chcp 65001 >nul");
        builder.AppendLine($"title {title}");
        builder.AppendLine($"cd /d \"{directory}\"");
        builder.AppendLine(entry.Command);
        builder.AppendLine();
        builder.AppendLine("echo.");
        builder.AppendLine("echo Exit code: %ERRORLEVEL%");
        return builder.ToString();
    }

    private static string BuildPowerShellScript(string directory, string command)
    {
        var builder = new StringBuilder();
        builder.AppendLine($"Set-Location -LiteralPath '{directory.Replace("'", "''")}'");
        builder.AppendLine(command);
        builder.AppendLine("Write-Host ''");
        builder.AppendLine("Write-Host \"Exit code: $LASTEXITCODE\"");
        return builder.ToString();
    }

    /// <summary>
    /// UTF-8 with BOM on purpose: harmless for .cmd (verified in v1 testing) and required
    /// for Windows PowerShell 5.1 to read non-ASCII script content correctly.
    /// </summary>
    private static string WriteScript(string extension, string content)
    {
        var path = Path.Combine(Path.GetTempPath(), $"{ScriptPrefix}{Guid.NewGuid():N}{extension}");
        File.WriteAllText(path, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        return path;
    }

    /// <summary>Best-effort deletion of scripts older than 30 minutes (normal + elevated runs).</summary>
    private static void CleanupOldScripts()
    {
        try
        {
            var cutoff = DateTime.UtcNow.AddMinutes(-30);
            foreach (var file in System.IO.Directory.GetFiles(Path.GetTempPath(), $"{ScriptPrefix}*"))
            {
                if (File.GetLastWriteTimeUtc(file) < cutoff)
                {
                    File.Delete(file);
                }
            }
        }
        catch (Exception)
        {
            // Temp hygiene is best-effort; never fail a launch over it.
        }
    }

    private static void ScheduleCleanup(string scriptPath)
    {
        // KeepOpen sessions may legitimately still be running for a while; two minutes is
        // the same compromise the built-in terminal plugin uses.
        _ = System.Threading.Tasks.Task.Delay(TimeSpan.FromMinutes(2)).ContinueWith(_ =>
        {
            try
            {
                if (File.Exists(scriptPath))
                {
                    File.Delete(scriptPath);
                }
            }
            catch (Exception)
            {
                // The window holds no lock on the script, but a slow AV scanner might.
            }
        });
    }
}
