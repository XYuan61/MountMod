using System;
using System.IO;
using System.Text;
using TaleWorlds.Library;

namespace MountMod.Core
{
    /// <summary>
    /// MountMod 日志文件出口 —— **本 mod 所有日志的唯一落盘处**（2026-10-11 维护者定案）。
    ///
    /// 【为什么要有它】各 mod 原先一律 `Debug.Print` ⇒ 全部混进游戏的 `rgl_log_&lt;pid&gt;.txt`，
    ///   一场战斗就能把它撑到 20 MB 以上（实测 MountMod「马匹互撞」一个标签就有 6 万行），
    ///   排查时要在原生输出里翻自己的行，极难定位。
    ///
    /// 【落点】&lt;游戏目录&gt;\Modules\MountMod\logs\MountMod.log
    ///   —— 由**本 dll 自身位置**上溯两级定位 mod 根目录；刻意不用 `BasePath.Name`：
    ///   它在 PC 上只返回相对路径 `"../../"`（依赖当前工作目录），一旦 cwd 不是游戏 bin 目录就写歪。
    ///
    /// 【只保留最新】每次进程启动无条件重建（`Init` 里删掉旧文件）⇒ 文件里永远只有"本次运行"。
    ///   ⚠️ `Init` 必须**幂等**：ModuleLoader 会把 `OnSubModuleLoad` 展开多次，
    ///   第二次再删一次就会把本次已经写进去的日志删光（静态守卫 `_initDone`）。
    ///
    /// 【双写判据】（维护者 2026-10-11 选定：错误/警告仍进 rgl_log，高频调试只进本文件）
    ///   · `WriteError` / `WriteWarn` / `WriteInfo`：**同时**写本文件与 `rgl_log`。
    ///     理由 —— 游戏崩溃时，"我们报了错"这件事仍与原生报错**按时序交织**在游戏日志里，
    ///     "当时游戏在做什么"这条线索不会丢（这正是 `MountModTraceListener` 当初存在的理由）。
    ///   · `WriteTrace`：**只写本文件**（高频调试 / 流程细节）⇒ rgl_log 不再被刷屏。
    ///
    /// 【降级链】初始化或写盘失败 ⇒ 置 `_degraded`，之后**全部**回落到 `Debug.Print`
    ///   ⇒ 绝不因为日志把主流程带崩，也绝不静默丢日志。
    /// </summary>
    public static class MountModLogFile
    {
        /// <summary>mod 显示名（写进文件头；自带一份，不依赖主类的常量访问级别）。</summary>
        private const string ModName = "MountMod";

        /// <summary>mod 根目录名（= SubModule.xml 的 Id = 部署文件夹名；仅兜底路径用）。</summary>
        private const string ModFolderName = "MountMod";

        /// <summary>日志文件名（**固定名** ⇒ 每次启动覆盖，目录里永远只有最新一份）。</summary>
        private const string LogFileName = "MountMod.log";

        /// <summary>单次运行的软上限：超过后停写并留一行说明，防极端情况写爆磁盘。</summary>
        private const int MaxLines = 200000;

        // ⭐ 2026-10-17 性能（维护者报「200vs200 卡」）：**调试级批量刷盘**。
        //   【旧行为】`AutoFlush = true` ⇒ **每写一行就是一次 flush 系统调用**。200vs200 骑战里
        //     `[调试][马匹互撞]` 峰值每秒几百行（实测整场 23,005 行 / 6 分钟）⇒ 每秒几百次刷盘。
        //   【新行为】流改 `AutoFlush = false` ⇒
        //     · Info / Warn / Error（`mirrorToGameLog`）**立即 flush**（状态级、量少；崩溃前不能丢）；
        //     · 调试级（`WriteTrace`）**攒够 N 行或超过 T 毫秒才 flush**。
        //   ⚠️ 代价 = 崩溃时**最多丢最后 64 行 / 200 ms 的调试日志**（错误/摘要一行都不丢）。
        private const int TraceFlushLines = 64;
        private const int TraceFlushIntervalMs = 200;

