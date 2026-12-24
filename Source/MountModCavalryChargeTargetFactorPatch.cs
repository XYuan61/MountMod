using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Collections.Generic;
using HarmonyLib;
using MountMod.Core;
using TaleWorlds.Library;
using TaleWorlds.MountAndBlade;

namespace MountMod
{
 /// <summary>
 /// 骑乘冲锋目标距离因子（ 维护者批）：AI 骑乘兵把原生
 /// `AgentDrivenProperties.AiChargeHorsebackTargetDistFactor` 乘 MCM「骑乘冲锋目标距离因子」倍率。
 ///
 /// 【挂哪】Harmony Postfix `AgentDrivenProperties.UpdateDrivenProperties(Agent)`（internal float[]；
 /// v1.3 / v1.4 / v1.5 同签名；先例 ChampionToolboxSuperArcher.cs:163-188）。只在进战斗前挂、幂等、卸载精确 Unpatch。
 /// ⚠️ 原「挥刀提速 SwingSpeedMultiplier ×1.4」已按 09:53 交付单撤回（文件/挂载/csproj/文档已删）。
 ///
 /// 【条件】总开关 `EnableFeaturesCached`；`agent.MountAgent != null && !agent.IsPlayerControlled`；
 /// 倍率 = `MountModSettings.CavalryChargeTargetDistFactorCached`（MCM 开发者选项「骑乘冲锋目标距离因子」，默认 1.0，旧配置继续生效）。
 /// ⚠️ 倍率 1.0 = 原版，不改写、不写状态；!=1 时读原值乘；`ConditionalWeakTable` 记 Original/Applied：
 /// 原生重算则更新原值；条件不满足 / 倍率回到 1 且仍是上次应用值时写回原值；异常限流。
 ///
 /// 【日志】调试总开关开时，首个 AI 骑乘兵看到时一条（每进程一次）：
 /// `[调试][近战探头] AiChargeHorsebackTargetDistFactor 默认值 = x｜本版倍率 = y`。
 ///
 /// 【回滚】删本文件 + SubModule Apply/Remove 两行 + 6 csproj 登记；或 `Enabled=false`；或 MCM 因子调回 1.0。
 /// </summary>
    internal static class MountModCavalryChargeTargetFactorPatch
    {
        internal const string Tag = "骑乘冲锋因子";
        internal const string ProbeTag = "近战探头";

 /// <summary>一行开关：出问题改 false 立即失效（需重编）。</summary>
        internal static bool Enabled = true;

        private static MethodInfo _target;
        private static bool _applied;
        private static int _firstDefaultLogged;
        private static int _lastErrorTick;

        private sealed class FactorState
        {
            public float Original;
            public float Applied;
        }

        private static readonly ConditionalWeakTable<AgentDrivenProperties, FactorState> _states =
            new ConditionalWeakTable<AgentDrivenProperties, FactorState>();

        internal static void Apply(Harmony harmony)
        {
            try
            {
                if (_applied)
                {
                    MountModSubModule.LogInfo("[" + Tag + "] 骑乘冲锋目标距离因子已挂载过，跳过重复挂载");
                    return;
                }
                if (harmony == null)
                {
                    MountModSubModule.LogError("[" + Tag + "] Harmony 实例为空，骑乘冲锋目标距离因子未挂载", null);
                    return;
                }
                _target = AccessTools.Method(typeof(AgentDrivenProperties), "UpdateDrivenProperties",
                    new Type[] { typeof(Agent) });
                if (_target == null)
                {
                    MountModSubModule.LogWarn("[失败][" + Tag + "] 找不到 AgentDrivenProperties.UpdateDrivenProperties(Agent) ⇒ 骑乘冲锋目标距离因子跳过（本进程不挂载）");
                    return;
                }
                MethodInfo postfix = typeof(MountModCavalryChargeTargetFactorPatch).GetMethod(
                    nameof(Postfix), BindingFlags.Static | BindingFlags.NonPublic);
                if (postfix == null)
                {
                    MountModSubModule.LogWarn("[失败][" + Tag + "] 找不到 Postfix 方法 ⇒ 骑乘冲锋目标距离因子跳过");
                    return;
                }
                harmony.Patch(_target, postfix: new HarmonyMethod(postfix));
                _applied = true;
                _firstDefaultLogged = 0;
                _lastErrorTick = 0;
                MountModSubModule.LogInfo("[" + Tag + "] 已挂载 AgentDrivenProperties.UpdateDrivenProperties Postfix（AI 骑乘兵 AiChargeHorsebackTargetDistFactor × MCM 因子；默认 1.5；开发者选项「骑乘冲锋目标距离因子」）");
            }
            catch (Exception ex)
            {
                MountModSubModule.LogError("[" + Tag + "] 骑乘冲锋目标距离因子挂载异常", ex);
            }
        }

