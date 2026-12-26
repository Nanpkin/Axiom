using Axiom.Domain;

namespace Axiom.Contracts;

public static class ExternalDisplayCapabilities
{
    public const string Active = "display.external-active";
    public const string Resource = "active-paths";

    public static TaskCapability Descriptor { get; } = new(Active, 1, TaskCapabilityKind.Detection, "显示", "外接显示器状态",
        "按 Windows 正在使用的有线显示输出判断。台式机单外屏、复制和扩展显示均可满足。",
        [new("state", "显示状态", TaskFieldKind.Choice, true, "只插线但未启用的屏幕不计入。", "external", 13,
            [new("external", "有外接屏参与显示"), new("internal-only", "仅内置屏")])],
        "按显示变更通知更新。一次性动作只响应新的状态变化。",
        "远程会话或无法判定时不触发。", IsStateCondition: true);

    public static bool Validate(TaskInvocation invocation)
    {
        if (invocation.CapabilityId != Active || invocation.SchemaVersion != 1 || invocation.Parameters is null ||
            invocation.Parameters.Count != 1 || !invocation.Parameters.TryGetValue("state", out var state) ||
            state is not ("external" or "internal-only"))
            throw new ArgumentException("请选择外接显示器状态。");
        return state == "external";
    }
}
