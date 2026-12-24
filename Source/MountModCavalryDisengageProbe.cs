using System;
using System.Collections.Generic;
using System.Text;
using TaleWorlds.MountAndBlade;

namespace MountMod
{
    /// <summary>
    /// 【骑兵脱战量具】纯只读，每 2 秒一行汇总，回答三个问题：
    ///
    ///   ① **`BehaviorRegroup`（重整）到底被选中过没有？**
    ///      本 mod 给 AI 骑兵赋了重整权重，但「真机是否真被选中」从未验收 ⇒ 这里累计记录本场
    ///      出现过的每一个行为名，并在汇总行显式标注 Regroup 出现过「是/否」。
    ///
    ///   ② **「卡住」时 `实速 / 速度上限` 到底是多少？**
    ///      这是定「速度阈值」的唯一实测依据。⚠️ 不能拿瞬时速度绝对值当阈值 ——
    ///      本项目实测过：被卡住的马瞬时速度仍可达 ≥2 m/s（原地挣扎、被 AI 推着走），
    ///      所以这里给出**比值**（与马型/兵种无关，可比）。
    ///
    ///   ③ **现有赋权有没有真起作用？**
    ///      若行为分布里 `BehaviorRegroup` 一直缺席 ⇒ 权重抬了也没被选中（分数不够，或行为池没有它）。
    ///
    /// 【为什么单独一个文件，而不是塞进 `MountModCavalrySpeedMonitor`】
    ///   那个量具是**逐编队 + 逐兵**的详细转储（每兵一行、最多 8 兵），日志量大；
    ///   本量具只要**一行汇总**，并且要采**双方**（本 mod 是"双方统一"口径）。
    ///   两者职责不同：一个答「这匹马为什么慢」，一个答「整场骑兵在不在脱战」。
    ///
    /// 【门控】复用 MCM「开发者选项 → 骑兵速度监控日志」（默认关）
    ///   ⇒ ⛔ **不新增任何 MCM 项**，维护者已有配置不用动；关着时每次 tick 只多一次 bool 判断。
    ///
    /// 【纯只读纪律】只调 getter，绝不调任何"会让引擎重算"的 native
    ///   （本项目有过「探针把游戏卡死」的事故：`MountMod.log` 与 `rgl_log` 停在同一秒）。
    /// </summary>
    internal sealed class MountModCavalryDisengageProbe : MissionBehavior
    {
        /// <summary>日志标签（检索用）。</summary>
        internal const string Tag = "骑兵脱战量具";

        /// <summary>汇总间隔（秒）。2 秒：够看出行为切换，又不刷屏。</summary>
        private const float SummaryInterval = 2f;

        /// <summary>
        /// 「卡住候选」判据之一：`实速 / 上限` 低于该比例。
        /// 0.4 沿用本项目已有的「前进受阻」门槛（`MountModChargeMomentumBehavior`），
        /// ⚠️ 它**是待校准值** —— 本量具存在的意义就是把这个比值的实测分布打出来。
        /// </summary>
        private const float StuckSpeedRatio = 0.4f;

        /// <summary>「卡住候选」还要求离敌人够近，否则"慢"只是还没接战。</summary>
        private const float StuckMaxEnemyDistance = 40f;

        private float _timer;
        private int _summaryCount;
        private int _lastFailTick;

        /// <summary>本场累计出现过的行为名（回答「Regroup 被选中过没有」的关键账）。</summary>
        private readonly HashSet<string> _seenBehaviors = new HashSet<string>();

        private bool _sawRegroup;

        public override MissionBehaviorType BehaviorType { get { return MissionBehaviorType.Other; } }

        public override void OnMissionTick(float dt)
        {
            try
            {
                // 门控放最前：关着的时候什么都不拼、什么都不算
                if (!MountModSettings.EnableFeaturesCached)
                    return;
                if (!MountModSettings.CavalrySpeedMonitorOnCached)
                    return;

                _timer += dt;
                if (_timer < SummaryInterval)
                    return;
                _timer = 0f;

                Summarize();
            }
            catch (Exception ex)
            {
                int now = Environment.TickCount;
                if (_lastFailTick != 0 && unchecked(now - _lastFailTick) < 5000)
                    return;
                _lastFailTick = now;
                MountModSubModule.LogInfo("[失败][" + Tag + "] 量具异常: " + ex.Message + "（同类 5 秒内只报一次）");
            }
        }

