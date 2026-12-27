# Named Pipes contract

通用任务配置已通过 `AutomationProtocol` 独立管道承载，目录、组合与版本化配置见 [任务接入 contract](../development/task-authoring-contracts.md)。旧 HDR 协议保留作适配器与 Agent 兼容，不是新增 UI 能力的扩展入口。

只使用本地 Named Pipes 连接 UI ↔ Service、Session Agent ↔ Service。Service 是唯一规则/配置入口；UI 不直接调用 Agent 执行系统操作。协议不是远程 shell。

## 工作台任务快照与活动

[AutomationProtocol](../../src/Axiom.Contracts/AutomationProtocol.cs) 普通帧上限 256 KiB。只有超出单帧的工作台 `save` 请求可走 `save-stream`。Host 核对连接身份、会话、请求 ID、期限及长度并回复 `save-ready` 后，工作台才发送完整请求。总上限 260 KiB，首帧 256 KiB，末帧严格匹配余量。Host 在原读取时限和请求期限内接收，重新核对操作、版本、ID、期限和所有字段，沿用原权限、任务编译和版本检查。保存、备份导出与预览共用单条插件任务 258 KiB 预算，计入最长版本、启用和重新绑定输出设备所需的空间。见 [SaveFrameTests](../../tests/Axiom.Engine.Tests/SaveFrameTests.cs)。

`read`、`save`、`delete` 的完整快照回复超出单帧时使用 `snapshot-stream`。按同一管道顺序发送，校验请求 ID、回复类型、版本、总长和每帧长度。快照最多 40 MiB，含 128 条插件任务、保存回执、32 条独立 HDR 规则、目录与观测。Host 同时最多为两个超过 1 MiB 的快照继续分配帧并发送，取消或结束后清零归还。旧端不支持大保存请求或超过旧上限的回复，请一起更新四个入口。已提交后回执失败直接断流，界面提示核对结果，不自动重发。见 [TaskSnapshotRecoveryTests](../../tests/Axiom.Engine.Tests/TaskSnapshotRecoveryTests.cs)。

