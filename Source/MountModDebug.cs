using System;

namespace MountMod.Core
{
    /// <summary>
    /// MountMod 调试日志门面（统一出口，禁止裸 Debug.Print）。
    ///
    /// 【分级约定】（与 SmithMod / ProwessMod / MeritMod 三家一致，跨项目统一）
    /// - 错误：`MountModSubModule.LogError` —— **永远输出**，不受本开关影响。
    /// - 摘要：`MountModSubModule.LogInfo` —— 生命周期 / 存读档等状态级日志，**永远输出**。
    /// - 调试：本门面 `Log` —— **受 MCM「开发者选项 → 调试日志总开关」控制**，关掉后一行也不产生。
    ///
    /// 【性能】门控判定必须发生在字符串拼接**之前**。热路径这样写：
    ///   `if (MountModDebug.MasterEnabled) MountModDebug.Log("标签", string.Format(...));`
    ///
    /// 【安全】读取设置包在 try/catch 里，读不到按"关闭"处理且不缓存，绝不因日志本身影响主流程。
    /// </summary>
    public static class MountModDebug
    {
        private static bool _cacheValid;
        private static bool _master;

        private static void Resolve()
        {
            if (_cacheValid) return;
            try
            {
                MountModSettings s = MountModSettings.Instance;
                if (s == null) return;   // 设置尚未就绪：不缓存，下次再试
                _master = s.DebugLogMaster;
                _cacheValid = true;
            }
            catch
            {
                // 读取失败：保持默认（关闭），不缓存
            }
        }

        /// <summary>设置变更后调用，让下次判定重新取值（MCM 改开关即时生效）。</summary>
        public static void InvalidateCache()
        {
            _cacheValid = false;
        }

        /// <summary>
        /// 调试日志总开关（MCM 开发者选项）。关闭时零输出、零拼接。
        /// </summary>
        public static bool MasterEnabled
        {
            get { Resolve(); return _master; }
        }

        /// <summary>输出调试日志（受总开关控制）</summary>
        public static void Log(string message)
        {
            if (!MasterEnabled) return;
            MountModSubModule.LogTrace("[调试] " + message);
        }

        /// <summary>输出带标签的调试日志（受总开关控制）。标签用于检索，如 [骑乘] [冲锋] [归位]。</summary>
        public static void Log(string tag, string message)
        {
            if (!MasterEnabled) return;
            MountModSubModule.LogTrace("[调试][" + tag + "] " + message);
        }

        /// <summary>
        /// 失败路径专用：先按错误输出一行（永不被开关吞掉），再补调试上下文。
        /// 约定：任何失败路径都不许静默 catch。
        /// </summary>
        public static void LogFailure(string tag, string message)
        {
            MountModSubModule.LogWarn("[失败][" + (tag ?? "-") + "] " + (message ?? "-"));
        }

        /// <summary>调试用的异常容器（保证异常本身不会打断主流程）</summary>
        public static void LogException(string tag, Exception ex)
        {
            try
            {
                MountModSubModule.LogWarn(string.Format("[异常][{0}] {1}", tag ?? "-", ex == null ? "null" : ex.Message));
                if (ex != null && ex.StackTrace != null)
                    MountModSubModule.LogWarn("  堆栈: " + ex.StackTrace);
            }
            catch { }
        }
    }
}
