using System;
using System.Collections.Generic;
using MountMod.Core;
using TaleWorlds.Library;
using TaleWorlds.MountAndBlade;

namespace MountMod
{
 /// <summary>
 /// 近战骑乘兵命中探针（ 维护者批；只读探针，受 MCM 调试日志总开关门控）。
 ///
 /// 口径（维护者 09:55）：
 /// · 对象：AI 骑乘兵（`MountAgent != null && !IsPlayerControlled`），不含玩家亲自操控角色；
 /// · 起手：进入 `Agent.ActionCodeType.ReadyMelee` 或 `Agent.ActionStage.AttackReady`（channel 0/1 任一）；
 /// · 出手：进入 `Agent.ActionCodeType.ReleaseMelee` 或 `Agent.ActionStage.AttackRelease`；
 /// ⚠️ `Agent.ActionCodeType.StrikeBegin(48)` 在托管层落于 `IsInBeingStruckAction`（48..52，Agent.cs:1383-1391）
 /// 受击动作区间，不作起手/出手信号（防把受击当攻击）。
 /// · 命中：攻击窗口（起手后 2.0 s）内该兵作为 attacker 触发 `MissionBehavior.OnMeleeHit(attacker, victim, isCanceled, collisionData)`
 /// 且 `!isCanceled`、victim 非空；被挡单列（`AttackBlockedWithShield` 或 CollisionResult Blocked/Parried/ChamberBlocked）；
 /// 排除 `collisionData.IsMissile` / `collisionData.IsHorseCharge`（马撞 blow）；
 /// · 空刀：起手后窗口内无命中回调（或仅被取消/被挡未命中）。
 ///
 /// 日志（`MountModDebug.Log`，调试总开关关时每帧只多一次 bool 判断、不拼串）：
 /// · 每次攻击一条：`#agent（编队[f]）目标 #t｜起手距离 d m｜出手距离 d2 m｜本兵速度 v m/s｜因子 f`
 /// · 每 10 s 汇总一条（本场累计）：`骑乘AI 起手 n｜命中 m｜命中率 p%｜平均起手距离 a m｜因子 f｜被挡 b｜空刀 k`
 /// · 首见默认值日志在 `MountModCavalryChargeTargetFactorPatch` 打（每进程一次）。
 /// </summary>
    internal sealed class MountModCavalryMeleeProbeBehavior : MissionBehavior
    {
        internal const string Tag = "近战探头";

        private const float SummaryIntervalSeconds = 10f;
        private const float AttackWindowSeconds = 2.0f;

        private sealed class AttackRecord
        {
            public Agent Attacker;
            public int AttackerIndex;
            public int FormationIndex;
            public Agent Target;
            public int TargetIndex;
            public float StartTime;
            public float StartDistance;
            public float StartSpeed;
            public float Factor;
            public float ReleaseDistance = float.NaN;
            public bool ReleaseLogged;
            public bool Hit;
            public bool Blocked;
            public bool Canceled;
        }

        private sealed class AgentProbeState
        {
            public bool PrevStartSignal;
            public AttackRecord Active;
        }

        private readonly Dictionary<int, AgentProbeState> _states = new Dictionary<int, AgentProbeState>(128);
        private readonly Dictionary<int, AttackRecord> _active = new Dictionary<int, AttackRecord>(64);
        private float _nextSummaryTime;
        private bool _summaryInit;
        private int _started;
        private int _hits;
        private int _blocked;
        private int _misses;
        private double _startDistanceSum;
        private int _startDistanceCount;
        private int _lastErrorTick;

        public override MissionBehaviorType BehaviorType { get { return MissionBehaviorType.Other; } }

