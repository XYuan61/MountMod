using System;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using MountMod.Core;
using TaleWorlds.CampaignSystem;
using TaleWorlds.Core;
using TaleWorlds.Library;
using TaleWorlds.MountAndBlade;

namespace MountMod
{
 /// <summary>
 /// MountMod（骑兵增强）模组主入口。
 ///
 /// 【一包多版本机制】SubModule.xml 里挂的是 Bannerlord.ModuleLoader.MountMod.dll（加载器），
 /// 它按 Tag「LoaderFilter = MountMod.v*.dll」找到同目录下的 5 个版本 dll，
 /// 再读各 dll 的 AssemblyMetadata("GameVersion")，挑出与当前游戏版本匹配的那一个加载本类。
 /// 因此：新增/重命名本类都不会影响 SubModule.xml，只要保持 default 构造函数即可。
 ///
 /// 【生命周期会被调用多次（血泪教训，）】
 /// Bannerlord.ModuleLoader 的 SubModule 在 `base.OnSubModuleLoad` 与 Harmony postfix
 /// （MBSubModuleBasePatch.OnSubModuleLoadPostfix）里各展开一次实现列表 ⇒ 本类的
 /// OnSubModuleLoad 会被调用【多次】。
 /// 所以**任何"只该做一次"的操作都必须幂等**：Harmony 注册、UIExtender 注册、数据初始化……
 /// 反例（MeritMod 的游戏崩溃）：第二次 UIExtender.Create(...).Register(...) 时，
 /// UIExtender.Register 发现同名实例已存在 ⇒ 只打一句 "already loaded!" 就 return（**不建 runtime**），
 /// 紧接着的 Enable 看到 _runtime == null ⇒ MessageUtils.Fail ⇒ Trace.Fail ⇒ Debugger.Break
 /// ⇒ 弹断言框 / 进程崩溃（日志表现：卡住几十秒，之后还打出"初始化完成"的假成功）。
 ///
 /// 【适配范围】v1.3.15 / v1.4.5 / v1.4.6 / v1.4.7 / v1.4.8（当前主平台 v1.4.8）。
 /// 版本间 API 差异用条件编译：#if VERSION_1_3 ... #else ... #endif
 /// </summary>
    public class MountModSubModule : MBSubModuleBase
    {
        #region 常量与静态属性

 /// <summary>Harmony 补丁唯一所有者 ID（反向域名格式，避免与其它 mod 冲突）</summary>
        public const string ModUniqueId = "com.mountmod.core";

 /// <summary>模组模块名，必须与 SubModule.xml 的 &lt;Id value="MountMod" /&gt; 完全一致</summary>
        public const string ModName = "MountMod";

 /// <summary>模组版本号（与 Packaging\SubModule.xml、部署副本 SubModule.xml 三处必须一致）</summary>
        public const string ModVersion = "1.2.0";

 /// <summary>Harmony 全局实例，供所有补丁类统一使用</summary>
        public static Harmony HarmonyInstance { get; private set; }

 /// <summary>模组主入口单例</summary>
        public static MountModSubModule Instance { get; private set; }

 /// <summary>模组是否已成功完成加载</summary>
        public static bool IsLoaded { get; private set; }

 /// <summary>
 /// 一次性初始化守卫（见类注释：ModuleLoader 会把 OnSubModuleLoad 展开多次）。只放行第一次。
 /// </summary>
        private static bool _oneTimeInitDone;

 /// <summary>进程级"主份"标记键（跨程序集共享 ⇒ 静态字段挡不住两个程序集各来一份）。</summary>
        private const string PrimaryGuardKey = "MountMod.PrimaryInstanceOwner";

 /// <summary>本程序集的主份实例（⚠️ 必须按**实例**判身份：单靠 static bool 挡不住同程序集 new 出的第二个实例）。</summary>
        private static object _primaryOwner;

 /// <summary>本实例是不是主份（回调与卸载一律用它判，不用 static bool）。</summary>
        private bool IsPrimaryHere { get { return ReferenceEquals(_primaryOwner, this); } }

