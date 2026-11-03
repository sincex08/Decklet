using System.Diagnostics;
using Avalonia;

namespace Decklet.App;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        // 看门狗自检模式（计划任务每分钟调用）：在主进程缺席时静默拉起，然后立即退出
        if (args.Contains("--watchdog-check"))
        {
            RunWatchdogCheck();
            return;
        }
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    private static void RunWatchdogCheck()
    {
        try
        {
            bool acquired;
            using (var mutex = new Mutex(false, @"Local\Decklet.SingleInstance"))
            {
                try
                {
                    acquired = mutex.WaitOne(0);
                    if (acquired) mutex.ReleaseMutex();
                }
                catch (AbandonedMutexException)
                {
                    acquired = true;   // 上一个持有者已崩溃，视为缺席 → 拉起
                }
            }
            // 未拿到锁 = 主实例正在运行；拿到锁 = 没有实例在跑，需要拉起
            if (!acquired) return;

            var exe = Environment.ProcessPath;
            if (exe is null) return;
            Process.Start(new ProcessStartInfo { FileName = exe, UseShellExecute = true });
        }
        catch
        {
            // 看门狗路径必须静默：任何失败都不弹窗、不阻塞
        }
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .LogToTrace();
}
