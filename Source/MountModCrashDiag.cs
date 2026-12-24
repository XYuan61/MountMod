// =====================================================================================
//  崩溃诊断（CrashDiag）—— 全工作区统一模板（v2 · 2026-10-19）
//  ---------------------------------------------------------------------------------
//  ⚠️ 这是**模板**，不是可直接编译的源文件。复制到某个 mod 时（或直接用
//     统一模板生成脚本 生成）：
//      1) 类名        MountModCrashDiag        -> <Mod>CrashDiag      （例如 MountModCrashDiag）
//      2) const string ModName            -> 该 mod 的显示名
//      3) const string ModVersion         -> 与该项目 `ModVersion` **保持一致**
//      4) const string OwnModuleId        -> 模块 id（= Modules\<id>\ 文件夹名，写进「责任方」行）
//      5) const string ModNamespacePrefix -> 该 mod 的**全部**命名空间前缀（判定"是不是我们的锅"靠它）
//      6) using 里的 TaleWorlds.* 引用按该项目实际有的程序集调整（多数项目已引用 Core / Library）
//      7) 在同项目 `OnSubModuleLoad`（**幂等守卫之后**）加两行：
//             MountModCrashDiag.Install(null);
//             MountModNativeCrashGuard.Install(null);      // 原生崩溃取证（小 dump）
//
//  ⭐⭐ 【全工作区统一口径 —— 2026-10-19 维护者定案】
//  · **每个 mod 各写自己的一份**（`logs\<Mod>_crash.log`），**不搞"汇报主/单写者"** ——
//    玩家从任意一个 mod 的 logs 目录拿出来的日志都该看得懂，不用猜"该找谁要"。
//  · 因此**日志里的信息必须逐字一致**：时间/类型/消息/抛出处/责任方/完整栈/已加载 mod 清单
//    全都不许带"本 mod"这类相对措辞 —— **责任方一律写模块 id**（`MeritMod` / `游戏本体` / `MountMod`…）。
//    唯一允许不同的只有一行：`写这份日志的 mod : <显示名> v<版本>`（标明这份文件是谁写的）。
//  · ⚠️ 已知的非一致性：`crash_seen.txt`（跨运行去重记忆）是**每个 mod 自己一份**，
//    当玩家"后装某个 mod"时，该 mod 会把老问题当首次、多记一次完整堆栈 —— 属预期，不是 bug。
//
//  设计要点（为什么这么写）
//  ---------------------------------------------------------------------------------
//  · **纯托管层三条钩子**：`AppDomain.UnhandledException`（进程要死）+
//    `TaskScheduler.UnobservedTaskException`（任务闷雷）+ `AppDomain.FirstChanceException`
//    （**已被人 catch 掉的**，白名单 + 限流）。前两个不够：被上层吞掉的异常
//    （UIExtenderEx 注入 XML 出错、Model 反射失败…）永远到不了 Unhandled ⇒ 表现成
//    "界面打不开/面板空白，日志里一条都没有"（2026-10-19 家族界面实测）。
//    ☠️ 抓不到原生（C++）崩溃 —— 那由 `MountModNativeCrashGuard`（小 dump）负责。
//  · **责任方判定** = 遍历堆栈帧取类型全名 → 按命名空间前缀 / 程序集位置匹配 →
//    输出**模块 id**。这是 CrashDoctor 的同一套思路（它拿报告里那句
//    `(basegame) — inside GAME code, not a mod`），但**我们不依赖它**。
//  · **永远输出、不受任何 MCM 开关控制**：崩溃留痕是底线，不能因为"没开调试日志"就消失。
//  · **自己直接写文件**（不走项目日志门面）：门面每次写都开关一次文件，崩溃路径上要
//    尽可能少依赖 —— 而且门面可能已被异常牵连。
//  · **轮转保留最近 3 次运行**（`.log` + `.1` + `.2`）：崩溃日志全清会让"上一次崩没崩"没处查。
//  · **跨运行指纹去重**（`crash_seen.txt`）：同一条老问题从"每次 35 行"降到"每次 1 行"。
//  · **日志一次读出、追加写回**：保证"最新一次崩溃在最前面"。
// =====================================================================================

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

// 按各项目实际情况保留/删除（绝大多数项目已引用 TaleWorlds.Library 与 TaleWorlds.Core）
using TaleWorlds.Library;
using TaleWorlds.Core;

namespace MountMod
{
    /// <summary>
    /// 崩溃诊断：捕获托管未处理异常 → 写进本 mod 自己的日志 → **判定归属**（是不是我们的锅）。
    /// 由 <c>OnSubModuleLoad</c>（幂等守卫之后）调用 <see cref="Install"/> 注册，进程内只装一次。
    /// </summary>
    internal static class MountModCrashDiag
    {
        // ── 由复制者改写的项 ───────────────────────────────────────────────
        private const string ModName = "MountMod 骑兵增强";                 // 例如 "MountMod 骑兵增强"
        private const string ModVersion = "1.2.0";           // 必须与该项目 ModVersion 一致
        /// <summary>
        /// 模块 id（= 游戏里 <c>Modules\&lt;id&gt;\</c> 的文件夹名）。
        /// ⚠️ 它是「责任方」那行的**字面量来源** ⇒ 全工作区各 mod 写出的同一行完全相同。
        /// </summary>
        private const string OwnModuleId = "MountMod";
        /// <summary>本 mod 的全部命名空间前缀 —— 判定"是不是我们的锅"的唯一依据。</summary>
        private static readonly string[] ModNamespacePrefix = new[] {"MountMod"};
        /// <summary>崩溃日志文件名（落在该 mod 的日志目录里）。</summary>
        private const string CrashLogName = "MountMod_crash.log";

        private const string Tag = "崩溃诊断";

        /// <summary>
        /// 本 mod 版本号（供其它类引用，例如 <c>MountModNativeCrashGuard</c> 的安装横幅）。
        /// ⚠️ 作用：项目里**只保留一份版本常量**，避免"多处各写一份、改一处忘一处"。
        /// </summary>
        internal static string VersionText { get { return ModVersion; } }

        /// <summary>模块 id（供其它类引用，例如 <c>MountModNativeCrashGuard</c> 的安装横幅）。</summary>
        internal static string ModuleIdText { get { return OwnModuleId; } }

        private static readonly object _lock = new object();
        private static bool _installed;
        private static string _logPath;
        private static string _logDir;
        private static List<string> _installedMods = new List<string>();

        // ── 跨运行「已知问题」记忆────────────────────────────
        //
        // 问题：CrashDoctor / ProwessMod 那两条首机会异常**每次启动都一模一样**，
        //   而我们每次启动都把它俩的**完整堆栈**重记一遍（约 35 行/条）⇒ 日志随运行次数线性膨胀。
        // 做法：把「异常类型 + 首个我方帧」当指纹存进 `crash_seen.txt`（**不参与轮转**）。
        //   · 第一次见 ⇒ 记完整条目 + 入库；
        //   · 以后每次见 ⇒ 只写**一行**「已知问题 · 第 N 次」。
        // ⚠️ 只对 FirstChance 生效；真正让进程死的 Unhandled / Unobserved 永远完整记（那才是决胜证据）。
        private const string SeenFileName = "crash_seen.txt";
        private static string _seenPath;
        private static readonly Dictionary<string, int> _fcKnown = new Dictionary<string, int>();
        private static bool _fcKnownLoaded;
        private static bool _fcKnownFullReported;   // "记忆表满了"只提示一次
        private const int SeenMaxKeys = 200;

