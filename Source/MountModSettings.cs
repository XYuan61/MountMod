using System;
using MCM.Abstractions.Attributes;
using MCM.Abstractions.Attributes.v2;
using MCM.Abstractions.Base.Global;
using MountMod.Core;
using TaleWorlds.MountAndBlade;

namespace MountMod
{
 /// <summary>
 /// <summary>
 /// MountMod 全局设置（MCM）：`Id = MountMod_GlobalSettings`，显示名「W-MountMod 骑兵增强」。
 ///
 /// 【当前分组与设置项（ 维护者重组 + 新增因子，共 24 项：骑兵 AI 6 + 骑兵物理 11 + 开发者选项 7）】
 /// ⭐ **每项都必须写 `Order`** —— MCM 的排序是
 /// `OrderBy(Order).ThenBy(显示名)`（`MCM\Abstractions\CollectionExtensions.cs:19`）
 /// 且 `Order` 默认 `-1`（`Attributes\BaseSettingPropertyAttribute.cs:9/15`）
 /// ⇒ **不写 Order 的项全部并列 -1、实际按"显示名"乱序排**（ 维护者发现）。
 /// 组的排序同理：`GroupOrder`（默认 -1，`CollectionExtensions.cs:13` 按它**降序**）。
 /// · 「骑兵 AI」6 项（GroupOrder = 2；Order 1~6）：
 /// 1 骑兵冲锋后重整／2 重整权重／3 限制 AI 编队速度／4 减少友军卡住／
 /// 5 骑兵拉冲脱战／6 骑射与远程射手拉扯 AI
 /// · 「骑兵物理」11 项（GroupOrder = 1；Order 1~11）：
 /// 1 冲锋击退强度倍率／2 冲锋惯性／3 马匹互撞惯性（开关）／4 马匹互撞强度（0~200，默认 10）／
 /// 5 马匹互撞伤害（开关）／6 马匹互撞伤害值（0~20，默认 10）／7 友军被骑撞推开／
 /// 8 友军骑撞判定速度／9 冲锋判定速度门槛／10 强化撞击／11 强化撞击强度（飞起高度总强度）
 /// · 「开发者选项」7 项（GroupOrder = 0；Order 1~7）：
 /// 1 启用骑兵增强功能（总开关，默认开）／2 调试日志总开关／3 撞击速度探针／
 /// 4 骑兵速度监控日志／5 碰撞箱视图／6 骑乘冲锋目标距离因子（默认 1.50；1.0 = 原版；调低降命中率；1.3 更平衡）
 ///
 /// 【文案规范】MCM 提示用简洁一行中文；界面只留必要开关，细节藏进 JSON。
 /// 【注意】JSON 里已有的值会**覆盖**代码里的新默认值 —— 换默认值时要么改键名、要么让玩家删配置重建。
 /// JSON 实际路径：`文档\Mount and Blade II Bannerlord\Configs\ModSettings\Global\MountMod\MountMod_GlobalSettings.json`
 /// （⚠️ 注意中间有 `Global\` 这一层）
 /// </summary>
    public sealed class MountModSettings : AttributeGlobalSettings<MountModSettings>
    {
        public override string Id { get { return "MountMod_GlobalSettings"; } }
        public override string DisplayName { get { return "W-MountMod 骑兵增强"; } }
        public override string FolderName { get { return "MountMod"; } }
        public override string FormatType { get { return "json"; } }

 // ===== 开发者选项 =====
 // 本组只控制「日志 / 诊断输出」，不影响任何游戏功能。
 // 错误日志（LogError）与生命周期摘要（LogInfo）永远输出，不受本组开关影响，保证出问题时有据可查。

        private bool _debugLogMaster = false;

        [SettingPropertyBool(
            "调试日志总开关",
            Order = 2,
            RequireRestart = false,
            HintText = "开启后输出各功能模块的详细调试日志；关闭时只保留错误日志与生命周期摘要。默认关闭")]
        [SettingPropertyGroup("开发者选项", GroupOrder = 0)]
        public bool DebugLogMaster
        {
            get { return _debugLogMaster; }
            set
            {
                if (_debugLogMaster == value) return;
                _debugLogMaster = value;
 // 让日志门面下次判定重新取值，改开关即时生效
                MountModDebug.InvalidateCache();
                OnPropertyChanged(nameof(DebugLogMaster));
            }
        }

 // ===== 骑兵增强总开关（默认开；排障时可临时关掉）=====

        private bool _enableFeatures = true;   // 默认「开」= 正常功能状态

 /// <summary>
 /// 骑兵增强功能的**总开关**（默认开）。
 ///
 /// 【由来】 实测：MountMod 一装上就出现「人物模型折叠 + 战场欢呼没动作」。
 /// 用本开关二分后定位到根因 —— **补丁在「模块加载期」patch 了引擎热方法
 /// `Agent.HandleBlow`**（违反 `内部开发规范` 铁律第 9 条）。把挂载时机移到
 /// **进入战斗前**之后，同样的功能一切正常（ 实测：功能全开、无异常）。
 /// 本开关保留下来作为**诊断工具**。
 ///
 /// · **开**（默认）⇒ 全部骑兵增强功能生效。
 /// · **关** ⇒ 本 mod 只加载、写日志：不挂任何 Harmony 补丁、不调用引擎原生参数接口、
 /// 不改 Monster、不改 HumanAIComponent 静态字段、不注册任何 MissionBehavior。
 /// （用于再把问题定位到「框架层」还是「功能层」。）
 ///
 /// 【生效时机】改动后**下一次进入战斗/存档生效**（`SyncStaticCache` 在进入战斗前会重读）。
 /// </summary>
        [SettingPropertyBool(
            "启用骑兵增强功能",
            Order = 1,
            RequireRestart = false,
            HintText = "总开关。关闭时本 mod 只加载不介入游戏（排障用）；开启时所有骑兵增强功能生效。默认开启")]
        [SettingPropertyGroup("开发者选项", GroupOrder = 0)]
        public bool EnableFeatures
        {
            get { return _enableFeatures; }
            set
            {
                if (_enableFeatures == value) return;
                _enableFeatures = value;
                EnableFeaturesCached = value;
                MountModSubModule.LogInfo(value
                    ? "[总开关] 骑兵增强功能 = 开（补丁将在进入战斗前挂载）"
                    : "[总开关] 骑兵增强功能 = 关（本 mod 仅加载，不介入游戏）");
                OnPropertyChanged(nameof(EnableFeatures));
            }
        }

 /// <summary>热路径 / 进战斗前读这个缓存。默认 true = 正常介入。</summary>
        internal static bool EnableFeaturesCached = true;

 // ===== 骑兵 AI / 骑兵物理（ 分组重组；键名 / 默认值不变） =====

        private bool _limitAiFormationSpeed = false;   // 维护者设定（原版 = true）

 /// <summary>
 /// AI 编队速度限制开关。原版默认 **开**；**本项目按维护者设定默认改为「关」**（即默认解除 AI 队形限速）。
 ///
 /// 【原生事实（v1.4 反编译已核，改动前必须复核）】
 /// · 字段：`HumanAIComponent.FormationSpeedAdjustmentEnabled`（`HumanAIComponent.cs:76`，public static bool）
 /// · 读取点三处：`:601`（马自身分支）、`:632`（Hold 状态）、`:649`（Charge 状态）
 /// · `HumanAIComponent` **没有静态构造函数** ⇒ 直接写该字段不会触发引擎调用，加载期赋值安全
 /// · 生效时机：每帧路径读取 ⇒ **改完下一帧生效，战斗中途也能切，无需重启**
 ///
 /// 【作用范围】该字段是**全局**的，三个读取点都不区分兵种
 /// ⇒ 关闭后**全部 AI 部队（含步兵）**都不再受队形速度限制，步兵也会变"冲"。
 ///
 /// 【与原生控制台的关系】原生命令 `ai.formation_speed_adjustment_enabled`
 /// （`Mission.cs:3643`）改的是同一个字段 ⇒ 谁后改谁生效；用命令行切过后，
 /// 本开关要等下次设置变更或进入战斗时的同步才会覆盖回去。
 /// </summary>
        [SettingPropertyBool(
            "限制 AI 编队速度",
            Order = 3,
            RequireRestart = false,
            HintText = "关闭后解除 AI 编队队形速度限制，AI 骑兵（以及步兵）都会跑得更快；打开则保持原版行为。默认关闭")]
        [SettingPropertyGroup("骑兵 AI", GroupOrder = 2)]
        public bool LimitAiFormationSpeed
        {
            get { return _limitAiFormationSpeed; }
            set
            {
                if (_limitAiFormationSpeed == value) return;
                _limitAiFormationSpeed = value;
 // 静态字段即时生效，无需重启
                ApplyFormationSpeedAdjustment(value, "MCM 设置变更", true);
                OnPropertyChanged(nameof(LimitAiFormationSpeed));
            }
        }

