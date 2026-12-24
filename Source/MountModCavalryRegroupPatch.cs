using System;
using System.Reflection;
using HarmonyLib;
using MountMod.Core;
using TaleWorlds.MountAndBlade;

namespace MountMod
{
    /// <summary>
    /// 骑兵「冲锋后重整」：把原生那个**从未被启用**的 <c>BehaviorRegroup</c> 打开给 AI 骑兵编队。
    ///
    /// ⭐【为什么这一招几乎不用自己写逻辑】（2026-09-19 反编译实证）
    ///   原生 <c>BehaviorRegroup.GetAiWeight()</c>（`BehaviorRegroup.cs:31-40`）**已经写好了
    ///   「冲锋后队形散了 ⇒ 该重整」的判断**：
    ///     <code>
    ///     float behaviorCoherence = Formations 的 ActiveBehavior.BehaviorCoherence;   // ← 看「上一个行为」
    ///     return Lerp(0.1f, 1.2f, Clamp(behaviorCoherence * (队形散乱度 + 1) / (理想间距 + 1), 0, 3) / 3);
    ///     </code>
    ///   而各行为的 <c>BehaviorCoherence</c> 恰好是：
    ///     · <c>BehaviorRegroup</c>（重整）= **1.0**（`BehaviorRegroup.cs:11`）
    ///     · <c>BehaviorCharge</c> / <c>BehaviorTacticalCharge</c>（冲锋）= **0.5**（各自构造）
    ///     · <c>BehaviorPullBack</c>（后撤）= 0.2
    ///   ⇒ **原生原意就是「冲锋（0.5）→ 队形冲散 → 触发重整（1.0）」，只差最后那句赋权没写。**
    ///   ⇒ 所以本补丁**只负责赋权重**，不自己判断"卡没卡住"——判断交给原生那套打分。
    ///
    /// ⭐【为什么挂在 `SetDefaultBehaviorWeights`】
    ///   各 Tactic 每次重算都会 `ResetBehaviorWeights()`（**清零全部权重**）→ `SetDefaultBehaviorWeights(f)`
    ///   （重建 4 项基线：Charge / PullBack / Stop / Reserve）。若在别处赋权会被清掉；
    ///   而 `SetDefaultBehaviorWeights(Formation f)` 是「权重基线重建」的**唯一入口且带 Formation 参数**，
    ///   在它的 Postfix 里补一句最精准，且不会被后续流程覆盖。
    ///   ⚠️ 反过来**不能**只 patch `ResetBehaviorWeights()` —— 清零之后原生还会重建基线
    ///      （不过基线不含 Regroup，所以那条路其实也可行；这里选参数更直接的这条）。
    ///
    /// 【安全性】
    ///   · 只对 <c>Formation.IsAIControlled</c> 的编队生效 ⇒ **玩家自己带的编队不受影响**（延续本项目一贯原则）；
    ///   · 只对 <c>IsCavalryFormation || IsRangedCavalryFormation</c> 生效；
    ///   · <c>SetBehaviorWeight&lt;T&gt;</c> 在行为池里找不到 T 时会 `throw new MBException`（`FormationAI.cs:130`）
    ///     ⇒ **全程 try/catch**，异常只记一行、绝不影响原生 AI。
    ///   ⚠️ 行为池由 `TeamAIGeneral.OnUnitAddedToFormationForTheFirstTime`（`TeamAIGeneral.cs:65`）在
    ///      **首次加人时一次性建好**，其中就含 `BehaviorRegroup` ⇒ 正常情况下一定找得到。
    ///
    /// ⚠️【挂载时机】遵守 `内部开发规范` 铁律第 9 条：**绝不在模块加载期 patch**，
    ///   由 `MountModSubModule.OnBeforeMissionBehaviorInitialize` 在**进入战斗前**挂载。
    /// </summary>
    internal static class MountModCavalryRegroupPatch
    {
        /// <summary>日志标签（检索用）。</summary>
        internal const string Tag = "骑兵重整";

        private static MethodInfo _target;
        private static bool _applied;
        private static int _lastFailTick;
        private static int _suppressCount;

        private const int FailIntervalMs = 5000;

        /// <summary>
        /// 挂载补丁（幂等）。找不到目标只记一行，绝不抛给调用方。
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

