using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
#if !NO_GUI
// CLI-only 变体（IncludeGUI=false，linux-x86）不引用 Avalonia：本文件只有退出应用这一步用到它
using Avalonia.Controls.ApplicationLifetimes;
#endif
using FolderSync.Core.Platform;

namespace FolderSync.App.Services;

/// <summary>数据存放位置（设置页「数据存放位置」）的查询与切换。
/// 数据在运行期全开着（数据库、版本库、日志、实时监听），位置不能热切：
/// 切换 = 在当前数据根登记请求 → 起新进程并等本进程退出 → 新进程在打开任何数据之前整根搬迁。</summary>
internal static class DataLocationService
{
    public static string ProgDir => AppContext.BaseDirectory;

    /// <summary>环境变量指路时位置不由设置决定，整个选项不可改。</summary>
    public static bool EnvOverride =>
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("FOLDERSYNC_DATA"));

    public static DataStore.Location Current =>
        DataStore.SameDir(AppPaths.Root, DataStore.PortableDir(ProgDir))
            ? DataStore.Location.Portable : DataStore.Location.System;

    public static string PathOf(DataStore.Location location) =>
        location == DataStore.Location.Portable ? DataStore.PortableDir(ProgDir) : DataStore.SystemDir();

    public static bool PortableAvailable(out string? reason) => DataStore.ProbeWritable(ProgDir, out reason);

    /// <summary>数据根总大小（设置页确认框展示；版本库可达几万文件，放后台线程）。</summary>
    public static long DataSize()
    {
        try { return DirSize(new DirectoryInfo(AppPaths.Root)); }
        catch { return 0; }
    }

    private static long DirSize(DirectoryInfo dir)
    {
        long total = 0;
        try
        {
            foreach (var f in dir.EnumerateFiles()) total += f.Length;
            foreach (var d in dir.EnumerateDirectories()) total += DirSize(d);
        }
        catch { }
        return total;
    }

    /// <summary>搬迁前检查，返回阻止切换的原因；null = 可以切。</summary>
    public static string? BlockReason(DataStore.Location target)
    {
        var dst = PathOf(target);
        if (Directory.Exists(dst) && Directory.GetFileSystemEntries(dst).Length > 0
            && !DataStore.SameDir(dst, AppPaths.Root))
            return "目标目录已经有内容，为避免两份数据混在一起，没有搬迁。请先处理该目录：\n" + dst;
        var job = JobUnder(dst);
        if (job != null)
            return $"任务「{job}」的文件夹落在目标数据目录之内，搬过去会让该任务同步自己的数据。请先在任务设置里把文件夹移开。";
        return null;
    }

    /// <summary>有没有任务的某一侧在 dir 之下（含 dir 本身）。只读直连任务库，不惊动引擎。</summary>
    private static string? JobUnder(string dir)
    {
        var dbPath = AppPaths.DbPath;
        if (!File.Exists(dbPath)) return null;
        try
        {
            var cs = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = dbPath, Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly };
            using var conn = new Microsoft.Data.Sqlite.SqliteConnection(cs.ToString());
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT name, left_path, right_path FROM jobs";
            using var r = cmd.ExecuteReader();
            var prefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir)) + Path.DirectorySeparatorChar;
            while (r.Read())
            {
                foreach (var ord in new[] { 1, 2 })
                {
                    var p = r.GetString(ord);
                    if (string.IsNullOrWhiteSpace(p)) continue;
                    var full = Path.GetFullPath(p);
                    if (full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                        || prefix.StartsWith(Path.TrimEndingDirectorySeparator(full) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                        return r.GetString(0);
                }
            }
        }
        catch { /* 库暂时读不了：交给搬迁本身的校验 */ }
        return null;
    }

    /// <summary>登记切换并重启。调用前须已过 BlockReason 与用户确认。</summary>
    public static void RestartTo(DataStore.Location target)
    {
        DataStore.RequestMove(AppPaths.Root, target);
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("取不到本程序的路径，无法重启");
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = ProgDir };
        psi.ArgumentList.Add("--wait-exit");
        psi.ArgumentList.Add(Environment.ProcessId.ToString());
        try
        {
            Process.Start(psi);
        }
        catch
        {
            // 新实例没起来：撤回请求，否则用户下次启动会被一次没完成的操作意外搬走数据
            DataStore.CancelMove(AppPaths.Root);
            throw;
        }
#if !NO_GUI
        if (Avalonia.Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desk)
            desk.Shutdown();
#else
        // CLI-only 没有设置页，走不到这里；真走到了就直接退出，让等在 --wait-exit 的新进程去搬迁
        Environment.Exit(0);
#endif
    }
}
