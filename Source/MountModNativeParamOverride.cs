using System;
using System.Reflection;
using System.Text;
using MountMod.Core;
using TaleWorlds.Core;
using TaleWorlds.MountAndBlade;

namespace MountMod
{
    /// <summary>
    /// 原生参数的**运行时覆盖**（目前只服务「友军碰撞体积」滑块）。
    ///
    /// 【为什么必须反射】
    ///   引擎侧接口是 `IMBDebugExtensions`（`IMBDebugExtensions.cs`）：
    ///     · `[EngineMethod("override_native_parameter", …)] void OverrideNativeParameter(string paramName, float value);`  // :19
    ///     · `[EngineMethod("reload_native_parameters", …)] void ReloadNativeParameters();`                                 // :22
    ///   但它本身是 **`internal interface`**，入口字段 `MBAPI.IMBDebugExtensions`（`MBAPI.cs:54`）
    ///   也是 **`internal static`** ⇒ 本项目在别的程序集里，**编译期拿不到** ⇒ 只能反射。
    ///
    /// 【三个未验证的未知（引擎内部行为看不到，只能靠实测）】
    ///   1. 调 `OverrideNativeParameter` 后是**立即生效**，还是要先 `ReloadNativeParameters()`；
    ///   2. 在任务运行中调用是否**安全**（这是引擎的 debug 接口）；
    ///   3. 改了这个参数**是否真的影响友军碰撞** —— 该参数在 `native_parameters.xml` 里
    ///      **没有任何注释**（只有 id 与值），「调小 = 更容易挤过」是推断。
    ///   ⇒ 因此本类**全程 try/catch**：失败只记一行日志、**尽量不重试**，绝不影响主流程。
    ///
    /// 【参数】
    ///   `humanoid_physics_capsule_radius_multiplier_for_friend`（`native_parameters.xml:204`）
    ///   原版 **0.95**；同组：`..._for_enemy` = 1.5（`:207`）、`..._for_neutral` = 0.67（`:210`）。
    ///
    /// 【生效坐标】进战斗前强推一次（`OnBeforeMissionBehaviorInitialize`）+ 玩家改滑块时立即推。
    /// </summary>
    internal static class MountModNativeParamOverride
    {
        // ⛔ 2026-10-12 维护者要求「**取消 MCM 里面对胶囊大小的设置**」⇒ 原「友军碰撞体积」整套
        //   （MCM 项 + 静态缓存 + 进战斗前的强推调用 + 本类里的 `ApplyFriendCapsule` / `EnsureResolved`）
        //   **全部删除**。那本来就是"运行时覆盖 `humanoid_physics_capsule_radius_multiplier_for_friend`"，
        //   删掉 = **回到游戏原版 0.95**，不改任何 XML、也不动游戏目录。
        //   ⭐ 顺带记一条事实：那个参数只管 **humanoid（人形）** 的胶囊 ⇒ **跟马↔马无关**
        //     （马是非人形）⇒ 它从来就不是"卡马"的解药，删掉不影响本项目其它功能。
        //
        //   本类现在只保留「冲锋判定速度门槛」（它走 `Monster` 反射，与上面那套完全独立）。



        // ⭐⭐ 2026-10-12 第四版**恢复**（维护者决策：「**逻辑友方敌方分开就行**」）：
        //   上面那段"删除"的理由（"它只管人形 ⇒ 跟马↔马无关"）**依然成立** ——
        //   但维护者现在要治的恰恰是 **人形之间**（自己方步兵挡自己方骑兵/步兵挡步兵）⇒ **正好对症**。
        //   ⭐ 引擎自己就把胶囊半径**按阵营分开了**（`native_parameters.xml`）：
        //     `humanoid_physics_capsule_radius_multiplier_for_friend`  ← 友军（本项改它）
        //     `humanoid_physics_capsule_radius_multiplier_for_enemy`   ← 敌军（**不动**）
        //     `humanoid_physics_capsule_radius_multiplier_for_neutral` ← 中立（**不动**）
        //   ⇒ 这就是"**友方 / 敌方分开**"的天然入口，不需要自己造过滤。

