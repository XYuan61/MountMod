using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using MountMod.Core;
using TaleWorlds.Core;
using TaleWorlds.Library;
using TaleWorlds.MountAndBlade;

namespace MountMod
{
    /// <summary>
    /// 骑手（马）撞**友方步兵** ⇒ **走原生自己的冲锋伤害链**（原样的击退 / 击倒 / 跌倒表现），
    ///   我们只做两件事：① **解除友军限制**；② **让实扣伤害为 0**。
    ///
    /// 【维护者 2026-10-15 定案（本次改动的唯一依据）】
    ///   「撞击友军时友军会直接向着自己的身后方向跌倒，而不是被撞击的方向。
    ///     这个逻辑不需要我们自己写，我们只需要在原生的基础上解除友军限制和让伤害为 0 就行」
    ///   ⇒ **不再手搓 `Blow`**：第二十二版把 19~21 版那套「自己填 `Blow` + 自己调
    ///     `victim.RegisterBlow(...)`」整条删除（连"自建接触"那条一起删，见下）。
    ///
    /// 【为什么以前是"往自己身后倒"（根因，可复核）】
    ///   · 旧代码把引擎**已经算好的**那份 `blow` 整个覆盖掉了：
    ///     `blow.Direction = new Vec3(0f, 0f, -1f)`（**竖直向下**），
    ///     `BaseMagnitude` / `BlowFlag` / `WeaponRecord` / `GlobalPosition` 也全换成我们自己填的值；
    ///   · 而"撞飞成什么样"是**原生消费 `Blow` 算出来的** ——
    ///     `Agent.HandleBlow` 末尾 `HandleBlowAux(ref b)`（`Agent.cs:5488`）只拿到 `b`
    ///     ⇒ 水平分量被我们抹成 0 ⇒ 原生只剩兜底表现 ⇒ **朝受害者自己的身后倒**。
    ///
    /// 【原生这条链是现成的（v1.4 反编译逐行核过；v1.3 同构，见下）】
    ///   · `Mission.ChargeDamageCallback`（`Mission.cs:6082`）首句：
    ///     <code>
    ///     if (victim.CurrentMortalityState == Agent.MortalityState.Invulnerable
    ///         || (attacker.RiderAgent != null &amp;&amp; !attacker.IsEnemyOf(victim)
    ///             &amp;&amp; !IsFriendlyFireAllowedForChargeDamage()))
    ///         return;                                  // ← 骑手撞友军：整条链退掉
    ///     </code>
    ///   · `IsFriendlyFireAllowedForChargeDamage()`（`Mission.cs:6382`）**首句**就是
    ///     `if (!GameNetwork.IsServer) return false;` ⇒ **单机恒 false**；
    ///     ⭐ 全树 grep：**唯一调用点就是上面那一句** ⇒ 让它返回 true = **精确地"只解除友军限制"**，
    ///       不牵连任何其它判定（这是本方案敢动它的全部理由）。
    ///   · 解除之后原生继续跑，**这一段一行都不用我们写**：
    ///     `GetAttackCollisionResults`（算伤害）→ `DecideAgentKnockedBackByBlow`
    ///     （`MissionCombatMechanicsHelper.cs:48-74`；马撞分支 = 用**马的移动方向 + 碰撞点**算
    ///      `ChargeDamageDotProduct ≥ 0.7`）→ `DecideAgentKnockedDownByBlow`（`:77-97`；马撞分支 =
    ///      `伤害 ≥ 最大血 × max(0, 抗性 − 0.4)`，`0.4` = `GetHorseChargePenetration()`）
    ///     → `RegisterBlow` ⇒ `Agent.HandleBlow` ⇒ native `HandleBlowAux`（击退/击倒/跌倒表现）。
    ///   · ⭐ **引擎传进来的 `blow` 本来就带着方向**：回调体内只往 `blow` 里写**伤害字段**
    ///     （`Mission.cs:6093-6100`：`BaseMagnitude` / `MovementSpeedDamageModifier` / `InflictedDamage` /
    ///      `SelfInflictedDamage` / `AbsorbedByArmor` / `DamageCalculated`）
    ///     ⇒ `Direction` / `GlobalPosition` / `WeaponRecord` / `AttackType` **全是原生预填的**
    ///     （伤害要过托管模型，原生算不了 ⇒ 分工必然如此；旁证：`Mission.CreateMeleeBlow`
    ///      的方向也是从 native 回调的 `Vec3 blowDirection` 参数来的，`:5535/5558`）。
    ///     ⇒ **我们一个字都不要碰它**。
    ///
    /// 【伤害为 0：借原生自己的开关，不写一行伤害逻辑】
    ///   · `Agent.HandleBlow`（`Agent.cs:5451`）`if (b.InflictedDamage &lt;= 0) return;`
    ///     ⇒ 伤害**必须** &gt; 0 才走得到击退（`InflictedDamage` 同时是击退/击倒判定的输入）
    ///     ⇒ **不能在伤害上做手脚**（把它抹成 0 = 连撞飞一起没了）；
    ///   · 同一函数 `:5458`：`if (CurrentMortalityState == MortalityState.Immortal || …) num = 0f;`
    ///     ⇒ 把受害者**临时**标成 `Immortal` ⇒ **实扣归 0**，且 `Health` 前后**相等**
    ///     ⇒ 血条不闪、伤害数字也不弹（`Mission.OnAgentHit` 拿到的 `damagedHp` 就是 0）。
    ///
    /// 【挂哪两个点 —— ⚠️ 必须"全有或全无"】
    ///   ① `Mission.IsFriendlyFireAllowedForChargeDamage` ⇒ Prefix 直接给 `true`（解除友军限制）；
    ///   ② `Mission.ChargeDamageCallback` ⇒ Prefix 开 `Immortal` 窗口 ＋ **Finalizer 原样还原**
    ///      （⚠️ 必须 Finalizer：它连"方法体抛异常"那条路都保证执行；
    ///        Postfix 在抛异常时不会跑 ⇒ 那个兵会**永久无敌**）。
    ///   ⛔ 只挂上 ① 而没挂上 ② ⇒ **友军会真的掉血**；只挂 ② ⇒ 原生那条链根本不执行（白挂）。
    ///     ⇒ `Apply` 里任何一步失败都会把已挂的那部分**撤掉**，并留一行日志说明"功能不可用"。
    ///
    /// 【第二十二版删掉了什么（维护者 2026-10-15 选择"只留原生那条"）】
    ///   · `KnockFriendly(...)`（自己填 `Blow` + `Immortal` + 自己调 `RegisterBlow`）；
    ///   · `KnockFriendlyByContact(...)` 与它在 `MountModChargeMomentumBehavior` 里的调用点
    ///     ——「自建接触」（每帧自己算胶囊接触、慢速顶住时把挡路友军撞开）**整条删除**：
    ///     它没有任何原生碰撞数据 ⇒ 方向只能我们编（旧版就是编成竖直向下）；
    ///     维护者定案后不再保留这条兜底路径。
    ///     ⚠️ 代价（已记录，不静默）：慢速顶住（马被自己人钉住）时**不再把人推开** ——
    ///       原生那条要求 `IsHorseCharge`（`RelativeSpeedLimitForCharge` 门槛）、且
    ///       `InflictedDamage > 0` 才走击退 ⇒ 慢速场景本来就不该由我们代劳。
    ///
    /// 【挂载时机】铁律：绝不在模块加载期 patch ⇒ 由
    ///   `MountModSubModule.OnBeforeMissionBehaviorInitialize` 在进入战斗前挂载，
    ///   `OnSubModuleUnloaded` 精确卸载（两个目标都要卸）。
    /// </summary>
    internal static class MountModRiderChargeFriendlyPatch
    {
        /// <summary>日志标签（检索用）。</summary>
        internal const string Tag = "友军骑撞";

