using System;
using System.Reflection;
using HarmonyLib;
using MountMod.Core;
using TaleWorlds.MountAndBlade;

namespace MountMod
{
 /// <summary>
 /// 骑兵 AI 行为权重交接（ 交付单；维护者 09:13）：
 /// 没箭的骑射编队在 F6 自由指挥下不再一直停在 BehaviorMountedSkirmish / BehaviorHorseArcherSkirmish
 /// （原生 GetAiWeight 恒 1f / 0.9f，不看弹药 / 比例），改由原版骑兵逻辑（BehaviorCharge 等）接手。
 ///
 /// 【挂哪】Harmony Postfix：
 /// · BehaviorMountedSkirmish.GetAiWeight（protected override float，v1.3 / v1.4 / v1.5 同签名）
 /// · BehaviorHorseArcherSkirmish.GetAiWeight（protected override float，v1.3 / v1.4 / v1.5 同签名）
 /// 挂载前用反射逐个复核；缺哪个就跳过哪个并记日志（六个版本都核）。
 ///
 /// 【做什么】仅对 AI 控制的编队（Formation.IsAIControlled）、Order 18 开、且
 /// FormationQuerySystem.RangedCavalryUnitRatio <= 0.05f（骑射余弹单位已不足 5%）时，
 /// 把 GetAiWeight 结果压到 0.05f（原值 1f / 0.9f 或不可达 0.1f / 0.09f）⇒ FormationAI.FindBestBehavior
 /// 重新选中 BehaviorCharge 等原版骑兵行为；不动玩家订单、不加 MCM 项。
 /// ⚠️ 不改 BehaviorSkirmish（步射手的 GetAiWeight 本身依赖 RangedUnitRatio，会自行降权）。
 /// ⚠️ 挂载遵循铁律：只在 OnBeforeMissionBehaviorInitialize 进战斗前挂、幂等；卸载按 owner 精确 Unpatch。
 ///
 /// 【回滚】删本文件 + SubModule 的 Apply/Remove 两行 + 6 csproj 登记；或把 Enabled 改 false。
 /// </summary>
    internal static class MountModCavalrySkirmishWeightPatch
    {
        internal const string Tag = "骑射权重";

 /// <summary>一行开关：出问题改 false 立即失效（需重编）。</summary>
        internal static bool Enabled = true;

 /// <summary>没箭（骑射余弹比例 <= 0.05）时游击行为的权重，压低到让 BehaviorCharge 胜出。</summary>
        private const float NoAmmoWeight = 0.05f;

 /// <summary>触发阈值：QuerySystem.RangedCavalryUnitRatio <= 0.05f。</summary>
        private const float NoAmmoRatioThreshold = 0.05f;

        private static MethodInfo _targetMounted;
        private static MethodInfo _targetHorseArcher;
        private static bool _applied;
        private static int _lastLogTick;
        private static int _lastErrorTick;