        // ── 安装 ───────────────────────────────────────────────────────────

        /// <summary>
        /// 注册全局异常钩子。⚠️ 必须放在 <c>OnSubModuleLoad</c> 的**幂等守卫之后**。
        /// 本方法**永远不抛异常**（自身失败只吞掉 —— 崩溃诊断不能反过来搞崩启动）。
        /// </summary>
        /// <param name="logDir">
        /// 该 mod 的日志目录。⚠️ **传 null / 空串即可** —— 会自动定位到
        /// 「本 dll 所在目录上溯两级 = Modules\&lt;Mod&gt;\」下的 logs\（与本项目日志规范一致），
        /// 避免"传错目录"这种静默错误。
        /// </param>
        internal static void Install(string logDir)
        {
            try
            {
                if (_installed)
                    return;
                _installed = true;

                if (string.IsNullOrEmpty(logDir))
                    logDir = ResolveOwnLogDir();
                _logDir = logDir;
                _logPath = Path.Combine(logDir ?? ".", CrashLogName);
                _seenPath = Path.Combine(logDir ?? ".", SeenFileName);

                EnsureLogFile();
                LoadSeenFile();          // ⭐ 跨运行去重的"记忆"（在第一次记异常之前装好）

                AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
                System.Threading.Tasks.TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
                // ⭐ 2026-10-19 新增：首次机会异常（FirstChance）—— 见 OnFirstChanceException 的注释
                AppDomain.CurrentDomain.FirstChanceException += OnFirstChanceException;

                CollectInstalledMods();
                WriteHeader();

                // ⭐ 2026-10-20：ButterLib 的异常报告器会把「真正那个异常」吞掉 —— 抢在它前面抄下来
                InstallButterLibGuard();
            }
            catch
            {
                // 诊断自身失败绝不外抛（连日志都不强求）
            }
        }

        // ═══════════════════════════════════════════════════════════════════════
        //  ButterLib 异常报告器保护
        // ═══════════════════════════════════════════════════════════════════════
        //
        // 【为什么需要】ButterLib 2.11.x 的
        //   `Bannerlord.ButterLib.ExceptionHandler.ExceptionReporter.Show(Exception)`
        //   在开头**无条件**去查父进程：
        //       Process.GetCurrentProcess() → ProcessExtensions.ParentProcess(…) → Process.GetProcessById(父 pid)
        //   父进程一退（Steam / 启动器关掉了）就抛 ArgumentException ⇒ 整个 Show 崩掉
        //   ⇒ **真正那个原始异常被一起带走**，玩家手里只剩一句
        //   「Process with an Id of … is not running」，排查彻底瞎掉。
        //   （2026-10-20 玩家实测：`<Mod>_crash.log` 里只剩这条二次异常，原始异常一条都没有。）
        //
        // 【怎么做】给 `Show` 挂 Prefix + Finalizer：
        //   · Prefix    ：`Show` 的**入参 exception 就是原始异常**（由 ButterLib 的 BEWPatch.Finalizer 传进来）
        //                 ⇒ 原样抄进本 mod 的崩溃日志，复用 Dump()
        //                 ⇒ 类型 / 消息 / 抛出处 / **责任方** / 完整栈 与其它条目**同一个格式**。
        //   · Finalizer ：`Show` 自己再炸时兜住，也记一笔，然后 `return null` **吞掉**
        //                 —— 反正它本来就要崩，吞掉至少能保证「原始异常已经写进日志」这件事不被毁。
        //
        // 【幂等】11 个 mod 都装也不会重复记：在 `exception.Data` 上打一个本工作区的私有键
        //   （ButterLib 自己就是用 exception.Data 去重的，同一个套路）——
        //   第一个 Prefix 打完标记，后面的看到标记直接放行。
        //
        // 【安全】ButterLib 没装 / 换版本把类型或方法改没了 ⇒ **静默跳过**；
        //   任何失败只吞掉，**绝不抛、绝不阻止加载**（崩溃诊断不能反过来搞崩启动）。
        //   正常路径行为**一个字都不变**：Prefix 只读只记，Finalizer 只在其本来就要崩时生效。
        //
        // ⚠️ 判据：`logs\<Mod>_crash.log` 里出现条目
        //   「ButterLib 捕获到的原始异常（被它的崩溃报告器接住）」⇒ 保护生效了。

        /// <summary>`exception.Data` 上的幂等标记键（本工作区私有，避免与 ButterLib / 其它 mod 撞名）</summary>
        private const string ButterLibGuardKey = "__bannerlord_workspace_crashdiag_butterlib_seen";

        /// <summary>是否已经成功挂过（静态守卫：单进程内本程序集只挂一次）</summary>
        private static bool _butterLibGuardInstalled;

        /// <summary>
        /// 给 ButterLib 的 <c>ExceptionReporter.Show(Exception)</c> 挂 Prefix + Finalizer。
        /// 本方法**永远不抛**；找不到目标就静默返回（等于"没装这层保护"，其余功能完全不受影响）。
        /// </summary>
        private static void InstallButterLibGuard()
        {
            try
            {
                if (_butterLibGuardInstalled) return;

                // ① 找 ButterLib 程序集与 ExceptionReporter 类型（没装 / 改名 ⇒ 直接放弃）
                Type reporter = null;
                foreach (System.Reflection.Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    try
                    {
                        if (asm.GetName().Name != "Bannerlord.ButterLib") continue;
                        reporter = asm.GetType("Bannerlord.ButterLib.ExceptionHandler.ExceptionReporter", false);
                        if (reporter != null) break;
                    }
                    catch { }
                }
                if (reporter == null) return;

                // ② 找 static void Show(Exception)
                System.Reflection.MethodInfo show = reporter.GetMethod(
                    "Show",
                    System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic,
                    null,
                    new[] { typeof(Exception) },
                    null);
                if (show == null) return;

                System.Reflection.BindingFlags np = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic;
                System.Reflection.MethodInfo pre = typeof(MountModCrashDiag).GetMethod("ButterLibShowPrefix", np);
                System.Reflection.MethodInfo fin = typeof(MountModCrashDiag).GetMethod("ButterLibShowFinalizer", np);
                if (pre == null || fin == null) return;

                // ③ 自己的 Harmony 实例（patch id 带模块 id，卸载与排查时一眼看得出是谁挂的）
                HarmonyLib.Harmony h = new HarmonyLib.Harmony("bannerlord." + OwnModuleId + ".crashdiag.butterlib");
                h.Patch(show,
                    prefix: new HarmonyLib.HarmonyMethod(pre),
                    finalizer: new HarmonyLib.HarmonyMethod(fin));

                _butterLibGuardInstalled = true;
                Debug.Print("[CrashDiag] ButterLib 异常报告器保护已挂载: " + reporter.FullName + ".Show");
            }
            catch
            {
                // 静默：ButterLib 不兼容 / 版本改名 ⇒ 只是少一层保护，不影响本 mod 的任何功能
            }
        }

