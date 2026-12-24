using System;
using System.Collections.Generic;
using MountMod.Core;
using TaleWorlds.Core;
using TaleWorlds.Library;
using TaleWorlds.MountAndBlade;
// 别名而非 using：避免与 TaleWorlds.MountAndBlade / TaleWorlds.Core 的同名类型撞车（零风险）
using EngineCapsule = TaleWorlds.Engine.CapsuleData;
using EngineScene = TaleWorlds.Engine.Scene;   // 碰撞箱视图要用（画在地形上）

namespace MountMod
{
 /// <summary>
 /// 「冲锋惯性」+「撞击速度探针」。
 ///
 /// 【冲锋惯性】马撞到人之后，原生会给马一个反作用减速，骑兵常常「撞完就停在敌阵里，
 /// 还挡住后面骑兵的冲锋路线」。本功能在撞击后的极短时间内给马补一个**前向加速度**，把它推出敌阵。
 ///
 /// 【为什么必须"外挂推力"】
 /// · 托管层**没有**任何「撞后改速度」的代码：唯一的冲锋碰撞入口 `Mission.ChargeDamageCallback`
 /// （`Mission.cs:6082`）只算伤害 + 设 `BlowFlags`，**完全不碰马的速度**（已亲验）；
 /// · `IMBAgent` 的速度成员**全是 getter**，`Agent.ApplyForceOnRagdoll` 只作用于尸体；
 /// · ⇒ `Agent.AddAcceleration(in Vec3)`（`Agent.cs:1896`）是托管层**唯一**能给活马/活人加力的 API
 /// （原生自己也用它：`Mission.cs:3712` 溺水 AI `new Vec3(0,0,-20)`）。
 ///
 /// 【它是"加速度"而不是"冲量"】⇒ 必须**每帧持续施加**才有累积效果，
 /// 所以本行为在 `OnMissionTick` 里逐帧调用，持续 `BoostDurationMs` 毫秒。
 /// 累积速度增量 ≈ 推力 × 持续时间（例：推力 20、持续 0.3 秒 ⇒ 约 +6 m/s）。
 ///
 /// ⚠️ 已知风险（这是外挂推力，不是原生击退）：幅度过大可能把马推出导航网格，
 /// 或看起来像「在滑」而不是「在冲」。默认值沿革：0（原版/框架期）→ 40（维护者首轮实测档）
 /// → **10（ 维护者指定）**；仍可在 MCM 里随时调。
 /// ⚠️ 生效范围：默认**只对 AI 的马**（ 玩家排除 —— 玩家骑马跳跃时被推方向错乱会失控）；
 /// ⭐：MCM 新增「对玩家坐骑生效」开关（默认**关**）⇒ 打开后玩家的马也吃推力。
 ///
 /// 【撞击速度探针】（独立开关，默认关）记录每匹马的
 /// 「撞前（≤0.2 秒前的缓存）→ 撞瞬间 → 撞后 0.3 秒 → 撞后 1 秒」实速，
 /// 用来量化**原版撞击到底削掉多少速度**、以及「冲锋惯性」补回了多少。
 /// 之所以需要它：骑兵速度日志是 1 秒采样一次的全局平均，实测 28 次撞击的前后 1.5 秒
 /// 平均变化只有 -0.16 m/s ⇒ 精度不足以看到撞击瞬间的削减。
 ///
 /// 【触发链】击退补丁（`MountModKnockbackPatch`）在马撞时调用 `NotifyHorseCharge(马 index)`。
 /// </summary>
    internal sealed class MountModChargeMomentumBehavior : MissionBehavior
    {
        internal const string Tag = "冲锋惯性";
        internal const string ProbeTag = "撞击探针";
 /// <summary>马↔马 相关日志的标签（ 拆出，方便在日志里单独检索）。</summary>
        internal const string HorseTag = "马匹互撞";

 /// <summary>撞击后的推力持续窗口（毫秒）。</summary>
        private const int BoostDurationMs = 300;

 /// <summary>撞前速度缓存的刷新间隔（秒）。</summary>
        private const float SpeedCacheIntervalSec = 0.2f;

        private const int ProbeMidMs = 300;
        private const int ProbeEndMs = 1000;
        private const int MaxProbes = 16;

        private struct Boost
        {
            public int HorseIndex;
            public int ExpireTick;
 /// <summary>⭐：这一条补冲自己的推力（&lt;= 0 = 用全局「冲锋惯性」值）。
 /// ⚠️ 加它的原因：以前所有补冲共用全局值 ⇒「马匹互撞惯性」那个滑块调多少都没用。</summary>
            public float Force;
 /// <summary>⭐（第二轮）：这一条补冲的**世界方向**（已归一化、z 恒 0）。
 /// `Vec3.Zero` = 没指定 ⇒ 走老的「沿马自己当前运动方向」。
 /// 马↔马 那条**必须带方向**：沿"各自前进方向"推，会让对冲的两匹马力方向互指 ⇒ 互相顶住 ⇒
 /// 视觉效果是"撞了没反应"（这正是维护者 反馈的"对冲不生效"之一）。</summary>
            public Vec3 Dir;
        }

 /// <summary>一次撞击的采样记录（class ⇒ 可在列表中直接改字段）。</summary>
        private sealed class Probe
        {
            public int HorseIndex;
            public float BeforeSpeed;      // 撞前（速度缓存，≤0.2 秒前）
            public float ChargeSpeed;      // 撞瞬间
            public float MidSpeed = -1f;   // 撞后 0.3 秒
            public float EndSpeed = -1f;   // 撞后 1 秒
            public int StartTick;
        }

        private static readonly List<Boost> _boosts = new List<Boost>(32);
        private static readonly List<Probe> _probes = new List<Probe>(8);
        private static readonly Dictionary<int, float> _speedCache = new Dictionary<int, float>(64);

        private static float _cacheTimer;
        private static int _lastPushLogTick;
        private static int _suppressedPushLog;
        private static int _lastFailTick;
 /// <summary>本场战斗是否已经打过「伤害已生效」的正面日志（每次进战斗重置）。</summary>
        private static bool _damageFirstLogged;
 /// <summary>本场战斗是否已经打过「惯性已生效」的正面日志（同上；同族证据，别只给伤害留）。</summary>
        private static bool _inertiaFirstLogged;
 /// <summary>「擦肩诊断」上一次打日志的 tick（1 秒节流；0 = 本场还没打过）。</summary>
        private static int _lastNearMissTick;

        public override MissionBehaviorType BehaviorType { get { return MissionBehaviorType.Other; } }

 /// <summary>
 /// 【热路径：每次马撞】由击退补丁调用。与「击退强度倍率」无关 —— 倍率为 1 时也要记录。
 /// 两个开关（冲锋惯性 / 撞击探针）都关时立刻返回，零开销。
 /// </summary>
        internal static void NotifyHorseCharge(int horseIndex)
        {
            try
            {
                if (horseIndex < 0)
                    return;

                bool momentumOn = MountModSettings.ChargeMomentumOn;
                bool probeOn = MountModSettings.ChargeProbeOnCached;
                if (!momentumOn && !probeOn)
                    return;

                int now = Environment.TickCount;

 // 【玩家排除】只给 AI 的马加推力。
 // 原因：推力沿「马当前速度方向」逐帧施加；玩家骑马按空格跳跃/撞兵时速度方向会突变，
 // 只清 Z 不够——水平分量仍会推飞玩家马（实机日志马 #50 被 6.0 推力反复推过）。
 // 现在 NotifyHorseCharge / NotifyHorseBlocked / ApplyBoosts 三处都跳过玩家马。
 // ⚠️ 探针（纯日志）不排除玩家，保留观测能力。
                if (momentumOn && !IsPlayerHorse(horseIndex))
                    AddBoost(horseIndex, now);

                if (probeOn)
                    StartProbe(horseIndex, now);
            }
            catch (Exception ex)
            {
                LogThrottledFail("记录撞击异常: " + ex.Message);
            }
        }

 // ⛔⛔ 第二十二版：这里原本有**两条"自己写撞飞"的路，已整条删除**
 // （维护者 定案：「这个逻辑不需要我们自己写，我们只需要在原生的基础上
 // 解除友军限制和让伤害为 0 就行」）——
 // ① `NotifyFriendlyAgentPush` / `NotifyFriendlyAgentPushDeltaV`（给友军"加加速度"）：
 // 实测只生效 **1%~8%**（pid 13064：Δv 标称 20 m/s ⇒ 实际位移 0.02~0.25 米）⇒ 第二十版已删；
 // ② `PushFootAwayFromHorse` + `_footPushAt` + `FootPushCooldownMs`（**自建接触就撞飞**）：
 // 它由 `DetectHorseVsFriendlyInfantry` 每帧调用，但那条路**没有任何原生碰撞数据**
 // ⇒ 方向只能我们自己编 —— 旧版编成 `blow.Direction = (0, 0, -1)`（竖直向下）
 // ⇒ 被撞的人**朝自己的身后倒**（维护者本轮报的现象）。
 // ✅ 现在"撞飞"整条交给原生：解除 `IsFriendlyFireAllowedForChargeDamage` ＋ 回调期间
 // 把受害者临时标 `Immortal`（实扣 0）⇒ 方向 / 力度 / 跌倒表现**全由原生自己算**
 // （详见 `MountModRiderChargeFriendlyPatch` 的类注释）。
 // ⚠️ 代价（不静默、已记档）：慢速顶住（马被自己人钉住）时**不再把人推开** ——
 // 原生那条链要求 `IsHorseCharge` 且伤害 > 0 才走击退 ⇒ 慢速场景本来就不该由我们代劳。
 // ⚠️ `DetectHorseVsFriendlyInfantry` **保留**：它另一半职责（顶住 ⇒ 虚化 / 开忽略窗口 /
 // 重发解卡推力）与"撞飞"无关，仍然需要在跑。

 /// <summary>每对上次"忽略窗口内重发解卡推力"的时刻（毫秒）。</summary>
        private static readonly Dictionary<long, int> _unstickRepeatAt = new Dictionary<long, int>(64);

 /// <summary>⭐ "顶住"忽略窗口内**照旧重发解卡推力**（只跳过重复判定与扣血）—— 见 `UnstickRepeatMs`。</summary>
        private static void PushUnstickIfDue(long key, int lo, int hi, bool horseVsFoot, int now)
        {
            try
            {
 // ⚠️ 只做"马↔步兵"那条：马↔马有动量守恒 + 接触分离那一套，不要插进去搅乱
                if (!horseVsFoot)
                    return;

 // ⭐ 第二十一版：受「**减少友军卡住**」门控（它原来的动作"压低友军胶囊"已证伪停用）
                if (!MountModSettings.GhostWhenStuckCached)
                    return;

                int last;
                if (_unstickRepeatAt.TryGetValue(key, out last)
                    && unchecked(now - last) < UnstickRepeatMs)
                    return;
                _unstickRepeatAt[key] = now;

                int horseIdx = HorseIndexOf(lo, hi);
                if (horseIdx >= 0)
                    NotifyHorseBlocked(horseIdx);
            }
            catch (Exception ex)
            {
                LogThrottledFail("忽略窗口解卡推力异常: " + ex.Message);
            }
        }

 /// <summary>
 /// 该 agent index 是否对应「玩家的马」。
 /// 原生 API 已核：`Agent.IsPlayerControlled`（`Agent.cs:624`）、`Agent.IsMount`（`:642`）、
 /// `Agent.RiderAgent`（`:718`）、`Mission.FindAgentWithIndex`（`Mission.cs:5184`）。
 /// ⚠️ 马本身不受玩家直接控制 ⇒ 必须沿 `RiderAgent` 上溯一层。
 /// 取不到 agent 时保守返回 true（**不推**）—— 宁可少推一次，也不冒把玩家的马推飞的风险。
 /// </summary>
 /// 验证包装器仍对应当前 Mission 的同一个 agent。
 /// 不调用 Agent.IsActive：Agent.Clear 后 IsActive 自身可能解引用已清空的 native state 指针。
 /// </summary>
        internal static bool IsSameLiveAgent(Agent agent)
        {
            if (agent == null)
                return false;

            Mission mission = Mission.Current;
            if (mission == null)
                return false;

            try
            {
                Agent current = mission.FindAgentWithIndex(agent.Index);
                return object.ReferenceEquals(current, agent);
            }
            catch
            {
                return false;
            }
        }

        private static bool IsPlayerHorse(int horseIndex)
        {
            if (horseIndex < 0)
                return true;

            Mission mission = Mission.Current;
            if (mission == null)
                return true;

            Agent mount = mission.FindAgentWithIndex(horseIndex);
            if (mount == null)
                return true;

            if (mount.IsPlayerControlled)
                return true;

            if (mount.IsMount)
            {
                Agent rider = mount.RiderAgent;
                if (rider != null && rider.IsPlayerControlled)
                    return true;
            }

            return false;
        }

 /// <param name="force">
 /// 这一条补冲自己的推力；**≤ 0 = 用全局「冲锋惯性」值**（默认，保持原有行为不变）。
 /// ⭐：马↔马那条会传自己的力度（`HorseVsHorseBoostCached`）。
 /// </param>
 /// <summary>⭐ 第十五版（方案 B）**解卡推力**（加速度，m/s²）：
 /// 卡住时朝**马自己的运动方向**推它一把，把它从步兵堆里挤出去。
 /// ⚠️ 为什么不用"压友军胶囊"：`胶囊样本对比` 已证伪 —— 把 humanoid 胶囊参数压到 0.00，
 /// `Agent.CollisionCapsule` 前后**一模一样**（0.37 / 0.75）⇒ 那条路不通。
 /// ⚠️ 沿"马自己运动方向"推 = `AddBoost(..., Vec3.Zero)` 的原有语义（无需自己算方向）。
 /// </summary>
        private const float UnstickAccel = 6.0f;

 /// <summary>⭐ 第十八版：**"顶住"忽略窗口内的解卡推力重发间隔**（毫秒）。
 ///
 /// 【为什么需要】旧版判定到"顶住"就 `return true`（不推、不扣、不判）—— 那是第十二版
 /// 「让它们互相穿过去」的初衷。可 pid 8936 实证：马 #91 / #95 各自被 **4 个步兵**死死钉住
 /// （双方窗口位移 **0.00 米 / 500 ms**），`顶住（再次）` 刷了 **67 行** ——
 /// ⇒ 实战场面变成「**判定成功 → 撒手 3 秒 → 再判定 → 再撒手**」，**永远在撒手**，
 /// 推力从来没机会持续作用在被钉死的马上。
 /// ⚠️ 节流是**必须**的：`AddBoost` 是"续期"语义，每帧都调 = 那条推力**连续 3 秒不断**
 /// ⇒ Δv 会累积到 6.0 × 3 = **18 m/s**（弹射）。按 500 ms 重发 ⇒ 每次仍是 Δv 1.8 m/s。</summary>
        private const int UnstickRepeatMs = 500;

 // ⛔ 第二十二版：`FootPushCooldownMs`（"自建接触推开"的每对冷却）**已随该功能删除**
 // —— 那条路整条摘掉，撞飞改由原生负责（见文件上方那段说明）。

 /// <summary>本场累计施加解卡推力的次数（量具）—— 第十八版起对日志可见。</summary>
        internal static int UnstickCount { get { return _unstickCount; } }

 /// <summary>⭐ 方案 B 入口：被卡住的马 ⇒ 加一条解卡推力（走 `_boosts` 队列，由 `ApplyBoosts` 每帧施加）。
 /// 触发频率本来就受"顶住忽略窗口（3 秒）"与"压低冷却（5 秒）"限制 ⇒ 不会累积成"弹射"。</summary>
        internal static void NotifyHorseBlocked(int horseIndex)
        {
            try
            {
                if (horseIndex < 0)
                    return;

                // 玩家坐骑不吃解卡推力：实机日志里玩家马 #50 被 6.0 推力反复推过；
                // 水平分量同样会造成跳跃/撞兵时被弹开。
                if (IsPlayerHorse(horseIndex))
                    return;

                AddBoost(horseIndex, Environment.TickCount, UnstickAccel);   // Vec3.Zero ⇒ 沿马自己的运动方向
                _unstickCount++;

 // ⭐ 正面证据（必打，不受调试开关控制）：本场第一次真的推了就打一行 ——
 // 否则"没执行"与"执行了但没效果"在日志里完全同形。
                if (!_unstickFirstLogged)
                {
                    _unstickFirstLogged = true;
                    MountModSubModule.LogInfo(string.Format(
                        "[{0}] 【解卡推力】已施加（本场首次）：马 #{1} 获得 {2:F1} 的加速度（沿它自己的运动方向、持续 {3} ms）"
                        + " ⇒ 目的是把它从步兵堆里挤出去（**不依赖任何碰撞参数**）",
                        HorseTag, horseIndex, UnstickAccel, BoostDurationMs));
                }
            }
            catch (Exception ex)
            {
                LogThrottledFail("解卡推力异常: " + ex.Message);
            }
        }

 /// <summary>本场是否已打过「解卡推力」的正面日志。</summary>
        private static bool _unstickFirstLogged;

 /// <summary>本场累计施加解卡推力的次数（量具）。</summary>
        private static int _unstickCount;

 /// <summary>取这一对里"马"的那一个 index（马本身 / 或骑手对应的坐骑）；都不是 ⇒ -1。</summary>
        private static int HorseIndexOf(int a, int b)
        {
            try
            {
                Mission mission = Mission.Current;
                if (mission == null)
                    return -1;

                for (int k = 0; k < 2; k++)
                {
                    Agent ag = mission.FindAgentWithIndex((k == 0) ? a : b);
                    if (!IsSameLiveAgent(ag))
                        continue;
                    if (ag.IsMount)
                        return ag.Index;
                    Agent m = ag.MountAgent;
                    if (m != null)
                        return m.Index;               // 传进来的是骑手 ⇒ 用他的坐骑
                }
            }
            catch
            {
            }
            return -1;
        }

        private static void AddBoost(int horseIndex, int now, float force = -1f)
        {
            AddBoost(horseIndex, now, force, Vec3.Zero);
        }

 /// <param name="dir">
 /// 世界方向（已归一化、z 恒 0）；`Vec3.Zero` = 沿马自己的运动方向（马撞人那条链的原有行为）。
 /// </param>
        private static void AddBoost(int horseIndex, int now, float force, Vec3 dir)
        {
            for (int i = 0; i < _boosts.Count; i++)
            {
                if (_boosts[i].HorseIndex == horseIndex)
                {
                    Boost refreshed = _boosts[i];
                    refreshed.ExpireTick = now + BoostDurationMs;
                    if (force > 0f) refreshed.Force = force;
                    if (dir.LengthSquared > 1e-6f) refreshed.Dir = dir;
                    _boosts[i] = refreshed;
                    return;
                }
            }
            _boosts.Add(new Boost { HorseIndex = horseIndex, ExpireTick = now + BoostDurationMs, Force = force, Dir = dir });
        }