        private const int FailIntervalMs = 5000;

        /// <summary>「友军骑撞」汇总行的间隔（毫秒，`LogInfo` 永远可见）。</summary>
        private const int SummaryIntervalMs = 5000;

        /// <summary>「原生态链结果」采样延迟（毫秒）—— 击退窗口很短，取 380 ms 看受害者被推成什么样。</summary>
        private const int PushProbeDelayMs = 380;

        /// <summary>「原生态链结果」最多打几行（之后只进汇总计数）。</summary>
        private const int PushProbeMaxLines = 8;

        /// <summary>
        /// ⭐⭐ 2026-10-15：**友军骑撞的冲击量下限**（写进 `Blow.BaseMagnitude`）。
        ///
        /// 【为什么需要它】维护者反馈「最后一场**有些友军不吃我的碰撞**」。日志（pid 408）实证：
        ///   · 原生探针三次实测 `BaseMagnitude = 0.00 / 0.97 / 1.78`（旧的自建 blow 是常量 200）；
        ///   · 同一场汇总行：`撞飞实测：几乎没动的 238 次`（961 次撞击里 25%）。
        ///   ⭐ 根因：原生 `baseMagnitude = (v_perp·d)² × d × MountChargeDamage`
        ///     ⇒ **马被友军挡住时速度只有 2~3 m/s ⇒ 平方后几乎归零** ⇒ 撞了人不动。
        /// 【为什么不是"乘倍率"】`MountModSettings.KnockbackMultiplier` 是**乘法**：`0.00 × 5 = 0`
        ///   ⇒ 必须给**下限**。（那一套只对敌军生效，这里另走一条。）
        /// 【取值】**200** = 旧版被维护者验收过的那个常量（实测位移 **0.81~0.92 米**，"把人挤开"的量）。
        ///   ⚠️ 要改说一个数即可（项目口径：这类手感量钉成常量、不占 MCM）。
        /// 【范围】只对**骑手撞非坐骑的友军**生效；**敌军撞击一个字节都不改**；马↔马不归这里。
        /// </summary>
        internal const float FriendlyChargeMinMagnitude = 200f;

