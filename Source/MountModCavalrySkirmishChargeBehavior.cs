using System;
using System.Collections.Generic;
using TaleWorlds.Engine;
using TaleWorlds.Library;
using TaleWorlds.MountAndBlade;

namespace MountMod
{
    /// <summary>
    /// 【骑兵拉冲·单兵级】让**单个被顶住的骑兵**自己往后退出来，而不是整支编队一起动。
    ///
    /// ⭐⭐【为什么必须是单兵级（2026-10-26 首版编队级失败的实测教训）】
    ///   首版用的是编队级覆盖订单（`Formation.SetMovementOrder`）。真机结果：**核心战斗激烈的兵一直卡住、
    ///   外围的兵一会前进一会后退**，而且 50 秒内状态切换 18 次、每次"拉出到位"时编队平均实速仍只有 2%~16%。
    ///   根因是**粒度**：
    ///   · 编队命令作用于全体 —— 深陷敌阵的兵被物理卡死、命令对它们无效；
    ///   · 外围没被卡的兵却跟着命令前进后退 ⇒ 来回晃；
    ///   · 而判据读的是**编队平均速度**，它被核心那批卡住的兵永久拉低 ⇒ 永远判"卡住" ⇒ 无限循环。
    ///   ⇒ 结论：**脱战必须是每个 agent 自己的事**。
    ///
    /// ⭐⭐【单兵级用什么接口 —— 这是本项目的关键发现】
    ///   `Agent.HumanAIComponent`（**战场 AI 自己的组件**）就带一套**限时脚本移动**：
    ///   ```csharp
    ///   public void SetScriptedPositionAndDirectionTimed(Vec2 position, float directionAsRotationInRadians, float duration)
    ///   public void DisableTimedScriptedMovement()
    ///   public bool HasTimedScriptedFrame => _scriptedFrameTimer > 0f;
    ///   ```
    ///   而它的解除是**自动**的（`HumanAIComponent` 每帧：`_scriptedFrameTimer -= dt;` 到点 ⇒ `Agent.DisableScriptedMovement()`）。
    ///   ⚠️ 这与项目旧结论「战场 AI 不走 scripted movement」**不矛盾**：那条实测否定的是 `SetScriptedFlags`
    ///      （**只设标志、不设位置**，所以根本没进入脚本移动模式）；而这里是**设位置**，
    ///      同一条链路上 `HumanAIComponent.MoveToUsableGameObject` 正在用它让战场 AI 走去操作器械。
    ///
    /// 【本功能的做法】
    ///   每 0.5 秒扫一遍**双方** AI 骑兵 / 骑射 agent：
    ///   · 判据（**单兵自己的**实速，不是编队平均）：`实速 < 1.5 m/s` 且 `离最近敌编队 < 40 m`；
    ///   · 命中且该 agent 当前没有脚本移动在生效 ⇒ 下一条**限时 2.5 秒**的脚本移动，方向 = **远离敌阵**；
    ///   · 到点自动解除 ⇒ 它回到编队 AI 控制，自然又跟着冲上去 ⇒ 形成"被顶住就自己退、退了再冲"。
    ///   · 同一 agent 有 **4 秒冷却**，避免刷命令。
    ///
    /// 【为什么不用编队的"平均速度"判据】见上面 ⭐⭐ —— 那会让核心卡住的兵永久拉低均值。
    /// 【为什么不做"全体后退"】外围兵会来回晃（首版实测）。
    /// ⛔ 只动 `IsAIControlled` 的 AI 人形；玩家操控的单位一律跳过。
    /// </summary>
    internal sealed class MountModCavalrySkirmishChargeBehavior : MissionBehavior
    {
        /// <summary>日志标签（检索用）。</summary>
        internal const string Tag = "骑兵拉冲";

        /// <summary>扫描间隔（秒）。0.5 秒 = 与 `FormationAI` 的行为决策同节拍。</summary>
        private const float ScanInterval = 0.5f;

        /// <summary>「走不动」的单兵实速门槛（m/s）。</summary>
        /// <remarks>
        /// 取单兵的**绝对**速度而不是比值：单兵没有"速度上限"缓存可直接读，
        /// 而骑兵全速约 8~12 m/s、被顶住时实测中位只剩上限的 8%（≈0.7 m/s）
        /// ⇒ 1.5 m/s 落在"明显走不动"这一档，且远高于"原地挣扎"的抖动。
        /// </remarks>
        private const float StallSpeedMps = 1.5f;

        /// <summary>离最近敌编队多近才管（太远时的"慢"只是还没接战）。</summary>
        private const float StallMaxEnemyDistance = 40f;

        /// <summary>拉出距离下限（米）。</summary>
        private const float PullOutMinMeters = 12f;
        /// <summary>拉出距离上限（米）。</summary>
        private const float PullOutMaxMeters = 30f;

        /// <summary>一条脚本移动的持续时间（秒）—— 到点由引擎自动解除。</summary>
        private const float PullOutSeconds = 2.5f;

        /// <summary>同一 agent 两次命令之间的冷却（秒）。</summary>
        private const float PerAgentCooldownSeconds = 4f;

        /// <summary>每场最多打多少条正面日志。</summary>
        private const int MaxLogs = 30;

        private float _timer;
        private int _logCount;
        private int _lastFailTick;
        private int _suppressCount;

        /// <summary>agent.Index → 上次下令时刻（`agent.Index` 会跨场复用 ⇒ 换 Mission 必须清）。</summary>
        private readonly Dictionary<int, float> _lastOrderTime = new Dictionary<int, float>(256);

        private object _lastMission;

        public override MissionBehaviorType BehaviorType { get { return MissionBehaviorType.Other; } }