 // ── 冲锋击退强度 ──────────────────────────────────────────────────

        private float _chargeKnockbackMultiplier = 5f;   // 维护者设定（原版 = 1.0）

 /// <summary>
 /// 冲锋击退强度倍率（1.0 = 原版）。只放大「马撞」的冲击量，**不改伤害**。
 ///
 /// 【原生事实（v1.4 反编译已核，改动前必须复核）】
 /// · 放大的是 `Blow.BaseMagnitude`（`Blow.cs:23`），它与 `InflictedDamage`（`:19`）是**独立的字段**；
 /// · 扣血只读 `InflictedDamage`（`Agent.cs:5457` / `:5467`）⇒ 本功能**不会改伤害**；
 /// · `BaseMagnitude` 在托管层「只写不读」（击退/击倒判定都不读它）⇒ 专门给原生消费；
 /// · 原生体内 `Agent.cs:5428` 会把它裁到 `1000f` ⇒ 倍率再大也受这个上限约束。
 ///
 /// 【实现】Harmony Prefix 挂在 `Agent.HandleBlow`（见 `MountModKnockbackPatch.cs`），
 /// 只对 `collisionData.IsHorseCharge` 生效 ⇒ 不动近战 / 远程击退。
 /// </summary>
        [SettingPropertyFloatingInteger(
            "冲锋击退强度倍率",
            1.0f, 10.0f, "0.0",
            Order = 1,
            RequireRestart = false,
            HintText = "骑兵冲撞把敌人击退的力度倍率，1.0 = 原版强度，最高 10.0。只改击退，不改伤害。默认 5.0")]
        [SettingPropertyGroup("骑兵物理", GroupOrder = 1)]
        public float ChargeKnockbackMultiplier
        {
            get { return _chargeKnockbackMultiplier; }
            set
            {
                if (_chargeKnockbackMultiplier == value) return;
                _chargeKnockbackMultiplier = value;
                KnockbackMultiplier = value;   // 热路径静态缓存（命中路径不能查 MCM）
                MountModSubModule.LogInfo(
                    "[击退] 冲锋击退强度倍率 = " + value.ToString("F2") + "（MCM 设置变更）");
                OnPropertyChanged(nameof(ChargeKnockbackMultiplier));
            }
        }

 /// <summary>热路径（每次命中）读这个缓存，避免查 MCM。默认 1.0 = 完全不介入。</summary>
        internal static float KnockbackMultiplier = 5f;

 // ── 撞飞（竖直击退，）────────────────────────────────
 // 三档：0~门槛(默认2.0) 不触发（原生保证）/ 门槛~4.3 当前撞击 / >4.3 撞飞。
 // 只管骑兵→步兵（马撞未骑乘的人），玩家侧跳过；致死时布娃娃冲量一起变大（维护者接受）。

        private bool _enableFlight = true;

        [SettingPropertyBool(
            "强化撞击",
            Order = 10,
            RequireRestart = false,
            HintText = "骑兵撞击时，相对速度超过撞击阈值后额外加竖直速度（飞起来）。默认开")]
        [SettingPropertyGroup("骑兵物理", GroupOrder = 1)]
        public bool EnableFlight
        {
            get { return _enableFlight; }
            set
            {
                if (_enableFlight == value) return;
                _enableFlight = value;
                FlightEnabled = value;
                MountModSubModule.LogInfo("[撞飞] 开关 = " + value);
                OnPropertyChanged(nameof(EnableFlight));
            }
        }

        private float _flightStrength = 0.1f;

        [SettingPropertyFloatingInteger(
            "强化撞击强度",
            0.01f, 0.3f, "0.00",
            Order = 11,
            RequireRestart = false,
            HintText = "飞起高度的总强度，0.01~0.30，默认 0.10；水平速度固定为竖直的 0.75 倍（2026-12-10 由 0.5 调整）")]
        [SettingPropertyGroup("骑兵物理", GroupOrder = 1)]
        public float FlightStrength
        {
            get { return _flightStrength; }
            set
            {
                if (Math.Abs(_flightStrength - value) < 0.0001f) return;
                _flightStrength = value;
                FlightStrengthCached = value;
                MountModSubModule.LogInfo("[强化撞击] 强度 = " + value.ToString("F2"));
                OnPropertyChanged(nameof(FlightStrength));
            }
        }

 /// <summary>热路径读这个缓存：强化撞击总开关 + 强度（高度按速度线性）。</summary>
        internal static bool FlightEnabled = true;
        internal static float FlightStrengthCached = 0.1f;

 // ── 撞击后保持冲锋动量 ──────────────────────────────────────────

        private float _chargeMomentumBoost = 10f;   // 维护者设定 2026-09-19（0 = 关闭；原版无此功能）

 /// <summary>
 /// 撞击后推力（**0 = 关闭**）。马撞人后原生会给马一个反作用减速，骑兵因此常
 /// 「撞完停在敌阵里、还挡住后面骑兵的冲锋路线」；本项在撞击后 0.3 秒内沿马的运动方向
 /// 补一个前向**加速度**，持续把它推出敌阵。
 ///
 /// 【原生事实（已亲验）】托管层**没有**任何「撞后改速度」的代码 —— 唯一的冲锋碰撞入口
 /// `Mission.ChargeDamageCallback`（`Mission.cs:6082`）只算伤害 + 设 `BlowFlags`，
 /// 完全不碰马的速度；`IMBAgent` 的速度成员**全是 getter**
 /// ⇒ 只能用 `Agent.AddAcceleration(in Vec3)`（`Agent.cs:1896`）。
 /// ⚠️ 它是**加速度**（不是冲量）⇒ 必须逐帧施加；累积速度增量 ≈ 推力 × 0.3 秒。
 ///
 /// ⚠️ 这是**外挂推力**，不是原生击退：太大可能把马推出导航网格、或看起来像「滑行」而不像「冲」。
 /// ⚠️ 生效范围：**只对 AI 的马**（ 玩家排除 —— 玩家骑马跳跃时被推方向错乱会失控）。
 /// ⚠️ 默认值沿革：0（原版/框架期）→ 40（维护者首轮实测档）→ **10（ 维护者指定）**。
 /// </summary>
        [SettingPropertyFloatingInteger(
            "冲锋惯性",
            0f, 40f, "0.0",
            Order = 2,
            RequireRestart = false,
            HintText = "马撞到人后的 0.3 秒内会获得前向推力，撞完不容易被留在敌阵里挡路；0 = 关闭。默认 10，太大可能看起来像滑行")]
        [SettingPropertyGroup("骑兵物理", GroupOrder = 1)]
        public float ChargeMomentumBoost
        {
            get { return _chargeMomentumBoost; }
            set
            {
                if (_chargeMomentumBoost == value) return;
                _chargeMomentumBoost = value;
                ChargeMomentumBoostCached = value;
                MountModSubModule.LogInfo(
                    "[冲锋惯性] 撞击后推力 = " + value.ToString("F1")
                    + (value > 0f ? "（已启用）" : "（已关闭）") + "（MCM 设置变更）");
                OnPropertyChanged(nameof(ChargeMomentumBoost));
            }
        }

 /// <summary>热路径（每帧）读这个缓存。0 = 关闭。</summary>
        internal static float ChargeMomentumBoostCached = 10f;

 /// <summary>便利判定：推力 &gt; 0 才算启用（默认 false，零开销）。</summary>
        internal static bool ChargeMomentumOn
        {
            get { return ChargeMomentumBoostCached > 0f; }
        }