        /// <summary>
        /// <c>ExceptionReporter.Show</c> 的 Prefix：把**原始异常**抄进本 mod 的崩溃日志。
        /// ⚠️ 只读、只记，**不阻止**原方法（正常路径行为一个字不变）。
        /// </summary>
        private static void ButterLibShowPrefix(Exception exception)
        {
            try
            {
                if (exception == null) return;

                // 幂等：别的 mod（或本程序集的上一次调用）已经记过 ⇒ 放行，避免 11 份重复
                try
                {
                    if (exception.Data == null || exception.Data.Contains(ButterLibGuardKey)) return;
                    exception.Data[ButterLibGuardKey] = true;
                }
                catch { return; }   // 连 Data 都不让改 ⇒ 记不成，直接放行（绝不制造二次异常）

                Dump("ButterLib 捕获到的原始异常（被它的崩溃报告器接住）", exception, null);
            }
            catch { }
        }

        /// <summary>
        /// <c>ExceptionReporter.Show</c> 的 Finalizer：它自己再炸（父进程没了之类）时兜住并记一笔，
        /// 然后**一律返回 null 吞掉** —— 原本它就要崩，吞掉至少能保证「原始异常已经写进日志」。
        /// </summary>
        private static Exception ButterLibShowFinalizer(Exception __exception)
        {
            try
            {
                if (__exception != null)
                {
                    Dump("ButterLib 崩溃报告器自身出错（已拦下，原始异常见上一条）", __exception, null);
                }
            }
            catch { }
            return null;
        }


        /// <summary>
        /// 自动定位日志目录：取本程序集所在路径 → 找 <c>\Modules\</c> → 取模块目录名 →
        /// 拼 <c>&lt;模块目录&gt;\logs\</c>。定位失败则退到「本 dll 同级的 logs\」。
        /// ⚠️ 不用 <c>BasePath.Name</c>（它是 cwd 相对路径）—— 与项目日志规范同一条纪律。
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

        private static void EnsureLogFile()
        {
            try
            {
                if (!string.IsNullOrEmpty(_logDir) && !Directory.Exists(_logDir))
                    Directory.CreateDirectory(_logDir);

                // ⭐ 2026-10-19：**轮转**（原来这里是"跨进程保留"，实测攒到 102 次启动、77 KB 还在长）。
                //   规范要求「固定文件名 + 每次启动清空重建 ⇒ 永远只有最新一份」，
                //   但崩溃日志全清会让"上一次到底崩没崩"没处查 ⇒ 折中：**保留最近 3 次运行**。
                //   · 启动时：.2 删掉，.1 → .2，本次 → .1，然后新建本次的 .log
                //   · ⚠️ 只在 Install（进程内一次）走这里，不会在运行中被轮转掉
                RotateLogFile(_logPath, CrashLogKeepSessions);

                File.WriteAllText(_logPath, "=== " + ModName + " 崩溃诊断日志 ===\r\n"
                    + "（本文件只保留**本次运行**；每次启动把上一次移到 .1、再上一次移到 .2 —— 最多留 "
                    + CrashLogKeepSessions + " 次运行）\r\n"
                    + "（跨运行的「已知问题」记忆在 crash_seen.txt，它不轮转）\r\n\r\n",
                    new UTF8Encoding(false));
            }
            catch { }
        }

        /// <summary>崩溃日志保留几次运行（含当前这次）</summary>
        private const int CrashLogKeepSessions = 3;

        /// <summary>
        /// 文件轮转：<c>path</c> → <c>path.1</c> → … → 删掉最老的，最多保留 <paramref name="keep"/> 份（含当前）。
        /// ⚠️ 任何一步失败都只跳过该步（绝不能因为轮转失败就丢掉本次日志）。
        /// ⚠️ 被其它类复用 ⇒ <c>MountModNativeCrashGuard</c> 也调它（避免两套轮转实现分叉）。
        /// </summary>
        public static void RotateLogFile(string path, int keep)
        {
            if (string.IsNullOrEmpty(path) || keep < 1) return;
            try
            {
                // 1) 从最老开始腾位：删掉 .{keep-1}
                string oldest = path + "." + (keep - 1);
                try { if (File.Exists(oldest)) File.Delete(oldest); } catch { }
                // 2) 依次后移：.{i} → .{i+1}
                for (int i = keep - 2; i >= 1; i--)
                {
                    string from = path + "." + i;
                    string to = path + "." + (i + 1);
                    try
                    {
                        if (!File.Exists(from)) continue;
                        if (File.Exists(to)) File.Delete(to);
                        File.Move(from, to);
                    }
                    catch { }
                }
                // 3) 当前 → .1
                try
                {
                    if (File.Exists(path))
                    {
                        string first = path + ".1";
                        if (File.Exists(first)) File.Delete(first);
                        File.Move(path, first);
                    }
                }
                catch { }
            }
            catch { }
        }

        // ── 跨运行「已知问题」记忆的读 / 写 ──────────────────────────────────

        /// <summary>启动时读回 `crash_seen.txt`（每行 `指纹<TAB>次数`）。⚠️ 读不到就当中空表，绝不外抛。</summary>
        private static void LoadSeenFile()
        {
            if (_fcKnownLoaded) return;
            _fcKnownLoaded = true;
            try
            {
                if (string.IsNullOrEmpty(_seenPath) || !File.Exists(_seenPath)) return;
                string[] lines = File.ReadAllLines(_seenPath, Encoding.UTF8);
                for (int i = 0; i < lines.Length; i++)
                {
                    string ln = lines[i];
                    if (string.IsNullOrEmpty(ln)) continue;
                    int tab = ln.LastIndexOf('\t');
                    if (tab <= 0) continue;
                    string key = ln.Substring(0, tab);
                    // ⚠️ 自愈：旧格式指纹（后半段是本类钩子帧）一律丢弃 —— 那种指纹会把新 bug 当老问题藏掉
                    if (IsHookFrame(key)) continue;
                    int cnt;
                    if (!int.TryParse(ln.Substring(tab + 1), out cnt) || cnt < 1) cnt = 1;
                    if (_fcKnown.Count >= SeenMaxKeys) break;
                    _fcKnown[key] = cnt;
                }
            }
            catch { }
        }

        /// <summary>把记忆表整份写回（表很小、只在"新问题"或"次数变化"时写，不是热路径）。</summary>
        private static void SaveSeenFile()
        {
            try
            {
                if (string.IsNullOrEmpty(_seenPath)) return;
                StringBuilder sb = new StringBuilder(4096);
                foreach (KeyValuePair<string, int> kv in _fcKnown)
                    sb.Append(kv.Key).Append('\t').Append(kv.Value).Append("\r\n");
                if (!string.IsNullOrEmpty(_logDir) && !Directory.Exists(_logDir))
                    Directory.CreateDirectory(_logDir);
                File.WriteAllText(_seenPath, sb.ToString(), new UTF8Encoding(false));
            }
            catch { }
        }

