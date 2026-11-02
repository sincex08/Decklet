namespace Decklet.Core.Parsing;

/// <summary>openTerminal 的一条规则：目录中存在 DetectFile 时执行 Command；admin/keep 为规则级覆盖，null=回落动作级默认。</summary>
public sealed record TerminalRule(string DetectFile, string Command, bool? Admin = null, bool? Keep = null);

/// <summary>
/// openTerminal 的 rules 参数：每行一条「检测文件=指令」，指令后可跟 |admin / |keep 规则级覆盖
/// （如 nginx.exe=start /b nginx.exe|admin|keep）。空行与 # 注释行忽略；按书写顺序匹配，多条命中交面板选。
/// </summary>
public static class TerminalRules
{
    private const string AdminTag = "|admin";
    private const string KeepTag = "|keep";

    public static List<TerminalRule> Parse(string? text)
    {
        var list = new List<TerminalRule>();
        if (string.IsNullOrWhiteSpace(text)) return list;

        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r').Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var eq = line.IndexOf('=');
            if (eq <= 0) continue;   // 无等号或检测文件为空 → 忽略该行
            var detect = line[..eq].Trim();
            if (detect.Length == 0) continue;

            var rest = line[(eq + 1)..].Trim();
            bool? admin = null, keep = null;
            // 从尾部剥 |admin / |keep 标记（可任意顺序、可重复，剥完剩下的才是命令本体）
            while (true)
            {
                if (rest.EndsWith(AdminTag, StringComparison.OrdinalIgnoreCase)) { admin = true; rest = rest[..^AdminTag.Length].TrimEnd(); }
                else if (rest.EndsWith(KeepTag, StringComparison.OrdinalIgnoreCase)) { keep = true; rest = rest[..^KeepTag.Length].TrimEnd(); }
                else break;
            }
            list.Add(new TerminalRule(detect, rest, admin, keep));
        }
        return list;
    }

    /// <summary>把规则写回 rules 文本行（设置窗口表格 ↔ 文本互转）；未选的覆盖不输出。</summary>
    public static string ToLine(TerminalRule rule)
    {
        var line = $"{rule.DetectFile}={rule.Command}";
        if (rule.Admin == true) line += AdminTag;
        if (rule.Keep == true) line += KeepTag;
        return line;
    }

    /// <summary>按顺序返回命中的规则；目录为空时以当前进程工作目录为准。</summary>
    public static List<TerminalRule> Match(IEnumerable<TerminalRule> rules, string? directory)
        => rules.Where(r => File.Exists(Path.Combine(directory ?? Directory.GetCurrentDirectory(), r.DetectFile)))
                .ToList();
}
