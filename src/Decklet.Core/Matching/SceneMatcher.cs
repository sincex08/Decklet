using Decklet.Core.Models;

namespace Decklet.Core.Matching;

/// <summary>
/// 前台进程 → 场景。进程名归一化：小写并去掉 .exe 后缀。
/// 规则：按 scenes 顺序取第一个命中；未命中回落"空匹配表"的默认场景。
/// </summary>
public static class SceneMatcher
{
    public static string Normalize(string? processName)
    {
        var n = (processName ?? "").Trim().ToLowerInvariant();
        return n.EndsWith(".exe") ? n[..^4] : n;
    }

    public static Scene? Match(IEnumerable<Scene>? scenes, string? foregroundProcessName)
    {
        if (scenes is null) return null;

        var pn = Normalize(foregroundProcessName);
        if (pn.Length > 0)
        {
            foreach (var s in scenes)
            {
                var names = s.Match?.ProcessNames;
                if (names is null || names.Count == 0) continue;
                if (names.Any(n => Normalize(n) == pn))
                    return s;
            }
        }

        return scenes.FirstOrDefault(s => s.Match is null || s.Match.ProcessNames.Count == 0);
    }
}