        public override void OnMissionTick(float dt)
        {
            try
            {
                if (!MountModDebug.MasterEnabled)
                    return;
                if (!MountModSettings.EnableFeaturesCached)
                    return;
                Mission mission = Mission.Current;
                if (mission == null)
                    return;
                float now = mission.CurrentTime;

                MBReadOnlyList<Agent> agents = mission.Agents;
                if (agents != null)
                {
                    for (int i = 0; i < agents.Count; i++)
                    {
                        Agent a = agents[i];
                        if (a == null || !a.IsActive() || a.MountAgent == null || a.IsPlayerControlled)
                            continue;
                        int idx = a.Index;
                        AgentProbeState st;
                        if (!_states.TryGetValue(idx, out st))
                        {
                            st = new AgentProbeState();
                            _states[idx] = st;
                        }
                        bool startSignal = IsAttackStartSignal(a);
                        if (startSignal && !st.PrevStartSignal)
                        {
                            if (_active.ContainsKey(idx))
                                FinishRecord(idx, now, true);
                            Agent target = null;
                            try { target = a.GetTargetAgent(); } catch { }
                            AttackRecord rec = new AttackRecord
                            {
                                Attacker = a,
                                AttackerIndex = idx,
                                FormationIndex = a.Formation != null ? a.Formation.Index : -1,
                                Target = target,
                                TargetIndex = target != null ? target.Index : -1,
                                StartTime = now,
                                StartDistance = SafeDistance(a, target),
                                StartSpeed = SafeSpeed(a),
                                Factor = MountModSettings.CavalryChargeTargetDistFactorCached
                            };
                            _active[idx] = rec;
                            st.Active = rec;
                        }
                        st.PrevStartSignal = startSignal;

                        AttackRecord active;
                        if (_active.TryGetValue(idx, out active) && !active.ReleaseLogged && IsAttackReleaseSignal(a))
                        {
                            Agent curTarget = null;
                            try { curTarget = a.GetTargetAgent(); } catch { }
                            if (active.Target == null && curTarget != null)
                            {
                                active.Target = curTarget;
                                active.TargetIndex = curTarget.Index;
                            }
                            Agent distTarget = (curTarget != null && curTarget.IsActive()) ? curTarget : active.Target;
                            active.ReleaseDistance = SafeDistance(a, distTarget);
                            active.ReleaseLogged = true;
                            LogAttackLine(active);
                        }
                    }
                }

                List<int> finished = null;
                foreach (KeyValuePair<int, AttackRecord> kv in _active)
                {
                    AttackRecord rec = kv.Value;
                    bool expired = rec.Attacker == null || !rec.Attacker.IsActive()
                        || now - rec.StartTime >= AttackWindowSeconds;
                    if (expired)
                    {
                        if (finished == null) finished = new List<int>();
                        finished.Add(kv.Key);
                    }
                }
                if (finished != null)
                {
                    for (int i = 0; i < finished.Count; i++)
                        FinishRecord(finished[i], now, true);
                }

                if (!_summaryInit)
                {
                    _summaryInit = true;
                    _nextSummaryTime = now + SummaryIntervalSeconds;
                }
                else if (now >= _nextSummaryTime)
                {
                    _nextSummaryTime = now + SummaryIntervalSeconds;
                    LogSummaryLine();
                }
            }
            catch (Exception ex)
            {
                LogErrorThrottled("OnMissionTick", ex);
            }
        }

        public override void OnMeleeHit(Agent attacker, Agent victim, bool isCanceled, AttackCollisionData collisionData)
        {
            try
            {
                if (!MountModDebug.MasterEnabled)
                    return;
                if (attacker == null || attacker.MountAgent == null || attacker.IsPlayerControlled)
                    return;
                if (collisionData.IsMissile || collisionData.IsHorseCharge)
                    return;
                AttackRecord rec;
                if (!_active.TryGetValue(attacker.Index, out rec) || !ReferenceEquals(rec.Attacker, attacker))
                    return;
                bool blocked = collisionData.AttackBlockedWithShield
                    || collisionData.CollisionResult == CombatCollisionResult.Blocked
                    || collisionData.CollisionResult == CombatCollisionResult.Parried
                    || collisionData.CollisionResult == CombatCollisionResult.ChamberBlocked;
                if (blocked)
                {
                    rec.Blocked = true;
                    return;
                }
                if (!isCanceled && victim != null)
                    rec.Hit = true;
                else
                    rec.Canceled = true;
            }
            catch (Exception ex)
            {
                LogErrorThrottled("OnMeleeHit", ex);
            }
        }

