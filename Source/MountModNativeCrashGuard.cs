using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace MountMod
{
    /// <summary>
    /// 【原生崩溃取证】（⭐ 2026-10-19 新建，维护者要求「不靠游戏自己的报错」）
    ///
    /// 【要解决什么】
    ///   `AppDomain.UnhandledException` **只能收到托管异常**；原生（C++/引擎）崩溃它一律收不到。
    ///   而游戏自己生成的 dump（CrashDumper）有两个硬伤：
    ///     · 它写的是 **691 MB 全量包**并直接上传 TaleWorlds 服务器 ⇒ 玩家拿不到、我们也拿不到；
    ///     · 玩家那份 `watchdog_log` 里明写 `Thread ID writing is skipped` ⇒ **连线程栈都没有** ⇒ 定位不了。
    ///
    /// 【本类做什么】
    ///   在进程级挂一个 **顶层异常过滤器**，崩溃瞬间抢在我们之前做三件事：
    ///     ① 写一行**文本**（异常码 / 访问地址 / 模块+偏移 / 最近一次埋点）；
    ///     ② 写一份**小 dump**（`MiniDumpNormal`：只含线程栈+句柄，通常几百 KB~数 MB）；
    ///     ③ **转发给引擎原来的过滤器**（CrashDumper）—— ⚠️ 绝不能独占，否则官方 dump 就没了。
    ///
    /// 【小 dump 能定位到什么（诚实交底）】
    ///   · ❌ **原生 C++ 帧**只有地址 —— TaleWorlds 不公开 PDB，地址变不成函数名；
    ///   · ✅ **托管 JIT 帧带完整函数名** —— 用 Visual Studio / WinDbg + SOS 打开，能看到
    ///        `MeritMod.SomeService.InvalidateSizeLimitCacheNative` 这种名字。
    ///   ⇒ 也就是说：**它能回答"崩的那一瞬间，我们的哪一行正在调原生"，这正是我们要的。**
    ///
    /// 【⚠️ 四条铁律】
    ///   1. **转发不独占**：一定调用引擎原来的 filter（保存下来的 `_previousFilter`）；
    ///   2. **本类任何代码都不许抛**：崩溃现场再抛就是二次崩溃（所有路径 try/catch + 最后 return 0）；
    ///   3. **不写超大文件**：`MiniDumpNormal`（不是 `WithFullMemory`）；写失败只留文本；
    ///   4. **只装一次**：模块级幂等（`_installed`），并且只在 `OnSubModuleLoad` 里装。
    ///
    /// 【与反作弊】用的是 **Win32 常规 API**（`SetUnhandledExceptionFilter`），不是注入、不是 VEH 钩子链。
    ///   ⚠️ 但仍属"未验证"：如果玩家环境开了未知的防篡改，本类可被常量 `Enabled = false` 一键关掉。
    ///
    /// 【⭐⭐ 全工作区统一口径（2026-10-19 维护者定案）：**每个 mod 都装、各写自己的一份**】
    ///   · `SetUnhandledExceptionFilter` 是**全局单槽位** ⇒ 各 mod 依次安装后自动形成**转发链**：
    ///     引擎 CrashDumper → 最后装的 mod → … → 第一个装的 mod → 引擎原 filter。
    ///     ⚠️ 所以**任何一环都不许独占**（绝不 return 1），否则后面的（含引擎）都收不到。
    ///   · 代价（维护者已知并接受）：同一次原生崩溃会留下 **N 份文本 + N 份小 dump**（N = 装了几个 mod）。
    ///     好处：**任意一个 mod 的 logs 目录都自足**，玩家不用猜该找谁要。
    ///   · 文本内容除 `写这份日志的 mod` / `最近一次原生埋点` / `小 dump` 路径三行外**逐字一致**。
    /// </summary>
    internal static class MountModNativeCrashGuard
    {
        /// <summary>
        /// 总开关（排查时可置 false；不改配置、不改键名）。
        /// ⚠️ 用 <c>static readonly</c> 而非 <c>const</c>：const 会让编译器把 <c>if (!Enabled) return;</c> 判为
        /// 「不可达代码」并报 CS0162 —— 而这个开关**必须**保留成真实分支，主机要能一键关掉。
        /// </summary>
        public static readonly bool Enabled = true;

        /// <summary>日志前缀（搜 `[原生崩溃]`）</summary>
        public const string LogTag = "原生崩溃";

        /// <summary>`native_crash.log` 保留几次运行（含当前。⭐ 2026-10-19：原来无限累积）</summary>
        public const int NativeLogKeepSessions = 3;

        /// <summary>
        /// 是否写小 dump（默认 true）。⚠️ 全工作区都装时，一次崩溃会写 N 份 ⇒ 若发现崩溃现场被拖慢，
        /// 可把**部分 mod** 的这里改 false（文本仍照写，定位信息不丢）。
        /// </summary>
        public static readonly bool DumpEnabled = true;

        private static bool _installed;
        private static IntPtr _previousFilter = IntPtr.Zero;
        private static string _dumpDir;
        private static string _textLogPath;

        // ── Win32 ────────────────────────────────────────────────────────
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int TopLevelExceptionFilter(IntPtr exceptionPointers);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr SetUnhandledExceptionFilter(IntPtr lpTopLevelExceptionFilter);

        [DllImport("dbghelp.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool MiniDumpWriteDump(
            IntPtr hProcess, uint processId, IntPtr hFile, uint dumpType,
            IntPtr exceptionParam, IntPtr userStreamParam, IntPtr callbackParam);

        private const uint MiniDumpNormal = 0x00000000;

        // ⭐⭐ 2026-10-19 修：**整段不再用 `System.Diagnostics.Process`**。
        //   起因（玩家真机 6/6 次崩溃，pid=3160 等）：`native_crash.log` 里
        //     `模块+偏移 : 0x2`，同时 `crash_seen.txt` 里 `ArgumentException | at System.Diagnostics.Process.GetProcessById`
        //   出现 6 次、时间戳与每次崩溃**同一秒** ⇒ 崩溃时刻 `Process.GetCurrentProcess()` 这条路在玩家机器上**直接抛异常**
        //   （`Process.Modules` 要 OpenProcess + 枚举，比拿句柄重得多）⇒ 我们连"崩在哪个模块"都算不出来。
        //   ⇒ 改用 Win32：pid 用 `GetCurrentProcessId()`，句柄用 `GetCurrentProcess()`（伪句柄，无需权限），
        //     模块枚举用 PSAPI。这条路在崩溃现场只依赖 kernel32/psapi，不涉及 .NET 的进程对象。
        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentProcessId();

        [StructLayout(LayoutKind.Sequential)]
        private struct MODULEINFO
        {
            public IntPtr lpBaseOfDll;
            public uint SizeOfImage;
            public IntPtr EntryPoint;
        }

        [DllImport("psapi.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool EnumProcessModules(IntPtr hProcess, IntPtr[] lphModule, int cb, out int lpcbNeeded);

        [DllImport("psapi.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetModuleInformation(IntPtr hProcess, IntPtr hModule, out MODULEINFO lpmodinfo, int cb);

        // ⚠️ `ExactSpelling = true` 必须加：否则 CharSet.Unicode 会再自动追加 "W" ⇒ 变成找 `GetModuleBaseNameWW`
        [DllImport("psapi.dll", EntryPoint = "GetModuleBaseNameW", CharSet = CharSet.Unicode,
            ExactSpelling = true, SetLastError = true)]
        private static extern int GetModuleBaseNameW(IntPtr hProcess, IntPtr hModule, StringBuilder lpBaseName, int nSize);

        /// <summary>
        /// 安装。⚠️ 必须在 `OnSubModuleLoad` 的**幂等守卫之后**调用，且**只调一次**。
        /// </summary>
        /// <param name="logDir">本 mod 日志目录（与本项目日志规范一致）；空则退到模块 logs\</param>
        public static void Install(string logDir)
        {
            if (!Enabled) return;
            if (_installed) return;
            _installed = true;
            try
            {
                // ⚠️ 落点必须与项目日志规范一致：`<游戏目录>\Modules\MeritMod\logs\`。
                //   绝不能默认 "." —— 那是**游戏根目录**，我们不许往那儿丢文件。
                _dumpDir = string.IsNullOrEmpty(logDir) ? ResolveOwnLogDir() : logDir;
                try { if (!Directory.Exists(_dumpDir)) Directory.CreateDirectory(_dumpDir); } catch { }
                _textLogPath = Path.Combine(_dumpDir, "native_crash.log");

                // ⭐ 2026-10-19：**轮转**（原来每次启动追加一行安装横幅 ⇒ 跨运行无上限累积）。
                //   保留最近 3 次运行，与 `MountModCrashDiag` 同一套实现（复用它的 RotateLogFile，避免两套分叉）。
                try { MountModCrashDiag.RotateLogFile(_textLogPath, NativeLogKeepSessions); } catch { }

                // ⚠️ 必须保存"装之前"的那个 filter（= 引擎的 CrashDumper），崩溃时要转发给它
                TopLevelExceptionFilter f = OnTopLevelException;
                _previousFilter = SetUnhandledExceptionFilter(Marshal.GetFunctionPointerForDelegate(f));
                // ⚠️ 委托必须保活，否则被 GC 回收后崩溃时回调到野地址
                _keepAlive = f;

                WriteTextLine(string.Format(
                    "=== 原生崩溃取证已安装 {0} {1} === 原 filter={2}（0 表示原来没有），dump 目录={3}",
                    MountModCrashDiag.ModuleIdText, MountModCrashDiag.VersionText,
                    _previousFilter.ToInt64(), _dumpDir));
            }
            catch (Exception ex)
            {
                try { WriteTextLine("安装失败（本次不取证）: " + ex.Message); } catch { }
            }
        }

        private static TopLevelExceptionFilter _keepAlive;

        /// <summary>
        /// 自动定位日志目录：本程序集路径 → 找 <c>\Modules\</c> → 取模块名 → 拼 <c>&lt;模块&gt;\logs\</c>；
        /// 失败退到 dll 同级 <c>logs\</c>。与 `MountModCrashDiag.ResolveOwnLogDir()` 同一套口径
        /// （⚠️ 不用 <c>BasePath.Name</c>，它是 cwd 相对路径）。
        /// </summary>
        private static string ResolveOwnLogDir()
        {
            try
            {
                System.Reflection.Assembly self = System.Reflection.Assembly.GetExecutingAssembly();
                string loc = null;
                try { loc = self.Location; } catch { }
                if (!string.IsNullOrEmpty(loc))
                {
                    int idx = loc.IndexOf("\\Modules\\", StringComparison.OrdinalIgnoreCase);
                    if (idx >= 0)
                    {
                        string rest = loc.Substring(idx + 9);
                        int slash = rest.IndexOf('\\');
                        string modDirName = slash > 0 ? rest.Substring(0, slash) : rest;
                        string modRoot = Path.Combine(loc.Substring(0, idx + 9), modDirName);
                        return Path.Combine(modRoot, "logs");
                    }
                    string dir = Path.GetDirectoryName(loc);
                    if (!string.IsNullOrEmpty(dir))
                        return Path.Combine(dir, "logs");
                }
            }
            catch { }
            return "logs";
        }

        /// <summary>最近一次"原生操作埋点"（供崩溃时一并写出，定位"最后一步"）</summary>
        private static string _lastNativeStep = "(无)";

        /// <summary>
        /// 记录"即将调用原生"的埋点（`SquireRecruitPartyService.InvalidateSizeLimitCacheNative` 等热路径会调）。
        /// ⚠️ 只写静态字段（零分配），**不写文件** —— 崩溃时才把它一起落盘。
        /// </summary>
        public static void MarkNativeStep(string step)
        {
            try { _lastNativeStep = step ?? "(null)"; } catch { }
        }

        public static string LastNativeStepText
        {
            get { try { return _lastNativeStep; } catch { return "(取不到)"; } }
        }

        /// <summary>
        /// 顶层异常过滤器。⚠️ **任何分支都不许抛**；最后必须 return 原 filter 的结果（或 0）。
        /// </summary>
        private static int OnTopLevelException(IntPtr exceptionPointers)
        {
            try
            {
                int code = -1;
                long codeAddr = 0;      // ExceptionAddress = 崩的那条指令在哪（★ 唯一能定位模块的地址）
                long faultAddr = 0;     // ExceptionInformation[1] = 被访问的地址（0 = 空指针解引用）
                int paramCount = -1;    // NumberParameters
                int accessFlags = -1;   // ExceptionInformation[0]：0=读 / 1=写 / 8=执行
                try
                {
                    if (exceptionPointers != IntPtr.Zero)
                    {
                        // EXCEPTION_POINTERS { PEXCEPTION_RECORD; PCONTEXT; }
                        IntPtr recPtr = Marshal.ReadIntPtr(exceptionPointers, 0);
                        if (recPtr != IntPtr.Zero)
                        {
                            // ⚠️⚠️ 2026-10-19 修正（我们自己的取证读错了字段，玩家 6/6 次日志可证）：
                            //   EXCEPTION_RECORD 在 **x64** 上的真实布局：
                            //     +0   ExceptionCode        (DWORD)
                            //     +4   ExceptionFlags       (DWORD)
                            //     +8   ExceptionRecord      (指针)
                            //     +16  ExceptionAddress     (指针)  ← `IntPtr.Size * 2`，**不是 *3**
                            //     +24  NumberParameters     (DWORD) ← 原来这里被当成地址读了
                            //     +32  ExceptionInformation[0]  (读/写/执行标志)
                            //     +40  ExceptionInformation[1]  (被访问的地址)
                            //   ⇒ 旧代码读 `IntPtr.Size*3` 得到的是 **NumberParameters**，而**访问违例的它恒为 2**
                            //     ⇒ 玩家那 6 次崩溃的"访问地址 0x2 / 模块+偏移 0x2"全是假的，跟真实地址无关。
                            code = Marshal.ReadInt32(recPtr, 0);                             // ExceptionCode
                            codeAddr = Marshal.ReadIntPtr(recPtr, IntPtr.Size * 2).ToInt64(); // ExceptionAddress（崩点）
                            paramCount = Marshal.ReadInt32(recPtr, IntPtr.Size * 3);         // NumberParameters
                            if (paramCount >= 1)
                                accessFlags = (int)Marshal.ReadIntPtr(recPtr, IntPtr.Size * 4).ToInt64();
                            if (paramCount >= 2)
                                faultAddr = Marshal.ReadIntPtr(recPtr, IntPtr.Size * 5).ToInt64();
                        }
                    }
                }
                catch { }

                uint pid = 0;
                // ⚠️ 不用 `System.Diagnostics.Process`（玩家机器上会抛，见 P/Invoke 段注释）
                try { pid = GetCurrentProcessId(); } catch { }

                string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
                string dumpPath = Path.Combine(_dumpDir ?? ".",
                    string.Format("native_crash_{0}_pid{1}.dmp", stamp, pid));

                bool dumpOk = false;
                string dumpErr = "";
                if (!DumpEnabled)
                {
                    dumpErr = "已按 DumpEnabled=false 关闭（文本仍照写）";
                }
                else
                {
                    // ⚠️ 2026-10-19：① 句柄改用 `kernel32!GetCurrentProcess()` **伪句柄**（永远有效、不需要权限，
                    //    原来用 `Process.GetCurrentProcess().Handle` —— 那条路在玩家机器上会抛）；
                    //    ② 第一次带 `exceptionPointers` 失败（玩家 6/6 次 = `ERROR_NOACCESS 998`）⇒ **再试一次不带它**，
                    //    两次的错误码都写进日志（失败不静默）。
                    IntPtr hProc = IntPtr.Zero;
                    try { hProc = GetCurrentProcess(); } catch { }

                    if (hProc != IntPtr.Zero)
                    {
                        dumpOk = TryWriteDump(hProc, pid, dumpPath, exceptionPointers, out dumpErr);
                        if (!dumpOk)
                        {
                            string firstErr = dumpErr;
                            dumpOk = TryWriteDump(hProc, pid, dumpPath, IntPtr.Zero, out dumpErr);
                            dumpErr = dumpOk ? "" : ("两次都失败｜① 带异常上下文: " + firstErr + "｜② 不带异常上下文: " + dumpErr);
                        }
                    }
                    else dumpErr = "取不到进程句柄";
                }

                var sb = new StringBuilder(1400);
                sb.AppendLine("======================================================================");
                sb.Append("[").Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"))
                  .Append("] [").Append(LogTag).AppendLine("] 原生（非托管）崩溃");
                sb.AppendLine("----------------------------------------------------------------------");
                sb.Append("  写这份日志的 mod : ").Append(MountModCrashDiag.ModuleIdText).Append(" v").AppendLine(MountModCrashDiag.VersionText);
                sb.Append("  异常码 : 0x").AppendLine(code.ToString("X8"));
                // ⭐ 2026-10-19：这两行才是能定位问题的关键（旧版把"参数个数"当成了地址，见 OnTopLevelException 注释）
                sb.Append("  崩点（代码地址）: ").AppendLine(DescribeModuleOffset(codeAddr));
                sb.Append("  崩点原始地址 : 0x").AppendLine(codeAddr.ToString("X"));
                sb.Append("  被访问地址 : ").AppendLine(DescribeFaultAddress(faultAddr, accessFlags));
                sb.Append("  参数个数 : ").AppendLine(paramCount.ToString());
                sb.Append("  进程 pid : ").AppendLine(pid.ToString());
                sb.Append("  最近一次原生埋点 : ").AppendLine(_lastNativeStep);
                sb.Append("  小 dump : ").AppendLine(dumpOk ? dumpPath : ("(未生成) " + dumpErr));
                sb.AppendLine("  ── 怎么用这份东西 ──");
                sb.AppendLine("  · 「崩点（代码地址）」= 哪个 dll 崩的 —— 判断「是不是游戏文件 / 某个 mod 的问题」就看这一行；");
                sb.AppendLine("  · 「被访问地址」= 它当时去碰了谁：0x0 或很小通常是空指针解引用，大数值看是否像垃圾指针；");
                sb.AppendLine("  · 小 dump 用 Visual Studio / WinDbg 打开（需要 SOS），能看到**托管帧的函数名**");
                sb.AppendLine("    ⇒ 能定位“崩的那一瞬间我们的哪一行在调原生”；原生帧只有地址（无 PDB）。");
                sb.AppendLine("  · 引擎自己的全量 dump 仍照常生成（本类只转发、不独占）。");
                sb.AppendLine("======================================================================");

                WriteTextLine(sb.ToString());
            }
            catch
            {
                // ⚠️ 崩溃现场绝不再抛
            }

            // ⭐ 转发给引擎原来的过滤器（CrashDumper 照常工作）
            try
            {
                if (_previousFilter != IntPtr.Zero)
                {
                    TopLevelExceptionFilter prev =
                        (TopLevelExceptionFilter)Marshal.GetDelegateForFunctionPointer(_previousFilter, typeof(TopLevelExceptionFilter));
                    return prev(exceptionPointers);
                }
            }
            catch { }
            return 0;   // EXCEPTION_CONTINUE_SEARCH
        }

        /// <summary>
        /// 把**代码地址**换算成"模块+偏移"（拿不到就返回十六进制）。
        /// ⚠️ 2026-10-19：改用 **PSAPI**（`EnumProcessModules` / `GetModuleInformation` / `GetModuleBaseNameW`），
        ///   不再用 `System.Diagnostics.Process.Modules` —— 玩家真机上那条路在崩溃时刻抛
        ///   `ArgumentException at Process.GetProcessById`（`crash_seen.txt` 里 6 次、与崩溃同一秒）。
        /// </summary>
        private static string DescribeModuleOffset(long addr)
        {
            try
            {
                if (addr == 0) return "(无)";

                IntPtr hProc = GetCurrentProcess();
                if (hProc == IntPtr.Zero) return "0x" + addr.ToString("X");

                // 先探容量，再枚举（两次调用是 PSAPI 的标准用法）
                IntPtr[] mods = new IntPtr[256];
                int needed;
                if (!EnumProcessModules(hProc, mods, mods.Length * IntPtr.Size, out needed))
                    return "0x" + addr.ToString("X") + "（模块枚举失败 " + Marshal.GetLastWin32Error() + "）";

                int count = needed / IntPtr.Size;
                if (count > mods.Length) count = mods.Length;

                int miSize = Marshal.SizeOf(typeof(MODULEINFO));
                StringBuilder name = new StringBuilder(64);
                for (int i = 0; i < count; i++)
                {
                    MODULEINFO mi;
                    if (!GetModuleInformation(hProc, mods[i], out mi, miSize)) continue;
                    long baseAddr = mi.lpBaseOfDll.ToInt64();
                    long end = baseAddr + mi.SizeOfImage;
                    if (addr < baseAddr || addr >= end) continue;

                    name.Length = 0;
                    int n = GetModuleBaseNameW(hProc, mods[i], name, name.Capacity);
                    string modName = (n > 0 && name.Length > 0) ? name.ToString() : "(未知名模块)";
                    return string.Format("{0}+0x{1:X}", modName, addr - baseAddr);
                }
                return "0x" + addr.ToString("X") + "（不在任何已加载模块内）";
            }
            catch { return "0x" + addr.ToString("X"); }
        }

        /// <summary>把"被访问地址 + 读/写/执行标志"翻译成人话（0x0 附近 = 空指针解引用）</summary>
        private static string DescribeFaultAddress(long faultAddr, int accessFlags)
        {
            try
            {
                if (faultAddr == 0) return "0x0（**空指针解引用**）";
                string flag = accessFlags == 0 ? "读取"
                            : accessFlags == 1 ? "写入"
                            : accessFlags == 8 ? "执行"
                            : "(标志 " + accessFlags + ")";
                if (faultAddr <= 0x10000)
                    return string.Format("0x{0:X}（{1}；**接近 0 ⇒ 多半是空指针 + 字段偏移**）", faultAddr, flag);
                return string.Format("0x{0:X}（{1}）", faultAddr, flag);
            }
            catch { return "0x" + faultAddr.ToString("X"); }
        }

        /// <summary>
        /// 写一次小 dump。⚠️ 崩溃现场调用：任何情况都不外抛，失败原因用 <paramref name="err"/> 带回。
        /// </summary>
        private static bool TryWriteDump(IntPtr hProc, uint pid, string dumpPath, IntPtr exPtr, out string err)
        {
            err = "";
            try
            {
                using (FileStream fs = new FileStream(dumpPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    bool ok = MiniDumpWriteDump(hProc, pid, fs.SafeFileHandle.DangerousGetHandle(),
                        MiniDumpNormal, exPtr, IntPtr.Zero, IntPtr.Zero);
                    if (!ok)
                        err = "MiniDumpWriteDump 返回 false, GetLastError=" + Marshal.GetLastWin32Error();
                    return ok;
                }
            }
            catch (Exception ex) { err = ex.GetType().Name + ": " + ex.Message; return false; }
        }

        /// <summary>写一行（追加；⚠️ 失败只吞，绝不抛）</summary>
        public static void WriteTextLine(string text)
        {
            try
            {
                if (string.IsNullOrEmpty(_textLogPath)) return;
                File.AppendAllText(_textLogPath, text + Environment.NewLine, new UTF8Encoding(false));
            }
            catch { }
        }
    }
}