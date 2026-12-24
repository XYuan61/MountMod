using System;
using System.Collections.Generic;
using System.Diagnostics;
using MountMod.Core;
using TaleWorlds.Core;
using TaleWorlds.Library;
using TaleWorlds.MountAndBlade;

namespace MountMod
{
 /// <summary>
 /// 【骑射 / 远程射手 · 单兵拉扯 AI】（v1.2.0，方案 ⇒ `内部方案文档\骑射远程单兵AI-方案-20261218.md`）
 ///
 /// 【要治的问题（维护者 原话）】
 /// 原版骑射 / 远程射手的绕圈袭扰是**编队级**（BehaviorMountedSkirmish 的椭圆轨道），
 /// 椭圆路线不看敌群密度，现在版本绕圈时会**撞进人群里面**。
 /// 本行为把「盯最近的敌人 + 贴近时拉扯」下沉到**单兵级**。
 ///
 /// 【范围（维护者 定案）】
 /// **单兵逻辑全部生效**：玩家 / AI 的指令是大方向，单兵逻辑（索敌最近敌兵 + 贴近时短促侧移 / 后撤）
 /// 是执行层；玩家亲自指挥的编队同样生效，**唯一跳过的是玩家亲自操控的角色**（Agent.IsPlayerControlled）。
 /// · 不再读编队订单 / 停火 / 行为名让行；编队订单照旧由引擎执行，本行为只下短促脚本帧、不改订单。
 /// · 玩家下「坚守 / 原地待命」时敌人贴近也会后撤一小段；与编队 0.5 s 刷新谁赢未实测（见内部资料 §11）。
 /// · 之前按「编队 AI 控制 / skirmish 行为 / Move 订单 / HoldYourFire」让行的逻辑已按维护者定案移除；
 /// 日后若要改成「坚守时只索敌不动位置」是一行的事（见内部资料 §11-7）。
 ///
 /// 【做法（方案 A：纯 MissionBehavior，不碰 Harmony / 编队订单；22:49 维护者定「冲锋 = 游射」）】
 /// 原「编队层拦截 Formation.SetMovementOrder」守卫已撤回（整体动作 / 贴脸）；单兵层承担冲锋拉扯：
 /// · **每 0.5 s 扫描 tick 只做一次全场遍历**：把存活人形按 2D 网格（格子 40 m）按 Team 分桶（桶 / 列表复用）；
 /// 查询只扫邻近格子并做 `Position.AsVec2` 平方距离比较；不调用 `Mission.GetClosestEnemyAgent`；
 /// · **每 tick 对全体候选做本地 3×3 敌兵搜索**（不依赖分批缓存）：先筛真正有远程武器的兵（无远程的近战兵跳过）；
 /// 有弹药（HasRangedWeapon(true)）的兵，用当 tick 网格查身边 3×3 格（nearDist + 5 m 余量）里最近的敌兵做走位判定；
 /// · **分批 7×7（120 m）只负责远距离锁最近敌兵**：按 `Agent.Index % 3` 分 3 批，只更新目标缓存 / 接管；
 /// · **编队订单 = Charge 时**：保持距离 R_keep（骑射 30 m / 步射手 15 m），进到 R_keep 内就下 1 s 脚本侧移后撤
 /// （远离敌阵中心 + 侧向 × 0.8，让它绕而不是弹；冷却 0.3 s）；其它订单维持 15/8 m、冷却 2.0 s、侧向 0.5；
 /// · **只做走位**：目标索敌交回原生（维护者 20:39 定：不管骑射怎么索敌，会拉扯就好）；本行为只记录最近敌兵用于走位/日志；
 /// · 无弹药 / 无目标 / 开关关 / 接管失败 / 异常 / 不再处理 ⇒ 还原自动索敌并清缓存
 /// （`PruneCaches`）；
 /// · 走位门槛 / 时长：敌兵 < D_near 且无脚本帧、过冷却 ⇒ 下一条 1.0 秒脚本移动
 /// （`HumanAIComponent.SetScriptedPositionAndDirectionTimed`）；距敌 ≥ D_near 不走位；
 /// · 与既有 MountModCavalrySkirmishChargeBehavior 共用 `HasTimedScriptedFrame`（弱互斥）；
 /// · 不做全程脚本绕圈（脚本移动期间会停火）；脚本移动只在敌兵贴近时短促触发。
 /// · 22:15（保留）：编队 FiringOrder = HoldYourFire（禁止射击 = 近战开关）⇒ 有远程武器的兵全部让行（`让行(禁止射击)`）；
 /// 日志动作按类型分别限流（每类 20 条）。
 /// · 23:31（维护者定）：只接管有弹药的远程兵（HasRangedWeapon(true)）；没箭 = 骑兵，交回原生骑兵逻辑——
 /// 一律 `让行(无弹药)` + 还原自动索敌 + 清缓存；不避阵、不走位、不接管目标（`避阵(无箭)` 已删除）。
 /// · 22:49：编队层守卫撤回；走位判定改为**所有合格兵每 tick 本地 3×3 搜索**（不再只看缓存兵），
 /// Charge 冷却 0.5→0.3 s、侧向权重 Charge 0.8、固定 1 s 后撤；分批搜索只锁远目标。
 /// · 23:26（F6 游击过渡返工）：激进模式 = 订单 Charge **或**编队活跃行为类名含 Skirmish
 /// （FormationAI.ActiveBehavior，可空；v1.3/v1.4/v1.5 公开）**或**活跃行为 / 订单变化后 3 s 宽限；
 /// 活跃行为名 / 订单按编队每 0.5 s 缓存一次；调试日志加 `编队[i] 模式=激进/普通`（限流）。
 ///
 /// 【性能日志】调试日志总开关开时，每 10 s 打一行：
 /// `[调试][骑射拉扯] 扫描耗时 x.xx ms｜本 tick 处理 n 兵｜接管 m｜走位 k｜本地复查 q 兵`（门控与拼接前检查）。
 ///
 /// 【门控】MCM「骑兵增强 → 骑射与远程射手拉扯 AI」（Order 18，默认开）；
 /// 索敌交回原生；本行为只做单兵拉扯走位（维护者 20:39 定，原「是否启用索敌」/目标接管已移除）。
 /// </summary>
    internal sealed class MountModRangedSkirmishBehavior : MissionBehavior
    {
 /// <summary>日志标签（检索用）。</summary>
        internal const string Tag = "骑射拉扯";