 /// <summary>
 /// 认领主份 —— 先到先得。把**入口实例**存进 AppDomain 当令牌：同一实例重入
 /// （ModuleLoader 把本实例展开多次）仍算主份；另一个程序集来抢 ⇒ 让位。
 /// ⚠️ 兜底必须是 true：AppDomain 万一出问题，宁可两份都跑，也绝不能两份都不干活（mod 全废）。
 /// </summary>
        private bool ClaimPrimary()
        {
            try
            {
 // ⚠️ 认领必须**原子**：锁要用跨程序集共享的对象（各 dll 自己的 static lock 互相不认），
 // 这里锁 AppDomain 域对象本身；否则两个程序集可能同时读到空键、各自认领成功。
                lock (AppDomain.CurrentDomain)
                {
                    object owner = AppDomain.CurrentDomain.GetData(PrimaryGuardKey);
                    if (owner != null) return ReferenceEquals(owner, this);
                    AppDomain.CurrentDomain.SetData(PrimaryGuardKey, this);
                    return true;
                }
            }
            catch { return true; }
        }

 /// <summary>
 /// 已处理过的 GameStarter 引用。
 /// OnGameStart 每次开新战役 / 读档都会调用（必须每次都执行注册），
 /// 但【同一次】会话若被重复调用必须跳过，否则 Behavior / Model 会被注册两遍。
 /// </summary>
        private static object _lastGameStarter;

 /// <summary>【排查用】本进程内 OnSubModuleLoad 被调用了多少次</summary>
        private static int _loadCallCount;

        #endregion

        #region 实例字段

 // 注：本 mod **刻意不使用 UIExtenderEx**（无界面扩展），故无 _uiExtender 字段。
 // 将来若要做界面功能，在这里加回 `private UIExtender _uiExtender;` 并在
 // OnSubModuleLoad 中 Create/Register/Enable、在 OnSubModuleUnloaded 中 Disable。

        #endregion

        #region 核心生命周期

