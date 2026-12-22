using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Media.Imaging;

namespace Decklet.Services.Cliphopper.Clipboard;

/// <summary>
/// 剪贴板监听与写入（设计文档 §10）：
/// 专用 STA 线程 + message-only 窗口 + AddClipboardFormatListener。文本走 CF_UNICODETEXT，
/// 图片走 WPF Clipboard API（读 GetImage → PNG 字节，写 SetImage）；剪贴板同时含文本与
/// 图片时只同步文本。本机复制 → TextCopied / ImageCopied 事件；远端写入 → WriteRemote /
/// WriteRemoteImage。防回环以剪贴板序列号为准，时间窗（默认 3s）只作为剪贴板管理器重写
/// 同样内容时的兜底，避免「远端写入后 3 秒内用户复制了别的内容」被误吞。
/// </summary>
public sealed class ClipboardService : IDisposable
{
    private const uint CF_UNICODETEXT = 13;
    private const uint CF_DIB = 8;
    private const uint CF_DIBV5 = 17;
    private const int WM_CLIPBOARDUPDATE = 0x031D;
    private const int WM_APP_DISPATCH = 0x8001; // WM_APP + 1
    private const int WM_QUIT = 0x0012;
    private static readonly IntPtr HWND_MESSAGE = new(-3);

    public event Action<string>? TextCopied;

    /// <summary>本机复制了图片（PNG 字节，像素宽高）。文本优先：剪贴板同时含文本时不触发。</summary>
    public event Action<byte[], int, int>? ImageCopied;

    private readonly ConcurrentQueue<Action> _dispatchQueue = new();
    private readonly ManualResetEventSlim _ready = new(false);
    private readonly WndProcDelegate _wndProcDelegate; // 防止委托被回收
    private readonly object _startGate = new();

    private Thread? _thread;
    private IntPtr _hwnd;
    private ushort _classAtom;
    private string _className = string.Empty;
    private uint _threadId;
    private volatile bool _started;
    private uint _lastWriteSequence;
    private string? _lastRemoteText;
    private string? _lastRemoteImageHash;
    private string? _lastLocalImageHash;
    private long _lastLocalImageAtMs;
    private long _lastRemoteWriteTicks;
    private int _ignoreRemoteForMs = 3000;
    private bool _disposed;

    public ClipboardService()
    {
        _wndProcDelegate = WndProc;
    }

    /// <summary>防回环窗口宽度（毫秒）。启动前设置。</summary>
    public int IgnoreRemoteForMs { get => _ignoreRemoteForMs; set => _ignoreRemoteForMs = Math.Max(100, value); }

    /// <summary>STA 线程是否已就绪（窗口已创建并已注册剪贴板监听）。</summary>
    public bool IsRunning => _started;

    public void Start()
    {
        lock (_startGate)
        {
            if (_started || _disposed)
            {
                return;
            }
            _thread = new Thread(ThreadMain)
            {
                Name = "decklet-cliphopper-clipboard",
                IsBackground = true,
            };
            _thread.SetApartmentState(ApartmentState.STA);
            _thread.Start();
            _ready.Wait(TimeSpan.FromSeconds(5));
        }
    }

    /// <summary>远端文本写入本地剪贴板（跨线程安全；写入前登记防回环窗口）。</summary>
    public void WriteRemote(string text)
    {
        if (!_started || string.IsNullOrEmpty(text))
        {
            return;
        }
        // Fire-and-forget: this runs on the session's read loop, and blocking it for up
        // to 2 s per text (while the STA thread is busy) stalls the link for nothing.
        StaPost(() =>
        {
            Volatile.Write(ref _lastRemoteWriteTicks, Environment.TickCount64);
            _lastRemoteText = text;
            WriteClipboardNow(text);
        });
    }

    /// <summary>远端图片写入本地剪贴板（跨线程安全；PNG 解码后 SetImage）。</summary>
    public void WriteRemoteImage(byte[] png)
    {
        if (!_started || png is null || png.Length == 0)
        {
            return;
        }
        StaPost(() =>
        {
            Volatile.Write(ref _lastRemoteWriteTicks, Environment.TickCount64);
            WriteImageClipboardNow(png);
        });
    }

    /// <summary>读取当前剪贴板文本（仅诊断用）。</summary>
    public string? ReadText()
    {
        if (!_started)
        {
            return null;
        }
        string? result = null;
        StaInvoke(() => result = ReadClipboardNow());
        return result;
    }

    private void StaPost(Action action)
    {
        if (!_started)
        {
            return;
        }

        _dispatchQueue.Enqueue(() =>
        {
            try
            {
                action();
            }
            catch
            {
                // 剪贴板操作的失败不影响服务寿命
            }
        });
        PostMessageW(_hwnd, WM_APP_DISPATCH, IntPtr.Zero, IntPtr.Zero);
    }

    private void StaInvoke(Action action)
    {
        if (!_started)
        {
            return;
        }
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _dispatchQueue.Enqueue(() =>
        {
            try
            {
                action();
                tcs.TrySetResult();
            }
            catch
            {
                tcs.TrySetResult(); // 剪贴板操作的失败不影响服务寿命
            }
        });
        PostMessageW(_hwnd, WM_APP_DISPATCH, IntPtr.Zero, IntPtr.Zero);
        tcs.Task.Wait(TimeSpan.FromSeconds(2));
    }