        private static void StartProbe(int horseIndex, int now)
        {
            Mission mission = Mission.Current;
            if (mission == null)
                return;

            Agent mount = mission.FindAgentWithIndex(horseIndex);
            if (!IsSameLiveAgent(mount))
                return;

            float chargeSpeed = mount.GetCurrentVelocity().Length;

 // 同一次冲锋的连续撞击：合并到已有记录，只保留更低的那个撞瞬间速度
            for (int i = 0; i < _probes.Count; i++)
            {
                Probe existing = _probes[i];
                if (existing.HorseIndex == horseIndex && unchecked(now - existing.StartTick) < ProbeEndMs)
                {
                    if (chargeSpeed < existing.ChargeSpeed)
                        existing.ChargeSpeed = chargeSpeed;
                    return;
                }
            }

            float before;
            if (!_speedCache.TryGetValue(horseIndex, out before))
                before = -1f;

            if (_probes.Count >= MaxProbes)
                _probes.RemoveAt(0);

            _probes.Add(new Probe
            {
                HorseIndex = horseIndex,
                BeforeSpeed = before,
                ChargeSpeed = chargeSpeed,
                StartTick = now
            });
        }

        public override void OnBehaviorInitialize()
        {
            base.OnBehaviorInitialize();
 // 新任务：清掉上一场残留的 agent 索引与缓存
            _boosts.Clear();
            _probes.Clear();
            _speedCache.Clear();
 // ⭐ 顺手修：冷却表以前**没清** —— agent index 跨战斗会复用，
 // 上一场残留的 key 会让新战斗里同一个 index 对在 700ms 内被判为「刚撞过」⇒ 静默漏判。
            _horsePairCooldown.Clear();
 // ⭐：帧内缓存同样跨战斗失效
            _horseFrame.Clear();
            _footFrame.Clear();
            _capsuleCache.Clear();
            _blockedCache.Clear();   // ⭐ 2026-10-17 性能：`IsHorseBlocked` 的帧内缓存也要跨战斗清
            _capsuleProbeLogged = false;
            _damageFirstLogged = false;
            _inertiaFirstLogged = false;
            _lastNearMissTick = 0;
            _dvBudget.Clear();
 // ⭐：「顶住忽略」的两张表也要跨战斗清
 // （agent index 会跨战斗复用 —— 上一场残留的 key 会让新战斗里同一对 index 被误判成"顶住"，本项目吃过这个亏）
            _pinStart.Clear();
            _pinnedUntil.Clear();
 // ⚠️ 位移探针同样按 agent index 存 ⇒ 一起清（否则新战斗里 index 复用会带着旧位移进来）
            _stuckWindow.Clear();
            _stuckMove.Clear();
            _stuckMoveAt.Clear();
            _lastPinCandidateTick = 0;
 // ⚠️ 压低窗口也要跨战斗重置（静态字段）：否则上一场残留的到期时刻会让下一场开场就"恢复"一次。
            _capsuleLowUntil = 0;
 // ⭐：「友军骑撞」那一侧的"本场首次"与汇总量具也是静态字段 ⇒ 一起重置
 // （否则"本场首次"只在**进程**里报一次、汇总会把上一场的数滚进来）。
            MountModRiderChargeFriendlyPatch.ResetForMission();
 // ⭐ 第十八版：这条"重发解卡推力"时刻表也要跨战斗清（agent index 会复用）
 // ⚠️ 第二十二版：原同批的 `_footPushAt`（自建接触推开）已随功能删除。
            _unstickRepeatAt.Clear(); _friendlyLowPushAt.Clear(); _friendlyLowPushCount = 0; _friendlyLowPushFirstLogged = false;   // ⭐ 2026-10-17 友军低速撞开
            _cacheTimer = 0f;
 // ⭐ 性能量具：跨战斗清零（否则上一场的计数会滚进下一场的第一个 5 秒汇总）
            _perfHorsePairs = 0; _perfHorseContacts = 0;
            _perfFootPairs = 0; _perfFootCandidates = 0;
            _perfFrames = 0; _perfMs = 0; _perfNextTick = 0; _lastHorseDetectDebugTick = 0;
        }