        protected override void OnSubModuleLoad()
        {
            base.OnSubModuleLoad();

 // 【日志出口】本次运行清空重建（幂等；必须在任何一行日志之前）
            MountModLogFile.Init();

 // 【诊断】本份程序集（loader 双加载排查的唯一判据；副份也要打）
            string asmLocation = "?";
            try { asmLocation = GetType().Assembly.Location; } catch { }
            LogInfo("OnSubModuleLoad：本份程序集 = " + asmLocation);

 // ⚠️ 幂等守卫：放最前，且**不碰任何状态**（重入时把 IsLoaded 捋回 false 会让模组永久报废）
            if (_oneTimeInitDone)
            {
                LogInfo("OnSubModuleLoad 被重复调用，跳过一次性初始化（ModuleLoader 多次展开）");
                return;
            }
            _oneTimeInitDone = true;

 // 【进程级】跨程序集"主份"判据 —— 静态字段看不见另一个程序集
            if (!ClaimPrimary())
            {
 // ⚠️ 让位必须留**永远可见**的日志：否则"没跑"与"跑了没用"在日志里同形
                LogWarn("本份不是主份（另一程序集已接管）⇒ 整体让位：不挂补丁、不注册战斗行为、不调引擎参数｜本份程序集 = " + asmLocation);
                return;
            }
            _primaryOwner = this;

 // 确认是主份之后才写实例状态
            Instance = this;
            IsLoaded = false;

 // ⭐ 新增：崩溃诊断（全局托管异常钩子 + 归属判定）
 // 位置讲究：**必须在幂等守卫之后**（否则重复注册），且**尽早**（越早装越不漏）。
 // · 只做两件事：捕获托管未处理异常 → 写进本 mod 的 `logs\MountMod_crash.log`；
 // · **绝不吞异常、不改流程**（UnhandledException 本来也不可恢复）；
 // · 覆盖不到的：原生（C++）崩溃 —— 那种没有托管栈，只有 dump（见 `内部交接记录` §十一）。
 // ⚠️ 传 null ⇒ 内部自动定位到「dll 所在目录上溯两级 = Modules\MountMod\logs\」。
            MountModCrashDiag.Install(null);
            MountModNativeCrashGuard.Install(null);

 // 【排查用】记录调用次数并留下证据：ModuleLoader / ButterLib 的 wrapper 都可能把实现展开多次
            _loadCallCount++;
            LogInfo(string.Format("OnSubModuleLoad 第 {0} 次调用", _loadCallCount));
            if (_loadCallCount > 1)
            {
                LogInfo("重复调用堆栈:" + Environment.NewLine + new System.Diagnostics.StackTrace(true));
            }
            else
            {
                try { AuditLifecyclePatches(); }
                catch (Exception ex) { LogError("生命周期 patch 审计失败", ex); }
            }

            LogInfo("===== 模组开始加载 =====");

 // 【排查用】最早时机挂上 Trace 转发器：loader / ButterLib 的报错默认只走 OutputDebugString、
 // 不落 rgl_log ⇒ 挂上它才能看见「loader 为什么没加载实现」这类关键信息。
            MountModTraceListener.Install();

 // 1. 数据目录（文档\Mount and Blade II Bannerlord\Configs\MountMod）
            try
            {
                MountModPaths.EnsureAll();
                MountModDebug.Log("启动", string.Format("数据根目录: {0}", MountModPaths.RootDir));
            }
            catch (Exception ex)
            {
                LogError("数据目录初始化失败", ex);
            }

 // 2. Harmony 实例
 // ⚠️ 铁律（内部开发规范 第 9 条）：**绝不在模块加载期 patch 引擎热方法**。
 // `Agent.HandleBlow` 正是引擎热方法 ⇒ 这里**只创建实例**，
 // 实际挂载推迟到「进入战斗前」（见 OnBeforeMissionBehaviorInitialize），
 // 并受「启用骑兵增强功能」总开关门控。
 // 补丁本身仍逐个手动挂载（铁律第 3 条：不要用 PatchAll），每个补丁自己 try/catch。
            try
            {
                HarmonyInstance = new Harmony(ModUniqueId);
                LogInfo("Harmony 实例已创建（补丁将在进入战斗前挂载，遵循铁律第 9 条）");
            }
            catch (Exception ex)
            {
                LogError("Harmony 初始化失败", ex);
            }

 // 3. 同步 MCM 设置到热路径静态缓存，并把原生开关应用一次
 // 击退倍率是「每次命中」读的、速度监控开关是「每帧」读的 ⇒ 都不能靠查询 MCM，
 // 统一缓存在 MountModSettings 的静态字段里（SyncStaticCache 内部自带 try/catch）。
            MountModSettings.SyncStaticCache("模组加载", true);

 // 4. UI 扩展（UIExtenderEx 的 Mixin / PrefabExtension）—— **刻意不注册**
 //
 // ⚠️ 排障记录：本项目**没有任何 UI 扩展**，却一直在 `OnSubModuleLoad` 里
 // `UIExtender.Create/Register/Enable` —— 而 `Enable` 会在 UI 系统里应用/重载
 // Prefab 扩展，**可能干扰其它用 PrefabExtension 改 UI 的 mod**（玩家环境有
 // CharacterReload / EquipBestItemReloaded；症状是「角色界面 / 装备界面人物模型折叠」
 // 且「一装上就出现」，而当时本 mod 除了加载器之外唯一有外部影响的动作就是这个注册）。
 // ⇒ 起**彻底删掉注册逻辑**（连带删掉 MCM 里那个无效开关 —— 它本来也
 // 不生效：注册发生在此处、而那时 MCM 尚未就绪）。
 // ⇒ 将来真要做界面功能时，再按 UIExtenderEx 的规范在这里 Create/Register/Enable。
            LogInfo("未注册 UIExtender（本 mod 无界面扩展，避免干扰其它 mod 的界面扩展）");

            IsLoaded = true;
            LogInfo("===== 模组加载流程结束 =====");
        }

