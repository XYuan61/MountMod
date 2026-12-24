using System;
using HarmonyLib;
using TaleWorlds.MountAndBlade;

namespace MountMod
{
    /// <summary>
    /// 【骑兵阵型间距】让 AI 骑兵编队用原生的 **`Loose`** 档（间距 6），而不是默认的 `Line`（间距 2）。
    ///
    /// 【为什么是这个改法（反编译 v1.4 逐条核过）】
    ///   · 原生**已经有"散阵"这一档**：`ArrangementOrderEnum.Loose`（`ArrangementOrder.cs:12-22`），
    ///     间距表在 `ArrangementOrder.cs:61-73`：`Loose → 6`｜`ShieldWall/Square → 0`｜其余（含 `Line`）→ **2**。
    ///   · 但**骑兵永远拿不到 `Loose`**：骑兵把阵型写成 `Line`/`Skein` 的地方只有 4 处
    ///     （`BehaviorTacticalCharge:253-256`、`BehaviorMountedSkirmish:183`、`BehaviorHorseArcherSkirmish:32`、
    ///       `BehaviorCavalryScreen:101` / `BehaviorDestroySiegeWeapons:98`），而 `Loose` 只被步兵/守备类 behavior 使用
    ///     ⇒ **这就是"骑兵挤作一团"的第一条结构性原因**。
    ///   · 间距数字（`Formation.cs:2864-2882`）：
    ///     `CavalryInterval(s) = 0.18 + 0.32s`、`CavalryDistance(s) = 1.7 + 0.3s`
    ///     ⇒ spacing=2 时骑兵左右只有 **0.82 m**（马宽约 0.8~1 m，**本来就贴着**）；
    ///        spacing=6（Loose）时左右 **2.10 m**、前后 **3.50 m**。
    ///   · ✅ **2026-10-24 复核已证伪**：曾怀疑 `OrderController.cs:1358-1381` 会把 `UnitSpacing` 压到 0 ——
    ///     实际它压的是**局部变量** `unitSpacingReduction`，只喂给**模拟用**的 `SimulateNewOrderWithFrameAndWidth`，
    ///     **从不写回 `Formation.UnitSpacing`** ⇒ `Loose` 的 6 不会被后续命令压掉。
    ///   · ⭐ 排间距（`OrderController.cs:1380-1390` `GetGapBetweenLinesOfFormation`）：骑兵 = `2 + unitSpacing * 0.6`
    ///     ⇒ `Line`(2) = **3.2 m**、`Loose`(6) = **5.6 m**；而马身长约 2.4 m
    ///     ⇒ `Line` 下前后**物理重叠**，这就是"挤作一团"的定量解释。
    ///
    /// 【为什么只改"入参"而不是去改状态】
    ///   只把传进来的 `order` 换掉 ⇒ **不写任何状态、不留需要清理的残留**、失败可一行回滚。
    ///   而且 `Loose` 与 `Line` **共用同一个 `LineFormation` 实现**（`ArrangementOrder.cs:116-123` 的 default 分支）
    ///   ⇒ 阵型形状不变，**唯一变量就是 spacing**，便于判断效果到底来自哪里。
    ///
    /// 【副作用面（已核）】
    ///   · `Loose` 的 `_runRestriction = 0.9`，`Line` 是 `0.8`（`ArrangementOrder.cs:86-99`）
    ///     ⇒ **骑兵在 Move 类订单下的限速系数会从 0.8 抬到 0.9**（可能跑得稍快一点）——验收时专门盯这一条。
    ///   · 士气：`SandboxBattleMoraleModel.cs:85-89` 把 `Line` 与 `Loose` 归**同一组** ⇒ 无差；
    ///     `SandboxAgentStatCalculateModel` 只特判 `ShieldWall`；`OrderController.cs:1588` 只特判 `Column` ⇒ 无差。
    ///
    /// 【只动 AI 编队】
    ///   玩家自己的编队不动（延续本项目一贯原则：只增强 AI 侧，不改玩家手感）。
    ///
    /// 【回滚】
    ///   一行：`MountModSubModule` 里把 `MountModCavalryArrangementPatch.Apply(HarmonyInstance);` 删掉；
    ///   或者把本文件的 `Enabled` 改 `false`（立即变空操作，不用重编部署）。
    /// </summary>
    internal static class MountModCavalryArrangementPatch
    {
        /// <summary>日志标签（检索用）</summary>
        internal const string Tag = "骑兵阵型";