 /// <summary>扫描间隔（秒）。0.5 秒 = 与 FormationAI 行为决策同节拍。</summary>
        private const float ScanInterval = 0.5f;

 /// <summary>「敌兵贴太近」门槛（米）——骑射（非冲锋订单）：马全速约 8~12 m/s × 1.5 s 反应 ≈ 12~18 m，取 15 m。</summary>
        private const float NearDistanceMounted = 15f;

 /// <summary>「敌兵贴太近」门槛（米）——骑射（编队移动订单 = Charge）：提前到 30 m 即走位。</summary>
        private const float NearDistanceMountedCharge = 30f;

 /// <summary>「敌兵贴太近」门槛（米）——步射手（订单 = Charge）：提前到 15 m。</summary>
        private const float NearDistanceFootCharge = 15f;

 /// <summary>「敌兵贴太近」门槛（米）——步射手：按近战贴身约 2 秒反应、敌步兵约 4 m/s ≈ 8 m（待真机标定）。</summary>
        private const float NearDistanceFoot = 8f;

 /// <summary>一条脚本移动的目标距离（米）——骑射 10 m。</summary>
        private const float PullDistanceMounted = 10f;

 /// <summary>一条脚本移动的目标距离（米）——步射手 4 m。</summary>
        private const float PullDistanceFoot = 4f;

 /// <summary>骑射脚本移动时长（秒）：10 m / 1.0 s ≈ 10 m/s（在马全速 8~12 m/s 内）。</summary>
        private const float PullSecondsMounted = 1.0f;

 /// <summary>步射手脚本移动时长（秒）：4 m / 1.0 s ≈ 4 m/s。</summary>
        private const float PullSecondsFoot = 1.0f;

 /// <summary>侧向分量权重（普通模式）：方向 = 远离敌群 + 侧向 × 0.5。</summary>
        private const float LateralWeight = 0.5f;

 /// <summary>Charge 订单的侧向分量权重：0.8（22:49：让它绕而不是弹）。</summary>
        private const float LateralWeightCharge = 0.8f;

 /// <summary>同一 agent 两次脚本移动之间的冷却（秒）：1 秒脚本 + 1 秒缓冲，避免刷命令。</summary>
        private const float PerAgentCooldownSeconds = 2.0f;

 /// <summary>订单 = Charge 时的冷却（秒）：0.3 s（22:49 维护者定；减少两次脚本帧之间被冲锋订单拉回去的窗口）。</summary>
        private const float PerAgentCooldownCharge = 0.3f;

 /// <summary>激进模式过渡宽限（秒）：编队活跃行为或订单变化后 3 s 内保持激进参数（23:26 F6 返工）。</summary>
        private const float AggressiveTransitionGraceSeconds = 3f;

 /// <summary>网格索敌半径（米）：只查邻近格子，超出即无目标 / 交回、不接管。</summary>
        private const float MaxSearchRadius = 120f;

 /// <summary>网格格子边长（米）。</summary>
        private const float GridCellSize = 40f;

 /// <summary>查询半径覆盖的格数：ceil(120 / 40) = 3（7×7 格）。</summary>
        private const int GridCellRadius = 3;

 /// <summary>分批数：每个 0.5 s 扫描 tick 只处理 1/3 的兵（按 Agent.Index 取模；每兵约 1.5 s 重搜一次）。</summary>
        private const int SearchBatchCount = 3;

 /// <summary>走位不等批次的本地复查半径：身边 3×3 格（每格 40 m，覆盖至少 ±40 m）。</summary>
        private const int LocalCellRadius = 1;

 /// <summary>本地走位复查余量（米）：扫描 nearDist + 5 m 内的敌兵，实际走位门槛仍为 nearDist。</summary>
        private const float LocalRecheckMargin = 5f;

 /// <summary>性能调试日志间隔（秒，Mission.CurrentTime）。</summary>
        private const float PerfLogIntervalSeconds = 10f;

 /// <summary>每场「每类动作」最多打多少条调试行为日志（按动作类型分别限流；受调试总开关门控；不含 10 s 性能行）。</summary>
        private const int MaxLogs = 20;

