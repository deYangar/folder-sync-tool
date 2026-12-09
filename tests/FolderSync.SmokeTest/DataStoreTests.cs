using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FolderSync.Core.Platform;

namespace FolderSync.SmokeTest
{
    /// <summary>数据落位套件：软件目录 / 系统数据目录的默认规则、设置页切换（请求 + 重启搬迁）、
    /// 失败回滚、旧版散放数据收拢。全部在临时目录里做，系统目录也换成临时路径，不碰真实数据目录。
    /// 并入 datapath 套件运行（CI 四平台同一份清单）。</summary>
    internal static class DataStoreTests
    {
        private static int _fail;

        private static void Check(bool cond, string name, string extra = "")
        {
            Console.WriteLine($"{(cond ? "PASS" : "FAIL")}  {name}" + (extra.Length > 0 ? $" ({extra})" : ""));
            if (!cond) _fail++;
        }

        private static string _base = "";

        /// <summary>一组互不相干的程序目录 / 系统目录。</summary>
        private static (string prog, string sys) Fresh()
        {
            var d = Path.Combine(_base, Guid.NewGuid().ToString("N")[..8]);
            var prog = Path.Combine(d, "app");
            var sys = Path.Combine(d, "sysdata", "FolderSync");
            Directory.CreateDirectory(prog);
            return (prog, sys);
        }

        private static string P(string prog) => DataStore.PortableDir(prog);

        /// <summary>造一份数据根：数据库三件、版本库、索引、日志与报告、设置、锁、历史标记。</summary>
        private static void Seed(string root, string tag)
        {
            Directory.CreateDirectory(root);
            File.WriteAllText(Path.Combine(root, "foldersync.db"), "db:" + tag);
            File.WriteAllText(Path.Combine(root, "foldersync.db-wal"), "wal:" + tag);
            Directory.CreateDirectory(Path.Combine(root, "versions", "abc123"));
            File.WriteAllText(Path.Combine(root, "versions", "abc123", "chunk-0"), new string('x', 4096) + tag);
            Directory.CreateDirectory(Path.Combine(root, "sync-index"));
            File.WriteAllText(Path.Combine(root, "sync-index", "job1.dat"), "idx:" + tag);
            Directory.CreateDirectory(Path.Combine(root, "logs", "reports", "job1"));
            File.WriteAllText(Path.Combine(root, "logs", "reports", "job1", "run1.md"), "# run " + tag);
            File.WriteAllText(Path.Combine(root, "logs", "job1.state.txt"), "state " + tag);
            Directory.CreateDirectory(Path.Combine(root, "locks"));
            File.WriteAllText(Path.Combine(root, "locks", "job1.lock"), "");
            File.WriteAllText(Path.Combine(root, ".foldersync-migrated"), "old marker " + tag);
        }

        private static string[] Inventory(string root) =>
            Directory.Exists(root)
                ? Directory.GetFileSystemEntries(root, "*", SearchOption.AllDirectories)
                    .Select(p => Path.GetRelativePath(root, p)).OrderBy(x => x, StringComparer.Ordinal).ToArray()
                : Array.Empty<string>();


        /// <summary>搬迁前的对照：相对路径 → 文本内容（目录记成 null）。</summary>
        private static System.Collections.Generic.Dictionary<string, string?> Snapshot(string root) =>
            Directory.GetFileSystemEntries(root, "*", SearchOption.AllDirectories)
                .Where(p => Path.GetRelativePath(root, p) != DataStore.ErrorLogName)   // 失败说明随数据走，不算数据
                .ToDictionary(p => Path.GetRelativePath(root, p),
                    p => Directory.Exists(p) ? null : File.ReadAllText(p));

        private static bool Matches(System.Collections.Generic.Dictionary<string, string?> want, string root, out string detail)
        {
            detail = "";
            var have = Directory.Exists(root) ? Snapshot(root) : new System.Collections.Generic.Dictionary<string, string?>();
            if (want.Count != have.Count || want.Keys.Except(have.Keys).Any() || have.Keys.Except(want.Keys).Any())
            {
                detail = $"清单不一致 期望 {want.Count} 项 实得 {have.Count} 项";
                return false;
            }
            foreach (var kv in want)
            {
                if (kv.Value != null && have[kv.Key] != kv.Value)
                {
                    detail = "内容不一致: " + kv.Key;
                    return false;
                }
            }
            return true;
        }

