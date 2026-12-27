using System.Collections.Generic;
using System.Linq;
using DeepSeek_v4_for_VisualStudio.Models;
using DeepSeek_v4_for_VisualStudio.Services;
using FluentAssertions;
using Xunit;

namespace DeepSeek_v4_for_VisualStudio.Tests.Unit.Services.Context;

/// <summary>
/// 产出侧写入不变量与旧数据恢复规范化的回归。
/// <para>
/// 这些约束替代了原先「发送前由 MessageNormalizer 清理」的做法：
/// 运行时不再产生违规消息（规则 1/2/4 已移出管道），
/// 旧持久化数据则在恢复入口一次性修复。
/// </para>
/// </summary>
public class ContextWriteInvariantsTests
{
    private static ToolCall Call(string id, string name = "read_file")
        => new() { Id = id, Type = "function", Function = new ToolCallFunction { Name = name, Arguments = "{}" } };

    /// <summary>tool 结果缺 tool_call_id 时不落库：无法与任何 assistant 声明配对。</summary>
    [Fact]
    public void AddToolResult_WithoutToolCallId_IsNotPersisted()
    {
        var manager = new ConversationContextManager();

        manager.AddToolResult(string.Empty, "read_file", "content");

        manager.MessageCount.Should().Be(0);
        manager.BuildApiMessages().Should().NotContain(m => m.Role == "tool");
    }

    /// <summary>assistant 既无正文也无 tool_calls 时不落库（空壳消息）。</summary>
    [Fact]
    public void AddAssistantMessage_EmptyShell_IsNotPersisted()
    {
        var manager = new ConversationContextManager();

        manager.AddAssistantMessage(null, null, null);

        manager.MessageCount.Should().Be(0);
    }

    /// <summary>assistant 的 reasoning_content 归一化为空串，永不写 null。</summary>
    [Fact]
    public void AddAssistantMessage_NormalizesReasoningToEmptyString()
    {
        var manager = new ConversationContextManager();
        manager.AddUserMessage("q");

        manager.AddAssistantMessage("a", null, null);

        var assistant = manager.BuildApiMessages().Single(m => m.Role == "assistant");
        assistant.ReasoningContent.Should().NotBeNull("assistant 的 reasoning_content 必须非 null，否则上游 400");
        assistant.ReasoningContent.Should().BeEmpty();
    }

    /// <summary>连续 user 在写入侧合并，历史里不会出现相邻同角色。</summary>
    [Fact]
    public void AddUserMessage_ConsecutiveUser_AreMerged()
    {
        var manager = new ConversationContextManager();

        manager.AddUserMessage("first");
        manager.AddUserMessage("second");

        manager.MessageCount.Should().Be(1, "连续 user 必须合并为单条");
        var user = manager.BuildApiMessages().Single(m => m.Role == "user");
        user.Content.Should().NotBeNull();
        user.Content!.Should().Contain("first").And.Contain("second");
    }

    /// <summary>
    /// 旧格式会话恢复时一次性规范化：
    /// 缺 tool_call_id 的 tool、空壳 assistant 被移除，assistant 补 reasoning_content，连续同角色合并。
    /// </summary>
    [Fact]
    public void RestoreFullContext_NormalizesLegacyDefects()
    {
        var manager = new ConversationContextManager();
        var legacy = new List<ChatApiMessage>
        {
            new() { Role = "user", Content = "q1" },
            new() { Role = "assistant", Content = "a1" },        // 缺 reasoning_content
            new() { Role = "assistant", Content = "a2" },        // 与上一条连续同角色
            new() { Role = "assistant" },                        // 空壳
            new() { Role = "tool", Content = "orphan" },         // 缺 tool_call_id
            new() { Role = "user", Content = "q2" },
        };

        manager.RestoreFullContext(legacy);

        var messages = manager.BuildApiMessages();
        messages.Count(m => m.Role == "user").Should().Be(2);
        messages.Count(m => m.Role == "assistant")
            .Should().Be(1, "连续 assistant 应被合并、空壳应被移除");
        messages.Should().NotContain(m => m.Role == "tool", "缺 tool_call_id 的 tool 消息无法配对");
        messages.Where(m => m.Role == "assistant")
            .Should().OnlyContain(m => m.ReasoningContent != null,
                "恢复路径必须保证 assistant 的 reasoning_content 非 null");
    }

    /// <summary>
    /// 恢复路径的 tool_calls 并集：两条连续 assistant 各自声明的 tool_call_id 都不能丢，
    /// 否则其后的 tool 消息会被判为孤儿。
    /// </summary>
    [Fact]
    public void RestoreFullContext_MergedAssistant_KeepsAllToolCallIds()
    {
        var manager = new ConversationContextManager();
        var legacy = new List<ChatApiMessage>
        {
            new() { Role = "user", Content = "q" },
            new() { Role = "assistant", Content = null, ToolCalls = new List<ToolCall> { Call("c1") } },
            new() { Role = "assistant", Content = null, ToolCalls = new List<ToolCall> { Call("c2") } },
            new() { Role = "tool", Content = "r1", ToolCallId = "c1" },
            new() { Role = "tool", Content = "r2", ToolCallId = "c2" },
        };

        manager.RestoreFullContext(legacy);

        var messages = manager.BuildApiMessages();
        var assistants = messages.Where(m => m.Role == "assistant").ToList();
        assistants.Should().HaveCount(1, "连续 assistant 应合并");
        assistants[0].ToolCalls.Should().HaveCount(2, "合并时必须取 tool_calls 并集");
        messages.Count(m => m.Role == "tool").Should().Be(2, "两个 tool 结果都应保留，不因合并变孤儿");
    }

    /// <summary>
    /// 步骤清单与当前任务目标是两条独立的轮内注入 user；恢复会话时不得重新合并，
    /// 否则下一步从历史重建请求会改变该段前缀并打断缓存。
    /// </summary>
    [Fact]
    public void RestoreFullContext_PreservesSeparateTurnInjectionUsers()
    {
        var manager = new ConversationContextManager();
        var legacy = new List<ChatApiMessage>
        {
            new() { Role = "user", Content = "原始提问" },
            new() { Role = "user", Content = "步骤清单 1/2" },
            new() { Role = "user", Content = "[当前任务目标] 步骤 1/2" },
        };

        manager.RestoreFullContext(legacy);

        var users = manager.BuildApiMessages().Where(m => m.Role == "user").ToList();
        users.Should().HaveCount(3);
        users.Select(m => m.Content).Should().Equal(
            "原始提问",
            "步骤清单 1/2",
            "[当前任务目标] 步骤 1/2");
    }
}