        public override void OnMissionTick(float dt)
        {
            try
            {
                // 门控放最前：关掉时零遍历、零 native 调用
                if (!MountModSettings.EnableFeaturesCached)
                    return;
                if (!MountModSettings.CavalrySkirmishChargeCached)
                    return;

                _timer += dt;
                if (_timer < ScanInterval)
                    return;
                _timer = 0f;

                Mission mission = Mission.Current;
                if (mission == null)
                    return;

                ResetIfNewMission(mission);
                float now = mission.CurrentTime;

                foreach (Team team in mission.Teams)
                {
                    if (team == null)
                        continue;
                    foreach (Formation f in team.FormationsIncludingEmpty)
                    {
                        if (!IsCavalryFormation(f))
                            continue;
                        ScanFormation(f, now);
                    }
                }
            }
            catch (Exception ex)
            {
                int now2 = Environment.TickCount;
                if (_lastFailTick != 0 && unchecked(now2 - _lastFailTick) < 5000)
                {
                    _suppressCount++;
                    return;
                }
                _lastFailTick = now2;
                string extra = _suppressCount > 0 ? string.Format("（另省略 {0} 次）", _suppressCount) : string.Empty;
                _suppressCount = 0;
                MountModSubModule.LogInfo("[失败][" + Tag + "] 单兵扫描异常: " + ex.Message + extra);
            }
        }

        private static bool IsCavalryFormation(Formation f)
        {
            try
            {
                if (f == null || f.CountOfUnits <= 0)
                    return false;
                FormationQuerySystem q = f.QuerySystem;
                if (q == null)
                    return false;
                return q.IsCavalryFormation || q.IsRangedCavalryFormation;
            }
            catch
            {
                return false;
            }
        }

        private void ScanFormation(Formation f, float now)
        {
            // 敌阵位置只取一次（编队级缓存，1.4~1.6 s 延迟可接受）
            Vec2 enemyPos;
            bool hasEnemy = false;
            try
            {
                FormationQuerySystem enemy = f.CachedClosestEnemyFormation;
                if (enemy != null && enemy.Formation != null && enemy.Formation.CountOfUnits > 0)
                {
                    enemyPos = enemy.Formation.CachedMedianPosition.AsVec2;
                    hasEnemy = true;
                }
                else
                {
                    enemyPos = Vec2.Zero;
                }
            }
            catch
            {
                return;
            }
            if (!hasEnemy)
                return;

            IEnumerable<Agent> units;
            try { units = f.GetUnitsWithoutDetachedOnes(); }
            catch { return; }
            if (units == null)
                return;

            foreach (Agent a in units)
            {
                if (a == null || !a.IsActive())
                    continue;
                if (!a.IsHuman || a.IsMount)
                    continue;
                if (a.IsPlayerControlled || !a.IsAIControlled)
                    continue;
                if (a.Formation == null)
                    continue;

                HumanAIComponent comp = a.HumanAIComponent;
                if (comp == null)
                    continue;
                // 已经有一条限时脚本移动在生效 ⇒ 不重复下令
                if (comp.HasTimedScriptedFrame)
                    continue;

                float last;
                if (_lastOrderTime.TryGetValue(a.Index, out last) && now - last < PerAgentCooldownSeconds)
                    continue;

                Vec2 myPos = a.Position.AsVec2;
                float distToEnemy = myPos.Distance(enemyPos);
                if (distToEnemy > StallMaxEnemyDistance)
                    continue;

                // ⭐ 判据只看这个 agent 自己的实速（骑兵看马 —— 马才是移动载体）
                float speed;
                try
                {
                    Agent carrier = a.MountAgent ?? a;
                    speed = carrier.GetCurrentVelocity().Length;
                }
                catch { continue; }
                if (float.IsNaN(speed) || speed >= StallSpeedMps)
                    continue;

                // 方向 = 远离敌阵；距离随"陷得多深"变化
                Vec2 away = myPos - enemyPos;
                if (away.LengthSquared < 0.01f)
                    continue;
                away.Normalize();
                float pull = Clamp(distToEnemy, PullOutMinMeters, PullOutMaxMeters);
                Vec2 target = myPos + away * pull;
                if (float.IsNaN(target.x) || float.IsNaN(target.y))
                    continue;

                float dirRad = (float)Math.Atan2(away.y, away.x);
                if (!a.IsActive() || a.Formation == null || a.HumanAIComponent == null)
                    continue;
                try
                {
                    comp.SetScriptedPositionAndDirectionTimed(target, dirRad, PullOutSeconds);
                }
                catch { continue; }

                _lastOrderTime[a.Index] = now;
                LogOnce(a, f, speed, distToEnemy, pull, now);
            }
        }

        private void LogOnce(Agent a, Formation f, float speed, float distToEnemy, float pull, float now)
        {
            if (_logCount >= MaxLogs)
                return;
            _logCount++;
            MountModSubModule.LogInfo(string.Format(
                "[{0}] 单兵脱战：#{1}（编队[{2}]）实速 {3:F2} m/s｜距敌 {4:F1} m ⇒ 自己往后退 {5:F0} m、持续 {6:F1} s（到期自动解除）｜本场第 {7} 次，最多记 {8} 条",
                Tag, a.Index, f.Index, speed, distToEnemy, pull, PullOutSeconds, _logCount, MaxLogs));
        }

        private void ResetIfNewMission(Mission mission)
        {
            if (ReferenceEquals(mission, _lastMission))
                return;
            _lastMission = mission;
            _lastOrderTime.Clear();
            _logCount = 0;
        }

        private static float Clamp(float v, float lo, float hi)
        {
            if (v < lo) return lo;
            if (v > hi) return hi;
            return v;
        }
    }
}
