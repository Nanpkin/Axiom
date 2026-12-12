# 开发与验证

日常开发从仓库 [AGENTS.md](../../AGENTS.md) 进入。跨层任务需要跟踪时才建短计划，记录消费者、未决项和验收方式。

## 限定验证

- 在仓库根目录使用 PowerShell 7。按本次 diff 更新 [tools/change-test-suites.txt](../../tools/change-test-suites.txt)，每行写完整测试类或精确方法，执行 `pwsh -NoProfile -File tools/test-core.ps1`。临时缩小范围可加 `-SuiteFile <清单路径>`。Linux 用 `bash tools/test-core.sh <清单路径>`，只选支持项。
- 修复只复查受影响项，保留其他有效结果；不机械重跑全套/全UI/全原生/媒体。CI范围与本机一致，发布复用准确main检查。
- 构建受影响项目即可；需要交付应用时才用统一打包入口。临时实机夹具优先现有工具/framework-dependent，证据明确区分合成、真实API、UI草稿与真实配置链路。
- 纯文档改动只核对内容、链接、隐私与 `git diff --check`。`pwsh -NoProfile -File tools/check-docs.ps1 README.md docs/development/code-map.md` 可指定文档，省略路径时检查当前入口与开发、产品、架构和用户文档。工具检查行内相对链接、简单标题锚点、旧清单和过期命令，不访问网络。文档轮不改测试清单、不构建或重启应用。性能按[政策](performance.md)规定的场景测量。
- SDK 按 `global.json`，依赖按锁文件，复用系统 SDK 和 NuGet 缓存。例如只构建工作台可运行 `dotnet build src/Axiom.WinUI/Axiom.WinUI.csproj -c Release -p:Platform=x64 -p:RestoreLockedMode=true`。工具或环境失败需单独报告。

## 提交

- 公开仓库排除真实配置、日志、截图、设备标识、本机路径和凭据。改写共享历史须有所有者明确授权。
- 新检出设置[固定提交身份](commit-identity-repair.md)。提交前用 `git var GIT_AUTHOR_IDENT` 和 `git var GIT_COMMITTER_IDENT` 核对两者均为 `Axiom Contributors <63274913+Nanpkin@users.noreply.github.com>`，提交后核对实际记录。

## 文档维护

交接只在版本、实机结果、未决问题或证据入口变化时更新，替换过期条目，目标 15 行以内。文件入口归代码定位表，稳定行为归对应契约，历史从 Git 或专题查。
