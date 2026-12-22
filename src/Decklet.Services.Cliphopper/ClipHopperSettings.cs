using System.IO;
using System.Text.Json;

namespace Decklet.Services.Cliphopper;

/// <summary>受信任的配对设备。</summary>
public sealed record TrustedPeer(string DeviceId, string DeviceName, DateTime TrustedAt);

/// <summary>同步行为配置。</summary>
public sealed record SyncSettings(
    bool AutoSync = true,
    int MaxTextLength = 2 * 1024 * 1024,
    int IgnoreRemoteForMs = 3000,
    bool SyncImages = true,
    int MaxImageLength = 10 * 1024 * 1024);

/// <summary>文件传输配置。</summary>
public sealed record FileSettings(
    string ReceiveDir = "%USERPROFILE%\\Desktop\\蓝牙接收",
    long MaxFileSize = 20 * 1024 * 1024);

/// <summary>链路配置。</summary>
public sealed record TransportSettings(
    string ServiceUuid = "9C6E4B2A-1F3D-4E8A-B7C5-6A0D9E2F4C71",
    int ReconnectMaxDelaySec = 60,
    int KeepaliveSec = 15);

/// <summary>调试/降级配置（普通用户不修改）。</summary>
public sealed record DebugSettings(
    string Transport = "rfcomm",
    int TcpPort = 25410);

/// <summary>cliphopper.json 根对象（设计文档 §8）。</summary>
public sealed record ClipHopperSettings(
    bool Enabled = false,
    SyncSettings? Sync = null,
    FileSettings? Files = null,
    TransportSettings? Transport = null,
    List<TrustedPeer>? TrustedPeers = null,
    DebugSettings? Debug = null)
{
    public SyncSettings Sync { get; init; } = Sync ?? new SyncSettings();
    public FileSettings Files { get; init; } = Files ?? new FileSettings();
    public TransportSettings Transport { get; init; } = Transport ?? new TransportSettings();
    public List<TrustedPeer> TrustedPeers { get; init; } = TrustedPeers ?? new List<TrustedPeer>();
    public DebugSettings Debug { get; init; } = Debug ?? new DebugSettings();

    /// <summary>线程安全快照（服务内部用，避免读时锁竞争）。</summary>
    public ClipHopperSettingsSnapshot Snapshot() => new(
        Enabled,
        Sync.AutoSync,
        Sync.MaxTextLength,
        Sync.IgnoreRemoteForMs,
        Sync.SyncImages,
        Sync.MaxImageLength,
        Files.ReceiveDir,
        Files.MaxFileSize,
        Transport.ServiceUuid,
        Transport.ReconnectMaxDelaySec,
        Transport.KeepaliveSec,
        TrustedPeers.Select(p => p).ToList().AsReadOnly(),
        Debug.Transport,
        Debug.TcpPort);
}

/// <summary>不可变运行时快照。</summary>
public sealed record ClipHopperSettingsSnapshot(
    bool Enabled,
    bool AutoSync,
    int MaxTextLength,
    int IgnoreRemoteForMs,
    bool SyncImages,
    int MaxImageLength,
    string ReceiveDir,
    long MaxFileSize,
    string ServiceUuid,
    int ReconnectMaxDelaySec,
    int KeepaliveSec,
    IReadOnlyList<TrustedPeer> TrustedPeers,
    string DebugTransport,
    int TcpPort)
{
    public bool IsTrusted(string deviceId) =>
        TrustedPeers.Any(p => string.Equals(p.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// cliphopper.json 读写：损坏或缺失文件一律回退默认值；写入为原子替换。
/// </summary>
public static class ClipHopperSettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static string DefaultFileName => "cliphopper.json";

    public static string ResolvePath(string dataDirectory) =>
        Path.Combine(dataDirectory, DefaultFileName);

    public static ClipHopperSettings Load(string dataDirectory)
    {
        var path = ResolvePath(dataDirectory);
        try
        {
            if (!File.Exists(path))
            {
                return new ClipHopperSettings();
            }
            var json = File.ReadAllText(path);
            var settings = JsonSerializer.Deserialize<ClipHopperSettings>(json, JsonOptions);
            return settings ?? new ClipHopperSettings();
        }
        catch (Exception)
        {
            // 损坏的配置文件：回退默认值。把原文件改名保存，否则下一次 Save 会用
            // 默认值把它覆盖掉，用户再也看不到是什么坏了。
            try
            {
                File.Move(path, $"{path}.corrupt-{DateTime.Now:yyyyMMdd-HHmmss}");
            }
            catch
            {
                // 改名失败也不阻止启动
            }

            return new ClipHopperSettings();
        }
    }

    public static void Save(string dataDirectory, ClipHopperSettings settings)
    {
        Directory.CreateDirectory(dataDirectory);
        var path = ResolvePath(dataDirectory);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(settings, JsonOptions));
        File.Move(tmp, path, overwrite: true);
    }
}