 // ── 马 ↔ 马 冲击──────────────────────────────────
 //
 // ⚠️ 与「冲锋惯性」是两回事：那项管"马撞人之后的补冲"，这项管"**马撞马**"——
 // 原生唯一的冲锋伤害入口 `Mission.ChargeDamageCallback`（`Mission.cs:6082`）
 // 开头就要求 `attacker.RiderAgent != null`（= 撞人的必须是坐骑）⇒ **只管马撞人**；
 // 马撞马在托管层没有任何入口
 // ⇒ 两匹马高速对撞既没有冲击惯性、也没有伤害（撞完像贴在一起）。
 //
 // 【四个设置项的分工（ 拆开）】
 // · 马匹互撞惯性 = 总开关（默认开）
 // · 马匹互撞强度 = 补多少推力（0~200，默认 10；0 等价关闭）
 // · 马匹互撞伤害 = 相撞扣血的总开关（默认开）
 // · 马匹互撞伤害值 = 扣多少血（0~20，默认 10；0 等价关闭）
 // ⭐ **开关与数值分开**：想临时关掉不必把自己调好的数值清零
 // （ 那次返工就是因为当时只有滑块、0 就是关）。
 // ⚠️ 伤害只给**敌人**：判据用原生同款 `attacker.IsEnemyOf(victim)`（`Agent.cs:3402`）
 // ⇒ 友军相撞只吃惯性、不掉血（维护者 的明确要求）。

        private bool _horseVsHorseEnabled = true;

 /// <summary>马 ↔ 马 冲击惯性的**总开关**（默认开）；补多少见 <see cref="HorseVsHorseBoost"/>。</summary>
        [SettingPropertyBool(
            "马匹互撞惯性",
            Order = 3,
            RequireRestart = false,
            HintText = "两匹马高速相撞时双方都会获得前向推力，撞完继续冲、不会贴在一起。默认开启")]
        [SettingPropertyGroup("骑兵物理", GroupOrder = 1)]
        public bool HorseVsHorseEnabled
        {
            get { return _horseVsHorseEnabled; }
            set
            {
                if (_horseVsHorseEnabled == value) return;
                _horseVsHorseEnabled = value;
                HorseVsHorseEnabledCached = value;
                MountModSubModule.LogInfo(
                    "[马匹互撞] 惯性 = " + (value ? "开" : "关") + "（MCM 设置变更）");
                OnPropertyChanged(nameof(HorseVsHorseEnabled));
            }
        }

 /// <summary>热路径（每帧）读这个缓存。默认 true。</summary>
        internal static bool HorseVsHorseEnabledCached = true;

        private float _horseVsHorseBoost = 10f;

 /// <summary>
 /// 马与马相撞时补的**前向推力**（0~200，默认 10）。0 = 不补。
 ///
 /// 【为什么它能单独调】补冲记录 `MountModChargeMomentumBehavior.Boost` 现在带自己的
 /// `Force`⇒ 马马这条不再吃全局「冲锋惯性」的值。
 /// ⚠️ 和外挂推力一样它是**加速度**（每帧施加、持续 0.3 秒）
 /// ⇒ 累积速度增量 ≈ 本值 × 0.3 秒；调到 100 以上很可能看起来像「滑行 / 弹射」。
 /// </summary>
        [SettingPropertyFloatingInteger(
            "马匹互撞强度",
            0f, 200f, "0.0",
            Order = 4,
            RequireRestart = false,
            HintText = "两匹马相撞时互相补的前向推力，越大越冲得动；累积速度增量约等于它乘以 0.3 秒。默认 10")]
        [SettingPropertyGroup("骑兵物理", GroupOrder = 1)]
        public float HorseVsHorseBoost
        {
            get { return _horseVsHorseBoost; }
            set
            {
                if (_horseVsHorseBoost == value) return;
                _horseVsHorseBoost = value;
                HorseVsHorseBoostCached = value;
                MountModSubModule.LogInfo(
                    "[马匹互撞] 强度 = " + value.ToString("F1")
                    + (value > 0f ? string.Empty : "（0 = 不补推力）") + "（MCM 设置变更）");
                OnPropertyChanged(nameof(HorseVsHorseBoost));
            }
        }

 /// <summary>热路径（每帧）读这个缓存。0 = 不补推力。</summary>
        internal static float HorseVsHorseBoostCached = 10f;

 /// <summary>便利判定：开关开 **且** 推力 &gt; 0 才算启用。</summary>
        internal static bool HorseVsHorseOn
        {
            get { return HorseVsHorseEnabledCached && HorseVsHorseBoostCached > 0f; }
        }

 // ── 马 ↔ 马 碰撞伤害 ─────────────────────────────────────────────

        private bool _horseVsHorseDamageEnabled = true;

 /// <summary>马 ↔ 马 碰撞伤害的**总开关**（默认开）；扣多少见 <see cref="HorseVsHorseDamage"/>。</summary>
        [SettingPropertyBool(
            "马匹互撞伤害",
            Order = 5,
            RequireRestart = false,
            HintText = "两匹马高速相撞时互相扣血。只对敌人生效，友军相撞不掉血。默认开启")]
        [SettingPropertyGroup("骑兵物理", GroupOrder = 1)]
        public bool HorseVsHorseDamageEnabled
        {
            get { return _horseVsHorseDamageEnabled; }
            set
            {
                if (_horseVsHorseDamageEnabled == value) return;
                _horseVsHorseDamageEnabled = value;
                HorseVsHorseDamageEnabledCached = value;
                MountModSubModule.LogInfo(
                    "[马匹互撞] 伤害 = " + (value ? "开" : "关") + "（MCM 设置变更）");
                OnPropertyChanged(nameof(HorseVsHorseDamageEnabled));
            }
        }

 /// <summary>热路径（每帧）读这个缓存。默认 true。</summary>
        internal static bool HorseVsHorseDamageEnabledCached = true;

        private int _horseVsHorseDamage = 10;

 /// <summary>
 /// 两匹马相撞时互相扣的血量（0~20，默认 **5**）。
 ///
 /// 【怎么扣的（原生路线，已亲验）】自己构造一个 `Blow`（照原生
 /// `Mission.KillAgentsOnEntity` 与 SandBox 的 `WoundAllEnemiesCheat` 的写法），
 /// 把伤害写进 `blow.InflictedDamage` 后调 `victim.RegisterBlow(blow, in collisionData)`
 /// （`Agent.cs:4679`）⇒ 原生 `HandleBlow`（`:5426`）直接拿它扣血、低于 1 就 `Die`
 /// ⇒ **击杀统计 / 尸体 / 音效都走原生**，不需要我们自己碰血量。
 /// ⚠️ 原生 `HandleBlow` 自己会做这几件事，不要重复：`DamagedPercentage` 自算、
 /// `CurrentMortalityState == Immortal` 时不掉血、`Mission.DisableDying` 时不死。
 /// </summary>
        [SettingPropertyInteger(
            "马匹互撞伤害值",
            0, 20, "0",
            Order = 6,
            RequireRestart = false,
            HintText = "两匹马相撞时互相扣的血量，0 = 不掉血。默认 10")]
        [SettingPropertyGroup("骑兵物理", GroupOrder = 1)]
        public int HorseVsHorseDamage
        {
            get { return _horseVsHorseDamage; }
            set
            {
                if (_horseVsHorseDamage == value) return;
                _horseVsHorseDamage = value;
                HorseVsHorseDamageCached = value;
                MountModSubModule.LogInfo(
                    "[马匹互撞] 伤害值 = " + value.ToString()
                    + (value > 0 ? string.Empty : "（0 = 不掉血）") + "（MCM 设置变更）");
                OnPropertyChanged(nameof(HorseVsHorseDamage));
            }
        }

 /// <summary>热路径（每帧）读这个缓存。0 = 不掉血。</summary>
        internal static int HorseVsHorseDamageCached = 10;

 /// <summary>便利判定：开关开 **且** 伤害值 &gt; 0 才算启用。</summary>
        internal static bool HorseVsHorseDamageOn
        {
            get { return HorseVsHorseDamageEnabledCached && HorseVsHorseDamageCached > 0; }
        }

 // ── 对玩家坐骑生效（默认排除）────────────
 // 原先默认关；后来只把推力 Z 清零就默认放开，但实机日志显示玩家马 #50 仍被解卡推力
 // 6.0 反复推过 ⇒ 水平分量同样会把玩家马推飞。默认改回排除，并在施加入口双重跳过。
        internal static bool ApplyToPlayerMountCached = false;

 // ── 骑手撞友军：把人撞开但不掉血（ 维护者定案）──────────────

        private bool _friendlyRiderPush = false;