        private static StreamWriter _writer;
        private static bool _initDone;
        private static bool _degraded;
        private static int _lines;
        private static int _traceSinceFlush;
        private static int _lastFlushTick;

        /// <summary>
        /// 建目录 → 删掉上次那份 → 开流 → 写文件头。**幂等**，重复调用直接返回。
        /// 在 `OnSubModuleLoad` 里、**任何一行日志之前**调用。
        /// </summary>
        public static void Init()
        {
            if (_initDone) return;   // ⚠️ 重复调用会把本次已写的日志删掉，绝不能去掉这个守卫
            _initDone = true;

            try
            {
                string dir = ResolveLogDir();
                Directory.CreateDirectory(dir);

                string path = Path.Combine(dir, LogFileName);

                // ⚠️ 进程级认领：一包多版本**双加载**时是**两个不同程序集** ⇒ 静态字段互相看不见，
                //    "谁负责删旧文件"必须用 AppDomain 判据；后来者只许**追加**，绝不许再删一次。
                const string claimKey = "DSH.ModLogFile.Owner." + ModFolderName;
                bool firstInProcess = true;
                try
                {
                    if (AppDomain.CurrentDomain.GetData(claimKey) != null) firstInProcess = false;
                    else AppDomain.CurrentDomain.SetData(claimKey, ModName);
                }
                catch { }

                if (firstInProcess)
                {
                    try { if (File.Exists(path)) File.Delete(path); } catch { }
                }

                FileStream stream = new FileStream(path,
                    firstInProcess ? FileMode.Create : FileMode.Append,
                    FileAccess.Write, FileShare.ReadWrite);
                _writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = false };
                _writer.WriteLine("=== " + ModName + " v" + MountModSubModule.ModVersion
                    + " | pid=" + System.Diagnostics.Process.GetCurrentProcess().Id
                    + " | 启动 " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
                    + " | 本文件只保留本次运行 ===");
            }
            catch (Exception ex)
            {
                _writer = null;
                _degraded = true;
                try
                {
                    Debug.Print("[MountMod][警告] 日志文件初始化失败，本次全部回落游戏运行日志: " + ex.Message,
                        0, Debug.DebugColor.Yellow);
                }
                catch { }
            }
        }

        /// <summary>关流（模块卸载时调用；平时靠 AutoFlush 已保证崩溃前的行都落了盘）。</summary>
        public static void Shutdown()
        {
            try
            {
                if (_writer != null)
                {
                    _writer.Flush();
                    _writer.Dispose();
                }
            }
            catch { }
            _writer = null;
        }

        /// <summary>调试 / 高频 / 流程细节：**只进本文件**。</summary>
        public static void WriteTrace(string line)
        {
            Emit(line, false, Debug.DebugColor.White);
        }

        /// <summary>生命周期摘要 / 存读档等状态级：**本文件 + 游戏运行日志**。</summary>
        public static void WriteInfo(string line)
        {
            Emit(line, true, Debug.DebugColor.Green);
        }

        /// <summary>警告级：**本文件 + 游戏运行日志**。</summary>
        public static void WriteWarn(string line)
        {
            Emit(line, true, Debug.DebugColor.Yellow);
        }

        /// <summary>错误级：**本文件 + 游戏运行日志**。</summary>
        public static void WriteError(string line)
        {
            Emit(line, true, Debug.DebugColor.Red);
        }

