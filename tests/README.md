# 测试入口

从[代码定位表](../docs/development/code-map.md)查相关测试，按本次改动维护[本批清单](../tools/change-test-suites.txt)。在仓库根目录用 PowerShell 7 运行下方命令。

Domain/Engine 测试覆盖规则、状态、冲突、时序、接管、执行、模式与生命周期；存储和协议测试覆盖任务快照、配置恢复、活动来源和 HDR。WorkbenchPresentationTests 验证断连、未知和未生效状态不假报成功。纯 UI 文案映射源码链接到测试项目，不引入 WinUI 运行时依赖。

ArchitectureTests 检查引用与编译元数据，UI 仅依赖 Contracts。真实 Windows/游戏/窗口行为须另行实际验证，fake 通过不能代替。

```powershell
pwsh -NoProfile -File tools/test-core.ps1
```

验证政策见 [测试策略](../docs/architecture/testing-strategy.md)；临时清单和 Linux 入口见[工作流](../docs/development/workflow.md)。性能数值只按 [性能政策](../docs/development/performance.md) 安排。