 /// <summary>
 /// 骑手（马）撞到**友方步兵**时把人**撞开**，**零伤害**。默认**关**。
 ///
 /// 【治的是什么】原生 `Mission.ChargeDamageCallback`（`Mission.cs:6082`）开头：
 /// `if (… || (attacker.RiderAgent != null &amp;&amp; !attacker.IsEnemyOf(victim) &amp;&amp; !IsFriendlyFireAllowedForChargeDamage)) return;`
 /// 而 `IsFriendlyFireAllowedForChargeDamage`（`:6382`）首句就是 `if (!GameNetwork.IsServer) return false;`
 /// ⇒ **单机里骑手撞友军整条链退掉**（连击退 / 击倒都没有）⇒ 撞自己人完全没反应。
 /// <summary>【做法（第二十二版 · 维护者 定案）】**在原生的基础上只做两件事**：
 /// ① 让 `IsFriendlyFireAllowedForChargeDamage` 返回 **true** ⇒ **解除友军限制**，
 /// 原生自己把整条链跑完 —— 伤害 / 击退 / 击倒 / **跌倒方向全由原生算**；
 /// ② 回调期间把受害者**临时标 `Immortal`**（`Agent.cs:5458` 是原生自己的开关）
 /// ⇒ **实扣 0、血量前后相等**（血条不闪、伤害数字也不弹）。
 /// ⇒ 本 mod **不再手搓 `Blow`**：旧版自己填 `Direction` / `BaseMagnitude` 并自己调
 /// `RegisterBlow`，把原生算好的方向覆盖成竖直向下 ⇒ **人被撞成"朝自己身后倒"**
 /// （维护者 报的现象）。详见 `MountModRiderChargeFriendlyPatch`。
 /// </summary>
        [SettingPropertyBool(
            "友军被骑撞推开",
            Order = 7,
            RequireRestart = false,
            HintText = "骑手撞到自己人时把人撞开，但不造成任何伤害。默认关闭")]
        [SettingPropertyGroup("骑兵物理", GroupOrder = 1)]
        public bool FriendlyRiderPush
        {
            get { return _friendlyRiderPush; }
            set
            {
                if (_friendlyRiderPush == value) return;
                _friendlyRiderPush = value;
                FriendlyRiderPushCached = value;
                MountModSubModule.LogInfo(
                    "[友军骑撞] 推开 = " + (value ? "开" : "关") + "（MCM 设置变更）");
                OnPropertyChanged(nameof(FriendlyRiderPush));
            }
        }

 /// <summary>热路径（每次骑手撞友军都会被读）缓存。默认 false。</summary>
        internal static bool FriendlyRiderPushCached;

 // ── 友军骑撞：**独立于原生门槛**的低速判定（ 维护者定案 A 方案）──────

        private float _friendlyChargeSpeedThreshold = 1.0f;

 /// <summary>
 /// **友军骑撞判定速度**（默认 1.0 m/s，范围 0.5~3.0）：骑马撞到自己人时，只要**接近速度**
 /// 达到这个值就会被推开 —— **与「冲锋判定速度门槛」完全分开**。
 ///
 /// 【为什么必须分开（ 反编译核实，三条硬事实）】
 /// · 原生"算不算冲锋"只有**一个**值 `Monster.RelativeSpeedLimitForCharge`（`Monster.cs:84`），
 /// 我们那项 MCM 是把它写给**所有**配过该属性的 monster（horse / camel / mule…），**敌我一致**；
 /// · 它在 **agent 创建时**就抄进引擎：`MonsterExtensions.cs:153 FillSpawnData(monster, mountItem)`
 /// → `AgentSpawnData.RelativeSpeedLimitForCharge`（`AgentSpawnData.cs:45`）—— 那一步**拿不到阵营**
 /// ⇒ **想给友军写一个更低的门槛，在原生那一层根本写不进去**；
 /// · 低于门槛 ⇒ 原生把整条冲锋链（伤害 / 击退 / 击倒）跳过，托管层连数据都拿不到。
 /// ⇒ 所以"友军门槛更低"只能在**效果侧**另开一条：由 `MountModChargeMomentumBehavior`
 /// 的同队「马↔步兵」扫描自己判接近速度，命中就补一次**推力**（不造 `Blow`）。
 /// ⚠️ **只推不倒也**：`Agent.HandleBlow` 是 `if (b.InflictedDamage <= 0) return;`（`Agent.cs:5451`）
 /// ⇒ 零伤害必然走不到 `HandleBlowAux`（击退/倒地都在那儿）。想"撞倒"只能自己造 `Blow`，
 /// 而那正是 第二十二版按维护者定案删掉的路线。
 ///
 /// 【口径】· 本项 **≥ 原生门槛** 时这条路径整条关闭（全交给原生，绝不双份）；
 /// · 只在本功能开关「友军被骑撞推开」**开着**时生效；
 /// · **对敌、对马↔马、对原生那条链：一个字节不改**。
 /// </summary>
        [SettingPropertyFloatingInteger(
            "友军骑撞判定速度",
            0.5f, 3.0f, "0.0",
            Order = 8,
            RequireRestart = false,
            HintText = "骑马撞到自己人时，接近速度达到这个值就会被推开（只影响自己人，不影响对敌人的冲锋判定）。默认 1.0")]
        [SettingPropertyGroup("骑兵物理", GroupOrder = 1)]
        public float FriendlyChargeSpeedThreshold
        {
            get { return _friendlyChargeSpeedThreshold; }
            set
            {
                if (Math.Abs(_friendlyChargeSpeedThreshold - value) < 0.0001f) return;
                _friendlyChargeSpeedThreshold = value;
                FriendlyChargeSpeedThresholdCached = value;
                MountModSubModule.LogInfo(
                    "[友军骑撞] 友军骑撞判定速度 = " + value.ToString("F1") + "（只影响自己人；MCM 设置变更）");
                OnPropertyChanged(nameof(FriendlyChargeSpeedThreshold));
            }
        }

 /// <summary>热路径（每次判定同队马↔步兵）读这个缓存。默认 1.0。</summary>
        internal static float FriendlyChargeSpeedThresholdCached = 1.0f;

 /// <summary>便利判定：本功能开关开着 **且** 门槛 &gt; 0 才算启用（默认 false，零开销）。</summary>
        internal static bool FriendlyLowSpeedOn
        {
            get { return FriendlyRiderPushCached && FriendlyChargeSpeedThresholdCached > 0.01f; }
        }

 // ⛔ 第十九版精简（维护者：「**冲击量不需要滑块，维持最小就行**」
 // ＋「扣一滴血是必须的吗？**精简一下 MCM**，如果必须，就**默认开启补血并且不要开关**」）：
 // 本处原有的三个 MCM 项**全部删除** ——
 // ① 「友军撞开力度」（Δv 滑块 0~20）—— 它的消费者是"加加速度"那条路，
 // 而那条已被证伪（实测只生效 1%~8%）并整条移除 ⇒ **本项成了死项**；
 // ② 「友军撞飞冲击量」—— 维护者要求不要滑块 ⇒ 改成**常量**
 // `MountModRiderChargeFriendlyPatch.KnockMagnitude`（200）；
 // ③ 「撞飞后补回血量」—— 维护者要求不要开关 ⇒ **永远补回**（见 `KnockFriendly`）。
 // ⚠️ 一并删掉的还有它们的静态缓存（`FriendlyPushDeltaVCached` / `FriendlyKnockMagnitudeCached` /
 // `FriendlyKnockHealBackCached`）与 `SyncStaticCache` 里的读写 —— 不留死代码。
 // ⛔ 第二十二版再删一层：上面 ② 那个常量 `KnockMagnitude` 与 `KnockFriendly`
 // 本身**也整条删除**了 —— 撞飞改由原生负责（见 `MountModRiderChargeFriendlyPatch`）。
 // ⚠️ 本次**没有动 MCM 的项与键名**（「友军被骑撞推开」/「减少友军卡住」都原样保留）。

 // ⛔：原「友方单位常态虚化」（关物理那套）**已删除** —— 实测有害：
 // 把**人形**单位 `SetIsPhysicsForceClosed(true)` ⇒ **步兵直接不能移动、骑手模型卡住**
 // （而马因为 `IsAIControlled == false` 被排除 ⇒ 看起来"马正常" —— 这正是维护者观测到的现象）。
 // ⇒ 现在"友军之间不碰撞"改用**引擎按阵营分开的胶囊参数**
 // （`humanoid_physics_capsule_radius_multiplier_for_friend`），
 // 由下面那个统一的「虚化」开关控制，详见 `MountModNativeParamOverride.ApplyFriendCapsule`。