        private float _timer;
        private int _lastFailTick;
        private int _suppressCount;
        private bool _wasFeatureOn = true;
        private int _lastOrderReadFailTick;
        private int _scanSerial;

 /// <summary>编队激进模式缓存：formation key → 状态（活跃行为名 / 订单 / 宽限，每 0.5 s 扫描 tick 每编队只刷新一次）。</summary>
        private readonly Dictionary<long, FormationAggroState> _formationAggro = new Dictionary<long, FormationAggroState>(32);

 /// <summary>分批游标（0..2）：每个 0.5 s 扫描 tick 前进一批（只影响 7×7 远距离锁敌批）。</summary>
        private int _scanBatch;

 /// <summary>下一次性能调试日志的时刻（秒，Mission.CurrentTime；0 = 尚未排定）。</summary>
        private float _nextPerfLogTime;

        private object _lastMission;

 /// <summary>agent.Index → 上次下令时刻（agent.Index 跨场复用 ⇒ 换 Mission 必须清）。</summary>
        private readonly Dictionary<int, float> _lastOrderTime = new Dictionary<int, float>(128);

 /// <summary>agent.Index → 上一次动作（只在动作变化时打一行日志，避免刷屏）。</summary>
        private readonly Dictionary<int, string> _lastAction = new Dictionary<int, string>(128);

 /// <summary>动作类型 → 本场已打条数（每类动作分别限流 MaxLogs=20，避免一类动作把额度吃光）。</summary>
        private readonly Dictionary<string, int> _logCountsByAction = new Dictionary<string, int>(16);
 /// <summary>最近敌兵缓存：agent.Index → 上次网格搜索到的最近敌兵（供每 tick 廉价距离复查）。</summary>
        private readonly Dictionary<int, Agent> _cachedEnemy = new Dictionary<int, Agent>(128);
        private readonly HashSet<int> _keepCaches = new HashSet<int>();
        private readonly List<int> _pruneList = new List<int>(128);

 /// <summary>本 tick 候选兵（全体活跃人形非坐骑 / 非玩家操控；网格构建时顺带收集；复用列表）。</summary>
        private readonly List<Agent> _candidates = new List<Agent>(256);

 /// <summary>Team.TeamIndex → TeamGrid（按阵营分组的 40 m 网格；桶 / 列表跨 tick 复用）。</summary>
        private readonly Dictionary<int, TeamGrid> _teamGrids = new Dictionary<int, TeamGrid>(4);

        public override MissionBehaviorType BehaviorType { get { return MissionBehaviorType.Other; } }

 /// <summary>编队激进模式缓存（按编队 0.5 s 刷新一次；避免每兵每 tick 读 ActiveBehavior）。</summary>
        private sealed class FormationAggroState
        {
            public int LastEvalSerial = -1;
            public int LastOrderEnum;
            public BehaviorComponent LastBehavior;
            public string LastBehaviorName = string.Empty;
            public float GraceUntil;
            public bool Initialized;
            public bool Aggressive;
            public int LastModeLogTick;
            public bool LastLoggedAggressive;
            public bool HasLoggedMode;
        }

 /// <summary>
 /// 一组阵营的 2D 网格：每个 tick BeginTick 把上一 tick 的桶清空放回池（List 对象复用），
 /// Add 时从池取桶，不每 tick 新建桶 / 列表。
 /// </summary>
        private sealed class TeamGrid
        {
            public Team Team;
            private readonly Dictionary<long, List<Agent>> _cells = new Dictionary<long, List<Agent>>(64);
            private readonly Stack<List<Agent>> _pool = new Stack<List<Agent>>(64);

            public TeamGrid(Team team)
            {
                Team = team;
            }

            public void BeginTick()
            {
                foreach (KeyValuePair<long, List<Agent>> kv in _cells)
                {
                    List<Agent> list = kv.Value;
                    list.Clear();
                    _pool.Push(list);
                }
                _cells.Clear();
            }

            public void Add(long key, Agent agent)
            {
                List<Agent> list;
                if (!_cells.TryGetValue(key, out list))
                {
                    list = _pool.Count > 0 ? _pool.Pop() : new List<Agent>(8);
                    _cells[key] = list;
                }
                list.Add(agent);
            }

            public bool TryGetCell(long key, out List<Agent> bucket)
            {
                return _cells.TryGetValue(key, out bucket);
            }
        }