        // ── 挂载状态 ─────────────────────────────────────────────────────
        private static MethodInfo _chargeTarget;      // Mission.ChargeDamageCallback
        private static MethodInfo _friendlyTarget;    // Mission.IsFriendlyFireAllowedForChargeDamage
        private static MethodInfo _combatLogTarget;   // Mission.PrintAttackCollisionResults
        private static bool _applied;
        private static int _lastFailTick;

        private static bool _firstLogged;             // 本场首次：原生 blow 探针（Prefix 打的）
        private static bool _resultLogged;            // 本场首次：原生链结果（Finalizer 打的）

        // ── 量具：本场撞了几次 / 马速区间 ────────────────────────────────
        //
        // 【为什么留它】改完之后"撞没撞开"全靠原生，日志里**不再有我们自己的动作行** ——
        //   没有量具就分不清「原生没给回调」「给了但伤害为 0（击退判定不跑）」「跑起来了」。
        private static int _summaryLastTick;
        private static int _summaryRound;
        private static int _hitCount;
        private static float _minSpeed = float.MaxValue;
        private static float _maxSpeed;
        private static float _sumSpeed;

        // ── 量具：「被撞完到底动没动」的实测样本 ─────────────────────────
        //
        // 【为什么必须有它】"撞开没效果"有三种完全不同的病因，日志里却同形：
        //     ① 原生压根没给回调（`RelativeSpeedLimitForCharge` 更上游那一关在挡）；
        //     ② 给了但 `InflictedDamage == 0` ⇒ `HandleBlow` 首句 return ⇒ 连击退判定都没跑；
        //     ③ 判定跑了、方向也对，但人没被推开（力度/姿势问题）。
        //   ⇒ 采样"被撞者 **撞前速度 → 380 ms 后速度 / 位移**"，一轮就能三选一。
        private struct PushProbe
        {
            public int VictimIndex;
            public float BeforeSpeed;
            public Vec3 BeforePos;
            public int StartTick;
        }

        private static readonly List<PushProbe> _pushProbes = new List<PushProbe>(32);
        private static int _pushProbeLines;
        private static int _pushProbeNoEffect;      // 采样后"几乎没动"的次数（速度增量 < 0.5 且位移 < 0.05 m）

        /// <summary>
        /// 一次回调的「临时无敌」凭据 —— 走 Harmony 的 **`__state`（逐调用）**，
        /// ⛔ **不用任何静态配对表**：`__state` 天然跟着那一次调用走，
        ///   连"别的 mod 的 Prefix 把原方法跳过了"这种情形都自动安全（默认值 = 什么都没做）。
        /// </summary>
        private struct ChargeHold
        {
            public Agent Victim;
            public Agent.MortalityState Before;
            public float HealthBefore;
        }

        /// <summary>新的一场战斗：重置"本场首次"与量具。
        /// ⚠️ 这些都是**静态字段、不会自己清** —— 否则"本场首次"只在**进程**里报一次，
        ///   汇总量具也会把上一场的数滚进来。由 `MountModChargeMomentumBehavior.OnBehaviorInitialize` 调用。</summary>
        internal static void ResetForMission()
        {
            _firstLogged = false;
            _resultLogged = false;
            _summaryLastTick = 0;
            _summaryRound = 0;
            _hitCount = 0;
            _minSpeed = float.MaxValue;
            _maxSpeed = 0f;
            _sumSpeed = 0f;
            _pushProbes.Clear();
            _pushProbeLines = 0;
            _pushProbeNoEffect = 0;
        }

        /// <summary>⭐ 记一次"被撞飞"样本 ⇒ 380 ms 后由 `Tick` 结算"到底动没动"。</summary>
        internal static void RecordPush(Agent victim)
        {
            try
            {
                if (victim == null || !victim.IsActive())
                    return;
                if (_pushProbes.Count >= 64)
                    return;                            // 防泄漏：极端混战下不无限堆

                _pushProbes.Add(new PushProbe
                {
                    VictimIndex = victim.Index,
                    BeforeSpeed = victim.GetCurrentVelocity().Length,
                    BeforePos = victim.Position,
                    StartTick = Environment.TickCount
                });
            }
            catch
            {
                // 热路径：量具失败绝不能影响主流程
            }
        }

