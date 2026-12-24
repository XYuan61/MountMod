# 参与开发 / 提交改动（协作入口）

> 给外部协作者看的入口：你能改什么、怎么交。
> 共创（衍生新 Mod / 子 Mod / 融合请求）见 [`CO-CREATION.md`](CO-CREATION.md)。

## 定位

《骑马与砍杀2：霸主》的骑兵 AI 与冲锋增强玩法 Mod。源码在 `Source\`，六套 csproj（v1.3.15 / v1.4.5 / v1.4.6 / v1.4.7 / v1.4.8 / v1.5.7）共享同一份源码。

## 改之前

1. 先读 `README.md`（项目做什么、怎么编译、怎么装）。
2. 读 `Source\` 里你要改的文件的注释。
3. 涉及玩家可见文字/入口、MCM 键名与默认值、版本号的改动，先开 Issue 问。
4. **不要写游戏安装目录**：所有产物只落在 `BuildOutput\`（已被 git 忽略），由维护者本人复制进游戏。

## 适合外部协作者的工作

- 文档纠错、玩家文案、数值表（改数值不改键名）、MCM 默认值、测试与日志分析。

## 改完代码必须做的五件事

1. 六版本全编（MSBuild Release/x64，要求 0 error；有 warning 请逐条说明）。
2. 改共享字段 / 方法 / 命名前先查调用方并说明影响面。
3. 同轮更新注释。
4. 写清判据：怎么看出生效 / 没生效（日志关键字、游戏内数字、MCM 面板）。
5. 新增 `.cs` 要登记六套 csproj（都要加 `<Compile Include>`，漏登记 = 代码不生效）。

## 提交与 PR 规矩

- 分支：`feat/<ascii-slug>`、`fix/<ascii-slug>`、`docs/<ascii-slug>`；不要直接推 `master`。
- 提交信息：第一行 `fix(范围): 做了什么`，一次提交只做一件事。
- 不夹带整文件格式化、批量改名、无关重构。
- 游戏内验收由维护者做；PR 里写「已编译 / 未真机验证」。

## 环境与前置

- .NET Framework 4.8 + C# 7.3；参考 DLL 不在仓库里，需自备（目录结构见 `README.md`「编译」）。
- 编译依赖随仓库提供：`packages\`（Newtonsoft.Json，csproj 用 HintPath 引用）与 `LoaderLib\Bannerlord.ModuleLoader.MountMod.dll`（运行时按游戏版本加载对应 dll 的 loader）。
  ⇒ **请不要把它们当作杂物删掉** —— 删了新 clone 的人编译不过、装上去也加载不了。见 README「仓库里的二进制文件」。

## 沟通

- 提 Issue 用 `.github\ISSUE_TEMPLATE\` 里的模板，**Bug 必带**：Mod 版本、日志片段（`Modules\MountMod\logs\MountMod.log` 或 `rgl_log_*.txt`）、复现步骤、装的其它 Mod 列表。
- 拿不准就先发 Issue 问，别先写一大堆代码。

## 许可

本项目按 **MIT License** 授权：可以使用、修改、二次分发（保留署名、版权声明与 `LICENSE`）；允许商业使用。提交 PR 即表示你同意自己的贡献按同一许可发布。