        public static Task<int> RunAll()
        {
            _base = Path.Combine(Path.GetTempPath(), "fsdatastore_" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(_base);
            try
            {
                RunCases();
            }
            catch (Exception ex)
            {
                Check(false, "套件未抛异常", ex.ToString());
            }
            finally
            {
                try { Directory.Delete(_base, true); } catch { }
            }
            Console.WriteLine(_fail == 0 ? "=== datastore 全部通过 ===" : $"=== datastore {_fail} 项失败 ===");
            return Task.FromResult(_fail);
        }

        private static void RunCases()
        {
            // 1 全新安装、程序目录可写：默认进软件目录
            var (prog, sys) = Fresh();
            var root = DataStore.Resolve(prog, sys);
            Check(DataStore.SameDir(root, P(prog)) && Directory.Exists(P(prog)), "全新安装默认落软件目录 data", root);

            // 2 软件目录已有数据：原样使用，系统目录不建
            (prog, sys) = Fresh();
            Seed(P(prog), "portable");
            root = DataStore.Resolve(prog, sys);
            Check(DataStore.SameDir(root, P(prog)) && !Directory.Exists(sys), "软件目录有数据则沿用", root);

            // 3 一直落系统目录的老用户（没有明确选过）：归位到软件目录，系统目录清空删除
            (prog, sys) = Fresh();
            Seed(sys, "legacy-sys");
            var want = Snapshot(sys);
            root = DataStore.Resolve(prog, sys);
            Check(DataStore.SameDir(root, P(prog)), "系统目录的数据归位到软件目录", root);
            Check(Matches(want, P(prog), out var why), "归位后数据逐项一致", why);
            Check(!Directory.Exists(sys), "归位后系统目录不残留");
            Check(DataStore.LastMigrationError == null, "归位无错误");

            // 4 用户明确选过系统目录：保持不动
            (prog, sys) = Fresh();
            Seed(sys, "chosen");
            File.WriteAllText(Path.Combine(sys, "settings.json"), "{\n  \"ThemeMode\": 2,\n  \"DataLocation\": 1\n}");
            root = DataStore.Resolve(prog, sys);
            Check(DataStore.SameDir(root, sys) && !Directory.Exists(P(prog)), "明确选过系统目录则不搬", root);

            // 5 程序目录写不进去：系统目录为准；软件目录若有数据则搬出去
            (prog, sys) = Fresh();
            root = DataStore.Resolve(prog, sys, portableWritable: false);
            Check(DataStore.SameDir(root, sys), "程序目录不可写且都无数据 → 系统目录", root);
            (prog, sys) = Fresh();
            Seed(P(prog), "ro");
            root = DataStore.Resolve(prog, sys, portableWritable: false);
            Check(DataStore.SameDir(root, sys) && !Directory.Exists(P(prog)), "程序目录不可写时软件目录数据移到系统目录", root);
            (prog, sys) = Fresh();
            Seed(sys, "stay");
            root = DataStore.Resolve(prog, sys, portableWritable: false);
            Check(DataStore.SameDir(root, sys) && Inventory(sys).Contains("foldersync.db"), "程序目录不可写时系统目录数据原地不动", root);

            // 6 设置页切换：系统目录 → 软件目录（请求文件在当前数据根）
            (prog, sys) = Fresh();
            Seed(sys, "to-portable");
            File.WriteAllText(Path.Combine(sys, "settings.json"), "{\n  \"ThemeMode\": 2,\n  \"DataLocation\": 1\n}");
            DataStore.RequestMove(sys, DataStore.Location.Portable);
            root = DataStore.Resolve(prog, sys);
            Check(DataStore.SameDir(root, P(prog)) && File.Exists(Path.Combine(P(prog), "versions", "abc123", "chunk-0"))
                && File.Exists(Path.Combine(P(prog), "logs", "reports", "job1", "run1.md")), "切换到软件目录：整根搬迁", root);
            Check(!Directory.Exists(sys), "切换到软件目录：系统目录清空删除");
            var cfg = File.ReadAllText(Path.Combine(P(prog), "settings.json"));
            Check(cfg.Contains("\"DataLocation\": 0") && cfg.Contains("\"ThemeMode\": 2"), "切换后记录位置且其它设置保留", cfg);

            // 7 设置页切换：软件目录 → 系统目录
            DataStore.RequestMove(P(prog), DataStore.Location.System);
            root = DataStore.Resolve(prog, sys);
            Check(DataStore.SameDir(root, sys) && File.ReadAllText(Path.Combine(sys, "foldersync.db")) == "db:to-portable",
                "再切回系统目录：整根搬迁", root);
            Check(!Directory.Exists(P(prog)), "切回系统目录：软件目录 data 清空删除");
            cfg = File.ReadAllText(Path.Combine(sys, "settings.json"));
            Check(cfg.Contains("\"DataLocation\": 1"), "切回后记为明确选择系统目录", cfg);
            // 7b 之后普通启动必须稳定停在系统目录（不被默认规则搬回去）
            root = DataStore.Resolve(prog, sys);
            Check(DataStore.SameDir(root, sys), "选择系统目录后再次启动不漂移", root);

            // 8 请求搬到软件目录但程序目录变成不可写：留在原地，说明记下来
            DataStore.RequestMove(sys, DataStore.Location.Portable);
            root = DataStore.Resolve(prog, sys, portableWritable: false);
            Check(DataStore.SameDir(root, sys) && File.Exists(Path.Combine(sys, "foldersync.db")), "目标不可写：数据留在原地", root);
            Check(DataStore.LastMigrationError != null && File.Exists(Path.Combine(sys, DataStore.ErrorLogName)),
                "目标不可写：给出失败说明", DataStore.LastMigrationError ?? "");
            Check(!File.Exists(Path.Combine(sys, ".migrate-request")), "请求只执行一次");

            // 9 目标目录已有别的东西：不合并、整体回滚
            (prog, sys) = Fresh();
            Seed(P(prog), "rollback");
            var before = Snapshot(P(prog));
            Directory.CreateDirectory(sys);
            File.WriteAllText(Path.Combine(sys, "别人的文件.txt"), "keep");
            DataStore.RequestMove(P(prog), DataStore.Location.System);
            root = DataStore.Resolve(prog, sys);
            var intact9 = Matches(before, P(prog), out var why9);
            Check(DataStore.SameDir(root, P(prog)) && intact9, "目标非空：源数据完整未动", why9);
            Check(Inventory(sys).SequenceEqual(new[] { "别人的文件.txt" }), "目标非空：目标目录原样");
            Check(DataStore.LastMigrationError != null, "目标非空：给出失败说明");

            // 10 旧版把数据直接散放在程序目录根下：收拢进 data
            (prog, sys) = Fresh();
            File.WriteAllText(Path.Combine(prog, "foldersync.db"), "db:old");
            Directory.CreateDirectory(Path.Combine(prog, "versions", "v1"));
            File.WriteAllText(Path.Combine(prog, "versions", "v1", "c"), "oldchunk");
            Directory.CreateDirectory(Path.Combine(prog, "sync-index"));
            root = DataStore.Resolve(prog, sys);
            Check(DataStore.SameDir(root, P(prog)) && File.ReadAllText(Path.Combine(P(prog), "foldersync.db")) == "db:old"
                && File.Exists(Path.Combine(P(prog), "versions", "v1", "c")) && Directory.Exists(Path.Combine(P(prog), "sync-index")),
                "旧版散放数据收拢进 data", root);
            Check(!File.Exists(Path.Combine(prog, "foldersync.db")) && !Directory.Exists(Path.Combine(prog, "versions")),
                "程序目录根下不再散放数据");

            // 11 只读定位（没有宿主注入时的兜底）
            Check(DataStore.SameDir(DataStore.Locate(prog, sys), P(prog)), "Locate：软件目录有数据用软件目录");
            (prog, sys) = Fresh();
            Seed(sys, "locate");
            Check(DataStore.SameDir(DataStore.Locate(prog, sys), sys), "Locate：仅系统目录有数据用系统目录");
            (prog, sys) = Fresh();
            Check(DataStore.SameDir(DataStore.Locate(prog, sys), P(prog)), "Locate：都没数据按默认（可写→软件目录）");

            // 12 搬迁保留子目录结构与修改时间
            (prog, sys) = Fresh();
            var stamp = new DateTime(2020, 5, 17, 8, 30, 0, DateTimeKind.Utc);
            Directory.CreateDirectory(Path.Combine(P(prog), "versions", "deep", "deeper"));
            var f = Path.Combine(P(prog), "versions", "deep", "deeper", "bin");
            File.WriteAllText(f, "payload");
            File.SetLastWriteTimeUtc(f, stamp);
            DataStore.RequestMove(P(prog), DataStore.Location.System);
            DataStore.Resolve(prog, sys);
            var moved = Path.Combine(sys, "versions", "deep", "deeper", "bin");
            Check(File.Exists(moved) && File.ReadAllText(moved) == "payload"
                && File.GetLastWriteTimeUtc(moved) == stamp, "搬迁保留嵌套结构与修改时间");
        }

        private static void CopyTree(string src, string dst)
        {
            Directory.CreateDirectory(dst);
            foreach (var f in Directory.GetFiles(src)) File.Copy(f, Path.Combine(dst, Path.GetFileName(f)), true);
            foreach (var d in Directory.GetDirectories(src)) CopyTree(d, Path.Combine(dst, Path.GetFileName(d)));
        }
    }
}