        /// <summary>只写一行「已知问题」—— 用来替代几十行的完整堆栈（跨运行重复时）</summary>
        private static void WriteKnownIssueLine(string typeName, string culprit, int times, string owner)
        {
            try
            {
                StringBuilder sb = new StringBuilder(400);
                sb.Append("[").Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")).Append("] ")
                  .Append(Tag).Append(" —— [已知问题 · 第 ").Append(times).AppendLine(" 次]（完整堆栈只在首次记录，见 .1/.2 或更早）");
                sb.Append("  异常类型 : ").AppendLine(typeName);
                sb.Append("  抛出处   : ").AppendLine(culprit ?? "(判定不到)");
                sb.Append("  责任方   : ").AppendLine(owner ?? "(判定不了)");
                sb.Append("  写这份日志的 mod : ").Append(ModName).Append(" v").Append(ModVersion).AppendLine();
                sb.AppendLine();
                WriteAtTop(sb.ToString());
            }
            catch { }
        }

        private static void WriteHeader()        {
            try
            {
                string head = string.Format(
                    "===== {0} v{1} | pid={2} | 启动 {3} =====\r\n已加载 mod（{4} 个）：{5}\r\n\r\n",
                    ModName, ModVersion, System.Diagnostics.Process.GetCurrentProcess().Id,
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                    _installedMods.Count,
                    _installedMods.Count > 0 ? string.Join("、", _installedMods.ToArray()) : "（读取失败）");
                WriteAtTop(head);
            }
            catch { }
        }

        // ── 已加载 mod 清单（反射读 ModuleHelper，避免强类型依赖各版本游戏程序集）────

