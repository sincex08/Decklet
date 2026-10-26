using System.IO.Compression;
using System.Text.Json;
using Decklet.Core.Data;
using Decklet.Core.Models;
using Xunit;

namespace Decklet.Core.Tests;

public class ActionPackTests
{
    private static void InTempDir(Action<string> act)
    {
        var dir = Path.Combine(Path.GetTempPath(), "decklet-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try { act(dir); }
        finally { Directory.Delete(dir, recursive: true); }
    }

    private static ConfigStore NewStore(string root)
    {
        Directory.CreateDirectory(root);
        return new ConfigStore(root);
    }

    private static ActionDefinition MakeAction(string id) => new()
    {
        Id = id, Name = id, Icon = "⚡", Type = ActionType.PowerShell,
        Params = new() { ["script"] = $"echo {id}" }
    };

    private static void SaveAction(ConfigStore store, ActionDefinition def, string? script = null)
    {
        var dir = store.GetActionDir(def.Id);
        Directory.CreateDirectory(dir);
        ConfigStore.Save(Path.Combine(dir, "action.json"), def);
        if (script is not null)
            File.WriteAllText(Path.Combine(dir, "script.ps1"), script);
    }

    private static string MakeZip(string dir, Action<ZipArchive> fill)
    {
        var path = Path.Combine(dir, "pack.decklet.zip");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
            fill(zip);
        return path;
    }

    [Fact]
    public void ExportCreatesZipWithAllActionFiles()
    {
        InTempDir(dir =>
        {
            var store = NewStore(Path.Combine(dir, "data"));
            SaveAction(store, MakeAction("a1"), script: "Get-Date");
            var zipPath = Path.Combine(dir, "out.decklet.zip");

            ActionPack.Export(store, ["a1"], zipPath, new ActionPackManifest { Name = "测试包", Version = "1.0" });

            using var zip = ZipFile.OpenRead(zipPath);
            var names = zip.Entries.Select(e => e.FullName.Replace('\\', '/')).ToList();
            Assert.Contains("actions/a1/action.json", names);
            Assert.Contains("actions/a1/script.ps1", names);
            Assert.Contains("pack.json", names);
        });
    }

    [Fact]
    public void ExportSkipsMissingActionDir()
    {
        InTempDir(dir =>
        {
            var store = NewStore(Path.Combine(dir, "data"));
            SaveAction(store, MakeAction("a1"));
            var zipPath = Path.Combine(dir, "out.decklet.zip");

            var exported = ActionPack.Export(store, ["a1", "ghost"], zipPath, null);

            Assert.Equal(["a1"], exported);
        });
    }

    [Fact]
    public void ExportNothingThrows()
    {
        InTempDir(dir =>
        {
            var store = NewStore(Path.Combine(dir, "data"));
            Assert.Throws<InvalidOperationException>(
                () => ActionPack.Export(store, ["ghost"], Path.Combine(dir, "out.decklet.zip"), null));
        });
    }

    [Fact]
    public void ImportRoundtripRestoresFilesAndDefinition()
    {
        InTempDir(dir =>
        {
            var src = NewStore(Path.Combine(dir, "src"));
            SaveAction(src, MakeAction("a1"), script: "Get-Date");
            var zipPath = Path.Combine(dir, "p.decklet.zip");
            ActionPack.Export(src, ["a1"], zipPath, null);

            var dst = NewStore(Path.Combine(dir, "dst"));
            var result = ActionPack.Import(dst, zipPath, PackConflictStrategy.Skip);

            Assert.True(result.Ok);
            Assert.Equal(["a1"], result.Imported);
            Assert.Empty(result.Skipped);
            var def = dst.LoadAll().Actions["a1"];
            Assert.Equal("echo a1", def.Params["script"]);
            Assert.Equal("Get-Date", File.ReadAllText(Path.Combine(dst.GetActionDir("a1"), "script.ps1")));
        });
    }

    [Fact]
    public void ImportSkipsConflictsWhenStrategySkip()
    {
        InTempDir(dir =>
        {
            var src = NewStore(Path.Combine(dir, "src"));
            SaveAction(src, MakeAction("a1"), script: "new-content");
            var zipPath = Path.Combine(dir, "p.decklet.zip");
            ActionPack.Export(src, ["a1"], zipPath, null);

            var dst = NewStore(Path.Combine(dir, "dst"));
            SaveAction(dst, MakeAction("a1"), script: "old-content");
            var result = ActionPack.Import(dst, zipPath, PackConflictStrategy.Skip);

            Assert.True(result.Ok);
            Assert.Empty(result.Imported);
            Assert.Equal(["a1"], result.Skipped);
            Assert.Equal("old-content", File.ReadAllText(Path.Combine(dst.GetActionDir("a1"), "script.ps1")));
        });
    }

    [Fact]
    public void ImportOverwriteReplacesExistingAction()
    {
        InTempDir(dir =>
        {
            var src = NewStore(Path.Combine(dir, "src"));
            SaveAction(src, MakeAction("a1"), script: "new-content");
            var zipPath = Path.Combine(dir, "p.decklet.zip");
            ActionPack.Export(src, ["a1"], zipPath, null);

            var dst = NewStore(Path.Combine(dir, "dst"));
            SaveAction(dst, MakeAction("a1"), script: "old-content");
            var result = ActionPack.Import(dst, zipPath, PackConflictStrategy.Overwrite);

            Assert.True(result.Ok);
            Assert.Equal(["a1"], result.Overwritten);
            Assert.Empty(result.Skipped);
            Assert.Equal("new-content", File.ReadAllText(Path.Combine(dst.GetActionDir("a1"), "script.ps1")));
        });
    }

    [Fact]
    public void ImportBadZipReportsError()
    {
        InTempDir(dir =>
        {
            var store = NewStore(Path.Combine(dir, "data"));
            var bad = Path.Combine(dir, "bad.decklet.zip");
            File.WriteAllText(bad, "not a zip");

            var result = ActionPack.Import(store, bad, PackConflictStrategy.Skip);

            Assert.False(result.Ok);
            Assert.NotEmpty(result.Error);
        });
    }

    [Fact]
    public void ImportZipWithoutActionsReportsError()
    {
        InTempDir(dir =>
        {
            var store = NewStore(Path.Combine(dir, "data"));
            var zipPath = MakeZip(dir, zip =>
            {
                var e = zip.CreateEntry("pack.json");
                using var w = new StreamWriter(e.Open());
                w.Write("{}");
            });

            var result = ActionPack.Import(store, zipPath, PackConflictStrategy.Skip);

            Assert.False(result.Ok);
        });
    }

    [Fact]
    public void ImportRejectsMismatchedActionId()
    {
        InTempDir(dir =>
        {
            var store = NewStore(Path.Combine(dir, "data"));
            var zipPath = MakeZip(dir, zip =>
            {
                var e = zip.CreateEntry("actions/foo/action.json");
                using var w = new StreamWriter(e.Open());
                w.Write(JsonSerializer.Serialize(MakeAction("bar"), Json.Options));
            });

            var result = ActionPack.Import(store, zipPath, PackConflictStrategy.Skip);

            Assert.False(result.Ok);
            Assert.Contains(result.Rejected, r => r.Contains("不一致"));
            Assert.False(Directory.Exists(store.GetActionDir("foo")));
        });
    }

    [Fact]
    public void ImportRejectsZipSlipEntries()
    {
        InTempDir(dir =>
        {
            var store = NewStore(Path.Combine(dir, "data"));
            var zipPath = MakeZip(dir, zip =>
            {
                foreach (var name in new[] { "../evil.txt", "actions/x/../../evil.txt" })
                {
                    var e = zip.CreateEntry(name);
                    using var w = new StreamWriter(e.Open());
                    w.Write("x");
                }
                foreach (var id in new[] { "x", "ok" })
                {
                    var e = zip.CreateEntry($"actions/{id}/action.json");
                    using var w = new StreamWriter(e.Open());
                    w.Write(JsonSerializer.Serialize(MakeAction(id), Json.Options));
                }
            });

            var result = ActionPack.Import(store, zipPath, PackConflictStrategy.Skip);

            Assert.True(result.Ok);
            Assert.False(File.Exists(Path.Combine(store.Root, "evil.txt")));
            Assert.Equal(2, result.Rejected.Count);
            Assert.Equal(["ok", "x"], result.Imported);
        });
    }

    [Fact]
    public void PreviewListsActionsManifestAndConflicts()
    {
        InTempDir(dir =>
        {
            var src = NewStore(Path.Combine(dir, "src"));
            SaveAction(src, MakeAction("a1"));
            SaveAction(src, MakeAction("a2"));
            var zipPath = Path.Combine(dir, "p.decklet.zip");
            ActionPack.Export(src, ["a1", "a2"], zipPath, new ActionPackManifest { Name = "我的包", Version = "2.0" });

            var dst = NewStore(Path.Combine(dir, "dst"));
            SaveAction(dst, MakeAction("a2"));

            var preview = ActionPack.Preview(dst, zipPath);

            Assert.True(preview.Ok);
            Assert.Equal(["a1", "a2"], preview.ActionIds);
            Assert.Equal(["a2"], preview.Conflicts);
            Assert.Equal("我的包", preview.Manifest?.Name);
        });
    }

    [Fact]
    public void PreviewBadZipReportsError()
    {
        InTempDir(dir =>
        {
            var store = NewStore(Path.Combine(dir, "data"));
            var bad = Path.Combine(dir, "bad.decklet.zip");
            File.WriteAllText(bad, "junk");

            var preview = ActionPack.Preview(store, bad);

            Assert.False(preview.Ok);
            Assert.NotEmpty(preview.Error);
        });
    }
}
