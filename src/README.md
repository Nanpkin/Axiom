# 源码入口

按文件、界面文字或能力名检索源码；入口不明时查[代码定位表](../docs/development/code-map.md)对应行。

- Domain / Engine：纯状态、规则、仲裁、时间和执行协调；不依赖 UI、Win32、SQLite 或具体 Provider。
- ServiceHost：当前用户会话的管理员后台宿主，拥有 Engine、SQLite 和受权 IPC；尚非正式 Windows Service。
- SessionAgent / Providers.Windows：负责当前会话中的观察与动作，包括进程、显示、音频和快捷键。
- WinUI：默认 `WorkbenchWindow`，通过 Host 请求；旧 `MainWindow`、`RuleDraftWindow`、`GameHdrWindow` 不是当前产品主入口。
- Launcher：短命 `Axiom.exe` 引导后台和 UI，`--background` 仅启动后台。
- Contracts / Infrastructure：跨进程 DTO、统一数据位置、适配器与存储；通用任务和 HDR 分别由 `PluginTaskRuntime`、`GameHdrRuntime` 承载。

职责边界查 [架构地图](../ARCHITECTURE.md) 的相关项；旧计划只在查询历史证据时读取。