        private static void CollectInstalledMods()
        {
            try
            {
                var asms = AppDomain.CurrentDomain.GetAssemblies();
                System.Reflection.Assembly core = null;
                for (int i = 0; i < asms.Length; i++)
                {
                    if (asms[i] != null && asms[i].GetName().Name == "TaleWorlds.ModuleManager")
                    {
                        core = asms[i];
                        break;
                    }
                }
                if (core == null)
                    return;

                Type helper = core.GetType("TaleWorlds.ModuleManager.ModuleHelper");
                if (helper == null)
                    return;

                // ModuleHelper.GetModuleInfo(string) / GetModuleInfos() 都试（不同版本可能只有一个）
                System.Reflection.MethodInfo getAll = helper.GetMethod("GetModuleInfos",
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
                if (getAll != null && getAll.GetParameters().Length == 0)
                {
                    var list = getAll.Invoke(null, null) as System.Collections.IEnumerable;
                    if (list != null)
                    {
                        foreach (object mi in list)
                            AppendModuleInfo(mi);
                        return;
                    }
                }

                // 回退：按固定 id 逐个问
                string[] ids = new string[]
                {
                    "Native","SandBoxCore","CustomBattle","Sandbox","StoryMode",
                    "Bannerlord.Harmony","Bannerlord.ButterLib","Bannerlord.UIExtenderEx",
                    "Bannerlord.MBOptionScreen",
                    "MeritMod","MountMod","ProwessMod","SmithMod","SmithModAffix",
                    "WorkshopMod","ForgeLibraryMod","HybridForgeMod","BannerForgeMod","ChampionToolbox"
                };
                System.Reflection.MethodInfo get = helper.GetMethod("GetModuleInfo",
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static,
                    null, new Type[] { typeof(string) }, null);
                if (get == null)
                    return;
                foreach (string id in ids)
                {
                    try { AppendModuleInfo(get.Invoke(null, new object[] { id })); }
                    catch { }
                }
            }
            catch { }
        }

        private static void AppendModuleInfo(object mi)
        {
            if (mi == null)
                return;
            try
            {
                Type t = mi.GetType();
                var pId = t.GetProperty("Id");
                var pVer = t.GetProperty("Version");
                string id = pId != null ? (pId.GetValue(mi, null) as string ?? "") : "";
                string ver = pVer != null ? (pVer.GetValue(mi, null) as object ?? "").ToString() : "";
                if (string.IsNullOrEmpty(id))
                    return;
                _installedMods.Add(id + " " + ver);
            }
            catch { }
        }

        // ── 钩子 ───────────────────────────────────────────────────────────

        private static void OnUnhandledException(object sender, UnhandledExceptionEventArgs e)
        {
            try
            {
                Exception ex = e.ExceptionObject as Exception;
                Dump("未处理异常（进程即将终止）", ex, e.ExceptionObject);
            }
            catch { }
        }

        private static void OnUnobservedTaskException(object sender,
            System.Threading.Tasks.UnobservedTaskExceptionEventArgs e)
        {
            try
            {
                Exception ex = e.Exception;
                Dump("后台任务未观察异常（进程继续，但可能是隐患）", ex, ex);
            }
            catch { }
        }

        // ⭐⭐ 首次机会异常（FirstChance）—— 2026-10-19 新增
        //
        // 【为什么必须补这一条】（维护者实测：打开家族界面崩溃，CrashDoctor 抓到、我们一条没有）
        //   · 我们原来只挂 `UnhandledException`：**只有异常逃到线程顶部、进程要死了才触发**；
        //   · 而这次 `XmlException`（UIExtenderEx 的注入 XML 少一个闭合标签）被 **UIExtenderEx 自己 catch 了**
        //     （它转成 errorMessage 后跳过那颗节点）⇒ **永远到不了 UnhandledException** ⇒ 我们看不到；
        //   · CrashDoctor 抓得到，是因为它挂的是 `FirstChanceException`（异常**一被抛出**就通知，即使随后被 catch）。
        //   ⇒ 补上这一条，才覆盖"**被吞掉但会坏界面/坏数据**"的异常（这类恰恰最多）。
        //
        // 【⚠️ 为什么不能照抄"全记"】`FirstChanceException` 在游戏里**极其频繁**（大量 try/catch 控制流），
        //   每次取 `StackTrace` 都很贵。所以这里做三层限流，命中一层才付代价：
        //     ① **类型白名单**（只关心"会坏事"的那几类，字符串比较，零成本）；
        //     ② **同类型最多取 `FcMaxStackPerType` 次栈**（纯成本闸门；⚠️ 2026-10-19 前它是
        //        "同类型最多记 3 条"，会把真崩溃饿掉 —— 见常量区注释）；
        //     ③ **同"类型 + 首个非钩子帧"只记一次**（同一错误重复抛出只留一条，并注明重复次数）。
        //   另外还有总量上限 `FcMaxTotal`，防止某个循环异常把日志刷爆。
        //
        // 【⚠️ 只记"栈里有我们"的】归属判定沿用 `ModNamespacePrefix`：
        //   栈里没有任何 `MeritMod*` 帧的异常**一律不记** —— 那不该由我们负责，
        //   而且游戏本体的 first-chance 数量巨大，全记等于自废日志。
        //
        // 【⚠️ 本方法绝不能再抛异常】它会在**任意线程**、**任意异常路径**上被调到；
        //   内部任何失败都必须吞掉（否则 first-chance 里再抛 ⇒ 递归/雪崩）。

        private static readonly System.Collections.Generic.Dictionary<string, int> _fcTypeHits
            = new System.Collections.Generic.Dictionary<string, int>();
        private static readonly System.Collections.Generic.HashSet<string> _fcRecorded
            = new System.Collections.Generic.HashSet<string>();
        private static int _fcTotal;

        // ⚠️⚠️ 2026-10-19 修正（代价：真机崩溃的真栈被自己的日志吃掉）：
        //   原来是 `FcMaxPerType = 3` 且**在取栈之前**就判 —— 意思是"**同一异常类型一局最多处理 3 条**"。
        //   于是 pid=26544 那次：开局的 3 条 NRE 全是第三方噪声（HybridForgeMod 宣布 / ProwessMod
        //   `GetEncounterKey` / 原生 `MapEvent.PlayerMapEvent`）⇒ 名额用光 ⇒ **18:54:38 真正把游戏搞崩的
        //   那条 NRE（`PartyVM.ExecuteDone` 里）一条都没记**，`MeritMod_crash.log` 里只剩外壳
        //   （TargetInvocationException / MetadataToken），`crash_seen.txt` 里也没有它。
        //   ⇒ 现在拆成两道**互不干扰**的闸门：
        //     ① `FcMaxStackPerType`：只限制"**取栈成本**"（同类型最多取几十次），不再限制"能不能记"；
        //     ② 记录口径回到"**指纹**"：本会话首见指纹 ⇒ 永远完整记录；跨运行已知指纹 ⇒ 只写一行。
        //   ⇒ 结论：**已知噪声不再抢占新 bug 的名额**（这是原来最致命的一条）。
        private const int FcMaxStackPerType = 40;   // 同一异常类型最多"取栈"几次（纯成本闸门）
        private const int FcMaxTotal = 80;          // 本会话最多记几条（完整 + 一行都算）

        /// <summary>值得关心的异常类型（会坏界面 / 坏数据 / 坏注入的那些）</summary>
        private static bool IsWatchedFirstChance(string typeName)
        {
            switch (typeName)
            {
                case "XmlException":
                case "TargetInvocationException":
                case "InvalidOperationException":
                case "NullReferenceException":
                case "ArgumentException":
                case "IndexOutOfRangeException":
                case "MissingMethodException":
                case "MissingFieldException":
                case "TypeLoadException":
                case "TypeInitializationException":
                case "FormatException":
                    return true;
                default:
                    return false;
            }
        }

        private static void OnFirstChanceException(object sender,
            System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs e)
        {
            try
            {
                if (_fcTotal >= FcMaxTotal) return;
                Exception ex = e.Exception;
                if (ex == null) return;

                string tn = ex.GetType().Name;
                if (!IsWatchedFirstChance(tn)) return;

                int n;
                _fcTypeHits.TryGetValue(tn, out n);
                // ⚠️ 这道闸门**只管成本**（同类型最多取 40 次栈），不再决定"能不能记" ——
                //   原 `FcMaxPerType = 3` 的写法让启动期第三方噪声把名额吃光、真崩溃被吞（见常量区注释）。
                if (n >= FcMaxStackPerType) return;
                _fcTypeHits[tn] = n + 1;

                // 到这里才付代价：取"抛出时刻"的调用栈（此时 ex.StackTrace 往往还是 null）
                string stack = null;
                try { stack = new System.Diagnostics.StackTrace(false).ToString(); } catch { }
                if (string.IsNullOrEmpty(stack)) return;

                // ⚠️ 2026-10-19 修：原来这里是 `if (!StackHasOurNamespace(stack)) return;` ——
                //   但**首帧就是我们自己的钩子**（OnFirstChanceException）⇒ 这个过滤永远为 true（假过滤）。
                //   现在改成：指纹取**首个非钩子帧**（真正的抛出处），责任方也由这一帧判定。
                string culprit = FirstNonHookFrame(stack);
                if (string.IsNullOrEmpty(culprit)) return;    // 连一帧都取不到 ⇒ 没价值
                // ⭐ 统一口径：责任方 = 抛出处所在**模块名**（我方也写模块名，不写"本 mod"）
                //    ⇒ 11 个 mod 各自写出的这一行**字面量完全相同**，玩家拿任意一份都对得上。
                string owner = OwnerOfFrame(culprit);
                string key = tn + "|" + culprit;
                if (_fcRecorded.Contains(key)) return;
                _fcRecorded.Add(key);

                // ⭐ 跨运行去重：这个指纹以前见过 ⇒ 只留一行，不再重记完整堆栈（见上方 §跨运行记忆）
                //    ⚠️ `_fcKnown` 是普通 Dictionary，而 FirstChance 可能来自任意线程 ⇒ 读改存整段加锁。
                //    （`WriteAtTop` 里也取同一把锁，Monitor 可重入 ⇒ 不会自锁死）
                lock (_lock)
                {
                    int seenTimes;
                    if (_fcKnown.TryGetValue(key, out seenTimes))
                    {
                        seenTimes++;
                        _fcKnown[key] = seenTimes;
                        _fcTotal++;
                        WriteKnownIssueLine(tn, culprit, seenTimes, owner);
                        SaveSeenFile();
                        return;
                    }

                    // 第一次见：入库（表满就只提示一次，不再加新键）
                    if (_fcKnown.Count < SeenMaxKeys)
                    {
                        _fcKnown[key] = 1;
                        SaveSeenFile();
                    }
                    else if (!_fcKnownFullReported)
                    {
                        _fcKnownFullReported = true;
                        WriteKnownIssueLine(tn, culprit, 0, owner);   // 0 = 表满，仅提示
                    }
                }

                _fcTotal++;

                WriteFirstChance(tn, ex.Message, stack, culprit, owner);
            }
            catch
            {
                // ⚠️ 绝不外抛（见上方注释）
            }
        }

        /// <summary>
        /// ⚠️ **本类自己的方法在栈上时的标识**（2026-10-19 修 bug 引入）。
        /// 为什么需要它：首机会异常的「抛出时刻栈」里，**首帧就是我们自己的钩子**
        /// （`OnFirstChanceException`），于是
        ///   ① `StackHasOurNamespace` 永远为 true ⇒ 第三方 mod 的异常也全被当成"我们的"记进来；
        ///   ② 指纹退化成 `异常类型|我们的钩子帧` ⇒ **所有同类型异常共用一个指纹**
        ///      ⇒ 真正的新 bug 会被当成「已知问题」只留一行 —— **会藏 bug**。
        /// ⇒ 算指纹 / 判归属时必须先**跳过钩子帧**。
        /// </summary>
        private const string HookFrameMarker = "MeritMod.MountModCrashDiag.";

        private static bool IsHookFrame(string frameLine)
        {
            try
            {
                return !string.IsNullOrEmpty(frameLine)
                    && frameLine.IndexOf(HookFrameMarker, StringComparison.Ordinal) >= 0;
            }
            catch { return false; }
        }

        /// <summary>
        /// 取栈里第一条**不是本类钩子**的帧 —— 这才是「谁抛的」，指纹就用它。
        /// ⚠️ 不要求是我们自己的代码（第三方 mod 的帧也算），由 <see cref="OwnerOfFrame"/> 判责任方。
        /// </summary>
        private static string FirstNonHookFrame(string stack)
        {
            try
            {
                string[] lines = stack.Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries);
                for (int i = 0; i < lines.Length; i++)
                {
                    string ln = lines[i].Trim();
                    if (ln.Length == 0 || IsHookFrame(ln)) continue;
                    return ln;
                }
            }
            catch { }
            return null;
        }

