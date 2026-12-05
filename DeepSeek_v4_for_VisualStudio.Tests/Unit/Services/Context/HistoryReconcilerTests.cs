using DeepSeek_v4_for_VisualStudio.Models;
using DeepSeek_v4_for_VisualStudio.Services;
using FluentAssertions;
using Xunit;

namespace DeepSeek_v4_for_VisualStudio.Tests.Unit.Services.Context;

/// <summary>
/// 主流程对账（<c>ConversationContextManager.SyncSentMessagesToHistory</c>）的事故复现回归。
/// <para>
/// 这些用例锁定两类线上事故：
/// ① 26/27 请求的「整段历史被重复补写」——成因是用缓存快照下标当匹配上界，
///    导致快照之后写入的条目匹配不到、被当成脱节内容再写一份；
/// ② 152 号请求的「[48][49] 相邻重复」——成因是同一段尾部提示连续两轮都被判为脱节内容。
/// </para>
/// <para>
/// 另外覆盖幂等性与「system 只登记不重放」，它们是对账不变量的一部分。
/// </para>
/// </summary>
public class HistoryReconcilerTests
{
    /// <summary>
    /// 同一份消息重复对账不得重复写入（幂等）。
    /// </summary>
    [Fact]
    public void SyncSentMessages_IsIdempotent()
    {
        var manager = new ConversationContextManager();
        manager.AddUserMessage("q1");
        manager.AddAssistantMessage("a1");

        var sent = manager.BuildApiMessages();

        int first = manager.SyncSentMessagesToHistory(sent);
        int second = manager.SyncSentMessagesToHistory(sent);

        first.Should().Be(0, "由 BuildApiMessages 生成的消息本就应该全部存在于历史中");
        second.Should().Be(0, "同一份消息重复对账不应再次补写");
    }

    /// <summary>
    /// 事故 ①：反复「构建 → 对账」不得让历史整段翻倍。
    /// </summary>
    [Fact]
    public void SyncSentMessages_DoesNotDuplicateWholeHistory()
    {
        var manager = new ConversationContextManager();
        manager.AddUserMessage("q1");
        manager.AddAssistantMessage("a1");
        manager.AddUserMessage("q2");
        manager.AddAssistantMessage("a2");

        int before = manager.MessageCount;

        // 模拟多轮请求：每轮都构建一次、对账一次
        for (int i = 0; i < 3; i++)
        {
            var sent = manager.BuildApiMessages();
            manager.SyncSentMessagesToHistory(sent);
        }

        manager.MessageCount.Should().Be(before, "对账不得向历史补写已存在的条目（26/27 整段重复）");
    }

    /// <summary>
    /// 事故 ②：同一段尾部 user 提示连续两轮发送时只补写一次。
    /// </summary>
    [Fact]
    public void SyncSentMessages_AppendsDetachedMessageOnce()
    {
        var manager = new ConversationContextManager();
        manager.AddUserMessage("q1");
        manager.AddAssistantMessage("a1");

        var sent = manager.BuildApiMessages();
        sent.Add(new ChatApiMessage { Role = "user", Content = "[当前任务目标] 你是一个 Edit Agent" });

        manager.SyncSentMessagesToHistory(sent).Should().Be(1, "脱节的主流程消息必须补写，一条都不能缺");
        manager.SyncSentMessagesToHistory(sent).Should().Be(0, "同一段脱节内容不得重复补写（[48][49] 相邻重复）");
    }

    /// <summary>
    /// 尾部 system 指令只登记不重放：写入历史但不进入后续请求序列。
    /// </summary>
    [Fact]
    public void SyncSentMessages_RegistersTailSystemWithoutReplay()
    {
        var manager = new ConversationContextManager();
        manager.AddUserMessage("q1");
        manager.AddAssistantMessage("a1");

        var sent = manager.BuildApiMessages();
        sent.Add(new ChatApiMessage { Role = "system", Content = "本轮 Agent 行为指令" });

        manager.SyncSentMessagesToHistory(sent);

        var rebuilt = manager.BuildApiMessages();
        rebuilt.Should().NotContain(
            m => m.Role == "system" && m.Content == "本轮 Agent 行为指令",
            "尾部 system 每轮都会重新生成，重放会随请求数无限累积");
    }

    /// <summary>
    /// 空输入与 null 输入直接返回 0，不触碰历史。
    /// </summary>
    [Fact]
    public void SyncSentMessages_EmptyInputReturnsZero()
    {
        var manager = new ConversationContextManager();
        manager.AddUserMessage("q1");

        manager.SyncSentMessagesToHistory(null).Should().Be(0);
        manager.SyncSentMessagesToHistory(Array.Empty<ChatApiMessage>()).Should().Be(0);
        manager.MessageCount.Should().Be(1);
    }
}
