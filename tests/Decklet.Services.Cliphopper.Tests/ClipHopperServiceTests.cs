using System;
using System.IO;
using System.Threading.Tasks;
using Decklet.Contracts;
using Decklet.Services.Cliphopper;
using Xunit;

namespace Decklet.Services.Cliphopper.Tests;

/// <summary>静默日志实现（测试不写日志文件）。</summary>
file sealed class NoopLogger : IDeckletLogger
{
    public void Info(string message) { }
    public void Warn(string message) { }
    public void Error(string message, Exception? exception = null) { }
}

/// <summary>
/// 服务层测试（不触碰蓝牙）：Enabled=false 下验证状态机初值、设置热更新持久化、
/// 队列校验与配对裁决接口的健壮性。
/// </summary>
public sealed class ClipHopperServiceTests : IDisposable
{
    private readonly string _dir;

    public ClipHopperServiceTests()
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

    private ClipHopperService CreateService() => new(_dir, new NoopLogger());

    [Fact]
    public void InitialStatus_IsDisabledWithEmptyIdentity()
    {
        using var service = CreateService();
        var status = service.GetStatus();
        Assert.Equal(ClipHopperState.Disabled, status.State);
        Assert.Equal(0, status.PendingFiles);
        Assert.Null(status.LastError);
        Assert.Empty(service.GetPendingPairings());
    }

    [Fact]
    public void Ctor_LoadsSettingsFromDisk()
    {
        ClipHopperSettingsStore.Save(_dir, new ClipHopperSettings
        {
            Enabled = false,
            Files = new FileSettings(ReceiveDir: @"C:\收件", MaxFileSize: 5 * 1024L * 1024L),
        });
        using var service = CreateService();
        Assert.Equal(@"C:\收件", service.Settings.Files.ReceiveDir);
        Assert.Equal(5 * 1024L * 1024L, service.Settings.Files.MaxFileSize);
        Assert.StartsWith(@"C:\收件", service.ResolvedReceiveDir, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ApplySettings_DisabledUpdate_PersistsAndKeepsState()
    {
        using var service = CreateService();
        var raised = 0;
        service.StatusChanged += (_, _) => raised++;

        var updated = service.Settings with
        {
            Files = service.Settings.Files with { ReceiveDir = @"D:\其他", MaxFileSize = 2 * 1024L * 1024L },
        };
        await service.ApplySettingsAsync(updated);

        Assert.Equal(@"D:\其他", service.Settings.Files.ReceiveDir);
        Assert.Equal(2 * 1024L * 1024L, service.Settings.Files.MaxFileSize);
        Assert.True(raised >= 1, "ApplySettingsAsync 应触发 StatusChanged");

        var reloaded = ClipHopperSettingsStore.Load(_dir);
        Assert.Equal(@"D:\其他", reloaded.Files.ReceiveDir);
        Assert.False(reloaded.Enabled, "测试全程不启用服务");
        Assert.Equal(ClipHopperState.Disabled, service.GetStatus().State);
    }

    [Fact]
    public void TrustPairing_UnknownRequestId_IsNoOp()
    {
        using var service = CreateService();
        service.TrustPairing(Guid.NewGuid(), trust: true);
        service.TrustPairing(Guid.NewGuid(), trust: false);
        Assert.Empty(service.GetPendingPairings());
    }

    [Fact]
    public void ForgetPeer_UnknownDeviceId_IsNoOp()
    {
        using var service = CreateService();
        service.ForgetPeer("不存在的设备");
        Assert.Empty(service.Settings.TrustedPeers);
    }

    [Fact]
    public void TryQueueFiles_WithoutEnabledService_Fails()
    {
        using var service = CreateService();
        var file = Path.Combine(_dir, "sample.txt");
        File.WriteAllText(file, "hello");

        Assert.False(service.TryQueueFiles(new[] { file }, out var error));
        Assert.False(string.IsNullOrWhiteSpace(error));
        Assert.Equal(0, service.GetStatus().PendingFiles);
    }

    [Fact]
    public void TryQueueFiles_WithMissingPath_FailsValidation()
    {
        using var service = CreateService();
        Assert.False(service.TryQueueFiles(new[] { @"Z:\不存在\文件.txt" }, out var error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void TryQueueFiles_EmptyList_FailsValidation()
    {
        using var service = CreateService();
        Assert.False(service.TryQueueFiles(Array.Empty<string>(), out var error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void DisposeWithoutStart_IsSafe()
    {
        var service = CreateService();
        service.Dispose();
        service.Dispose(); // 幂等
    }
}
