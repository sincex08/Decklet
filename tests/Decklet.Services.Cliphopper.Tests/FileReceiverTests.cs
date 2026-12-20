using System;
using System.IO;
using Decklet.Services.Cliphopper.Files;
using Xunit;

namespace Decklet.Services.Cliphopper.Tests;

public sealed class FileReceiverTests : IDisposable
{
    private readonly string _dir;

    public FileReceiverTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "decklet-cliphopper-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch
        {
            // 临时目录清理失败可忽略
        }
    }

    [Fact]
    public void SanitizeFileName_StripsDirectoryTraversal()
    {
        // Path.GetFileName 先取文件名，路径穿越部分直接消失
        Assert.Equal("x.exe", FileReceiver.SanitizeFileName(@"..\..\x.exe"));
        Assert.Equal("b.txt", FileReceiver.SanitizeFileName("a/b.txt"));
    }

    [Fact]
    public void SanitizeFileName_ReplacesInvalidCharacters()
    {
        Assert.Equal("a_b_.txt", FileReceiver.SanitizeFileName("a<b>.txt"));
    }

    [Fact]
    public void SanitizeFileName_EmptyBecomesPlaceholder()
    {
        Assert.Equal("未命名文件", FileReceiver.SanitizeFileName(""));
        Assert.Equal("未命名文件", FileReceiver.SanitizeFileName(".."));
        Assert.Equal("未命名文件", FileReceiver.SanitizeFileName("   "));
    }

    [Fact]
    public void UniquePath_ReturnsOriginalWhenFree()
    {
        var path = Path.Combine(_dir, "a.txt");
        Assert.Equal(path, FileReceiver.UniquePath(path));
    }

    [Fact]
    public void UniquePath_AppendsCounterWhenTaken()
    {
        var path = Path.Combine(_dir, "a.txt");
        File.WriteAllText(path, "x");
        var unique = FileReceiver.UniquePath(path);
        Assert.NotEqual(path, unique);
        Assert.EndsWith("a (1).txt", unique);
        Assert.False(File.Exists(unique));
    }

    [Fact]
    public void ResolveReceiveDir_ExpandsEnvironmentVariables()
    {
        var resolved = FileReceiver.ResolveReceiveDir("%TEMP%\\decklet-in");
        Assert.EndsWith("decklet-in", resolved, StringComparison.Ordinal);
        Assert.False(resolved.Contains('%'), "展开后不应残留 % 变量标记");
    }

    [Fact]
    public void ResolveReceiveDir_RelativePathGoesUnderDesktop()
    {
        var resolved = FileReceiver.ResolveReceiveDir("蓝牙接收");
        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
        Assert.StartsWith(desktop, resolved, StringComparison.OrdinalIgnoreCase);
    }
}
