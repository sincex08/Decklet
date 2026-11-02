using Decklet.Core.Models;
using Decklet.Core.Parsing;

namespace Decklet.Platform;

/// <summary>openTerminal 的解析结果：匹配到的规则 + 工作目录；Error 非空表示无法继续，直接气泡提示。</summary>
public sealed class TerminalResolution
{
    public string? Directory { get; set; }
    public List<TerminalRule> Matches { get; set; } = [];
    public string? Error { get; set; }
}

/// <summary>openTerminal：定位目录 → 按规则检测文件 → 0/1/多条命中交给调用方分流。</summary>
public static class OpenTerminalResolver
{
    public static TerminalResolution Resolve(ActionDefinition action, IntPtr foregroundHwnd)
    {
        var result = new TerminalResolution();
        var rules = TerminalRules.Parse(action.Params.GetValueOrDefault("rules"));
        if (rules.Count == 0)
        {
            result.Error = "openTerminal 未配置 rules（每行 检测文件=指令）。";
            return result;
        }

        var dirSource = action.Params.GetValueOrDefault("dirSource", "explorer").Trim().ToLowerInvariant();
        switch (dirSource)
        {
            case "none":
                result.Directory = null;
                break;
            case "fixed":
                var fixedPath = Environment.ExpandEnvironmentVariables(action.Params.GetValueOrDefault("path", "").Trim());
                if (fixedPath.Length == 0 || !Directory.Exists(fixedPath))
                {
                    result.Error = $"openTerminal 固定目录不存在：{fixedPath}";
                    return result;
                }
                result.Directory = fixedPath;
                break;
            default:   // explorer
                result.Directory = ExplorerDirectory.GetForegroundFolder(foregroundHwnd);
                if (result.Directory is null)
                {
                    result.Error = "无法获取资源管理器当前目录（前台不是资源管理器，或位于此电脑/快速访问等虚拟位置）。";
                    return result;
                }
                break;
        }

        result.Matches = TerminalRules.Match(rules, result.Directory);
        if (result.Matches.Count == 0)
        {
            var detect = string.Join("、", rules.Select(r => r.DetectFile));
            var where = result.Directory is null ? "当前工作目录" : result.Directory;
            result.Error = $"目录中没有可识别的项目（已查找 {detect}）：{where}";
        }
        return result;
    }
}