        internal static void Remove(Harmony harmony)
        {
            try
            {
                if (harmony != null && _target != null)
                    harmony.Unpatch(_target, HarmonyPatchType.All, MountModSubModule.ModUniqueId);
                _applied = false;
                _target = null;
                _firstDefaultLogged = 0;
                _lastErrorTick = 0;
                MountModSubModule.LogInfo("[" + Tag + "] 骑乘冲锋目标距离因子已卸载");
            }
            catch (Exception ex)
            {
                MountModSubModule.LogError("[" + Tag + "] 骑乘冲锋目标距离因子卸载异常", ex);
            }
        }

 /// <summary>MCM setter 改因子后，让当前战斗里的 AI 骑乘兵立刻重算驱动属性（下一帧生效）。</summary>
        internal static void RefreshCurrentMissionAgents()
        {
            try
            {
                Mission mission = Mission.Current;
                if (mission == null)
                    return;
                MBReadOnlyList<Agent> agents = mission.Agents;
                if (agents == null)
                    return;
                for (int i = 0; i < agents.Count; i++)
                {
                    Agent a = agents[i];
                    if (a == null || !a.IsActive() || a.MountAgent == null || a.IsPlayerControlled)
                        continue;
                    try { a.UpdateAgentProperties(); } catch { }
                }
            }
            catch (Exception ex)
            {
                if (MountModDebug.MasterEnabled)
                    MountModDebug.Log(Tag, "刷新 AI 骑乘兵驱动属性异常: " + ex.Message);
            }
        }

        private static void Postfix(AgentDrivenProperties __instance, Agent agent)
        {
            try
            {
                if (!Enabled) return;
                if (!MountModSettings.EnableFeaturesCached) return;
                if (__instance == null || agent == null) return;
                float current = __instance.AiChargeHorsebackTargetDistFactor;
                if (float.IsNaN(current) || float.IsInfinity(current)) return;
                float factor = MountModSettings.CavalryChargeTargetDistFactorCached;
                if (float.IsNaN(factor) || float.IsInfinity(factor) || factor <= 0f) return;
                bool target = agent.MountAgent != null && !agent.IsPlayerControlled;

                if (target && MountModDebug.MasterEnabled && _firstDefaultLogged == 0)
                {
                    _firstDefaultLogged = 1;
                    MountModDebug.Log(ProbeTag, string.Format(
                        "AiChargeHorsebackTargetDistFactor 默认值 = {0:F3}｜本版倍率 = {1:F2}", current, factor));
                }

                FactorState st;
                bool hasState = _states.TryGetValue(__instance, out st);
                bool factorOne = Math.Abs(factor - 1f) <= 0.0001f;
                if (!target || factorOne)
                {
                    if (hasState)
                    {
                        bool isOurs = Math.Abs(current - st.Applied) <= 0.0001f;
                        if (isOurs)
                            __instance.AiChargeHorsebackTargetDistFactor = st.Original;
                        _states.Remove(__instance);
                    }
                    return;
                }

                if (hasState)
                {
                    bool isOurs = Math.Abs(current - st.Applied) <= 0.0001f;
                    float original = isOurs ? st.Original : current;
                    if (original <= 0.0001f)
                    {
                        _states.Remove(__instance);
                        return;
                    }
                    st.Original = original;
                    st.Applied = original * factor;
                    __instance.AiChargeHorsebackTargetDistFactor = st.Applied;
                    return;
                }

                if (current <= 0.0001f) return;
                st = new FactorState { Original = current, Applied = current * factor };
                _states.Add(__instance, st);
                __instance.AiChargeHorsebackTargetDistFactor = st.Applied;
            }
            catch (Exception ex)
            {
                int now = Environment.TickCount;
                if (_lastErrorTick != 0 && unchecked(now - _lastErrorTick) < 5000)
                    return;
                _lastErrorTick = now;
                if (MountModDebug.MasterEnabled)
                    MountModDebug.Log(Tag, "UpdateDrivenProperties Postfix 异常: " + ex.Message);
            }
        }
    }
}
