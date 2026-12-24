using System;
using System.Collections.Generic;
using System.Text;
using TaleWorlds.MountAndBlade;

namespace MountMod
{
    /// <summary>
    /// 骑兵速度监控（调试用）：定期把「玩家方骑兵」的速度与限速三件套写进运行日志。
    ///
    /// 【为什么要它】「接敌降速」的幅度肉眼判断不出来，靠这些数字才能分清**是谁在压速度**：
    ///   判读表（来自 v1.4 反编译调研）：
    ///   · `设置限 < 0`（无上限）且 `当前限` 明显 &lt; `理论` ⇒ **不是托管层压的**（原生/命中减速/转向丢速）
    ///   · `设置限` ∈ (0,1] 且 ≈ 0.80 / 0.90 / 0.50 / 0.30 ⇒ 命中 `Hold` 分支的**阵型系数**
    ///     （`ArrangementOrder.cs:86-99`：Line 0.8 / Skein·Loose 0.9 / Circle 0.5 / Square·ShieldWall 0.3）
    ///   · `设置限 == 1` ⇒ 托管层没压
    ///   · `实速` 掉了但 `设置限` 没变 ⇒ 命中减速（`native_parameters.xml:97/100`）或转向丢速
    ///     （`quadrupedal_delta_rotation_threshold_for_keeping_local_velocity = 0.6`，人形是 2.5）
    ///
    /// 【读的接口（Agent.cs 行号）】
    ///   `GetCurrentVelocity()` :2818（Vec2，真实速度矢量）
    ///   `GetCurrentSpeedLimit()` :2828（引擎**实际生效**的限速）
    ///   `GetMaximumSpeedLimit()` :2813（最近一次 `SetMaximumSpeedLimit` 推下去的值，-1 = 无上限）
    ///   `GetMaximumForwardUnlimitedSpeed()` :2708（该 agent 固有最大前向速度）
    ///
    /// 【开关】MCM → 开发者选项 → 骑兵速度监控日志（默认关，避免刷屏）
    /// </summary>
    internal sealed class MountModCavalrySpeedMonitor : MissionBehavior
    {
        private const string Tag = "骑兵速度";
        private const float SampleInterval = 1.0f;   // 秒
        private const int MaxAgentsPerFormation = 8; // 单编队最多打印多少个，防刷屏

        private float _timer;
        private int _lastFailTick;

        public override MissionBehaviorType BehaviorType { get { return MissionBehaviorType.Other; } }

        public override void OnMissionTick(float dt)
        {
            try
            {
                // 门控放在一切之前（关闭时零拼接、零开销）
                // 用静态缓存字段（MountModSettings.CavalrySpeedMonitorOnCached），不查 MCM
                if (!MountModSettings.CavalrySpeedMonitorOnCached)
                    return;

                _timer += dt;
                if (_timer < SampleInterval)
                    return;
                _timer = 0f;

                Dump();
            }
            catch (Exception ex)
            {
                // 失败路径绝不静默；但这是每帧入口 ⇒ 节流
                int now = Environment.TickCount;
                if (_lastFailTick != 0 && unchecked(now - _lastFailTick) < 5000)
                    return;
                _lastFailTick = now;
                MountModSubModule.LogInfo("[失败]" + "[" + Tag + "] 监控异常: " + ex.Message + "（同类 5 秒内只报一次）");
            }
        }

        private static void Dump()
        {
            Mission mission = Mission.Current;
            if (mission == null)
                return;

            Team team = mission.PlayerTeam;
            if (team == null)
                return;

            bool switchOn = HumanAIComponent.FormationSpeedAdjustmentEnabled;
            int dumped = 0;

            foreach (Formation f in team.FormationsIncludingEmpty)
            {
                if (f == null || f.CountOfUnits <= 0)
                    continue;

                try
                {
                    FormationQuerySystem q = f.QuerySystem;
                    if (q == null)
                        continue;
                    if (!q.IsCavalryFormation && !q.IsRangedCavalryFormation)
                        continue;

                    MountModSubModule.LogInfo(HeaderLine(f, switchOn));

                    int shown = 0;
                    foreach (Agent rider in f.GetUnitsWithoutDetachedOnes())
                    {
                        if (rider == null || !rider.IsActive())
                            continue;
                        if (shown >= MaxAgentsPerFormation)
                            break;

                        MountModSubModule.LogInfo(AgentLine(rider));
                        shown++;
                        dumped++;
                    }

                    if (shown == 0)
                        MountModSubModule.LogInfo("[" + Tag + "]   （编队内暂无可采样的骑兵）");
                }
                catch (Exception ex)
                {
                    MountModSubModule.LogInfo("[失败][" + Tag + "] 采样编队异常: " + ex.Message);
                }
            }

            if (dumped == 0)
                MountModSubModule.LogInfo("[" + Tag + "] 队形限速开关=" + (switchOn ? "开" : "关") + "，当前没有玩家方骑兵可采样");
        }

