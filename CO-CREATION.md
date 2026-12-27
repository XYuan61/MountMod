# 共创指南（Co-Creation Guide）

欢迎社区共创！开始之前先选一条路——**「写自己的 Mod（子 Mod）」**和**「改 MountMod 本体（衍生版）」**是两回事：安装能不能共存、版本号怎么写、GitHub 仓库怎么做，都不一样。

| | **方式 A · 子 Mod**（推荐 · 与官方共存） | **方式 B · 衍生版**（修改本体 · 与官方不共存） |
|---|---|---|
| 你做什么 | 新建一个你自己的 Mod（自有目录、自有 dll），把 MountMod 当**前置**，用 Harmony 补丁 / 事件 / 反射给它加功能、调平衡 | 直接修改 MountMod 的源码，做成你自己的版本 |
| 和官方 MountMod | **可以同时装**：玩家装「官方 MountMod + 你的子 Mod」，官方照常升级 | **不能共存**：玩家装你的版本，就**不装**官方 MountMod（二选一） |
| GitHub 仓库 | **新建自己的仓库**（不要 Fork MountMod 来改） | Fork MountMod，或下载源码新建独立仓库（保留 LICENSE / NOTICE） |
| 版本号 | 自己的版本号 **+ 适配的 MountMod 版本号** | 自己的版本号 **+ 基于哪个 MountMod 版本** |
| 适合 | 加装备 / 兵种 / 界面 / 规则、做补丁修复、想跟着官方更新 | 深度改核心机制、想做自己的整套改版 |

> **一句话判断**：你的 dll 还要不要和官方 MountMod 的 dll 一起存在？要 → 方式 A；不要（把官方替换掉）→ 方式 B。
>
> ⚠️ 「下载 MountMod 源码改一改、名字还叫 MountMod、把改后的 dll 发出来」既不是子 Mod（不能共存），也不符合本指南——请按**方式 B** 改名字、改 Mod Id、标注基于哪一版发布。

## 一、方式 A：子 Mod（以 MountMod 为前置）

你的 Mod 是一个**独立的 Mod 目录**（`Modules\你的Mod\...`），有自己的 `SubModule.xml` 和 dll，**不改 MountMod 的文件**（不要覆盖它的 dll、XML、存档数据）。

`SubModule.xml` 关键写法：

```xml
<Module>
  <Name value="MySubMod"/>
  <Id value="MySubMod"/>
  <Version value="v1.0.0"/>
  <DependedModules>
    <DependedModule Id="MountMod"/>            <!-- 前置：MountMod -->
    <DependedModule Id="Bannerlord.Harmony"/>  <!-- 写补丁时需要 -->
    <!-- 其余前置按你的需要写 -->
  </DependedModules>
</Module>
```

- 接入方式：**Harmony 补丁**（推荐，只改你要碰的那几个方法）、订阅事件、调用公开入口。
- 请写明你**测试过的 MountMod 版本**，例如 README 第一段写 `Requires MountMod v1.2.0`（或 `v1.2.x`）；MountMod 更新后请自行回归。
- 不建议依赖 MountMod 的存档内部字段或私有实现（版本变化容易失效）；用 Harmony 补了哪些 MountMod 方法请在 README 写清，方便其他子 Mod 避开冲突。
- Mod 名建议写作「XXX（MountMod 子 Mod）」，不要直接叫「MountMod XXX」以免被当成官方。

**版本号规则（重点）**：自己的版本号 + MountMod 的版本号，例：

| 位置 | 写法 |
|---|---|
| GitHub Release 标签（tag） | `v1.0.0`（用你自己的版本） |
| Release 标题 | `v1.0.0 · for MountMod v1.2.0` |
| README 第一段 | `Requires MountMod v1.2.0`（写实测范围，如 v1.2.x） |
| `SubModule.xml` 的 `<Version>` | `v1.0.0`（你自己的版本） |
| SemVer（可选） | `1.0.0+mountmod.1.2.0` |

> 例：**MySubMod v1.0.0 for MountMod v1.2.0** —— 一看就知道「你的 Mod 是 1.0.0、对应 MountMod 1.2.0」。

## 二、方式 B：衍生版（修改 MountMod 本体）

你改的是 MountMod 的源码，产出的 dll 会**替换**官方 MountMod——与官方版本不共存。这不是子 Mod，请按下面规矩来：

- **独立发布**：玩家装了你的版本就不要再装官方 MountMod（在 README / 发布页写清「与官方 MountMod 不共存」）。
- **改 Mod Id 和名字**：`SubModule.xml` 的 `<Id>` 改成自己的（例如 `MyMeritVariant`），目录名/显示名也换掉；**不要继续用 MountMod 这个 Id**（否则玩家同时装 / 装官方更新会互相覆盖，也容易被误认为官方）。示例：`MyVariant` / 「XX 的 MountMod 改版」。
- **保留 MIT 版权与许可**：`LICENSE` 原文保留；按 `NOTICE.md` 在简介加「致谢」：**基于 巴旦尼亚费奥纳总冠军（xyuan61）、小轩、小烬、小辕、小汐 的 MountMod 修改**（附原项目链接）。
- **版本号**：自己的版本 + 基于哪个 MountMod 版本，例：
  - `v1.0.0 · based on MountMod v1.2.0`
  - SemVer（可选）：`1.0.0+mountmod.1.2.0`
  - `SubModule.xml` 的 `<Version>` 写你自己的版本。
- **GitHub 做法**（二选一）：
  1. 在 GitHub 上 **Fork** `XYuan61/MountMod`（页面右上角 Fork），改自己的 fork —— 仓库页会显示「forked from」，来源清楚；
  2. 下载源码 zip，在自己新建的仓库里放改好的版本。
  改完记得**改 Id / 改名字 / 改版本号**，再发 Release。
