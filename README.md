# Axiom

Axiom 是 Windows 桌面自动化工具。你可以根据程序运行、时间、快捷键或设备状态触发动作。关闭窗口后，已启用的任务继续在后台工作。

## 第一次使用

1. 解压便携 ZIP 后运行 `Axiom.exe`，或安装 EXE 后从开始菜单打开。开发预览需保留 `artifacts/Axiom-preview` 完整目录。程序会请求当前账户的管理员权限。两种分发包都包含运行依赖，干净 Windows 环境仍待验收。
2. 在“自动化”中点“＋ 新建”，填写名称、检测条件和动作。保存前可在“这条规则会做什么”中检查触发条件、时段和结束方式。普通任务默认保存后启用，也可以关闭“启用任务”。要从示例开始，打开“规则库选项 → 从常用场景创建”，先审阅默认暂停的草稿。
3. 在自定义分类中新建的规则会归入该分类。保存后可在列表首行查看状态或暂停。启用只表示允许检测。打开规则行末菜单的“查看状态与活动”，可核对后台读取时的状态和最近关联的动作、释放或恢复记录。组合规则可继续点“查看组合条件”，逐项检查当前哪些条件成立、不成立或未知。缺少记录时无法确认执行结果。旧记录没有来源信息时可切换到“查看全部活动”。

## 常用功能

| 场景 | 入口与行为 |
|---|---|
| 游戏启动后切换 HDR | 选择“程序运行”和“设置 HDR”。后台启动前已经运行的游戏不会被补接管。正常退出后尝试恢复本轮初始状态。修改、暂停或删除最后一条正在控制该显示器的规则，会保留当前 HDR 并取消本轮恢复。 |
| 查找和复制规则 | 可搜索规则名、分类、程序文件名、条件或动作名，用“类型筛选”组合指定条件和动作。规则行末的“复制为暂停草稿”会保留原分类，保存后成为独立规则。 |
| 外接屏和设备音量 | 用[外接显示器状态](docs/user/external-display.md)区分有外接屏参与显示和仅用内屏。可[设置指定耳机或音箱音量](docs/user/output-volume.md)，设备离线时不会改用默认设备。 |
| 减少重复配置 | “程序组”管理名单。“工具箱”可同步 Steam 游戏、管理托盘图标、设置亮度滚轮或配置定时 Hosts。 |
| 按键和游戏工具 | “工具箱 → 按键映射”可将单键或组合键映射为按键序列，新映射默认暂停。“Minecraft 图形设置”可在 PCL 启动时检查 Java 的 NVIDIA 呈现方法。 |
| 游戏模式与串流 | 在“设置 → 游戏模式”中手动或按程序启用。自动化也可使用 [Foundation Sunshine 串流条件](docs/user/game-mode-wiki.md#sunshine-串流条件)。 |
| 观察操作 | “使用观察”由用户主动开启，帮助发现可自动化的操作。候选任务需要审阅和保存。 |

“设置 → 外观”可切换跟随系统、浅色或深色主题。“设置 → 快捷键”管理窗口显示与隐藏，初始组合为 Ctrl+Alt+A。“设置 → 登录启动”登记当前用户最高权限的后台计划任务，不保存密码。移动程序后请更新启动位置，删除程序前先关闭登记。要停止检测，在“设置 → 停止与退出”操作。游戏正在使用 HDR 自动恢复时，请先正常退出游戏并等待恢复。

配置保存在 `%USERPROFILE%\.axiom`。需要迁移时，按[手动备份与恢复](docs/user/configuration-backup.md)操作。导出文件未加密，可能包含程序路径、启动参数和个人名单，请勿公开上传。

以上描述对应仓库源码。已安装预览的版本、实机证据和待验项见[当前状态](docs/product/current-state.md)。

## 开发入口

先读 [AGENTS.md](AGENTS.md)。按界面文字或能力名查找 `src/` 和 `tests/`，入口不明时查[代码定位表](docs/development/code-map.md)。按需查看[架构地图](ARCHITECTURE.md)、[任务接入](docs/development/task-authoring-contracts.md)、[工作台约定](docs/product/workbench-ui.md)或[文档索引](docs/README.md)。

使用 `global.json` 固定的 SDK 和 PowerShell 7。在仓库根目录按改动选择命令。代码改动先更新 [本批测试清单](tools/change-test-suites.txt)，文档改动可单独检查链接与命令。

```powershell
pwsh -NoProfile -File tools/test-core.ps1
pwsh -NoProfile -File tools/check-docs.ps1 README.md docs/development/code-map.md
```

详见[开发与验证](docs/development/workflow.md)。仅在需要更新本机预览、打包或发布时，按[分发说明](docs/development/distribution.md)操作。