 // ⛔ 维护者要求「**取消 MCM 里面对胶囊大小的设置**」⇒ 原「友军碰撞体积」
 // （`FriendlyCapsuleRadius` 滑块 + 静态缓存 + 进战斗前强推 + 引擎接口覆盖）**整项删除**。
 // ⚠️ 它改的是 `humanoid_physics_capsule_radius_multiplier_for_friend`（**人形**胶囊）
 // ⇒ **跟马↔马无关**（马是非人形）⇒ 从来不是"卡马"的解药；
 // 删掉后该参数回到**游戏原版 0.95**（本来就是运行时覆盖，不动任何 XML）。

 // ── 冲锋判定速度门槛（Monster 属性，反射改）─────────────────────

        private float _chargeSpeedThreshold = 2f;   // 维护者设定（原版 = 4.3）

 /// <summary>
 /// 冲锋判定速度门槛（原版 **4.3**）。马撞人时相对速度低于它，就**不算「冲锋」**
 /// ⇒ `AttackCollisionData.IsHorseCharge = false` ⇒ **击退与击倒全部不触发**。
 ///
 /// 【为什么值得调】原版这条会形成死锁：前排被挤慢 ⇒ 撞不出效果 ⇒ 敌人不被撞开 ⇒ 更堵 ⇒ 更慢 …
 /// **调低门槛就能让「被挤慢的骑兵」仍然撞出效果**，直接打断这条正反馈。
 ///
 /// 【原生事实】值在 `Monster.RelativeSpeedLimitForCharge`（`Monster.cs:84`，`{ get; private set; }`，
 /// 类为 `sealed`）⇒ **只能反射改**；且必须在 **agent 创建之前**写入才生效
 /// （传递链 `Monster` → `MonsterExtensions.cs:153` → `AgentSpawnData.cs:45` → 引擎），
 /// 所以本项在**进战斗前**会强推一次。实现见 `MountModNativeParamOverride.ApplyChargeThreshold`。
 ///
 /// ⚠️ 对所有坐骑 monster 生效（`horse` / `camel` / `mule` …），**敌我一致**；
 /// 未显式配置该属性的 monster（人类等）会被跳过。
 /// </summary>
        [SettingPropertyFloatingInteger(
            "冲锋判定速度门槛",
            0f, 10f, "0.0",
            Order = 9,
            RequireRestart = false,
            HintText = "马撞人时相对速度低于此值就不算冲锋（原版 4.3，此时撞不出击退与击倒）。调低可让被挤慢的骑兵仍能撞出效果。默认 2.0")]
        [SettingPropertyGroup("骑兵物理", GroupOrder = 1)]
        public float ChargeSpeedThreshold
        {
            get { return _chargeSpeedThreshold; }
            set
            {
                if (Math.Abs(_chargeSpeedThreshold - value) < 0.0001f) return;
                _chargeSpeedThreshold = value;
                ChargeSpeedThresholdCached = value;
                MountModSubModule.LogInfo(
                    "[冲锋门槛] 冲锋判定速度门槛 = " + value.ToString("F1") + "（MCM 设置变更）");
                MountModNativeParamOverride.ApplyChargeThreshold(value, false);
                OnPropertyChanged(nameof(ChargeSpeedThreshold));
            }
        }

 /// <summary>缓存值（进战斗前强推用）。</summary>
        internal static float ChargeSpeedThresholdCached = 2f;

 // ── 骑兵冲锋后重整（打开原生那个从未启用的 BehaviorRegroup）─────────

        private bool _cavalryRegroup = false;          // 默认「关」= 原生行为
        private float _cavalryRegroupWeight = 2.0f;    // 仅在开关打开时生效
        private bool _cavalrySkirmishCharge = true;     // 骑兵拉冲脱战：默认**开**（维护者要求先试）

 /// <summary>
 /// **骑兵冲锋后重整**（默认关）。
 ///
 /// 【要解决的问题】前排骑兵撞上敌方盾阵后速度归零、冲不过去，**后面的骑兵会一头撞上
 /// 自己人然后停住**，整支骑兵挤成一团。原生 AI 对此**毫无应对** ——
 /// 全代码树搜 `Avoidance|Steering|Crowd|Obstacle` 只有 3 处命中（都在船/任务层），
 /// 即**不存在任何 agent 级避让/绕行逻辑**。
 ///
 /// 【为什么原生没有「重整」】骑兵走的 `BehaviorTacticalCharge` 在 `:149-153` 直接 `return`，
 /// 把整套 5 态状态机（含 `Reforming` 重整）**全部跳过**；那套状态机只服务步兵。
 /// 而名字最像重整的 `BehaviorRegroup` **从未被任何地方赋权**（权重恒 0 ⇒
 /// `FormationAI.cs:175` 直接淘汰）⇒ 是**死代码**。
 ///
 /// 【本功能的做法】把 `BehaviorRegroup` 的权重赋给 **AI 控制的骑兵 / 骑射编队**。
 /// ⭐ **不需要自己写「卡没卡住」的判断** —— 原生 `BehaviorRegroup.GetAiWeight`
 /// （`BehaviorRegroup.cs:31-40`）已经写好了：
 /// `Lerp(0.1, 1.2, Clamp(上一个行为的 BehaviorCoherence × (队形散乱度 + 1) / (理想间距 + 1), 0, 3) / 3)`
 /// 而 `BehaviorRegroup` 自身的一致性 = **1.0**、冲锋行为（`BehaviorCharge` /
 /// `BehaviorTacticalCharge`）= **0.5**、`BehaviorPullBack` = 0.2
 /// ⇒ **冲锋后队形一散，重整的分数自然就起来了**，形成「冲 → 收拢 → 再冲」的循环。
 /// ⇒ 这本来就是原生设计好的意图，只是那一步赋权从来没被写上。
 ///
 /// 【权重为什么默认 2.0】`WeightFactor` 是**乘数**：重整打分上限 1.2、冲锋 1.4
 /// ⇒ 太低永远抢不过冲锋；而重整的分数**只在队形散乱时才高**（平时 0.1 起）
 /// ⇒ 2.0 不会造成「一直重整、不冲锋」。
 ///
 /// ⚠️ 只对 `Formation.IsAIControlled` 且 `IsCavalryFormation || IsRangedCavalryFormation`
 /// 的编队生效 ⇒ **玩家自己带的编队不受影响**。
 /// </summary>
        [SettingPropertyBool(
            "骑兵冲锋后重整",
            Order = 1,
            RequireRestart = false,
            HintText = "打开后，AI 骑兵冲不进敌阵、队形被挤散时会就地收拢再冲，减少后续骑兵撞上自己人后卡死。默认关闭")]
        [SettingPropertyGroup("骑兵 AI", GroupOrder = 2)]
        public bool CavalryRegroup
        {
            get { return _cavalryRegroup; }
            set
            {
                if (_cavalryRegroup == value) return;
                _cavalryRegroup = value;
                CavalryRegroupOnCached = value;
                MountModSubModule.LogInfo(value
                    ? "[骑兵重整] 骑兵冲锋后重整 = 开（给 AI 骑兵编队补 BehaviorRegroup 权重）"
                    : "[骑兵重整] 骑兵冲锋后重整 = 关（保持原生行为：骑兵永不重整）");
                OnPropertyChanged(nameof(CavalryRegroup));
            }
        }

 /// <summary>
 /// 重整行为的权重乘数（`WeightFactor`）。范围 0.5~3.0，默认 **2.0**。
 /// 调大 ⇒ 更容易触发重整（队形一散就收拢）；调小 ⇒ 更倾向于继续硬冲。
 /// ⚠️ 权重 ≤ 0.01 等价于关闭本功能。
 /// </summary>
        [SettingPropertyFloatingInteger(
            "重整权重",
            0.5f, 3.0f, "0.0",
            Order = 2,
            RequireRestart = false,
            HintText = "骑兵「重整」行为的权重乘数，越大越容易在队形被挤散时停下来收拢（默认 2.0）。仅在「骑兵冲锋后重整」打开时生效")]
        [SettingPropertyGroup("骑兵 AI", GroupOrder = 2)]
        public float CavalryRegroupWeight
        {
            get { return _cavalryRegroupWeight; }
            set
            {
                if (Math.Abs(_cavalryRegroupWeight - value) < 0.0001f) return;
                _cavalryRegroupWeight = value;
                CavalryRegroupWeightCached = value;
                MountModSubModule.LogInfo(
                    "[骑兵重整] 重整权重 = " + value.ToString("F2") + "（MCM 设置变更）");
                OnPropertyChanged(nameof(CavalryRegroupWeight));
            }
        }