        /// <summary>⭐ 每帧调用（由 `MountModChargeMomentumBehavior.OnMissionTick`）：
        /// ① 结算到期的"撞飞实测"样本；② 每 5 秒打一行汇总。
        /// ⚠️ **必须由 tick 定时驱动** —— 曾经把它挂在"下一次撞击"上，而撞击是稀疏事件
        ///   ⇒ 两次之间隔不到汇总间隔 ⇒ **汇总一行都打不出来**（pid 8936 实证）。</summary>
        internal static void Tick()
        {
            int now = Environment.TickCount;

            // ① 结算到期的"撞飞实测"样本
            if (_pushProbes.Count > 0)
            {
                Mission mission = Mission.Current;
                for (int i = _pushProbes.Count - 1; i >= 0; i--)
                {
                    PushProbe p = _pushProbes[i];
                    if (unchecked(now - p.StartTick) < PushProbeDelayMs)
                        continue;

                    _pushProbes.RemoveAt(i);

                    float afterSpeed = 0f;
                    float moved = 0f;
                    bool found = false;
                    try
                    {
                        Agent v = mission != null ? mission.FindAgentWithIndex(p.VictimIndex) : null;
                        if (v != null && v.IsActive())
                        {
                            afterSpeed = v.GetCurrentVelocity().Length;
                            Vec3 d = v.Position - p.BeforePos;
                            moved = (float)Math.Sqrt(d.x * d.x + d.y * d.y);
                            found = true;
                        }
                    }
                    catch
                    {
                    }

                    if (!found)
                        continue;

                    float gain = afterSpeed - p.BeforeSpeed;
                    bool noEffect = gain < 0.5f && moved < 0.05f;
                    if (noEffect)
                        _pushProbeNoEffect++;

                    if (_pushProbeLines < PushProbeMaxLines)
                    {
                        _pushProbeLines++;
                        MountModSubModule.LogInfo(string.Format(
                            "[{0}] 撞飞实测（第 {1} 次）：友方 #{2} 撞前 {3:F2} → 撞后 380 ms {4:F2} m/s"
                            + "（位移 {5:F2} m）⇒ {6}",
                            Tag, _pushProbeLines, p.VictimIndex,
                            p.BeforeSpeed, afterSpeed, moved,
                            noEffect ? "⚠️ 几乎没动（原生没判击退 / 或伤害为 0 没进那条链）" : "有效果"));
                    }
                }
            }

            // ② 每 5 秒一行汇总
            if (_summaryLastTick == 0)
            {
                _summaryLastTick = now;
                return;
            }

            if (unchecked(now - _summaryLastTick) < SummaryIntervalMs)
                return;

            _summaryLastTick = now;
            _summaryRound++;

            float avg = _hitCount > 0 ? _sumSpeed / _hitCount : 0f;
            MountModSubModule.LogInfo(string.Format(
                "[{0}] 汇总（第 {1} 轮）：本场累计原生撞开友军 {2} 次，马速区间 {3:F1} ~ {4:F1} m/s（平均 {5:F1}）；"
                + "**撞飞实测**：几乎没动的 {6} 次；解卡推力累计 {7} 次；"
                + "**友军低速撞开**（低于原生门槛、我们自己补推力）累计 {8} 次",
                Tag, _summaryRound, _hitCount,
                _hitCount > 0 ? _minSpeed : 0f, _maxSpeed, avg,
                _pushProbeNoEffect, MountModChargeMomentumBehavior.UnstickCount,
                MountModChargeMomentumBehavior.FriendlyLowPushCount));
        }