`read-rule-diagnostics` 按规则 ID 读取当前状态和关联活动，活动按游标分页。旧后台明确拒绝新操作或字段时，工作台可改用 `read-rule-activity` 只读关联活动。详情仍用 `read-activity-detail` 按活动 ID 读取。历史记录仅在有确切来源时携带规则 ID 和当时版本，旧记录不会因标题相同而归入新规则。详见[工作台活动记录](../product/workbench-ui.md#活动记录详情契约)。

托盘持续跟随复用 Provider 观测帧。仅观察请求 ID 以 `progress-` 开头时，Agent 才可在托盘进度样本附带 `LeaseRequestId`，对应控制管道的初次租约请求。旧订阅省略此字段。Host 只将当前授权租约、目标方向和样本匹配的反馈关联到发起规则及其版本。进度先到时保留最新项，接管确认后才展示。未带标识的旧端进度不能证明本轮成功。见[租约与切换测试](../../tests/Axiom.Engine.Tests/WindowsTrayFollowDiagnosticsTests.cs)。

工作台直接读取活动页，按首屏最大记录 ID 加一固定排他上界。向前或向后翻页沿用最初的页长，刷新时重新取最新页。历史游标只约束活动列表，规则状态和最近动作仍按每次请求时的结果显示。

点击“查看组合条件”才发送 `read-rule-conditions`，带规则 ID 和当前版本。后台在同一引擎锁下读取输入、条件树和执行状态，按编辑器顺序返回 `rule-conditions` 单帧。只传逻辑、检测名称、三态、时段与联动标记及预定义的状态说明，不传资源键、参数、设备标识或原始错误。已删除、版本不符或不支持组合诊断时不提供报告。查询不推进计时、触发动作或改写历史。验证见[分页](../../tests/Axiom.Engine.Tests/ActivityNavigationTests.cs)和[组合诊断](../../tests/Axiom.Engine.Tests/CompositeDiagnosticTests.cs)。

[配置备份与恢复](../user/configuration-backup.md) 使用独立的配置传输流程，文件上限 40 MiB。预览与确认共用同一连接，确认期限五分钟，停止后台并完成离线事务后才能回复恢复成功。

## 身份与授权

管道 ACL 只允许所需的服务身份和明确用户；拒绝远程客户端。Service 从 OS 提供的连接身份/token 验证用户与会话，不能信任 payload 自报 SID、SessionId 或 admin 标记。每次请求按操作、scope、Capability 和角色授权，不能只在握手时授权。Agent 注册绑定已验证的会话；用户不能通过 Agent 注册请求执行机器级任意操作。

Service account、ACL 精确 SDDL、安装与身份验证 API 属后续安全里程碑，在实现前决定并做负面测试；不得以 Everyone/匿名权限作为临时可用方案。见 [security](security.md)。

当前管理员预览的 Host/Agent 本机 Pipe 明确指定 `O:用户SIDD:P(A;;GA;;;SY)(A;;GA;;;用户SID)`，客户端在发送任何帧之前用 `LocalUserPipe.ConnectForUserAsync` 核对实际 User SID。不能使用 .NET CurrentUserOnly 代替此检查：其 Windows 实现比较 WindowsIdentity.Owner，管理员令牌的默认 Owner 可是管理员组。保留远程拒绝、服务端 SID/会话/角色核对；不接受管理员组所有者作为任意用户的替代。平台相关安全传输帮助函数局限于 Contracts/Host/Agent/UI，Domain/Engine 不依赖这些实现。

## 当前预览的会话路由

同一用户的不同Windows会话可以各自启动Host/Agent。Named Pipes名称是机器范围，当前7条端点(Automation、Provider、HDR Host/Agent、Shortcuts Agent、Status、RuleDraft)统一在SID后追加`-s{实际OS会话编号}`。编号默认读取当前进程，不能从请求正文选择目标会话；ACL、实际User SID、对端会话和角色校验继续执行，命名隔离不替代鉴权。

整包更新四角色，不回退旧无会话端点、不因路由失败重发命令。数据仍共用当前用户原目录，不复制或迁移。Host 的 Automation、HDR Host、Status 和 RuleDraft 四条管道各自最多同时处理 8 个客户端，另留第 9 个实例监听。满载时新连接会被关闭，请求不会排队。已有客户端退出后可以再次接入。停止时取消监听并等待在处理的连接结束。

## 消息与流量语义

消息封套含协议 major/minor、message type、request/correlation id、payload schema version、deadline、scope。每类通道按协议限制带长度前缀的帧。未知 major 拒绝；minor 兼容行为有测试。拒绝未知操作、不合法字段、超限消息。

Request/Reply 负责配置与操作；Subscription/Delta 负责订阅；Snapshot + revision 负责首次同步和缺口恢复。认证后只发送授权 scope 的数据。UI 退出立即释放订阅，后台不保留 UI 计时器或渲染状态。

队列、连接数量、请求速率均有界；慢客户端背压或断开并要求 resync，不能无限增长。latest-value 可合并；命令、权限变化、关键审计不能静默丢弃。不要用频繁 heartbeat 判断活性；优先管道关闭、OS 事件和有 deadline 的在途请求。必要的特殊失活检测须记录理由并测量。

## 重连与幂等

连接中断后带上限退避，能等待服务/会话事件时优先等待。重连先校验身份和协议再获取快照，不能把丢失区间当作无变化。请求去重使用 commandId/requestId；去重窗口和耐久级别必须明确。服务崩溃后的非幂等命令结果可为 Unknown，客户端不得自动换 ID 重发。

验收：未授权用户、伪造 session、版本不兼容、畸形帧、超大帧、断连/慢读者、重复请求和 reply 丢失都必须有测试。当前预览已有下述 IPC 子集；扩展时按真实操作验证，不将全部未来协议作为功能前置。

0004 开发预览已实现固定机器服务的只读子集；身份、帧、deadline 和 latest-value 状态流的实际默认值见 [单服务显示 contract](../development/service-status-display-contracts.md)。上述通用命令/Agent 协议验收仍属后续阶段。

0006 开发预览另有独立的当前用户规则草稿 Pipe，仅支持 `list/get/save`，每请求复核 OS SID，并拒绝未知字段；帧、并发、ACL 和错误语义见 [草稿 contract](../development/rule-draft-persistence-contracts.md)。它没有命令执行或通用 Agent 协议；跨重启 request ID 去重和跨用户正式 Service 授权仍待后续设计。

0008 游戏 HDR 开发预览的宿主/Agent 两条专用本机 Pipe、会话身份、帧、限制和当前未验收边界见 [游戏 HDR contract](../development/game-hdr-preview-contracts.md)。它仅授权结构化游戏进程观察和指定显示器绝对 HDR 设置，不是通用 Agent 执行接口。

`ProviderProtocol` 的会话管道为 `axiom-providers-v1-{SID}-s{SessionId}`。Host 负责授权、调度和声明所需能力，Agent 只接受同机同用户同会话的 Host，按[注册表](../../src/Axiom.SessionAgent/BuiltInSessionProviders.cs)分发并复核参数。最多 136 个客户端，另留 1 个监听实例。帧上限 256 KiB，请求读取期限 10 秒。`invoke` 包含版本化调用、命令 ID 和期限。普通命令期限上限 45 秒，已验证的程序启动与托盘动作按[协议](../../src/Axiom.Contracts/ProviderProtocol.cs)使用各自上限。未确认的命令不自动重试。

`observe` 每次最多 128 个资源，先发完整快照，后续更新按序号发送。Agent 等待各来源首份快照最多 30 秒，Host 等待首帧最多 40 秒。每条观察流的队列最多 256 次更新，首份快照集齐前另可暂存 4096 个样本，空更新按 1 个计。超时或溢出时结束订阅并释放已启动的来源，Host 保留未知状态，不静默丢失触发事件。

工作台 `AutomationProtocol` 支持 `read-groups/save-group/delete-group/scan-steam`；2026-10-05 新增 `read-steam-tool/save-steam-settings/refresh-steam-tool`。仍经过实际 User SID 与同会话核对，不接受 UI 指定 Steam 根目录或任意扫描路径。组写入和 Steam 设置各自携带预期版本；自动组禁止手工编辑/删除，保留名不能创建为手工组。工具设置最多 128 个合法 exe 文件名排除项，不接受路径。工具结果每页 64 个进程、最多 4096，后续页必须携带同一 scanId，结果变化拒绝拼接旧页；旧 scan-steam 安装项目分页最多 40、超大内容按序列化大小缩小，帧上限 256 KiB 不增加。新字段严格限定请求类型，Agent 快捷键通道拒绝这些字段。四入口一起更新，旧严格 AutomationProtocol 客户端不能读取新增字段，诊断工具需同步重编。

读取工具结果不触发扫描；保存开启/排除项以及手动检查可扫描，启用后的后台启动独立检查一次。文件事件只标记发现缓存失效，无周期请求；来源读取失败返回错误/警告，不当空扫描成功或伪造 exe。设置持久化成功与同步成功分别展示；扫描失败保留原组及已保存设置，不自动重试。

2026-10-06 当前托盘发现：工作台 `read-tray` 经同用户/同会话 Host 转发到 Provider 管道的同名只读操作，Agent 保留 RequireHost 身份边界。回复 `tray` 携带最多 128 个 TrayCatalogEntry（完整路径、名称最多 160 字、当前图标数 1–64）与读取时间/提示；帧仍 256 KiB，读取最长十秒。不接受 UI 的路径、命令、资源列表或返回字段作为读取参数，快捷键通道拒绝该操作；动作仍独立走 Engine invoke。新增 Tray 字段为 null 时不序列化，普通请求可与旧包安全退出互通；使用新面板时四入口需一起更新。UI 关闭弹窗取消请求；每次打开/手动刷新重新核验，无后台列表轮询。

2026-10-07 键盘能力沿用 Provider 观察/执行管道及相同帧、权限、deadline，不新增 pipe 或版本。ProviderSample 可选 Reason（最多 300 字，null 不序列化）用于注册不可用原因和真实触发组合；旧严格客户端不接受非空新字段，须整包更新。首快照允许个别资源 Unknown，宿主保持已确认资源订阅、将失效状态交给 Engine，不因为一个组合占用而断开全部检测。keyboard.hotkey 的资源使用规范化组合名单、Number 表示事件计数，keyboard.send 参数走已有 TaskInvocation Command；UI 不直接发送系统按键。