        private void Summarize()
        {
            Mission mission = Mission.Current;
            if (mission == null)
                return;

            _summaryCount++;

            int ourCount = 0;
            int enemyCount = 0;
            int stuckCandidates = 0;
            string stuckSample = "无";
            Dictionary<string, int> behaviorCount = new Dictionary<string, int>();

            foreach (Team team in mission.Teams)
            {
                if (team == null)
                    continue;
                bool ourSide = mission.PlayerTeam != null && ReferenceEquals(team, mission.PlayerTeam);

                foreach (Formation f in team.FormationsIncludingEmpty)
                {
                    if (!IsProbeTarget(f))
                        continue;

                    string behave;
                    float speedPct;
                    float enemyDist;
                    Measure(f, out behave, out speedPct, out enemyDist);

                    if (ourSide) ourCount++;
                    else enemyCount++;

                    int c;
                    behaviorCount.TryGetValue(behave, out c);
                    behaviorCount[behave] = c + 1;

                    if (!_seenBehaviors.Contains(behave))
                    {
                        _seenBehaviors.Add(behave);
                        if (behave.IndexOf("Regroup", StringComparison.OrdinalIgnoreCase) >= 0)
                            _sawRegroup = true;
                    }

                    bool stuck = speedPct >= 0f && speedPct < StuckSpeedRatio * 100f
                                 && enemyDist >= 0f && enemyDist < StuckMaxEnemyDistance;
                    if (!stuck)
                        continue;

                    stuckCandidates++;
                    if (stuckSample == "无")
                    {
                        stuckSample = string.Format(
                            "编队[{0}] 行为={1}｜实速 {2:F2} / 上限 {3:F2} m/s（{4:F0}%）｜距敌 {5:F1} m｜单位 {6}",
                            f.Index, behave, SafeSpeed(f), SafeSpeedCap(f), speedPct, enemyDist, f.CountOfUnits);
                    }
                }
            }

            if (ourCount + enemyCount == 0)
            {
                MountModSubModule.LogInfo(string.Format(
                    "[{0}] 第 {1} 行：场上暂无 AI 骑兵编队（我方 0 / 敌方 0）", Tag, _summaryCount));
                return;
            }

            MountModSubModule.LogInfo(string.Format(
                "[{0}] 第 {1} 行：AI 骑兵编队 {2} 个（我方 {3} / 敌方 {4}）｜行为分布 {5}"
                + "｜卡住候选 {6} 个（判据：实速<上限×{7:F1} 且 距敌<{8:F0} m）｜示例 {9}"
                + "｜⭐ 本场累计出现过的行为：{10}｜**Regroup 出现过={11}**",
                Tag, _summaryCount, ourCount + enemyCount, ourCount, enemyCount,
                BehaviorsText(behaviorCount), stuckCandidates, StuckSpeedRatio, StuckMaxEnemyDistance,
                stuckSample, SeenText(), _sawRegroup ? "是" : "否"));
        }

        /// <summary>只看「AI 的骑兵 / 骑射编队」——与各处补丁同口径，不掺和玩家自己带的编队。</summary>
        private static bool IsProbeTarget(Formation f)
        {
            try
            {
                if (f == null || f.CountOfUnits <= 0)
                    return false;
                if (!f.IsAIControlled)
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

        /// <summary>
        /// 读一个编队的三项：当前行为名、实速占上限的百分比、到最近敌编队的距离。
        /// ⚠️ **`Formation.CachedMovementSpeed` 是"速度上限"（平均最大前进速度 × 阵型限制系数），
        ///   不是实测速度** —— 实测速度只有 `CachedCurrentVelocity`（平均位置差分）。
        ///   两者比值才是"跑没跑得动"。（`MountModCavalrySpeedMonitor` 里那个「队速=」用的正是上限，别照抄。）
        /// ⚠️ 距离取 `CachedClosestEnemyFormation`，其缓存周期 1.4~1.6 s ⇒ 有约 1.5 秒延迟。
        /// </summary>
        private static void Measure(Formation f, out string behave, out float speedPct, out float enemyDist)
        {
            behave = "?";
            speedPct = -1f;
            enemyDist = -1f;

            try
            {
                FormationAI ai = f.AI;
                if (ai != null && ai.ActiveBehavior != null)
                    behave = ai.ActiveBehavior.GetType().Name;
            }
            catch
            {
            }

            try
            {
                float speed = SafeSpeed(f);
                float cap = SafeSpeedCap(f);
                if (cap > 0.1f && speed >= 0f)
                    speedPct = 100f * speed / cap;
            }
            catch
            {
            }

            try
            {
                FormationQuerySystem enemy = f.CachedClosestEnemyFormation;
                if (enemy != null && enemy.Formation != null)
                    enemyDist = f.CachedAveragePosition.Distance(enemy.Formation.CachedMedianPosition.AsVec2);
            }
            catch
            {
            }
        }

        private static float SafeSpeed(Formation f)
        {
            try { return f.CachedCurrentVelocity.Length; } catch { return -1f; }
        }

        private static float SafeSpeedCap(Formation f)
        {
            try { return f.CachedMovementSpeed; } catch { return -1f; }
        }

        /// <summary>行为分布按次数降序（次数相同按名字），避免每次输出顺序乱跳、人工比对困难。</summary>
        private static string BehaviorsText(Dictionary<string, int> counts)
        {
            if (counts == null || counts.Count == 0)
                return "无";
            List<KeyValuePair<string, int>> list = new List<KeyValuePair<string, int>>(counts);
            list.Sort(delegate(KeyValuePair<string, int> a, KeyValuePair<string, int> b)
            {
                int c = b.Value.CompareTo(a.Value);
                return c != 0 ? c : string.CompareOrdinal(a.Key, b.Key);
            });
            StringBuilder sb = new StringBuilder(128);
            for (int i = 0; i < list.Count; i++)
            {
                if (i > 0) sb.Append(' ');
                sb.Append(list[i].Key).Append('=').Append(list[i].Value);
            }
            return sb.ToString();
        }

        private string SeenText()
        {
            if (_seenBehaviors.Count == 0)
                return "（尚无）";
            List<string> list = new List<string>(_seenBehaviors);
            list.Sort(StringComparer.Ordinal);
            return string.Join("/", list.ToArray());
        }
    }
}