        /// <summary>
        /// 挂载补丁（幂等）。
        /// ⚠️ **全有或全无**：两个挂点任何一个失败，就把已经挂上的撤掉并留一行失败日志 ——
        ///   只挂"解除友军限制"而没挂"零伤害" ⇒ **友军会真的掉血**（比不装还糟）。
        /// </summary>
        internal static void Apply(Harmony harmony)
        {
            try
            {
                if (_applied)
                    return;

                if (harmony == null)
                {
                    MountModSubModule.LogInfo("[失败][" + Tag + "] Harmony 实例为空，补丁未挂载");
                    return;
                }

                // ① Mission.ChargeDamageCallback(ref AttackCollisionData, Blow, Agent, Agent) —— internal（Mission.cs:6082）
                _chargeTarget = AccessTools.Method(typeof(Mission), "ChargeDamageCallback");
                if (_chargeTarget == null)
                {
                    MountModSubModule.LogInfo("[失败][" + Tag + "] 找不到 Mission.ChargeDamageCallback，补丁未挂载（友军骑撞功能不可用）");
                    return;
                }

                // ② Mission.IsFriendlyFireAllowedForChargeDamage() —— private 实例方法（Mission.cs:6382）
                _friendlyTarget = AccessTools.Method(typeof(Mission), "IsFriendlyFireAllowedForChargeDamage");
                if (_friendlyTarget == null)
                {
                    MountModSubModule.LogInfo("[失败][" + Tag + "] 找不到 Mission.IsFriendlyFireAllowedForChargeDamage，补丁未挂载"
                        + "（友军骑撞功能不可用：解除不了友军限制）");
                    return;
                }

                MethodInfo prefix = typeof(MountModRiderChargeFriendlyPatch).GetMethod(
                    nameof(ChargePrefix), BindingFlags.Static | BindingFlags.NonPublic);
                MethodInfo finalizer = typeof(MountModRiderChargeFriendlyPatch).GetMethod(
                    nameof(ChargeFinalizer), BindingFlags.Static | BindingFlags.NonPublic);
                MethodInfo friendlyPrefix = typeof(MountModRiderChargeFriendlyPatch).GetMethod(
                    nameof(FriendlyFirePrefix), BindingFlags.Static | BindingFlags.NonPublic);
                MethodInfo combatLogPrefix = typeof(MountModRiderChargeFriendlyPatch).GetMethod(
                    nameof(CombatLogPrefix), BindingFlags.Static | BindingFlags.NonPublic);
                if (prefix == null || finalizer == null || friendlyPrefix == null || combatLogPrefix == null)
                {
                    MountModSubModule.LogInfo("[失败][" + Tag + "] 找不到 Prefix/Finalizer 方法，补丁未挂载");
                    return;
                }

                // 先挂 ②（Immortal 窗口 + Finalizer 还原）—— 它是"零伤害"的全部保障
                try
                {
                    harmony.Patch(_chargeTarget,
                        prefix: new HarmonyMethod(prefix),
                        finalizer: new HarmonyMethod(finalizer));
                }
                catch (Exception ex)
                {
                    MountModSubModule.LogError("[" + Tag + "] 「原生回调」挂载失败（本次不解除友军限制）", ex);
                    return;
                }

                // 再挂 ①（解除友军限制）—— 只有 ② 稳稳挂上之后才允许它生效
                try
                {
                    harmony.Patch(_friendlyTarget, prefix: new HarmonyMethod(friendlyPrefix));
                }
                catch (Exception ex)
                {
                    MountModSubModule.LogError("[" + Tag + "] 「解除友军限制」挂载失败 ⇒ 已把刚挂的原生回调那半撤回（功能不可用）", ex);
                    try
                    {
                        harmony.Unpatch(_chargeTarget, HarmonyPatchType.All, MountModSubModule.ModUniqueId);
                    }
                    catch
                    {
                    }
                    _chargeTarget = null;
                    return;
                }

                _applied = true;
                MountModSubModule.LogInfo("[" + Tag + "] 已挂载 Mission.IsFriendlyFireAllowedForChargeDamage Prefix"
                    + "（骑手撞友军 ⇒ 解除友军限制，走原生那条链；开关="
                    + (MountModSettings.FriendlyRiderPushCached ? "开" : "关") + "）");
                MountModSubModule.LogInfo("[" + Tag + "] 已挂载 Mission.ChargeDamageCallback Prefix + Finalizer"
                    + "（回调期间把受害者临时标 Immortal ⇒ 实扣 0、击退/击倒照走）");

                // ③ 屏蔽"伤害播报"（战斗日志）—— 独立挂载：它只影响**文字播报**，
                //    挂不上只是"还会弹伤害数字"，不影响"零伤害"本身 ⇒ 失败只记一行、不撤回前两个。
                _combatLogTarget = AccessTools.Method(typeof(Mission), "PrintAttackCollisionResults");
                if (_combatLogTarget == null)
                {
                    MountModSubModule.LogInfo("[" + Tag + "] 找不到 Mission.PrintAttackCollisionResults"
                        + "（不影响零伤害；但友军被撞时**仍会弹伤害播报**）");
                }
                else
                {
                    try
                    {
                        harmony.Patch(_combatLogTarget, prefix: new HarmonyMethod(combatLogPrefix));
                        MountModSubModule.LogInfo("[" + Tag + "] 已挂载 Mission.PrintAttackCollisionResults Prefix"
                            + "（友军骑撞 ⇒ 不写战斗日志 ⇒ **不再弹「对友军造成 N 伤害」**）");
                    }
                    catch (Exception ex)
                    {
                        MountModSubModule.LogError("[" + Tag + "] 「屏蔽伤害播报」挂载失败（友军被撞时仍会弹伤害播报）", ex);
                        _combatLogTarget = null;
                    }
                }
            }
            catch (Exception ex)
            {
                MountModSubModule.LogError("友军骑撞补丁挂载失败", ex);
            }
        }

