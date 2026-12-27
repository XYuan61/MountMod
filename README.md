# MountMod · 骑兵增强（Bannerlord Mod）

强化骑兵冲锋惯性与击退效果（不改伤害）、友军碰撞只推不伤、AI 骑兵逐人拉冲脱战再冲锋，以及更舒展的疏散阵型。

## 这是什么

- **冲得动：惯性与击退**：放大冲锋穿透与击退表现而不乱改伤害；骑手撞友军安全推开不扣血。
- **退得出：逐人拉冲脱战**：AI 骑兵被卡住时逐人自行撤出收拢、回身再冲，不再一头扎进人堆站桩磨死。
- **散得开：疏散阵型**：AI 骑兵改用 2.1 米左右间距、3.5 米前后排距的疏散阵型，大幅减少互相卡死。
- **马匹互撞**：只放大有相对速度的真撞击，修掉两匹马贴住时反复弹开的抖动；马匹互撞伤害只对敌人生效。
- **骑射 / 远程射手拉扯 AI**：有弹药的远程兵在敌人贴近时短促侧移 / 后撤，索敌交回原生；没箭的骑射交回原版骑兵逻辑。
- **AI 骑兵机动细节**：默认解除 AI 编队限速；可选的骑兵冲锋后重整、减少友军卡住，以及微调 AI 骑兵冲锋近战命中的「骑乘冲锋目标距离因子」。

所有功能都可在 MCM「W-MountMod 骑兵增强」里逐项微调，或关回原版行为。

## 兼容的游戏版本

`v1.3.15` / `v1.4.5` / `v1.4.6` / `v1.4.7` / `v1.4.8` / `v1.5.7`

同一份源码编译出六个 dll，全部放在 `bin\Win64_Shipping_Client\`，由 `Bannerlord.ModuleLoader` 按你的游戏版本自动加载 —— **不要手动删其中任何一个**，删了会导致加载失败。

## 前置 Mod

`Bannerlord.Harmony` · `Bannerlord.ButterLib` · `Bannerlord.UIExtenderEx` · `Bannerlord.MBOptionScreen`（MCM）

缺任何一个，游戏启动时会直接报缺模块。

## 安装

1. 把 `MountMod` 文件夹放进 `Mount & Blade II Bannerlord\Modules\`。
2. 在启动器里确认上面四个前置都已启用（加载顺序由模块依赖声明决定，一般无需手动调整）。
3. ⚠️ **dll 只在游戏启动时读一次**：更新后必须**完全退出游戏再启动**（读档 / 重开面板都不算）。

## 编译

| 项 | 要求 |
|---|---|
| 语言 / 框架 | C# 7.3 / .NET Framework 4.8 |
| 参考 DLL | **仓库不含游戏 DLL**；需自建 `..\..\版本参考DLL\v1.3`、`v1.4`、`v1.5` 三个目录（`RefDllDir` 以仓库根再向上一级为基准） |
| 工程 | `Projects\MountMod_v1.3.15 / v1.4.5 / v1.4.6 / v1.4.7 / v1.4.8 / v1.5.7.csproj` |
| 产物 | `BuildOutput\ReleasePack\bin\Win64_Shipping_Client\MountMod.v<版本>.dll` |

三个容易踩的点：

1. **参考目录名不带小版本**：v1.3.15 用 `版本参考DLL\v1.3`，v1.4.x 用 `v1.4`，**v1.5.7 用 `v1.5`**。
2. `RefDllDir` 写的是 `..\..\版本参考DLL\...`，MSBuild 按 csproj 所在目录 `Projects\` 解析 ⇒ 落在**仓库根的上一级**目录（与仓库同级）。
3. 「自备游戏安装」不等于能直接编：游戏 DLL 分散在 `bin\Win64_Shipping_Client`、`Modules\Native`、`Modules\SandBox` 等处，要按各 csproj 的 `<HintPath>` 补进上面三个参考目录（`Harmony` / `ButterLib` / `UIExtenderEx` / `MBOptionScreen` / `SandBox` / `游戏核心` / `Native` 七个子目录）。

命令示例：

```powershell
foreach ($v in 'v1.3.15','v1.4.5','v1.4.6','v1.4.7','v1.4.8','v1.5.7') {
  MSBuild "Projects\MountMod_$v.csproj" /t:Rebuild /p:Configuration=Release /p:Platform=x64
}
```

## 反馈问题

请用仓库的 **Issue** 模板（先搜一下有没有重复），务必带上：

- Mod 版本（启动器里显示的版本号）
- 日志：`Modules\MountMod\logs\MountMod.log`，以及 `C:\ProgramData\Mount and Blade II Bannerlord\logs\rgl_log_*.txt`；若崩溃，另附 `Modules\MountMod\logs\MountMod_crash.log` 与 `native_crash.log`
- 复现步骤：做了什么 → 看到什么 → 期望什么
- 你的 Mod 列表（尤其同样改骑兵 / 战斗 / 部队 AI 的 Mod）以及四个前置是否装齐

## 想参与开发

读 [`CONTRIBUTING.md`](CONTRIBUTING.md)。共创先选路——**子 Mod（以 MountMod 为前置、与官方共存）**还是**衍生版（修改本体、与官方不共存）**；版本号写法、GitHub 仓库做法、Fork/PR 说明见 [`CO-CREATION.md`](CO-CREATION.md)。外部贡献者可以只改一小块而不碰全局 —— 文档里写清了哪些能改、哪些要先问。

## 仓库里的二进制文件

`packages\Newtonsoft.Json*\`（csproj 用 HintPath 引用）与 `LoaderLib\Bannerlord.ModuleLoader.MountMod.dll`（按游戏版本加载对应 dll 的 loader）是**编译 / 运行必需**，刻意留在仓库里以保证「clone 下来就能编、装上就能跑」。

它们不是本项目的原创代码，各自遵循原始许可（清单与版本见 [`THIRD-PARTY-NOTICES.md`](THIRD-PARTY-NOTICES.md)）；游戏本体 DLL **不在本仓库**。

## 许可

**MIT License** —— 允许使用、修改、分发、再分发与商用（保留署名、版权声明与许可文件）。

完整条款见 [`LICENSE`](LICENSE)，大白话说明见 [`LICENSE-FAQ.md`](LICENSE-FAQ.md)。

**署名与致谢**：二次发布 / 整合时请在 mod 简介与展示场合加一节「致谢」，注明原作者「巴旦尼亚费奥纳总冠军（xyuan61）」与原项目链接（社区约定，非 MIT 法律条件）；详见 [`NOTICE.md`](NOTICE.md)。


## 链接

- 官网：https://xyuan61.top/mount.html
- B 站：https://space.bilibili.com/3493265775003723
- 爱发电：https://ifdian.net/a/XYuan61
- QQ 群：https://qm.qq.com/q/MXOFWuPisI

## 元信息

| 项 | 内容 |
|---|---|
| 作者 | 巴旦尼亚费奥纳总冠军（xyuan61）、小轩、小烬、小辕、小汐 |
| 当前版本 | v1.2.0 |
| 下载 | 官网 / 网盘（提取码 `XYua`） |
| 许可 | MIT |