 /// <summary>
 /// **骑兵拉冲脱战**（默认**开**）—— 让 AI 骑兵对冲后不再贴住近战，而是「穿阵 → 拉出 → 回身再冲」。
 ///
 /// 【要治的问题（ 实操量具实测）】骑兵一接战，`实速 / 速度上限` 只剩 **8%（中位）**、
 /// 距敌中位 **17 m**，而 `BehaviorRegroup` 在 **106 行采样里一次都没被选中**
 /// ⇒ 骑兵不规避近战、不发挥机动性，冲进去就各自贴住被磨死。
 ///
 /// 【原生为什么不这么做】`BehaviorTacticalCharge.CalculateCurrentOrder` 对骑兵**直接 `return`**
 /// （`:149-153`）⇒ 「冲过 → 拉出 → 重整 → 再冲」那套状态机对骑兵是**死代码**；
 /// 骑兵只剩 `ChargeToTarget`，而它是**无坐标订单** ⇒ 一接触就散成单兵，编队层拿不回控制权。
 ///
 /// 【本功能的做法】挂 `BehaviorTacticalCharge.TickOccasionally` 的 Postfix，在原生下完
 /// `ChargeToTarget` 之后**再下一次** `MovementOrderMove` 覆盖掉（目标点照抄原生步兵那套几何），
 /// 并用实测校准过的「卡住」判据（`实速/上限 < 0.20` 且 `距敌 < 35 m` 持续 1.5 秒）触发脱战。
 /// ⛔ 不反射原生私有状态字段，自己按 `Formation.Index` 维护状态表。
 ///
 /// ⚠️ 只对 `IsAIControlled` 的骑兵 / 骑射编队生效 ⇒ **玩家自己带的编队不受影响**。
 /// </summary>
        [SettingPropertyBool(
            "骑兵拉冲脱战",
            Order = 5,
            RequireRestart = false,
            HintText = "AI 骑兵冲进敌阵被顶住时会拉出去重新组织再冲，不再贴在一起磨。只影响 AI 骑兵，你亲自指挥的编队不受影响。默认开启")]
        [SettingPropertyGroup("骑兵 AI", GroupOrder = 2)]
        public bool CavalrySkirmishCharge
        {
            get { return _cavalrySkirmishCharge; }
            set
            {
                if (_cavalrySkirmishCharge == value) return;
                _cavalrySkirmishCharge = value;
                CavalrySkirmishChargeCached = value;
                MountModSubModule.LogInfo(value
                    ? "[骑兵拉冲] 骑兵拉冲脱战 = 开（AI 骑兵穿阵后拉出重整，再回身冲锋）"
                    : "[骑兵拉冲] 骑兵拉冲脱战 = 关（保持原生：骑兵一路 ChargeToTarget 贴住磨）");
                OnPropertyChanged(nameof(CavalrySkirmishCharge));
            }
        }

 /// <summary>热路径 / 补权重前读这两个缓存。默认关 = 完全不介入。</summary>
        internal static bool CavalryRegroupOnCached = false;
        internal static float CavalryRegroupWeightCached = 2.0f;

 /// <summary>热路径读这一个缓存（默认开）。关掉 ⇒ 立即回到原生行为，不用重编。</summary>
        internal static bool CavalrySkirmishChargeCached = true;

 // ── 骑兵增强：骑射 / 远程射手单兵拉扯 AI（v1.2.0， 维护者定）──────────

        private bool _rangedSkirmish = true;   // 默认开（维护者 16:30 定）

 /// <summary>
 /// **骑射与远程射手拉扯 AI**（默认**开**）：
 /// 每 0.5 秒扫全体 AI 士兵（敌我双方、含玩家部队），对「有远程武器且还有弹药」的骑射 / 步射手：
 /// 保留原生索敌；敌兵贴近时短促脚本侧移 / 后撤；其余时间交回原生。
 /// 玩家亲自操控的角色不动；玩家 / AI 指令只是大方向，单兵逻辑全部生效（见 MountModRangedSkirmishBehavior）。
 /// </summary>
        [SettingPropertyBool(
            "骑射与远程射手拉扯 AI",
            Order = 6,
            RequireRestart = false,
            HintText = "骑射与远程射手会盯最近的敌人并保持距离边退边射；弹药打光后恢复原版行为。默认开启。")]
        [SettingPropertyGroup("骑兵 AI", GroupOrder = 2)]
        public bool RangedSkirmish
        {
            get { return _rangedSkirmish; }
            set
            {
                if (_rangedSkirmish == value) return;
                _rangedSkirmish = value;
                RangedSkirmishCached = value;
                MountModSubModule.LogInfo(value
                    ? "[骑射拉扯] 骑射与远程射手拉扯 AI = 开（原生索敌 + 近距离拉扯）"
                    : "[骑射拉扯] 骑射与远程射手拉扯 AI = 关（保持原生行为）");
                OnPropertyChanged(nameof(RangedSkirmish));
            }
        }

 /// <summary>热路径读这个缓存（默认开）。关掉 ⇒ 立即回到原生行为，不用重编。</summary>
        internal static bool RangedSkirmishCached = true;

 // ── 开发者选项：撞击速度探针 ──────────────────────────────────────

        private bool _chargeProbeOn;

 /// <summary>
 /// 撞击速度探针（调试用，默认关）：记录每匹马的「撞前 → 撞瞬间 → 撞后 0.3 秒 → 撞后 1 秒」实速。
 /// 用来**量化原版撞击到底削掉多少速度**、以及「冲锋惯性」补回了多少。
 ///
 /// 【为什么需要它】骑兵速度日志是 **1 秒采样一次**的全局平均，实测 28 次撞击的
 /// 前后 1.5 秒平均变化只有 **-0.16 m/s** ⇒ 采样精度不足以看到撞击瞬间的削减。
 /// 本探针在撞击前后**逐点采集同一匹马**的实速，才能给出准确数字。
 /// </summary>
        [SettingPropertyBool(
            "撞击速度探针",
            Order = 3,
            RequireRestart = false,
            HintText = "调试用：记录每次马撞前后的实速（撞前/撞瞬间/撞后0.3秒/撞后1秒），用于量化原版撞击削速。默认关闭")]
        [SettingPropertyGroup("开发者选项", GroupOrder = 0)]
        public bool ChargeProbeOn
        {
            get { return _chargeProbeOn; }
            set
            {
                if (_chargeProbeOn == value) return;
                _chargeProbeOn = value;
                ChargeProbeOnCached = value;
                MountModSubModule.LogInfo(
                    "[撞击探针] " + (value ? "已开启（会记录每次马撞的实速变化）" : "已关闭") + "（MCM 设置变更）");
                OnPropertyChanged(nameof(ChargeProbeOn));
            }
        }

 /// <summary>热路径（每帧）读这个缓存。</summary>
        internal static bool ChargeProbeOnCached;

 // ── 开发者选项：碰撞箱视图（ 维护者要求）──────────────────

        private bool _collisionView;

 /// <summary>
 /// **碰撞箱视图**（调试用，默认关）：在每匹马脚下画出
 /// 「引擎的碰撞胶囊」的**完整轮廓**（**绿：两个端球圆 + 两条公切线 + 轴线**），
 /// 以及**判定触发信号**（**红实线**，画在被判成撞上的那一对马之间）。
 ///
 /// 【为什么加它】维护者 的原话：「我现在**没碰到马匹会有伤害，碰到了又没有伤害**」——
 /// 这两句正好对应**两条不同的判据**：
 /// ① **没碰到却有伤害** → 判定阈值 `HorseSurfaceGap` = **0**（ 维护者定案
 /// 「**绿圈撞上才是真的撞击**」⇒ 从 1.5 → 0.75 → **0**，不再有任何人造宽容带）；
 /// ⚠️ 若仍见"隔空"，那就不是这个阈值的问题（0 已经是"必须真相交"）⇒ 要查别处。
 /// ② **碰到了没伤害** → 伤害另有一条 `closing ≥ 速度门槛`（顶住时接近速度趋 0 ⇒ 只推不扣）。
 /// 把"物理形状"和"判定范围"画在一起，一眼就能看出**判定范围比马本身大多少**。
 /// 【怎么读】⭐ **两匹马的红色虚圈相碰 ⟺ 表面间距 ≤ 阈值 ⟺ 我们判"撞上了"**。
 /// </summary>
        [SettingPropertyBool(
            "碰撞箱视图",
            Order = 5,
            RequireRestart = false,
            HintText = "调试用：在马脚下画出碰撞胶囊的完整轮廓（绿：两个端球圆+公切线+轴线）；两匹马的绿轮廓相交即判定为撞上，此时会画一条红实线。只画玩家附近 30 米内的马。默认关闭")]
        [SettingPropertyGroup("开发者选项", GroupOrder = 0)]
        public bool CollisionView
        {
            get { return _collisionView; }
            set
            {
                if (_collisionView == value) return;
                _collisionView = value;
                CollisionViewCached = value;
                MountModSubModule.LogInfo(
                    "[碰撞箱视图] " + (value ? "已开启（绿=引擎碰撞胶囊，红虚=本 mod 判定范围）" : "已关闭")
                    + "（MCM 设置变更）");
                OnPropertyChanged(nameof(CollisionView));
            }
        }