        /// <summary>按我方 owner 精确卸载（不要整类 Unpatch）—— 三个挂点都要卸。</summary>
        internal static void Remove(Harmony harmony)
        {
            try
            {
                if (harmony != null)
                {
                    if (_chargeTarget != null)
                        harmony.Unpatch(_chargeTarget, HarmonyPatchType.All, MountModSubModule.ModUniqueId);
                    if (_friendlyTarget != null)
                        harmony.Unpatch(_friendlyTarget, HarmonyPatchType.All, MountModSubModule.ModUniqueId);
                    if (_combatLogTarget != null)
                        harmony.Unpatch(_combatLogTarget, HarmonyPatchType.All, MountModSubModule.ModUniqueId);
                    MountModSubModule.LogInfo("[" + Tag + "] 补丁已卸载");
                }
            }
            catch (Exception ex)
            {
                MountModSubModule.LogError("友军骑撞补丁卸载异常", ex);
            }
            finally
            {
                _chargeTarget = null;
                _friendlyTarget = null;
                _combatLogTarget = null;
                _applied = false;
            }
        }

        /// <summary>
        /// ③ **屏蔽"伤害播报"** —— `Mission.PrintAttackCollisionResults` 的 Prefix。
        ///
        /// 【为什么要它（维护者 2026-10-15 反馈）】「碰撞会显示伤害，不过我们已经取消伤害了，
        ///   所以不会死，**但是伤害播报很多**」。
        ///
        /// 【日志链（v1.4 反编译实证）】播报**不走** `Mission.OnAgentHit`（那条拿到的 `damagedHp` 是 0），
        ///   而是走**战斗日志**：
        ///   <code>
        ///   Mission.RegisterBlow（:5449）
        ///     if (b.InflictedDamage &gt; 0)  { combatLogData.InflictedDamage = b.InflictedDamage - …;
        ///                                     PrintAttackCollisionResults(...); }        // :5468-5472
        ///       → AddCombatLogSafe(...)  → _combatLogsCreated.Enqueue(...)                 // :6590 / :6616
        ///   Mission.ApplyGeneratedCombatLogs()  → CombatLogManager.GenerateCombatLog(...)  // :3910
        ///       → event OnGenerateCombatLog  → MissionGauntletKillNotificationSingleplayerUIHandler
        ///           if (logData.TotalDamage &gt; 0) → OnPersonalDamage(...)                   // 弹「对 XX 造成 N 伤害」
        ///   </code>
        ///   ⇒ 播报的是**算出来的伤害**（`b.InflictedDamage`），**与实扣无关** ⇒ `Immortal` 挡不住它。
        /// 【为什么改在这里】`PrintAttackCollisionResults` 是**唯一**的入队点（全树仅 `:5472` 一处调用，
        ///   v1.3 同构在 `:5410`/`:6522`），而且它**只做这一件事**（内部仅调 `AddCombatLogSafe`）
        ///   ⇒ Prefix 返回 false = 这一条日志根本不存在，**不动任何战斗逻辑、也不动伤害数值**。
        /// 【判据】与 `ChargePrefix` 完全同款（骑手撞的 + 非坐骑 + 不是敌人 + 单机 + 开关开）⇒ 只命中我们自己那条链。
        /// ⚠️ 敌军的撞击、马↔马、以及任何玩家的正常战斗日志**一律放行**。
        /// </summary>
        private static bool CombatLogPrefix(Agent attackerAgent, Agent victimAgent)
        {
            try
            {
                if (!MountModSettings.FriendlyRiderPushCached)
                    return true;
                if (GameNetwork.IsSessionActive)
                    return true;
                if (attackerAgent == null || victimAgent == null)
                    return true;
                if (attackerAgent.RiderAgent == null)      // 必须是骑手（坐骑）撞的
                    return true;
                if (victimAgent.IsMount)                   // 马↔马不归这里管
                    return true;
                if (attackerAgent.IsEnemyOf(victimAgent))  // 敌人照常播报
                    return true;

                return false;                              // 友军骑撞 ⇒ 不写这条战斗日志
            }
            catch (Exception ex)
            {
                int now = Environment.TickCount;
                if (_lastFailTick == 0 || unchecked(now - _lastFailTick) >= FailIntervalMs)
                {
                    _lastFailTick = now;
                    MountModSubModule.LogError("[" + Tag + "] 屏蔽伤害播报 Prefix 异常（已降频）", ex);
                }
                return true;                               // 出异常 ⇒ 放行（安全侧）
            }
        }

