using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace MountMod.Core
{
    /// <summary>
    /// 进程级 **Trace 转发器（安全版）** —— 把 .NET `Trace` 的输出转进游戏运行日志（`rgl_log_&lt;pid&gt;.txt`）。
    ///
    /// 【为什么需要它（2026-09-18 排查血泪 + 2026-10-07 玩家日志实证）】
    ///   `Bannerlord.ModuleLoader` 的 `LoaderHelper`、ButterLib 的若干子系统都用 `Trace.TraceError/TraceInformation` 报错，
    ///   而这些默认只写 OutputDebugString、**不落 rgl_log** ⇒ loader 明明失败了，日志里一片安静。
    ///   2026-10-07 一份玩家日志实测：**启用了 MountMod，但整份日志没有一行 MountMod** ——
    ///   因为 `LoaderHelper` 的每条失败路径都是 `Trace.TraceError(...) + yield break`
    ///   （「No implementations found.」/「No compatible implementations were found!」等共 5 条），
    ///   **既不抛异常、也不留痕**。挂上本转发器后这些行都会落进 rgl_log。
    ///
    /// 【⭐⭐ 这一版与旧版的区别（旧版的毛病必须记住，别改回去）】
    ///   旧版覆写了 `TraceListener.Fail` 且**不调用 base** ⇒ **吞掉了原版与其它 mod 的断言**
    ///   （原版在异常状态靠断言中断/回退某些流程，断言被吞 ⇒ 流程照常继续、状态停在错误结果上）
    ///   ⇒ 玩家实测「人物模型折叠」从偶发**变成常驻**，于是被迫改成"默认不挂 + 哨兵文件才挂"。
    ///   ✅ 本版**只覆写 `Write` / `WriteLine`**：
    ///     · `TraceError` / `TraceWarning` / `TraceInformation` 走的正是 `WriteHeader` + `WriteLine`
    ///       ⇒ **不碰 `Fail` 也能拿到加载器的全部报错**；
    ///     · 不覆写 `Fail` = **完全不改变断言行为** ⇒ 副作用消失 ⇒ **可以默认挂载**。
    ///   ⛔ 另：**别想在 `Fail` 里"顺手记一行"** —— 那正是上面事故的形态。
    ///
    /// 【与其它自家 mod 共存】用**进程级认领**（`AppDomain` 数据）：本工作区多个 mod 都带这层转发器时
    ///   **谁先到谁挂**，其余让位（否则每行日志会被写 N 遍、还各自占一份配额）。
    ///   ⚠️ 认领键 `DSH.TraceRelay.Owner` **全工作区统一**，别改。
    ///
    /// 【三条自我保护】去重（同一条只写一次）+ 硬上限（整场 <see cref="MaxLines"/> 行）+ 全程 try-catch。
    ///
    /// 【要关掉它】在数据根目录（`文档\...\Configs\MountMod\`）放一个 `_trace_listener_off.txt` 即可
    ///   —— 保留一个"出问题时能关"的阀门。
    /// </summary>
    public sealed class MountModTraceListener : TraceListener
    {
        private const string Tag = "[TraceRelay]";

        /// <summary>进程级认领键（**全工作区统一**，与 SmithMod 的同名实现互斥）。</summary>
        private const string ClaimKey = "DSH.TraceRelay.Owner";

        /// <summary>整场最多转写多少行（去重后计数）。</summary>
        private const int MaxLines = 400;

        /// <summary>关闭阀门：数据根目录里放这个文件就跳过挂载。</summary>
        private const string OffSwitchFileName = "_trace_listener_off.txt";

        private static readonly HashSet<string> SeenLines = new HashSet<string>();

        private static int _written;
        private static bool _cappedNotified;

        /// <summary>
        /// 挂载 listener（**可以重复调用**：同进程只有第一个调用者能挂上）。
        /// ⚠️ 幂等 + 全程 try-catch：日志转发绝不把加载流程带崩。
        /// </summary>
        public static void Install()
        {
            try
            {
                // ① 关闭阀门（保留"出问题能关"的能力）
                try
                {
                    string offSwitch = System.IO.Path.Combine(MountModPaths.RootDir, OffSwitchFileName);
                    if (System.IO.File.Exists(offSwitch))
                    {
                        MountModSubModule.LogInfo(Tag + " 已按关闭阀门跳过（存在 " + offSwitch + "）");
                        return;
                    }
                }
                catch { /* 路径取不到不拦着挂载 */ }

                // ② 进程级认领：别的自家 mod 先挂上了就让位
                object owner = null;
                try { owner = AppDomain.CurrentDomain.GetData(ClaimKey); }
                catch { }
                if (owner != null)
                {
                    // 让位也**留一句**（否则"没挂"与"让位"同形）
                    MountModSubModule.LogInfo(Tag + " 本进程已有转发器（认领者 = " + owner + "）⇒ 本 mod 让位");
                    return;
                }

                try { AppDomain.CurrentDomain.SetData(ClaimKey, "MountMod"); }
                catch { }

                Trace.Listeners.Add(new MountModTraceListener { Name = "DSH.TraceRelay" });
                MountModSubModule.LogInfo(Tag + " 已挂载（本进程之后所有 Trace 输出都会转写到这里；上限 "
                    + MaxLines + " 行，去重）");
            }
            catch (Exception ex)
            {
                MountModSubModule.LogError("挂载 Trace 转发器失败", ex);
            }
        }

        public override void Write(string message)
        {
            Emit(message);
        }

        public override void WriteLine(string message)
        {
            Emit(message);
        }

        // ⛔ 刻意**不覆写** Fail / Fail(string,string) —— 见类注释「旧版的毛病」。

        private static void Emit(string message)
        {
            try
            {
                if (string.IsNullOrEmpty(message))
                    return;

                string line = message.Trim();
                if (line.Length == 0)
                    return;

                if (_written >= MaxLines)
                {
                    if (!_cappedNotified)
                    {
                        _cappedNotified = true;
                        MountModSubModule.LogInfo(Tag + " 已达上限 " + MaxLines + " 行，后续不再转写");
                    }
                    return;
                }

                if (!SeenLines.Add(line))
                    return;   // 去重

                _written++;
                MountModSubModule.LogInfo(Tag + " " + line);
            }
            catch
            {
                // 日志本身绝不能影响主流程
            }
        }
    }
}