 /// <summary>热路径（每帧）读这个缓存。</summary>
        internal static bool CollisionViewCached;

 // ── 骑兵增强：虚化（ 维护者统一成一个开关；原在「开发者选项」）──────────

        private bool _ghostWhenStuck;

 /// <summary>
 /// **减少友军卡住**（默认**关**）：骑兵被**自己方步兵**顶住时，
 /// **每 500 ms 重发一次解卡推力**（给马补加速度，帮它挤出去）。只影响自己人。
 ///
 /// ⭐⭐ 第二十一版：**开关的动作被整个换掉了** —— 原来做的是"卡住 ⇒ 把
 /// `humanoid_physics_capsule_radius_multiplier_for_friend` 压到 0、2 秒后恢复"，
 /// 而那条路**三度实测证伪**（`胶囊样本对比` 三次全部「压低前 == 压低中」，
 /// 0.37/0.75 与 0.40/1.57 毫发无差）⇒ **开关按了等于没按**。
 ///
 /// ⛔ 第二十二版：原动作之一的「**把挡路的同队步兵撞飞**」
 /// （`PushFootAwayFromHorse`，"自建接触"那条）**已整条删除** ——
 /// 维护者定案「这个逻辑不需要我们自己写」⇒ 撞飞改由原生负责
 /// （受 `FriendlyRiderPush` 门控，见 `MountModRiderChargeFriendlyPatch`）。
 /// ⇒ **本开关现在只剩"解卡推力"这一半职责**。
 ///
 /// ⚠️ 沿革：更早两代机制都已删除 ——
 /// · ⛔ 「**关物理**」（`Agent.SetIsPhysicsForceClosed`）：维护者判定
 /// 「**那是错误的设计，在引擎里会卡住 agent 状态** ⇒ 不听命令 + 虚空行走」；
 /// · ⛔ 「常驻压低友军胶囊」：同上，且同样无效。
 /// </summary>
        [SettingPropertyBool(
            "减少友军卡住",
            Order = 4,
            RequireRestart = false,
            HintText = "骑兵被自己方步兵顶住时：持续给马补推力帮你挤出去。只影响自己人，敌军不受影响")]
        [SettingPropertyGroup("骑兵 AI", GroupOrder = 2)]
        public bool GhostWhenStuck
        {
            get { return _ghostWhenStuck; }
            set
            {
                if (_ghostWhenStuck == value) return;
                _ghostWhenStuck = value;
                GhostWhenStuckCached = value;

 // ⛔⛔ 第二十一版：这里原来调 `ApplyFriendCapsule(0.95)` 做"恢复"，**已删除** ——
 // 那个参数（友军胶囊倍率）**已被三度实测证伪**（压到 0.00 也不改 `Agent.CollisionCapsule`）
 // ⇒ 本 mod **不再碰它**（连"恢复"都不需要，因为它本来就是原版 0.95）。
                MountModSubModule.LogInfo(
                    "[减少友军卡住] " + (value
                        ? "已开启（骑兵被自己方步兵顶住时：持续给马补推力帮它挤出去；只影响自己人）"
                        : "已关闭（不做任何解卡动作）")
                    + "（MCM 设置变更）");
                OnPropertyChanged(nameof(GhostWhenStuck));
            }
        }

 /// <summary>热路径读这个缓存。默认 false。</summary>
        internal static bool GhostWhenStuckCached;

 // ── 开发者选项：骑兵速度监控 ──────────────────────────────────────

        private bool _cavalrySpeedMonitorOn;

 /// <summary>
 /// 骑兵速度监控日志：每 1 秒把玩家方骑兵的「实速 / 当前限速 / 设置上限 / 理论上限」
 /// 与编队状态、订单、行为、队形速度写进运行日志。
 ///
 /// 【为什么需要它】「接敌降速」的幅度肉眼判断不出来，靠这些数字才能分清**是谁在压速度**：
 /// · 设置限 = -1（无）而当前限 &lt; 理论 ⇒ 不是托管层压的（原生命中减速 / 转向丢速）
 /// · 设置限 ≈ 0.80 / 0.90 / 0.50 / 0.30 ⇒ 命中队形限速的**阵型系数**
 /// · 实速掉了但设置限没变 ⇒ 命中减速或转向丢速
 /// 完整判读表见 `MountModCavalrySpeedMonitor.cs` 的类注释。
 /// </summary>
        [SettingPropertyBool(
            "骑兵速度监控日志",
            Order = 4,
            RequireRestart = false,
            HintText = "调试用：每 1 秒把玩家方骑兵的速度与限速来源写进运行日志，用于判断接敌降速是谁造成的。默认关闭")]
        [SettingPropertyGroup("开发者选项", GroupOrder = 0)]
        public bool CavalrySpeedMonitorOn
        {
            get { return _cavalrySpeedMonitorOn; }
            set
            {
                if (_cavalrySpeedMonitorOn == value) return;
                _cavalrySpeedMonitorOn = value;
                CavalrySpeedMonitorOnCached = value;
                MountModSubModule.LogInfo(
                    "[骑兵速度] 监控日志" + (value ? "已开启" : "已关闭") + "（MCM 设置变更）");
                OnPropertyChanged(nameof(CavalrySpeedMonitorOn));
            }
        }

 /// <summary>热路径（每帧）读这个缓存。</summary>
        internal static bool CavalrySpeedMonitorOnCached;

 // ── 开发者选项：骑乘冲锋目标距离因子（ 维护者批）──────────────

        private float _cavalryChargeTargetDistFactor = 1.5f;

 /// <summary>
 /// **骑乘冲锋目标距离因子**（默认 **1.5**，维护者 10:28 实测定；**1.0 = 原版**；调低降低命中率、调高更早出刀/命中更高）：AI 骑乘兵把原生
 /// `AgentDrivenProperties.AiChargeHorsebackTargetDistFactor` 乘这个倍率；
 /// setter 写静态缓存 + 日志，并让当前战斗里的 AI 骑乘兵重算驱动属性（下一帧生效）。
 /// </summary>
        [SettingPropertyFloatingInteger(
            "骑乘冲锋目标距离因子",
            0.1f, 3.0f, "0.00",
            Order = 7,
            RequireRestart = false,
            HintText = "AI 骑兵冲锋时的近战命中因子：1.0 为原版；调高会更早出刀、命中率更高；调低会降低命中率。默认 1.5（冲得爽），想要更平衡可调到 1.3 左右。")]
        [SettingPropertyGroup("开发者选项", GroupOrder = 0)]
        public float CavalryChargeTargetDistFactor
        {
            get { return _cavalryChargeTargetDistFactor; }
            set
            {
                if (Math.Abs(_cavalryChargeTargetDistFactor - value) <= 0.0001f) return;
                _cavalryChargeTargetDistFactor = value;
                CavalryChargeTargetDistFactorCached = value;
                try { MountModCavalryChargeTargetFactorPatch.RefreshCurrentMissionAgents(); } catch { }
                MountModSubModule.LogInfo(string.Format(
                    "[近战探头] 骑乘冲锋目标距离因子 = {0:F2}（MCM 设置变更；1.0 = 原版）", value));
                OnPropertyChanged(nameof(CavalryChargeTargetDistFactor));
            }
        }

 /// <summary>热路径读这个缓存（默认 1.5；1.0 = 原版）。</summary>
        internal static float CavalryChargeTargetDistFactorCached = 1.5f;

