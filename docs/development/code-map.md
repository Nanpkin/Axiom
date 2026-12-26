# 按功能定位代码

只读本轮相关行；先定位入口再核对实际实现。方法级细节在 [能力参考](capability-reference.md)，不要默认通读。产品状态见 [当前交接](../product/current-state.md)。

| 改动范围 | 代码入口 / 检索词 | 相关测试定位 |
|---|---|---|
| 按规则 ID 与版本查活动 / 详情与批量结果 | [Activity UI](../../src/Axiom.WinUI/WorkbenchWindow.Activity.cs)、[授权接口](../../src/Axiom.Engine/EngineHost.Activity.cs)、[日志队列](../../src/Axiom.Infrastructure/ActivityJournal.cs)、[存储](../../src/Axiom.Infrastructure/SqliteActivityStore.cs)、WindowsProgramBatch；契约见[UI说明](../product/workbench-ui.md#活动记录详情契约) | ActivityHistoryTests及WorkbenchPresentation日志方法、TrayAction批量结果用例 |
| 工具箱图标入口 / 设置紧凑列表与二级导航 | [CompactPages](../../src/Axiom.WinUI/WorkbenchWindow.CompactPages.cs)；详情复用原Toolbox/Theme/Shortcuts/Views/GameMode | WorkbenchPresentationTests；真实入口/返回/窄窗检查 |
| 游戏模式用户Wiki | [唯一正文](../user/game-mode-wiki.md)、[离线阅读页](../../src/Axiom.WinUI/WorkbenchWindow.GameModeWiki.cs)；行为变化同步正文 | 本轮入口/返回/滚动实际检查 |
| 游戏模式设置与可组合状态检测 | [声明](../../src/Axiom.Contracts/GameMode.cs)、[注册](../../src/Axiom.Infrastructure/GameModePlugin.cs)、[Host状态](../../src/Axiom.ServiceHost/PluginTaskRuntime.GameMode.cs)、[设置UI](../../src/Axiom.WinUI/WorkbenchWindow.GameMode.cs)、[产品约定](../product/game-mode.md) | GameModeTests / GameModeCompositionTests；组合不代表实际停采 |
| 进程组 / 绑定已有组 / Steam 自动组 | [声明与引用展开](../../src/Axiom.Contracts/ProcessGroups.cs)、[组库](../../src/Axiom.Infrastructure/SqliteProcessGroupStore.cs)、[Host 路由](../../src/Axiom.ServiceHost/WorkbenchUtilities.cs)、[Steam 同步](../../src/Axiom.Infrastructure/SteamToolManager.cs)、[组编辑与选择](../../src/Axiom.WinUI/WorkbenchWindow.Groups.cs) | ProcessGroupTests / SteamToolTests；组引用绑定更新，规则和游戏模式名单仍独立 |
| 规则库分类 / 紧凑列表 | [分类偏好](../../src/Axiom.WinUI/RuleCollections.cs)、[分类交互](../../src/Axiom.WinUI/WorkbenchWindow.RuleCollections.cs)、[列表与保存后定位](../../src/Axiom.WinUI/WorkbenchWindow.Rules.cs)；本地界面偏好不改任务执行 | RuleCollectionsTests / RuleEditingTests |
| 保存结果未确认 / 跨 HDR 另存暂停任务 | [编辑状态与核对](../../src/Axiom.WinUI/TaskEditorState.cs)、[表单](../../src/Axiom.WinUI/WorkbenchWindow.Views.cs)、[保存与核对请求](../../src/Axiom.WinUI/WorkbenchWindow.Rules.cs) | RuleEditingTests / CapabilityPickerTests |
| 游戏 HDR 基线 / 同屏冲突与退出恢复 | [规则声明](../../src/Axiom.Infrastructure/GameHdrTaskDefinitions.cs)、[控制轮次](../../src/Axiom.ServiceHost/GameHdrRuntime.cs)、[进程监控](../../src/Axiom.SessionAgent/GameHdrAgent.cs)、[恢复约定](game-hdr-preview-contracts.md) | GameHdrPersistenceTests |
| 大任务快照 / 不可用规则隔离 | [分帧](../../src/Axiom.Contracts/AutomationProtocol.cs)、[Host](../../src/Axiom.ServiceHost/AutomationPipeServer.cs)、[UI 读取](../../src/Axiom.WinUI/WorkbenchClient.cs)、[任务载入](../../src/Axiom.ServiceHost/PluginTaskRuntime.cs) | TaskSnapshotRecoveryTests |
| 配置备份与恢复 | [用户操作](../user/configuration-backup.md)、[设置页](../../src/Axiom.WinUI/WorkbenchWindow.ConfigurationBackup.cs)、[传输](../../src/Axiom.Contracts/ConfigurationTransfer.cs)、[预览与确认](../../src/Axiom.ServiceHost/ConfigurationSession.cs)、[离线事务](../../src/Axiom.Infrastructure/ConfigurationBackup.Sqlite.cs) | ConfigurationBackupTests |
| 通用任务声明、编译和组合 | [AutomationTasks](../../src/Axiom.Domain/AutomationTasks.cs)、[AutomationTaskCompiler](../../src/Axiom.Engine/AutomationTaskCompiler.cs)、[Host 插件](../../src/Axiom.Infrastructure/BuiltInAutomationPlugins.cs)、[Agent 路由](../../src/Axiom.SessionAgent/BuiltInSessionProviders.cs)、[接入示例](extension-task-guide.md) | CapabilityRegistrationTests、UsageObservationTests 完整目录导出及该能力的严格导入用例 |
| 会话管道路由 / Host 连接容量 | [SessionPipeName](../../src/Axiom.Contracts/SessionPipeName.cs)、各 Protocol 端点、[共享监听](../../src/Axiom.ServiceHost/LocalPipeFactory.cs)、[管理服务](../../src/Axiom.ServiceHost/AutomationPipeServer.cs)；见[IPC](../architecture/ipc.md) | LocalUserPipeTests |
| 保存、IPC、执行与生命周期 | [任务库](../../src/Axiom.Infrastructure/SqliteAutomationTaskStore.cs)、[PluginTaskRuntime](../../src/Axiom.ServiceHost/PluginTaskRuntime.cs)、[AutomationPipeServer](../../src/Axiom.ServiceHost/AutomationPipeServer.cs) | 对应持久化/Host用例，不默认全跑 |
| Engine仲裁、时序、执行上下文 | [Engine目录](../../src/Axiom.Engine)、[Domain目录](../../src/Axiom.Domain)；检索EngineHost.Rules/Execution与对应contract | 按当前行为选精确Fact |
| 任务HDR/时段自动暂停与列表推送 | [外层运行条件](../../src/Axiom.ServiceHost/PluginTaskRuntime.RunConditions.cs)、[共享HDR通知](../../src/Axiom.Providers.Windows/WindowsPrimaryHdrSource.cs)、[编辑/状态流](../../src/Axiom.WinUI/WorkbenchWindow.RunConditions.cs) | TaskRunConditionsTests / TaskRunConditionsEditorTests及本轮精确Host用例 |
| WinUI任务表单、字段与选择弹窗 | [Views](../../src/Axiom.WinUI/WorkbenchWindow.Views.cs)、[CapabilityPicker](../../src/Axiom.WinUI/WorkbenchWindow.CapabilityPicker.cs)、[TaskEditorState](../../src/Axiom.WinUI/TaskEditorState.cs) | 相关状态类及真实本轮UI操作 |
| 条件结束恢复开关 | TaskCapability.OriginalActionId声明恢复/一次性动作配对；[TaskEditorState](../../src/Axiom.WinUI/TaskEditorState.cs)切换并保留兼容参数，Views渲染；复用原恢复执行链 | RestoreSwitchTests / CapabilityPickerTests |
| 时段一次、重试与持久去重 | [WindowOnce声明](../../src/Axiom.Contracts/WindowOnceCapabilities.cs)、[事件源](../../src/Axiom.SessionAgent/WindowOnceEventSource.cs)、[Host](../../src/Axiom.ServiceHost/PluginTaskRuntime.WindowOnce.cs)、[记录](../../src/Axiom.Infrastructure/SqliteAutomationTaskStore.WindowOnce.cs) | WindowOnceCatalogTests / WindowOnceRuntimeTests |
| 精准每日、单次日期、时段间隔 | [Contracts](../../src/Axiom.Contracts)、[Agent](../../src/Axiom.SessionAgent)；检索DailyTime / OnceTime / WindowedInterval | 同名Tests，仅受影响项 |
| 每月多日期/最后一天 | [月度声明](../../src/Axiom.Contracts/MonthlyTimeCapabilities.cs)、[最近期限](../../src/Axiom.SessionAgent/MonthlyEventSource.cs)、[注册](../../src/Axiom.Infrastructure/MonthlyTimePlugin.cs) | MonthlyTimeTests；每日名称变化看DailyTimeTests |
| 工具箱定时Hosts / 自定义DNS与DoH | [工具入口](../../src/Axiom.WinUI/WorkbenchWindow.HostsTool.cs)、[声明](../../src/Axiom.Contracts/HostsCapabilities.cs)、[DNS](../../src/Axiom.Infrastructure/HostsDnsResolver.cs)、[管理区更新](../../src/Axiom.Infrastructure/HostsFileUpdater.cs)、[管理员执行](../../src/Axiom.ServiceHost/PluginTaskRuntime.Hosts.cs) | HostsToolTests；目录变化的UsageObservationTests精确预算Fact |
| 普通/硬件亮度与恢复 | [普通接口](../../src/Axiom.Providers.Windows/WindowsBuiltInBrightness.cs)、[硬件接口](../../src/Axiom.Providers.Windows/WindowsHardwareBrightness.cs)；[有限渐变](../../src/Axiom.Providers.Windows/BrightnessFade.cs)、[字段](../../src/Axiom.Contracts/BrightnessFadeSettings.cs)；检索BrightnessRestore | BrightnessFade / BuiltInBrightness / HardwareBrightness / BrightnessAdjustment / BrightnessRestore Tests |
| 画面明亮面积、大块亮区与检测时段 | [声明](../../src/Axiom.Contracts/ScreenContentCapabilities.cs)、[Agent](../../src/Axiom.SessionAgent/ScreenContentCapabilityProvider.cs)、[状态](../../src/Axiom.Providers.Windows/ScreenContentObservation.cs)、[亮区分析](../../src/Axiom.Providers.Windows/ScreenBrightRegions.cs)、[DXGI/GPU](../../src/Axiom.Providers.Windows/WindowsScreenContentCapture.cs)、[颜色通知](../../src/Axiom.Providers.Windows/WindowsScreenContentColorEvents.cs) | ScreenContentTests；WindowsScreenContentTests仅本机；新目录需精确摘要预算Fact |
| 按键映射 / 单键触发与重复发送 | [映射编辑](../../src/Axiom.WinUI/WorkbenchWindow.KeyMappings.cs)、[组合校验](../../src/Axiom.Contracts/HotkeyCapabilities.cs)、[注册与发送](../../src/Axiom.SessionAgent/KeyboardCapabilityProvider.cs)、[快捷键约定](keyboard-shortcuts.md) | HotkeyCapabilityTests，窗口开关另查 KeyboardShortcutTests |
| Sunshine 串流状态 | [声明](../../src/Axiom.Contracts/SunshineCapabilities.cs)、[组合](../../src/Axiom.Infrastructure/SunshinePlugin.cs)、[推送](../../src/Axiom.SessionAgent/SunshineCapabilityProvider.cs)、[本机配置](../user/game-mode-wiki.md#sunshine-串流条件) | SunshineTests |
| Minecraft 图形设置 / PCL 与 NVIDIA | [工具入口](../../src/Axiom.WinUI/WorkbenchWindow.MinecraftTool.cs)、[声明](../../src/Axiom.Contracts/MinecraftTool.cs)、[编译](../../src/Axiom.Infrastructure/MinecraftPlugin.cs)、[执行](../../src/Axiom.SessionAgent/MinecraftCapabilityProvider.cs) | MinecraftToolTests |
| 程序、窗口、前台、快捷键、托盘 | [Infrastructure](../../src/Axiom.Infrastructure)、[Agent](../../src/Axiom.SessionAgent)、[Windows](../../src/Axiom.Providers.Windows)；检索Program / Window / Foreground / Keyboard / Tray | 对应能力名Tests |
| 程序启动后隐藏托盘 / 启动遮蔽与手动重开 | [启动声明](../../src/Axiom.Contracts/ProgramCapabilities.cs)、[启动及托盘协调](../../src/Axiom.Providers.Windows/WindowsProgramStart.cs)、[启动入口](../../src/Axiom.Providers.Windows/WindowsProgramControl.cs)、[恢复与组件缓存](../../src/Axiom.Providers.Windows/WindowsStartupWindowGuard.cs)、[原生保护](../../src/Axiom.Providers.Windows/Native/StartupWindowGuard.cpp)；[ADR0012](../adr/0012-recoverable-startup-window-guard.md) | ProgramPluginTests；本轮原生/HECATE记录见实验文档 |
| 工具箱任务栏托盘管理 | [UI](../../src/Axiom.WinUI/WorkbenchWindow.TrayTool.cs)、[工具配置](../../src/Axiom.Contracts/TrayTool.cs)、[Host](../../src/Axiom.ServiceHost/PluginTaskRuntime.TrayTool.cs)、[观察流](../../src/Axiom.SessionAgent/TrayToolObservationStream.cs)、[窗口批次](../../src/Axiom.Providers.Windows/TrayWindowBatch.cs)、[可见性读回](../../src/Axiom.Providers.Windows/WindowsTrayConfirmation.cs) | TrayToolTests、TrayWindowBatchTests、TrayConfirmationTests。TrayActionTests 涉及真实托盘注册 |
| 按名称检测蓝牙连接 / 显示托盘 | [声明](../../src/Axiom.Contracts/BluetoothDeviceCapabilities.cs)、[注册](../../src/Axiom.Infrastructure/BluetoothDevicePlugin.cs)、[Agent](../../src/Axiom.SessionAgent/BluetoothDeviceCapabilityProvider.cs)、[系统端点](../../src/Axiom.Providers.Windows/WindowsBluetoothDevices.cs)、BluetoothDeviceObservation；tray.show复用TrayPlugin / WindowsTrayActions；托盘恢复走ConditionRestorePlugin / WindowsTrayActions.Restoration / 通用租约 | BluetoothDeviceTests / WindowsBluetoothDeviceTests / TrayActionTests；模板BluetoothTrayRecipe方法；DSX需实机响应重建通知 |
| 快捷键+滚轮手动亮度 | [工具UI](../../src/Axiom.WinUI/WorkbenchWindow.BrightnessWheel.cs)、[配置](../../src/Axiom.Contracts/BrightnessWheelTool.cs)、[Host](../../src/Axiom.ServiceHost/PluginTaskRuntime.BrightnessWheel.cs)、[Agent](../../src/Axiom.SessionAgent/BrightnessWheelAgent.cs)、[输入](../../src/Axiom.Providers.Windows/WindowsBrightnessWheelHook.cs)、[有限手势](../../src/Axiom.Providers.Windows/WindowsBrightnessWheelGesture.cs)、[浮层](../../src/Axiom.SessionAgent/BrightnessWheelOverlay.cs)；BrightnessNativeOwnership | BrightnessWheel相关精确用例；实机仅新工具输入/接管/停止 |
| 音频、电源、会话、网络、USB、文件 | Infrastructure、SessionAgent、Providers.Windows，检索Audio / Microphone / Power / Session / Network / Wifi / Usb / FileArrival | 对应能力名Tests |
| 主动观察、摘要与严格导入 | [UsageAnalysis](../../src/Axiom.Infrastructure/UsageAnalysis.cs)、[UsageJournal](../../src/Axiom.Infrastructure/UsageJournal.cs)；检索UsageObservation | UsageObservationTests的直接方法；目录变化才选完整目录预算Fact |
| 文档链接、开发命令与定向测试 | [检查工具](../../tools/check-docs.ps1)、[工作流](workflow.md)、[本批清单](../../tools/change-test-suites.txt) | 文档检查可仅传相关路径 |
| 打包、清理、CI与发布 | [tools](../../tools)、[workflows](../../.github/workflows)、[分发说明](distribution.md) | 只选本轮发布/来源/布局边界 |

## 最短查找路径

1. 先由能力ID/用户名称找Contracts声明。
2. 在Infrastructure找对应Plugin/编译/允许组合。
3. 到SessionAgent找Provider，再到Providers.Windows找原生适配。
4. 仅遇到保存/执行/恢复问题追Host/Engine及对应contract；UI不直接调Provider。

## 容易误判

- WorkbenchWindow是当前界面；旧MainWindow/RuleDraftWindow是维护入口，不是用户主流程。
- HDR兼容后端与通用PluginTaskRuntime并存，不把新能力塞进旧HDR表。
- CommandOrigin只给Host冻结规则版本/事件来源和值，不扩Provider wire。
- 新能力沿用声明字段、通用编辑和测试；不为定位进度扫描整个源码，旧测试数不代表当前验证。