        /// <summary>
        /// 行首时间戳（`..\内部日志规范` §四.8，2026-10-19 立规）：**只加进本文件**。
        /// `Debug.Print` 那条 rgl 路径**不加** —— 引擎自己已经加了 `[HH:mm:ss.fff]`，加两遍只是噪声。
        /// ⚠️ 2026-10-24 补：此前**只有 MeritMod 实现**了这条规矩（母本统一待开批），本 mod 先补上。
        /// 代价 ≈ 每次写盘多一次 `DateTime.Now.ToString`；调试级本来就是"开开关才写"，可接受。
        /// 写法照 `MeritModLogFile.cs` 的 `TimePrefix()`，保持一致便于跨 mod 比对时间线。
        /// </summary>
        private static string Stamp(string line)
        {
            try { return "[" + DateTime.Now.ToString("HH:mm:ss.fff") + "] " + line; }
            catch { return line; }
        }
        private static void Emit(string line, bool mirrorToGameLog, Debug.DebugColor color)
        {
            if (line == null) line = string.Empty;

            if (_writer != null && _lines <= MaxLines)
            {
                try
                {
                    _lines++;
                    if (_lines < MaxLines)
                    {
                        _writer.WriteLine(Stamp(line));

                        // ⚠️ 2026-10-17 性能：流已 `AutoFlush = false` ⇒ **由这里决定何时落盘**。
                        if (mirrorToGameLog)
                        {
                            // Info / Warn / Error：立即刷（状态级、量少；崩溃前一条都不能丢）
                            _writer.Flush();
                            _traceSinceFlush = 0;
                            _lastFlushTick = Environment.TickCount;
                        }
                        else
                        {
                            // 调试级（高频）：攒够行数或超时才刷 ⇒ 把"每行一次系统调用"降到 1/64
                            _traceSinceFlush++;
                            int nowTick = Environment.TickCount;
                            if (_traceSinceFlush >= TraceFlushLines
                                || unchecked(nowTick - _lastFlushTick) >= TraceFlushIntervalMs)
                            {
                                _writer.Flush();
                                _traceSinceFlush = 0;
                                _lastFlushTick = nowTick;
                            }
                        }
                    }
                    else if (_lines == MaxLines)
                    {
                        _writer.WriteLine(Stamp("=== 已达单次运行上限 " + MaxLines
                            + " 行，本文件不再写入（错误/警告仍继续进游戏运行日志） ==="));
                        _writer.Flush();
                    }
                }
                catch
                {
                    // 写盘失败 ⇒ 整体降级到游戏运行日志（下面那一支会兜住，不静默）
                    _degraded = true;
                    _writer = null;
                }
            }

            // ⚠️ Init 尚未执行、或流已降级时，也必须有一条出路 —— 否则这段日志会静默消失
            if (mirrorToGameLog || _degraded || _writer == null)
            {
                try { Debug.Print(line, 0, color); }
                catch { }
            }
        }

        /// <summary>
        /// 定位日志目录：&lt;游戏目录&gt;\Modules\MountMod\logs
        /// 主路径 = 由本程序集位置上溯两级；失败才退到 BasePath（cwd 相对）与临时目录。
        /// </summary>
        private static string ResolveLogDir()
        {
            try
            {
                string asmPath = typeof(MountModLogFile).Assembly.Location;
                if (!string.IsNullOrEmpty(asmPath))
                {
                    // ...\Modules\MountMod\bin\Win64_Shipping_Client\MountMod.vX.Y.Z.dll
                    string binDir = Path.GetDirectoryName(asmPath);
                    if (!string.IsNullOrEmpty(binDir))
                    {
                        string binRoot = Path.GetDirectoryName(binDir);      // ...\bin
                        if (!string.IsNullOrEmpty(binRoot))
                        {
                            string modRoot = Path.GetDirectoryName(binRoot); // ...\Modules\MountMod
                            if (!string.IsNullOrEmpty(modRoot))
                                return Path.Combine(modRoot, "logs");
                        }
                    }
                }
            }
            catch { }

            try { return Path.Combine(BasePath.Name, "Modules", ModFolderName, "logs"); }
            catch { }

            return Path.Combine(Path.GetTempPath(), ModFolderName + "_logs");
        }
    }
}
