using DeepSeek_v4_for_VisualStudio.View;

namespace DeepSeek_v4_for_VisualStudio.Tests.Unit.View;

/// <summary>
/// 待执行计划存在时的后续路由测试。
/// </summary>
public class PlanIntentRoutingTests
{
    [Fact]
    public void ShouldRoutePlanFollowUpToAsk_NonExplicitWithPendingPlan_ReturnsTrue()
    {
        DeepSeekChatControl.ShouldRoutePlanFollowUpToAsk(
            isExplicit: false,
            hasPendingPlan: true).Should().BeTrue();
    }

    [Fact]
    public void ShouldRoutePlanFollowUpToAsk_ExplicitRouteOrNoPendingPlan_ReturnsFalse()
    {
        DeepSeekChatControl.ShouldRoutePlanFollowUpToAsk(
            isExplicit: true,
            hasPendingPlan: true).Should().BeFalse();
        DeepSeekChatControl.ShouldRoutePlanFollowUpToAsk(
            isExplicit: false,
            hasPendingPlan: false).Should().BeFalse();
    }

    [Fact]
    public void ShouldAbandonPlanOnPanelClose_OnlyReturnsTrueForIncompletePlan()
    {
        DeepSeekChatControl.ShouldAbandonPlanOnPanelClose(
            new AgentTaskPlan()).Should().BeTrue();

        DeepSeekChatControl.ShouldAbandonPlanOnPanelClose(
            new AgentTaskPlan { IsCompleted = true }).Should().BeFalse();

        DeepSeekChatControl.ShouldAbandonPlanOnPanelClose(
            new AgentTaskPlan { IsCancelled = true }).Should().BeFalse();

        DeepSeekChatControl.ShouldAbandonPlanOnPanelClose(null).Should().BeFalse();
    }
}