        public override void OnMissionTick(float dt)
        {
            try
            {
                if (!MountModSettings.EnableFeaturesCached)
                    return;

                Mission mission = Mission.Current;
                if (mission == null)
                    return;

                ResetIfNewMission(mission);

 // 主开关关掉：把之前接管的索敌还原、清缓存，然后零遍历退出（关掉后不改任何行为）
                if (!MountModSettings.RangedSkirmishCached)
                {
                    _keepCaches.Clear();
                    _cachedEnemy.Clear();
                    _pruneList.Clear();
                    if (_wasFeatureOn)
                    {
                        _wasFeatureOn = false;
                        if (MountModDebug.MasterEnabled)
                            MountModDebug.Log(Tag, "主开关=关 ⇒ 全部让行（已还原索敌接管）");
                    }
                    return;
                }
                _wasFeatureOn = true;

                _timer += dt;
                if (_timer < ScanInterval)
                    return;
                _timer = 0f;

                Scan(mission);
            }
            catch (Exception ex)
            {
 // 失败时先还原所有已接管的索敌、清缓存（finally 式），避免把 agent 留在自动索敌关闭状态
                try
                {
                    _keepCaches.Clear();
                    _cachedEnemy.Clear();
                    _pruneList.Clear();
                }
                catch (Exception ex2)
                {
                    if (MountModDebug.MasterEnabled)
                        MountModDebug.Log(Tag, "异常收尾还原索敌失败: " + ex2.Message);
                }

                int now = Environment.TickCount;
                if (_lastFailTick != 0 && unchecked(now - _lastFailTick) < 5000)
                {
                    _suppressCount++;
                    return;
                }
                _lastFailTick = now;
                string extra = _suppressCount > 0 ? string.Format("（另省略 {0} 次）", _suppressCount) : string.Empty;
                _suppressCount = 0;
                MountModSubModule.LogInfo("[失败][" + Tag + "] 单兵扫描异常: " + ex.Message + extra);
            }
        }