 /// <summary>
 /// 进入存档 / 新游戏时触发（每次会话都会调用，所以这里**不能**用"只做一次"的守卫）。
 /// 【扩展点 A】骑兵增强的 CampaignBehavior 与 GameModel 全部在这里注册。
 /// </summary>
        protected override void OnGameStart(Game game, IGameStarter gameStarterObject)
        {
            base.OnGameStart(game, gameStarterObject);

 // 副份让位（OnSubModuleLoad 已打过让位日志）
            if (!IsPrimaryHere) return;

            if (!IsLoaded)
                return;

 // 同一次会话被重复调用时跳过（ModuleLoader 多次展开的连带影响）
            if (ReferenceEquals(_lastGameStarter, gameStarterObject))
            {
                MountModDebug.Log("启动", "OnGameStart 同一次会话重复调用，跳过注册");
                return;
            }
            _lastGameStarter = gameStarterObject;

            try
            {
                if (gameStarterObject is CampaignGameStarter campaignStarter)
                {
 // 【扩展点 A】战役层（CampaignBehavior / GameModel）—— **本 mod 目前尚未用到**：
 // 现有功能全在 Mission 层（Harmony 补丁 + MissionBehavior，见 OnBeforeMissionBehaviorInitialize）。
 // 将来若要做战役层功能（马匹补给、骑兵招募之类），在这里注册：
 // campaignStarter.AddBehavior(new MountModXxxCampaignBehavior);
 // campaignStarter.AddModel<TaleWorlds.CampaignSystem.ComponentInterfaces.XxxModel>(new MountModXxxModel);
                    MountModDebug.Log("启动", "CampaignGameStarter 就绪（本 mod 暂未注册 CampaignBehavior / GameModel）");
                }

                InformationManager.DisplayMessage(
                    new InformationMessage(
                        string.Format("[{0} v{1}] 骑兵增强已加载", ModName, ModVersion),
                        Colors.Green));

                LogInfo("游戏会话启动，模组已在游戏内生效");
            }
            catch (Exception ex)
            {
                LogError("游戏启动阶段模组初始化失败", ex);
            }
        }

