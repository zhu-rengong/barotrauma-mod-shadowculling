# 工程约束

本文件是本仓库唯一的项目约束来源；`.codebuddy/rules/project.mdc` 仅指回这里。开工前必读 `AGENTS.local.md`（本机专属内容，不入库，模板 `AGENTS.local.example.md`），缺失时先询问用户。

## 代码

- .NET 8 / C# 12 现代特性，集合表达式、模式匹配、record、FrozenDictionary、主构造函数；file-scoped namespace、可空标注、PascalCase 成员、camelCase 局部变量、显式 `StringComparison`，不为旧语法让路。
- 不写任何注释与 docstring，改动触及的旧注释一并删除；不写 README 与文档。
- 不保留旧代码、兼容层与迁移逻辑，破坏性变更直接替换。
- 跨平台（Linux / macOS / Windows），不依赖单一操作系统。
- 除了AI会话、本地化文本，一律使用英文。

## 宿主

- 宿主程序集已 publicize，直接访问其类型与成员，不用反射；API 签名、字段与行为以游戏源码为准，不凭记忆猜。
- 只用宿主公开的扩展面，服务走 `PluginServiceProvider.GetService<T>()`，钩子走 `ISimpleHookService.RegisterHook`，网络走 `IGameNetwork`，设置走 `ISettingsService.RegisterSetting` + `BaseSetting<T>.CreateUI`，文本走 `TextManager`，UI 与数据访问用宿主既有类型与机制；能用 Hook/回调修补就不打 Harmony 补丁，宿主没有现成能力优先考虑主流、前沿、稳定的nuget包。
- 不把功能架在宿主之外的运行时，例如外部进程、内嵌浏览器、脚本引擎、本地服务器与套接字、P/Invoke、运行时加载程序集与动态生成代码一律不许使用。
- 不写宿主全局状态、不改宿主 UI 与行为，卸载后不留残留。
- 宿主以可回收加载上下文加载插件，任何被宿主或其他插件遗留的强引用都会导致未能完整卸载。不过，注册进宿主、插件服务的项（控制台命令、Hook、网络 Handler、注册器等）请勿手动注销，它们会随服务释放一并清理。

## 质量

- 改完跑 `dotnet build`，到 0 警告 0 错误并报告即止，不部署、不启停宿主程序。

## 提交

- 每完成一批完整的改动立即在当前分支下提交，不推送。
- 每批改动先递增版本号，`ContentPackageBuilder/Content/filelist.xml` 的 `modversion`（`x.x.x`，主、次、修订，升哪一位由改动本身决定）；无关改动不递增版本。
- 提交message首行`新版本号 + 类型 + 摘要`，正文逐行列出本批改动。