 /// <summary>
 /// 把 MCM 设置同步进热路径静态缓存，并把原生开关应用一次。
 ///
 /// **启动期与每次进入战斗前都要调** —— MCM 从 JSON 读到「已有值」时不一定触发 setter，
 /// 只靠 setter 会漏掉（尤其玩家手改 JSON 后重启的情形）。
 /// </summary>
 /// <param name="source">日志里标注来源，便于检索</param>
 /// <param name="forceLog">true = 即使没变化也留一行证据（启动期用）</param>
        internal static void SyncStaticCache(string source, bool forceLog)
        {
            try
            {
                MountModSettings s = Instance;
                if (s == null)
                {
                    MountModSubModule.LogInfo("[设置] MCM 尚未就绪，静态缓存未同步（来源: " + source + "）");
                    return;
                }

                float kb = s.ChargeKnockbackMultiplier;
                bool monitor = s.CavalrySpeedMonitorOn;
                float momentum = s.ChargeMomentumBoost;
                float horseVsHorse = s.HorseVsHorseBoost;      // ⭐ 2026-10-10：马马强度
                bool hvhEnabled = s.HorseVsHorseEnabled;        // ⭐ 2026-10-10：马马惯性总开关
                bool hvhDamageOn = s.HorseVsHorseDamageEnabled; // ⭐ 2026-10-10：马马伤害总开关
                int hvhDamage = s.HorseVsHorseDamage;           // ⭐ 2026-10-10：马马伤害值
                bool friendlyPush = s.FriendlyRiderPush;        // ⭐ 2026-10-12：友军被骑撞推开
                float friendlyLow = s.FriendlyChargeSpeedThreshold;   // ⭐ 2026-10-17：友军骑撞判定速度
                bool probe = s.ChargeProbeOn;
                bool collisionView = s.CollisionView;           // ⭐ 2026-10-12：碰撞箱视图
                bool ghostStuck = s.GhostWhenStuck;             // ⭐ 2026-10-12：虚化（友军不碰撞 + 卡住时摘马）
                float threshold = s.ChargeSpeedThreshold;
                bool features = s.EnableFeatures;
                bool regroup = s.CavalryRegroup;
                bool skirmishCharge = s.CavalrySkirmishCharge;   // 骑兵拉冲脱战
                bool rangedSkirmish = s.RangedSkirmish;          // 骑射/远程射手拉扯 AI
                float chargeTargetFactor = s.CavalryChargeTargetDistFactor;  // 乘骑冲锋目标距离因子
                float regroupWeight = s.CavalryRegroupWeight;
                bool changed = (KnockbackMultiplier != kb)
                               || (CavalrySpeedMonitorOnCached != monitor)
                               || (ChargeMomentumBoostCached != momentum)
                               || (Math.Abs(HorseVsHorseBoostCached - horseVsHorse) > 0.0001f)
                               || (HorseVsHorseEnabledCached != hvhEnabled)
                               || (HorseVsHorseDamageEnabledCached != hvhDamageOn)
                               || (HorseVsHorseDamageCached != hvhDamage)
                               || (FriendlyRiderPushCached != friendlyPush)                               || (ChargeProbeOnCached != probe)
                               || (Math.Abs(FriendlyChargeSpeedThresholdCached - friendlyLow) > 0.0001f)
                               || (CollisionViewCached != collisionView)
                               || (GhostWhenStuckCached != ghostStuck)
                               || (EnableFeaturesCached != features)
                               || (CavalryRegroupOnCached != regroup)
                               || (Math.Abs(CavalryRegroupWeightCached - regroupWeight) > 0.0001f)
                               || (CavalrySkirmishChargeCached != skirmishCharge)
                               || (RangedSkirmishCached != rangedSkirmish)
                               || (Math.Abs(ChargeSpeedThresholdCached - threshold) > 0.0001f)
                               || (Math.Abs(CavalryChargeTargetDistFactorCached - chargeTargetFactor) > 0.0001f);

                KnockbackMultiplier = kb;
                CavalrySkirmishChargeCached = skirmishCharge;
                RangedSkirmishCached = rangedSkirmish;
                CavalrySpeedMonitorOnCached = monitor;
                ChargeMomentumBoostCached = momentum;
                HorseVsHorseBoostCached = horseVsHorse;
                HorseVsHorseEnabledCached = hvhEnabled;
                HorseVsHorseDamageEnabledCached = hvhDamageOn;
                HorseVsHorseDamageCached = hvhDamage;
                FriendlyRiderPushCached = friendlyPush;
                FriendlyChargeSpeedThresholdCached = friendlyLow;
                ChargeProbeOnCached = probe;
                CollisionViewCached = collisionView;
                GhostWhenStuckCached = ghostStuck;
                EnableFeaturesCached = features;
                CavalryRegroupOnCached = regroup;
                CavalryRegroupWeightCached = regroupWeight;
                ChargeSpeedThresholdCached = threshold;
                CavalryChargeTargetDistFactorCached = chargeTargetFactor;

 // 原生静态开关一并应用（它自带"值没变就不打日志"的节流）
 // 总开关关闭时**不碰**原生静态字段（保持游戏原样），只留一行说明
                if (features)
                {
                    ApplyFormationSpeedAdjustment(s.LimitAiFormationSpeed, source, forceLog);
                }
                else if (changed || forceLog)
                {
                    MountModSubModule.LogInfo("[总开关] 骑兵增强功能 = 关（未介入游戏；" +
                        "未挂 Harmony 补丁、未调用引擎原生参数接口、未改 Monster / AI 静态字段、未注册战斗行为）（来源: " + source + "）");
                }

                if (changed || forceLog)
                {
                    MountModSubModule.LogInfo(string.Format(
                        "[设置] 静态缓存同步：总开关={0}、击退倍率={1:F2}、冲锋惯性={2:F1}、马马惯性={3}({4:F1})、马马伤害={5}({6})、玩家坐骑={7}、速度监控={8}、撞击探针={9}、冲锋门槛={10:F1}、骑兵重整={11}(权重{12:F2})、友军骑撞={13}、碰撞箱视图={14}、虚化={15}、友军低速门槛={17:F1}、骑射拉扯={18}、乘骑冲锋因子={19:F2}（来源: {16}）",
                        features ? "开" : "关", kb, momentum,
                        hvhEnabled ? "开" : "关", horseVsHorse,
                        hvhDamageOn ? "开" : "关", hvhDamage,
                        "默认生效（2026-12-09 删开关）",
                        monitor ? "开" : "关", probe ? "开" : "关", threshold,
                        regroup ? "开" : "关", regroupWeight,
                        friendlyPush ? "开" : "关",
                        collisionView ? "开" : "关", ghostStuck ? "开" : "关",
                        source, friendlyLow,
                        rangedSkirmish ? "开" : "关", chargeTargetFactor));
                }
            }
            catch (Exception ex)
            {
                MountModSubModule.LogInfo("[失败][设置] 同步静态缓存失败（来源: " + source + "）");
                MountModDebug.LogException("设置", ex);
            }
        }

 /// <summary>
 /// 进战斗前**强推**冲锋判定速度门槛。
 /// ⚠️ 该值必须在 **agent 创建之前**写入 `Monster` 才生效（传递链见属性注释），
 /// 所以「进战斗前」是唯一可靠的时机。
 /// </summary>
        internal static void ApplyChargeThresholdForced()
        {
            MountModNativeParamOverride.ApplyChargeThreshold(ChargeSpeedThresholdCached, true);
        }

 /// <summary>
 /// 把设置写入原生静态开关。
 ///
 /// 【为什么要有 forceLog】启动期必须留一行证据（证明开关确实被应用过）；
 /// 而"进入战斗前同步"是高频调用，只在值真正变化时才打日志，避免刷屏
 /// （铁律：门控放行时必须能打出一行可检索的正面日志，失败路径绝不静默 catch）。
 /// </summary>
 /// <param name="enabled">true = 限制（原版行为）；false = 解除限制</param>
 /// <param name="source">日志里标注调用来源，便于检索定位</param>
 /// <param name="forceLog">true = 即使值没变也打一行日志</param>
        internal static void ApplyFormationSpeedAdjustment(bool enabled, string source, bool forceLog)
        {
            try
            {
                if (HumanAIComponent.FormationSpeedAdjustmentEnabled == enabled && !forceLog)
                    return;

                HumanAIComponent.FormationSpeedAdjustmentEnabled = enabled;

                MountModSubModule.LogInfo(string.Format(
                    "[编队限速] AI 编队速度限制 = {0}（来源: {1}）",
                    enabled ? "开启（原版行为）" : "关闭（AI 不再受队形限速）",
                    source ?? "-"));
            }
            catch (Exception ex)
            {
 // 失败路径绝不静默：先打一行可检索的失败日志，再补异常上下文
                MountModSubModule.LogInfo(string.Format("[失败][编队限速] 应用 AI 编队限速开关失败（来源: {0}）", source ?? "-"));
                MountModDebug.LogException("编队限速", ex);
            }
        }
    }
}