        /// <summary>编队级一行：状态 / 订单 / 行为 / 队形速度 / 是否该跟上 / 距敌。</summary>
        private static string HeaderLine(Formation f, bool switchOn)
        {
            StringBuilder sb = new StringBuilder(160);
            sb.Append("[").Append(Tag).Append("] 开关=").Append(switchOn ? "开" : "关");
            sb.Append(" | 编队[").Append(SafeBehaviourName(f)).Append("]");

            try { sb.Append(" 状态=").Append(f.GetMovementState()); }
            catch { sb.Append(" 状态=?"); }

            try { sb.Append(" 订单=").Append(f.GetReadonlyMovementOrderReference().OrderType); }
            catch { sb.Append(" 订单=?"); }

            try { sb.Append(" 队速=").Append(f.CachedMovementSpeed.ToString("F2")); }
            catch { }

            sb.Append(" 单位=").Append(f.CountOfUnits);

            try
            {
                FormationQuerySystem enemy = f.CachedClosestEnemyFormation;
                if (enemy != null && enemy.Formation != null)
                {
                    float d = f.CachedMedianPosition.AsVec2.Distance(enemy.Formation.CachedMedianPosition.AsVec2);
                    sb.Append(" 距敌=").Append(d.ToString("F1"));
                }
            }
            catch { }

            return sb.ToString();
        }

        /// <summary>单个骑兵一行：监控对象优先取「马」（骑兵的实际移动载体）。</summary>
        private static string AgentLine(Agent rider)
        {
            Agent mount = null;
            try { mount = rider.MountAgent; }
            catch { }

            Agent track = mount ?? rider;
            bool onHorse = mount != null;

            StringBuilder sb = new StringBuilder(160);
            sb.Append("[").Append(Tag).Append("]   #").Append(track.Index.ToString("D3"));

            try { sb.Append(rider.IsPlayerControlled ? " 我 " : " AI"); }
            catch { sb.Append(" ?  "); }

            sb.Append(onHorse ? " 马 " : " 人 ");

            try { sb.Append("实速=").Append(track.GetCurrentVelocity().Length.ToString("F2")); }
            catch { sb.Append("实速=?"); }

            try { sb.Append(" 当前限=").Append(FormatLimit(track.GetCurrentSpeedLimit())); }
            catch { sb.Append(" 当前限=?"); }

            try { sb.Append(" 设置限=").Append(FormatLimit(track.GetMaximumSpeedLimit())); }
            catch { sb.Append(" 设置限=?"); }

            try { sb.Append(" 理论=").Append(track.GetMaximumForwardUnlimitedSpeed().ToString("F2")); }
            catch { sb.Append(" 理论=?"); }

            // 骑手侧的限速（马与人可能被分别设过，不一致 = 被旁路改过）
            if (onHorse)
            {
                try { sb.Append(" | 骑手限=").Append(FormatLimit(rider.GetMaximumSpeedLimit())); }
                catch { }
            }

            // 队形限速的总闸（只有 AI 才挂 HumanAIComponent）
            try
            {
                HumanAIComponent ai = rider.HumanAIComponent;
                if (ai != null)
                    sb.Append(" 跟上=").Append(ai.ShouldCatchUpWithFormation ? "T" : "F");
            }
            catch { }

            return sb.ToString();
        }

        /// <summary>`-1` 表示「无上限」（`SetMaximumSpeedLimit(-1f, false)` 的语义）。</summary>
        private static string FormatLimit(float v)
        {
            if (v < 0f)
                return "-1(无)";
            return v.ToString("F2");
        }

        private static string SafeBehaviourName(Formation f)
        {
            try
            {
                FormationAI ai = f.AI;
                if (ai != null && ai.ActiveBehavior != null)
                    return ai.ActiveBehavior.GetType().Name;
            }
            catch { }
            return "?";
        }
    }
}
