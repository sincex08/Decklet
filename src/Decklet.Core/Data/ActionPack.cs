using System.IO.Compression;
using System.Text.Json;
using Decklet.Core.Logging;
using Decklet.Core.Models;

namespace Decklet.Core.Data;

/// <summary>动作包清单（pack.json，可选），为将来"动作包仓库"预留的元信息。</summary>
public sealed class ActionPackManifest
{
    public string? Name { get; set; }
    public string? Author { get; set; }
    public string? Version { get; set; }
}

public enum PackConflictStrategy
{
    /// <summary>冲突动作保留现有版本，仅导入其余动作。</summary>
    Skip,

    /// <summary>冲突动作用包内版本整体替换（含脚本等附属文件）。</summary>
    Overwrite
}

/// <summary>导入结果汇总；Error 非空表示致命错误（整个包不可用）。</summary>
public sealed class PackImportResult
{
    public List<string> Imported { get; } = [];
    public List<string> Overwritten { get; } = [];
    public List<string> Skipped { get; } = [];
    public List<string> Rejected { get; } = [];
    public string Error { get; set; } = "";
    public bool Ok => Error.Length == 0;
}

/// <summary>导入前预览：包内动作清单、清单元信息、与现有动作的 ID 冲突。</summary>
public sealed class PackPreview
{
    public List<string> ActionIds { get; } = [];
    public List<string> Conflicts { get; } = [];
    public ActionPackManifest? Manifest { get; set; }
    public string Error { get; set; } = "";
    public bool Ok => Error.Length == 0;
}

/// <summary>
/// 动作包导入导出：.decklet.zip = 若干 actions/&lt;id&gt;/ 文件夹 + 可选 pack.json。
/// 冲突默认跳过——场景按 id 引用动作，静默改名会断引用。
/// </summary>
public static class ActionPack
{
    public const string Extension = ".decklet.zip";
    public const string FileFilter = "Decklet 动作包 (*.decklet.zip)|*.decklet.zip";

    // ───────────────────────── 导出 ─────────────────────────