 /// <summary>
 /// 战斗场景注册窗口。
 /// 【扩展点 B】骑兵增强的 MissionBehavior（战斗内逐帧逻辑、骑乘/冲锋相关）在这里 Add。
 /// 时序：引擎先对本 SubModule 调 OnBeforeMissionBehaviorInitialize，
 /// 再对【此时已注册】的 behavior 统一调 OnBehaviorInitialize；到 OnMissionBehaviorInitialize 才加就太晚了。
 /// </summary>
        public override void OnBeforeMissionBehaviorInitialize(Mission mission)
        {
            base.OnBeforeMissionBehaviorInitialize(mission);

 // 副份让位（否则补丁挂两遍、原生参数被推两遍、MissionBehavior 注册两套）
            if (!IsPrimaryHere) return;

            try
            {
                if (mission == null)
                    return;

 // 每次进战斗前同步一次设置，覆盖两种情况：
 // ① 模块加载期 MCM 还没就绪（此时读不到值）；
 // ② 玩家手改 ModSettings JSON 后没重启游戏（MCM 实例仍是旧值，但 JSON 已是新值）。
 // forceLog = false：值没变就不打日志，避免每场战斗刷屏。
                MountModSettings.SyncStaticCache("进入战斗前同步", false);

 // ⭐【总开关】关闭 ⇒ **完全不介入本次战斗**（这是排障用的"纯净对照组"）：
 // 不挂 Harmony 补丁、不调用引擎原生参数接口、不改 Monster、不注册任何战斗行为。
 // 判据：装上本 mod 保持默认关，若异常仍在 ⇒ 问题在框架层；若正常 ⇒ 问题在功能层。
                if (!MountModSettings.EnableFeaturesCached)
                {
                    LogInfo("[总开关] 骑兵增强功能 = 关：本次战斗不介入（未挂补丁、未调引擎接口、未注册战斗行为）");
                    return;
                }

 // 1) 挂载 Harmony 补丁（幂等；刻意放在这里而不是模块加载期 —— 铁律第 9 条）
                if (HarmonyInstance != null)
                {
                    MountModKnockbackPatch.Apply(HarmonyInstance);
 // 骑兵「冲锋后重整」：给 AI 骑兵编队打开原生那个从未启用的 BehaviorRegroup
                    MountModCavalryRegroupPatch.Apply(HarmonyInstance);
 // 骑兵阵型间距：AI 骑兵 Line→原生 Loose（间距 2→6，左右 0.82m→2.10m）
                    MountModCavalryArrangementPatch.Apply(HarmonyInstance);
 // 骑手撞友军：解除友军限制 + 回调期间 Immortal（零伤害），撞飞表现全由原生算
 // （ 第二十二版；旧版"自己手搓 Blow"已删 ⇒ 不再把原生算好的方向覆盖掉）
                    MountModRiderChargeFriendlyPatch.Apply(HarmonyInstance);
 // 骑兵 AI 行为权重交接：没箭骑射编队压低游击权重，交回原版 BehaviorCharge
                    MountModCavalrySkirmishWeightPatch.Apply(HarmonyInstance);
 // 骑兵冲锋目标距离因子 + 近战命中探针（ 维护者批）：AI 骑乘兵 AiChargeHorsebackTargetDistFactor × 因子（无独立 MCM 总开关门控，因子项在开发者选项）
                    MountModCavalryChargeTargetFactorPatch.Apply(HarmonyInstance);
                    LogInfo(string.Format("Harmony 补丁注册完成，共 {0} 个目标方法",
                        HarmonyInstance.GetPatchedMethods().ToList().Count));
                }

 // 2) ⛔⛔ **第二十一版：这里原本"进战斗前把友军胶囊恢复成原版 0.95"的调用已删除** ——
 // 那个参数（`humanoid_physics_capsule_radius_multiplier_for_friend`）**本 mod 从此一概不碰**：
 // 它被三度实测证伪（压到 0.00 也不改 `Agent.CollisionCapsule` ⇒ 开关按了等于没按），
 // 既然从不压低、也就不存在"进战斗前要恢复干净"这回事。
 // ⚠️ 沿革：更早的"按「虚化」开关强力推成 0（整场常驻）"已被维护者判定为**错误的设计**
 // （全体友军人形不再互挡 ⇒ 引擎里 agent 状态会卡：**不听命令 / 虚空行走**）。
 // ✅ 现在"治卡住"改由「减少友军卡住」门控**重发解卡推力**。
 // ⚠️ 第二十二版：它原本门控的另一半"撞飞挡路步兵"（自建接触）**已随维护者定案删除** ——
 // 撞飞改由原生负责，受「友军被骑撞推开」门控（见 `MountModRiderChargeFriendlyPatch`）。

 // 2b) ⛔ **「马半径实验」已撤除** —— 实测结论（维护者确认）：
 // 把 `mount_radius_adder` 各 **+5.0**（放大 10 倍）之后，**绿轮廓
 // （`Agent.CollisionCapsule`）纹丝不动** ⇒ 那条线**只管视觉 / 骨骼、不管碰撞**
 // ⇒ 与"压友军胶囊"一样走不通 —— **「缩小马的碰撞体」在引擎里没有出口**。
 // （连同 `MountModNativeParamOverride.ApplyMountRadiusProbe` / `MountRadiusProbeDelta`
 // 一起删除，不留死代码。）

 // 3) 冲锋判定速度门槛：同样在进战斗前强推 —— 该值必须写入 Monster 后、agent 创建前才生效
                MountModSettings.ApplyChargeThresholdForced();

 // 3b) ⚠️【临时实验 · 第二轮】走 / 跑 阈值（`Monster.WalkingSpeedLimit`）——
 // 第一轮把它提到 4.5，维护者实测：「**还是行走动作，只不过是速度快了，像是有了个加速**」
 // ⇒ ① 值确实被引擎消费（速度真的变了）② 但动作没切 ⇒ 它是「**走路动作适用的
 // 速度区间上限**」，调高反而让走路动作覆盖更快速度。
 // ⇒ 本轮**反方向**：1.8 → 1.0（调低），让引擎更早切跑步动作。
 // **验完必须连同本行一起删**。

 // 3c) ⚠️【临时实验 · 第四轮】跑步动作的速度比例
 // `bipedal_sprint_speed_ratio`（原版 0.37 → 0.02）——**这次走运行时接口**。
 // 依据：探针实测"短距离就位时目标速度被压在 1.72~1.78 m/s（≈走路档），
 // 距离远时升到 4.5+ ⇒ 动作切跑步"，与维护者观察「远时跑步」一致。
 // ⚠️ 第三轮曾用 XML 覆盖改这个参数但没变化 ⇒ 本次改用能**留日志自证**的运行时接口，
 // 以排除"其实是那套 XML 覆盖根本没生效"。**验完必须连同本行一起删。**

 // 4) 注册骑兵速度监控（调试用；内部自带 MCM「骑兵速度监控日志」门控，默认关 ⇒ 零开销）
                mission.AddMissionBehavior(new MountModCavalrySpeedMonitor());
 // 4b) 骑兵脱战量具（纯只读；与上一个共用 MCM 门控）—— 答「Regroup 被选中过没有 / 卡住时实速占上限多少」
                mission.AddMissionBehavior(new MountModCavalryDisengageProbe());
 // 4c) 骑兵拉冲·单兵级（MCM「骑兵拉冲脱战」门控，默认开）—— 被顶住的**单个**骑兵自己往后退出来
                mission.AddMissionBehavior(new MountModCavalrySkirmishChargeBehavior());
 // 4d) 骑射 / 远程射手单兵拉扯（MCM「骑射与远程射手拉扯 AI」Order 18 门控，默认开）
 // —— 保留原生索敌；敌兵贴近时短促脚本侧移 / 后撤；玩家订单与 AI 编队指令优先让行
                mission.AddMissionBehavior(new MountModRangedSkirmishBehavior());
 // 4e) 近战骑乘兵命中探针（；调试总开关门控；每 10 s 汇总，只读）
                mission.AddMissionBehavior(new MountModCavalryMeleeProbeBehavior());
                LogInfo(string.Format("[骑射拉扯] 已注册 MountModRangedSkirmishBehavior（开关={0}，索敌=原生）",
                    MountModSettings.RangedSkirmishCached ? "开" : "关"));

 // 5) 注册「冲锋惯性」（内部门控为「冲锋惯性」> 0，默认 0 = 关闭 ⇒ 零开销）
 // 同一 behavior 还兼作「撞击速度探针」（独立开关，默认关）
                mission.AddMissionBehavior(new MountModChargeMomentumBehavior());

                if (MountModDebug.MasterEnabled)
                {
                    MountModDebug.Log("战斗探针", string.Format(
                        "任务开始: Field={0}, Siege={1}, Sally={2}, Naval={3}",
                        mission.IsFieldBattle, mission.IsSiegeBattle, mission.IsSallyOutBattle, mission.IsNavalBattle));
                }

 // 在下面注册战斗行为，例如：
 // mission.AddMissionBehavior(new MountModMissionBehavior);
            }
            catch (Exception ex)
            {
                LogError("战斗初始化钩子异常", ex);
            }
        }