        private static Harmony _harmony;
        private static System.Reflection.MethodInfo _target;
        private static bool _applied;

        /// <summary>换了多少次阵（诊断计数，不是配额）</summary>
        private static int _rewriteCount;

        /// <summary>
        /// Postfix 量具的打印配额。
        /// WHY：本项目的 200vs200 卡顿事故根因之一就是**热路径写日志**；`LogInfo` 每次都落盘。
        /// 一次战斗里 AI 骑兵编队通常 &lt; 20 个，所以 30 条足够"证明生效"，又不会刷屏。
        /// ⚠️ 计数按 `Mission` 重置（`Mission.Current` 引用一变就清零），否则第二场就一条都不打。
        /// </summary>
        private const int MaxPostfixLogs = 30;
        private static int _postfixCount;
        private static object _lastMission;

        /// <summary>一行开关：出问题改 false 即可立即失效（比删挂载行更快，也不用重编）</summary>
        internal static bool Enabled = true;

        internal static void Apply(Harmony harmony)
        {
            try
            {
                if (_applied)
                {
                    MountModSubModule.LogInfo("[" + Tag + "] 已挂载过，跳过重复挂载");
                    return;
                }
                if (harmony == null)
                {
                    MountModSubModule.LogError("[" + Tag + "] harmony 为空，无法挂载", null);
                    return;
                }
                _harmony = harmony;

                _target = AccessTools.Method(typeof(Formation), "SetArrangementOrder",
                    new Type[] { typeof(ArrangementOrder) });
                if (_target == null)
                {
                    MountModSubModule.LogError("[" + Tag + "] 找不到 Formation.SetArrangementOrder（版本不符？）", null);
                    return;
                }

                harmony.Patch(_target,
                    prefix: new HarmonyMethod(
                        typeof(MountModCavalryArrangementPatch).GetMethod(nameof(Prefix),
                            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)),
                    postfix: new HarmonyMethod(
                        typeof(MountModCavalryArrangementPatch).GetMethod(nameof(Postfix),
                            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)));

                _applied = true;
                MountModSubModule.LogInfo("[" + Tag + "] 已挂载 Formation.SetArrangementOrder Prefix"
                    + "（AI 骑兵 Line→Loose：左右间距 0.82m→2.10m / 前后 2.30m→3.50m）");
            }
            catch (Exception ex)
            {
                MountModSubModule.LogError("[" + Tag + "] 挂载异常", ex);
            }
        }

        internal static void Remove(Harmony harmony)
        {
            try
            {
                if (harmony != null && _target != null)
                {
                    harmony.Unpatch(_target, HarmonyPatchType.All, MountModSubModule.ModUniqueId);
                }
                _applied = false;
                MountModSubModule.LogInfo("[" + Tag + "] 补丁已卸载");
            }
            catch (Exception ex)
            {
                MountModSubModule.LogError("[" + Tag + "] 卸载异常", ex);
            }
        }

