using DeepSeek_v4_for_VisualStudio.View;

namespace DeepSeek_v4_for_VisualStudio.Tests.Unit.View;

/// <summary>
/// Plan 只产出待执行计划，不参与自动记忆提取。
/// </summary>
public class PlanMemoryExtractionPolicyTests
{
    [Theory]
    [InlineData(AgentType.Plan, false)]
    [InlineData(AgentType.Ask, true)]
    [InlineData(AgentType.Edit, true)]
    [InlineData(AgentType.Build, true)]
    [InlineData(null, true)]
    public void ShouldRunAutoMemoryExtraction_OnlySkipsPlan(
        AgentType? agentType,
        bool expected)
    {
        DeepSeekChatControl.ShouldRunAutoMemoryExtraction(agentType)
            .Should().Be(expected);
    }
}