        private void Scan(Mission mission)
        {
            bool debugOn = MountModDebug.MasterEnabled;
            long startTs = debugOn ? Stopwatch.GetTimestamp() : 0L;
            float now = mission.CurrentTime;
            _scanSerial++;
            _keepCaches.Clear();
            _candidates.Clear();

            int batch = _scanBatch;
            _scanBatch = (batch + 1) % SearchBatchCount;
            int processed = 0;
            int moves = 0;
            int localChecks = 0;

            MBReadOnlyList<Agent> agents = mission.Agents;
            if (agents == null)
            {
                PruneCaches();
                return;
            }

 // ① 每 tick 只做一次全场遍历：建 40 m 网格（按 Team 分组，桶跨 tick 复用），收集全体候选（不筛弹药）
            BuildAgentGrid(agents);

 // 22:49 维护者定：冲锋 = 游射（单兵层）。每 tick 遍历全体候选——先筛出真正有远程武器的兵，
 // 只对有弹药的远程兵每 tick 做本地 3×3 敌兵搜索与走位（不等批次、不依赖缓存）；没箭交回原生骑兵逻辑；
 // 分批 7×7 / 120 m 只负责远距离锁最近敌兵（目标缓存）。
            for (int i = 0; i < _candidates.Count; i++)
            {
                Agent a = _candidates[i];
                if (a == null)
                    continue;
                if (!IsAgentAiWritable(a))
                {
                    ClearAgentState(a);
                    continue;
                }
                int idx = a.Index;
                HumanAIComponent comp;
                bool hasAmmo = false;
                bool hasRangedAny = false;
                try
                {
                    comp = a.HumanAIComponent;
                    if (comp != null)
                    {
                        hasAmmo = a.HasRangedWeapon(true);
                        hasRangedAny = hasAmmo || a.HasRangedWeapon(false);
                    }
                }
                catch (Exception ex)
                {
                    if (MountModDebug.MasterEnabled)
                        MountModDebug.Log(Tag, "HasRangedWeapon 异常 #" + idx + ": " + ex.Message);
                    ClearAgentState(a);
                    continue;
                }
                if (comp == null)
                {
                    ClearAgentState(a);
                    continue;
                }
 // 无远程武器的近战兵不归本行为管（不记让行 / 不参与本地复查）；若残留跟踪则清掉
                if (!hasAmmo && !hasRangedAny)
                {
                    if (_cachedEnemy.ContainsKey(idx))
                        ClearAgentState(a);
                    continue;
                }

 // 禁止射击 = 近战开关（22:15）：只对有远程武器的兵全部让行（还原自动索敌、清缓存、不走位）
                if (IsFormationHoldYourFire(a))
                {
                    LogActionOnce(a, a.Formation, null, -1f, "让行(禁止射击)");
                    ClearAgentState(a);
                    continue;
                }

 // 23:31 维护者定：只接管有弹药的远程兵；没箭 = 骑兵，交回原生骑兵逻辑
                if (!hasAmmo)
                {
                    LogActionOnce(a, a.Formation, null, -1f, "让行(无弹药)");
                    ClearAgentState(a);
                    continue;
                }
                processed++;

                Agent farEnemy = null;
                float farDist = float.MaxValue;
                bool inBatch = IsInBatch(idx, batch);
                    if (inBatch)
                    {
 // 分批 7×7 / 120 m：只负责「远距离锁最近敌兵」
                        Agent enemy = null;
                        try { enemy = FindClosestEnemyInGrid(a, GridCellRadius, MaxSearchRadius); }
                        catch (Exception ex)
                        {
                            if (MountModDebug.MasterEnabled)
                                MountModDebug.Log(Tag, "网格索敌异常 #" + idx + ": " + ex.Message);
                            enemy = null;
                        }
                        if (enemy == null)
                        {
                            LogActionOnce(a, a.Formation, null, -1f, "让行(无目标)");
                            ClearAgentState(a);
                            continue;
                        }
                        _cachedEnemy[idx] = enemy;
                        _keepCaches.Add(idx);
                        farEnemy = enemy;
                        farDist = a.Position.AsVec2.Distance(enemy.Position.AsVec2);

                    }
                    else
                    {
 // 非本批：保持已有目标缓存 / 校验其有效；不再用缓存决定是否走位（走位看本地搜索）
                        Agent cached;
                        if (_cachedEnemy.TryGetValue(idx, out cached) && cached != null)
                        {
                            if (!IsValidEnemy(a, cached))
                            {
                                LogActionOnce(a, a.Formation, null, -1f, "让行(无目标)");
                                ClearAgentState(a);
                            }
                            else
                            {
                                _keepCaches.Add(idx);
                                farEnemy = cached;
                                farDist = a.Position.AsVec2.Distance(cached.Position.AsVec2);
                            }
                        }
                    }

 // 单兵层（22:49）：走位门槛 / 冷却 / 侧向权重
                bool mounted = a.MountAgent != null;
                float nearDist;
                float cooldown;
                float lateralWeight;
                bool aggressive = IsFormationAggressive(a, now);
                if (mounted)
                    nearDist = aggressive ? NearDistanceMountedCharge : NearDistanceMounted;
                else
                    nearDist = aggressive ? NearDistanceFootCharge : NearDistanceFoot;
                cooldown = aggressive ? PerAgentCooldownCharge : PerAgentCooldownSeconds;
                lateralWeight = aggressive ? LateralWeightCharge : LateralWeight;

 // ② 每 tick 对所有有弹药的合格兵做一次本地 3×3 敌兵搜索（不等批次、不依赖缓存）
                localChecks++;
                Vec2 myPos = a.Position.AsVec2;
                Agent localEnemy = FindClosestEnemyInGrid(a, LocalCellRadius, nearDist + LocalRecheckMargin);
                float localDist = float.MaxValue;
                if (localEnemy != null)
                    localDist = myPos.Distance(localEnemy.Position.AsVec2);

                if (localEnemy == null || localDist >= nearDist)
                {
 // 本地没有进到 nearDist 的敌兵：不走位；远距离目标仍维持原锁定 / 交回日志
                    if (farEnemy != null && farDist >= nearDist)
                        LogActionOnce(a, a.Formation, farEnemy, farDist, "待机(远)");
                    continue;
                }

 // 与既有单兵脱战共用「已接管」判定（弱互斥）
                if (comp.HasTimedScriptedFrame)
                {
                    LogActionOnce(a, a.Formation, localEnemy, localDist, "让行(已有脚本帧)");
                    continue;
                }

                float last;
                if (_lastOrderTime.TryGetValue(idx, out last) && now - last < cooldown)
                    continue;

 // 方向 = 远离敌群中心 + 侧向分量（激进 0.8 / 普通 0.5）
                Vec2 enemyPos = localEnemy.Position.AsVec2;
                Vec2 enemyCenter = enemyPos;
                try
                {
                    if (localEnemy.Formation != null)
                    {
                        Vec2 center = localEnemy.Formation.CachedMedianPosition.AsVec2;
                        if (!float.IsNaN(center.x) && !float.IsNaN(center.y))
                            enemyCenter = center;
                    }
                }
                catch (Exception ex)
                {
                    if (MountModDebug.MasterEnabled)
                        MountModDebug.Log(Tag, "读取敌群中心异常 #" + a.Index + ": " + ex.Message);
                }

                Vec2 away = myPos - enemyCenter;
                if (away.LengthSquared < 0.01f)
                    away = myPos - enemyPos;
                if (away.LengthSquared < 0.01f)
                    continue;
                away.Normalize();

                Vec2 lateral = new Vec2(-away.y, away.x);
                float side = (a.Index & 1) == 0 ? 1f : -1f;
                Vec2 dir = away + lateral * (lateralWeight * side);
                if (dir.LengthSquared < 0.01f)
                    dir = away;
                dir.Normalize();

                float pull = mounted ? PullDistanceMounted : PullDistanceFoot;
                float seconds = mounted ? PullSecondsMounted : PullSecondsFoot;
                Vec2 target = myPos + dir * pull;
                if (float.IsNaN(target.x) || float.IsNaN(target.y))
                    continue;
                float dirRad = (float)Math.Atan2(dir.y, dir.x);

                if (!IsAgentAiWritable(a) || comp.HasTimedScriptedFrame)
                {
                    ClearAgentState(a);
                    continue;
                }
                try
                {
                    comp.SetScriptedPositionAndDirectionTimed(target, dirRad, seconds);
                }
                catch (Exception ex)
                {
                    if (MountModDebug.MasterEnabled)
                        MountModDebug.Log(Tag, "下发脚本移动异常 #" + a.Index + ": " + ex.Message);
                    ClearAgentCache(idx);
                    continue;
                }

                _lastOrderTime[idx] = now;
                moves++;
                LogActionOnce(a, a.Formation, localEnemy, localDist, "侧移后撤");
            }

            PruneCaches();

            if (debugOn)
            {
                try
                {
                    double elapsedMs = (Stopwatch.GetTimestamp() - startTs) * 1000.0 / Stopwatch.Frequency;
                    if (_nextPerfLogTime <= 0f)
                    {
                        _nextPerfLogTime = now + PerfLogIntervalSeconds;
                    }
                    else if (now >= _nextPerfLogTime)
                    {
                        _nextPerfLogTime = now + PerfLogIntervalSeconds;
                        MountModDebug.Log(Tag, string.Format(
                            "扫描耗时 {0:F2} ms｜本 tick 处理 {1} 兵｜走位 {2}｜本地复查 {3} 兵",
                            elapsedMs, processed, moves, localChecks));
                    }
                }
                catch { }
            }
        }

