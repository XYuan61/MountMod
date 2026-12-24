using System;
using System.Reflection;
using HarmonyLib;
using MountMod.Core;
using TaleWorlds.Library;
using TaleWorlds.MountAndBlade;

namespace MountMod
{
    /// <summary>
    /// 冲锋击退强度：只放大「马撞」的冲击量，**不改伤害**。
    ///
    /// 【原生事实（v1.4 反编译实证，改动前必须复核）】
    ///   · `Blow` 里 `InflictedDamage`（Blow.cs:19）与 `BaseMagnitude`（:23）是**互相独立的字段**；
    ///   · 扣血只读 `InflictedDamage`：`Agent.cs:5457 num = min(b.InflictedDamage, health)` → `:5467 Health = health - num`；
    ///   · `BaseMagnitude` 在托管层**只写不读**：击退判定（MissionCombatMechanicsHelper.cs:48）
    ///     与击倒判定（:77）都不读它 ⇒ 它是专门交给**原生**的量
    ///     （旁证：原生结构 `KillingBlow.RagdollImpulseAmount`（KillingBlow.cs:13），而托管层 `new KillingBlow` 全树 0 命中）；
    ///   · 游戏自己「强制击杀」时都设它的超大值：MissionBoundaryCrossingHandler.cs:124 = 10000f、
    ///     Mission.cs:6172 = 2000f、ItemCatalogController.cs:142 = 1E+09f、MissionShipRam.cs:166 = 200f；
    ///   · 原生体内 `Agent.cs:5428` 会把它裁到 `1000f` ⇒ 我们放大后同样受这个上限约束。
    ///
    /// 【为什么选 Agent.HandleBlow】
    ///   · 它是**所有命中**（马撞 / 近战 / 远程 / 坠落）的唯一汇合口 —— 只被 `Agent.cs:4681 RegisterBlow` 调用；
    ///   · 签名是 **`ref Blow b`** ⇒ Prefix 能直接改（`Agent.RegisterBlow` / `Mission.RegisterBlow` 的
    ///     `Blow` 都是**值传递**，改了不回传，挂那里无效）；
    ///   · **必须用 Prefix**：方法体末尾 `:5488 HandleBlowAux(ref b)` → `:5493 MBAPI.IMBAgent.HandleBlowAux(...)`
    ///     才把 blow 交给原生，Postfix 已经太晚。
    ///
    /// 【为什么能"不改伤害"】放大 `BaseMagnitude` 时，`InflictedDamage` 早已由
    ///   `MissionCombatMechanicsHelper.cs:515 ClampInt(...)` 定死；且 `DamagedPercentage` 也只由它算（`Agent.cs:5429`）。
    ///
    /// ⚠️ 已知连带影响（预期行为，非 bug）：同一帧 `Agent.cs:5486 Die(b, ...)` 也会收到放大后的 `b`
    ///   ⇒ **被撞死时尸体飞散会更夸张**。
    ///
    /// ⚠️ 待实测确认的核心假设：原生是否真的用 `BaseMagnitude` 决定击退位移。
    ///   若实测无效，退路见 `内部方案文档\方案_冲锋击退强度.md` 的「候选 2」（OnRegisterBlow + AddAcceleration）。
    /// </summary>
    internal static class MountModKnockbackPatch
    {
        /// <summary>日志标签（检索用）。</summary>
        internal const string Tag = "击退";

        private const int LogIntervalMs = 1000;
        /// <summary>撞飞：每超出阈值 1 m/s 的竖直增量（待实机调，MCM 倍率再乘一次）。</summary>
        private const float FlightSlope = 0.05f;   // 每 1 m/s 超门槛的竖直增量基准（强度 0.2 时）
        private const int FailIntervalMs = 5000;

        private static MethodInfo _target;
        private static bool _applied;              // 幂等：挂载可能被多次调用（进战斗前 hook）
        private static int _lastLogTick;
        private static int _suppressed;
        private static int _lastFailTick;
        private static int _lastFlightLogTick;

