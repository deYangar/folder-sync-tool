using System;
using System.IO;
using System.Text.Json.Nodes;

namespace FolderSync.Core.Platform
{
    /// <summary>数据落位（软件目录 / 系统数据目录）与搬迁。AppPaths 的宿主侧：AppPaths 只做纯解析，
    /// 本类在进程最早期（任何数据访问之前）定下数据根，必要时整根搬移。
    /// 两个位置：
    ///   软件目录 = &lt;程序目录&gt;\data（绿色版用法，数据随文件夹走）
    ///   系统目录 = 平台规范数据目录（Windows %LOCALAPPDATA%\FolderSync 等）
    /// 默认软件目录；软件目录写不进去（只读挂载、装包版系统目录、macOS 应用包内）时退回系统目录。
    /// 「用户明确选了系统目录」记在系统目录 settings.json 的 DataLocation=1：只有这份记录能阻止
    /// 默认规则把系统目录的数据搬回软件目录。软件目录模式不留任何标记文件——系统目录零残留。
    /// 环境变量 FOLDERSYNC_DATA 由调用方先行短路，进到本类即视为用户没有显式指路。</summary>
    public static class DataStore
    {
        public const string PortableDirName = "data";
        public const string SettingsFileName = "settings.json";
        public const string ErrorLogName = "migrate-error.log";
        private const string RequestName = ".migrate-request";
        private const string ProbeName = ".write-probe";
        private const string LocationKey = "DataLocation";

        public enum Location { Portable = 0, System = 1 }

        /// <summary>最近一次 Resolve 里搬迁失败的说明（供启动后弹窗告知）；null = 没有失败。</summary>
        public static string? LastMigrationError { get; private set; }

        public static string PortableDir(string progDir) => Path.Combine(progDir, PortableDirName);

        /// <summary>系统数据目录。E2E 隔离测试用环境变量 FOLDERSYNC_SYSTEM_DATA 顶替：Windows 上这个位置
        /// 没法重定向，不顶替的话测试实例会去搬用户的真实数据。</summary>
        public static string SystemDir()
        {
            var overrideDir = Environment.GetEnvironmentVariable("FOLDERSYNC_SYSTEM_DATA");
            if (!string.IsNullOrWhiteSpace(overrideDir)) return Path.GetFullPath(overrideDir);
            if (OperatingSystem.IsWindows())
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FolderSync");
            if (OperatingSystem.IsMacOS())
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    "Library", "Application Support", "FolderSync");
            var xdg = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
            return string.IsNullOrWhiteSpace(xdg)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share", "FolderSync")
                : Path.Combine(xdg, "FolderSync");
        }

        /// <summary>软件目录能否存放数据。reason 给出不能的原因（设置页置灰时展示）。
        /// 探测不留下痕迹：data 目录是本次探测新建的，测完就删（选系统目录的用户程序目录里不该多出空文件夹）。</summary>
        public static bool ProbeWritable(string progDir, out string? reason)
        {
            reason = null;
            if (InsideAppBundle(progDir))
            {
                reason = "程序位于应用包内，不适合存放数据";
                return false;
            }
            var dir = PortableDir(progDir);
            var existedBefore = Directory.Exists(dir);
            try
            {
                Directory.CreateDirectory(dir);
                var probe = Path.Combine(dir, ProbeName);
                File.WriteAllText(probe, "");
                File.Delete(probe);
                return true;
            }
            catch (Exception ex)
            {
                reason = "程序目录不可写（" + ex.GetType().Name + "）";
                return false;
            }
            finally
            {
                if (!existedBefore) DeleteIfEmpty(dir);
            }
        }