 /// <summary>
 /// 全场遍历一次：按 Team 分组把存活人形放进 40 m 网格；同时收集全体候选
 /// （活跃人形 / 非坐骑 / 非玩家操控；HasRangedWeapon / HoldYourFire / 弹药在 Scan 主循环里逐兵判）。
 /// </summary>
        private void BuildAgentGrid(MBReadOnlyList<Agent> agents)
        {
            foreach (KeyValuePair<int, TeamGrid> kv in _teamGrids)
                kv.Value.BeginTick();
            _candidates.Clear();

            for (int i = 0; i < agents.Count; i++)
            {
                Agent a = agents[i];
                if (a == null || !a.IsActive() || !a.IsHuman)
                    continue;
                Team team = a.Team;
                if (team == null || a.Formation == null)
                    continue;
                int teamId = team.TeamIndex;
                TeamGrid grid;
                if (!_teamGrids.TryGetValue(teamId, out grid))
                {
                    grid = new TeamGrid(team);
                    _teamGrids[teamId] = grid;
                }
                else
                {
                    grid.Team = team;
                }

                Vec2 p = a.Position.AsVec2;
                grid.Add(CellKey(CellCoord(p.x), CellCoord(p.y)), a);

                // 只接管已进入有效编队的单兵：Formation==null 的 Agent 没有可用的编队索引，
                // 原生异步 AI 更新在 -1 索引上会越界/空指针（防御修补批次）。
                // 这类兵仍进入网格供索敌，但不写目标/脚本帧。
                if (!a.IsMount && !a.IsPlayerControlled)
                    _candidates.Add(a);
            }
        }

 /// <summary>
 /// 网格查最近敌兵：只扫邻近 `(2*cellRadius+1)²` 格，按 `Position.AsVec2` 平方距离比较；
 /// 全量搜索用 cellRadius = GridCellRadius / radius = MaxSearchRadius（7×7 格、120 m），
 /// 本地走位复查用 cellRadius = LocalCellRadius / radius = nearDist + LocalRecheckMargin（3×3 格）。
 /// 不调用 `Mission.GetClosestEnemyAgent`。没找到返回 null。
 /// </summary>
        private Agent FindClosestEnemyInGrid(Agent agent, int cellRadius, float radius)
        {
            try
            {
                if (agent == null || agent.Team == null || cellRadius < 0 || radius <= 0f)
                    return null;
                Team myTeam = agent.Team;
                if (myTeam == null) return null;
                int myTeamIdx = myTeam.TeamIndex;
                Vec2 p = agent.Position.AsVec2;
                int cx = CellCoord(p.x);
                int cy = CellCoord(p.y);
                float maxSq = radius * radius;
                float bestSq = float.MaxValue;
                Agent best = null;

                foreach (KeyValuePair<int, TeamGrid> kv in _teamGrids)
                {
                    TeamGrid grid = kv.Value;
                    if (grid == null || grid.Team == null)
                        continue;
                    if (grid.Team.TeamIndex == myTeamIdx)
                        continue;
                    if (!grid.Team.IsEnemyOf(myTeam))
                        continue;

                    for (int dx = -cellRadius; dx <= cellRadius; dx++)
                    {
                        int gx = cx + dx;
                        for (int dy = -cellRadius; dy <= cellRadius; dy++)
                        {
                            List<Agent> bucket;
                            if (!grid.TryGetCell(CellKey(gx, cy + dy), out bucket) || bucket == null)
                                continue;
                            for (int i = 0; i < bucket.Count; i++)
                            {
                                Agent o = bucket[i];
                                if (o == null || ReferenceEquals(o, agent))
                                    continue;
                                float sq = o.Position.AsVec2.DistanceSquared(p);
                                if (sq > maxSq || sq >= bestSq)
                                    continue;
                                if (!IsValidEnemy(agent, o))
                                    continue;
                                bestSq = sq;
                                best = o;
                            }
                        }
                    }
                }
                return best;
            }
            catch (Exception ex)
            {
                if (MountModDebug.MasterEnabled)
                    MountModDebug.Log(Tag, "网格索敌异常 #" + (agent != null ? agent.Index : -1) + ": " + ex.Message);
                return null;
            }
        }

        private static bool IsInBatch(int agentIndex, int batch)
        {
            return (((agentIndex % SearchBatchCount) + SearchBatchCount) % SearchBatchCount) == batch;
        }

        private static int CellCoord(float value)
        {
            return (int)Math.Floor(value / GridCellSize);
        }

        private static long CellKey(int cellX, int cellY)
        {
            return ((long)(uint)cellX << 32) | (long)(uint)cellY;
        }

        /// <summary>能否安全对该 Agent 的原生 AI 组件下指令：必须是存活、有人形 AI 组件、且在有效编队里的兵。</summary>
        private static bool IsAgentAiWritable(Agent a)
        {
            if (a == null)
                return false;
            try
            {
                if (!a.IsActive() || !a.IsHuman)
                    return false;
                if (a.Team == null || a.Formation == null)
                    return false;
                return a.HumanAIComponent != null;
            }
            catch
            {
                return false;
            }
        }