        public override void OnMissionTick(float dt)
        {
            try
            {
                bool momentumOn = MountModSettings.ChargeMomentumOn;
                bool probeOn = MountModSettings.ChargeProbeOnCached;
 // ⭐：马↔马 是**两个独立开关**（惯性 / 伤害），任一个开着都要跑检测
                bool horseVsHorseOn = MountModSettings.HorseVsHorseOn || MountModSettings.HorseVsHorseDamageOn;
 // ⭐：**友军被骑撞推开**也走同一套 `Boost` 队列
 // ⇒ 必须一起进门控 —— 否则「冲锋惯性 = 关」时整个 tick 提前 return
 // 并把队列清空 ⇒ **新功能直接是死的**（"同一概念 = 多处判据"的典型）。
                bool friendlyPushOn = MountModSettings.FriendlyRiderPushCached;
 // ⭐：**碰撞箱视图**（MCM 开发者选项）也要跑检测，否则画不出"判定连线"
                bool collisionView = MountModSettings.CollisionViewCached;
 // ⭐ 第十二版：**卡住时把碰撞箱压到最低**（让它们穿过去）也依赖"顶住检测"（`IsPinnedPair`）
                bool ghostStuck = MountModSettings.GhostWhenStuckCached;
 // ⚠️ 后两者**只影响"跑不跑检测"**：推不推 / 扣不扣仍由各自开关单独判定，不会被带开
                horseVsHorseOn = horseVsHorseOn || collisionView || ghostStuck || MountModSettings.FriendlyLowSpeedOn;

 // 门控放在一切之前（都关时零开销）
 // ⚠️ `ghostStuck` 必须在这一串里：否则"只开虚化"时整个 tick 提前 return
 // ⇒ `UpdateCapsuleLow` 永远不跑 ⇒ **压低窗口到期后不会恢复**（友军人形会一直不互挡）。
                if (!momentumOn && !probeOn && !horseVsHorseOn && !friendlyPushOn && !collisionView
                    && !ghostStuck && !MountModSettings.FriendlyLowSpeedOn)
                {
                    if (_boosts.Count > 0) _boosts.Clear();
                    if (_probes.Count > 0) _probes.Clear();
                    if (_speedCache.Count > 0) _speedCache.Clear();
                    return;
                }

                if (probeOn)
                    UpdateSpeedCache(dt);

 // ⚠️ 第二十二版：`friendlyPushOn` **不再进这一条** —— 撞飞已改为原生那条链
 // （不经过 `_boosts` 队列）；它仍留在上面的总门控里，只为驱动
 // `MountModRiderChargeFriendlyPatch.Tick`（撞飞实测 + 汇总）。
 // ⭐ 第十五版：**解卡推力**（方案 B）也走 `_boosts`
 // ⇒ `ghostStuck` 必须一起进门控 —— 否则"只开「减少友军卡住」"时整个 tick 提前 return
 // 并把队列清空 ⇒ **新功能直接是死的**（"同一概念 = 多处判据"的老坑）。
                if (momentumOn || ghostStuck || MountModSettings.FriendlyLowSpeedOn)
                    ApplyBoosts();
                ApplyFlights();

 // ⭐ 新增：马 ↔ 马 的冲击惯性（原来只有"马撞步兵"有）
 // ⭐ 第三版：**马 ↔ 同队步兵**的"卡住 ⇒ 虚化"
 // （维护者反馈：「自己人挤自己人没有加入」，追问后确认 = 骑兵 ↔ 自己方步兵）
 // ⚠️ 性能：两段**合并计时**（`_perf*` 量具）⇒ 每 5 秒一条
 // `[马匹互撞] 性能 5s：…` 把配对数 / 接触数 / 每帧耗时一起打出来。
                if (horseVsHorseOn)
                {
                    long perfT0 = System.Diagnostics.Stopwatch.GetTimestamp();
                    DetectHorseVsHorse();
                    DetectHorseVsFriendlyInfantry();
                    long perfT1 = System.Diagnostics.Stopwatch.GetTimestamp();
                    _perfMs += (perfT1 - perfT0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                    _perfFrames++;
                    TickPerfReport();
                }

                if (probeOn)
                    ProcessProbes();

 // ⭐：碰撞箱视图（放最后画，不受其它逻辑影响）
                if (collisionView)
                    DrawCollisionView();

 // ⭐ 第十二版：把到期的"压低窗口"恢复成原版胶囊 —— 与开关无关，
 // 只要窗口还没到期就得盯着（否则关掉开关时可能留下"永久压低"的友军）。
 // ⭐ 第十八版：「友军骑撞」那一侧的量具（**推力实测** + 30 秒汇总）。
 // ⚠️ 必须**由 tick 定时驱动** —— 第十七版把它挂在"下一次撞击"上，
 // 而 pid 8936 整场只有 3 次撞击 ⇒ 两次之间根本隔不到 30 秒
 // ⇒ 汇总行 **一行都没打出来**（量具挂在稀疏事件上就是这个下场）。
                MountModRiderChargeFriendlyPatch.Tick();
 // ⛔ 第二十一版：`UpdateCapsuleLow(...)` 已移除调用 —— 它恢复的是那个**被证伪的**
 // "友军胶囊压低"参数；不再压低 ⇒ 也不需要恢复（`_capsuleLowUntil` 恒为 0）。
            }
            catch (Exception ex)
            {
                LogThrottledFail("tick 异常: " + ex.Message);
            }
        }

 // ── 冲锋惯性 ────────────────────────────────────────────────────

 // ── 马 ↔ 马 冲击惯性（ 新增；第四轮：碰撞胶囊 + 检测/伤害分口径）──
 //
 // 【为什么要有它】原生 `Mission.ChargeDamageCallback`（`Mission.cs:6082`）只处理"马撞人"，
 // 而"马撞马"托管层没有任何入口 ⇒ 两匹马高速对撞时**双方都不会有冲击惯性**
 // （撞完就原地卡住，手感像"贴在一起"）。
 //
 // 【前三轮踩过的坑（都由维护者实测反向驱动，别再走回去）】
 // ① `closing` 没除以距离 ⇒ 单位是 m·m/s，"只要有一丁点接近"就算撞
 // ⇒ 并排 / 前后跟队的队友全被判成互撞（实测 33353 条记录里 79% 的真接近速度不到 1 m/s）。
 // ② 「平面中心距离」**不反映"碰没碰到"**：引擎并不阻止两马互相靠近（实测中心能到 0.74 米）
 // ⇒ 把阈值定在"刚进窗口"处 ⇒ 触发时刻**永远早于真接触** ⇒ 维护者感觉"隔空撞击"
 // （实测：产生伤害的撞击里，距离 3.4~3.5 米那一档最多，1026 条）。
 // ③ 判定门槛卡在**相对接近速度**上 ⇒ 两马"顶住"时相对速度天然归零
 // ⇒ **撞到一起反而完全不判定**（实测：贴在一起时一方还有 7~8 m/s 在冲，
 // 而相对接近速度只有 2.0，正好卡在门槛线上；低于门槛的场景在日志里**一条都不存在**）。
 // 这也正是"只有侧边有效"的原因 —— 侧撞时撞者是**横向切进去**的，
 // 连线方向的相对速度恒等于他自己的速度 ⇒ 稳过门槛。
 //
 // 【本轮判据（维护者 定的口径）】——**检测与伤害用不同的量**：
 // · **距离** → `Agent.CollisionCapsule`（引擎自己的碰撞形状，`Agent.cs:961`）的**表面间距**
 // （线段-线段最短距离 − 两个半径）⇒ 与方位无关，且"表面间距 ≈ 0"才是**真接触**，
 // 不像中心距离那样会把"隔着一点"也算进来；
 // · **检测门槛**（决定"这算一次互撞"、给不给惯性推力）→ **至少一方速度 ≥ 门槛**
 // （维护者原话："2 可用来计算速度"）⇒ 两马顶住、正对、追尾都能进来；
 // · **伤害** → **仍按相对接近速度**（维护者原话："伤害还是按相对来"）
 // ⇒ `closing >= 门槛` 才扣血，顶住推挤只推不扣；
 // · 门槛值仍取**原生那个**（`Monster.RelativeSpeedLimitForCharge`，见 `GetChargeSpeedLimit`），
 // 一个滑块同时管「原生马撞人」与「马↔马」。
 // · 推力方向 → 沿**两马连线**互相推开（对冲不再互相顶住）。
 // ⚠️ 同一对马在冷却时间内只通知一次（避免每帧重复补速 → 变成"弹射"）。
 // ⚠️ 友军：推力照给、**伤害不给**（判据用原生 `Agent.IsEnemyOf`）。
 //
 // 【性能】每帧一次、O(骑马者²)；骑马者通常十几~几十 ⇒ 可接受。
 // 位置 / 速度每匹每帧只取一次（与配对数无关）；胶囊是 native 调用 ⇒ 帧内缓存，
 // 且只在 8 米粗筛过了之后才取。
 // 门控在最前面（开关关掉时 `OnMissionTick` 已经提前 return，这里根本不会进）。

 /// <summary>两马**真的挨上**的判据：碰撞胶囊的**表面间距**上限（米；≤ 0 = 已经相交）。
 ///
 /// 【探针实测】`马 #52 半径 0.40，轴长 1.57` ⇒ 马的胶囊是**长条**
 /// （总长 1.57 + 2×0.40 = **2.37 米**、宽 0.80 米）。换算关系：
 /// **横向并排** `表面间距 = 中心 − 0.90`；**纵向共线（对头/追尾）** `= 中心 − 2.37`。
 /// ⇒ **同一个阈值，纵向天然吃亏得多**（纵向要中心 ≤ 阈值+2.37，横向只需 ≤ 阈值+0.90）。
 ///
 /// 【 第二次实测（pid 252，维护者："马头相对或正对马屁股没有判定，稍微侧一点就有"）】
 /// 判定通过的 30563 条里**共线只占 11%**（斜/侧 76%）；擦肩行里最接近的一条是
 /// `表面间距 0.92 / 中心 2.88 / 接近 6.11` ⇒ **纵向就卡在 0.5 之外一点点**。
 /// 【 第三次实测（pid 16532，维护者："马头撞马屁股就是没有判定"）】
 /// 相撞行 71119 条里**追尾型占 29%（20502 条）** ⇒ **不是完全没有**；
 /// 但擦肩行里最接近的是 `表面间距 1.04 / 中心 2.68` ⇒ **就差 0.04 米**，
 /// 而且「中心 − 间距」在 **0.82~1.64** 之间浮动（完全共线差 2.37、完全垂直只差 0.90）
 /// ⇒ **带一点角度的追尾正好落在"差 1.6"那一档**，1.0 够不着。
 /// ⇒ 阈值放宽到 **1.5 米**：横向等效中心 ≤2.4、**纵向共线 ≤3.87**、斜向追尾 ≤3.1 附近。
 ///
 /// 【 维护者看碰撞箱视图后定案：**改用"绿圈相碰"当触发**】原话
 /// 「我们应该使用**绿圈相撞**作为触发机制，毕竟**绿圈撞上才是真的撞击**」。
 /// ⇒ 判定阈值收到 **0**（= 胶囊**真的相交**才算撞上），不再有"膨胀出来的宽容带"。
 /// ⚠️ 沿革：0.2 → 0.5 → 1.0 → 1.5（前面几次都在"为能够着而放宽"）
 /// → 0.75（10-12 维护者要求红圈缩到 2/3）→ **0（本次：不再要宽容带）**。
 /// ⭐ 为什么 0 是可达的：引擎**不阻止**两马互相靠近（实测中心能到 **0.74 米**、可深度交叠）
 /// ⇒ "真接触"在这个游戏里**确实会发生**，所以拿它当触发不会永远触发不了。
 /// ⚠️ 代价（已知）：**斜向/追尾的容错全部消失** —— 只有真贴上才算。
 /// 若实测发现"明明撞上了却不触发"，先看碰撞箱视图里绿圈到底有没有相交
 /// （相交却不触发 = 是别的原因，不要再回头调这个阈值）。</summary>
        private const float HorseSurfaceGap = 0f;

 /// <summary>拿不到有效胶囊时的**回退口径**：中心点距离（米）。
 /// ⚠️ 随 `HorseSurfaceGap = 0` 同步收缩：按**横向等效**（表面间距 ≈ 中心 − 0.90）
 /// ⇒ 表面 0 对应中心 **0.9**。引擎哪天不给胶囊了，行为退回这个口径，而不是静默失效。</summary>
        private const float HorseFallbackCenterDistance = 0.9f;

 /// <summary>粗筛：中心点距离上限（米）。超过它连速度都不算（只做几次浮点乘加）。</summary>
        private const float HorseBroadPhaseRange = 8.0f;

 /// <summary>
 /// 【马挤步兵专用】配对粗筛半径（米）：先比平面距离，再做贵的胶囊计算。
 /// 马胶囊半长约 1.2 + 步兵半长约 0.9 + 顶住阈值 0.5 ≈ 2.6 ⇒ 取 3.5 米留余量。
 /// ⚠️ 必须有它：战场上步兵数量是骑兵的数倍，逐对做 `SegmentSegmentDistance` 太贵。
 /// </summary>
        private const float HorseFootPairRange = 3.5f;
        private const float HorseFootPairRangeSq = HorseFootPairRange * HorseFootPairRange;

 /// <summary>「擦肩诊断」只在间距小于它时才记（米）—— 太远的记了没信息量。</summary>
        private const float NearMissMaxGap = 3.0f;

 /// <summary>「擦肩诊断」的节流间隔（毫秒）：大混战里每个马对都会擦肩 ⇒ 必须节流。</summary>
        private const int NearMissLogIntervalMs = 1000;

 /// <summary>完全静止的马不参与（廉价剪枝）。
 /// ⚠️ **不能**抬高这个值 —— 它只是剪枝，真正的门槛是速度（原版阈值），
 /// 抬高会顺带改掉"慢马被高速马撞"这种组合的行为。</summary>
        private const float HorseIdleSpeed = 0.1f;

 // ── 碰撞响应：动量守恒（ 第五轮，维护者指定）────────────────────
 //
 // 【维护者原话】「看看速度有没有因为碰撞传递，我想的是动量守恒」「质量可简化计算，默认马匹都一样」。
 // 【模型】一维碰撞、**所有马质量相同 m** ⇒ 动量守恒 `m·ΔvA + m·ΔvB = 0`
 // 退化成：**两边各自获得大小相同、方向相反的速度增量**（这就是守恒的充要条件）。
 // `|Δv| = (1+e)/2 × 接近速度(vRel)`：
 // · e = 1（完全弹性）⇒ `|Δv| = vRel` ⇒ 等质量追尾会**交换速度**；
 // · e = 0（完全非弹性）⇒ `|Δv| = vRel/2` ⇒ 撞后两马同速（粘住）。
 // ⚠️ **速度增量由"接近速度"决定，而不是一个固定的力度值** —— 这才叫"碰撞"
 // （撞得越猛传得越多）。上一轮是"无论撞多快都推固定那么多"，而且贴近顶住时也在推
 // ⇒ 实测被撞的慢马最多只涨 **0.5~0.7 m/s**（而撞它的马有 6 m/s，只传了约 10%）。
 // 【施加方式】`Agent.AddAcceleration` 收的是**加速度** ⇒ 用 `Δv / 0.3 秒` 换算，
 // 在既有的 300ms 窗口里逐帧施加（窗口本身不动）。
 // 【上限】高速擦过时 vRel 可以很大（实测最大 38 m/s）⇒ 必须夹住，否则马会被弹飞。

 /// <summary>碰撞恢复系数 e：0 = 完全非弹性（撞后同速）、1 = 完全弹性（速度交换）。
 /// 取 0.5 ⇒ 每匹马的 `|Δv| = 0.75 × 接近速度`。**想更"弹"就调大，想更"粘"就调小。**</summary>
        private const float HorseRestitution = 0.5f;

 /// <summary>单次撞击给每匹马的速度增量上限（m/s）—— 兜住高速擦过，防止把马弹飞。</summary>
        private const float HorseMaxDeltaV = 6f;

 /// <summary>**每匹马每秒**能接受的累计速度增量上限（m/s）。
 /// ⚠️ 事故：`AddBoost` 每被撞一次就**刷新 300ms 窗口** ⇒ 一匹马反复被撞时
 /// 窗口永不过期 ⇒ 逐帧加速度一直累积 ⇒ 实测有马被加到 **334.7 m/s**
 /// （>100 m/s 的样本 85 个，而 95 分位只有 10.5 ⇒ 只有"反复被撞"的马会失控）。
 /// 物理上马也不可能被无限加速 ⇒ 给每匹马一个**每秒预算**。
 /// ⚠️ 判据要**两匹马同时有预算**才施加 —— 只给一边加就会破坏动量守恒。</summary>
        private const float HorseMaxDeltaVPerSecond = 6f;

 // ── 接触分离分量（，维护者定案：「胶囊撞到一起就是碰撞」）────────────
 //
 // 【要治的病】纯动量守恒拿「接近速度」定 Δv，而**顶住推挤时接近速度天然为 0**
 // ⇒ `dv = 0` ⇒ 下面 `if (dv > 0f)` 不成立 ⇒ **撞上了却什么都不发生**（"卡马"的根因）。
 // 维护者口径：**只要碰撞胶囊真的贴上了就该有碰撞效果**，与相对速度无关。
 // 【做法】在"确认贴合"时，除守恒分量外**再加一份分离速度**；
 // ⚠️ 两边仍然用**同一个 dv、方向相反** ⇒ **依然满足动量守恒**（硬约束，别破坏）。
 // 【为什么不会把马弹飞】仍受 `TrySpendDv` 的每秒预算约束（每匹马每秒 6 m/s）。

 /// <summary>「真贴上」的判定：胶囊**表面间距 ≤ 该值**（米）⇒ 视为接触。
 /// ⚠️ 只在胶囊口径下有意义（回退到中心距离时不会命中，天然安全）。</summary>
        private const float HorseContactTouchGap = 0.10f;

 /// <summary>接触分离速度（m/s）：贴合时**额外**给的一份分离速度（会乘上 MCM 强度倍率）。
 /// 0 = 关掉这个分量（退回纯动量守恒的旧行为）。</summary>
        private const float HorseContactSeparationSpeed = 1.0f;

 /// <summary>MCM「马匹互撞强度」的参考值：滑块 = 它时相当于 **1.0 倍**（现在当倍率用）。</summary>
        private const float HorseBoostReference = 10f;

 /// <summary>原版 `horse` 的速度门槛（`monsters.xml:181`），读到"未配置"时兜底用。</summary>
        private const float VanillaChargeSpeedLimit = MountModNativeParamOverride.ChargeThresholdVanilla;

        private const int HorsePairCooldownMs = 700;       // 同一对马的冷却（毫秒）

 // ── 碰撞箱视图（MCM 开发者选项， 维护者要求）──────────────

 /// <summary>碰撞箱视图：只画玩家这个距离内的马（米）—— 远处画了也看不见，白吃性能。
 /// ⚠️ 补了公切线后每匹马从 5 个图元变成 9 个 ⇒ 范围与上限都比首版收紧了一档。</summary>
        private const float CollisionViewRange = 30f;

 /// <summary>碰撞箱视图：单帧最多画几匹马（防大混战里拖帧）。</summary>
        private const int CollisionViewMaxHorses = 40;

 // ── 「顶住」⇒ 取消判定、让它们互相穿过（ 维护者要求）────────────
 //
 // 【维护者原话】「加一个机制，**两马顶住直接取消判定，互相穿过模型**」。
 // 【为什么这样就能"穿过去"】引擎**本来就不阻止**两马互相交叠
 // （实测：中心能到 **0.74 米**、可深度穿模）⇒ 之前"卡住"很可能是
 // **我们自己一直在干涉**（每帧判定 → 推 → 扣血 → 刷 300ms 窗口）⇒
 // 把这干涉停掉，两匹马自己就错过去了。
 // ⚠️ 托管层**没有任何**"让两个 agent 不碰撞"的 API（`Agent` 上跟碰撞有关的成员全是只读的），
 // 所以"物理上关掉碰撞"做不到 —— 这里走的是"**我们不干涉**"的路子。
 // 【口径】判定顺序：**先确认已接触** → 再看双方**是不是真的动不了** → 持续够久才算"顶住"。
 //
 // ⛔⛔ ** 第二版（第一版整条链从未跑起来，两个死锁叠在一起）**：
 //
 // 【死锁 1 · 速度门槛互斥（致命，纯逻辑）】
 // 旧版把 `IsPinnedPair` 放在**"至少一方速度 ≥ 2.01 m/s"这道门槛之后**（旧 `:748`），
 // 而它自己内部第一条判据是 **双方速度都 ≤ 1.5 m/s** ⇒ 要进去必须 max(v) ≥ 2.01、
 // 进去后又要求 max(v) ≤ 1.5 —— **两个条件数学上互斥** ⇒ 那个分支
 // **从写下那天起就永远不可达**。
 // ⭐ 日志实证（pid 29344 那一局，正在打骑兵战）：`惯性已生效（本场首次）` 有（真撞上了、
 // 表面间距 -0.01 m），而 `顶住⇒已取消判定` **0 行**、`虚化穿过（本场首次）` **0 行**。
 // 【死锁 2 · 接触阈值口径不对】
 // 旧版沿用"真撞"的 `HorseSurfaceGap = 0`（真相交）⇒ 而实测**卡住**时两马表面间距是
 // **0.10 ~ 0.43 米**（贴着、但没真穿，见"擦肩"日志）⇒ 就算解开死锁 1，
 // 这些"贴住僵住"的对子**仍然进不了接触判定**。
 // 【判据也换了】旧版看**瞬时速度** —— 实测卡住的两匹马速度**可以 ≥ 2 m/s**
 // （它们在原地挣扎、被 AI 推着走）⇒ 速度根本不反映"卡住"。
 // ⭐ 改成看 **"过去 `PinnedStuckWindowMs` 里实际移动了多远"**（真的动不了 = 位移 ≈ 0）。
 // ============================================================

 /// <summary>
 /// 【顶住专用】接触阈值（米，**表面间距**口径）。
 /// ⚠️ 与"真撞"的 `HorseSurfaceGap = 0` **刻意分开**：真撞要真相交（维护者定的"绿圈撞上才算"），
 /// 而**卡住**恰恰多是"贴着但没真相交"（实测 0.10~0.43 m）⇒ 用 0 判就永远判不出来。
 /// </summary>
        private const float PinnedContactGap = 0.5f;

 /// <summary>【顶住专用】拿不到胶囊时，接触判据退化成**中心距离**（米）。
 /// 换算：横向 表面间距 ≈ 中心 − 0.90 ⇒ 0.5 + 0.90 ≈ 1.4。</summary>
        private const float PinnedContactGapFallback = 1.4f;

 /// <summary>
 /// 【顶住专用】"动不了"的观察窗口（毫秒）与位移上限（米）：
 /// 窗口内位移 ≤ 上限 ⇒ 认定这匹马**真的没在移动**。
 /// ⚠️ 用**位移**而不是速度 —— 理由见上面死锁 2 的注释（卡住时速度可以很"高"）。
 /// </summary>
        private const int PinnedStuckWindowMs = 500;
        private const float PinnedStuckMoveMeters = 0.35f;

 /// <summary>
 /// 【马挤自方步兵专用】"在挤的那一方"允许的位移上限（米 / 500 ms）。
 ///
 /// ⭐ 第四版新增。实测（pid 45928）：马挤自方步兵时**被压住的步兵位移 0.00~0.14 m**，
 /// 而**马一直在动（0.81~1.56 m）** ⇒ 旧判据"双方都不动"让这条路径几乎永不命中
 /// （一场 36 行候选、只触发 1 次 ⇒ 维护者反馈「穿过自己人不太明显」）。
 /// ⇒ 现在只要求**被压住的一方**动不了；另一方允许"在挤"，但**不许是全速冲锋**：
 /// 2.5 m / 500 ms = 5 m/s（日志里挤人的马是 1.6~3.1 m/s ⇒ 在限内）。
 /// </summary>
        private const float PinnedMoverMoveLimit = 2.5f;

 /// <summary>位移样本的有效期（毫秒）：超过这么久没刷新 ⇒ 视为"未知"，**保守判成"在动"**。</summary>
        private const int PinnedStuckStaleMs = 1500;

 /// <summary>接触（间距已达标）但要持续这么久（毫秒）才认定为顶住（防误判成擦肩）。</summary>
        private const int PinnedHoldMs = 400;

 /// <summary>认定为顶住后，这一对马进入这么久的**完全忽略窗口**（毫秒）。</summary>
        private const int PinnedReleaseMs = 3000;

 /// <summary>「低速接触」的起始时刻（键 = 两 agent index 拼成的 long）。</summary>
        private static readonly Dictionary<long, int> _pinStart = new Dictionary<long, int>(32);

 /// <summary>忽略窗口的截止时刻（键同上）。在窗口内 ⇒ 这一对马**不推、不扣、不记冷却**。</summary>
        private static readonly Dictionary<long, int> _pinnedUntil = new Dictionary<long, int>(32);

 /// <summary>本场首次"顶住"的正面日志（带量具）。</summary>
        private static bool _pinnedFirstLogged;

 // ── 【顶住专用】"真的动不了"的**位移探针**（ 第二版新增）──────────
 // 为什么要它：旧版用瞬时速度判"顶住"，而实测卡住的两匹马速度可以 ≥ 2 m/s
 // ⇒ 速度既和速度门槛互斥（死锁 1）、又不反映真实状态。
 // 做法：给每匹入选的马上一个"观察窗口"，窗口满就结算**这两个时刻之间的平面位移**。
        private struct StuckWindow
        {
            public int StartMs;
            public Vec3 StartPos;
        }

 /// <summary>agent index → 当前观察窗口（起点时刻 + 起点位置）。</summary>
        private static readonly Dictionary<int, StuckWindow> _stuckWindow = new Dictionary<int, StuckWindow>(128);

 /// <summary>agent index → 最近一次结算出的窗口位移（米）。</summary>
        private static readonly Dictionary<int, float> _stuckMove = new Dictionary<int, float>(128);

 /// <summary>agent index → 上面那个位移的结算时刻（判过期用）。</summary>
        private static readonly Dictionary<int, int> _stuckMoveAt = new Dictionary<int, int>(128);

 /// <summary>本场首次"顶住候选（间距够了但还在动）"的日志节流。</summary>
        private static int _lastPinCandidateTick;

 // ══════════ ⭐ 性能量具（维护者报「200vs200 卡、主要是马对马的碰撞」）══════════
 // 【为什么要有它】改之前只有"体感"，没法证明改完到底快了没有，也没法分清
 // 是"配对循环"贵还是"日志/推力"贵。这里每 5 秒打一行（`LogInfo` ⇒ 永远输出）
 // 把四个数一起给出来：
 // · 马↔马 配对 / 接触（过 8m 粗筛 / 真贴上）
 // · 马↔步 配对 / 接触（同队 / 真贴上）
 // · 检测段每帧平均耗时（只统计 `DetectHorseVsHorse` + `DetectHorseVsFriendlyInfantry`）
 // ⚠️ 量具本身极轻（几个 int++ 与一次 Stopwatch），不进任何内层热循环的字符串拼接。
        private static int _perfHorsePairs;
        private static int _perfHorseContacts;
        private static int _perfFootPairs;
        private static int _perfFootCandidates;
        private static int _perfFrames;
        private static double _perfMs;
        private static int _perfNextTick;
        private const int PerfReportIntervalMs = 5000;
 /// <summary>「冲锋检测」调试耗时日志上次输出 tick（10 s 限流）。</summary>
        private static int _lastHorseDetectDebugTick;

 /// <summary>每 5 秒输出一行性能汇总（`[马匹互撞] 性能 …`），并清零计数。</summary>
        private static void TickPerfReport()
        {
            int now = Environment.TickCount;
            if (_perfNextTick == 0)
            {
                _perfNextTick = now + PerfReportIntervalMs;
                return;
            }
            if (unchecked(now - _perfNextTick) < 0)
                return;
            _perfNextTick = now + PerfReportIntervalMs;

            if (_perfFrames == 0)
                return;

            double avgMs = _perfMs / _perfFrames;
            MountModSubModule.LogInfo(string.Format(
                "[{0}] 性能 5s：帧 {1}｜马↔马 配对 {2}（接触 {3}）｜马↔步 配对 {4}（接触 {5}）｜检测 均 {6:F2} ms/帧、段内共 {7:F1} ms",
                HorseTag, _perfFrames, _perfHorsePairs, _perfHorseContacts,
                _perfFootPairs, _perfFootCandidates, avgMs, _perfMs));

            _perfHorsePairs = 0;
            _perfHorseContacts = 0;
            _perfFootPairs = 0;
            _perfFootCandidates = 0;
            _perfFrames = 0;
            _perfMs = 0;
        }

 /// <summary>
 /// 【每帧一次】推进这匹马的观察窗口；窗口满 ⇒ 结算出"这段窗口里走了多远"。
 /// ⚠️ 用**平面位移**（忽略 Z）—— 马上下坡不该算成"在移动"。
 /// </summary>
        private static void UpdateStuckProbe(int index, Vec3 pos, int now)
        {
            StuckWindow w;
            if (!_stuckWindow.TryGetValue(index, out w))
            {
                _stuckWindow[index] = new StuckWindow { StartMs = now, StartPos = pos };
                return;
            }

            if (unchecked(now - w.StartMs) < PinnedStuckWindowMs)
                return;   // 窗口还没满

            float dx = pos.x - w.StartPos.x;
            float dy = pos.y - w.StartPos.y;
            _stuckMove[index] = (float)Math.Sqrt(dx * dx + dy * dy);
            _stuckMoveAt[index] = now;

            _stuckWindow[index] = new StuckWindow { StartMs = now, StartPos = pos };
        }

 /// <summary>
 /// 这匹马"动不了"吗？`moved` 输出最近一次结算的窗口位移（米，`-1` = 未知）。
 /// ⚠️ **样本未知 / 过期 ⇒ 一律返回 false（= 当成"在动"）** —— 宁可漏判，不可误判。
 /// </summary>
        private static bool IsNotMoving(int index, int now, out float moved)
        {
            moved = -1f;

            float m;
            if (!_stuckMove.TryGetValue(index, out m)) return false;

            int at;
            if (!_stuckMoveAt.TryGetValue(index, out at)) return false;
            if (unchecked(now - at) > PinnedStuckStaleMs) return false;   // 过期 ⇒ 保守

            moved = m;
            return moved <= PinnedStuckMoveMeters;
        }

 // ── 卡住时"压碰撞箱让它们穿过"（ 第十二版 · 维护者定案）────
 //
 // ⛔【旧机制已整体删除：关物理】原先用 `Agent.SetIsPhysicsForceClosed(true)` 把"更不动的那一方"
 // （后改成"马"）从物理世界里摘出来 —— 维护者 实测判定**这是错误的设计**：
 // 它会在引擎里**卡住 agent 状态** ⇒ 「**不听命令**」+「**虚空行走**」。
 // ⇒ `BeginGhost` / `ClampGhostUntil` / `UpdateGhosts` / `_ghostUntil` / `_ghostStart` /
 // `_ghostFirstLogged` 以及那 7 个 `Ghost*` 常量**全部删除**。
 //
 // ✅【新机制 = 把碰撞箱压到最低】复用的正是当年那个滑块改的**同一个引擎参数**
 // `humanoid_physics_capsule_radius_multiplier_for_friend`（原版 0.95）——
 // 但**不再常驻**（旧版是进战斗前就压到 0、整场压着）：
 // · 平时 = **0.95**（原版）；
 // · 判定到"顶住"（见 `IsPinnedPair`）⇒ 压到 **0**（最低），保持 `CapsuleLowHoldMs`；
 // · 到点**自动恢复 0.95**；若还卡会自然再触发一次（循环间隔 = `CapsuleLowHoldMs`）。
 // ⚠️ 引擎限制（`Native\ModuleData\native_parameters.xml` 643 行已逐项核过）：
 // 胶囊参数**只有人形的、且是阵营级** ⇒ 压一次 = **整个友军阵营的人形**
 // （做不到"只压卡住的那一对"）；且**对马（non_humanoid）无效**（马没有胶囊参数）。
 // ⚠️ 刻意**不做"续期"**：续期要依赖"还挤着"的判定，而胶囊一压低那个判定就失真
 // （表面间距 = 中心距离 − 半径和，半径变小 ⇒ 间距反而变大）⇒ 会被误判成"已脱困"。
 // ⚠️ 玩家不碰：这个参数只管**友军（人形）**，玩家自己不受影响。

 /// <summary>⭐ 判定到"顶住"后，把友军胶囊压到最低并保持这么久（毫秒），到点自动恢复原版。
 /// ⚠️ 这个值同时是"最小循环间隔"：到点恢复后若还卡，会自然再触发一次。</summary>
        private const int CapsuleLowHoldMs = 2000;

 /// <summary>⭐「前进受阻」判据的比例阈值。
 /// ⚠️ **0.4 → 0.6**：pid 10140 实测"被卡的马"比值 ≈ **42.6%**（3.97 / 9.32）
 /// ⇒ 卡在 0.4 门槛之上 ⇒ 判据**一次都没触发**（日志里 `判据 = 前进受阻` 为 0 次）
 /// ⇒ 不触发的话，挂在它上面的**解卡推力（方案 B）也永远不会跑**。
 /// ⇒ 放宽到 0.6（仍能明显排除"正常行进"：正常行进实速接近限速）。</summary>
        private const float BlockedSpeedRatio = 0.6f;

 /// <summary>最近一次顶住判定是**哪条判据**判出来的（写进日志，便于分辨"位移"还是"前进受阻"）。</summary>
        private static string _lastPinReason = "";

 /// <summary>⭐ 压低冷却（毫秒）：上一次真正压低之后这么久内不再重复触发。
 /// ⚠️ pid 28716 实测**一场 7 分钟压低了 320 次**（≈ 每 1.3 秒一次）⇒ 参数在 0.00 / 0.95 之间反复切
 /// ⇒ **实际上又变成了"持续压低"**（那正是被判定为错误设计的旧形态）⇒ 必须加冷却。</summary>
        private const int CapsuleLowCooldownMs = 5000;

 /// <summary>压低窗口的到期时刻（0 = 当前没有压低）。**同一时刻只可能有一个窗口** ⇒ 单个 int 就够。</summary>
        private static int _capsuleLowUntil;

 /// <summary>上一次**真正触发**压低的时刻（算冷却用；0 = 本场还没压过）。</summary>
        private static int _capsuleLowLastTick;

 /// <summary>⭐ 诊断：压低**前**那一瞬间的胶囊样本（用于对比"参数到底有没有改变实际胶囊"）。</summary>
        private static string _capsuleSampleBefore;

 /// <summary>本场累计压低次数（量具）。</summary>
        private static int _capsuleLowCount;

 /// <summary>本场首次压低的正面日志（0 = 还没打过）。</summary>
        private static int _capsuleLowFirstLogged;

 /// <summary>同一对马的最近一次通知时间（键 = 两个 agent index 拼成的 long）。</summary>
        private static readonly Dictionary<long, int> _horsePairCooldown = new Dictionary<long, int>();

 /// <summary>帧内缓存：本帧参与检测的骑马者（每匹马只取一次 native 位置 / 速度）。</summary>
        private struct HorseProbe
        {
            public Agent Mount;
            public Vec3 Pos;
            public Vec2 Vel;
 // ⭐ 性能：按马预计算（一帧只算一次，配对循环只查表）
            public float Speed;             // Vel.Length（避免每对重复开方）
            public float RawChargeLimit;    // Monster.RelativeSpeedLimitForCharge（未配置 = MaxValue；配对时再取 min/兜底）
            public float Moved;             // IsNotMoving 结算出的窗口位移；<0 = 未知/过期
            public EngineCapsule Cap;       // 本帧碰撞胶囊
            public bool CapUsable;          // IsCapsuleUsable(Cap)
            public float CapCenterX;        // 胶囊线段中点
            public float CapCenterY;
            public float CapCenterZ;
            public float CapHalf;           // 胶囊半长（用于安全粗筛）
        }

        private static readonly List<HorseProbe> _horseFrame = new List<HorseProbe>(64);

 /// <summary>帧内缓存：本帧参与"马挤步兵"检测的**步兵**（人、非坐骑、非玩家）。</summary>
        private struct FootProbe
        {
            public Agent Foot;
            public Vec3 Pos;
        }

        private static readonly List<FootProbe> _footFrame = new List<FootProbe>(256);

  /// <summary>帧内空间桶：TeamIndex + 3.5m 格 → _footFrame 下标（马↔同队步兵检测用；每帧重建、列表池复用）。</summary>
        private static readonly Dictionary<long, List<int>> _footGrid = new Dictionary<long, List<int>>(256);
        private static readonly Stack<List<int>> _footGridPool = new Stack<List<int>>(64);

  /// <summary>把本帧步兵按 (TeamIndex, x/y 3.5m 格) 装桶，避免每匹马 × 全体步兵的全遍历。</summary>
        private static void BuildFootGrid()
        {
            foreach (KeyValuePair<long, List<int>> kv in _footGrid)
            {
                kv.Value.Clear();
                _footGridPool.Push(kv.Value);
            }
            _footGrid.Clear();

            for (int i = 0; i < _footFrame.Count; i++)
            {
                FootProbe fp = _footFrame[i];
                Agent foot = fp.Foot;
                if (foot == null || foot.Team == null) continue;
                int gx = (int)Math.Floor(fp.Pos.x / HorseFootPairRange);
                int gy = (int)Math.Floor(fp.Pos.y / HorseFootPairRange);
                long key = FootCellKey(foot.Team.TeamIndex, gx, gy);
                List<int> bucket;
                if (!_footGrid.TryGetValue(key, out bucket))
                {
                    bucket = _footGridPool.Count > 0 ? _footGridPool.Pop() : new List<int>(8);
                    _footGrid[key] = bucket;
                }
                bucket.Add(i);
            }
        }

        private static long FootCellKey(int teamId, int cellX, int cellY)
        {
            return ((long)(uint)teamId << 48)
                | ((long)(ushort)(cellX + 32768) << 24)
                | (ushort)(cellY + 32768);
        }

 /// <summary>**帧内**缓存：agent index → 碰撞胶囊
 /// （`CollisionCapsule` 是一次 native 调用 ⇒ 每匹每帧最多取一次）。
 /// ⚠️⚠️ 它由 `DetectHorseVsHorse` **每帧开头 Clear** —— 胶囊的 P1/P2 是**世界坐标**，
 /// 跨帧留着就是"用马过去的位置算现在有没有撞上"（ 实锤事故：
 /// 表面间距恒定不变 ⇒ 判定整场零触发）。**别把它改成"每场清一次"。**</summary>
        private static readonly Dictionary<int, EngineCapsule> _capsuleCache = new Dictionary<int, EngineCapsule>(64);

 /// <summary>⭐ 性能：agent index → 本帧 `IsHorseBlocked` 结果（每帧清一次）。</summary>
        private static readonly Dictionary<int, bool> _blockedCache = new Dictionary<int, bool>(64);

 /// <summary>「碰撞胶囊探针」每场是否已打过
 /// （正面证据 + 马胶囊真实尺寸的唯一观测口 ⇒ 定 `HorseSurfaceGap` 的依据）。</summary>
        private static bool _capsuleProbeLogged;

 /// <summary>每匹马的 Δv 预算窗口（防止"反复被撞 ⇒ Boost 窗口无限续期 ⇒ 速度失控"）。</summary>
        private struct DvBudget
        {
            public int WindowStart;
            public float Used;
        }

        private static readonly Dictionary<int, DvBudget> _dvBudget = new Dictionary<int, DvBudget>(64);

 /// <summary>取某匹马当前窗口的预算记录（窗口过期就重置）。</summary>
        private static DvBudget GetDvBudget(int index, int now)
        {
            DvBudget b;
            if (_dvBudget.TryGetValue(index, out b) && unchecked(now - b.WindowStart) < 1000)
                return b;
            return new DvBudget { WindowStart = now, Used = 0f };
        }

 /// <summary>
 /// 给**两匹马同时**扣 Δv 预算；任一匹超出 `HorseMaxDeltaVPerSecond` 就都不扣、返回 false。
 /// ⚠️ 必须**成对判定** —— 只给一边加会破坏动量守恒（守恒优先于"能加就加"）。
 /// </summary>
        private static bool TrySpendDv(int indexA, int indexB, float dv, int now)
        {
            DvBudget ba = GetDvBudget(indexA, now);
            DvBudget bb = GetDvBudget(indexB, now);

            if (ba.Used + dv > HorseMaxDeltaVPerSecond || bb.Used + dv > HorseMaxDeltaVPerSecond)
            {
                _dvBudget[indexA] = ba;
                _dvBudget[indexB] = bb;
                return false;
            }

            ba.Used += dv;
            bb.Used += dv;
            _dvBudget[indexA] = ba;
            _dvBudget[indexB] = bb;
            return true;
        }

        private static void DetectHorseVsHorse()
        {
            try
            {
                Mission mission = Mission.Current;
                if (mission == null) return;

                var agents = mission.Agents;
                if (agents == null || agents.Count < 2) return;

                int now = Environment.TickCount;

 // ① 收集本帧参与的骑马者（每匹马只取一次 native 位置 / 速度，与配对数无关）
 // ⚠️⚠️ 胶囊缓存**必须每帧清**：`CollisionCapsule` 的 P1/P2 是**世界坐标**，
 // 马一动就过时。曾经只在进战斗时清一次 ⇒ 整场都在用"第一次取到的那个位置"
 // 算表面间距 ⇒ 同一对马的间距**恒定不变**（实测：中心从 2.52 变到 6.45 米，
 // 间距纹丝不动地停在 1.52）⇒ 判定一次都进不去。
 // ⇒ 口径：**凡是"带世界坐标 / 会随时间变"的数据，一律每帧重取**；
 // 只有真正不随时间变的（如 monster 定义）才允许跨帧缓存。
                _horseFrame.Clear();
                _footFrame.Clear();
                _capsuleCache.Clear();
                _blockedCache.Clear();   // ⭐ 2026-10-17 性能：`IsHorseBlocked` 的帧内缓存
                for (int i = 0; i < agents.Count; i++)
                {
                    Agent a = agents[i];
                    if (!IsSameLiveAgent(a)) continue;

                    Agent ma = a.MountAgent;          // ⚠️ 没马 ⇒ null ⇒ 直接跳过（绝大多数 agent 走这条）
                    if (ma == null || ma.Index < 0)
                    {
 // ⭐ 第三版：**步兵**（马挤步兵用）—— 只要"人、非坐骑、非玩家"。
 // ⚠️ 同队判定放到配对时做（这里还不知道和谁配）。
                        if (a.IsHuman && !a.IsMount && !a.IsPlayerControlled && a.Index >= 0)
                        {
                            Vec3 fpos = a.Position;
                            UpdateStuckProbe(a.Index, fpos, now);
                            _footFrame.Add(new FootProbe { Foot = a, Pos = fpos });
                        }
                        continue;
                    }

 // ⭐：**顶住判定用的位移探针**（每帧推进一次）。
 // ⚠️ 刻意放在**速度过滤之前** —— 顶住判的正是"动不了"的马，
 // 若放在过滤之后，一帧没进名单就会让窗口断掉、样本过期。
                    Vec3 mpos = ma.Position;
                    UpdateStuckProbe(ma.Index, mpos, now);

                    Vec2 va = ma.GetCurrentVelocity();   // ⚠️ 原生返回 Vec2（平面速度）
                    if (va.LengthSquared < HorseIdleSpeed * HorseIdleSpeed) continue;   // 完全静止的不参与

                    float rawChargeLimit = (ma.Monster != null) ? ma.Monster.RelativeSpeedLimitForCharge : float.MaxValue;
                    _horseFrame.Add(new HorseProbe
                    {
                        Mount = ma, Pos = mpos, Vel = va,
                        Speed = va.Length, RawChargeLimit = rawChargeLimit, Moved = -1f
                    });
                }

                if (_horseFrame.Count < 2)
                    return;

 // ①.5 按马预计算（ 性能）：胶囊 / 可用性 / 胶囊中心+半长 / 窗口位移 —— 每匹马只做一次
 // ⚠️ 胶囊仍每帧取（世界坐标 P1/P2 会变），只是从"每对调"改成"每匹调"。
                for (int i = 0; i < _horseFrame.Count; i++)
                {
                    HorseProbe hp = _horseFrame[i];
                    Agent hm = hp.Mount;
                    EngineCapsule cap = GetCapsuleCached(hm);
                    bool capUsable = IsCapsuleUsable(cap);
                    float cxp = 0f, cyp = 0f, czp = 0f, half = 0f;
                    if (capUsable)
                    {
                        cxp = (cap.P1.x + cap.P2.x) * 0.5f;
                        cyp = (cap.P1.y + cap.P2.y) * 0.5f;
                        czp = (cap.P1.z + cap.P2.z) * 0.5f;
                        half = (cap.P2 - cap.P1).Length * 0.5f;
                    }
                    float moved;
                    IsNotMoving(hm.Index, now, out moved);
                    hp.Cap = cap;
                    hp.CapUsable = capUsable;
                    hp.CapCenterX = cxp;
                    hp.CapCenterY = cyp;
                    hp.CapCenterZ = czp;
                    hp.CapHalf = half;
                    hp.Moved = moved;
                    _horseFrame[i] = hp;
                }

 // ② 两两配对（调试耗时仅在总开关开时计时；日志 10 s 限流且拼接在门控之后）
                bool debugDetect = MountModDebug.MasterEnabled;
                long detectStart = debugDetect ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                int frameCandidates = 0;
                int frameBroadPassed = 0;
                for (int i = 0; i < _horseFrame.Count; i++)
                {
                    HorseProbe pa = _horseFrame[i];
                    Agent ma = pa.Mount;

                    for (int j = i + 1; j < _horseFrame.Count; j++)
                    {
                        HorseProbe pb = _horseFrame[j];
                        Agent mb = pb.Mount;

 // ② 粗筛 + 基础量（位置 / 相对速度），都不做判定
                        float dx = pa.Pos.x - pb.Pos.x;
                        float dy = pa.Pos.y - pb.Pos.y;
                        float centerSq = dx * dx + dy * dy;
                        if (centerSq > HorseBroadPhaseRange * HorseBroadPhaseRange) continue;

                        _perfHorsePairs++;   // ⭐ 2026-10-17 性能量具：过 8m 粗筛的配对数
                        frameCandidates++;

                        int lo = ma.Index < mb.Index ? ma.Index : mb.Index;
                        int hi = ma.Index < mb.Index ? mb.Index : ma.Index;

 // ②.5 胶囊粗筛（ 性能）：胶囊中心距² ≤ (半径和 + 半长和 + NearMissMaxGap)²
 // 不满足 ⇒ 绝无接触 / 顶住 / 擦肩日志，跳过 SegmentSegmentDistance。
 // 回退口径（任一胶囊不可用）用中心距 > NearMissMaxGap 跳过。
                        bool broadPass;
                        if (pa.CapUsable && pb.CapUsable)
                        {
                            float cdx = pa.CapCenterX - pb.CapCenterX;
                            float cdy = pa.CapCenterY - pb.CapCenterY;
                            float cdz = pa.CapCenterZ - pb.CapCenterZ;
                            float capCenterSq = cdx * cdx + cdy * cdy + cdz * cdz;
                            float margin = pa.CapHalf + pb.CapHalf + NearMissMaxGap;
                            float limit = pa.Cap.Radius + pb.Cap.Radius + margin;
                            broadPass = capCenterSq <= limit * limit;
                        }
                        else
                        {
                            broadPass = centerSq <= NearMissMaxGap * NearMissMaxGap;
                        }
                        if (!broadPass)
                        {
 // 与旧版对"间距 > 3 m"的一侧等价：旧版此时会走 IsPinnedPair 的
 // _pinnedUntil 过期清理 / _pinStart 移除（马↔马 Push 是空操作），然后 continue。
                            long skipKey = ((long)lo << 32) | (uint)hi;
                            if (_pinnedUntil.Count > 0)
                            {
                                int until;
                                if (_pinnedUntil.TryGetValue(skipKey, out until))
                                {
                                    if (unchecked(now - until) < 0)
                                        continue;
                                    _pinnedUntil.Remove(skipKey);
                                }
                            }
                            if (_pinStart.Count > 0)
                                _pinStart.Remove(skipKey);
                            continue;
                        }
                        frameBroadPassed++;

                        float centerDist = (float)Math.Sqrt(centerSq);

 // 真·接近速度（m/s）= 相对速度在**两马连线**方向上的投影
 // ⚠️ 第一轮漏了 `/ centerDist` ⇒ 数值被距离放大（日志里出现过 234 m/s），
 // "接近 > 0" 这个门槛也因此形同虚设（并排骑行的队友也算"在靠近"）。
                        float relX = pa.Vel.x - pb.Vel.x;
                        float relY = pa.Vel.y - pb.Vel.y;
                        float closing = (centerDist > 0.001f)
                            ? -(dx * relX + dy * relY) / centerDist
                            : (float)Math.Sqrt(relX * relX + relY * relY);

 // ④ **距离（表面间距）** —— 用本帧预计算的胶囊/可用性，配对循环不再重复取胶囊
 // 并保留 的顺序：先算接触（含顶住路径），再走速度门槛。
                        float gap;
                        bool gapFromCapsule;
                        bool contacted;
                        if (pa.CapUsable && pb.CapUsable)
                        {
                            float seg = SegmentSegmentDistance(pa.Cap.P1, pa.Cap.P2, pb.Cap.P1, pb.Cap.P2);
                            gap = seg - pa.Cap.Radius - pb.Cap.Radius;
                            gapFromCapsule = true;
                            contacted = gap <= HorseSurfaceGap;
                        }
                        else
                        {
                            gap = centerDist;
                            gapFromCapsule = false;
                            contacted = centerDist <= HorseFallbackCenterDistance;
                        }
                        if (contacted) _perfHorseContacts++;   // ⭐ 2026-10-17 性能量具

 // ⭐⭐ 维护者要求：「两马顶住直接取消判定，互相穿过模型」
 // ⚠️ 它**独立于速度门槛**：用自己的接触阈值（`PinnedContactGap`）
 // + **窗口位移**判据（"真的动不了"，见 `IsPinnedPair`）。
 // 性能：窗口位移已按马预计算，这里按 lo/hi 传入。
                        float movedLo = (lo == ma.Index) ? pa.Moved : pb.Moved;
                        float movedHi = (lo == ma.Index) ? pb.Moved : pa.Moved;
                        if (IsPinnedPair(lo, hi, gap, gapFromCapsule, now, false, -1, true, movedLo, movedHi))
                            continue;

 // ③ **检测门槛：至少一方在冲**（维护者 定的口径）。
 // ⚠️ 不能用「相对接近速度」当检测门槛：两马**顶住**时相对速度天然归零，
 // 而"撞在一起"恰恰就是顶住 —— 实测贴在一起时一方还有 7~8 m/s 在冲，
 // 相对接近速度却只有 2.0（正好卡在门槛线上），低于门槛的场景在日志里
 // **一条都不存在**（= 完全盲区）。这也是"只有侧边有效"的根因：
 // 侧撞是**横向切进去**的，连线方向的相对速度恒等于撞者自己的速度。
 // 性能：每匹马的 RawChargeLimit / Speed 已预计算；
 // 取法等价于 GetChargeSpeedLimit（min 后 >100 才兜底 4.3）。
                        float rawLimit = (pa.RawChargeLimit < pb.RawChargeLimit) ? pa.RawChargeLimit : pb.RawChargeLimit;
                        float speedLimit = (rawLimit > 100f) ? VanillaChargeSpeedLimit : rawLimit;
                        float fastest = (pa.Speed > pb.Speed) ? pa.Speed : pb.Speed;
                        if (fastest < speedLimit) continue;

 // ⑤ **真接触**？（`contacted` 已在上方算好 ⇒ 这里只判它）
                        if (!contacted)
                        {
 // ⭐ **擦肩诊断**（`LogInfo` ⇒ 永远输出；1 秒节流）
 // "在冲、但没挨上"是**唯一**能看到阈值够不够的地方 ——
 // 否则"没触发"与"根本没靠近"在日志里完全同形（第一轮吃过的亏）。
 // ⚠️：从"每场只记首次"改成**每秒最多一条**（且只在够近时才记）——
 // 上一次只记首次，拿到的是"6.00 米"这种没信息量的样本，
 // 而真正想知道的是**最接近时差多少** ⇒ 要的是分布，不是首例。
                            if (gap < NearMissMaxGap && unchecked(now - _lastNearMissTick) >= NearMissLogIntervalMs)
                            {
                                _lastNearMissTick = now;
                                MountModSubModule.LogInfo(string.Format(
                                    "[{0}] 擦肩（没挨上）：马 #{1} ↔ 马 #{2}，{3} {4:F2} m（阈值 {5:F2}），中心 {6:F2} m，接近速度 {7:F2} m/s",
                                    HorseTag, ma.Index, mb.Index,
                                    gapFromCapsule ? "表面间距" : "中心距离", gap,
                                    gapFromCapsule ? HorseSurfaceGap : HorseFallbackCenterDistance,
                                    centerDist, closing));
                            }
                            continue;
                        }

 // ⭐ 碰撞箱视图：**判定触发信号** —— 在这一对马上画一条**红实线**。
 // ⚠️ 维护者定案「绿圈撞上才是真的撞击」⇒ 红圈已删，触发信号改由这条线承担：
 // **看到红实线 = 这一对此刻真的被判成撞上**（等价于两条绿轮廓相交）。
                        if (MountModSettings.CollisionViewCached)
                        {
                            EngineScene viewScene = (Mission.Current != null) ? Mission.Current.Scene : null;
                            if (viewScene != null)
                            {
                                Vec3 from = ma.Position;
                                Vec3 to = mb.Position;
                                uint trigger = new Color(1f, 0.2f, 0.2f).ToUnsignedInteger();
                                DebugExtensions.RenderDebugLineOnTerrain(viewScene,
                                    new Vec3(from.x, from.y, from.z + 1.2f),
                                    new Vec3(to.x - from.x, to.y - from.y, 0f),
                                    trigger, false, 0f, false, 1f);
                            }
                        }

 // ⑤ 同一对马冷却内只通知一次
                        long key = ((long)lo << 32) | (uint)hi;
                        int last;
                        if (_horsePairCooldown.TryGetValue(key, out last) && now - last < HorsePairCooldownMs)
                            continue;
                        _horsePairCooldown[key] = now;

 // ⑥ 双方都补惯性（真马对撞是两败俱伤）
 // 方向 = 沿**两马连线**互相推开。
 // ⚠️ 第一轮沿"各自的前进方向"推 ⇒ 对冲时两匹马力方向互指、互相顶住
 // ⇒ 看起来"撞了没反应"（维护者反馈的另一半原因）。
                        Vec3 sepA = new Vec3(pa.Pos.x - pb.Pos.x, pa.Pos.y - pb.Pos.y, 0f);
                        Vec3 sepB = new Vec3(-sepA.x, -sepA.y, 0f);
                        if (sepA.LengthSquared > 1e-6f)
                        {
                            sepA = sepA.NormalizedCopy();
                            sepB = sepB.NormalizedCopy();
                        }

 // ⚠️ 玩家排除沿用 安全线，由「对玩家坐骑生效」开关决定（默认排除）。
                        bool inertiaOn = MountModSettings.HorseVsHorseOn;
                        bool allowPlayer = MountModSettings.ApplyToPlayerMountCached;

 // ⭐ 第五轮：**按动量守恒算速度增量**（见文件里「碰撞响应」那段）
 // 质量：维护者明确「可简化计算，默认马匹都一样」⇒ 从公式里约掉，
 // 剩下 **两边各拿大小相同、方向相反的一份 Δv**（= 守恒的充要条件）。
 // ⚠️ 两边**必须用同一个 dv** —— 给两边不同力度就不再守恒。
 // ⚠️ 由"接近速度"决定而不是固定值：撞得越猛传得越多；贴近顶住时 dv≈0（物理正确）。
                        float dv = 0f;       // 本对马各自获得的速度增量（m/s）
                        float dvMomentum = 0f;   // 其中"动量守恒分量"（只为日志分辨是谁在起作用）
                        float dvContact = 0f;    // 其中"接触分离分量"（同上）
                        if (inertiaOn)
                        {
 // 「马匹互撞强度」现在是**倍率**（滑块 = HorseBoostReference ⇒ 1.0 倍）
                            float scale = MountModSettings.HorseVsHorseBoostCached / HorseBoostReference;

 // ① 动量守恒分量：撞得越猛传得越多（维护者 指定）
                            dvMomentum = (1f + HorseRestitution) * 0.5f * closing * scale;
                            if (dvMomentum < 0f) dvMomentum = 0f;

 // ② ⭐ 接触分离分量（ 维护者：「胶囊撞到一起就是碰撞」）：
 // **只要胶囊真贴上了就给**，与接近速度无关 ⇒ 专治"顶住推不动"。
 // ⚠️ 与 ① 用**同一个值发给两边** ⇒ 动量守恒不被破坏。
 // ⚠️⚠️ 维护者定：**强度只放大"真撞"的动量分量，不放大分离分量**
 // —— 旧版是 `HorseContactSeparationSpeed * scale`，维护者把强度调到 20.6 时
 // 贴住的马每 700 ms 被弹 2.06 m/s（互相弹开→挤回→再弹开）⇒ 马群抖动、卡。
                            bool touching = gapFromCapsule && gap <= HorseContactTouchGap;
                            if (touching) dvContact = HorseContactSeparationSpeed;

                            dv = dvMomentum + dvContact;
                            if (dv > HorseMaxDeltaV) dv = HorseMaxDeltaV;
                            if (dv < 0f) dv = 0f;
                        }

                        if (inertiaOn && dv > 0f)
                        {
 // ⚠️：**两匹马都要允许、且都要有本秒预算，才施加** ——
 // ① 「对玩家坐骑生效」关了时，玩家马对应的那一份不能只推 AI 那边
 // （只推一边 = 不守恒）⇒ 干脆两边都不施加；
 // ② 预算见 `HorseMaxDeltaVPerSecond` 的注释（防"反复被撞 ⇒ 速度失控"）。
                            bool aAllowed = allowPlayer || !IsPlayerHorse(ma.Index);
                            bool bAllowed = allowPlayer || !IsPlayerHorse(mb.Index);

                            if (aAllowed && bAllowed && TrySpendDv(ma.Index, mb.Index, dv, now))
                            {
 // `AddAcceleration` 是**加速度** ⇒ 换算成"在 300ms 窗口里累积出 dv"
                                float accel = dv / (BoostDurationMs / 1000f);
                                AddBoost(ma.Index, now, accel, sepA);
                                AddBoost(mb.Index, now, accel, sepB);
                            }

 // ⭐「我跑到了」的正面证据：每场战斗第一次用 LogInfo（不受调试开关控制）
 // ⚠️ 带上量具（间距 / 中心距 / 接近速度 / 门槛 / Δv）—— 只有"已生效"三个字时，
 // "真撞上了"与"误判了一对挨着的马"在日志里**完全同形**（第一轮的教训）。
                            if (aAllowed && bAllowed && !_inertiaFirstLogged)
                            {
                                _inertiaFirstLogged = true;
                                MountModSubModule.LogInfo(string.Format(
                                    "[{0}] 惯性已生效（本场首次）：马 #{1} ↔ 马 #{2}，各得速度增量 Δv {3:F2} m/s（动量守恒分量 {9:F2} + 接触分离 {10:F2}，方向相反），{4} {5:F2} m（阈值 {6:F2}），接近速度 {7:F2} m/s，门槛 {8:F2}",
                                    HorseTag, ma.Index, mb.Index, dv,
                                    gapFromCapsule ? "表面间距" : "中心距离", gap,
                                    gapFromCapsule ? HorseSurfaceGap : HorseFallbackCenterDistance,
                                    closing, speedLimit, dvMomentum, dvContact));
                            }
                        }

 // ⭐ 碰撞伤害（**只给敌人**；友军只吃惯性、不掉血）
 // ⚠️ 第四轮：伤害**仍按相对接近速度**（维护者原话"伤害还是按相对来"）
 // ⇒ 两马顶住推挤（相对速度趋 0）时**只推不扣**；检测门槛已放宽到"至少一方在冲"，
 // 所以这里再判一次 `closing`，两者是**不同的口径**，别合并。
                        bool damageByRelative = (closing >= speedLimit);
                        if (MountModSettings.HorseVsHorseDamageOn && damageByRelative)
                        {
                            ApplyHorseCollisionDamage(ma, mb, closing);
                            ApplyHorseCollisionDamage(mb, ma, closing);
                        }

 // ⚠️ 性能：**门控必须在拼串之前** —— 旧版先 string.Format 再进门面，
 // 调试开关关着也照样分配字符串（一点没省）。
                        if (MountModDebug.MasterEnabled)
                            MountModDebug.Log(HorseTag, string.Format(
                                "马↔马 相撞：马 {0}（{1:F1}）↔ 马 {2}（{3:F1}）｜{4} {5:F2} m｜中心 {6:F2} m｜接近 {7:F2} m/s（门槛 {8:F2}）｜Δv {9:F2} m/s｜伤害 {10}",
                                ma.Index, pa.Speed, mb.Index, pb.Speed,
                                gapFromCapsule ? "表面间距" : "中心距离", gap, centerDist, closing, speedLimit,
                                dv,
                                !MountModSettings.HorseVsHorseDamageOn ? "关"
                                    : (damageByRelative ? MountModSettings.HorseVsHorseDamageCached.ToString() : "相对速度不够（只推不扣）")));
                    }
                }

 // 冷却表清理：**只淘汰已过期的键**。
 // ⚠️ 第四轮修 bug：以前是 `Count > 512` 就**整体 Clear** ⇒
 // 大混战里表一满，**所有马对的冷却瞬间失效** ⇒ 同一对马每帧都在触发
 // （实测那一场 23.6% 的连续记录间隔 < 700ms，最小 7ms ⇒ 等于没有冷却）。
                if (_horsePairCooldown.Count > 512)
                {
                    List<long> stale = null;
                    foreach (KeyValuePair<long, int> kv in _horsePairCooldown)
                    {
                        if (unchecked(now - kv.Value) >= HorsePairCooldownMs)
                        {
                            if (stale == null) stale = new List<long>(64);
                            stale.Add(kv.Key);
                        }
                    }
                    if (stale != null)
                    {
                        for (int i = 0; i < stale.Count; i++)
                            _horsePairCooldown.Remove(stale[i]);
                    }
                }

 // ③ 调试耗时日志（受调试总开关门控；先门控/限流，再拼串；10 s 一条）
                if (debugDetect)
                {
                    long detectEnd = System.Diagnostics.Stopwatch.GetTimestamp();
                    double elapsedMs = (detectEnd - detectStart) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                    if (_lastHorseDetectDebugTick == 0
                        || unchecked(now - _lastHorseDetectDebugTick) >= 10000)
                    {
                        _lastHorseDetectDebugTick = now;
                        MountModDebug.Log("冲锋检测", string.Format(
                            "耗时 {0:F2} ms｜马 {1}｜候选对 {2}｜粗筛过 {3}",
                            elapsedMs, _horseFrame.Count, frameCandidates, frameBroadPassed));
                    }
                }
            }
            catch (Exception ex)
            {
                LogThrottledFail("马↔马检测异常: " + ex.Message);
            }
        }

 // ── 碰撞胶囊（ 第四轮：判定「真接触」的口径）─────────────────
 //
 // 【为什么必须用它】「中心点距离」**不反映"碰没碰到"**：引擎并不阻止两马互相靠近
 // （实测中心能到 0.74 米，两马可以深度交叠），所以拿中心距离当阈值时，
 // 触发时刻永远是"刚进窗口"那一瞬 —— 比真接触**早**，看起来就是"隔空撞击"
 // （实测：产生伤害的撞击里，距离压在窗口上沿那一档最多，1026 条）。
 // `Agent.CollisionCapsule`（`Agent.cs:961`）拿到的正是**引擎自己的碰撞形状**
 // （`CapsuleData` = P1 / P2 两端点 + Radius）⇒ 它的**表面间距**才代表"挨上了没有"，
 // 且与相对方位无关（侧撞 / 正对 / 追尾同一个口径）。

 /// <summary>取马的碰撞胶囊（帧内缓存；`CollisionCapsule` 是一次 native 调用）。</summary>
        private static EngineCapsule GetCapsuleCached(Agent mount)
        {
            if (mount == null)
                return default(EngineCapsule);

            EngineCapsule cap;
            if (_capsuleCache.TryGetValue(mount.Index, out cap))
                return cap;

            cap = mount.CollisionCapsule;
            _capsuleCache[mount.Index] = cap;

 // ⭐ 每场第一次：把胶囊的真实形状打出来
 // （正面证据 —— 否则"胶囊没用上 / 是空的"在日志里完全看不见；
 // 它同时也是**定 `HorseSurfaceGap` 的唯一依据**）
            if (!_capsuleProbeLogged)
            {
                _capsuleProbeLogged = true;
                float axis = (cap.P2 - cap.P1).Length;
                MountModSubModule.LogInfo(string.Format(
                    "[{0}] 碰撞胶囊探针（本场首次）：马 #{1} 半径 {2:F2}，主轴 {3:F2},{4:F2},{5:F2} → {6:F2},{7:F2},{8:F2}，轴长 {9:F2}",
                    HorseTag, mount.Index, cap.Radius,
                    cap.P1.x, cap.P1.y, cap.P1.z, cap.P2.x, cap.P2.y, cap.P2.z, axis));
            }

            return cap;
        }

 /// <summary>
 /// 两匹马是否**真的挨上了**。
 /// 主口径 = 碰撞胶囊的**表面间距** ≤ `HorseSurfaceGap`（≤ 0 = 已经相交）；
 /// 退化保护 = 拿不到有效胶囊时退回**中心点距离** ≤ `HorseFallbackCenterDistance`
 /// ⇒ 这一条失效只降精度，功能**不会被静默废掉**，也不会静默变严。
 /// </summary>
 /// <param name="metric">实际量到的值（日志用；含义随 <paramref name="usedCapsule"/> 变化）。</param>
 /// <param name="usedCapsule">true = 上面的值是"胶囊表面间距"，false = 是"中心点距离"。</param>
        private static bool IsHorseContact(Agent ma, Agent mb, Vec3 pa, Vec3 pb, float centerDist,
            out float metric, out bool usedCapsule)
        {
            metric = centerDist;
            usedCapsule = false;
            if (ma == null || mb == null)
                return false;

            EngineCapsule ca = GetCapsuleCached(ma);
            EngineCapsule cb = GetCapsuleCached(mb);

            if (IsCapsuleUsable(ca) && IsCapsuleUsable(cb))
            {
                float seg = SegmentSegmentDistance(ca.P1, ca.P2, cb.P1, cb.P2);
                metric = seg - ca.Radius - cb.Radius;
                usedCapsule = true;
                return metric <= HorseSurfaceGap;
            }

            metric = centerDist;
            usedCapsule = false;
            return centerDist <= HorseFallbackCenterDistance;
        }

 /// <summary>
 /// 【马挤步兵专用】马与步兵是否"贴上了" —— 用**顶住**的接触阈值（`PinnedContactGap`），
 /// ⚠️ 与"真撞"的 `HorseSurfaceGap = 0` **刻意分开**（卡住多是"贴着但没真相交"，实测 0.10~0.43 m）。
 /// </summary>
        private static bool IsHorseFootContact(Agent horse, Agent foot, Vec3 hp, Vec3 fp, float centerDist,
            out float metric, out bool usedCapsule)
        {
            metric = centerDist;
            usedCapsule = false;
            if (horse == null || foot == null)
                return false;

            EngineCapsule ch = GetCapsuleCached(horse);
            EngineCapsule cf = GetCapsuleCached(foot);

            if (IsCapsuleUsable(ch) && IsCapsuleUsable(cf))
            {
                float seg = SegmentSegmentDistance(ch.P1, ch.P2, cf.P1, cf.P2);
                metric = seg - ch.Radius - cf.Radius;
                usedCapsule = true;
                return metric <= PinnedContactGap;
            }

            metric = centerDist;
            usedCapsule = false;
            return centerDist <= PinnedContactGapFallback;
        }

 /// <summary>
 /// ⭐ **马 ↔ 同队步兵**的"卡住 ⇒ 虚化"（ 第三版）。
 ///
 /// 【起因】维护者实测反馈：「骑兵虚化确实有，不过**自己人挤自己人没有加入**」
 /// —— 追问后确认含义 = **骑兵 ↔ 自己方步兵**（马挤步兵）。
 ///
 /// 【为什么不直接沿用 `DetectHorseVsHorse`】那一条是"马↔马 互撞"的判定
 /// （要算动量、伤害、冷却、分桶），而**马↔步兵之间本来就没有任何判定**（不推不扣）
 /// ⇒ 这里**只需要"卡住就虚化"**这一件事。
 /// 【口径】
 /// · ⭐ **只做同队**（`horse.RiderAgent.Team == foot.Team`）：正合"自己人挤自己人"；
 /// 也**避免"敌马挤我步兵"被虚化** ⇒ 那等于让我方步兵直接穿过敌方骑兵，会影响战斗平衡。
 /// · 复用 `IsPinnedPair`：接触阈值 + **窗口位移**判"真的动不了" + 400 ms 持续 + 3 秒忽略窗口
 /// （它的返回值这里不用 —— 马↔步兵本来就不推不扣，**要的只是它内部的虚化动作**）。
 /// · 虚化对象 = **更不动的那一方**（被马压住的通常正是步兵）。
 /// ⚠️ 粗筛：先用平面距离（`HorseFootPairRange`）过一遍，再算贵的胶囊距离。
 /// </summary>
        private static void DetectHorseVsFriendlyInfantry()
        {
            try
            {
                if (_horseFrame.Count == 0 || _footFrame.Count == 0)
                    return;

                int now = Environment.TickCount;
                BuildFootGrid();

                for (int i = 0; i < _horseFrame.Count; i++)
                {
                    HorseProbe hp = _horseFrame[i];
                    Agent horse = hp.Mount;
                    Agent rider = horse.RiderAgent;
                    if (rider == null || rider.Team == null) continue;
                    int teamId = rider.Team.TeamIndex;
                    int hgx = (int)Math.Floor(hp.Pos.x / HorseFootPairRange);
                    int hgy = (int)Math.Floor(hp.Pos.y / HorseFootPairRange);

  // 只查同队、相邻 3×3 格（格宽 = 粗筛半径 3.5m；超出 3.5m 的步兵马不可能命中）
                    for (int gx = hgx - 1; gx <= hgx + 1; gx++)
                    {
                        for (int gy = hgy - 1; gy <= hgy + 1; gy++)
                        {
                            List<int> bucket;
                            if (!_footGrid.TryGetValue(FootCellKey(teamId, gx, gy), out bucket) || bucket == null)
                                continue;
                            for (int k = 0; k < bucket.Count; k++)
                            {
                                FootProbe fp = _footFrame[bucket[k]];
                                Agent foot = fp.Foot;

  // 粗筛（平面距离）；同队已由桶键保证
                                float dx = hp.Pos.x - fp.Pos.x;
                                float dy = hp.Pos.y - fp.Pos.y;
                                float d2 = dx * dx + dy * dy;
                                if (d2 > HorseFootPairRangeSq) continue;

                                _perfFootPairs++;
                                float gap;
                                bool gapFromCapsule;
                                if (!IsHorseFootContact(horse, foot, hp.Pos, fp.Pos, (float)Math.Sqrt(d2),
                                        out gap, out gapFromCapsule))
                                    continue;

                                _perfFootCandidates++;
                                int lo = horse.Index < foot.Index ? horse.Index : foot.Index;
                                int hi = horse.Index < foot.Index ? foot.Index : horse.Index;
                                IsPinnedPair(lo, hi, gap, gapFromCapsule, now, true, horse.Index);
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                LogThrottledFail("马挤步兵检测异常: " + ex.Message);
            }
        }

        private static bool IsCapsuleUsable(EngineCapsule c)
        {
            if (c.Radius <= 0.001f)
                return false;
 // 两端点都在原点 ⇒ 引擎没填（而不是"马真的站在世界原点"）
            if (c.P1.LengthSquared + c.P2.LengthSquared <= 1e-6f)
                return false;
            return true;
        }

 /// <summary>
 /// 两条线段之间的最短距离（Ericson《Real-Time Collision Detection》5.1.9 的标准算法）。
 /// 胶囊 = 线段 + 半径 ⇒ 先算两轴线的最近距离，再减掉两个半径就是"表面间距"。
 /// </summary>
        private static float SegmentSegmentDistance(Vec3 p1, Vec3 q1, Vec3 p2, Vec3 q2)
        {
            const float kEps = 1e-06f;

            Vec3 d1 = q1 - p1;
            Vec3 d2 = q2 - p2;
            Vec3 r = p1 - p2;
            float a = Vec3.DotProduct(d1, d1);
            float e = Vec3.DotProduct(d2, d2);
            float f = Vec3.DotProduct(d2, r);
            float s;
            float t;

            if (a <= kEps && e <= kEps)
                return r.Length;                      // 两条线段都退化成点

            if (a <= kEps)
            {
                s = 0f;
                t = Clamp01(f / e);
            }
            else
            {
                float c = Vec3.DotProduct(d1, r);
                if (e <= kEps)
                {
                    t = 0f;
                    s = Clamp01(-c / a);
                }
                else
                {
                    float b = Vec3.DotProduct(d1, d2);
                    float denom = a * e - b * b;
                    s = (denom > kEps) ? Clamp01((b * f - c * e) / denom) : 0f;
                    t = (b * s + f) / e;
                    if (t < 0f)
                    {
                        t = 0f;
                        s = Clamp01(-c / a);
                    }
                    else if (t > 1f)
                    {
                        t = 1f;
                        s = Clamp01((b - c) / a);
                    }
                }
            }

            Vec3 c1 = p1 + d1 * s;
            Vec3 c2 = p2 + d2 * t;
            return (c1 - c2).Length;
        }

        private static float Clamp01(float v)
        {
            if (v < 0f) return 0f;
            if (v > 1f) return 1f;
            return v;
        }

 // ── 撞击速度门槛（ 第三轮：直接沿用原生那个值）────────────────

 /// <summary>
 /// 马↔马 的撞击速度门槛 —— **直接用原生那个值**，不自己另立一个数。
 ///
 /// 【原生事实（已核，改前必须复核）】
 /// · `Monster.RelativeSpeedLimitForCharge` 是 **`public float { get; private set; }`**
 /// （`Monster.cs:84`）⇒ **直接读即可，不需要反射**；
 /// · XML 读入在 `Monster.cs:489`，**未配置时默认 `float.MaxValue`**（`:484`）
 /// —— 人类等怪物就是这种（所以不能盲取，否则门槛永远是"撞不上"）；
 /// · 原版 `horse` 的值 = **4.3**（`Native\ModuleData\monsters.xml:181`）；
 /// · ⭐ 这个值**正是** MCM「冲锋判定速度门槛」在改的那一个
 /// （`MountModNativeParamOverride.ApplyChargeThreshold`，兜底常量同名）
 /// ⇒ **一个滑块同时管「原生马撞人」与「马↔马」两处，口径统一**。
 ///
 /// 取两匹马中**较小**的那个；两边都没配过（大得离谱）时退回原版 4.3。
 /// </summary>
        private static float GetChargeSpeedLimit(Agent ma, Agent mb)
        {
            float limitA = (ma != null && ma.Monster != null) ? ma.Monster.RelativeSpeedLimitForCharge : float.MaxValue;
            float limitB = (mb != null && mb.Monster != null) ? mb.Monster.RelativeSpeedLimitForCharge : float.MaxValue;
            float limit = (limitA < limitB) ? limitA : limitB;

 // 未配置 = float.MaxValue ⇒ 兜底到原版马的值
            if (limit > 100f)
                limit = VanillaChargeSpeedLimit;

            return limit;
        }

 // ── 马 ↔ 马 碰撞伤害──────────────────────────────

 /// <summary>
 /// 马 ↔ 马 碰撞伤害：给 `victimHorse` 结算一次伤害，**来源记在 `attackerHorse` 头上**。
 ///
 /// 【为什么能走原生】`Agent.RegisterBlow(Blow, in AttackCollisionData)` 是 **public**
 /// （`Agent.cs:4679`），内部直接调私有 `HandleBlow`（`:5426`）—— 而 `HandleBlow`
 /// 正是**拿 `blow.InflictedDamage` 扣血**的（`:5457 min(InflictedDamage, health)` → `:5467`），
 /// 血量低于 1 就 `Die(b, KillInfo.Invalid)`（`:5486`）
 /// ⇒ **击杀统计 / 尸体 / 音效全部走原生**，我们不需要自己碰 `Health`。
 /// ⚠️ 它**不重算伤害**（伤害就是我们写进 `InflictedDamage` 的值）。
 ///
 /// 【Blow 怎么构造】照原生模板逐字对标，不自创：
 /// · `Mission.KillAgentsOnEntity`（`Mission.cs:6170-6177`）
 /// · SandBox 的 `WoundAllEnemiesCheat.KillAgent`（`03_SandBox\Sandbox\WoundAllEnemiesCheat.cs:38-51`）
 /// ⚠️ `AttackCollisionData.GetAttackCollisionDataForDebugPurpose(...)` 是 **public static 工厂**
 /// （`AttackCollisionData.cs:223`）⇒ 不需要反射、也不需要自己拼结构体。
 /// ⚠️ 该工厂的第 7 个 float 位就是 `ChargeVelocity`，模板里传 `0f`
 /// ⇒ `IsHorseCharge = false`（`AttackCollisionData.cs:102`）
 /// ⇒ **不会被我们自己的击退补丁二次放大**（那条补丁只认 `IsHorseCharge`）。
 ///
 /// 【友军保护】判据用原生同款 `Agent.IsEnemyOf`（`Agent.cs:3402`）：不是敌人就整条不做
 /// ⇒ **友军相撞只吃惯性、不掉血**（维护者 的明确要求）。
 /// 【无敌保护】`CurrentMortalityState == Invulnerable` 跳过（与原生 `ChargeDamageCallback` 同款）。
 /// </summary>
        private static void ApplyHorseCollisionDamage(Agent attackerHorse, Agent victimHorse, float closing)
        {
            try
            {
                if (attackerHorse == null || victimHorse == null || attackerHorse == victimHorse)
                    return;
                if (!IsSameLiveAgent(attackerHorse) || !IsSameLiveAgent(victimHorse))
                    return;
                if (attackerHorse.Monster == null || victimHorse.Monster == null)
                    return;

 // ⭐ 友军：只给惯性、不给伤害（原生判据，不自创）
                if (!attackerHorse.IsEnemyOf(victimHorse))
                    return;

                if (victimHorse.CurrentMortalityState == Agent.MortalityState.Invulnerable)
                    return;

                int damage = MountModSettings.HorseVsHorseDamageCached;
                if (damage <= 0)
                    return;

                Blow blow = new Blow(attackerHorse.Index);
                blow.DamageType = DamageTypes.Blunt;
                blow.BoneIndex = victimHorse.Monster.HeadLookDirectionBoneIndex;
                blow.GlobalPosition = victimHorse.Position;
                blow.GlobalPosition.z += victimHorse.GetEyeGlobalHeight();
 // BaseMagnitude 只管原生那侧的冲击表现（尸体飞散），托管层只写不读；
 // 与伤害解耦（伤害只看 InflictedDamage），随伤害值等比缩放即可。
                blow.BaseMagnitude = damage * 10f;
                blow.WeaponRecord.FillAsMeleeBlow(null, null, -1, -1);
                blow.InflictedDamage = damage;
                blow.SwingDirection = victimHorse.LookDirection;
                blow.Direction = blow.SwingDirection;
                blow.DamageCalculated = true;

                sbyte attackerBone = attackerHorse.Monster.MainHandItemBoneIndex;
                AttackCollisionData collisionData = AttackCollisionData.GetAttackCollisionDataForDebugPurpose(
                    _attackBlockedWithShield: false,
                    _correctSideShieldBlock: false,
                    _isAlternativeAttack: false,
                    _isColliderAgent: true,
                    _collidedWithShieldOnBack: false,
                    _isMissile: false,
                    _isMissileBlockedWithWeapon: false,
                    _missileHasPhysics: false,
                    _entityExists: false,
                    _thrustTipHit: false,
                    _missileGoneUnderWater: false,
                    _missileGoneOutOfBorder: false,
                    CombatCollisionResult.StrikeAgent,
                    -1,
                    0,
                    2,
                    blow.BoneIndex,
                    BoneBodyPartType.Head,
                    attackerBone,
                    Agent.UsageDirection.AttackLeft,
                    -1,
                    CombatHitResultFlags.NormalHit,
                    0.5f, 1f, 0f, 0f, 0f, 0f, 0f, 0f,
                    Vec3.Up, blow.Direction, blow.GlobalPosition,
                    Vec3.Zero, Vec3.Zero, victimHorse.Velocity, Vec3.Up);

                victimHorse.RegisterBlow(blow, in collisionData);

                LogDamageApplied(attackerHorse.Index, victimHorse.Index, damage, closing,
                    IsSameLiveAgent(victimHorse) ? victimHorse.Health : -1f);
            }
            catch (Exception ex)
            {
                LogThrottledFail("马↔马 伤害异常: " + ex.Message);
            }
        }

 /// <summary>
 /// 「伤害真的执行了」的正面证据。
 /// ⭐ 铁律：新增关键分支**必须有**「我跑到了」的日志 —— 否则"没执行"与"执行了但没生效"
 /// 在日志里完全同形。这里每场战斗**第一次**用 `LogInfo`（不受调试开关控制、永远输出），
 /// 之后走 `MountModDebug.Log`（受开关 + 节流），避免大混战刷屏。
 /// </summary>
        private static void LogDamageApplied(int attackerIndex, int victimIndex, int damage, float closing, float victimHealthAfter)
        {
            string healthText = (victimHealthAfter >= 0f) ? victimHealthAfter.ToString("F1") : "n/a";

            if (!_damageFirstLogged)
            {
                _damageFirstLogged = true;
                MountModSubModule.LogInfo(string.Format(
                    "[{0}] 伤害已生效（本场首次）：马 #{1} → 马 #{2}，扣血 {3}，接近速度 {4:F2} m/s，受方剩余血量 {5}",
                    HorseTag, attackerIndex, victimIndex, damage, closing, healthText));
            }

            if (MountModDebug.MasterEnabled)   // ⚠️ 2026-10-17：门控在拼串之前
                MountModDebug.Log(HorseTag, string.Format(
                    "伤害：马 #{0} → 马 #{1}，扣血 {2}（接近 {3:F2} m/s，受方剩余 {4}）",
                    attackerIndex, victimIndex, damage, closing, healthText));
        }

 /// <summary>
 /// 【】**碰撞箱视图**（MCM 开发者选项「碰撞箱视图」，默认关）——
 /// 在每匹马脚下画出「引擎看到的形状」与「判定触发信号」：
 /// · **绿轮廓** = 引擎碰撞胶囊本身（**两个端球圆 + 两条公切线 + 轴线**；
 /// 半径 `cap.Radius`，圆心 = 轴两端 `P1/P2`）
 /// ⇒ ⭐ **两条绿轮廓相交 ⟺ 胶囊真的相交 ⟺ 我们判"撞上了"**
 /// （ 维护者定案：「**绿圈撞上才是真的撞击**」⇒ 判定阈值已收到 **0**，
 /// 原先那条"人为膨胀出来的红圈"**已删除**）
 /// · **红实线** = 本帧**判定触发**的那一对马（画在两马中心之间，见 `DetectHorseVsHorse`）
 ///
 /// 【为什么用 `DebugExtensions`】它是 `TaleWorlds.MountAndBlade` 里的 **public static** 包装
 /// （`DebugExtensions.cs:6`），底层走 native 渲染（`MBAPI.IMBDebugExtensions`）
 /// ⇒ **不需要反射、也不需要拿 native 指针**。
 /// ⛔ 别用 `Debug.DebugManager.RenderDebugSphere / RenderDebugLine` ——
 /// 游戏内的实现类 `MBDebugManager`（`MBDebugManager.cs:69-87`）里那几个方法
 /// **全是空函数体 `{}`**，调用它什么都不会画（Launcher 那份也是空的）。
 /// ⚠️ 性能：每匹马 5 个图元 ⇒ 只画玩家附近 `CollisionViewRange` 米内、且最多
 /// `CollisionViewMaxHorses` 匹（大混战里不至于拖帧）。
 /// </summary>
 /// <summary>
 /// 【 维护者要求】「两马**顶住**直接取消判定，互相穿过模型」。
 ///
 /// 【判定】顺序必须是**先确认已接触**（调用方在 `IsHorseContact` 通过之后才调它），再看：
 /// ① 双方速度都 ≤ `PinnedSpeedLimit`（有一方在冲就不算顶住）；
 /// ② 这种"低速接触"持续 ≥ `PinnedHoldMs`（防把一次擦肩误判成顶住）。
 /// 【效果】认定为顶住后，这一对马进入 `PinnedReleaseMs` 的**完全忽略窗口**
 /// —— 期间**不推、不扣血、不记冷却**（= 我们对它们彻底撒手）。
 /// 【为什么这样就能"穿过去"】引擎**本来就不阻止**两马互相交叠（实测中心能到 **0.74 米**），
 /// "卡住"很可能正是**我们自己反复干涉**造成的（每帧判定→推→刷窗口）⇒ 停掉干涉，它们自己就错开了。
 /// ⚠️ 托管层**没有**任何"关掉两个 agent 之间碰撞"的 API（已查证：`Agent` 上碰撞相关成员全只读）
 /// ⇒ 这是能做到的、最接近"穿模"的实现。
 /// ⚠️ 两张表都要**淘汰过期键**（别用"超限就整体 Clear"—— 那会一次性解除所有限制，本项目吃过一次亏）。
 /// </summary>
        private static bool IsPinnedPair(int lo, int hi, float gap, bool gapFromCapsule, int now, bool horseVsFoot,
            int ghostIndexOverride = -1, bool hasPrecomputedMove = false, float preMovedLo = -1f, float preMovedHi = -1f)
        {
            long key = ((long)lo << 32) | (uint)hi;

 // ① 忽略窗口内 ⇒ **不再重复判定/扣血，但照旧持续推**（第十八版改动，见 `UnstickRepeatMs`）
 // ⛔ 旧版这里是 `return true`（连推都跳过）⇒ pid 8936 实证：被钉死的马
 // 「判定成功 → 撒手 3 秒 → 再判定 → 再撒手」，**永远在撒手**，什么也没发生。
            int until;
            if (_pinnedUntil.TryGetValue(key, out until))
            {
                if (unchecked(now - until) < 0)
                {
                    PushUnstickIfDue(key, lo, hi, horseVsFoot, now);
                    return true;
                }
                _pinnedUntil.Remove(key);
            }

 // ② **接触**？—— 用**顶住自己的阈值**（真撞那个 0 见上方注释：卡住多是"贴着但没真相交"）
            float gapLimit = gapFromCapsule ? PinnedContactGap : PinnedContactGapFallback;
            if (gap > gapLimit)
            {
                _pinStart.Remove(key);
                return false;
            }

 // ③ **动不了**？—— 用窗口位移，**不看瞬时速度**（死锁 1 的病根）
 //
 // ⭐⭐ ** 第四版：马挤步兵这条路径改成"单边不动"** ——
 // 实测（pid 45928）暴露了旧口径的问题：一场里"顶住候选"36 行，而真正触发只 **1 次**。
 // 候选数据长这样（#21 是马、其余是步兵）：
 // 单位 #11 ↔ #21，间距 0.10 m，位移 #11 = 0.00 / #21 = **1.44** ← 步兵不动、**马在动**
 // 单位 #14 ↔ #21，间距 0.09 m，位移 #14 = 0.14 / #21 = **0.95**
 // ⇒ **被压住的步兵几乎纹丝不动，而动的是马（它在挤）** —— 旧判据要求"双方都不动"
 // ⇒ 这条路径**几乎永远命中不了** ⇒ 维护者反馈「穿过自己人不太明显」。
 // ✅ 现在：马↔步兵只要求"**被压住的一方（更不动的那一方）动不了**"，
 // 另一方允许"在挤"，但**不许是全速冲锋**（上限 `PinnedMoverMoveLimit`）。
 // ⚠️ 马↔马 **保持原样**（"双方都不动"）—— 那条是互撞语义（推/扣血），放宽会误伤。
            float movedA, movedB;
            bool stillA, stillB;
            if (hasPrecomputedMove)
            {
                movedA = preMovedLo;
                movedB = preMovedHi;
                stillA = movedA >= 0f && movedA <= PinnedStuckMoveMeters;
                stillB = movedB >= 0f && movedB <= PinnedStuckMoveMeters;
            }
            else
            {
                stillA = IsNotMoving(lo, now, out movedA);
                stillB = IsNotMoving(hi, now, out movedB);
            }

            bool pinnedNow;
            if (horseVsFoot)
            {
                float ma = (movedA < 0f) ? float.MaxValue : movedA;
                float mb = (movedB < 0f) ? float.MaxValue : movedB;
                float stillerMove = (ma < mb) ? ma : mb;
                float moverMove = (ma < mb) ? mb : ma;
                bool byMove = (stillerMove <= PinnedStuckMoveMeters) && (moverMove <= PinnedMoverMoveLimit);

 // ⭐⭐（维护者判据）：「**前进受阻**」也算卡住 ——
 // 旧的"位移"判据要求"至少一方几乎不动"，而维护者实测的场景是「**人对马的挤压**」
 // （骑兵被盾牌墙挡住）—— 那时**双方都在动**（马在挣扎、步兵在挪）⇒ 旧判据**永远不成立**。
 // ⭐ 铁证（pid 28716）：`顶住候选（还没到·马↔自方步兵）：#55 = 1.98 / #80 = 3.47`
 // ⇒ 那场 320 次压低**全部来自"马↔马"**，人挤马**一次都没触发**。
 // ⛔⛔ 第十六版订正：**必须用"窗口位移"换算平均速度，不能用瞬时速度** ——
 // pid 30460 实证：马 #17 位移 2.14 米 / 500 ms = 4.28 m/s（明显跑不起来），
 // 可瞬时速度判不出受阻（马挤的时候**一冲一停**，采样恰好撞上冲起来的那一瞬）。
                int horseIdx = HorseIndexOf(lo, hi);
                float horseMoved = (horseIdx == lo) ? movedA : ((horseIdx == hi) ? movedB : -1f);
                bool byBlocked = IsHorseBlocked(horseIdx, horseMoved);

                pinnedNow = byMove || byBlocked;
                _lastPinReason = byMove ? "位移" : (byBlocked ? "前进受阻" : "无");

 // ⭐ 第十五版（方案 B）：判到卡住 ⇒ **给马加推力**，把它从步兵堆里挤出去。
 // ⚠️ 为什么不靠"压友军胶囊"：`胶囊样本对比` 已证伪（压低前后 `CollisionCapsule` 一模一样）。
                if (pinnedNow)
                    NotifyHorseBlocked(horseIdx);
            }
            else
            {
                pinnedNow = stillA && stillB;
                _lastPinReason = pinnedNow ? "位移（双方都不动）" : "无";
            }

            if (!pinnedNow)
            {
                _pinStart.Remove(key);

 // ⭐ 「顶住候选」诊断（每秒最多一条，走 LogInfo ⇒ 永远可见）：
 // **间距已经够近、但条件没满足** —— 这正是第一版完全看不见的盲区
 // （旧版这里只会静默 continue，"没触发"与"根本没人来"在日志里同形）。
 // ⚠️ 第四版起文案**标明是哪一类配对**（旧版只写"单位 #A ↔ 单位 #B"，分不清马和步兵）。
                if (unchecked(now - _lastPinCandidateTick) >= NearMissLogIntervalMs)
                {
                    _lastPinCandidateTick = now;
                    MountModSubModule.LogInfo(string.Format(
                        "[{0}] 顶住候选（还没到·{10}）：#{1} ↔ #{2}，{3} {4:F2} m（顶住阈值 {5:F2}），"
                        + "窗口位移 #{1} = {6} / #{2} = {7}（窗口 {8} ms、上限 {9:F2} m）⇒ {11}",
                        HorseTag, lo, hi, gapFromCapsule ? "表面间距" : "中心距离", gap, gapLimit,
                        movedA < 0f ? "未知" : movedA.ToString("F2"),
                        movedB < 0f ? "未知" : movedB.ToString("F2"),
                        PinnedStuckWindowMs, PinnedStuckMoveMeters,
                        horseVsFoot ? "马↔自方步兵" : "马↔马",
                        horseVsFoot
                            ? "马↔步兵：判据 = 位移（一方停住）**或**「前进受阻」（马实速 < 当前限 × 0.4）"
                            : "两匹都停下来才虚化"));
                }
                return false;
            }

 // ④ 接触 + 条件满足 ⇒ 开始计时（要持续够久才认定，防把一次擦肩误判成顶住）
            int start;
            if (!_pinStart.TryGetValue(key, out start))
            {
                _pinStart[key] = now;
                PruneStalePins(now);
                return false;
            }

            if (unchecked(now - start) < PinnedHoldMs)
                return false;

 // ⑤ 认定为"顶住" ⇒ 开一段忽略窗口
            _pinnedUntil[key] = now + PinnedReleaseMs;
            _pinStart.Remove(key);

 // ⛔⛔ **第二十一版：这里原本的"顶住 ⇒ 把碰撞箱压到最低"已停用** ——
 // 它**三度实测证伪**：`胶囊样本对比` 三次全部「压低前 == 压低中」
 // （友军步兵 0.37/0.75、坐骑 0.40/1.57，毫发无差）
 // ⇒ 把 `humanoid_physics_capsule_radius_multiplier_for_friend` 从 0.95 压到 0.00，
 // **`Agent.CollisionCapsule` 一点没变** ⇒ 引擎不吃这个参数（或语义不是碰撞体尺寸）。
 // ⇒ 现在**不再调它**（不再白推引擎参数、不再刷那串日志）；
 // 「减少友军卡住」这个开关**改去门控真正在干活的解卡动作**：
 // `PushUnstickIfDue`（顶住期间每 500 ms 重发一次解卡推力）
 // ⛔ 第二十二版：原本的 ① `PushFootAwayFromHorse`（自建接触把挡路友军撞飞）
 // **已删除**（撞飞改由原生负责）⇒ 本开关现在只剩解卡推力这一半职责。
 // ⚠️ `BeginCapsuleLow` / `UpdateCapsuleLow` / `SampleCapsulesText` 三段**保留但已无调用点**
 // （`_capsuleLowUntil` 因此恒为 0 ⇒ 不存在"压下去不恢复"的风险），待后续清理。

            if (!_pinnedFirstLogged)
            {
                _pinnedFirstLogged = true;
                MountModSubModule.LogInfo(string.Format(
                    "[{0}] 顶住⇒已取消判定（本场首次）：单位 #{1}（窗口位移 {2:F2} m）↔ 单位 #{3}（{4:F2} m），"
                    + "{5} {6:F2} m ≤ 顶住阈值 {7:F2}，持续 {8} ms ⇒ 之后 {9} ms 不推/不扣/不判（让它们互相穿过去）；"
                    + "解卡动作（重发解卡推力）= {10}；**判据 = {11}**",
                    HorseTag, lo, movedA, hi, movedB,
                    gapFromCapsule ? "表面间距" : "中心距离", gap, gapLimit,
                    PinnedHoldMs, PinnedReleaseMs,
                    MountModSettings.GhostWhenStuckCached
                        ? "开（「减少友军卡住」已打开）"
                        : "关（「减少友军卡住」是关的）",
                    _lastPinReason));
                if (MountModDebug.MasterEnabled)   // ⚠️ 2026-10-17：门控在拼串之前
                    MountModDebug.Log(HorseTag, string.Format(
                        "顶住首次明细：窗口 {0} ms、位移上限 {1:F2} m、接触阈值 {2:F2} m（回退 {3:F2} m）",
                        PinnedStuckWindowMs, PinnedStuckMoveMeters, PinnedContactGap, PinnedContactGapFallback));
            }
            else
            {
                if (MountModDebug.MasterEnabled)   // ⚠️ 2026-10-17：这条在 200vs200 里是刷屏主力（实测 5,011 行/6 分钟）
                    MountModDebug.Log(HorseTag, string.Format(
                        "顶住（再次）：单位 #{0}（{1:F2} m）↔ 单位 #{2}（{3:F2} m）⇒ 忽略 {4} ms",
                        lo, movedA, hi, movedB, PinnedReleaseMs));
            }
            return true;
        }

 /// <summary>
 /// ⭐ 第十二版（维护者定案）：判定到"顶住" ⇒ 把**友军（人形）碰撞箱压到最低**，
 /// 保持 `CapsuleLowHoldMs`，到点由 <see cref="UpdateCapsuleLow"/> 自动恢复原版 0.95。
 ///
 /// ⛔ 前身 `BeginGhost`（对"更不动的那一方"调 `SetIsPhysicsForceClosed(true)` 关物理）**已整体删除**：
 /// 维护者口径「**那是错误的设计，在引擎里会卡住 agent 状态** ⇒ 不听命令 + 虚空行走」。
 /// 它当初依赖的 `_ghostUntil` / `_ghostStart` / 加速度推力 / 选择逻辑一并删除。
 ///
 /// ⚠️ 本方法**完全不碰 agent** —— 只改引擎的那个**阵营胶囊参数**
 /// （`MountModNativeParamOverride.ApplyFriendCapsule`），所以不存在"卡住某个 agent 状态"的风险。
 /// ⚠️ 重复触发只**续期**（把 `_capsuleLowUntil` 往后推）；引擎调用本身还自带节流
 /// （`ApplyFriendCapsule` 内部：值没变就不推）。
 /// </summary>
        private static void BeginCapsuleLow(int now)
        {
            try
            {
 // ⭐⭐ 第十三版：**冷却 + 不续期**
 // ⛔ 旧写法（无条件续期）导致一场压低 320 次 ⇒ 等价于"一直压着"。
                if (_capsuleLowUntil != 0 && unchecked(now - _capsuleLowUntil) < 0)
                    return;                       // 还在压低窗口里 ⇒ 不重复压、也不续期

                if (_capsuleLowLastTick != 0 && unchecked(now - _capsuleLowLastTick) < CapsuleLowCooldownMs)
                    return;                       // 冷却中 ⇒ 本次不压

                _capsuleLowLastTick = now;
                _capsuleLowUntil = now + CapsuleLowHoldMs;
                _capsuleLowCount++;

 // ⭐ 诊断：先记"压低前"的胶囊样本（读一个友军步兵 + 一匹马的真实 CollisionCapsule）
                _capsuleSampleBefore = SampleCapsulesText();

                MountModNativeParamOverride.ApplyFriendCapsule(
                    MountModNativeParamOverride.FriendCapsuleGhostValue, false);

                if (_capsuleLowFirstLogged == 0)
                {
                    _capsuleLowFirstLogged = 1;
                    MountModSubModule.LogInfo(string.Format(
                        "[{0}] 卡住⇒碰撞箱已压到最低（本场首次）：友军（人形）胶囊倍率 {1:F2} → {2:F2}，"
                        + "保持 {3} ms 后自动恢复；⚠️ 引擎的胶囊参数是**阵营级**的 ⇒ 这期间**全体友军（人形）**都不再互挡"
                        + "（⚠️ 对**马**无效 —— 马是非人形、没有胶囊参数）",
                        HorseTag, MountModNativeParamOverride.FriendCapsuleVanilla,
                        MountModNativeParamOverride.FriendCapsuleGhostValue, CapsuleLowHoldMs));
                }
            }
            catch (Exception ex)
            {
                LogThrottledFail("压低碰撞箱异常: " + ex.Message);
            }
        }

 /// <summary>到点把友军胶囊恢复成原版（每帧调用；只在窗口到期的那一帧真正动作一次）。</summary>
        private static void UpdateCapsuleLow(int now)
        {
            if (_capsuleLowUntil == 0)
                return;
            if (unchecked(now - _capsuleLowUntil) < 0)
                return;                       // 还没到点

            _capsuleLowUntil = 0;
            try
            {
 // ⭐⭐ 诊断（回答维护者口径："步兵胶囊压到 0 了，马为什么还是过不去？"）——
 // 在**压低窗口结束时、恢复之前**再采一次样本 ⇒ 与"压低前"对比：
 // · 两次**一样** ⇒ 这个参数**不改变 `Agent.CollisionCapsule`**（要么没生效、要么语义不对）
 // ⇒ 那"卡马"就不能靠它，得换路；
 // · 压低期间**更小** ⇒ 参数**确实改变了实际胶囊** ⇒ 那"卡马"另有原因（马的碰撞体没变小）。
                string during = SampleCapsulesText();

                MountModNativeParamOverride.ApplyFriendCapsule(
                    MountModNativeParamOverride.FriendCapsuleVanilla, false);

                if (_capsuleLowCount <= 3)
                {
                    MountModSubModule.LogInfo(string.Format(
                        "[{0}] 胶囊样本对比（第 {1} 次压低，诊断用）：压低前 {2} ⇒ 压低中 {3}",
                        HorseTag, _capsuleLowCount, _capsuleSampleBefore ?? "n/a", during));
                }

                MountModDebug.Log(HorseTag, string.Format(
                    "碰撞箱已恢复原版 {0:F2}（本场累计压低 {1} 次）",
                    MountModNativeParamOverride.FriendCapsuleVanilla, _capsuleLowCount));
            }
            catch (Exception ex)
            {
                LogThrottledFail("恢复碰撞箱异常: " + ex.Message);
            }
        }

 // ── 诊断：胶囊样本（回答"压参数到底有没有改变实际胶囊"）────────────

 /// <summary>⭐（维护者判据）：「**前进受阻**」——
 /// 把 `index` 换成它对应的**坐骑**（传进来的可能是马、也可能是骑手），
 /// 若它的**平均速度**显著低于自己的当前限（&lt; `BlockedSpeedRatio`）即判"想过但过不去"。
 ///
 /// 【为什么要它】旧判据要求"至少一方几乎不动（≤0.35 米/500ms ≈ 0.7 m/s）"，
 /// 而"骑兵被盾墙挤住"时**双方都在动** ⇒ 永远不成立（pid 28716 实证：320 次压低全是马↔马）。
 ///
 /// ⛔⛔ **第十六版关键订正：必须用「窗口位移换算的平均速度」，不能用瞬时速度** ——
 /// pid 30460 实证：马 #17 与步兵贴住时**窗口位移 2.14 米 / 500 ms = 4.28 m/s**（明显跑不起来），
 /// 而用 `GetCurrentVelocity`（**瞬时**）却判不出受阻 ⇒ 因为马在挤的时候是**一冲一停**，
 /// 瞬时采样**恰好撞上它冲起来的那一瞬**。
 /// ⇒ 现在改成：`平均速度 = 窗口位移 / 窗口时长`（`movedInWindow` 由调用方传入）。
 /// </summary>
        private static bool IsHorseBlocked(int index, float movedInWindow)
        {
            try
            {
                if (movedInWindow < 0f)
                    return false;                              // 没有位移样本 ⇒ 判不了（不猜）

 // ⭐ 性能：**同一匹马在一帧内会对上多个同队步兵**，而结果只取决于
 // （这匹马的 index, 它的窗口位移）—— 两者帧内都不变 ⇒ **每帧每匹马算一次**。
 // 旧版每个"马↔步兵接触对"都重算一遍（内部 2~3 次 native）⇒ 实测是 200vs200 的第二大热点。
                bool cached;
                if (_blockedCache.TryGetValue(index, out cached))
                    return cached;

                Mission mission = Mission.Current;
                if (mission == null)
                    return false;

                Agent a = mission.FindAgentWithIndex(index);
 // ⚠️ 刚查出来的对象必然属于当前 Mission ⇒ 只判 null 与 index 一致，
 // 不再跟一次 `IsSameLiveAgent`（那又是一次同样的 native）。
                if (a == null || a.Index != index)
                {
                    _blockedCache[index] = false;
                    return false;
                }

                Agent horse = a.IsMount ? a : a.MountAgent;   // 传进来的可能是骑手 ⇒ 统一取坐骑
                if (horse == null || horse.Monster == null)
                {
                    _blockedCache[index] = false;
                    return false;
                }

                float limit = horse.GetCurrentSpeedLimit();
                if (limit <= 1f)
                {
                    _blockedCache[index] = false;              // 限速本来就低 ⇒ 不是"受阻"
                    return false;
                }

                float windowSec = PinnedStuckWindowMs / 1000f;
                if (windowSec <= 0f)
                    return false;

                float avgSpeed = movedInWindow / windowSec;    // ⭐ 平均速度（**不是**瞬时速度）
                bool blocked = avgSpeed < limit * BlockedSpeedRatio;
                _blockedCache[index] = blocked;
                return blocked;
            }
            catch
            {
                return false;                                  // 热路径：静默返回 false（调用方还有另一条判据）
            }
        }

 /// <summary>读一个 agent 的碰撞胶囊，返回"#index 半径 / 轴长"文本（读不到 ⇒ 写明失败）。</summary>
        private static string CapsuleText(Agent a)
        {
            try
            {
                EngineCapsule cap = a.CollisionCapsule;
                float len = (cap.P2 - cap.P1).Length;
                return string.Format("#{0} 半径 {1:F2} / 轴长 {2:F2}", a.Index, cap.Radius, len);
            }
            catch (Exception ex)
            {
                return "#" + a.Index + " 读取失败(" + ex.Message + ")";
            }
        }

 /// <summary>⭐ 诊断：场上取**一个友军步兵**与**一匹马**，打印它们的**实际**碰撞胶囊
 /// （`Agent.CollisionCapsule` = native 算的，绿线画的就是它）。
 /// 用途：回答维护者 的质疑「步兵胶囊压到 0 了，马为什么还是过不去？」——
 /// 若压低期间人形胶囊**没变小** ⇒ 这个参数根本不改变实际胶囊 ⇒ 整条线不成立。</summary>
        private static string SampleCapsulesText()
        {
            try
            {
                Mission mission = Mission.Current;
                if (mission == null)
                    return "（无 mission）";

                Team playerTeam = mission.PlayerTeam;
                string human = null;
                string mount = null;

                var agents = mission.Agents;
                for (int i = 0; i < agents.Count; i++)
                {
                    Agent a = agents[i];
                    if (!IsSameLiveAgent(a))
                        continue;

                    if (a.IsMount)
                    {
                        if (mount == null) mount = CapsuleText(a);
                    }
                    else if (a.IsHuman && playerTeam != null && a.Team == playerTeam)
                    {
                        if (human == null) human = CapsuleText(a);
                    }

                    if (human != null && mount != null)
                        break;
                }

                return "友军步兵 " + (human ?? "（没找到）") + "｜坐骑 " + (mount ?? "（没找到）");
            }
            catch (Exception ex)
            {
                return "采样异常: " + ex.Message;
            }
        }

 /// <summary>淘汰过期的"顶住计时"键（只删过期的，**不整体清空**）。</summary>
        private static void PruneStalePins(int now)
        {
            if (_pinStart.Count <= 64)
                return;

            List<long> stale = null;
            foreach (KeyValuePair<long, int> kv in _pinStart)
            {
                if (unchecked(now - kv.Value) >= PinnedHoldMs * 4)
                {
                    if (stale == null) stale = new List<long>(8);
                    stale.Add(kv.Key);
                }
            }
            if (stale != null)
            {
                for (int i = 0; i < stale.Count; i++)
                    _pinStart.Remove(stale[i]);
            }
        }

        private static void DrawCollisionView()
        {
            try
            {
                Mission mission = Mission.Current;
                if (mission == null) return;

                EngineScene scene = mission.Scene;
                if (scene == null) return;

                Agent main = Agent.Main;
                if (main == null) return;
                Vec3 eye = main.Position;

                var agents = mission.Agents;
                if (agents == null) return;

                uint green = new Color(0.2f, 1f, 0.2f).ToUnsignedInteger();

                int drawn = 0;
                for (int i = 0; i < agents.Count && drawn < CollisionViewMaxHorses; i++)
                {
                    Agent a = agents[i];
                    if (!IsSameLiveAgent(a)) continue;

                    Agent mount = a.MountAgent;
                    if (mount == null || mount.Index < 0) continue;

 // 只看玩家附近（远处画了也看不见，白吃性能）
                    float dx = mount.Position.x - eye.x;
                    float dy = mount.Position.y - eye.y;
                    if (dx * dx + dy * dy > CollisionViewRange * CollisionViewRange) continue;

                    EngineCapsule cap = mount.CollisionCapsule;
                    if (!IsCapsuleUsable(cap)) continue;

                    MatrixFrame f1 = new MatrixFrame(Mat3.Identity, cap.P1);
                    MatrixFrame f2 = new MatrixFrame(Mat3.Identity, cap.P2);

 // ① 引擎的真实碰撞范围（绿实圈 + 轴线 = 胶囊的地面投影）
                    DebugExtensions.RenderDebugCircleOnTerrain(scene, f1, cap.Radius, green, false, false);
                    DebugExtensions.RenderDebugCircleOnTerrain(scene, f2, cap.Radius, green, false, false);
                    DebugExtensions.RenderDebugLineOnTerrain(scene, cap.P1, cap.P2 - cap.P1, green,
                        false, 0f, false, 1f);

 // ② ⭐ 维护者定案「**绿圈撞上才是真的撞击**」⇒ **不再画红圈**：
 // 判定阈值已收到 0（= 真实相交），红圈（膨胀出来的宽容带）已失去意义。
 // 触发信号改由下面"判定通过时画的红实线"承担（见 `DetectHorseVsHorse`）。

 // ③ 两个圆之间补**公切线** —— 把"两个端球"连成真正的**胶囊轮廓**。
 // ⚠️ 维护者看图后指出「是两个绿圈外面两个红圈」⇒ 才发现**只画两个圆不够**：
 // 胶囊在**并排 / 斜向**相碰时，接触点常常落在**中段**（两圆之间那段），
 // 而画面上那里是空的 ⇒ 看着"没碰上"其实已经判上了（假阴性观感）。
 // 补上切线后，**整条绿轮廓相碰 ⟺ 胶囊真的相交 ⟺ 我们现在判定为"撞上"**。
                    Vec3 axis = cap.P2 - cap.P1;
                    float axisLen = (float)Math.Sqrt(axis.x * axis.x + axis.y * axis.y);
                    if (axisLen > 0.01f)
                    {
 // ⚠️ `RenderDebugCircleOnTerrain` 是**地面圆** ⇒ 这里也只在 XY 平面求法向，
 // 忽略俯仰（马身前后高低差），这样切线正好接在两个地面圆上。
                        float px = -axis.y / axisLen;
                        float py = axis.x / axisLen;
                        DrawCapsuleProfile(scene, cap.P1, cap.P2, px, py, cap.Radius, green);
                    }

                    drawn++;
                }
            }
            catch (Exception ex)
            {
                LogThrottledFail("碰撞箱视图异常: " + ex.Message);
            }
        }

 /// <summary>
 /// 画胶囊**轮廓的两条侧边**（两等半径圆的公切线）—— 等半径 ⇒ 切线平行于轴线，偏移量 = 半径。
 /// ⚠️ 只画"两个端球的圆"时中段是空的 ⇒ **并排 / 斜向相碰看不出来**
 /// （ 维护者看图发现"是两个绿圈外面两个红圈"后才补上的）。
 /// </summary>
        private static void DrawCapsuleProfile(EngineScene scene, Vec3 p1, Vec3 p2,
            float px, float py, float radius, uint color)
        {
            Vec3 a = new Vec3(p1.x + px * radius, p1.y + py * radius, p1.z);
            Vec3 b = new Vec3(p2.x + px * radius, p2.y + py * radius, p2.z);
            DebugExtensions.RenderDebugLineOnTerrain(scene, a, b - a, color, false, 0f, false, 1f);

            Vec3 c = new Vec3(p1.x - px * radius, p1.y - py * radius, p1.z);
            Vec3 d = new Vec3(p2.x - px * radius, p2.y - py * radius, p2.z);
            DebugExtensions.RenderDebugLineOnTerrain(scene, c, d - c, color, false, 0f, false, 1f);
        }

 // ── 撞飞：每帧向上加加速度 ──────────────────────────────
 // Blow.Direction 只取水平分量，不能用；给活 agent 加力只有 AddAcceleration。
        private class FlightBoost
        {
            public int Index;
            public int ExpireTick;
            public float Lift;
 // NotifyFlight 写 Dir、ApplyFlights 读 Dir，但结构体漏了该字段
 // （HEAD 源码自相矛盾，编译不过；游戏内旧 DLL 是修复前本地源码编出的）。
            public Vec3 Dir;
        }

        private static readonly System.Collections.Generic.List<FlightBoost> _flights = new System.Collections.Generic.List<FlightBoost>();

 /// <summary>由击退补丁在撞飞命中时调用：让这个 agent 在 durationMs 内持续获得向上加速度。</summary>
        internal static void NotifyFlight(int agentIndex, float lift, Vec3 dir, int durationMs)
        {
            if (agentIndex < 0 || lift <= 0f)
                return;
            if (_flights.Count > 64)
                _flights.RemoveAt(0);
            _flights.Add(new FlightBoost { Index = agentIndex, ExpireTick = Environment.TickCount + durationMs, Lift = lift, Dir = dir });
        }

        private static void ApplyFlights()
        {
            if (_flights.Count == 0)
                return;
            Mission mission = Mission.Current;
            if (mission == null)
            {
                _flights.Clear();
                return;
            }
            int now = Environment.TickCount;
            for (int i = _flights.Count - 1; i >= 0; i--)
            {
                FlightBoost f = _flights[i];
                if (unchecked(now - f.ExpireTick) >= 0)
                {
                    _flights.RemoveAt(i);
                    continue;
                }
                Agent a = mission.FindAgentWithIndex(f.Index);
 // 不判 IsActive：被撞倒/昏迷后 State 不是 Active（Agent.cs:3340），会误踢出队列。
                if (a == null || a.Index != f.Index)
                {
                    _flights.RemoveAt(i);
                    continue;
                }
                // 骑手不再被我们的撞飞队列掀下马（骑乘目标由原生处理）。
                if (a.MountAgent != null)
                {
                    _flights.RemoveAt(i);
                    continue;
                }
 // 竖直 = Lift；水平 = 0.75 × Lift（维护者定值）
                Vec3 acc = new Vec3(f.Dir.x * f.Lift * 0.75f, f.Dir.y * f.Lift * 0.75f, f.Lift);
                a.AddAcceleration(in acc);
            }
        }

        private static void ApplyBoosts()
        {
            if (_boosts.Count == 0)
                return;

            Mission mission = Mission.Current;
            if (mission == null)
            {
                _boosts.Clear();
                return;
            }

            int now = Environment.TickCount;
 // ⭐：兜底值（该条记录没带自己的推力时用它 = 原「冲锋惯性」行为）
            float defaultBoost = MountModSettings.ChargeMomentumBoostCached;

 // 倒序遍历：边删边推，安全
            for (int i = _boosts.Count - 1; i >= 0; i--)
            {
                Boost entry = _boosts[i];
 // ⭐ 优先用**这一条记录自己的**推力（马↔马那套可以带不同力度）；没有才回退全局值
                float boost = (entry.Force > 0f) ? entry.Force : defaultBoost;

                if (unchecked(now - entry.ExpireTick) >= 0)
                {
                    _boosts.RemoveAt(i);
                    continue;
                }

                Agent mount = mission.FindAgentWithIndex(entry.HorseIndex);
 // ⚠️ 性能：`FindAgentWithIndex` 本身就是 native 查"当前 agent"，
 // 旧版紧跟一次 `IsSameLiveAgent(mount)`（内部又是同一次 native）⇒ 纯重复劳动。
 // 刚查出来的对象必然属于当前 Mission，判 null + index 一致即可。
                if (mount == null || mount.Index != entry.HorseIndex)
                {
                    _boosts.RemoveAt(i);
                    continue;
                }

                // 玩家坐骑不吃任何补冲/分离/解卡推力（只清 Z 不够，水平分量仍会推飞玩家）。
                if (IsPlayerHorse(mount.Index))
                {
                    _boosts.RemoveAt(i);
                    continue;
                }

                // 已有速度接近当前限速时不再叠加速度，避免坡道/连续碰撞把马推过头。
                try
                {
                    float speedLimit = mount.GetCurrentSpeedLimit();
                    if (speedLimit > 0.1f && mount.GetCurrentVelocity().Length >= speedLimit * 0.95f)
                        continue;
                }
                catch { }

 // ⭐（第二轮）：带方向的（马↔马的分离推力）按方向推；没带的走老的「沿运动方向」
                if (entry.Dir.LengthSquared > 1e-6f)
                {
 // ⭐ 只施加水平力：玩家骑马跳跃时速度/方向带竖直分量会乱飞，
 // 原样 AddAcceleration 会让马（以及骑手）向上乱飞。这里统一把 Z 清零。
                    Vec3 acc = entry.Dir * boost;
                    acc = new Vec3(acc.x, acc.y, 0f);
                    mount.AddAcceleration(in acc);
                }
                else
                {
                    ApplyForwardPush(mount, boost);
                }
            }
        }

 /// <summary>
 /// 沿马**当前的运动方向**补前向加速度；若已经停住（撞后掉速到接近 0）则退回用「朝向」，
 /// 这样即使速度归零也能把它继续推向原本要去的方向。
 /// </summary>
        private static void ApplyForwardPush(Agent mount, float boost)
        {
            Vec3 dir;

            Vec2 vel = mount.GetCurrentVelocity();
            try
            {
                float speedLimit = mount.GetCurrentSpeedLimit();
                if (speedLimit > 0.1f && vel.Length >= speedLimit * 0.95f)
                    return;
            }
            catch { }
            if (vel.LengthSquared > 0.04f)
            {
                Vec2 n = vel.Normalized();
                dir = new Vec3(n.X, n.Y, 0f);
            }
            else
            {
                Vec2 face = mount.GetMovementDirection();
                dir = new Vec3(face.X, face.Y, 0f);
            }

            Vec3 acc = dir * boost;
            mount.AddAcceleration(in acc);

 // 首次生效留一行可检索证据（受调试总开关控制 + 节流）
            if (!MountModDebug.MasterEnabled)
                return;

            int now = Environment.TickCount;
            if (_lastPushLogTick != 0 && unchecked(now - _lastPushLogTick) < 1000)
            {
                _suppressedPushLog++;
                return;
            }

            string extra = _suppressedPushLog > 0 ? string.Format("（另省略 {0} 条）", _suppressedPushLog) : string.Empty;
            _suppressedPushLog = 0;
            _lastPushLogTick = now;

            if (MountModDebug.MasterEnabled)   // ⚠️ 2026-10-17：门控在拼串之前（每条 boost 每帧都可能打）
                MountModDebug.Log(Tag, string.Format(
                    "推力 {0:F1} 施加在马 #{1}（方向 {2:F2},{3:F2}，持续 {4} ms）{5}",
                    boost, mount.Index, dir.x, dir.y, BoostDurationMs, extra));
        }

 // ── 撞击速度探针 ────────────────────────────────────────────────

 /// <summary>每 0.2 秒刷新一次「玩家方每匹马的当前实速」，好让撞击发生时能查到"撞前速度"。</summary>
        private static void UpdateSpeedCache(float dt)
        {
            _cacheTimer += dt;
            if (_cacheTimer < SpeedCacheIntervalSec)
                return;
            _cacheTimer = 0f;

            Mission mission = Mission.Current;
            if (mission == null)
                return;

            Team team = mission.PlayerTeam;
            if (team == null)
                return;

            foreach (Formation f in team.FormationsIncludingEmpty)
            {
                if (f == null || f.CountOfUnits <= 0)
                    continue;

                FormationQuerySystem q = f.QuerySystem;
                if (q == null)
                    continue;
                if (!q.IsCavalryFormation && !q.IsRangedCavalryFormation)
                    continue;

                foreach (Agent rider in f.GetUnitsWithoutDetachedOnes())
                {
                    if (!IsSameLiveAgent(rider))
                        continue;

                    Agent mount = rider.MountAgent;
                    if (!IsSameLiveAgent(mount))
                        continue;

                    _speedCache[mount.Index] = mount.GetCurrentVelocity().Length;
                }
            }
        }

        private static void ProcessProbes()
        {
            if (_probes.Count == 0)
                return;

            Mission mission = Mission.Current;
            if (mission == null)
            {
                _probes.Clear();
                return;
            }

            int now = Environment.TickCount;

            for (int i = _probes.Count - 1; i >= 0; i--)
            {
                Probe p = _probes[i];
                int elapsed = unchecked(now - p.StartTick);

                Agent mount = mission.FindAgentWithIndex(p.HorseIndex);
                float cur = IsSameLiveAgent(mount) ? mount.GetCurrentVelocity().Length : -1f;

                if (p.MidSpeed < 0f && elapsed >= ProbeMidMs)
                    p.MidSpeed = cur;

                if (elapsed >= ProbeEndMs)
                {
                    p.EndSpeed = cur;
                    EmitProbe(p);
                    _probes.RemoveAt(i);
                }
            }
        }

 /// <summary>
 /// 输出一行撞击速度报告（用 LogInfo ⇒ **永远输出**，因为这就是要的数据，且每次撞击只有一行）。
 /// 判读：`撞前 → 撞瞬间` 的落差就是**原版撞击削掉的速度**；`撞后 0.3s / 1s` 看恢复情况。
 /// </summary>
        private static void EmitProbe(Probe p)
        {
            try
            {
                string drop = (p.BeforeSpeed >= 0f)
                    ? (p.ChargeSpeed - p.BeforeSpeed).ToString("+0.00;-0.00")
                    : "n/a";
                string recover = (p.MidSpeed >= 0f)
                    ? (p.EndSpeed - p.MidSpeed).ToString("+0.00;-0.00")
                    : "n/a";

                MountModSubModule.LogInfo(string.Format(
                    "[{0}] 马 #{1}  撞前={2} → 撞瞬间={3} → 撞后0.3s={4} → 撞后1s={5}   （撞击削速 {6}，0.3→1s 恢复 {7}）",
                    ProbeTag,
                    p.HorseIndex,
                    p.BeforeSpeed >= 0f ? p.BeforeSpeed.ToString("F2") : "n/a",
                    p.ChargeSpeed.ToString("F2"),
                    p.MidSpeed >= 0f ? p.MidSpeed.ToString("F2") : "n/a",
                    p.EndSpeed >= 0f ? p.EndSpeed.ToString("F2") : "n/a",
                    drop,
                    recover));
            }
            catch (Exception ex)
            {
                LogThrottledFail("输出探针异常: " + ex.Message);
            }
        }

        private static void LogThrottledFail(string message)
        {
            int now = Environment.TickCount;
            if (_lastFailTick != 0 && unchecked(now - _lastFailTick) < 5000)
                return;
            _lastFailTick = now;
            MountModDebug.LogFailure(Tag, message + "（同类异常 5 秒内只报一次）");
        }

 // ═══════════════════════════════════════════════════════════════════════════════
 // 友军专属「低速撞开」（ 维护者定案 A 方案）
 //
 // 【为什么需要它（反编译核实的三条硬事实）】原生"算不算冲锋"只有**一个**值
 // `Monster.RelativeSpeedLimitForCharge`（本机 2.01），它对**敌我共用**；而且由
 // `MonsterExtensions.FillSpawnData(this Monster monster, ItemObject mountItem)`（`:153`）
 // 在 **agent 创建时**抄进 `AgentSpawnData`（`:45`）—— **那一步拿不到阵营**
 // ⇒ **友军没法在原生层用更低门槛**。低于门槛时原生整条冲锋链（伤害/击退/击倒）不触发
 // ⇒ 只能由我们自己补一次**推力**。
 // ⚠️ **只推不倒也**：`Agent.HandleBlow` 是 `if (b.InflictedDamage <= 0) return;`（`:5451`）
 // ⇒ 零伤害必然走不到 `HandleBlowAux`（击退 / 倒地都在那儿）。想"撞倒"只能自己造 `Blow`，
 // 而那正是 第二十二版按维护者定案删掉的路线。
 // ⚠️ **原生门槛之上（`closing >= 原生门槛`）一律不做** ⇒ 对敌 / 马↔马 / 原生链零影响。
 //
 // ⚠️ 代码刻意放在类尾：这几个成员是"追加型"的，放在尾部可以让全文其它行号保持不变
 // （本项目内部资料大量引用行号 ⇒ 少一次全量漂移）。
 // ═══════════════════════════════════════════════════════════════════════════════

 /// <summary>友军低速撞开的推力（加速度 m/s²；持续 `BoostDurationMs` ⇒ Δv ≈ 本值 × 0.3 = 0.9 m/s）。</summary>
        private const float FriendlyLowPushAccel = 3.0f;

 /// <summary>友军低速撞开：**同一名被撞者**的最小间隔（毫秒）。防"多匹马轮流刷同一个步兵" ⇒ 弹射。</summary>
        private const int FriendlyLowPushCooldownMs = 700;

 /// <summary>本场累计「友军低速撞开」次数（量具；5 秒汇总行会打出来）。</summary>
        internal static int FriendlyLowPushCount { get { return _friendlyLowPushCount; } }

        private static int _friendlyLowPushCount;
        private static bool _friendlyLowPushFirstLogged;

 /// <summary>被撞者冷却表（键 = 步兵 agent index，值 = 上次推的时刻）。</summary>
        private static readonly Dictionary<int, int> _friendlyLowPushAt = new Dictionary<int, int>();

 /// <summary>
 /// ⭐（维护者定案 A 方案）：**友军专属的低速撞开**。
 ///
 /// 判据（全部通过才推）：
 /// ① 「友军被骑撞推开」开着，且「友军骑撞判定速度」&gt; 0；
 /// ② 友军门槛 **低于** 原生门槛（否则整条让给原生，避免双份）；
 /// ③ 接近速度 = `(马速 − 步速)` 在「马→步兵」方向上的投影 **≥ 友军门槛**；
 /// ④ **且 &lt; 原生门槛**（≥ 原生门槛时原生那条链自己会处理）；
 /// ⑤ 同一被撞者 700 ms 内不重复推。
 ///
 /// 动作：给**步兵**加一条沿「马→步兵」方向的推力（`_boosts` 队列 ⇒ 由 `ApplyBoosts` 每帧施加）。
 /// 方向是**真实几何**（马的位置 → 人的位置），不是旧版那种自己编的常量方向
 /// （旧版填 `(0,0,-1)` 竖直向下 ⇒ 人被撞成"朝自己身后倒"，根因 ⇒ `内部经验记录` §9.8）。
 /// </summary>
        private static void TryFriendlyLowSpeedPush(Agent horse, Agent foot, HorseProbe hp, FootProbe fp, int now)
        {
            try
            {
                if (horse == null || foot == null) return;
                if (!MountModSettings.FriendlyRiderPushCached) return;

                float threshold = MountModSettings.FriendlyChargeSpeedThresholdCached;
                if (threshold <= 0.01f) return;

 // 原生门槛：≥ 它的情况**交给原生那条链**
                float nativeLimit = GetChargeSpeedLimit(horse, foot);
                if (threshold >= nativeLimit) return;

 // 方向：马 → 步兵（水平、归一化）；两者中心重合时没法定方向
                float dx = fp.Pos.x - hp.Pos.x;
                float dy = fp.Pos.y - hp.Pos.y;
                float d2 = dx * dx + dy * dy;
                if (d2 < 1e-4f) return;
                float inv = 1f / (float)Math.Sqrt(d2);
                float nx = dx * inv;
                float ny = dy * inv;

 // 接近速度：⚠️ 步兵速度只在**真正贴上**时才取（轻量 getter，且不是每帧 × 每个步兵）
                Vec2 vf = foot.GetCurrentVelocity();
                float closing = (hp.Vel.X - vf.X) * nx + (hp.Vel.Y - vf.Y) * ny;

                if (closing < threshold) return;
                if (closing >= nativeLimit) return;

                int last;
                if (_friendlyLowPushAt.TryGetValue(foot.Index, out last)
                    && unchecked(now - last) < FriendlyLowPushCooldownMs)
                    return;
                _friendlyLowPushAt[foot.Index] = now;
                if (_friendlyLowPushAt.Count > 256)
                    PruneFriendlyLowPush(now);

                AddBoost(foot.Index, now, FriendlyLowPushAccel, new Vec3(nx, ny, 0f));
                _friendlyLowPushCount++;

 // 正面证据（本场首次必打、不受调试开关控制 ⇒ "没执行"与"执行了没效果"要能区分）
                if (!_friendlyLowPushFirstLogged)
                {
                    _friendlyLowPushFirstLogged = true;
                    MountModSubModule.LogInfo(string.Format(
                        "[友军骑撞] 友军低速撞开（本场首次）：马 #{0}（接近 {1:F2} m/s）⇒ 友方 #{2} 获得 {3:F1} 的加速度"
                        + "（朝远离马的方向、持续 {4} ms）；门槛：友军 {5:F1} / 原生 {6:F2} m/s ⇒ **对敌一个字节不改**",
                        horse.Index, closing, foot.Index, FriendlyLowPushAccel, BoostDurationMs,
                        threshold, nativeLimit));
                }
                else if (MountModDebug.MasterEnabled)
                {
                    if (MountModDebug.MasterEnabled)   // ⚠️ 2026-10-17：门控在拼串之前
                        MountModDebug.Log("友军骑撞", string.Format(
                            "友军低速撞开：马 #{0}（{1:F2} m/s）⇒ 友方 #{2}（本场累计 {3} 次）",
                            horse.Index, closing, foot.Index, _friendlyLowPushCount));
                }
            }
            catch (Exception ex)
            {
                LogThrottledFail("友军低速撞开异常: " + ex.Message);
            }
        }

 /// <summary>冷却表瘦身（只在超过 256 条时调用，摊薄开销）。</summary>
        private static void PruneFriendlyLowPush(int now)
        {
            try
            {
                List<int> stale = new List<int>();
                foreach (KeyValuePair<int, int> kv in _friendlyLowPushAt)
                {
                    if (unchecked(now - kv.Value) >= FriendlyLowPushCooldownMs * 8)
                        stale.Add(kv.Key);
                }
                for (int i = 0; i < stale.Count; i++)
                    _friendlyLowPushAt.Remove(stale[i]);
            }
            catch { }
        }
    }
}