 /// <summary>
 /// 保留空实现：注册已前移到 OnBeforeMissionBehaviorInitialize，此处不能再 Add。
 /// </summary>
        public override void OnMissionBehaviorInitialize(Mission mission)
        {
            base.OnMissionBehaviorInitialize(mission);
        }

 /// <summary>
 /// 每帧（游戏主线程）调用。热路径，禁止在此打无门控日志。
 /// </summary>
        protected override void OnApplicationTick(float dt)
        {
            base.OnApplicationTick(dt);
        }

        protected override void OnSubModuleUnloaded()
        {
            base.OnSubModuleUnloaded();

 // ⚠️ 副份不许卸：否则会 UnpatchAll 掉主份的补丁、清掉主份的进程级标记
            if (!IsPrimaryHere) return;

            LogInfo("开始卸载模组，清理所有资源");

 // 注：无 UIExtender 资源需要释放（本 mod 刻意不注册，见 OnSubModuleLoad 第 4 步）。

            if (HarmonyInstance != null)
            {
                try
                {
 // 先逐个 Remove：它们除了 Unpatch 还负责把各自的幂等标志（_applied）重置回 false，
 // 否则「卸载后再加载」时 Apply 会被幂等守卫直接跳过、补丁不会重新挂上。
                    MountModKnockbackPatch.Remove(HarmonyInstance);
                    MountModCavalryRegroupPatch.Remove(HarmonyInstance);
            MountModCavalryArrangementPatch.Remove(HarmonyInstance);
                    MountModRiderChargeFriendlyPatch.Remove(HarmonyInstance);
                    MountModCavalrySkirmishWeightPatch.Remove(HarmonyInstance);
                    MountModCavalryChargeTargetFactorPatch.Remove(HarmonyInstance);
                    HarmonyInstance.UnpatchAll(ModUniqueId);
                    HarmonyInstance = null;
                    LogInfo("Harmony 补丁已全部卸载");
                }
                catch (Exception ex)
                {
                    LogError("Harmony 补丁卸载失败", ex);
                }
            }

 // 允许下次加载重新做一次性初始化（本进程内若再次加载）
            IsLoaded = false;
            Instance = null;
            _oneTimeInitDone = false;
            _lastGameStarter = null;

 // ⚠️ 清键必须放最后：先清键会让另一份立刻认领并挂补丁，随后我们 Unpatch 就卸到它头上
            _primaryOwner = null;
            try { AppDomain.CurrentDomain.SetData(PrimaryGuardKey, null); } catch { }

            LogInfo("模组已完全卸载，所有资源已清理");
        }

