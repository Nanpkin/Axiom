# 双进程托盘跟随实测

在有 Explorer 的 Windows 桌面，于仓库根目录执行 `dotnet run --project tools/TrayPairProbe -c Release`。需要 .NET 10 SDK。此工具不随自动测试运行。

运行时会短暂出现一个测试图标。工具以随机文件名启动两个合成实例，检查共享 GUID 的重建限制、隐藏、重新注册、重显与停止跟随。退出时校验测试注册已移除并清理临时程序。Windows 可能保留已退出程序的托盘历史记录，工具不修改注册表。