        /// <summary>
        /// 挂载补丁（幂等）。找不到目标只记一行，绝不抛给调用方（铁律：危险补丁单独挂 + try/catch）。
        /// ⚠️ 调用时机：**进入战斗前**（`OnBeforeMissionBehaviorInitialize`），
        ///   不在模块加载期挂 —— 遵守 `内部开发规范` 铁律第 9 条（绝不在模块加载期 patch 引擎热方法）。
        /// </summary>
        internal static void Apply(Harmony harmony)
        {
            try
            {
                if (_applied)
                    return;

                if (harmony == null)
                {
                    MountModSubModule.LogInfo("[失败][击退] Harmony 实例为空，补丁未挂载");
                    return;
                }

                _target = AccessTools.Method(typeof(Agent), "HandleBlow");
                if (_target == null)
                {
                    MountModSubModule.LogInfo("[失败][击退] 找不到 Agent.HandleBlow，补丁未挂载（击退强度功能不可用）");
                    return;
                }

                MethodInfo prefix = typeof(MountModKnockbackPatch).GetMethod(
                    nameof(Prefix), BindingFlags.Static | BindingFlags.NonPublic);
                if (prefix == null)
                {
                    MountModSubModule.LogInfo("[失败][击退] 找不到 Prefix 方法，补丁未挂载");
                    return;
                }

                MethodInfo finalizer = typeof(MountModKnockbackPatch).GetMethod(
                    nameof(Finalizer), BindingFlags.Static | BindingFlags.NonPublic);
                harmony.Patch(_target, prefix: new HarmonyMethod(prefix),
                    finalizer: finalizer != null ? new HarmonyMethod(finalizer) : null);
                _applied = true;
                MountModSubModule.LogInfo("[击退] 已挂载 Agent.HandleBlow Prefix（冲锋击退强度）");
            }
            catch (Exception ex)
            {
                MountModSubModule.LogError("击退补丁挂载失败", ex);
            }
        }

        /// <summary>HandleBlow Finalizer：还原友军段临时设置的 Immortal（异常也执行）。</summary>
        private static Exception Finalizer(Agent __instance, Exception __exception, Agent.MortalityState? __state)
        {
            try
            {
                if (__instance != null && __state.HasValue)
                    __instance.SetMortalityState(__state.Value);
            }
            catch { }
            return __exception;
        }

        /// <summary>按我方 owner 精确卸载（不要整类 Unpatch）。</summary>
        internal static void Remove(Harmony harmony)
        {
            try
            {
                if (harmony != null && _target != null)
                {
                    harmony.Unpatch(_target, HarmonyPatchType.All, MountModSubModule.ModUniqueId);
                    MountModSubModule.LogInfo("[击退] 补丁已卸载");
                }
            }
            catch (Exception ex)
            {
                MountModSubModule.LogError("击退补丁卸载失败", ex);
            }
            finally
            {
                _target = null;
                _applied = false;
            }
        }

        // ── 玩家判定────────────────────────────────────────

        /// <summary>
        /// 该 agent 是否属于**玩家一方**。
        /// 原生 API 已核：`Agent.IsPlayerControlled`（`Agent.cs:624`）、`Agent.IsMount`（`:642`）、
        /// `Agent.RiderAgent`（`:718`）、`Mission.FindAgentWithIndex`（`Mission.cs:5184`）。
        /// ⚠️ 马不是玩家直接控制的 agent ⇒ 必须沿 `RiderAgent` 上溯一层，否则玩家的马会被当成 AI。
        /// </summary>
        private static bool IsPlayerSide(Agent agent)
        {
            if (agent == null)
                return false;

            if (agent.IsPlayerControlled)
                return true;

            // 坐骑：看骑手是不是玩家
            if (agent.IsMount)
            {
                Agent rider = agent.RiderAgent;
                if (rider != null && rider.IsPlayerControlled)
                    return true;
            }

            return false;
        }

        /// <summary>按 agent index 取 agent 再做玩家判定（取不到时保守返回 false = 按 AI 处理）。</summary>
        private static bool IsPlayerSideById(int agentId)
        {
            if (agentId < 0)
                return false;

            Mission mission = Mission.Current;
            if (mission == null)
                return false;

            return IsPlayerSide(mission.FindAgentWithIndex(agentId));
        }

