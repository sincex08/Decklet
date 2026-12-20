using System.IO;

namespace Decklet.Services.Cliphopper.Transport;

/// <summary>
/// 一条尚未握手的原始双向链路。
/// 会话结束（任何原因）时必须调用 <see cref="OnClosed"/>，让传输层恢复对外连接/重连节奏。
/// </summary>
public sealed class TransportConnection
{
    public TransportConnection(Stream stream, string remoteId, string remoteName, bool isIncoming)
    {
        Stream = stream;
        RemoteId = remoteId;
        RemoteName = remoteName;
        IsIncoming = isIncoming;
    }

    /// <summary>原始双向流（socket.InputStream + OutputStream 的组合视图由传输层负责）。</summary>
    public Stream Stream { get; }

    /// <summary>链路层对端标识（蓝牙 MAC / TCP 地址）。仅用于日志与去重；设备身份以 HELLO.deviceId 为准。</summary>
    public string RemoteId { get; }

    /// <summary>对端展示名（蓝牙名 / 主机名）。</summary>
    public string RemoteName { get; }

    /// <summary>true = 对端连入；false = 本端主动连出。</summary>
    public bool IsIncoming { get; }

    /// <summary>由会话持有者（ConnectionSession）在关闭时触发。</summary>
    public Action? OnClosed { get; set; }
}

/// <summary>
/// 传输抽象：蓝牙 RFCOMM 与 TCP 回环共用同一套会话协议（设计文档 §9）。
/// 实现 必须 在已有活跃连接时暂停主动外连，并在连接关闭后按退避策略重连。
/// </summary>
public interface ITransport : IDisposable
{
    /// <summary>新链路建立（含被动接入与主动外连）。</summary>
    event EventHandler<TransportConnection>? Connected;

    /// <summary>启动监听与外连循环。返回即表示基础资源就绪（连接可以稍后陆续到来）。</summary>
    Task StartAsync(CancellationToken stoppingToken);

    /// <summary>停止监听并断开未入会话的链路。</summary>
    Task StopAsync();
}