                // 目标是 public static void SetDefaultBehaviorWeights(Formation f)（TacticComponent.cs:581）
                _target = AccessTools.Method(typeof(TacticComponent), "SetDefaultBehaviorWeights",
                    new Type[] { typeof(Formation) });
                if (_target == null)
                {
                    MountModSubModule.LogInfo("[失败][" + Tag + "] 找不到 TacticComponent.SetDefaultBehaviorWeights(Formation)，补丁未挂载（骑兵重整功能不可用）");
                    return;
                }

                MethodInfo postfix = typeof(MountModCavalryRegroupPatch).GetMethod(
                    nameof(Postfix), BindingFlags.Static | BindingFlags.NonPublic);
                if (postfix == null)
                {
                    MountModSubModule.LogInfo("[失败][" + Tag + "] 找不到 Postfix 方法，补丁未挂载");
                    return;
                }

                harmony.Patch(_target, postfix: new HarmonyMethod(postfix));
                _applied = true;
                MountModSubModule.LogInfo("[" + Tag + "] 已挂载 TacticComponent.SetDefaultBehaviorWeights Postfix（骑兵冲锋后重整）");
            }
            catch (Exception ex)
            {
                MountModSubModule.LogError("骑兵重整补丁挂载失败", ex);
            }
        }

        /// <summary>按我方 owner 精确卸载（不要整类 Unpatch）。</summary>
        internal static void Remove(Harmony harmony)
        {
            try
            {
                if (harmony != null && _target != null)
                {
                    harmony.Unpatch(_target, HarmonyPatchType.All, MountModSubModule.ModUniqueId);
                    MountModSubModule.LogInfo("[" + Tag + "] 补丁已卸载");
                }
            }
            catch (Exception ex)
            {
                MountModSubModule.LogError("骑兵重整补丁卸载失败", ex);
            }
            finally
            {
                _target = null;
                _applied = false;
            }
        }

        /// <summary>
        /// 原方法执行完之后，给「AI 控制的骑兵编队」补上 <c>BehaviorRegroup</c> 的权重。
        /// 参数直接来自原生方法的入参（static 方法 ⇒ 无 <c>__instance</c>）。
        /// </summary>
        private static void Postfix(Formation f)
        {
            try
            {
                // 总开关（开发者选项里的排障总闸）
                if (!MountModSettings.EnableFeaturesCached)
                    return;

                // 本功能自己的开关 + 权重（权重 &lt;= 0 等价于关闭）
                if (!MountModSettings.CavalryRegroupOnCached)
                    return;
                float weight = MountModSettings.CavalryRegroupWeightCached;
                if (weight <= 0.01f)
                    return;

                if (f == null)
                    return;

                // 只动 AI 编队：玩家自己带的编队一律不碰
                if (!f.IsAIControlled)
                    return;

                FormationQuerySystem q = f.QuerySystem;
                if (q == null)
                    return;

                // 只对骑兵 / 骑射编队生效
                if (!q.IsCavalryFormation && !q.IsRangedCavalryFormation)
                    return;

                // ⚠️ 行为池里没有该行为时会抛 MBException ⇒ 已整体 try/catch 兜底
                f.AI.SetBehaviorWeight<BehaviorRegroup>(weight);

                // 正面日志要能检索到（门控放行必须有痕迹），但节流以免刷屏
                if (MountModDebug.MasterEnabled)
                    MountModDebug.Log(Tag, string.Format(
                        "已为编队[{0}]补上重整权重 {1:F2}（原生平时不赋权，这是本 mod 打开的）",
                        f.Index, weight));
            }
            catch (Exception ex)
            {
                // 失败路径绝不静默；节流后报（本方法每次战术重算都会跑）
                int now = Environment.TickCount;
                if (_lastFailTick != 0 && unchecked(now - _lastFailTick) < FailIntervalMs)
                {
                    _suppressCount++;
                    return;
                }
                _lastFailTick = now;
                string extra = _suppressCount > 0 ? string.Format("（另省略 {0} 次）", _suppressCount) : string.Empty;
                _suppressCount = 0;
                MountModDebug.LogFailure(Tag, "补权重失败: " + ex.Message + extra);
            }
        }
    }
}
