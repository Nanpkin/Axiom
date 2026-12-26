# 测试入口

从[代码定位表](../docs/development/code-map.md)查相关测试，按本次改动维护[本批清单](../tools/change-test-suites.txt)。在仓库根目录用 PowerShell 7 运行下方命令。

Domain/Engine 测试覆盖规则、状态、冲突、时序、接管、执行、模式与生命周期；存储和协议测试覆盖任务快照、配置恢复、活动来源和 HDR。WorkbenchPresentationTests 验证断连、未知和未生效状态不假报成功。纯 UI 文案映射源码链接到测试项目，不引入 WinUI 运行时依赖。

ArchitectureTests 检查引用与编译元数据，UI 仅依赖 Contracts。真实 Windows/游戏/窗口行为须另行实际验证，fake 通过不能代替。

## Provider 测试边界

Engine.Tests 通过项目引用使用 Axiom.Providers.Windows 的 `net10.0` 目标。它保留共享算法、状态机和系统调用封装，排除依赖 WinRT 的蓝牙、媒体、屏幕颜色及主屏 HDR 实现，不构建原生启动保护组件。Linux 可按[工作流](../docs/development/workflow.md)运行适用的合成测试。涉及 Windows API 的用例仍需 Windows。

SessionAgent 与 Providers.Windows.Tests 使用 `net10.0-windows10.0.26100.0` 目标，包含完整 WinRT 实现及原生组件。Windows 测试项目直接引用 SessionAgent 和 Infrastructure，使用生产注册表检查跨端路由，观察流测试使用合成来源。新增 Provider 代码由项目自动编译。若直接依赖 WinRT，请在 Provider 项目中明确划定适用目标，并把实机验证放入 Windows 测试项目。Host、Agent、WinUI 和 Launcher 的部分代码仍按所属项目显式链接，避免将可执行入口带入核心测试。

```powershell
pwsh -NoProfile -File tools/test-core.ps1
```

验证政策见 [测试策略](../docs/architecture/testing-strategy.md)；临时清单和 Linux 入口见[工作流](../docs/development/workflow.md)。性能数值只按 [性能政策](../docs/development/performance.md) 安排。