        private static bool IsAttackStartSignal(Agent a)
        {
            for (int ch = 0; ch <= 1; ch++)
            {
                try
                {
                    if (a.GetCurrentActionType(ch) == Agent.ActionCodeType.ReadyMelee)
                        return true;
                    if (a.GetCurrentActionStage(ch) == Agent.ActionStage.AttackReady)
                        return true;
                }
                catch { }
            }
            return false;
        }

        private static bool IsAttackReleaseSignal(Agent a)
        {
            for (int ch = 0; ch <= 1; ch++)
            {
                try
                {
                    if (a.GetCurrentActionType(ch) == Agent.ActionCodeType.ReleaseMelee)
                        return true;
                    if (a.GetCurrentActionStage(ch) == Agent.ActionStage.AttackRelease)
                        return true;
                }
                catch { }
            }
            return false;
        }

        private static float SafeDistance(Agent a, Agent target)
        {
            try
            {
                if (a != null && target != null && target.IsActive())
                    return a.Position.Distance(target.Position);
            }
            catch { }
            return float.NaN;
        }

        private static float SafeSpeed(Agent a)
        {
            try
            {
                if (a != null)
                    return a.GetCurrentVelocity().Length;
            }
            catch { }
            return 0f;
        }

        private static string FormatDistance(float d)
        {
            return (!float.IsNaN(d) && !float.IsInfinity(d) && d >= 0f) ? d.ToString("F1") : "-";
        }

        private static void LogAttackLine(AttackRecord rec)
        {
            try
            {
                float releaseDist = rec.ReleaseDistance;
                if (float.IsNaN(releaseDist) && rec.Attacker != null)
                    releaseDist = SafeDistance(rec.Attacker, rec.Target);
                MountModDebug.Log(Tag, string.Format(
                    "#{0}（编队[{1}]）目标 #{2}｜起手距离 {3} m｜出手距离 {4} m｜本兵速度 {5:F1} m/s｜因子 {6:F2}",
                    rec.AttackerIndex, rec.FormationIndex, rec.TargetIndex,
                    FormatDistance(rec.StartDistance), FormatDistance(releaseDist), rec.StartSpeed, rec.Factor));
            }
            catch { }
        }

        private void FinishRecord(int idx, float now, bool logIfNeeded)
        {
            AttackRecord rec;
            if (!_active.TryGetValue(idx, out rec))
                return;
            _active.Remove(idx);
            AgentProbeState st;
            if (_states.TryGetValue(idx, out st) && ReferenceEquals(st.Active, rec))
                st.Active = null;
            if (!rec.ReleaseLogged && logIfNeeded)
            {
                rec.ReleaseDistance = SafeDistance(rec.Attacker, rec.Target);
                rec.ReleaseLogged = true;
                LogAttackLine(rec);
            }
            _started++;
            if (!float.IsNaN(rec.StartDistance) && rec.StartDistance >= 0f)
            {
                _startDistanceSum += rec.StartDistance;
                _startDistanceCount++;
            }
            if (rec.Hit)
                _hits++;
            else if (rec.Blocked)
                _blocked++;
            else
                _misses++;
        }

        private void LogSummaryLine()
        {
            try
            {
                float rate = _started > 0 ? 100f * _hits / _started : 0f;
                float avg = _startDistanceCount > 0 ? (float)(_startDistanceSum / _startDistanceCount) : 0f;
                float factor = MountModSettings.CavalryChargeTargetDistFactorCached;
                MountModDebug.Log(Tag, string.Format(
                    "骑乘AI 起手 {0}｜命中 {1}｜命中率 {2:F1}%｜平均起手距离 {3:F1} m｜因子 {4:F2}｜被挡 {5}｜空刀 {6}",
                    _started, _hits, rate, avg, factor, _blocked, _misses));
            }
            catch { }
        }

        private void LogErrorThrottled(string where, Exception ex)
        {
            int now = Environment.TickCount;
            if (_lastErrorTick != 0 && unchecked(now - _lastErrorTick) < 5000)
                return;
            _lastErrorTick = now;
            try { MountModDebug.Log(Tag, where + " 异常: " + ex.Message); } catch { }
        }
    }
}