- 不要以 MountMod 官方名义发布改版；存档不保证与官方兼容（请在 README 写测试情况）。

## 三、Fork、PR 与融合请求（想把改动合回官方）

**小词解释**：
- **Fork**：GitHub 上「复制到我自己账号下」的按钮（会保留「来自哪个仓库」的标记）。
- **Pull Request（PR）**：从你的分支往官方仓库提「请合并我的修改」。
- **Issue**：给官方留的帖子（问题 / 建议 / 请求）。
- **Tag / Release**：给某一版贴书签、发下载页。

- **只想做自己的子 Mod**：**不需要 Fork**，新建自己的仓库即可（Fork 会显示「forked from MountMod」，容易被误认为官方分支）。
- **想把改动并进 MountMod 主版本**：Fork 官方仓库 → 在你自己的分支改（不要直接改 master）→ 点 **Contribute → Open pull request** 提 PR（或在 Issue 写标题 `[融合请求]`），写清：改了什么 / 为什么 / 测试版本（游戏版本 + MountMod 版本）/ 存档兼容 / 影响范围。
- **审核**：维护者按兼容性、存档安全、代码质量、与整体设计是否一致来评估；不保证全部接受。
- **并入后**：更新日志与宣传里会署名共创作者；**未被并入**：可继续按 §一 / §二 独立发布，不受影响。

## 四、署名与致谢

- 本项目署名：**巴旦尼亚费奥纳总冠军（xyuan61）、小轩、小烬、小辕、小汐**。
- 衍生 / 子 Mod 请在「致谢」章节注明原作者「巴旦尼亚费奥纳总冠军（xyuan61）」（见 `NOTICE.md`）；不需要列出全部项目署名成员。
- 并入主版本后，主版本的宣传与致谢中会列出共创作者名称（具体写法由维护者确认）。

## 五、联系与反馈

- Issue / PR：本仓库 GitHub Issues
- 官网：https://xyuan61.top/
- QQ 群：https://qm.qq.com/q/MXOFWuPisI

## 六、许可

代码与文档按 MIT License 授权（见 `LICENSE`）；署名与致谢约定见 `NOTICE.md`。

## 附录：GitHub 新手一步一步（网页上点就行，不用会命令行）

**先认识页面**：打开一个仓库页面，中间就是文件列表。**点文件名就能看内容**（不用下载）；点 `.md` 文件同样能直接读。想存下来：右侧 `Code` 按钮 → `Download ZIP` 下整份源码。

**找到共创指南**：每个仓库根目录里都有 **`CO-CREATION.md`**（8 个仓库同名同位置）；开发/提 PR 的规矩看根目录 `CONTRIBUTING.md`。

### 1) 我要做子 Mod（不用 Fork，新建自己的仓库）
1. 登录 GitHub → 右上角 **+ → New repository**。
2. 起名（英文/短横线，例 `MyMeritSubMod`）、选 **Public** → **Create repository**。
3. 新仓库页点 **uploading an existing file**（或 **Add file → Upload files**），把 Mod 文件夹拖进去 → 下面 **Commit changes**。
4. 点 `README.md` → 右上角**铅笔** → 写清：这是什么、**`Requires: 原 Mod vX.Y.Z`**（你测过的版本）、怎么装 → **Commit changes**。
5. 发布下载：仓库页右侧 **Releases → Create a new release** → Tag 填自己的版本（例 `v1.0.0`）→ 标题写 `v1.0.0 · for 原 Mod vX.Y.Z` → 把 zip 拖进附件 → **Publish release**。

### 2) 我要改官方代码做衍生版（Fork）
1. 打开官方仓库 → 右上角 **Fork** → **Create fork**（复制一份到你账号；你的仓库会显示 forked from …）。
2. 在你 fork 里改文件：点文件 → 右上铅笔 → 改完 `Commit changes`；或 `Code → Download ZIP` 下回去改、再传。
3. 按 `CO-CREATION.md` §二：**改 `Packaging\SubModule.xml` 的 Id、改仓库/发布名、改版本号**（写 based on 原 Mod vX.Y.Z），保留 `LICENSE`、`NOTICE.md`。
4. 发 Release 同上。

### 3) 我想把改动提回官方（Pull Request）
1. 先 **Fork** 官方仓库（同上）；在你的 fork 里改好。
2. 点你仓库页面上方的 **Contribute → Open pull request** → **Create pull request**。
3. 标题一句话；正文写：**改了什么、为什么、测试版本（游戏 + 原 Mod）、存档兼容、影响范围**（想更稳就先在官方仓库 **Issues → New issue** 写 `[融合请求]` 问一声）。
4. 等维护者回复；合并后你的名字会进更新日志/致谢。不合并也不影响你按子 Mod / 衍生版自己发。

### 4) 常见小词
- **Repository（仓库）**= 项目文件与历史；**Commit（提交）**= 一次保存（自动留记录）；**Branch（分支）**= 平行版本线。
- **Fork**= 把别人仓库复制一份到你账号下（仍标着来自哪）；**Clone**= 用 git 工具下到本地（不会命令就用 Download ZIP）。
- **Issue**= 发帖报告问题/提建议；**Pull Request（PR）**= 请求对方合并你的修改；**Tag / Release**= 给某次提交贴版本标签 / 发布带下载附件的版本页。
- **Star**= 收藏点赞；**Watch**= 关注更新通知。

> 还是不确定？在群里问，或先在官方仓库开个 Issue 问——**别怕问，先问比闷头改省事**。