        internal static void Apply(Harmony harmony)
        {
            try
            {
                if (_applied)
                {
                    MountModSubModule.LogInfo("[" + Tag + "] 编队行为权重交接已挂载过，跳过重复挂载");
                    return;
                }
                if (harmony == null)
                {
                    MountModSubModule.LogError("[" + Tag + "] Harmony 实例为空，编队行为权重交接未挂载", null);
                    return;
                }

 // 六个版本逐一核对：两个 GetAiWeight 都是 protected override float GetAiWeight
                _targetMounted = typeof(BehaviorMountedSkirmish).GetMethod("GetAiWeight",
                    BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public, null, Type.EmptyTypes, null);
                _targetHorseArcher = typeof(BehaviorHorseArcherSkirmish).GetMethod("GetAiWeight",
                    BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public, null, Type.EmptyTypes, null);

                if (_targetMounted == null && _targetHorseArcher == null)
                {
                    MountModSubModule.LogWarn("[失败][" + Tag + "] 找不到 BehaviorMountedSkirmish / BehaviorHorseArcherSkirmish.GetAiWeight ⇒ 编队行为权重交接跳过（本进程不挂载）");
                    return;
                }
                if (_targetMounted == null)
                    MountModSubModule.LogWarn("[失败][" + Tag + "] 找不到 BehaviorMountedSkirmish.GetAiWeight ⇒ 仅跳过该行为（BehaviorHorseArcherSkirmish 照挂）");
                if (_targetHorseArcher == null)
                    MountModSubModule.LogWarn("[失败][" + Tag + "] 找不到 BehaviorHorseArcherSkirmish.GetAiWeight ⇒ 仅跳过该行为（BehaviorMountedSkirmish 照挂）");

                MethodInfo postfixMounted = typeof(MountModCavalrySkirmishWeightPatch).GetMethod(
                    nameof(PostfixMounted), BindingFlags.Static | BindingFlags.NonPublic);
                MethodInfo postfixHorseArcher = typeof(MountModCavalrySkirmishWeightPatch).GetMethod(
                    nameof(PostfixHorseArcher), BindingFlags.Static | BindingFlags.NonPublic);

                if (_targetMounted != null)
                {
                    if (postfixMounted == null)
                        MountModSubModule.LogWarn("[失败][" + Tag + "] 找不到 PostfixMounted 方法 ⇒ 跳过 BehaviorMountedSkirmish");
                    else
                        harmony.Patch(_targetMounted, postfix: new HarmonyMethod(postfixMounted));
                }
                if (_targetHorseArcher != null)
                {
                    if (postfixHorseArcher == null)
                        MountModSubModule.LogWarn("[失败][" + Tag + "] 找不到 PostfixHorseArcher 方法 ⇒ 跳过 BehaviorHorseArcherSkirmish");
                    else
                        harmony.Patch(_targetHorseArcher, postfix: new HarmonyMethod(postfixHorseArcher));
                }

                _applied = true;
                _lastLogTick = 0;
                _lastErrorTick = 0;
                MountModSubModule.LogInfo("[" + Tag + "] 已挂载 BehaviorMountedSkirmish.GetAiWeight + BehaviorHorseArcherSkirmish.GetAiWeight Postfix"
                    + "（AI 编队 RangedCavalryUnitRatio <= 0.05 ⇒ 权重 0.05，让原版 BehaviorCharge 接手；Order 18 门控）");
            }
            catch (Exception ex)
            {
                MountModSubModule.LogError("[" + Tag + "] 编队行为权重交接挂载异常", ex);
            }
        }

        internal static void Remove(Harmony harmony)
        {
            try
            {
                if (harmony != null)
                {
                    if (_targetMounted != null)
                        harmony.Unpatch(_targetMounted, HarmonyPatchType.All, MountModSubModule.ModUniqueId);
                    if (_targetHorseArcher != null)
                        harmony.Unpatch(_targetHorseArcher, HarmonyPatchType.All, MountModSubModule.ModUniqueId);
                    MountModSubModule.LogInfo("[" + Tag + "] 编队行为权重交接已卸载");
                }
            }
            catch (Exception ex)
            {
                MountModSubModule.LogError("[" + Tag + "] 编队行为权重交接卸载异常", ex);
            }
            finally
            {
                _targetMounted = null;
                _targetHorseArcher = null;
                _applied = false;
            }
        }

        private static void PostfixMounted(BehaviorMountedSkirmish __instance, ref float __result)
        {
            ApplyWeight(__instance != null ? __instance.Formation : null, ref __result);
        }

        private static void PostfixHorseArcher(BehaviorHorseArcherSkirmish __instance, ref float __result)
        {
            ApplyWeight(__instance != null ? __instance.Formation : null, ref __result);
        }

        private static void ApplyWeight(Formation formation, ref float result)
        {
            try
            {
                if (!Enabled) return;
                if (!MountModSettings.EnableFeaturesCached) return;
                if (!MountModSettings.RangedSkirmishCached) return;
                if (formation == null) return;
                if (!formation.IsAIControlled) return;   // 只影响 AI 控制的编队；不动玩家订单
                FormationQuerySystem q = formation.QuerySystem;
                if (q == null) return;
                float ratio = q.RangedCavalryUnitRatio;
                if (float.IsNaN(ratio) || ratio > NoAmmoRatioThreshold) return;
                result = NoAmmoWeight;

                if (MountModDebug.MasterEnabled)
                {
                    int now = Environment.TickCount;
                    if (_lastLogTick == 0 || unchecked(now - _lastLogTick) >= 5000)
                    {
                        _lastLogTick = now;
                        MountModDebug.Log(Tag, string.Format(
                            "编队[{0}] RangedCavalryUnitRatio={1:F2} <= 0.05 ⇒ 游击行为权重 {2:F2}（交回原版骑兵行为）",
                            formation.Index, ratio, NoAmmoWeight));
                    }
                }
            }
            catch (Exception ex)
            {
                int now = Environment.TickCount;
                if (_lastErrorTick != 0 && unchecked(now - _lastErrorTick) < 5000)
                    return;
                _lastErrorTick = now;
                if (MountModDebug.MasterEnabled)
                    MountModDebug.Log(Tag, "GetAiWeight Postfix 异常: " + ex.Message);
            }
        }
    }
}
