using System;
using System.IO;
using TaleWorlds.Core;
using TaleWorlds.Library;

namespace MountMod.Core
{
    /// <summary>
    /// MountMod 统一文件路径管理（集中管理，禁止在其它文件散落硬编码路径）。
    ///
    /// 数据根目录：我的文档\Mount and Blade II Bannerlord\Configs\MountMod\
    /// 与游戏安装目录物理隔离——mod 更新/卸载、Steam 校验完整性都不会删玩家数据，
    /// 且避开 Program Files 的 UAC 写入限制（与 ProwessMod / SmithMod / MeritMod 一致）。
    /// </summary>
    public static class MountModPaths
    {
        private const string GameDocsFolder = "Mount and Blade II Bannerlord";
        private const string ModFolder = "MountMod";

        /// <summary>数据根目录：文档\Mount and Blade II Bannerlord\Configs\MountMod</summary>
        public static string RootDir { get; }

        /// <summary>配置目录：Root\config（本 mod 自己的 JSON 配置/数据，不依赖 MCM 时用）</summary>
        public static string ConfigDir { get; }

        /// <summary>存档相关目录：Root\saves</summary>
        public static string SavesDir { get; }

        /// <summary>日志目录：Root\logs</summary>
        public static string LogsDir { get; }

        /// <summary>MOD 自带的 ModuleData 目录（随包发布资源）</summary>
        public static string ModuleDataDir
        {
            get { return Path.Combine(BasePath.Name, "Modules", ModFolder, "ModuleData"); }
        }

        static MountModPaths()
        {
            try
            {
                // 优先用游戏自身的 PlatformFileHelper 定位文档根目录（与游戏 100% 一致，
                // 支持玩家用库位置/符号链接/启动器把文档重定向到别的盘）。
                string gameDocsRoot = GetGameDocumentsRoot();
                RootDir = Path.Combine(gameDocsRoot, "Configs", ModFolder);
                ConfigDir = Path.Combine(RootDir, "config");
                SavesDir = Path.Combine(RootDir, "saves");
                LogsDir = Path.Combine(RootDir, "logs");
                MountModSubModule.LogInfo(string.Format("MountModPaths 数据根目录: {0}", RootDir));
            }
            catch (Exception ex)
            {
                // 极端情况取不到文档目录：回退到游戏目录（保证不崩，并记录错误）
                MountModSubModule.LogError("MountModPaths 初始化异常，回退到游戏目录", ex);
                string fallback = Path.Combine(BasePath.Name, "Modules", ModFolder);
                RootDir = fallback;
                ConfigDir = Path.Combine(fallback, "config");
                SavesDir = Path.Combine(fallback, "saves");
                LogsDir = Path.Combine(fallback, "logs");
            }
        }

        /// <summary>
        /// 通过游戏 Common.PlatformFileHelper 获取文档根目录；
        /// 失败时回退到 SpecialFolder.Personal（与游戏 PlatformFileHelperPC 内部一致）。
        /// </summary>
        private static string GetGameDocumentsRoot()
        {
            try
            {
                IPlatformFileHelper helper = Common.PlatformFileHelper;
                if (helper != null)
                {
                    var dir = new PlatformDirectoryPath(PlatformFileType.User, "");
                    var file = new PlatformFilePath(dir, "");
                    string full = helper.GetFileFullPath(file);
                    if (!string.IsNullOrEmpty(full))
                    {
                        string root = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                        if (!string.IsNullOrEmpty(root))
                            return root;
                    }
                }
            }
            catch { /* 游戏 API 不可用时走兜底 */ }

            string docs = Environment.GetFolderPath(Environment.SpecialFolder.Personal);
            return Path.Combine(docs, GameDocsFolder);
        }

        /// <summary>创建全部数据目录（幂等，可重复调用）。</summary>
        public static void EnsureAll()
        {
            TryCreate(RootDir);
            TryCreate(ConfigDir);
            TryCreate(SavesDir);
            TryCreate(LogsDir);
        }

        private static void TryCreate(string dir)
        {
            try
            {
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);
            }
            catch (Exception ex)
            {
                MountModSubModule.LogError("创建目录失败: " + dir, ex);
            }
        }

        /// <summary>拼一个位于数据根目录下的绝对路径（自动建父目录）。</summary>
        public static string UnderRoot(string relativePath)
        {
            try
            {
                string full = Path.Combine(RootDir, relativePath ?? string.Empty);
                string parent = Path.GetDirectoryName(full);
                if (!string.IsNullOrEmpty(parent))
                    Directory.CreateDirectory(parent);
                return full;
            }
            catch (Exception ex)
            {
                MountModSubModule.LogError("拼路径失败: " + relativePath, ex);
                return Path.Combine(RootDir, relativePath ?? string.Empty);
            }
        }
    }
}
