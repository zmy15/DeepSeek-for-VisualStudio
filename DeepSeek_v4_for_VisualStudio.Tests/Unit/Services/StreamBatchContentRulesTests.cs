using DeepSeek_v4_for_VisualStudio.Services;

namespace DeepSeek_v4_for_VisualStudio.Tests.Unit.Services;

/// <summary>
/// 流式批处理的刷新节流规则：过程快照只在「自上次刷新以来的增长量」达标时重推，
/// 避免长会话里时间线越长、每次增量都触发整段重传。
/// </summary>
public class StreamBatchContentRulesTests
{
    [Theory]
    // 从 0 起步：攒够 interval 才推送。
    [InlineData(99, 0, 100, false)]
    [InlineData(100, 0, 100, true)]
    // 长正文之后只增长一点点：不应每次增量都重推整段（旧的绝对长度判定会恒为 true）。
    [InlineData(1005, 1000, 100, false)]
    [InlineData(1100, 1000, 100, true)]
    public void GrewEnough_UsesGrowthSinceLastFlush(
        int currentLength, int lastFlushedLength, int interval, bool expected)
        => StreamBatchContentRules.GrewEnough(currentLength, lastFlushedLength, interval)
            .Should().Be(expected);
}