        /// <summary>macOS：程序目录落在 X.app 包内。向上找以 .app 结尾的祖先目录。</summary>
        private static bool InsideAppBundle(string dir)
        {
            if (!OperatingSystem.IsMacOS()) return false;
            for (var d = new DirectoryInfo(Path.GetFullPath(dir)); d != null; d = d.Parent)
                if (d.Name.EndsWith(".app", StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        /// <summary>登记一次位置切换，重启后由 Resolve 执行（数据在运行期都开着，不能热切）。</summary>
        public static void RequestMove(string currentRoot, Location target) =>
            File.WriteAllText(Path.Combine(currentRoot, RequestName), ((int)target).ToString());

        /// <summary>撤回尚未执行的切换请求（新实例没起来时用）。</summary>
        public static void CancelMove(string currentRoot)
        {
        try { File.Delete(Path.Combine(currentRoot, RequestName)); } catch { }
        }

        /// <summary>只读定位，不搬迁：哪边有数据用哪边，都没数据按默认。给没有宿主注入的调用方兜底。</summary>
        public static string Locate(string progDir, string systemDir)
        {
            var portable = PortableDir(progDir);
            if (HasData(portable)) return portable;
            if (HasData(systemDir)) return systemDir;
            return ProbeWritable(progDir, out _) ? portable : systemDir;
        }

        /// <summary>启动解析：定数据根，执行待处理的切换请求、默认位置的归位、旧版散放数据的收拢。
        /// 必须在任何数据访问之前调用，返回值交给 AppPaths.Init。搬迁失败不抛：沿用数据完整的一侧启动，
        /// 失败说明进 LastMigrationError 与该目录的 migrate-error.log。</summary>
        public static string Resolve(string progDir, string systemDir) =>
            Resolve(progDir, systemDir, ProbeWritable(progDir, out _));

        /// <summary>同上，软件目录可写性由调用方给出（测试覆盖「写不进去」的分支；只读目录在 CI 上造不出来）。</summary>
        public static string Resolve(string progDir, string systemDir, bool portableWritable)
        {
            LastMigrationError = null;
            progDir = Path.GetFullPath(progDir);
            systemDir = Path.GetFullPath(systemDir);
            var portable = PortableDir(progDir);
            var writable = portableWritable;

            RunPendingRequest(portable, systemDir, writable);
            var root = ResolveDefault(portable, systemDir, writable);
            if (!SameDir(progDir, root))
            {
                Directory.CreateDirectory(root);   // 软件目录可能尚未建（探测不留痕迹）
                root = CollectLegacy(progDir, root);
            }
            return root;
        }

        /// <summary>设置页登记的切换：请求文件在当前数据根里，内容是目标位置编号。</summary>
        private static void RunPendingRequest(string portable, string systemDir, bool writable)
        {
            foreach (var src in new[] { portable, systemDir })
            {
                var request = Path.Combine(src, RequestName);
                if (!File.Exists(request)) continue;
                Location want;
                try
                {
                    want = int.TryParse(File.ReadAllText(request).Trim(), out var n) && n == (int)Location.System
                        ? Location.System : Location.Portable;
                    File.Delete(request);   // 无论成败只执行这一次：失败由人看过说明后重新发起
                }
                catch (Exception ex)
                {
                    Fail(src, "读取位置切换请求", ex);
                    continue;
                }
                var dst = want == Location.System ? systemDir : portable;
                try
                {
                    if (want == Location.Portable && !writable)
                        throw new IOException("程序目录当前不可写");
                    MoveRoot(src, dst);
                    DeleteIfEmpty(src);
                    WriteLocation(dst, want);
                }
                catch (Exception ex)
                {
                    Fail(src, want == Location.System ? "数据移到系统数据目录" : "数据移到软件目录", ex);
                }
                return;   // 同一时刻只会有一份请求
            }
        }

        /// <summary>默认归位（没有切换请求时）。两端都有数据时以软件目录为准（它只可能来自上次搬迁成功）。</summary>
        private static string ResolveDefault(string portable, string systemDir, bool writable)
        {
            if (writable)
            {
                if (HasData(portable)) return portable;
                var chosen = ReadLocation(systemDir);
                if (chosen == (int)Location.System) return systemDir;
                if (HasData(systemDir))
                {
                    try
                    {
                        MoveRoot(systemDir, portable);
                        DeleteIfEmpty(systemDir);
                    }
                    catch (Exception ex)
                    {
                        Fail(systemDir, "数据归位到软件目录", ex);
                        return systemDir;
                    }
                }
                return portable;
            }
            if (HasData(systemDir)) return systemDir;
            if (HasData(portable))
            {
                try
                {
                    MoveRoot(portable, systemDir);
                    DeleteIfEmpty(portable);
                }
                catch (Exception ex)
                {
                    Fail(portable, "数据移到系统数据目录", ex);
                    return portable;   // 程序目录只读时在这里多半写不了，但数据完整；说明会随弹窗给出
                }
                return systemDir;
            }
            return systemDir;
        }

        /// <summary>旧版（数据直接散放在程序目录根下）收拢进数据根。数据库搬不动且数据根没有数据库时
        /// 沿用程序目录启动——否则按无历史新建空库，任务看着像全丢了。</summary>
        private static string CollectLegacy(string progDir, string root)
        {
            var hasDbAtRoot = File.Exists(Path.Combine(root, "foldersync.db"));
            var dbMoved = true;
            foreach (var name in new[] { "foldersync.db", "foldersync.db-wal", "foldersync.db-shm" })
            {
                var src = Path.Combine(progDir, name);
                if (!File.Exists(src)) continue;
                var dst = Path.Combine(root, name);
                if (File.Exists(dst)) continue;
                try { MoveItem(src, dst); }
                catch (Exception ex) { dbMoved = false; Fail(progDir, "收拢旧版数据", ex); }
            }
            if (!dbMoved && !hasDbAtRoot && File.Exists(Path.Combine(progDir, "foldersync.db")))
                return progDir;
            foreach (var name in new[] { "versions", "sync-index" })
            {
                var src = Path.Combine(progDir, name);
                if (!Directory.Exists(src)) continue;
                var dst = Path.Combine(root, name);
                if (Directory.Exists(dst)) continue;
                try { MoveItem(src, dst); }
                catch (Exception ex) { Fail(progDir, "收拢旧版数据", ex); }
            }
            return root;
        }

        private static bool HasData(string dir) =>
            File.Exists(Path.Combine(dir, "foldersync.db"))
            || Directory.Exists(Path.Combine(dir, "versions"))
            || Directory.Exists(Path.Combine(dir, "sync-index"))
            || File.Exists(Path.Combine(dir, SettingsFileName));

        /// <summary>读 settings.json 里的 DataLocation；文件或键不存在返回 null。</summary>
        private static int? ReadLocation(string dir)
        {
            var path = Path.Combine(dir, SettingsFileName);
            try
            {
                if (!File.Exists(path)) return null;
                var node = JsonNode.Parse(File.ReadAllText(path));
                return node?[LocationKey] is JsonValue v && v.TryGetValue<int>(out var n) ? n : null;
            }
            catch { return null; }
        }

        /// <summary>只改写 settings.json 的 DataLocation 一个键，其余设置原样保留；临时文件 + 原子替换。</summary>
        private static void WriteLocation(string dir, Location location)
        {
            var path = Path.Combine(dir, SettingsFileName);
            JsonObject obj;
            try
            {
                obj = File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? new JsonObject() : new JsonObject();
            }
            catch { obj = new JsonObject(); }
            obj[LocationKey] = (int)location;
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, obj.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
            File.Move(tmp, path, overwrite: true);
        }

        /// <summary>整根搬移：源目录下全部条目（数据库、版本库、索引、日志、设置、锁、崩溃日志）。
        /// 目标必须不存在或为空目录——两端都有数据时不合并，直接判失败交给人处理。
        /// 任何一步失败即清掉本次已搬到目标的条目后抛出，源始终完整。</summary>
        internal static void MoveRoot(string src, string dst)
        {
            src = Path.GetFullPath(src);
            dst = Path.GetFullPath(dst);
            if (SameDir(src, dst)) throw new IOException($"源与目标是同一个目录: {src}");
            var existedBefore = Directory.Exists(dst);
            if (existedBefore && Directory.GetFileSystemEntries(dst).Length > 0)
                throw new IOException($"目标目录已有内容，未合并: {dst}");
            Directory.CreateDirectory(dst);
            try
            {
                foreach (var entry in Directory.GetFileSystemEntries(src))
                    MoveItem(entry, Path.Combine(dst, Path.GetFileName(entry)));
            }
            catch
            {
                foreach (var entry in Directory.GetFileSystemEntries(dst))
                {
                    try
                    {
                        if (Directory.Exists(entry)) Directory.Delete(entry, recursive: true);
                        else File.Delete(entry);
                    }
                    catch { }
                }
                if (!existedBefore) { try { Directory.Delete(dst); } catch { } }
                throw;
            }
        }

        /// <summary>移动单个文件或目录。同卷重命名（瞬时）；跨卷复制 + 长度与修改时间核对后删源。</summary>
        private static void MoveItem(string src, string dst)
        {
            if (Directory.Exists(src))
            {
                try
                {
                    Directory.Move(src, dst);
                    return;
                }
                catch (IOException) when (Directory.Exists(src) && !Directory.Exists(dst))
                {
                    // 跨设备：重命名不被允许，走下面的复制
                }
                CopyDir(src, dst);
                Directory.Delete(src, recursive: true);
                return;
            }
            try
            {
                File.Move(src, dst);
                return;
            }
            catch (IOException) when (File.Exists(src) && !File.Exists(dst))
            {
                // 跨设备
            }
            CopyFileChecked(src, dst);
            File.Delete(src);
        }

        private static void CopyFileChecked(string src, string dst)
        {
            File.Copy(src, dst, overwrite: false);
            if (new FileInfo(dst).Length != new FileInfo(src).Length)
                throw new IOException($"跨卷复制长度不一致: {src}");
            File.SetLastWriteTimeUtc(dst, File.GetLastWriteTimeUtc(src));
        }

        private static void CopyDir(string src, string dst)
        {
            Directory.CreateDirectory(dst);
            foreach (var f in Directory.GetFiles(src)) CopyFileChecked(f, Path.Combine(dst, Path.GetFileName(f)));
            foreach (var d in Directory.GetDirectories(src)) CopyDir(d, Path.Combine(dst, Path.GetFileName(d)));
            try { Directory.SetLastWriteTimeUtc(dst, Directory.GetLastWriteTimeUtc(src)); } catch { }
        }

        /// <summary>搬迁失败：记进源目录的 migrate-error.log（随数据走）并留待启动后弹窗。</summary>
        private static void Fail(string dir, string what, Exception ex)
        {
            var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {what}失败，本次沿用现有位置: {ex.Message}";
            LastMigrationError = LastMigrationError == null ? line : LastMigrationError + "\n" + line;
            try
            {
                Directory.CreateDirectory(dir);
                File.AppendAllText(Path.Combine(dir, ErrorLogName), line + "\n");
            }
            catch { }
        }

        private static void DeleteIfEmpty(string dir)
        {
            try
            {
                if (Directory.Exists(dir) && Directory.GetFileSystemEntries(dir).Length == 0)
                    Directory.Delete(dir);
            }
            catch { }
        }

        /// <summary>两个路径是否指向同一个目录（Windows 不分大小写）。</summary>
        public static bool SameDir(string a, string b) =>
            string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }
}