        private void DropAgentTracking(int idx)
        {
            _cachedEnemy.Remove(idx);
        }

        private void ClearAgentState(Agent a)
        {
            if (a == null) return;
            ClearAgentCache(a.Index);
        }

        private void ClearAgentCache(int idx)
        {
            _cachedEnemy.Remove(idx);
        }

        /// <summary>清掉本 tick 未被保留的缓存（死兵 / 不再符合条件 / 不再处理）。</summary>
        private void PruneCaches()
        {
            if (_cachedEnemy.Count == 0)
            {
                _pruneList.Clear();
                return;
            }
            _pruneList.Clear();
            foreach (KeyValuePair<int, Agent> kv in _cachedEnemy)
            {
                if (!_keepCaches.Contains(kv.Key))
                    _pruneList.Add(kv.Key);
            }
            for (int i = 0; i < _pruneList.Count; i++)
                _cachedEnemy.Remove(_pruneList[i]);
            _pruneList.Clear();
        }

        private static bool IsValidEnemy(Agent agent, Agent other)
        {
            try
            {
                if (agent == null || other == null || ReferenceEquals(agent, other))
                    return false;
                if (!other.IsActive() || !other.IsHuman)
                    return false;
                // 目标必须仍在有效编队里（否则引擎 AI 的目标编队索引为 -1，会在异步更新里越界；
                // 也不能瞄正在逃跑/撤退的兵，避免目标立刻失编队/失效）。
                if (other.Formation == null || other.IsRunningAway)
                    return false;
                if (other.Team == null || agent.Team == null || other.Team == agent.Team)
                    return false;
                return other.Team.IsEnemyOf(agent.Team);
            }
            catch (Exception ex)
            {
                if (MountModDebug.MasterEnabled)
                    MountModDebug.Log(Tag, "敌兵校验异常: " + ex.Message);
                return false;
            }
        }

 /// <summary>编队缓存键：TeamIndex + Formation.Index（同一场唯一）。</summary>
        private static long FormationAggroKey(Formation f)
        {
            int teamId = f.Team != null ? f.Team.TeamIndex : -1;
            return ((long)teamId << 32) | (uint)f.Index;
        }

 /// <summary>
 /// 激进模式（23:26 F6 返工；替代旧 IsFormationChargeOrder）：
 /// 订单 == Charge，或编队活跃行为类名含 Skirmish（BehaviorMountedSkirmish / BehaviorHorseArcherSkirmish /
 /// BehaviorSkirmish 等；FormationAI.ActiveBehavior 为公开属性、可空，v1.3/v1.4/v1.5 一致），
 /// 或编队活跃行为 / 订单变化后 3 s 过渡宽限内 ⇒ true（骑射 30/15 m、0.3 s、0.8）。
 /// 活跃行为名 / 订单 / 宽限按编队缓存，每个 0.5 s 扫描 tick 每编队只刷新一次（不每兵每 tick 反射）。
 /// 调试日志：模式变化或每编队 5 s 一条「编队[i] 模式=激进/普通（订单=…｜行为=…｜宽限剩余=… s）」。
 /// </summary>
        private bool IsFormationAggressive(Agent a, float missionNow)
        {
            try
            {
                Formation f = a != null ? a.Formation : null;
                if (f == null)
                    return false;
                long key = FormationAggroKey(f);
                FormationAggroState st;
                if (!_formationAggro.TryGetValue(key, out st))
                {
                    st = new FormationAggroState();
                    _formationAggro[key] = st;
                }
                if (st.LastEvalSerial != _scanSerial)
                {
                    st.LastEvalSerial = _scanSerial;
                    int orderEnum = (int)f.GetReadonlyMovementOrderReference().OrderEnum;
                    BehaviorComponent active = null;
                    string behaviorName = string.Empty;
                    try
                    {
                        FormationAI ai = f.AI;
                        if (ai != null)
                            active = ai.ActiveBehavior;
                        if (active != null)
                            behaviorName = active.GetType().Name;
                    }
                    catch (Exception ex)
                    {
                        if (MountModDebug.MasterEnabled)
                        {
                            int nowTick = Environment.TickCount;
                            if (_lastOrderReadFailTick == 0 || unchecked(nowTick - _lastOrderReadFailTick) >= 5000)
                            {
                                _lastOrderReadFailTick = nowTick;
                                MountModDebug.Log(Tag, "读取编队活跃行为异常 编队[" + f.Index + "]: " + ex.Message);
                            }
                        }
                    }
                    bool skirmish = behaviorName.IndexOf("Skirmish", StringComparison.OrdinalIgnoreCase) >= 0;
                    if (st.Initialized
                        && (st.LastOrderEnum != orderEnum
                            || !ReferenceEquals(st.LastBehavior, active)
                            || !string.Equals(st.LastBehaviorName, behaviorName, StringComparison.Ordinal)))
                    {
                        st.GraceUntil = missionNow + AggressiveTransitionGraceSeconds;
                    }
                    st.Initialized = true;
                    st.LastOrderEnum = orderEnum;
                    st.LastBehavior = active;
                    st.LastBehaviorName = behaviorName;
                    st.Aggressive = orderEnum == (int)MovementOrder.MovementOrderEnum.Charge
                        || skirmish
                        || missionNow < st.GraceUntil;

                    if (MountModDebug.MasterEnabled)
                    {
                        int nowTick = Environment.TickCount;
                        bool modeChanged = !st.HasLoggedMode || st.LastLoggedAggressive != st.Aggressive;
                        if (modeChanged || st.LastModeLogTick == 0 || unchecked(nowTick - st.LastModeLogTick) >= 5000)
                        {
                            st.LastModeLogTick = nowTick;
                            st.LastLoggedAggressive = st.Aggressive;
                            st.HasLoggedMode = true;
                            float graceLeft = Math.Max(0f, st.GraceUntil - missionNow);
                            MountModDebug.Log(Tag, string.Format(
                                "编队[{0}] 模式={1}（订单={2}｜行为={3}｜宽限剩余={4:F1} s）",
                                f.Index, st.Aggressive ? "激进" : "普通", (MovementOrder.MovementOrderEnum)orderEnum,
                                string.IsNullOrEmpty(behaviorName) ? "-" : behaviorName, graceLeft));
                        }
                    }
                }
                return st.Aggressive;
            }
            catch (Exception ex)
            {
                if (MountModDebug.MasterEnabled)
                {
                    int nowTick = Environment.TickCount;
                    if (_lastOrderReadFailTick == 0 || unchecked(nowTick - _lastOrderReadFailTick) >= 5000)
                    {
                        _lastOrderReadFailTick = nowTick;
                        MountModDebug.Log(Tag, "读取编队指令 / 活跃行为异常 #" + (a != null ? a.Index : -1) + ": " + ex.Message);
                    }
                }
                return false;
            }
        }