    // ---------------- STA 线程主体 ----------------

    private void ThreadMain()
    {
        _threadId = GetCurrentThreadId();
        _className = "DeckletCliphopper_" + Guid.NewGuid().ToString("N");

        var wc = new WNDCLASSW
        {
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProcDelegate),
            hInstance = GetModuleHandleW(null),
            lpszClassName = _className,
        };
        _classAtom = RegisterClassW(ref wc);
        if (_classAtom == 0)
        {
            _ready.Set();
            return;
        }

        _hwnd = CreateWindowExW(
            0, (IntPtr)_classAtom, "DeckletClipHopper", 0, 0, 0, 0, 0,
            HWND_MESSAGE, IntPtr.Zero, wc.hInstance, IntPtr.Zero);
        if (_hwnd == IntPtr.Zero)
        {
            _ready.Set();
            return;
        }

        if (!AddClipboardFormatListener(_hwnd))
        {
            DestroyWindow(_hwnd);
            _ready.Set();
            return;
        }

        _started = true;
        _ready.Set();

        // 消息循环：GetMessage 返回 0（WM_QUIT）时退出
        while (GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            TranslateMessage(ref msg);
            DispatchMessageW(ref msg);
        }

        RemoveClipboardFormatListener(_hwnd);
        if (_hwnd != IntPtr.Zero)
        {
            DestroyWindow(_hwnd);
        }
        if (_classAtom != 0)
        {
            var cn = _className;
            UnregisterClassW(cn, GetModuleHandleW(null));
        }
        _started = false;
    }

    private IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case WM_CLIPBOARDUPDATE:
                OnClipboardChanged();
                return IntPtr.Zero;

            case WM_APP_DISPATCH:
                while (_dispatchQueue.TryDequeue(out var action))
                {
                    try
                    {
                        action();
                    }
                    catch
                    {
                        // 单个任务失败不中断队列
                    }
                }
                return IntPtr.Zero;
        }
        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private void OnClipboardChanged()
    {
        try
        {
            // Our own write: the sequence number matches the one captured right after
            // SetClipboardData. This is exact, so a user copy that lands within the
            // time window is still forwarded (the window alone used to swallow it).
            if (_lastWriteSequence != 0 && GetClipboardSequenceNumber() == _lastWriteSequence)
            {
                return;
            }

            long last = Volatile.Read(ref _lastRemoteWriteTicks);
            long now = Environment.TickCount64;

            // 文本优先：截图工具常同时放入文本与图片，只同步文本避免重复。
            if (IsClipboardFormatAvailable(CF_UNICODETEXT))
            {
                var text = ReadClipboardNow();
                if (string.IsNullOrEmpty(text))
                {
                    return;
                }

                if (last != 0 && now - last < _ignoreRemoteForMs
                    && string.Equals(text, Volatile.Read(ref _lastRemoteText), StringComparison.Ordinal))
                {
                    return; // 剪贴板管理器重写了我们刚放入的远端文本：兜底防回环
                }

                TextCopied?.Invoke(text);
                return;
            }

            // 无文本：尝试图片（CF_DIBV5 / CF_DIB / PNG 注册格式，WPF ContainsImage 一并检查）
            var image = ReadImageNow();
            if (image is null)
            {
                return;
            }

            string hash = Sha256Hex(image.Value.Png);
            if (last != 0 && now - last < _ignoreRemoteForMs
                && string.Equals(hash, Volatile.Read(ref _lastRemoteImageHash), StringComparison.Ordinal))
            {
                return; // 剪贴板管理器重写了我们刚放入的远端图片：兜底防回环
            }

            // 剪贴板通知偶发双触发（毫秒间隔）：同内容的图片短窗去重，避免重复发送。
            var localHash = Volatile.Read(ref _lastLocalImageHash);
            var localAt = Interlocked.Read(ref _lastLocalImageAtMs);
            if (localAt != 0 && now - localAt < 2000
                && string.Equals(hash, localHash, StringComparison.Ordinal))
            {
                return;
            }

            Volatile.Write(ref _lastLocalImageHash, hash);
            Interlocked.Exchange(ref _lastLocalImageAtMs, now);
            ImageCopied?.Invoke(image.Value.Png, image.Value.Width, image.Value.Height);
        }
        catch
        {
            // 剪贴板读取失败：跳过本次
        }
    }

    private void WriteClipboardNow(string text)
    {
        if (!OpenClipboard(_hwnd))
        {
            return;
        }
        try
        {
            EmptyClipboard();
            int bytes = (text.Length + 1) * 2;
            IntPtr hGlobal = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)bytes);
            if (hGlobal == IntPtr.Zero)
            {
                return;
            }
            IntPtr ptr = GlobalLock(hGlobal);
            if (ptr == IntPtr.Zero)
            {
                GlobalFree(hGlobal);
                return;
            }
            try
            {
                byte[] data = new byte[bytes];
                Encoding.Unicode.GetBytes(text, 0, text.Length, data, 0);
                // 末尾的 '\0' 已由 (text.Length + 1) 分配并保持为零
                Marshal.Copy(data, 0, ptr, bytes);
            }
            finally
            {
                GlobalUnlock(hGlobal);
            }
            if (SetClipboardData(CF_UNICODETEXT, hGlobal) == IntPtr.Zero)
            {
                GlobalFree(hGlobal); // 仅在 SetClipboardData 失败时释放
                return;
            }

            _lastWriteSequence = GetClipboardSequenceNumber();
        }
        finally
        {
            CloseClipboard();
        }
    }

    private string? ReadClipboardNow()
    {
        if (!IsClipboardFormatAvailable(CF_UNICODETEXT))
        {
            return null;
        }
        // 剪贴板可能被其他进程短暂锁住：重试打开
        for (int attempt = 0; attempt < 10; attempt++)
        {
            if (OpenClipboard(_hwnd))
            {
                try
                {
                    IntPtr h = GetClipboardData(CF_UNICODETEXT);
                    if (h == IntPtr.Zero)
                    {
                        return null;
                    }
                    IntPtr ptr = GlobalLock(h);
                    if (ptr == IntPtr.Zero)
                    {
                        return null;
                    }
                    try
                    {
                        return Marshal.PtrToStringUni(ptr);
                    }
                    finally
                    {
                        GlobalUnlock(h);
                    }
                }
                finally
                {
                    CloseClipboard();
                }
            }
            Thread.Sleep(15);
        }
        return null;
    }

    /// <summary>
    /// 读取剪贴板图片并编码为 PNG。必须在 STA 线程调用（WPF Clipboard API）。
    /// 返回 PNG 字节与像素尺寸；无图片或读取失败返回 null。
    /// </summary>
    private (byte[] Png, int Width, int Height)? ReadImageNow()
    {
        if (!System.Windows.Clipboard.ContainsImage())
        {
            return null;
        }
        var source = System.Windows.Clipboard.GetImage();
        if (source is null)
        {
            return null;
        }
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(source));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        return (ms.ToArray(), source.PixelWidth, source.PixelHeight);
    }

    /// <summary>PNG → BitmapImage（OnLoad 解码后立即释放流）→ SetImage。必须在 STA 线程调用。</summary>
    private void WriteImageClipboardNow(byte[] png)
    {
        try
        {
            var image = new System.Windows.Media.Imaging.BitmapImage();
            using var ms = new MemoryStream(png);
            image.BeginInit();
            image.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
            image.StreamSource = ms;
            image.EndInit();
            image.Freeze();
            System.Windows.Clipboard.SetImage(image);
            _lastWriteSequence = GetClipboardSequenceNumber();

            // 兜底指纹：写完立刻从剪贴板读回再编码 PNG —— 与监听侧读路径完全一致，
            // 剪贴板管理器保真重写时两侧哈希相同（拦截），用户复制新图时不同（放行）。
            var readBack = ReadImageNow();
            Volatile.Write(ref _lastRemoteImageHash, readBack is null ? null : Sha256Hex(readBack.Value.Png));
        }
        catch
        {
            // 图片解码或剪贴板写入失败：忽略（文本链路不受影响）
        }
    }

    private static string Sha256Hex(byte[] data)
    {
        using var sha = System.Security.Cryptography.SHA256.Create();
        return Convert.ToHexString(sha.ComputeHash(data));
    }

    public void Stop()
    {
        lock (_startGate)
        {
            if (!_started)
            {
                return;
            }
            if (_threadId != 0)
            {
                PostThreadMessageW(_threadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
            }
            _thread?.Join(TimeSpan.FromSeconds(3));
            _thread = null;
            _started = false;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        Stop();
        _ready.Dispose();
    }

    // ---------------- Win32 互操作 ----------------

    private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSW
    {
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public int ptX;
        public int ptY;
    }

    private const uint GMEM_MOVEABLE = 0x0002;

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassW(ref WNDCLASSW lpWndClass);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(
        uint dwExStyle, IntPtr lpClassName, string lpWindowName, uint dwStyle,
        int x, int y, int width, int height, IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool UnregisterClassW(string lpClassName, IntPtr hInstance);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProcW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern int GetMessageW(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessageW(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern bool PostMessageW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool PostThreadMessageW(uint threadId, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);

    [DllImport("user32.dll")]
    private static extern bool AddClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool OpenClipboard(IntPtr hWndNewOwner);

    [DllImport("user32.dll")]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll")]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll")]
    private static extern bool IsClipboardFormatAvailable(uint format);

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    [DllImport("user32.dll")]
    private static extern IntPtr GetClipboardData(uint format);

    [DllImport("user32.dll")]
    private static extern IntPtr SetClipboardData(uint format, IntPtr hMem);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalAlloc(uint flags, UIntPtr bytes);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll")]
    private static extern bool GlobalUnlock(IntPtr hMem);

    [DllImport("kernel32.dll")]
    private static extern UIntPtr GlobalSize(IntPtr hMem);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalFree(IntPtr hMem);
}
