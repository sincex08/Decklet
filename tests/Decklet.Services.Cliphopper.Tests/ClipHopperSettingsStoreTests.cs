using System;
using System.IO;
using Decklet.Services.Cliphopper;
using Xunit;

namespace Decklet.Services.Cliphopper.Tests;

public sealed class ClipHopperSettingsStoreTests : IDisposable
{
    private readonly string _dir;

    public ClipHopperSettingsStoreTests()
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
    public void ResolvePath_IsUnderDataDirectory()
    {
        var path = ClipHopperSettingsStore.ResolvePath(_dir);
        Assert.Equal(Path.Combine(_dir, "cliphopper.json"), path);
    }

    [Fact]
    public void Load_MissingFile_ReturnsDefaults()
    {
        var settings = ClipHopperSettingsStore.Load(_dir);
        Assert.False(settings.Enabled);
        Assert.True(settings.Sync.AutoSync);
        Assert.Equal(20 * 1024L * 1024L, settings.Files.MaxFileSize);
        Assert.Empty(settings.TrustedPeers);
        Assert.Equal("rfcomm", settings.Debug.Transport);
    }

    [Fact]
    public void Load_CorruptFile_ReturnsDefaults()
    {
        File.WriteAllText(ClipHopperSettingsStore.ResolvePath(_dir), "{ 这不是 JSON ");
        var settings = ClipHopperSettingsStore.Load(_dir);
        Assert.False(settings.Enabled);
        Assert.Empty(settings.TrustedPeers);
    }

    [Fact]
    public void SaveLoad_Roundtrip_PreservesAllFields()
    {
        var original = new ClipHopperSettings
        {
            Enabled = true,
            Sync = new SyncSettings(AutoSync: false, MaxTextLength: 1024, IgnoreRemoteForMs: 5000),
            Files = new FileSettings(ReceiveDir: @"D:\接收", MaxFileSize: 3 * 1024L * 1024L),
            Transport = new TransportSettings(ServiceUuid: "UUID-1", ReconnectMaxDelaySec: 30, KeepaliveSec: 10),
            TrustedPeers = new()
            {
                new TrustedPeer("BT-AA-BB", "测试机", new DateTime(2026, 12, 20, 1, 2, 3, DateTimeKind.Local)),
            },
            Debug = new DebugSettings(Transport: "tcp", TcpPort: 25411),
        };

        ClipHopperSettingsStore.Save(_dir, original);
        var loaded = ClipHopperSettingsStore.Load(_dir);

        Assert.True(loaded.Enabled);
        Assert.False(loaded.Sync.AutoSync);
        Assert.Equal(1024, loaded.Sync.MaxTextLength);
        Assert.Equal(5000, loaded.Sync.IgnoreRemoteForMs);
        Assert.Equal(@"D:\接收", loaded.Files.ReceiveDir);
        Assert.Equal(3 * 1024L * 1024L, loaded.Files.MaxFileSize);
        Assert.Equal("UUID-1", loaded.Transport.ServiceUuid);
        Assert.Equal(30, loaded.Transport.ReconnectMaxDelaySec);
        Assert.Equal(10, loaded.Transport.KeepaliveSec);
        Assert.Single(loaded.TrustedPeers);
        Assert.Equal("BT-AA-BB", loaded.TrustedPeers[0].DeviceId);
        Assert.Equal("测试机", loaded.TrustedPeers[0].DeviceName);
        Assert.Equal("tcp", loaded.Debug.Transport);
        Assert.Equal(25411, loaded.Debug.TcpPort);
        Assert.True(loaded.Snapshot().IsTrusted("bt-aa-bb"));
    }

    [Fact]
    public void Save_IsAtomic_NoTmpLeftover()
    {
        ClipHopperSettingsStore.Save(_dir, new ClipHopperSettings());
        Assert.False(File.Exists(ClipHopperSettingsStore.ResolvePath(_dir) + ".tmp"));
        Assert.True(File.Exists(ClipHopperSettingsStore.ResolvePath(_dir)));
    }
}