        /// <summary>
        /// ① 解除友军限制 —— `Mission.IsFriendlyFireAllowedForChargeDamage` 的 Prefix。
        ///
        /// 【为什么直接给 true 是安全的】全树 grep：这个方法**只有一个调用点**，
        ///   就是 `ChargeDamageCallback` 首句里那句 `attacker.RiderAgent != null
        ///   &amp;&amp; !attacker.IsEnemyOf(victim) &amp;&amp; !IsFriendlyFireAllowedForChargeDamage()`。
        ///   ⇒ 让它返回 true，改动面 = **仅"骑手撞非敌军"这一条判定**，不碰任何别的地方。
        ///
        /// ⚠️ Harmony 的约定：Prefix 返回 **false = 跳过原方法**，此时方法的返回值由 `__result` 提供。
        ///   所以这里写"`__result = true; return false;`"（而不是 return true —— 那是放行原生）。
        /// ⚠️ 多人不插手：`IsSessionActive` 时一律走原逻辑（这个方法原本就是为联机友军伤害开关存在的）。
        /// </summary>
        private static bool FriendlyFirePrefix(ref bool __result)
        {
            try
            {
                if (!MountModSettings.FriendlyRiderPushCached)
                    return true;                                   // 开关关 ⇒ 放行原生
                if (GameNetwork.IsSessionActive)
                    return true;                                   // 联机不插手（原逻辑决定）

                __result = true;
                return false;                                      // 跳过原生 ⇒ 等价"这个方法返回 true"
            }
            catch (Exception ex)
            {
                int now = Environment.TickCount;
                if (_lastFailTick == 0 || unchecked(now - _lastFailTick) >= FailIntervalMs)
                {
                    _lastFailTick = now;
                    MountModSubModule.LogError("[" + Tag + "] 解除友军限制 Prefix 异常（已降频）", ex);
                }
                return true;                                       // 出异常 ⇒ 放行原生（安全侧）
            }
        }

        /// <summary>
        /// ② `Mission.ChargeDamageCallback` 的 Prefix —— **只开"临时无敌"窗口 + 记量具**，
        ///   ⛔ 不再碰 `blow` / `collisionData`（改了就等于又把原生算好的方向覆盖掉）。
        /// ⚠️ `__state` 由 Harmony 逐调用传递 ⇒ 天然不会串台（详见 `ChargeHold` 注释）。
        /// </summary>
        private static void ChargePrefix(Agent attacker, Agent victim, Blow blow,
            ref AttackCollisionData collisionData, out ChargeHold __state)
        {
            __state = default(ChargeHold);

            try
            {
                if (!MountModSettings.FriendlyRiderPushCached)
                    return;

                if (attacker == null || victim == null)
                    return;

                // 必须是"骑手（坐骑）"撞的 —— 与原生那句判据同款
                if (attacker.RiderAgent == null)
                    return;

                // 目标是坐骑 ⇒ 走「马 ↔ 马」那套（本补丁只管撞人）
                if (victim.IsMount)
                    return;

                // 敌人 ⇒ 原生本来就管（有伤害 + 有击退），不插手
                if (attacker.IsEnemyOf(victim))
                    return;

                // 目标已经死了/在退场 ⇒ 不管
                if (!victim.IsActive())
                    return;

                Agent.MortalityState before = victim.CurrentMortalityState;
                // `Invulnerable` ⇒ 原生首句就会 return（不会做任何撞飞）⇒ 我们也不需要插手
                if (before == Agent.MortalityState.Invulnerable)
                    return;

                // ⭐ 探针（本场首次，永久可见）：把**引擎交给我们的那一份 `blow`** 原样打出来 ——
                //   它就是"撞飞方向"的唯一来源，也是本轮修法的正面判据（旧代码把这里的方向抹成了 (0,0,-1)）。
                if (!_firstLogged)
                {
                    _firstLogged = true;
                    MountModSubModule.LogInfo(string.Format(
                        "[{0}] 原生 blow 探针（本场首次）：马 #{1}（骑手 #{2}，{3:F1} m/s）撞到友方 #{4}"
                        + " ⇒ 引擎给的 blow：Direction=({5:F2}, {6:F2}, {7:F2})、GlobalPosition=({8:F2}, {9:F2}, {10:F2})、"
                        + "BaseMagnitude={11:F2}、InflictedDamage={12}、BoneIndex={13}；碰撞数据：IsHorseCharge={14}、"
                        + "ChargeVelocity={15:F2}、碰撞点=({16:F2}, {17:F2}, {18:F2})"
                        + "（**这些都交给原生，我们一个字不改**）",
                        Tag, attacker.Index,
                        attacker.RiderAgent != null ? attacker.RiderAgent.Index : -1,
                        attacker.GetCurrentVelocity().Length, victim.Index,
                        blow.Direction.x, blow.Direction.y, blow.Direction.z,
                        blow.GlobalPosition.x, blow.GlobalPosition.y, blow.GlobalPosition.z,
                        blow.BaseMagnitude, blow.InflictedDamage, blow.BoneIndex,
                        collisionData.IsHorseCharge ? "是" : "否", collisionData.ChargeVelocity,
                        collisionData.CollisionGlobalPosition.x, collisionData.CollisionGlobalPosition.y,
                        collisionData.CollisionGlobalPosition.z));
                }

                // ⭐⭐ 零伤害：借**原生自己的开关** —— `Agent.HandleBlow`（`Agent.cs:5458`）
                //    见到 `Immortal` 就把"实扣"置 0（但击退/击倒那条链照走）。
                // ⚠️ **顺序要紧**：先把"还原凭据"写进 `__state`、**再**改状态 ——
                //   否则中间任何一句抛异常，Finalizer 拿到的还是默认值 ⇒ **那个兵永久无敌**。
                float healthBefore = victim.Health;
                __state = new ChargeHold
                {
                    Victim = victim,
                    Before = before,
                    HealthBefore = healthBefore
                };
                victim.SetMortalityState(Agent.MortalityState.Immortal);

                // 量具：本场撞了几次 / 马速区间
                float speed = attacker.GetCurrentVelocity().Length;
                _hitCount++;
                if (speed < _minSpeed) _minSpeed = speed;
                if (speed > _maxSpeed) _maxSpeed = speed;
                _sumSpeed += speed;

                // 量具：记一次"撞飞实测"样本（380 ms 后由 Tick 结算"到底动没动"）
                RecordPush(victim);
            }
            catch (Exception ex)
            {
                int now = Environment.TickCount;
                if (_lastFailTick == 0 || unchecked(now - _lastFailTick) >= FailIntervalMs)
                {
                    _lastFailTick = now;
                    MountModSubModule.LogError("[" + Tag + "] Prefix 异常（本场已降频）", ex);
                }
            }
        }

