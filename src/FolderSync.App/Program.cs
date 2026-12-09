using System;
#if !NO_GUI
using Avalonia;
#endif
using FolderSync.Core.Platform;

namespace FolderSync.App;

internal static class Program
{
    public static void Main(string[] args)
    {
        // 位置切换后的重启：等旧实例（持有数据库与单实例互斥）真正退出再往下走
        args = WaitForPreviousInstance(args);

        // 平台装配 + 数据目录定位（含必要的搬迁）必须先于一切数据访问。
        // CLI 无头模式抢占判定（GUI 变体在 App.OnFrameworkInitializationCompleted 之前，不建任何窗口）。
        Platform.Init(FolderSync.Platforms.PlatformImpl.SelectForCurrentOS());
        AppPaths.Init(ResolveDataRoot());

        if (Cli.TryRun(args, out var cliExit))
            Environment.Exit(cliExit);

#if !NO_GUI
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
#else
        // CLI-only 变体（linux-x86）：无 GUI 参数时提示用法退出
        Console.WriteLine("FolderSync CLI（此构建不含图形界面）");
        Console.WriteLine("用法: FolderSync --run <任务名> | --run-all | --analyze <任务名> | --list");
#endif
    }

    /// <summary>数据根：FOLDERSYNC_DATA 显式指路时原样使用、不搬迁；否则按 DataStore 的默认规则定位
    /// （软件目录\data 优先，写不进去退回系统数据目录，带上待执行的位置切换）。</summary>
    private static string ResolveDataRoot() =>
        Environment.GetEnvironmentVariable("FOLDERSYNC_DATA") is { Length: > 0 } env
            ? env
            : DataStore.Resolve(AppContext.BaseDirectory, DataStore.SystemDir());

    /// <summary>摘掉 --wait-exit &lt;pid&gt; 并等该进程退出（上限 20 秒）。放在参数末尾，不影响 CLI 子集判定。</summary>
    private static string[] WaitForPreviousInstance(string[] args)
    {
        var at = Array.FindIndex(args, a => string.Equals(a, "--wait-exit", StringComparison.OrdinalIgnoreCase));
        if (at < 0 || at + 1 >= args.Length || !int.TryParse(args[at + 1], out var pid)) return args;
        try
        {
            using var prev = System.Diagnostics.Process.GetProcessById(pid);
            prev.WaitForExit(20_000);
        }
        catch { /* 旧实例已不在：正是要等的结果 */ }
        var rest = new string[args.Length - 2];
        Array.Copy(args, 0, rest, 0, at);
        Array.Copy(args, at + 2, rest, at, args.Length - at - 2);
        return rest;
    }

#if !NO_GUI
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .LogToTrace();
#endif
}