        #endregion

        #region 排查工具（诊断用）

 /// <summary>
 /// 【排查用】把「谁在 patch 模块生命周期」打进运行日志。
 /// 用来确认当前环境下 ModuleLoader / ButterLib.SubModuleWrappers2 / ButterLib.DelayedSubModule
 /// 等基础设施究竟给 MBSubModuleBase 挂了多少层 patch —— 的启动崩溃排查靠它收口。
 /// </summary>
        private static void AuditLifecyclePatches()
        {
            MethodBase target = AccessTools.Method(typeof(MBSubModuleBase), "OnSubModuleLoad");
            if (target == null)
            {
                LogInfo("[审计] 找不到 MBSubModuleBase.OnSubModuleLoad");
                return;
            }

            Patches info = Harmony.GetPatchInfo(target);
            if (info == null)
            {
                LogInfo("[审计] MBSubModuleBase.OnSubModuleLoad 当前没有任何 patch");
                return;
            }

            LogInfo("[审计] OnSubModuleLoad patch owners: " + string.Join(" | ", info.Owners.ToArray()));
            foreach (Patch p in info.Prefixes)
            {
                LogInfo(string.Format("[审计]   prefix  owner={0} method={1}.{2} priority={3}",
                    p.owner,
                    p.PatchMethod.DeclaringType != null ? p.PatchMethod.DeclaringType.FullName : "(null)",
                    p.PatchMethod.Name,
                    p.priority));
            }
            foreach (Patch p in info.Postfixes)
            {
                LogInfo(string.Format("[审计]   postfix owner={0} method={1}.{2} priority={3}",
                    p.owner,
                    p.PatchMethod.DeclaringType != null ? p.PatchMethod.DeclaringType.FullName : "(null)",
                    p.PatchMethod.Name,
                    p.priority));
            }
        }

        #endregion

        #region 公共日志工具

 /// <summary>
 /// 信息级日志（生命周期 / 存读档 / 自愈等状态级）：**永远输出**，不受调试开关影响。
 /// </summary>
        public static void LogInfo(string message)
        {
            MountModLogFile.WriteInfo(string.Format("[{0} v{1}] {2}", ModName, ModVersion, message));
        }

 /// <summary>
 /// 调试档（受 MCM「开发者选项 → 调试日志总开关」控制）：**只进本 mod 的日志文件**，
 /// **不进游戏运行日志** —— 高频 / 流程细节走这里，rgl_log 才不会被刷屏（ 维护者定案）。
 /// </summary>
        public static void LogTrace(string message)
        {
            MountModLogFile.WriteTrace(string.Format("[{0} v{1}] {2}", ModName, ModVersion, message));
        }

 /// <summary>
 /// 警告级：**永远输出**（本文件 + 游戏运行日志）。
 /// 用于降级 / 让位 / 被拦 / 失败路径等"值得注意但不致命"的情况。
 /// </summary>
        public static void LogWarn(string message)
        {
            MountModLogFile.WriteWarn(string.Format("[{0} v{1}] {2}", ModName, ModVersion, message));
        }

 /// <summary>
 /// 错误级日志：**永远输出**，自动打印完整异常链与堆栈。
 /// </summary>
        public static void LogError(string message, Exception ex)
        {
            MountModLogFile.WriteError(string.Format("[{0} v{1}] [错误] {2}: {3}", ModName, ModVersion, message, ex.Message));
            MountModLogFile.WriteError("异常堆栈: " + ex.StackTrace);

            if (ex.InnerException != null)
            {
                MountModLogFile.WriteError("内部异常: " + ex.InnerException.Message);
                MountModLogFile.WriteError("内部异常堆栈: " + ex.InnerException.StackTrace);
            }
        }

        #endregion
    }
}