        /// <summary>
        /// 由**一帧栈文本**判定「责任方」—— 返回值就是写进日志的那一行字面量：
        /// <c>游戏本体</c> / <c>模块 id</c>（如 <c>MeritMod</c>、<c>MountMod</c>）/ <c>null</c>（判定不了）。
        /// ⚠️ 关键：我方帧也返回**模块 id**（<see cref="Classify"/> 里返回 <see cref="OwnModuleId"/>），
        ///   而不是"本 mod"这种相对措辞 —— 这样 11 个 mod 各自写出的这一行**完全一致**。
        /// </summary>
        private static string OwnerOfFrame(string frame)
        {
            try
            {
                if (string.IsNullOrEmpty(frame)) return null;
                string f = frame.Trim();
                if (f.StartsWith("at ", StringComparison.Ordinal)) f = f.Substring(3).Trim();
                string tn = ExtractTypeName(f);
                string owner = Classify(tn);
                if (owner == "__GAME__") return "游戏本体";
                return owner;    // 模块 id；判定不了时是 null
            }
            catch { return null; }
        }

        private static void WriteFirstChance(string typeName, string message, string stack,
            string culprit, string owner)
        {
            try
            {
                StringBuilder sb = new StringBuilder(2048);
                sb.AppendLine("======================================================================");
                sb.Append("[").Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")).Append("] ")
                  .Append(Tag).AppendLine(" —— 首次机会异常（**已被捕获，进程继续**）");
                sb.AppendLine("----------------------------------------------------------------------");
                sb.AppendLine("  说明 : 这类异常**不会让游戏崩**，但如果发生在界面/注入/数据路径上，");
                sb.AppendLine("         表现就是「界面打不开 / 面板空白 / 数据不对」，而且原来这里一条都没有。");
                sb.Append("  异常类型 : ").AppendLine(typeName);
                sb.Append("  异常消息 : ").AppendLine(message ?? "-");
                sb.Append("  抛出处   : ").AppendLine(culprit ?? "(判定不到)");
                sb.Append("  责任方   : ").AppendLine(owner ?? "(判定不了)");
                sb.Append("  写这份日志的 mod : ").Append(ModName).Append(" v").Append(ModVersion).AppendLine();
                sb.AppendLine("  --- 抛出时刻的调用栈（已去掉本 mod 崩溃诊断自身的钩子帧标注）---");
                sb.AppendLine(stack ?? "(取不到)");
                sb.AppendLine("  · 请把这一段连同 " + ModName + " 的普通日志一起发给开发者。");
                sb.AppendLine("======================================================================");
                sb.AppendLine();
                WriteAtTop(sb.ToString());
            }
            catch { }
        }

        // ── 记录 + 判定 ────────────────────────────────────────────────────

        private static void Dump(string kind, Exception ex, object raw)
        {
            StackTraceInfo info = Analyze(ex);

            StringBuilder sb = new StringBuilder(4096);
            sb.AppendLine("======================================================================");
            sb.Append("[").Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")).Append("] ")
              .Append(Tag).Append(" —— ").AppendLine(kind);
            sb.AppendLine("----------------------------------------------------------------------");

            // ⭐ 责任方判定（本文件的存在意义）—— ⚠️ 字面量全工作区一致：不写"本 mod"
            sb.Append("  责任方   : ").AppendLine(info.OwnerText);
            sb.Append("  判定依据 : ").AppendLine(info.ReasonText);
            if (!string.IsNullOrEmpty(info.FirstRealFrame))
                sb.Append("  首个非框架帧 : ").AppendLine(info.FirstRealFrame);
            if (!string.IsNullOrEmpty(info.ModsInStack))
                sb.Append("  栈里出现的 mod : ").AppendLine(info.ModsInStack);
            sb.AppendLine();

            sb.Append("  异常类型 : ").AppendLine(ex != null ? ex.GetType().FullName : (raw != null ? raw.GetType().FullName : "null"));
            sb.Append("  异常消息 : ").AppendLine(ex != null ? ex.Message : "-");
            sb.AppendLine();

            // 环境
            try
            {
                sb.AppendLine("  --- 环境 ---");
                sb.Append("  进程 pid : ").AppendLine(System.Diagnostics.Process.GetCurrentProcess().Id.ToString());
                sb.Append("  写这份日志的 mod : ").Append(ModName).Append(" v").AppendLine(ModVersion);
                sb.Append("  已加载 mod : ").AppendLine(string.Join("、", _installedMods.ToArray()));
                sb.Append("  OS       : ").AppendLine(Environment.OSVersion.ToString());
                sb.Append("  CLR      : ").AppendLine(Environment.Version.ToString());
            }
            catch { }
            sb.AppendLine();

            // 完整堆栈（含 inner）
            sb.AppendLine("  --- 完整堆栈 ---");
            sb.AppendLine(info.FullStack ?? "(取不到堆栈)");
            sb.AppendLine();

            // 给维护者的一句话
            sb.AppendLine("  --- 怎么办 ---");
            sb.AppendLine("  · 本例责任方：" + info.OwnerText);
            sb.AppendLine("  · 请把上面这一段（到本行为止）连同 " + ModName + " 的普通日志一起发给开发者。");
            sb.AppendLine("  · ⚠️ 本文件只覆盖**托管（C#）异常**；若游戏是「直接闪退 / 无任何托管异常」，");
            sb.AppendLine("    那属于**原生崩溃**，需要 dump + 反汇编才能定位（本诊断不覆盖）。");
            sb.AppendLine("======================================================================");
            sb.AppendLine();

            WriteAtTop(sb.ToString());
        }

        private class StackTraceInfo
        {
            internal string FullStack;
            internal string OwnerText;      // 模块 id / 游戏本体 / 判定不了（⚠️ 全工作区字面量一致）
            internal string ReasonText;
            internal string FirstRealFrame;
            internal string ModsInStack;
        }

        /// <summary>
        /// 归属判定：逐帧取类型全名，按命名空间前缀匹配。
        /// 规则（与 CrashDoctor 同思路）：**第一个"非框架"的帧说了算** ——
        /// 那才是真正抛异常的地方；上面的 System/Reflection 帧只是调用包装。
        /// </summary>
        private static StackTraceInfo Analyze(Exception ex)
        {
            var res = new StackTraceInfo();
            if (ex == null)
            {
                res.OwnerText = "判定不了（没有异常对象）";
                res.ReasonText = "-";
                return res;
            }

            try { res.FullStack = ex.ToString(); }
            catch { res.FullStack = "(ToString 失败)"; }

            try
            {
                var sb = new StringBuilder();
                Exception cur = ex;
                while (cur != null)
                {
                    sb.AppendLine("[" + cur.GetType().FullName + "] " + cur.Message);
                    if (cur.StackTrace != null)
                        sb.AppendLine(cur.StackTrace);
                    cur = cur.InnerException;
                    if (cur != null)
                        sb.AppendLine("--- inner ---");
                }
                res.FullStack = sb.ToString();
            }
            catch { }

            try
            {
                string[] lines = (res.FullStack ?? "").Split('\n');
                var owners = new List<string>();
                foreach (string raw in lines)
                {
                    string line = raw.Trim();
                    if (!line.StartsWith("at ")) continue;

                    string frameText = line.Substring(3).Trim();
                    string typeName = ExtractTypeName(frameText);
                    if (string.IsNullOrEmpty(typeName))
                        continue;

                    // 记录第一个"非框架"帧
                    if (res.FirstRealFrame == null && !IsFrameworkType(typeName))
                        res.FirstRealFrame = frameText;

                    string owner = Classify(typeName);
                    if (owner != null && !owners.Contains(owner))
                        owners.Add(owner);
                }

                // 责任方 = 第一个非框架帧的责任方
                string main = null;
                if (!string.IsNullOrEmpty(res.FirstRealFrame))
                {
                    string t = ExtractTypeName(res.FirstRealFrame);
                    if (!string.IsNullOrEmpty(t))
                        main = Classify(t);
                }
                if (string.IsNullOrEmpty(main) && owners.Count > 0)
                    main = owners[0];

                // ⭐ 统一口径（2026-10-19 维护者定案）：责任方**一律写模块 id / 游戏本体**，
                //    绝不写"本 mod"这类相对措辞 ⇒ 11 个 mod 各自写出的这一段**逐字相同**，
                //    玩家从任意一个 mod 的 logs 目录拿出来的日志都对得上。
                if (string.IsNullOrEmpty(main))
                {
                    res.OwnerText = "判定不了";
                    res.ReasonText = "栈帧为空、全为系统框架，或归属无法识别";
                }
                else if (main == "__GAME__")
                {
                    res.OwnerText = "游戏本体";
                    res.ReasonText = "首个非框架帧属于 TaleWorlds.* / 游戏程序集";
                }
                else
                {
                    // main 此时已经是**模块 id**（我方由 Classify 返回 OwnModuleId）
                    res.OwnerText = main;
                    res.ReasonText = "首个非框架帧所在模块 = " + main;
                }

                var others = new List<string>();
                foreach (string o in owners)
                {
                    if (o == "__GAME__") others.Add("游戏本体");
                    else others.Add(o);          // 模块 id（含我方 = OwnModuleId）
                }
                res.ModsInStack = string.Join(" / ", others.ToArray());
            }
            catch
            {
                res.OwnerText = "判定不了（分析过程出错）";
                res.ReasonText = "Analyze 内部异常";
            }

            return res;
        }

        /// <summary>从 "Namespace.Type.Method(...)" 里取 "Namespace.Type"。</summary>
        private static string ExtractTypeName(string frame)
        {
            try
            {
                int p = frame.IndexOf('(');
                if (p < 0) p = frame.Length;
                string sig = frame.Substring(0, p).Trim();
                int lastDot = sig.LastIndexOf('.');
                if (lastDot <= 0) return sig;
                return sig.Substring(0, lastDot);
            }
            catch { return null; }
        }

        /// <summary>系统框架帧 —— 它们不代表"谁写的代码"。</summary>
        private static bool IsFrameworkType(string typeName)
        {
            if (string.IsNullOrEmpty(typeName)) return true;
            return typeName.StartsWith("System.", StringComparison.Ordinal)
                || typeName.StartsWith("Microsoft.", StringComparison.Ordinal)
                || typeName.StartsWith("Mono.", StringComparison.Ordinal)
                || typeName.StartsWith("HarmonyLib", StringComparison.Ordinal)
                || typeName.StartsWith("MonoMod", StringComparison.Ordinal)
                || typeName.StartsWith("Bannerlord.ModuleLoader", StringComparison.Ordinal)
                || typeName.StartsWith("Bannerlord.BUTR", StringComparison.Ordinal)
                || typeName.StartsWith("BUTR.", StringComparison.Ordinal);
        }

        /// <summary>分类：返回 <see cref="OwnModuleId"/>（我方）/ "__GAME__" / 其它 mod 的模块 id / null（不认识）。</summary>
        private static string Classify(string typeName)
        {
            if (string.IsNullOrEmpty(typeName))
                return null;

            // 1) 我们自己的命名空间
            //    ⚠️ **必须要求"前缀后面紧跟 `.` 或就到头"** —— 否则前缀重叠会误判：
            //    本项目真实例子：SmithMod 与 SmithModAffix 同处一个工作区，
            //    只判 StartsWith("SmithMod") 会把 `SmithModAffix.Api.X` 判成 SmithMod 的问题。
            //    ⭐ 返回**模块 id**（不是 "__OURS__"）⇒ 日志里的「责任方」在 11 个 mod 之间逐字一致。
            for (int i = 0; i < ModNamespacePrefix.Length; i++)
            {
                string p = ModNamespacePrefix[i];
                if (string.IsNullOrEmpty(p))
                    continue;
                if (typeName.Length == p.Length)
                {
                    if (string.Equals(typeName, p, StringComparison.Ordinal))
                        return OwnModuleId;
                    continue;
                }
                if (typeName.Length > p.Length
                    && typeName[p.Length] == '.'
                    && string.CompareOrdinal(typeName, 0, p, 0, p.Length) == 0)
                    return OwnModuleId;
            }

            // 2) 原版游戏程序集（命名空间几乎都是 TaleWorlds.*）
            if (typeName.StartsWith("TaleWorlds.", StringComparison.Ordinal)
                || typeName.StartsWith("SandBox.", StringComparison.Ordinal)
                || typeName.StartsWith("SandBox", StringComparison.Ordinal)
                || typeName.StartsWith("NavalDLC", StringComparison.Ordinal)
                || typeName.StartsWith("StoryMode", StringComparison.Ordinal)
                || typeName.StartsWith("Helpers.", StringComparison.Ordinal))
                return "__GAME__";

            // 3) 先问"这个类型是不是就在本程序集里" —— 覆盖「命名空间与模块 id 不一致」的情况。
            //    ⚠️ 真实例子：SmithModAffix 的日志门面 `SmithMod.DebugLog` 命名空间是 `SmithMod`，
            //    但文件/程序集属于 SmithModAffix；只按命名空间前缀或程序集名判，会误判成另一个 mod。
            try
            {
                if (typeof(MountModCrashDiag).Assembly.GetType(typeName, false) != null)
                    return OwnModuleId;
            }
            catch { }

            // 4) 其它 mod：拿类型名去已加载程序集里找，取其 Location 里的 Modules\<目录名>
            try
            {
                string asmName = null;
                int dot = typeName.IndexOf('.');
                if (dot > 0)
                    asmName = typeName.Substring(0, dot);

                if (!string.IsNullOrEmpty(asmName))
                {
                    var asms = AppDomain.CurrentDomain.GetAssemblies();
                    for (int i = 0; i < asms.Length; i++)
                    {
                        var a = asms[i];
                        if (a == null) continue;
                        string an = a.GetName().Name;
                        if (an == asmName || an == typeName)
                        {
                            string loc = null;
                            try { loc = a.Location; } catch { }
                            if (!string.IsNullOrEmpty(loc))
                            {
                                int idx = loc.IndexOf("\\Modules\\", StringComparison.OrdinalIgnoreCase);
                                if (idx >= 0)
                                {
                                    string rest = loc.Substring(idx + 9);
                                    int slash = rest.IndexOf('\\');
                                    return slash > 0 ? rest.Substring(0, slash) : rest;
                                }
                            }
                            return an;
                        }
                    }
                }
            }
            catch { }

            return null;
        }

        // ── 界面异常（⚠️ 2026-10-19 新增，**不受 FirstChance 配额限制**）────────────
        //
        // 【为什么单开一条通道】`Common.InvokeWithLog` 是 GauntletUI **所有绑定读写 + 命令执行的唯一漏斗**
        //   （`GetPropertyValue` / `SetPropertyValue` / `ExecuteCommand` 全走它）。原生实现是
        //   `try { methodInfo.Invoke(...) } catch (Exception e) { PrintDynamicInvokeDebugInfo(...); throw; }`
        //   —— 打完**照抛**，于是异常一路穿出 `ScreenManager.Update`，**直接把游戏搞崩**
        //   （2026-10-19 真机：`PartyVM.ExecuteDone` 里的 NRE ⇒ `crashes\2026-10-19_10.54.40\dump.dmp`）。
        //
        // ⚠️ 这类异常本该由 `OnFirstChanceException` 抓到，但那次被"同类型配额"饿掉了（见常量区注释）。
        //   ⇒ 这里从 `MeritViewModelGuard` 的 **Harmony Finalizer** 直接送进来：**该通道永不受配额影响**，
        //     因为"从界面里抛出来"这件事本身就是最高等级的取证对象。
        //
        // 【限流】只按"成员 + 异常类型"去重：首次写完整（含真实 InnerException 栈），
        //   之后第 2 / 10 / 100 / 每 100 次写一行计数 —— 属性 getter 每帧抛也不会刷爆文件。

        private static readonly System.Collections.Generic.Dictionary<string, int> _uiHits
            = new System.Collections.Generic.Dictionary<string, int>();
        private static int _uiTotal;
        private const int UiMaxEntries = 200;

        /// <summary>
        /// 记一条"从界面命令/属性里抛出来的异常"。
        /// ⚠️ 本方法**绝不外抛**（它在任何异常路径上被调用，再抛就雪崩）。
        /// </summary>
        /// <param name="memberName">被反射调用的成员名（如 `ExecuteDone` / `get_SomeProperty`）</param>
        /// <param name="ownerType">声明它的类型（如 `TaleWorlds.CampaignSystem.ViewModelCollection.Party.PartyVM`）</param>
        /// <param name="ex">原始异常；若是 `TargetInvocationException` 会自动展开到真实异常</param>
        /// <returns>本次是否写了**完整**那一条（调用方据此决定要不要再往 rgl 打一行，避免刷屏）</returns>
        internal static bool WriteInterfaceException(string memberName, string ownerType, Exception ex)
        {
            try
            {
                if (ex == null) return false;

                // 反射包装只是外壳 —— 真正有用的是里面那条
                Exception real = ex;
                int guard = 0;
                while (real is System.Reflection.TargetInvocationException && real.InnerException != null && guard++ < 8)
                    real = real.InnerException;

                string key = (memberName ?? "?") + "|" + (ownerType ?? "?") + "|" + real.GetType().Name;
                int n;
                lock (_lock)
                {
                    if (_uiHits.TryGetValue(key, out n)) n++; else n = 1;
                    _uiHits[key] = n;
                    if (n != 1 && n != 2 && n != 10 && n % 100 != 0) return false;
                    if (_uiTotal >= UiMaxEntries) return false;
                    _uiTotal++;
                }

                string target = string.Format("{0}（{1}）", memberName ?? "?", ownerType ?? "?");

                if (n > 1)
                {
                    // 重复：一行计数即可（细节在首次那条）
                    WriteAtTop("[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "] " + Tag
                        + " —— [界面异常 · 第 " + n + " 次] " + target
                        + " ｜ " + real.GetType().Name + "（完整栈只在首次记录）\r\n\r\n");
                    return false;
                }

                // 责任方：取真实异常栈的第一条"非框架帧"，判定口径与其它崩溃日志**逐字一致**
                string culprit = null;
                try
                {
                    string st = real.StackTrace;
                    if (!string.IsNullOrEmpty(st)) culprit = OwnerOfFrame(FirstLine(st));
                }
                catch { }

                StringBuilder sb = new StringBuilder(4096);
                sb.AppendLine("======================================================================");
                sb.Append("[").Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")).Append("] ")
                  .Append(Tag).AppendLine(" —— ★界面命令/属性抛异常★（GauntletUI 的反射漏斗 `Common.InvokeWithLog`）");
                sb.AppendLine("----------------------------------------------------------------------");
                sb.AppendLine("  说明 : 这类异常从**界面绑定/命令**里抛出 ⇒ 界面会空/会卡，**也可能直接把游戏搞崩**");
                sb.AppendLine("         （原生只打一行 `Exception occurred inside invoke: …` 然后照抛）。");
                sb.Append("  成员     : ").AppendLine(target);
                sb.Append("  责任方   : ").AppendLine(culprit ?? "(判定不了)");
                sb.Append("  写这份日志的 mod : ").Append(ModName).Append(" v").Append(ModVersion).AppendLine();
                sb.AppendLine("  --- 真实异常（含 InnerException 全链，这就是 rgl 日志里缺的那段栈）---");
                sb.AppendLine(real.ToString());
                sb.AppendLine("  · 请把这一段连同 " + ModName + " 的普通日志一起发给开发者。");
                sb.AppendLine("======================================================================");
                sb.AppendLine();
                WriteAtTop(sb.ToString());
                return true;
            }
            catch { return false; }
        }

        /// <summary>取多行栈里的第一条 `at …`（没有就取第一行非空行）</summary>
        private static string FirstLine(string stack)
        {
            try
            {
                string[] lines = stack.Split('\n');
                for (int i = 0; i < lines.Length; i++)
                {
                    string ln = lines[i] == null ? "" : lines[i].Trim();
                    if (ln.Length == 0) continue;
                    return ln;
                }
            }
            catch { }
            return null;
        }

        // ── 写盘（一次读、追加回，保证最新在最前）────────────────────────────

        private static void WriteAtTop(string text)
        {
            lock (_lock)
            {
                try
                {
                    string old = "";
                    try { if (File.Exists(_logPath)) old = File.ReadAllText(_logPath, Encoding.UTF8); } catch { }
                    File.WriteAllText(_logPath, text + old, new UTF8Encoding(false));
                }
                catch { }
            }
        }
    }
}