 /// <summary>编队 FiringOrder 是否 HoldYourFire（禁止射击 = 近战开关；v1.5 Formation.FiringOrder 公开 getter）。</summary>
        private static bool IsFormationHoldYourFire(Agent a)
        {
            try
            {
                Formation f = a != null ? a.Formation : null;
                if (f == null)
                    return false;
                return f.FiringOrder.OrderEnum == FiringOrder.RangedWeaponUsageOrderEnum.HoldYourFire;
            }
            catch (Exception ex)
            {
                if (MountModDebug.MasterEnabled)
                    MountModDebug.Log(Tag, "读取射击指令异常 #" + (a != null ? a.Index : -1) + ": " + ex.Message);
                return false;
            }
        }

        private void LogActionOnce(Agent a, Formation f, Agent enemy, float dist, string action)
        {
            int key = a.Index;
            string prev;
            if (_lastAction.TryGetValue(key, out prev) && prev == action)
                return;
            _lastAction[key] = action;

            if (!MountModDebug.MasterEnabled)
                return;
            int actionCount;
            _logCountsByAction.TryGetValue(action, out actionCount);
            if (actionCount >= MaxLogs)
                return;
            _logCountsByAction[action] = actionCount + 1;

            string kind = a.MountAgent != null ? "骑射" : "射手";
            string enemyText = enemy != null ? "#" + enemy.Index : "-";
            string distText = dist >= 0f ? dist.ToString("F1") + " m" : "-";
            int ammo = GetRangedAmmo(a);
            MountModDebug.Log(Tag, string.Format(
                "#{0}（编队[{1}] {2}）最近敌兵 {3} 距 {4}｜弹 {5}｜动作={6}",
                a.Index, f != null ? f.Index : -1, kind, enemyText, distText, ammo, action));
        }

        private static int GetRangedAmmo(Agent a)
        {
            try
            {
                MissionEquipment eq = a.Equipment;
                if (eq == null)
                    return 0;
                int total = 0;
                for (EquipmentIndex i = EquipmentIndex.WeaponItemBeginSlot; i < EquipmentIndex.NumAllWeaponSlots; i++)
                {
                    if (eq[i].IsEmpty)
                        continue;
                    if (eq[i].GetRangedUsageIndex() < 0)
                        continue;
 // 小修：单发消耗品（ModifiedMaxAmount <= 1）原版 GetAmmoAmount 会直接返回 MaxAmount（=1），
 // 即使 Amount==0 也报 1；消耗品改读实际 Amount，修掉「弹 1｜让行(无弹药)」假象。
                    if (eq[i].IsAnyConsumable())
                        total += eq[i].Amount;
                    else
                        total += eq.GetAmmoAmount(i) + eq[i].Ammo;
                }
                return total;
            }
            catch (Exception ex)
            {
                if (MountModDebug.MasterEnabled)
                    MountModDebug.Log(Tag, "读取弹药数异常: " + ex.Message);
                return 0;
            }
        }

        private void ResetIfNewMission(Mission mission)
        {
            if (ReferenceEquals(mission, _lastMission))
                return;
            _lastMission = mission;
            _lastOrderTime.Clear();
            _lastAction.Clear();
            _cachedEnemy.Clear();
            _keepCaches.Clear();
            _pruneList.Clear();
            _candidates.Clear();
            _formationAggro.Clear();
            _scanSerial = 0;
            _teamGrids.Clear();
            _logCountsByAction.Clear();
            _timer = 0f;
            _scanBatch = 0;
            _nextPerfLogTime = 0f;
            _wasFeatureOn = true;
        }
    }
}