        /// <summary>按 agent index 取 agent（取不到返回 null）。</summary>
        private static Agent LookupAgentById(int agentId)
        {
            if (agentId < 0)
                return null;
            Mission mission = Mission.Current;
            if (mission == null)
                return null;
            try
            {
                return mission.FindAgentWithIndex(agentId);
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// 热路径：每次命中都会经过。因此只做最廉价的判断，倍率 = 1（默认）时完全不介入。
        /// Prefix 一律 try-catch 兜底 —— 出异常时放行原生（void 返回 ⇒ catch 后自然放行）。
        ///
        /// 【玩家排除（2026-09-19 维护者需求）】本 mod 的改动**不作用于玩家单位**：
        ///   · 玩家撞人 ⇒ 不放大击退、**不加冲锋惯性**（惯性沿马当前速度方向逐帧加推力，
        ///     玩家骑马按空格跳跃时速度方向突变 ⇒ 推力方向错乱 ⇒ **马被推飞 / 失控**，
        ///     这是玩家侧的实际 bug，必须排除）；
        ///   · AI 撞玩家 ⇒ 同样不放大击退（玩家不被撞飞），但**惯性照常给 AI 的马加**
        ///     （受益方是 AI 骑兵，符合本 mod 的目的）；
        ///   · AI 撞 AI ⇒ 全功能照常。
        /// </summary>
        private static void Prefix(Agent __instance, ref Blow b, in AttackCollisionData collisionData, out Agent.MortalityState? __state)
        {
            __state = null;
            try
            {
                // 【总开关】关闭时热路径直接放行（双保险：挂载本身已被门控）
                if (!MountModSettings.EnableFeaturesCached)
                    return;

                // 只对「马撞」生效（IsHorseCharge => ChargeVelocity > 0f，AttackCollisionData.cs:102，由原生填入）
                if (!collisionData.IsHorseCharge)
                    return;

                // 攻击者（马撞时就是马）是不是玩家一方
                bool attackerIsPlayer = IsPlayerSideById(b.OwnerId);

                // 【冲锋惯性】只给 AI 的马加推力；玩家骑马一律不加（跳跃时马被推飞的根因）。
                // 与击退倍率**无关**的功能，倍率为 1 时也要记录（它自己有独立开关）。
                // b.OwnerId = 攻击者（马撞时就是马）的 agent index
                if (!attackerIsPlayer)
                    MountModChargeMomentumBehavior.NotifyHorseCharge(b.OwnerId);

                // ── ⭐⭐ 2026-10-15 新增：**友军骑撞 ⇒ 冲击量设"下限"** ──────────────────
                //
                // 【维护者 2026-10-15 反馈】「最后一场有些友军不吃我的碰撞」。
                // 【日志证据（pid 408，2026-10-15）】把这一发换成原生链之后，**原生算出来的冲击量极小**：
                //   探针三次实测 `BaseMagnitude = 0.00 / 0.97 / 1.78`（旧的自建 blow 是常量 200），
                //   而同一场的汇总行写着「**撞飞实测：几乎没动的 238 次**」（961 次撞击里 25%）。
                //   ⭐ 原因：原生 `baseMagnitude = (v_perp·d)² × d × MountChargeDamage`
                //     ⇒ **卡在友军堆里时马速只有 2~3 m/s ⇒ 平方后几乎归零**（`×0` 的倍率永远是 0）。
                // 【为什么不能只靠倍率】`MountModSettings.KnockbackMultiplier`（默认 5）是**乘法**，
                //   0.00 × 5 还是 0 ⇒ 必须给一个**下限**，不是再乘一次。
                // ⭐ 取值 = **200**：就是旧版被维护者验收过的那个常量（实测位移 0.81~0.92 米，"把人挤开"的量）。
                //   ⚠️ 只对**骑手撞非坐骑的友军**生效（马↔马不归这里）；敌军的撞击**一个字节都不改**。
                //   ⚠️ 玩家自己的马撞自己人**也算**（维护者的反馈就是他本人骑过去的）⇒ 这一段必须排在
                //      `attackerIsPlayer` 的排除之前。
                Agent attackerAgent = LookupAgentById(b.OwnerId);
                Agent victimAgent = __instance;
                if (attackerAgent != null && victimAgent != null
                    && !victimAgent.IsMount && !attackerAgent.IsEnemyOf(victimAgent))
                {
                    // 原因：友军原生 InflictedDamage 恒 0，而 Agent.HandleBlow
                    //   首句 if (b.InflictedDamage <= 0) return; 会直接跳过击退/击倒
                    //   => 只设 BaseMagnitude 下限不会产生任何水平撞击（12-09 日志实证：
                    //   原生 blow InflictedDamage=0 ⇒ 水平没了）。
                    //   给最小 1 让原生走击退链；实扣由 ChargePrefix 的 Immortal 归 0，
                    //   播报由 CombatLogPrefix 屏蔽 ⇒ 仍是「零伤害」。
                    if (b.InflictedDamage <= 0)
                    {
                        // 原生友军伤害恒 0 ⇒ HandleBlow 首句 return；给 1 让击退链跑，
                        // 同时把受害者临时标 Immortal（HandleBlow 内实扣归 0），Finalizer 还原。
                        // ⚠️ ChargeDamageCallback 的 Immortal 窗口在 HandleBlow 之前已还原，
                        //    所以这里必须自己再开一次，否则会实扣 1 点血。
                        try
                        {
                            __state = __instance.CurrentMortalityState;
                            __instance.SetMortalityState(Agent.MortalityState.Immortal);
                        }
                        catch { __state = null; }
                        b.InflictedDamage = 1;
                    }
                    if (b.BaseMagnitude < MountModRiderChargeFriendlyPatch.FriendlyChargeMinMagnitude)
                    {
                        float beforeFriendly = b.BaseMagnitude;
                        b.BaseMagnitude = MountModRiderChargeFriendlyPatch.FriendlyChargeMinMagnitude;
                        if (MountModDebug.MasterEnabled)
                        {
                            int nowF = Environment.TickCount;
                            if (_lastLogTick == 0 || unchecked(nowF - _lastLogTick) >= LogIntervalMs)
                            {
                                _lastLogTick = nowF;
                                MountModDebug.Log(Tag, string.Format(
                                    "友军骑撞冲击量下限：{0:F2} → {1:F0}（原生量太小、撞了人不动；马 #{2} 撞 友方 #{3}）",
                                    beforeFriendly, b.BaseMagnitude, b.OwnerId, victimAgent.Index));
                            }
                        }
                    }
                    return;   // 友军那条到此为止（不走下面的"倍率 + 玩家排除"逻辑）
                }

                float scale = MountModSettings.KnockbackMultiplier;
                if (scale <= 1f)
                    return;

                // ⭐⭐ 2026-10-17（维护者：「**目前的友军撞击我很满意**，只是出现了几次直接撞到百米开外」）：
                //   ⇒ **只排除「马撞马」这一支**；同队 / 友军撞人**保持原样不动**（维护者已验收满意）。
                //   理由：`MountModChargeMomentumBehavior.cs:1646` 建马撞马的 blow 时已经写了
                //   `BaseMagnitude = damage * 10f`，这里再 ×5 ⇒ **50 倍 damage**，会顶到原生上限
                //   （`Agent.cs:5428` 裁到 1000f）⇒ 表现就是"整匹/整人被弹到很远"。
                //   ⚠️ 友军撞**人**走的是上面的"下限 200 + return"，**根本不经过这里** ⇒ 不受影响。
                if (victimAgent != null && (victimAgent.IsMount || victimAgent.MountAgent != null))
                    return;   // 坐骑与骑手都不吃我们的倍率/撞飞（骑手被掀下马 = 骑兵摔落）

                // 【玩家】维护者要求「敌人也能把我和我的士兵撞飞」：
                //   受害者侧的玩家排除已删除——玩家步行被敌军撞时同样走倍率 + 撞飞。
                //   ⚠️ 玩家**骑马**被撞仍由上面的 victimAgent.IsMount 排除（马↔马走
                //   MountModChargeMomentumBehavior 那套，避免两套系统重复施力）。

                // 撞飞：所有 IsHorseCharge 撞击按速度线性加竖直（不分类别，玩家/AI 一视同仁）。
                if (MountModSettings.FlightEnabled && collisionData.ChargeVelocity > 2.0f)
                {
                    float lift = FlightSlope * (MountModSettings.FlightStrengthCached / 0.2f) * (collisionData.ChargeVelocity - 2.0f);
                    if (lift > 0f)
                    {
                        // 站着的人吃不到加速度 ⇒ 强制击倒；原生已判倒地的给全系数，否则减半。
                        bool knocked = b.BlowFlag.HasAnyFlag(BlowFlags.KnockDown);
                        if (!knocked)
                        {
                            b.BlowFlag |= BlowFlags.KnockDown;
                            lift *= 0.5f;
                        }
                        // 水平方向 = 马→人的水平投影（撞击方向）；没有就退到 +X
                        Vec3 pv = (attackerAgent != null) ? (victimAgent.Position - attackerAgent.Position) : new Vec3(0f, 0f, 0f);
                        Vec3 flat = new Vec3(pv.x, pv.y, 0f);
                        flat = (flat.LengthSquared > 1e-6f) ? flat.NormalizedCopy() : new Vec3(1f, 0f, 0f);
                        MountModChargeMomentumBehavior.NotifyFlight(victimAgent.Index, lift, flat, 300);
                        if (MountModDebug.MasterEnabled)
                        {
                            // 诊断：确认「敌军撞玩家方」是否真的走进了撞飞段。
                            // 玩家方受害者不受节流（本来就不多），敌方照旧 1 秒一条。
                            bool victimIsPlayerTeam = false;
                            try
                            {
                                Mission m = Mission.Current;
                                victimIsPlayerTeam = m != null && victimAgent != null
                                    && victimAgent.Team != null && victimAgent.Team == m.PlayerTeam;
                            }
                            catch { }
                            int nowF = Environment.TickCount;
                            if (victimIsPlayerTeam || _lastFlightLogTick == 0 || unchecked(nowF - _lastFlightLogTick) >= LogIntervalMs)
                            {
                                _lastFlightLogTick = nowF;
                                MountModDebug.Log("撞飞", string.Format(
                                    "撞飞：相对速度 {0:F1} m/s（门槛 2.0）⇒ 竖直增量 {1:F3}，#{2} → #{3}｜玩家方受害者={4}",
                                    collisionData.ChargeVelocity, lift, b.OwnerId, victimAgent.Index, victimIsPlayerTeam));
                            }
                        }
                    }
                }

                float before = b.BaseMagnitude;
                b.BaseMagnitude = before * scale;

                // 日志：门控判定在拼串之前，且节流（真实毫秒，不能用 tick 的 dt）
                if (!MountModDebug.MasterEnabled)
                    return;

                int now = Environment.TickCount;
                if (_lastLogTick != 0 && unchecked(now - _lastLogTick) < LogIntervalMs)
                {
                    _suppressed++;
                    return;
                }

                string extra = _suppressed > 0 ? string.Format("（另省略 {0} 条）", _suppressed) : string.Empty;
                _suppressed = 0;
                _lastLogTick = now;
                MountModDebug.Log(Tag, string.Format(
                    "马撞冲击量 {0:F2} → {1:F2}（×{2:F2}；原生上限 1000）{3}",
                    before, b.BaseMagnitude, scale, extra));
            }
            catch (Exception ex)
            {
                // 失败路径绝不静默；热路径 ⇒ 节流后报
                int now = Environment.TickCount;
                if (_lastFailTick != 0 && unchecked(now - _lastFailTick) < FailIntervalMs)
                    return;
                _lastFailTick = now;
                MountModDebug.LogFailure(Tag, "Prefix 异常: " + ex.Message + "（同类异常 5 秒内只报一次）");
            }
        }
    }
}