    public static List<string> Export(ConfigStore store, IEnumerable<string> actionIds, string zipPath, ActionPackManifest? manifest)
    {
        var exported = new List<string>();
        using var stream = new FileStream(zipPath, FileMode.Create, FileAccess.Write);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Create);
        foreach (var id in actionIds.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var dir = store.GetActionDir(id);
            if (!Directory.Exists(dir))
            {
                Log.Warn($"导出：动作目录不存在，已跳过 [{id}]");
                continue;
            }
            foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(dir, file).Replace('\\', '/');
                zip.CreateEntryFromFile(file, $"actions/{id}/{rel}");
            }
            exported.Add(id);
        }
        if (exported.Count == 0)
            throw new InvalidOperationException("没有可导出的动作。");

        if (manifest is not null)
        {
            var entry = zip.CreateEntry("pack.json");
            using var writer = new StreamWriter(entry.Open());
            writer.Write(JsonSerializer.Serialize(manifest, Json.Options));
        }
        Log.Info($"动作包已导出: {zipPath}（{exported.Count} 个动作）");
        return exported;
    }

    // ───────────────────────── 预览 ─────────────────────────

    public static PackPreview Preview(ConfigStore store, string zipPath)
    {
        var preview = new PackPreview();
        using var zip = TryOpen(zipPath, preview);
        if (zip is null) return preview;

        var manifestEntry = zip.GetEntry("pack.json");
        if (manifestEntry is not null)
        {
            try
            {
                preview.Manifest = JsonSerializer.Deserialize<ActionPackManifest>(manifestEntry.Open(), Json.Options);
            }
            catch (Exception ex)
            {
                Log.Warn($"动作包 pack.json 解析失败: {zipPath}（{ex.Message}）");
            }
        }

        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in zip.Entries)
            if (entry.Name == "action.json" && TryParseEntry(entry.FullName, out var id, out _))
                ids.Add(id);

        if (ids.Count == 0)
        {
            preview.Error = "包内没有动作（缺少 actions/<id>/action.json）。";
            return preview;
        }
        preview.ActionIds.AddRange(ids.OrderBy(i => i, StringComparer.OrdinalIgnoreCase));
        preview.Conflicts.AddRange(preview.ActionIds.Where(id => Directory.Exists(store.GetActionDir(id))));
        return preview;
    }

    // ───────────────────────── 导入 ─────────────────────────

    public static PackImportResult Import(ConfigStore store, string zipPath, PackConflictStrategy strategy)
    {
        var result = new PackImportResult();
        using var zip = TryOpen(zipPath, result);
        if (zip is null) return result;

        // 解压与数据目录同卷，合并时 Directory.Move 即原子改名
        var tmpRoot = Path.Combine(store.Root, $".import-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpRoot);
        try
        {
            var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in zip.Entries)
            {
                if (entry.Name.Length == 0 || entry.FullName.EndsWith('/')) continue;   // 目录占位条目
                if (!TryParseEntry(entry.FullName, out var id, out var relFile))
                {
                    if (!IsManifestEntry(entry.FullName))
                        result.Rejected.Add($"非法条目: {entry.FullName}");
                    continue;
                }
                found.Add(id);
                var target = Path.Combine(tmpRoot, "actions", id, relFile.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                entry.ExtractToFile(target, overwrite: true);
            }

            // 逐动作校验 action.json：存在、可解析、且 id 与文件夹名一致
            var valid = new List<string>();
            foreach (var id in found)
            {
                var file = Path.Combine(tmpRoot, "actions", id, "action.json");
                var def = ConfigStore.Load<ActionDefinition>(file);
                if (def is null)
                    result.Rejected.Add($"缺少或无法解析 action.json: {id}");
                else if (!string.Equals(def.Id, id, StringComparison.OrdinalIgnoreCase))
                    result.Rejected.Add($"动作 id「{def.Id}」与文件夹名「{id}」不一致");
                else
                    valid.Add(id);
            }
            valid.Sort(StringComparer.OrdinalIgnoreCase);

            if (valid.Count == 0)
            {
                result.Error = "包内没有可用动作。";
                return result;
            }

            foreach (var id in valid)
            {
                var src = Path.Combine(tmpRoot, "actions", id);
                var dst = store.GetActionDir(id);
                var exists = Directory.Exists(dst);
                if (exists && strategy == PackConflictStrategy.Skip)
                {
                    result.Skipped.Add(id);
                    continue;
                }
                if (exists) Directory.Delete(dst, recursive: true);
                Directory.Move(src, dst);
                (exists ? result.Overwritten : result.Imported).Add(id);
            }
            Log.Info($"动作包导入完成: 新导入 {result.Imported.Count}，覆盖 {result.Overwritten.Count}，跳过 {result.Skipped.Count}，拒绝 {result.Rejected.Count}");
            return result;
        }
        finally
        {
            if (Directory.Exists(tmpRoot))
                Directory.Delete(tmpRoot, recursive: true);
        }
    }

    // ───────────────────────── 内部 ─────────────────────────

    private static ZipArchive? TryOpen<T>(string zipPath, T target) where T : class
    {
        try
        {
            return ZipFile.OpenRead(zipPath);
        }
        catch (Exception ex)
        {
            var msg = $"无法读取动作包：{ex.Message}";
            switch (target)
            {
                case PackImportResult r: r.Error = msg; break;
                case PackPreview p: p.Error = msg; break;
            }
            Log.Error($"动作包打开失败: {zipPath}", ex);
            return null;
        }
    }

    private static bool IsManifestEntry(string fullName)
        => string.Equals(fullName.Replace('\\', '/').TrimStart('/'), "pack.json", StringComparison.OrdinalIgnoreCase);

    /// <summary>只接受 actions/&lt;id&gt;/&lt;文件&gt; 形态的条目；任何一段含 ".." 或非法文件名字符即拒绝（防 Zip Slip）。</summary>
    private static bool TryParseEntry(string fullName, out string id, out string relFile)
    {
        id = "";
        relFile = "";
        var parts = fullName.Replace('\\', '/').TrimStart('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 3 || !string.Equals(parts[0], "actions", StringComparison.OrdinalIgnoreCase))
            return false;
        for (var i = 1; i < parts.Length; i++)
        {
            var seg = parts[i];
            if (seg is "." or ".." || seg.Contains(':') || seg.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                return false;
        }
        id = parts[1];
        relFile = string.Join('/', parts.Skip(2));
        return true;
    }
}