        /// <summary>
        /// 只在「AI 的骑兵/骑射编队」+「原本想用 Line」时，把入参换成原生 `Loose`。
        /// ⚠️ 其它任何情况一律不动（包括玩家编队、Skein、Column、Scatter…）。
        /// </summary>
        private static void Prefix(Formation __instance, ref ArrangementOrder order)
        {
            try
            {
                if (!Enabled) return;
                if (__instance == null || order == null) return;
                if (order.OrderEnum != ArrangementOrder.ArrangementOrderEnum.Line) return;

                FormationQuerySystem q = __instance.QuerySystem;
                if (q == null) return;
                if (!q.IsCavalryFormation && !q.IsRangedCavalryFormation) return;

                // 只跳过「玩家亲自指挥」的编队；交给 AI 代管的照改。
                // ⚠️ 2026-10-24 修正：原先写的是 `if (__instance.PlayerOwner != null) return;` ——
                //    那是**错的**：`AssignPlayerRoleInTeamMissionController.OnTeamDeployed` 里
                //    `if (team.IsPlayerGeneral) foreach (Formation item in team.FormationsIncludingEmpty)
                //        item.PlayerOwner = Mission.InitialPlayerAgent;`
                //    ⇒ 玩家当总指挥时（单人战役默认），**己方所有编队**的 PlayerOwner 都等于玩家
                //    ⇒ 旧判据会让本补丁对己方 AI 骑兵**完全不生效**，只剩敌方生效。
                //    正确判据是 `Formation.IsAIControlled`（`Formation.cs:184`，默认 true，
                //    由 `SetControlledByAI`（`:804`）在玩家亲自接管/放手时切换）。
                if (!__instance.IsAIControlled) return;

                order = ArrangementOrder.ArrangementOrderLoose;

                _rewriteCount++;
                // 热路径纪律：只在头几次与每 100 次打一行（一次战斗里骑兵换阵次数很少，这里主要是防异常刷屏）
                if (_rewriteCount <= 5 || (_rewriteCount % 100) == 0)
                {
                    int units = 0;
                    try { units = __instance.CountOfUnits; } catch { }
                    MountModSubModule.LogInfo(string.Format(
                        "[{0}] 骑兵编队换阵：Line → Loose（单位数={1}｜累计第 {2} 次）", Tag, units, _rewriteCount));
                }
            }
            catch (Exception ex)
            {
                MountModSubModule.LogError("[" + Tag + "] Prefix 异常", ex);
            }
        }

        /// <summary>
        /// Postfix：**只用来量结果** —— 换阵之后把该编队「真实生效」的间距打出来。
        /// WHY：原来只有"换阵了"这一行日志，它证不了"间距真的变大了"。
        ///   判据要判**结果**、不能判"函数走完了"。`Formation.Interval` / `.Distance`
        ///   （`Formation.cs:520` / `:545`）是**按骑兵公式算出的实际米数**（已乘
        ///   `Arrangement.IntervalMultiplier`）⇒ 它才是玩家眼睛能看到的东西。
        /// 调用量：一次战斗里 AI 骑兵换阵次数很少 ⇒ 每次都打，不做计数节流。
        /// ⚠️ 玩家**亲自指挥**的编队不会走到这里（Prefix 已 return），所以日志里出现的都是 AI 编队。
        /// </summary>
        private static void Postfix(Formation __instance)
        {
            try
            {
                if (!Enabled || __instance == null) return;
                if (__instance.ArrangementOrder.OrderEnum != ArrangementOrder.ArrangementOrderEnum.Loose) return;

                FormationQuerySystem q = __instance.QuerySystem;
                if (q == null) return;
                if (!q.IsCavalryFormation && !q.IsRangedCavalryFormation) return;

                // 换场次就重置配额
                object m = Mission.Current;
                if (!ReferenceEquals(m, _lastMission))
                {
                    _lastMission = m;
                    _postfixCount = 0;
                }
                if (_postfixCount >= MaxPostfixLogs) return;
                _postfixCount++;

                MountModSubModule.LogInfo(string.Format(
                    "[{0}] Loose 已生效：UnitSpacing={1}｜左右间距={2:F2} m｜纵深={3:F2} m｜单位数={4}",
                    Tag, __instance.UnitSpacing, __instance.Interval, __instance.Distance, __instance.CountOfUnits));
            }
            catch (Exception ex)
            {
                MountModSubModule.LogError("[" + Tag + "] Postfix 异常", ex);
            }
        }
    }
}