        /// <summary>友军碰撞胶囊半径倍率的参数名。</summary>
        internal const string ParamFriendCapsule = "humanoid_physics_capsule_radius_multiplier_for_friend";

        /// <summary>原版默认值（恢复到它 = 回到游戏原样）。</summary>
        internal const float FriendCapsuleVanilla = 0.95f;

        /// <summary>「虚化」时推送的值 —— **0 = 友军之间完全不碰撞**（互相穿过）。</summary>
        internal const float FriendCapsuleGhostValue = 0f;

        private static bool _capsuleStructurallyFailed;   // 找不到类型/字段/方法 ⇒ 永久放弃，不再重试
        private static object _capsuleImpl;               // ScriptingInterfaceOfIMBDebugExtensions 实例
        private static MethodInfo _capsuleOverrideMethod;
        private static float _capsuleLastPushed = -1f;    // -1 = 从未推送过

        private static void LogCapsule(string message)
        {
            MountModSubModule.LogInfo("[虚化·友军碰撞] " + message);
        }

        private static void LogCapsuleFail(string message)
        {
            MountModSubModule.LogInfo("[失败][虚化·友军碰撞] " + message);
        }

        /// <summary>
        /// 反射解析引擎接口。只在需要时做一次；**结构性失败**（类型/字段/方法不存在）永久放弃，
        /// 但「实例为空」（引擎尚未初始化）允许下次再试。
        /// </summary>
        private static bool EnsureCapsuleResolved()
        {
            if (_capsuleStructurallyFailed)
                return false;
            if (_capsuleImpl != null && _capsuleOverrideMethod != null)
                return true;

            try
            {
                Type mbapi = typeof(Agent).Assembly.GetType("TaleWorlds.MountAndBlade.MBAPI");
                if (mbapi == null)
                {
                    _capsuleStructurallyFailed = true;
                    LogCapsuleFail("找不到 TaleWorlds.MountAndBlade.MBAPI 类型，引擎覆盖接口不可用（功能无效，游戏行为不变）");
                    return false;
                }

                FieldInfo field = mbapi.GetField("IMBDebugExtensions",
                    BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
                if (field == null)
                {
                    _capsuleStructurallyFailed = true;
                    LogCapsuleFail("MBAPI 里找不到 IMBDebugExtensions 字段，覆盖接口不可用（功能无效，游戏行为不变）");
                    return false;
                }

                object impl = field.GetValue(null);
                if (impl == null)
                {
                    // 不算结构性失败：可能引擎还没初始化，下次再试
                    LogCapsuleFail("IMBDebugExtensions 实例为空（引擎尚未就绪），下次再试");
                    return false;
                }

                MethodInfo method = impl.GetType().GetMethod("OverrideNativeParameter",
                    new Type[] { typeof(string), typeof(float) });
                if (method == null)
                {
                    _capsuleStructurallyFailed = true;
                    LogCapsuleFail("找不到 OverrideNativeParameter(string, float)，覆盖接口不可用（功能无效，游戏行为不变）");
                    return false;
                }

                _capsuleImpl = impl;
                _capsuleOverrideMethod = method;
                LogCapsule("引擎覆盖接口已就绪（实现类型 " + impl.GetType().Name + "）");
                return true;
            }
            catch (Exception ex)
            {
                _capsuleStructurallyFailed = true;
                LogCapsuleFail("反射解析异常：" + ex.Message + "（功能无效，游戏行为不变）");
                MountModDebug.LogException("虚化·友军碰撞", ex);
                return false;
            }
        }

        /// <summary>
        /// 把「**友军**碰撞胶囊半径倍率」推给引擎（**敌军 / 中立不动**）。
        ///
        /// ⚠️ **只调 `OverrideNativeParameter`，刻意不调 `ReloadNativeParameters()`** ——
        ///   后者是"从 XML 重新加载参数"，会把我们的覆盖**清掉**（并可能连"冲锋门槛"那份配置一起重置）。
        /// ⚠️ 历史遗留的未验证点（当年删得太快，没留下实测结论）：
        ///   ① `OverrideNativeParameter` 之后是否**立即生效**；
        ///   ② 改这个倍率**是否真的影响友军之间的实际阻挡**。
        ///   ⇒ 本轮就是去验证它：日志里会出现"已通过引擎接口设置 … = 0.00"，效果由维护者肉眼判。
        /// </summary>
        /// <param name="value">目标值（原版 0.95；「虚化」= 0）</param>
        /// <param name="forcePush">true = 即使与上次相同也再推一次（进战斗前强推，防任务切换被重置）</param>
        internal static void ApplyFriendCapsule(float value, bool forcePush)
        {
            try
            {
                // 【总开关】关闭时完全不碰引擎接口
                if (!MountModSettings.EnableFeaturesCached)
                    return;

                // 从未推送过、且值就是原版 ⇒ 完全不需要碰引擎
                if (_capsuleLastPushed < 0f && !forcePush && Math.Abs(value - FriendCapsuleVanilla) < 0.0001f)
                    return;

                // 该值已经推过 ⇒ 不重复调用（除非要求强推）
                if (_capsuleLastPushed >= 0f && Math.Abs(_capsuleLastPushed - value) < 0.0001f && !forcePush)
                    return;

                if (!EnsureCapsuleResolved())
                    return;   // 已记过日志，不刷屏

                _capsuleOverrideMethod.Invoke(_capsuleImpl, new object[] { ParamFriendCapsule, value });
                _capsuleLastPushed = value;

                LogCapsule(string.Format(
                    "已通过引擎接口设置 {0} = {1:F2}（原版 {2:F2}）⇒ {3}{4}",
                    ParamFriendCapsule, value, FriendCapsuleVanilla,
                    (value < 0.0001f) ? "**友军之间不再互相碰撞**（敌军 / 中立不受影响）" : "已恢复原版",
                    forcePush ? " [强推]" : string.Empty));
            }
            catch (Exception ex)
            {
                // 失败路径绝不静默：写一行可检索日志，游戏行为保持原样
                LogCapsuleFail("调用引擎接口失败：" + ex.Message + "（本次设置未生效，游戏行为不变）");
                MountModDebug.LogException("虚化·友军碰撞", ex);
            }
        }

        // ── 【临时实验】冲刺（跑步）动作的速度比例：`bipedal_sprint_speed_ratio`──

        /// <summary>
        /// 原版值（`Native\ModuleData\native_parameters.xml:20`）。
        /// </summary>
        internal const float SprintRatioVanilla = 0.37f;

        /// <summary>参数名（`Native\ModuleData\native_parameters.xml`）。</summary>
        internal const string ParamSprintRatio = "bipedal_sprint_speed_ratio";

        /// <summary>本轮实验值 —— 调到极低，让引擎在**几乎任何速度**上就认为应该用跑步动作。</summary>
        private const float SprintRatioProbeValue = 0.02f;

        private static bool _sprintRatioStructurallyFailed;
        private static float _sprintRatioLastPushed = -1f;

        private static void LogSprintRatio(string message)
        {
            MountModSubModule.LogInfo("[跑步动作·实验] " + message);
        }

        /// <summary>
        /// ⚠️ **2026-10-13 第三轮改用「运行时接口」而不是 XML 覆盖** —— 原因：
        ///   `ModuleData\native_parameters.xml` 那套覆盖**从未被验证过真的生效**
        ///   （当初挂的 `ragdoll_impulse_multiplier = 200` 哨兵，维护者没有反馈过尸体飞散）
        ///   ⇒ 第三轮「改了 0.01 却没变化」**无法排除是"根本没生效"**。
        ///   本方法走 `MBAPI.IMBDebugExtensions.OverrideNativeParameter`（与 `ApplyFriendCapsule` 同一条路），
        ///   ⭐ **并在日志里留下"推过什么值"的正面证据** ⇒ 一次就能分清"没生效"与"生效了但没用"。
        ///
        /// 【依据】探针实测（pid 14208）：短距离就位时引擎给的目标速度被压在 **1.72~1.78 m/s**
        ///   （≈ `WalkingSpeedLimit` 1.8）⇒ 动作落进"走路档"；距离远时目标速度升到 4.5+ ⇒ 动作切跑步
        ///   （与维护者观察「**远时跑步**」一致）。本参数名直译 = 「**冲刺动作在哪个速度比例上被使用**」。
        ///
        /// ⚠️ 仍是**临时实验**（bipedal ⇒ 全部人形含玩家一起变）；验完即撤。
        /// ⭐ 判据：下**短距离**「移动到此」⇒ **动作变跑 = 就是这个参数**；
        ///   **仍是走路（且速度仍 ~1.8）= 它也不是** ⇒ 换方向，不再调它（届时托管层可动的只剩速度属性那条线）。
        /// </summary>
        internal static void ApplySprintRatioProbe(bool forcePush)
        {
            try
            {
                if (_sprintRatioStructurallyFailed)
                    return;
                if (!MountModSettings.EnableFeaturesCached)
                    return;
                if (_sprintRatioLastPushed >= 0f && Math.Abs(_sprintRatioLastPushed - SprintRatioProbeValue) < 0.0001f && !forcePush)
                    return;

                if (!EnsureCapsuleResolved())
                    return;   // 复用同一套反射解析（同一接口），已记过失败日志

                _capsuleOverrideMethod.Invoke(_capsuleImpl, new object[] { ParamSprintRatio, SprintRatioProbeValue });
                _sprintRatioLastPushed = SprintRatioProbeValue;

                LogSprintRatio(string.Format(
                    "已通过**运行时接口**设置 {0} = {1:F2}（原版 {2:F2}）⇒ 若该参数管动作选择，"
                    + "步兵在**短距离就位**（目标速度约 1.8 m/s）时应当改用**跑步动作**；"
                    + "⚠️ 这是**临时实验**（全部人形含玩家一起变），验完即撤{3}",
                    ParamSprintRatio, SprintRatioProbeValue, SprintRatioVanilla,
                    forcePush ? " [强推]" : string.Empty));
            }
            catch (Exception ex)
            {
                _sprintRatioStructurallyFailed = true;
                LogSprintRatio("调用引擎接口失败：" + ex.Message + "（本次设置未生效，游戏行为不变）");
                MountModDebug.LogException("跑步动作·实验", ex);
            }
        }

        // ── 【临时实验】走 / 跑 阈值：`Monster.WalkingSpeedLimit`──────

        /// <summary>
        /// ⚠️ **第三轮（2026-10-13，方向：调低到 0.6）—— 依据本轮探针实测数据**
        ///
        /// 【探针实测（pid 14208，6 轮）】短距离就位时引擎给的目标速度被压在 **1.72~1.78 m/s**，
        ///   而 `Monster.WalkingSpeedLimit`（human）原版正好是 **1.8** ⇒ **目标速度恰好落在"走路档"**；
        ///   距离远时目标速度升到 4.5+ ⇒ 动作切跑步（与维护者观察「远时跑步」完全一致）。
        ///
        /// 【本轮假设】这个值是「**走路档适用的速度范围上限**」⇒ 调到 **0.6** 后，
        ///   1.78 m/s 的目标速度不再属于走路档 ⇒ 动作应切到跑步。
        ///
        /// 【前两轮为什么不算数】
        ///   · 4.5（调高）：速度变快但**仍是走路**（= 把更快的速度也划进走路档，方向错了）；
        ///   · 1.0（调低）：**可能只是没生效** —— `Agent.WalkSpeedCached` 只在
        ///     `ForceUpdateCachedAndFormationValues` 里赋值（`Agent.cs:3732/3747`），
        ///     改 `Monster` 对**已生成的 agent** 不会自动刷新（所以本轮配套做了强制刷新，见 behavior）。
        ///
        /// ⚠️ 仍是**临时实验**：`Monster` 按类型共享 ⇒ **玩家与所有 AI 人形一起变**；验完必撤。
        /// ⭐ 判据：下短距离「移动到此」⇒ **动作变跑 = 就是这个值**；
        ///   **仍是走路（且速度仍 ~1.8）= 它不是动作选择开关** ⇒ 换方向，不再调它。
        /// </summary>
        private const float WalkingSpeedLimitProbeValue = 0.6f;

        /// <summary>原版值（human）—— 用于判断"某个 agent 的缓存是否还是旧值"。</summary>
        internal const float WalkingSpeedLimitVanilla = 1.8f;

        private static bool _walkLimitStructurallyFailed;
        private static bool _walkLimitApplied;

        private static void LogWalkLimit(string message)
        {
            MountModSubModule.LogInfo("[走跑阈值·实验] " + message);
        }

        internal static void ApplyWalkingSpeedLimitProbe()
        {
            try
            {
                if (_walkLimitApplied || _walkLimitStructurallyFailed)
                    return;

                if (!MountModSettings.EnableFeaturesCached)
                    return;

                Game game = Game.Current;
                if (game == null || game.ObjectManager == null)
                {
                    LogWalkLimit("Game / ObjectManager 尚未就绪，下次再试（本实验未生效）");
                    return;
                }

                PropertyInfo prop = typeof(Monster).GetProperty("WalkingSpeedLimit");
                if (prop == null)
                {
                    _walkLimitStructurallyFailed = true;
                    LogWalkLimit("找不到 Monster.WalkingSpeedLimit ⇒ 实验无法进行（游戏行为保持原样）");
                    return;
                }

                var list = game.ObjectManager.GetObjectTypeList<Monster>();
                if (list == null)
                {
                    LogWalkLimit("拿不到 Monster 列表，下次再试");
                    return;
                }

                int changed = 0;
                string detail = string.Empty;
                foreach (Monster m in list)
                {
                    if (m == null)
                        continue;
                    // ⛔ 只改 human（步兵）—— 不碰马等其它 monster
                    if (!string.Equals(m.StringId, "human", StringComparison.Ordinal))
                        continue;

                    float cur = m.WalkingSpeedLimit;
                    if (Math.Abs(cur - WalkingSpeedLimitProbeValue) < 0.0001f)
                        continue;

                    prop.SetValue(m, WalkingSpeedLimitProbeValue, null);
                    changed++;
                    detail = string.Format("human: {0:F2} -> {1:F2}", cur, WalkingSpeedLimitProbeValue);
                }

                _walkLimitApplied = true;
                // ⭐ 2026-10-13 收束：探针值已调回原版 1.8 ⇒ **不再改变游戏行为**，
                //   因此**只在真的改动过时才打日志**（否则每次进战斗都刷一行"没改任何东西"的噪音）。
                if (changed > 0)
                {
                    LogWalkLimit(string.Format(
                        "已把 human 的走/跑阈值 WalkingSpeedLimit 改为 {0}（改 {1} 个：{2}）"
                        + " ⚠️ 本项只管**动作播放速度**、不管动作种类（两轮实验已证伪），当前值已等于原版 1.8",
                        WalkingSpeedLimitProbeValue, changed, detail));
                }
            }
            catch (Exception ex)
            {
                _walkLimitStructurallyFailed = true;
                LogWalkLimit("设置失败：" + ex.Message + "（游戏行为保持原样）");
                MountModDebug.LogException("走跑阈值·实验", ex);
            }
        }

        // ── 冲锋判定速度门槛（Monster.RelativeSpeedLimitForCharge）───────────

        /// <summary>原版 `horse` 的门槛值（`monsters.xml:181`）。</summary>
        // ⛔ 2026-10-12 **「马半径实验」已撤除** —— 实测结论（维护者确认「绿线没变」）：
        //   把 `mount_radius_adder` 各 **+5.0**（放大 10 倍）之后，**绿轮廓（`Agent.CollisionCapsule`）
        //   纹丝不动** ⇒ 那条线**只管视觉 / 骨骼、不管碰撞** ⇒ 与"压友军胶囊"一样走不通。
        //   ⇒ ⭐ **「缩小马的碰撞体」这条路在引擎里没有出口**（已排除两条：阵营胶囊参数、骨骼缩放）。
        //   （原 `ApplyMountRadiusProbe` / `MountRadiusProbeDelta` / `_mountRadiusProbeDone` 一并删除，不留死代码。）

        internal const float ChargeThresholdVanilla = 4.3f;

        private static float _lastThreshold = -1f;
        private static bool _thresholdStructurallyFailed;

        private static void LogThreshold(string message)
        {
            MountModSubModule.LogInfo("[冲锋门槛] " + message);
        }

        private static void LogThresholdFail(string message)
        {
            MountModSubModule.LogInfo("[失败][冲锋门槛] " + message);
        }

        /// <summary>
        /// 改「马撞被判定为冲锋所需的最低相对速度」。
        ///
        /// 【为什么这条重要】原版 `horse` = **4.3**（`monsters.xml:181`）：
        ///   相对速度 &lt; 4.3 ⇒ `AttackCollisionData.ChargeVelocity = 0` ⇒ `IsHorseCharge = false`（`:102`）
        ///   ⇒ **击退与击倒判定全部不触发** ⇒ 前排敌人不被撞开 ⇒ 更堵 ⇒ 自家马更慢 → 死锁。
        ///   **调低它就能让"被挤慢的骑兵"仍然撞出效果**，直接打断这条正反馈。
        ///
        /// 【原生事实】
        ///   · 该值在 `Monster` 上：`Monster.cs:84 public float RelativeSpeedLimitForCharge { get; private set; }`
        ///   · XML 读入：`:489`；未配置时默认 `float.MaxValue`（`:484`）
        ///   · 传递链：`MonsterExtensions.cs:153` → `AgentSpawnData.RelativeSpeedLimitForCharge`（`AgentSpawnData.cs:45`）→ 引擎
        ///   · ⇒ **必须在 agent 创建之前改**才生效（所以本方法在「进战斗前」强推一次）
        ///   · `Monster` 是 `sealed`、setter 为 private ⇒ **只能反射**
        ///
        /// ⚠️ 只改**显式配置过该属性**的 monster（跳过 `float.MaxValue` 的人类等），
        ///   且对所有坐骑生效（`horse` / `camel` / `mule` …），**敌我一致**。
        /// </summary>
        internal static void ApplyChargeThreshold(float value, bool forcePush)
        {
            try
            {
                // 【总开关】关闭时完全不碰 Monster（保持游戏原样）
                if (!MountModSettings.EnableFeaturesCached)
                    return;

                if (_thresholdStructurallyFailed)
                    return;

                // 从未推过且值等于原版 ⇒ 不需要动；值没变过 ⇒ 不重复推
                if (_lastThreshold < 0f && !forcePush && Math.Abs(value - ChargeThresholdVanilla) < 0.0001f)
                    return;
                if (_lastThreshold >= 0f && Math.Abs(_lastThreshold - value) < 0.0001f && !forcePush)
                    return;

                Game game = Game.Current;
                if (game == null || game.ObjectManager == null)
                {
                    LogThresholdFail("Game / ObjectManager 尚未就绪，下次再试");
                    return;
                }

                PropertyInfo prop = typeof(Monster).GetProperty("RelativeSpeedLimitForCharge");
                if (prop == null)
                {
                    _thresholdStructurallyFailed = true;
                    LogThresholdFail("找不到 Monster.RelativeSpeedLimitForCharge，功能无效（游戏行为不变）");
                    return;
                }

                var list = game.ObjectManager.GetObjectTypeList<Monster>();
                if (list == null)
                {
                    LogThresholdFail("拿不到 Monster 列表，下次再试");
                    return;
                }

                int changed = 0;
                StringBuilder detail = new StringBuilder();
                foreach (Monster m in list)
                {
                    if (m == null)
                        continue;

                    float cur = m.RelativeSpeedLimitForCharge;

                    // 跳过「未显式配置」的（默认 float.MaxValue，例如人类 monster）
                    if (float.IsPositiveInfinity(cur) || cur >= float.MaxValue * 0.5f)
                        continue;

                    if (Math.Abs(cur - value) < 0.0001f)
                        continue;

                    prop.SetValue(m, value, null);
                    changed++;

                    if (detail.Length < 160)
                        detail.Append(m.StringId).Append('(').Append(cur.ToString("F1")).Append(") ");
                }

                _lastThreshold = value;

                LogThreshold(string.Format("冲锋判定门槛 = {0:F1}，更新了 {1} 个 monster：{2}{3}",
                    value, changed, detail.ToString(), forcePush ? " [强推]" : string.Empty));
            }
            catch (Exception ex)
            {
                LogThresholdFail("设置失败：" + ex.Message + "（游戏行为不变）");
                MountModDebug.LogException("冲锋门槛", ex);
            }
        }
    }
}