        /// <summary>
        /// ② `Mission.ChargeDamageCallback` 的 Finalizer —— **原样还原**受害者的死亡状态。
        ///
        /// 【为什么必须 Finalizer 而不是 Postfix】Postfix 在**方法体抛异常时不会执行**
        ///   ⇒ 那个兵会**永久无敌**。Finalizer 走的是 `try/finally` ⇒ 一定执行。
        /// ⚠️ 返回 `__exception` = 把原异常**继续往外抛**（我们只负责收拾状态，不吞异常）。
        /// ⚠️ `__state.Victim == null` ⇒ 本次调用我们什么都没做（开关关 / 不是友军骑撞 / 对方本就无敌）⇒ 直接放行。
        /// </summary>
        private static Exception ChargeFinalizer(Exception __exception, ChargeHold __state,
            ref AttackCollisionData collisionData)
        {
            try
            {
                Agent victim = __state.Victim;
                if (victim == null)
                    return __exception;

                bool live = MountModChargeMomentumBehavior.IsSameLiveAgent(victim);
                float healthAfter = live ? victim.Health : 0f;

                if (live)
                    victim.SetMortalityState(__state.Before);      // ⭐ 原样还原（本来就是 Immortal 的也照原样还回去）
                else
                    MountModSubModule.LogWarn("[" + Tag + "] 撞飞后受害者已脱离当前 Mission，跳过死亡状态还原");

                // ⭐ 本场首次：把"原生到底算出了什么"打出来 ——
                //   `InflictedDamage > 0` 才有击退/击倒那条链（`Agent.cs:5451` 是硬门槛）；
                //   血量前后相等 = "零伤害"的直接证据。
                if (!_resultLogged)
                {
                    _resultLogged = true;
                    MountModSubModule.LogInfo(string.Format(
                        "[{0}] 原生链结果（本场首次）：原生算出伤害 {1}（BaseMagnitude {2:F2}）；"
                        + "目标血量 {3:F1} → {4:F1}（**实扣 0 = 零伤害**）；{5}",
                        Tag, collisionData.InflictedDamage, collisionData.BaseMagnitude,
                        __state.HealthBefore, healthAfter,
                        collisionData.InflictedDamage > 0
                            ? "✅ 伤害 > 0 ⇒ 原生击退/击倒判定那条链已执行（方向由原生自己算）"
                            : "⚠️ 伤害 = 0 ⇒ 原生首句就 return，不会有击退（本场请把这条发回给助手）"));
                }
            }
            catch (Exception ex)
            {
                int now = Environment.TickCount;
                if (_lastFailTick == 0 || unchecked(now - _lastFailTick) >= FailIntervalMs)
                {
                    _lastFailTick = now;
                    MountModSubModule.LogError("[" + Tag + "] Finalizer 异常（已降频）", ex);
                }
            }

            return __exception;
        }
    }
}
